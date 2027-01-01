using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using OC2SakuraRelay;

namespace AutoRouteTests;

internal static class Program
{
    private const ulong HostId = 76561190000000001UL;
    private const ulong GuestId = 76561190000000002UL;
    private const string Secret = "auto-route-test-shared-secret";
    private static int _checks;

    private static void Check(bool ok, string what)
    {
        _checks++;
        if (!ok) throw new Exception("FAILED: " + what);
        Console.WriteLine("PASS " + what);
    }

    public static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        PolicyAndWindowTests();
        NativeHandoffIntegration();
        LossFirstKeepsRelayIntegration();
        AbortHandoffIntegration();
        ConsoleManualAndForcedIntegration();
        Console.WriteLine();
        Console.WriteLine("ALL " + _checks + " AUTO-ROUTE CHECKS PASSED");
        return 0;
    }

    private static RelayPathSummary Summary(int attempts, params double[] rtts) => new(attempts, new List<double>(rtts));

    private static void PolicyAndWindowTests()
    {
        var defaultOptions = new RelayAutoRouteOptions();
        Check(defaultOptions.MeasureMilliseconds == 20000, "default automatic measurement window is 20 seconds");

        // Loss is deliberately more important than latency: the native path wins here despite
        // being dramatically slower because it has one fewer lost probe.
        RelayRouteDecision d = RelayPathPolicy.Choose(Summary(100, Enumerable.Repeat(20.0, 90).ToArray()),
            Summary(100, Enumerable.Repeat(500.0, 91).ToArray()), out string reason);
        Check(d == RelayRouteDecision.NativeSteamP2P && reason.Contains("丢包率更低"), "policy chooses native with lower loss even when its average RTT is much higher");

        d = RelayPathPolicy.Choose(Summary(100, Enumerable.Repeat(20.0, 91).ToArray()),
            Summary(100, Enumerable.Repeat(30.0, 90).ToArray()), out reason);
        Check(d == RelayRouteDecision.SakuraRelay && reason.Contains("丢包率更低"), "policy keeps relay when native has even one more lost probe");

        d = RelayPathPolicy.Choose(Summary(100, Enumerable.Repeat(35.0, 99).ToArray()),
            Summary(100, Enumerable.Repeat(22.0, 99).ToArray()), out reason);
        Check(d == RelayRouteDecision.NativeSteamP2P && reason.Contains("丢包率相同") && reason.Contains("平均延迟更低"), "equal loss falls through to lower average RTT for native");

        d = RelayPathPolicy.Choose(Summary(100, Enumerable.Repeat(22.0, 99).ToArray()),
            Summary(100, Enumerable.Repeat(35.0, 99).ToArray()), out reason);
        Check(d == RelayRouteDecision.SakuraRelay && reason.Contains("平均延迟不高于"), "equal loss keeps relay when native is slower");

        d = RelayPathPolicy.Choose(Summary(7, 20, 21, 22, 23, 24, 25, 26), Summary(100, 30), out reason);
        Check(d == RelayRouteDecision.SakuraRelay && reason.Contains("样本不足"), "insufficient relay samples default to relay");
        d = RelayPathPolicy.Choose(Summary(100, 20), Summary(7, 1, 2, 3, 4, 5, 6, 7), out reason);
        Check(d == RelayRouteDecision.SakuraRelay && reason.Contains("样本不足"), "insufficient native samples default to relay");
        d = RelayPathPolicy.Choose(Summary(100), Summary(100), out reason);
        Check(d == RelayRouteDecision.SakuraRelay && reason.Contains("都没有收到"), "both paths having no replies default to relay");

        var window = new PathProbeWindow();
        window.Begin(1000, 1000, 100);
        Check(window.TryTakeDue(RelayPathKind.SakuraRelay, 1000, out uint seq, out uint token), "probe window schedules its first relay probe");
        Check(!window.RecordReply(RelayPathKind.SakuraRelay, seq, token + 1, 1010, 100), "wrong correlation token is ignored");
        Check(!window.RecordReply(RelayPathKind.SakuraRelay, seq, token, 2101, 100), "late reply is counted as loss, not as an RTT sample");
        Check(!window.RecordReply(RelayPathKind.SakuraRelay, seq, token, 1010, 100), "reply already expired as late cannot be reused");
        Check(window.TryTakeDue(RelayPathKind.SakuraRelay, 1100, out uint seq2, out uint token2), "probe window schedules its next relay probe");
        Check(window.RecordReply(RelayPathKind.SakuraRelay, seq2, token2, 1135, 100), "matching in-time reply is recorded");
        RelayPathSummary relaySummary = window.GetSummary(RelayPathKind.SakuraRelay);
        Check(relaySummary.Attempts == 2 && relaySummary.Replies == 1 && relaySummary.Lost == 1
              && Math.Abs(relaySummary.AverageRttMs - 35.0) < 0.001, "probe summary counts expiry as loss and measures RTT 35 ms");
        window.MarkFinalized();
        Check(!window.TryTakeDue(RelayPathKind.NativeSteamP2P, 2000, out _, out _), "finalized probe window sends no further probes");
        window.Reset();
        Check(!window.Started && window.GetSummary(RelayPathKind.SakuraRelay).Attempts == 0, "reset clears prior measurement state");
    }

    private static void NativeHandoffIntegration()
    {
        Console.WriteLine("-- integration: native wins loss comparison and reliable data crosses handoff in order --");
        var logs = new List<string>();
        int hostPort = FreeUdpPort();
        int proxyPort = FreeUdpPort();
        var options = new RelayAutoRouteOptions
        {
            MeasureMilliseconds = 650,
            ProbeIntervalMilliseconds = 25,
            ProbeTimeoutMilliseconds = 100,
            ControlIntervalMilliseconds = 20,
            SwitchTimeoutMilliseconds = 1800
        };
        using var proxy = new UdpLossProxy(proxyPort, hostPort, (fromHost, kind) => fromHost && kind == 7 && (_proxySeq++ % 2 == 0));
        var hostNative = new FakeNativeTransport(HostId);
        var guestNative = new FakeNativeTransport(GuestId);
        using var host = RelayNode.CreateWithAutoRouting(true, hostPort, null, 0, Secret, logs.Add, hostNative, options);
        using var guest = RelayNode.CreateWithAutoRouting(false, 0, "127.0.0.1", proxyPort, Secret, logs.Add, guestNative, options);
        hostNative.Nodes[GuestId] = guest;
        guestNative.Nodes[HostId] = host;
        var hostReceived = new List<(ulong From, string Text)>();
        var guestReceived = new List<(ulong From, string Text)>();

        PumpUntilHandshake(host, guest, hostReceived, guestReceived);
        Check(host.PeerCount == 1 && guest.PeerCount == 1, "auto-route nodes authenticate over relay loopback before measuring");

        byte[] trigger = Encoding.UTF8.GetBytes("trigger measurement");
        Check(guest.TrySend(HostId, trigger, trigger.Length, false) == RelaySendOutcome.Sent, "first warm game datagram still uses relay before measurement");
        PumpUntil(() => hostReceived.Any(x => x.Text == "trigger measurement"), host, guest, hostReceived, guestReceived, 1500);
        Check(hostReceived.Any(x => x.Text == "trigger measurement"), "host sees trigger and begins host-driven path measurement");

        PumpUntil(() => host.IsProbeMeasurementComplete(GuestId), host, guest, hostReceived, guestReceived, 5000);
        RelayPathSummary relaySummary = host.GetProbeSummary(GuestId, RelayPathKind.SakuraRelay);
        RelayPathSummary nativeSummary = host.GetProbeSummary(GuestId, RelayPathKind.NativeSteamP2P);
        Console.WriteLine($"DEBUG relay {relaySummary.Attempts}/{relaySummary.Replies} native {nativeSummary.Attempts}/{nativeSummary.Replies}; guest native calls={guestNative.ProbeCalls}, req={guest.NativeProbeRequestsReceived}, sent={guest.NativeProbeRepliesSent}");
        Check(relaySummary != null && relaySummary.Attempts >= RelayPathPolicy.MinimumSamples && relaySummary.Lost > 0,
            "relay probe summary records real losses from the lossy UDP path");
        Check(nativeSummary != null && nativeSummary.Attempts >= RelayPathPolicy.MinimumSamples && nativeSummary.Replies == nativeSummary.Attempts && nativeSummary.Lost == 0
              && (long)nativeSummary.Lost * relaySummary.Attempts < (long)relaySummary.Lost * nativeSummary.Attempts,
            "native diagnostic channel replies to every attempt with zero loss, a lower loss rate than relay");
        Check(guest.RelayProbeRequestsReceived == relaySummary.Replies && guest.RelayProbeRepliesSent == relaySummary.Replies,
            "guest counts authenticated relay ping requests and replies actually handled");
        Check(guest.NativeProbeRequestsReceived == nativeSummary.Replies && guest.NativeProbeRepliesSent == nativeSummary.Replies,
            "guest echoes native channel-7 probes through the INativeP2PTransport boundary");

        // At this instant the host has finished measuring and is in HostWaitingReady. It sent
        // RoutePrepare, but the guest has not pumped it yet, so the two endpoints are at
        // controlled, different points in the handshake.
        string[] hostHeld = { "host-held-0", "host-held-1", "host-held-2" };
        foreach (string text in hostHeld)
        {
            byte[] data = Encoding.UTF8.GetBytes(text);
            Check(host.TrySend(GuestId, data, data.Length, true) == RelaySendOutcome.Sent, "host accepts reliable message during host wait: " + text);
        }
        Check(host.HeldReliableCountFor(GuestId) == 3, "host holds all reliable messages instead of injecting them into a switching relay window");

        guest.Pump(GuestId, (from, data, len) => guestReceived.Add((from, Encoding.UTF8.GetString(data, 0, len))));
        Check(host.HeldReliableCountFor(GuestId) == 3 && guestNative.GameCalls.Count == 0,
            "guest receives RoutePrepare without switching yet or flushing host data");
        string[] guestHeld = { "guest-held-0", "guest-held-1", "guest-held-2" };
        foreach (string text in guestHeld)
        {
            byte[] data = Encoding.UTF8.GetBytes(text);
            Check(guest.TrySend(HostId, data, data.Length, true) == RelaySendOutcome.Sent, "guest accepts reliable message while holding for commit: " + text);
        }
        Check(guest.HeldReliableCountFor(HostId) == 3 && guestNative.GameCalls.Count == 0,
            "guest holds its reliable messages until the host's handoff commit");

        PumpUntil(() => host.IsUsingNativeFor(GuestId) && guest.IsUsingNativeFor(HostId)
                        && host.HeldReliableCountFor(GuestId) == 0 && guest.HeldReliableCountFor(HostId) == 0,
            host, guest, hostReceived, guestReceived, 4000, 5);
        Check(host.IsUsingNativeFor(GuestId) && guest.IsUsingNativeFor(HostId), "handshake commits only after both sides drain the old relay reliable streams");
        Check(host.NativeHeldReliableSent == 3 && guest.NativeHeldReliableSent == 3,
            "all six messages buffered during the switch were handed to the native transport");
        Check(hostNative.GameCalls.Select(x => x.Text).SequenceEqual(hostHeld),
            "host reliable messages are flushed through native Steam in exact original order");
        Check(guestNative.GameCalls.Select(x => x.Text).SequenceEqual(guestHeld),
            "guest reliable messages are flushed through native Steam in exact original order");
        Check(hostNative.GameCalls.All(x => x.Target == GuestId && x.Reliable) && guestNative.GameCalls.All(x => x.Target == HostId && x.Reliable),
            "flushed game data targets the authenticated peer on the gameplay channel with reliable mode");
        Check(host.PacketsForwarded == 0 && guest.LastRejectReason == "",
            "handoff completes without malformed relay packets or cross-peer forwarding");
        Check(guestReceived.All(x => !x.Text.StartsWith("host-held-", StringComparison.Ordinal)),
            "held host messages did not leak through the relay after the host committed");

        byte[] afterHost = Encoding.UTF8.GetBytes("host-after-native");
        byte[] afterGuest = Encoding.UTF8.GetBytes("guest-after-native");
        byte[] unreliableNative = { 1, 2, 3 };
        Check(host.TrySend(GuestId, afterHost, afterHost.Length, true) == RelaySendOutcome.PassThrough,
            "host's later reliable data passes through to the game's native Steam send after handoff");
        Check(guest.TrySend(HostId, afterGuest, afterGuest.Length, true) == RelaySendOutcome.PassThrough,
            "guest's later reliable data passes through to the game's native Steam send after handoff");
        Check(host.TrySend(GuestId, unreliableNative, unreliableNative.Length, false) == RelaySendOutcome.PassThrough,
            "unreliable data also passes through to native Steam after handoff");
        Check(logs.Any(x => x.Contains("路径测速完成") && x.Contains("原生 Steam P2P 的丢包率更低")),
            "host log reports both path loss statistics and the loss-priority reason for choosing native");
        Check(logs.Any(x => x.Contains("交接确认完成")), "host log confirms the native handoff");
    }

    private static void LossFirstKeepsRelayIntegration()
    {
        Console.WriteLine("-- integration: lossy native path is rejected even if it is faster --");
        var logs = new List<string>();
        int hostPort = FreeUdpPort();
        var options = new RelayAutoRouteOptions
        {
            MeasureMilliseconds = 520,
            ProbeIntervalMilliseconds = 20,
            ProbeTimeoutMilliseconds = 100,
            ControlIntervalMilliseconds = 20,
            SwitchTimeoutMilliseconds = 800
        };
        var hostNative = new FakeNativeTransport(HostId);
        var guestNative = new FakeNativeTransport(GuestId) { DropEveryOtherOutgoingProbe = true };
        using var host = RelayNode.CreateWithAutoRouting(true, hostPort, null, 0, Secret, logs.Add, hostNative, options);
        using var guest = RelayNode.CreateWithAutoRouting(false, 0, "127.0.0.1", hostPort, Secret, logs.Add, guestNative, options);
        hostNative.Nodes[GuestId] = guest;
        guestNative.Nodes[HostId] = host;
        var hostReceived = new List<(ulong From, string Text)>();
        var guestReceived = new List<(ulong From, string Text)>();
        PumpUntilHandshake(host, guest, hostReceived, guestReceived);
        byte[] trigger = Encoding.UTF8.GetBytes("start");
        guest.TrySend(HostId, trigger, trigger.Length, false);
        PumpPair(host, guest, hostReceived, guestReceived);
        PumpUntil(() => host.IsProbeMeasurementComplete(GuestId), host, guest, hostReceived, guestReceived, 4000);
        RelayPathSummary relaySummary = host.GetProbeSummary(GuestId, RelayPathKind.SakuraRelay);
        RelayPathSummary nativeSummary = host.GetProbeSummary(GuestId, RelayPathKind.NativeSteamP2P);
        Check(relaySummary.Attempts >= RelayPathPolicy.MinimumSamples && relaySummary.Lost == 0, "clean relay loopback has zero probe loss");
        Check(relaySummary.Attempts >= RelayPathPolicy.MinimumSamples
            && nativeSummary.Attempts >= RelayPathPolicy.MinimumSamples
            && nativeSummary.Lost > 0
            && (long)nativeSummary.Lost * relaySummary.Attempts > (long)relaySummary.Lost * nativeSummary.Attempts,
            "fake native path drops outgoing probes, yielding a higher loss rate than relay; relay="
            + relaySummary.Attempts + "/" + relaySummary.Lost + " native="
            + nativeSummary.Attempts + "/" + nativeSummary.Lost);
        Thread.Sleep(Math.Max(200, options.ControlIntervalMilliseconds * 4));
        PumpPair(host, guest, hostReceived, guestReceived);
        Check(!host.IsUsingNativeFor(GuestId) && !guest.IsUsingNativeFor(HostId), "native with higher loss is not selected even when local RTT samples are tiny");
        Check(host.HeldReliableCountFor(GuestId) == 0 && guest.HeldReliableCountFor(HostId) == 0, "no handoff queues are created when relay wins");
        Check(logs.Any(x => x.Contains("路径测速完成") && x.Contains("樱花中转的丢包率更低")), "decision log states relay won on lower loss rate");
        byte[] msg = Encoding.UTF8.GetBytes("stays-on-relay");
        Check(host.TrySend(GuestId, msg, msg.Length, true) == RelaySendOutcome.Sent, "reliable game traffic continues through relay after relay wins");
        PumpUntil(() => guestReceived.Any(x => x.Text == "stays-on-relay"), host, guest, hostReceived, guestReceived, 1200);
        Check(guestReceived.Any(x => x.Text == "stays-on-relay") && hostNative.GameCalls.Count == 0,
            "post-decision reliable message is delivered through relay and never handed to native transport");
    }

    private static void AbortHandoffIntegration()
    {
        Console.WriteLine("-- integration: missing handoff readiness aborts safely back to relay --");
        var logs = new List<string>();
        int hostPort = FreeUdpPort();
        int proxyPort = FreeUdpPort();
        var options = new RelayAutoRouteOptions
        {
            MeasureMilliseconds = 420,
            ProbeIntervalMilliseconds = 20,
            ProbeTimeoutMilliseconds = 100,
            ControlIntervalMilliseconds = 20,
            SwitchTimeoutMilliseconds = 350
        };
        // Drop every other relay probe plus every RoutePrepare (control kind 9) from host.
        // Native probes use the in-process transport, so native is still measured as lossless.
        using var proxy = new UdpLossProxy(proxyPort, hostPort,
            (fromHost, kind) => fromHost && ((kind == 7 && (_abortProxySeq++ % 2 == 0)) || kind == 9));
        var hostNative = new FakeNativeTransport(HostId);
        var guestNative = new FakeNativeTransport(GuestId);
        using var host = RelayNode.CreateWithAutoRouting(true, hostPort, null, 0, Secret, logs.Add, hostNative, options);
        using var guest = RelayNode.CreateWithAutoRouting(false, 0, "127.0.0.1", proxyPort, Secret, logs.Add, guestNative, options);
        hostNative.Nodes[GuestId] = guest;
        guestNative.Nodes[HostId] = host;
        var hostReceived = new List<(ulong From, string Text)>();
        var guestReceived = new List<(ulong From, string Text)>();
        PumpUntilHandshake(host, guest, hostReceived, guestReceived);
        byte[] trigger = Encoding.UTF8.GetBytes("go");
        guest.TrySend(HostId, trigger, trigger.Length, false);
        PumpPair(host, guest, hostReceived, guestReceived);
        PumpUntil(() => host.IsProbeMeasurementComplete(GuestId), host, guest, hostReceived, guestReceived, 3000);
        RelayPathSummary relaySummary = host.GetProbeSummary(GuestId, RelayPathKind.SakuraRelay);
        RelayPathSummary nativeSummary = host.GetProbeSummary(GuestId, RelayPathKind.NativeSteamP2P);
        Check(relaySummary.Lost > 0 && nativeSummary.Lost == 0, "lossy-relay test setup selects lossless native path");
        byte[] held = Encoding.UTF8.GetBytes("abort-fallback-ordered");
        byte[] held2 = Encoding.UTF8.GetBytes("abort-fallback-second");
        Check(host.TrySend(GuestId, held, held.Length, true) == RelaySendOutcome.Sent
              && host.TrySend(GuestId, held2, held2.Length, true) == RelaySendOutcome.Sent, "host holds reliable messages while waiting for readiness");
        PumpUntil(() => guestReceived.Any(x => x.Text == "abort-fallback-second") && !host.IsUsingNativeFor(GuestId),
            host, guest, hostReceived, guestReceived, 4000, 5);
        Check(logs.Any(x => x.Contains("放弃本次原生 P2P 切换") && x.Contains("等待加入方排空中转队列超时")),
            "host aborts the handoff when RoutePrepare never reaches the guest");
        Check(!host.IsUsingNativeFor(GuestId) && host.HeldReliableCountFor(GuestId) == 0 && host.NativeHeldReliableSent == 0,
            "aborted handoff returns to relay and releases held messages without sending them natively");
        int first = guestReceived.FindIndex(x => x.Text == "abort-fallback-ordered");
        int second = guestReceived.FindIndex(x => x.Text == "abort-fallback-second");
        Check(first >= 0 && second > first, "messages held during aborted handoff arrive in order over relay");
        Check(host.GetConsolePeerReport().Contains("当前仍为樱花中转（尚未开始切换，或交接失败后已回退"),
            "F8 status after an aborted automatic handoff says the actual path is still relay and does not pretend the decision was applied");
    }

    private static void ConsoleManualAndForcedIntegration()
    {
        Console.WriteLine("-- integration: F8 console manual test, truthful status and forced native handoff --");
        var logs = new List<string>();
        int hostPort = FreeUdpPort();
        var options = new RelayAutoRouteOptions
        {
            MeasureMilliseconds = 1000,
            ProbeIntervalMilliseconds = 20,
            ProbeTimeoutMilliseconds = 100,
            ControlIntervalMilliseconds = 20,
            SwitchTimeoutMilliseconds = 1800
        };
        var hostNative = new FakeNativeTransport(HostId);
        var guestNative = new FakeNativeTransport(GuestId) { DropEveryOtherOutgoingProbe = true };
        using var host = RelayNode.CreateWithAutoRouting(true, hostPort, null, 0, Secret, logs.Add, hostNative, options);
        using var guest = RelayNode.CreateWithAutoRouting(false, 0, "127.0.0.1", hostPort, Secret, logs.Add, guestNative, options);
        hostNative.Nodes[GuestId] = guest;
        guestNative.Nodes[HostId] = host;
        var hostReceived = new List<(ulong From, string Text)>();
        var guestReceived = new List<(ulong From, string Text)>();
        PumpUntilHandshake(host, guest, hostReceived, guestReceived);

        string before = host.GetConsolePeerReport();
        Check(before.Contains("角色=主机") && before.Contains("自动选路=开") && before.Contains("测速尚未开始"),
            "host status before any game traffic explains that measurement has not started");
        string guestView = guest.GetConsolePeerReport();
        Check(guestView.Contains("角色=加入者") && guestView.Contains("测速由主机驱动与判定"),
            "guest status truthfully says results are driven and displayed by the host");
        Check(guest.StartManualMeasurementFromConsole(0).Contains("只有主机"),
            "guest cannot start the host-driven comparison from F8");

        string started = host.StartManualMeasurementFromConsole(0);
        Check(started.Contains("已开始手动测速：1 名队友") && started.Contains("约 1 秒")
              && logs.Any(x => x.Contains("F8 手动测速")), "F8 manual test command starts an immediate 1-second comparison and logs it");
        RelayPathSummary zero = host.GetProbeSummary(GuestId, RelayPathKind.SakuraRelay);
        Check(zero.Attempts == 0 && !host.IsProbeMeasurementComplete(GuestId), "manual command resets prior probe counters before sending new probes");
        string underway = host.GetConsolePeerReport();
        Check(underway.Contains("测速进行中：约") && underway.Contains("尚未决定") && underway.Contains("樱花中转：")
              && underway.Contains("原生 Steam P2P："), "status while measuring shows progress and both live path statistics without deciding early");

        PumpUntil(() => host.IsProbeMeasurementComplete(GuestId), host, guest, hostReceived, guestReceived, 5000);
        RelayPathSummary relaySummary = host.GetProbeSummary(GuestId, RelayPathKind.SakuraRelay);
        RelayPathSummary nativeSummary = host.GetProbeSummary(GuestId, RelayPathKind.NativeSteamP2P);
        Check(relaySummary.Attempts >= RelayPathPolicy.MinimumSamples && relaySummary.Lost == 0
              && nativeSummary.Lost > 0 && (long)nativeSummary.Lost * relaySummary.Attempts > (long)relaySummary.Lost * nativeSummary.Attempts,
            "manual test gathers both paths and relay wins because loss is lower even when native RTT may be smaller");
        string after = host.GetConsolePeerReport();
        Check(after.Contains("测速完成") && after.Contains("丢包") && after.Contains("RTT")
              && after.Contains("樱花中转的丢包率更低") && !after.Contains("尚未决定"),
            "completed F8 status displays loss rates, RTT statistics and the loss-first verdict");
        Check(!host.IsUsingNativeFor(GuestId) && !guest.IsUsingNativeFor(HostId),
            "relay wins the manual comparison and stays on the relay path");

        string restarted = host.StartManualMeasurementFromConsole(0);
        Check(restarted.Contains("已开始手动测速：1 名队友")
              && host.GetProbeSummary(GuestId, RelayPathKind.SakuraRelay).Attempts == 0,
            "F8 test can restart a completed measurement and clears old counters");
        string forced = host.ForceNativeFromConsole();
        Check(forced.Contains("已请求立即切到原生 Steam P2P：1 名队友") && forced.Contains("不等待测速结论")
              && forced.Contains("可能掉线") && forced.Contains("超时后会自动回退"),
            "F8 route p2p immediately starts native handoff and surfaces disconnect/fallback warning");
        PumpUntil(() => host.IsUsingNativeFor(GuestId) && guest.IsUsingNativeFor(HostId),
            host, guest, hostReceived, guestReceived, 4000, 5);
        Check(host.IsUsingNativeFor(GuestId) && guest.IsUsingNativeFor(HostId),
            "forced-native handoff completes through the same safe queue-drain protocol without waiting for sampling");
        string forcedView = host.GetConsolePeerReport();
        Check(forcedView.Contains("当前已在原生 Steam P2P 路径") && forcedView.Contains("这是 F8 手动强制切换")
              && forcedView.Contains("没有等待测速结论") && !forcedView.Contains("测速完成"),
            "status after forced switch is labelled manual and never pretends sampling completed or won");
        Check(host.ForceNativeFromConsole().Contains("都已使用原生 Steam P2P"),
            "repeating route p2p after switch is idempotent and explains no action was needed");

        // A manual comparison must not silently apply even when native P2P wins it: the
        // player asked for numbers first and an explicit route choice afterwards.
        var manualLogs = new List<string>();
        int manualPort = FreeUdpPort();
        var manualHostNative = new FakeNativeTransport(HostId);
        var manualGuestNative = new FakeNativeTransport(GuestId);
        using var manualHost = RelayNode.CreateWithAutoRouting(true, manualPort, null, 0, Secret, manualLogs.Add, manualHostNative, options);
        using var manualGuest = RelayNode.CreateWithAutoRouting(false, 0, "127.0.0.1", manualPort, Secret, manualLogs.Add, manualGuestNative, options);
        manualHostNative.Nodes[GuestId] = manualGuest;
        manualGuestNative.Nodes[HostId] = manualHost;
        var manualHostReceived = new List<(ulong From, string Text)>();
        var manualGuestReceived = new List<(ulong From, string Text)>();
        PumpUntilHandshake(manualHost, manualGuest, manualHostReceived, manualGuestReceived);
        manualHost.StartManualMeasurementFromConsole(0);
        PumpUntil(() => manualHost.IsProbeMeasurementComplete(GuestId),
            manualHost, manualGuest, manualHostReceived, manualGuestReceived, 5000);
        RelayPathSummary manualRelay = manualHost.GetProbeSummary(GuestId, RelayPathKind.SakuraRelay);
        RelayPathSummary manualNative = manualHost.GetProbeSummary(GuestId, RelayPathKind.NativeSteamP2P);
        string manualReason;
        RelayRouteDecision manualDecision = RelayPathPolicy.Choose(manualRelay, manualNative, out manualReason);
        string manualReport = manualHost.GetConsolePeerReport();
        Check(manualDecision == RelayRouteDecision.NativeSteamP2P,
            "manual comparison scenario has healthy native P2P winning on quality");
        Check(!manualHost.IsUsingNativeFor(GuestId) && !manualGuest.IsUsingNativeFor(HostId),
            "manual comparison with native winning still leaves the players on relay until explicitly chosen");
        Check(manualReport.Contains("测速完成") && manualReport.Contains("判定：")
              && manualReport.Contains("本次是 F8 手动测速，只报告结果，不会自动改路")
              && manualLogs.Any(x => x.Contains("仅报告结果、不自动改路")),
            "completed manual test labels its verdict as report-only and tells the player how to choose manually");
        string applyManual = manualHost.ForceNativeFromConsole();
        Check(applyManual.Contains("已请求立即切到原生 Steam P2P：1 名队友"),
            "after a manual test finds native better, explicit route p2p applies that choice");
        PumpUntil(() => manualHost.IsUsingNativeFor(GuestId) && manualGuest.IsUsingNativeFor(HostId),
            manualHost, manualGuest, manualHostReceived, manualGuestReceived, 4000, 5);
        Check(manualHost.IsUsingNativeFor(GuestId) && manualGuest.IsUsingNativeFor(HostId),
            "explicit route p2p after the report-only comparison completes the safe handoff");

        using var pure = RelayNode.Create(true, FreeUdpPort(), null, 0, Secret, _ => { });
        Check(pure.StartManualMeasurementFromConsole(0).Contains("当前不是自动选路模式")
              && pure.ForceNativeFromConsole().Contains("当前不是自动选路模式"),
            "pure relay mode rejects both F8 comparison and forced native switching");
        Check(pure.GetConsolePeerReport().Contains("自动选路=关（始终樱花）"),
            "pure relay mode status accurately reports auto routing is off");
        using var idle = RelayNode.CreateWithAutoRouting(true, FreeUdpPort(), null, 0, Secret, _ => { },
            new FakeNativeTransport(HostId), options);
        Check(idle.ForceNativeFromConsole().Contains("没有已握手的队友")
              && idle.StartManualMeasurementFromConsole(0).Contains("没有处于樱花中转且已握手的队友"),
            "host with no peers gets clear no-peer guidance for both relevant F8 actions");
    }

    private static int _proxySeq;
    private static int _abortProxySeq;

    private static void PumpUntilHandshake(RelayNode host, RelayNode guest,
        List<(ulong From, string Text)> hostReceived, List<(ulong From, string Text)> guestReceived)
    {
        PumpUntil(() => host.PeerCount >= 1 && guest.PeerCount >= 1, host, guest, hostReceived, guestReceived, 3000, 10);
        PumpPair(host, guest, hostReceived, guestReceived);
    }

    private static void PumpUntil(Func<bool> condition, RelayNode host, RelayNode guest,
        List<(ulong From, string Text)> hostReceived, List<(ulong From, string Text)> guestReceived,
        int timeoutMs, int sleepMs = 8)
    {
        var sw = Stopwatch.StartNew();
        do
        {
            PumpPair(host, guest, hostReceived, guestReceived);
            if (condition()) return;
            Thread.Sleep(sleepMs);
        } while (sw.ElapsedMilliseconds < timeoutMs);
        if (!condition()) throw new TimeoutException("Condition was not reached within " + timeoutMs + " ms");
    }

    private static void PumpPair(RelayNode host, RelayNode guest,
        List<(ulong From, string Text)> hostReceived, List<(ulong From, string Text)> guestReceived)
    {
        host.Pump(HostId, (from, data, len) => hostReceived.Add((from, Encoding.UTF8.GetString(data, 0, len))));
        guest.Pump(GuestId, (from, data, len) => guestReceived.Add((from, Encoding.UTF8.GetString(data, 0, len))));
    }

    private static int FreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint).Port;
    }

    private sealed class FakeNativeTransport : INativeP2PTransport
    {
        public readonly ulong LocalId;
        public readonly Dictionary<ulong, RelayNode> Nodes = new();
        public readonly List<(ulong Target, string Text, bool Reliable)> GameCalls = new();
        public bool DropEveryOtherOutgoingProbe;
        public int ProbeCalls;
        private int _probeCallIndex;

        public FakeNativeTransport(ulong localId) { LocalId = localId; }

        public bool SendProbe(ulong targetSteamId, byte[] data, int length)
        {
            ProbeCalls++;
            _probeCallIndex++;
            if (DropEveryOtherOutgoingProbe && _probeCallIndex % 2 == 0) return true;
            if (Nodes.TryGetValue(targetSteamId, out RelayNode target))
                target.HandleNativeProbePacket(LocalId, (byte[])data.Clone(), length);
            return true;
        }

        public bool SendGameData(ulong targetSteamId, byte[] data, int length, bool reliable)
        {
            GameCalls.Add((targetSteamId, Encoding.UTF8.GetString(data, 0, length), reliable));
            return true;
        }
    }

    /// <summary>Minimal lossy UDP relay used only to make one localhost path measurably lossy.</summary>
    private sealed class UdpLossProxy : IDisposable
    {
        private readonly Socket _socket;
        private readonly IPEndPoint _host = new(IPAddress.Loopback, 0);
        private readonly Func<bool, int, bool> _drop;
        private readonly Thread _thread;
        private volatile bool _running = true;
        private IPEndPoint _guest;
        private readonly int _hostPort;

        public UdpLossProxy(int listenPort, int hostPort, Func<bool, int, bool> drop)
        {
            _hostPort = hostPort;
            _host = new IPEndPoint(IPAddress.Loopback, hostPort);
            _drop = drop;
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, listenPort));
            _socket.ReceiveTimeout = 100;
            _thread = new Thread(Run) { IsBackground = true };
            _thread.Start();
        }

        private void Run()
        {
            byte[] buffer = new byte[2048];
            while (_running)
            {
                try
                {
                    EndPoint any = new IPEndPoint(IPAddress.Any, 0);
                    int n = _socket.ReceiveFrom(buffer, ref any);
                    IPEndPoint from = (IPEndPoint)any;
                    bool fromHost = from.Address.Equals(IPAddress.Loopback) && from.Port == _hostPort;
                    IPEndPoint destination;
                    if (fromHost) destination = _guest;
                    else { _guest = from; destination = _host; }
                    if (destination == null || n < 6) continue;
                    byte kind = buffer[5];
                    if (_drop(fromHost, kind)) continue;
                    _socket.SendTo(buffer, 0, n, SocketFlags.None, destination);
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut || ex.SocketErrorCode == SocketError.WouldBlock)
                {
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) when (!_running) { break; }
            }
        }

        public void Dispose()
        {
            _running = false;
            try { _socket.Close(); } catch { }
            try { _thread.Join(500); } catch { }
        }
    }
}
