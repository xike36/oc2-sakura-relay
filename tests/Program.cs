using System.Net;
using System.Net.Sockets;
using System.Text;
using OC2SakuraRelay;

namespace RelayCoreTests;

internal static class Program
{
    private const ulong HostId = 76561190000000001UL;
    private const ulong Guest1Id = 76561190000000002UL;
    private const ulong Guest2Id = 76561190000000003UL;
    private static readonly List<string> Logs = new();
    private static readonly List<(ulong From, string Text)> ReceivedHost = new();
    private static readonly List<(ulong From, string Text)> ReceivedGuest1 = new();
    private static readonly List<(ulong From, string Text)> ReceivedGuest2 = new();
    private static int _checks;

    private static void Check(bool ok, string what)
    {
        _checks++;
        if (!ok) throw new Exception("FAILED: " + what);
        Console.WriteLine("PASS " + what);
    }

    private static void Safe(string s) { lock (Logs) Logs.Add(s); }

    public static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        int hostPort = FreeUdpPort();
        string secret = "test-only-shared-secret-32-bytes";
        using RelayNode host = RelayNode.Create(true, hostPort, null, 0, secret, Safe);
        using RelayNode g1 = RelayNode.Create(false, 0, "127.0.0.1", hostPort, secret, Safe);
        using RelayNode g2 = RelayNode.Create(false, 0, "127.0.0.1", hostPort, secret, Safe);
        using RelayNode wrong = RelayNode.Create(false, 0, "127.0.0.1", hostPort, "wrong-secret-is-not-accepted", Safe);

        PumpAll(host, g1, g2, wrong, 15);
        if (host.PeerCount != 2) { lock (Logs) foreach (string line in Logs) Console.WriteLine("LOG " + line); }
        Check(host.PeerCount == 2, "host authenticates exactly the two valid guests");
        Check(g1.PeerCount == 2 && g2.PeerCount == 2, "each guest learns the host and the other guest from the authenticated peer list");

        byte[] hello = Encoding.UTF8.GetBytes("UNRELIABLE guest1->host 你好");
        Check(g1.TrySend(HostId, hello, hello.Length, false) == RelaySendOutcome.Sent, "guest1 routes unreliable data via tunnel once handshaken");
        PumpAll(host, g1, g2, wrong, 3);
        Check(ReceivedHost.Count == 1 && ReceivedHost[0].From == Guest1Id && ReceivedHost[0].Text == "UNRELIABLE guest1->host 你好", "host receives unreliable payload with original steam id");
        Check(host.PacketsForwarded == 0, "payload addressed to host is not forwarded");

        string reply = "native-layer reliable-equivalent host->guest1";
        byte[] rep = Encoding.UTF8.GetBytes(reply);
        Check(host.TrySend(Guest1Id, rep, rep.Length, true) == RelaySendOutcome.Sent, "host routes a reliable application message to guest1");
        PumpAll(host, g1, g2, wrong, 3);
        Check(ReceivedGuest1.Count == 1 && ReceivedGuest1[0].From == HostId && ReceivedGuest1[0].Text == reply, "guest1 receives host reliable payload");
        // Reliable traffic from guest1 to guest2 has to be forwarded by the host, and its ACK has to travel back.
        for (int i = 0; i < 40; i++)
        {
            byte[] msg = Encoding.UTF8.GetBytes("mesh-reliable-" + i + "-" + new string('x', i));
            RelaySendOutcome outcome = g1.TrySend(Guest2Id, msg, msg.Length, true);
            if (outcome != RelaySendOutcome.Sent)
            {
                Console.WriteLine("DEBUG g1.Pending(g2)=" + g1.PendingCountFor(Guest2Id) + " g1.PacketsSent=" + g1.PacketsSent + " g1.PacketsReceived=" + g1.PacketsReceived + " host.PacketsForwarded=" + host.PacketsForwarded + " g2.ReliableDelivered=" + g2.ReliableDelivered + " g2.PacketsReceived=" + g2.PacketsReceived + " g1.ReliableSent=" + g1.ReliableSent);
                Console.WriteLine("DEBUG g2.ReliableReceived=" + g2.ReliableReceived + " g2.AcksSent=" + g2.AcksSent + " g1.AcksReceived=" + g1.AcksReceived + " host.ReliableForwarded=" + host.ReliableForwarded + " host.AcksForwarded=" + host.AcksForwarded + " g2.PacketsRejected=" + g2.PacketsRejected + " host.PacketsRejected=" + host.PacketsRejected + " g1.PacketsRejected=" + g1.PacketsRejected + " g2.RejectReason=" + g2.LastRejectReason + " host.RejectReason=" + host.LastRejectReason + " g1.RejectReason=" + g1.LastRejectReason);
                lock (Logs) foreach (string line in Logs.TakeLast(30)) Console.WriteLine("LOG " + line);
            }
            Check(outcome == RelaySendOutcome.Sent, "reliable mesh send " + i + " accepted within window");
            PumpAll(host, g1, g2, wrong, 5); // allow the data and its ACK to make a full forwarding round trip
        }
        PumpAll(host, g1, g2, wrong, 12);
        Check(ReceivedGuest2.Count == 40 && ReceivedGuest2[0].Text.StartsWith("mesh-reliable-0-") && ReceivedGuest2[39].From == Guest1Id, "guest2 receives all 40 ordered reliable messages with guest1 as sender");
        Check(host.ReliableForwarded >= 40 && host.AcksForwarded >= 40 && g1.PendingCountFor(Guest2Id) == 0, "host relays guest-to-guest data and return ACKs, clearing guest1's window");

        // A burst much larger than the ACK window used to be rejected with Dropped. The excess
        // must stay queued and be released in order as cumulative ACKs open the window.
        int guest2BeforeBurst = ReceivedGuest2.Count;
        int burstCount = 100;
        for (int i = 0; i < burstCount; i++)
        {
            byte[] msg = Encoding.UTF8.GetBytes("burst-" + i + "-" + new string('q', i % 19));
            RelaySendOutcome outcome = g1.TrySend(Guest2Id, msg, msg.Length, true);
            if (outcome != RelaySendOutcome.Sent) Check(false, "burst message " + i + " must be queued, got " + outcome);
        }
        Check(g1.PendingCountFor(Guest2Id) == burstCount, "reliable burst beyond window is queued rather than dropped");
        PumpAll(host, g1, g2, wrong, 40);
        PumpAll(host, g1, g2, wrong, 20);
        bool burstOrdered = ReceivedGuest2.Count == guest2BeforeBurst + burstCount && g1.PendingCountFor(Guest2Id) == 0;
        for (int i = 0; i < burstCount && burstOrdered; i++)
        {
            string expectedPrefix = "burst-" + i + "-";
            var got = ReceivedGuest2[guest2BeforeBurst + i];
            if (got.From != Guest1Id || !got.Text.StartsWith(expectedPrefix, StringComparison.Ordinal)) burstOrdered = false;
        }
        Check(burstOrdered, "all 100 queued reliable messages arrive exactly once and in order after window advances");

        // Out-of-order/latency duplicates from retransmission must not deliver the same message twice.
        byte[] again = Encoding.UTF8.GetBytes("no duplicate delivery");
        Check(g1.TrySend(HostId, again, again.Length, true) == RelaySendOutcome.Sent, "send reliable packet then delay delivery");
        Thread.Sleep(900); // Do not pump guest1: its retransmit timer fires on next Pump.
        g1.Pump(Guest1Id, (from, data, len) => ReceivedGuest1.Add((from, Encoding.UTF8.GetString(data, 0, len))));
        host.Pump(HostId, HostCallback);
        host.Pump(HostId, HostCallback);
        host.Pump(HostId, HostCallback);
        PumpAll(host, g1, g2, wrong, 8);
        Check(ReceivedHost.Count(x => x.Text == "no duplicate delivery") == 1, "retransmitted/duplicate reliable packet is delivered exactly once");

        // Wrong secret must fail closed (native path), never join or cause the host to relay for it.
        int oldPeerCount = host.PeerCount;
        byte[] nope = new byte[] { 1, 2, 3 };
        Check(wrong.TrySend(HostId, nope, nope.Length, false) == RelaySendOutcome.PassThrough, "wrong-secret guest falls back to native Steam");
        PumpAll(host, g1, g2, wrong, 5);
        Check(host.PeerCount == oldPeerCount && host.PacketsRejected > 0, "host rejects wrong-secret packets");

        // A lobby reopen is only a game-session boundary: the pre-warmed tunnel stays authenticated,
        // so the first JoinRequest after joining can use it without mixing native and relay paths.
        int peersBeforeWarmReopen = host.PeerCount;
        g1.OnSessionOpened();
        host.OnSessionOpened();
        Check(host.PeerCount == peersBeforeWarmReopen && g1.PeerCount == 2, "opening a new lobby preserves pre-warmed authenticated peers");
        byte[] afterWarmReopen = Encoding.UTF8.GetBytes("first reliable message after warm session reopen");
        Check(g1.TrySend(HostId, afterWarmReopen, afterWarmReopen.Length, true) == RelaySendOutcome.Sent, "guest can use the warm tunnel immediately in a reopened session");
        PumpAll(host, g1, g2, wrong, 6);
        Check(ReceivedHost.Any(x => x.From == Guest1Id && x.Text == "first reliable message after warm session reopen"), "host receives reliable data after lobby reopen without another handshake");
        g1.OnSessionClosed();
        host.OnSessionClosed();
        Check(host.PeerCount == peersBeforeWarmReopen && g1.PeerCount == 2, "closing a lobby keeps the authenticated tunnel warm");
        byte[] afterWarmClose = Encoding.UTF8.GetBytes("reliable message after lobby close");
        Check(g1.TrySend(HostId, afterWarmClose, afterWarmClose.Length, true) == RelaySendOutcome.Sent, "messages still drain and retry after lobby close");
        PumpAll(host, g1, g2, wrong, 6);
        Check(ReceivedHost.Any(x => x.From == Guest1Id && x.Text == "reliable message after lobby close"), "host receives reliable data sent after lobby close");

        // Host restart with a new epoch must make guests reset both relay streams.
        host.Dispose();
        using (RelayNode host2 = RelayNode.Create(true, hostPort, null, 0, secret, Safe))
        {
            PumpAll(host2, g1, g2, wrong, 80); // more than one 750 ms Hello interval
            Check(host2.PeerCount == 2, "restarted host relearns both guests after they re-handshake");
            byte[] afterHostRestart = Encoding.UTF8.GetBytes("host restarted and resynchronised");
            Check(g1.TrySend(HostId, afterHostRestart, afterHostRestart.Length, true) == RelaySendOutcome.Sent, "guest sends to restarted host after rehandshake");
            PumpAll(host2, g1, g2, wrong, 5);
            Check(ReceivedHost.Any(x => x.Text == "host restarted and resynchronised"), "restarted host receives data from guest whose reliable sequence was reset");
        }

        Check(host.PacketsRejected > 0, "tampered/malformed packets counted as rejected");
        Console.WriteLine();
        Console.WriteLine("ALL " + _checks + " CHECKS PASSED");
        Console.WriteLine("--- captured relay log (last run) ---");
        lock (Logs) foreach (string line in Logs.TakeLast(24)) Console.WriteLine(line);
        return 0;
    }

    private static void HostCallback(ulong from, byte[] data, int len) => ReceivedHost.Add((from, Encoding.UTF8.GetString(data, 0, len)));

    private static void PumpAll(RelayNode host, RelayNode g1, RelayNode g2, RelayNode wrong, int rounds)
    {
        for (int i = 0; i < rounds; i++)
        {
            g1.Pump(Guest1Id, (from, data, len) => ReceivedGuest1.Add((from, Encoding.UTF8.GetString(data, 0, len))));
            g2.Pump(Guest2Id, (from, data, len) => ReceivedGuest2.Add((from, Encoding.UTF8.GetString(data, 0, len))));
            wrong.Pump(999999999UL, (_, _, _) => { });
            host.Pump(HostId, HostCallback);
            Thread.Sleep(12);
        }
    }

    private static int FreeUdpPort()
    {
        using Socket s = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)s.LocalEndPoint).Port;
    }
}
