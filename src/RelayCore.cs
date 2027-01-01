using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace OC2SakuraRelay
{
    public enum RelaySendOutcome
    {
        PassThrough,
        Sent,
        Dropped
    }

    /// <summary>
    /// Small, game-agnostic UDP relay node. The host listens once; guests send to the host's
    /// Sakura public endpoint. Every datagram is authenticated and carries its original SteamID.
    /// Reliable application messages get an ordered ARQ layer on top of UDP.
    /// </summary>
    public sealed class RelayNode : IDisposable
    {
        private const int HeaderSize = 32;
        private const int MacSize = 32;
        private const int MaxPayload = 1400;
        private const int MaxAppData = 1024;
        private const int ReliableHeaderSize = 12;
        private const int ReliableWindow = 32;
        private const int MaxReliableQueue = 4096;
        private const int MaxDatagramsPerPump = 512;
        private const int HelloIntervalMs = 750;
        private const int InitialRetryMs = 250;
        private const int MaxRetryMs = 2000;
        private const int NativeProbeSize = 20;
        private const byte NativeProbePing = 1;
        private const byte NativeProbePong = 2;
        private static readonly byte[] NativeProbeMagic = new byte[] { (byte)'O', (byte)'C', (byte)'2', (byte)'R', (byte)'Q', (byte)'P', (byte)'0', (byte)'1' };

        private enum Kind : byte
        {
            Hello = 1,
            HelloAck = 2,
            PeerList = 3,
            DataUnreliable = 4,
            DataReliable = 5,
            Ack = 6,
            RelayPing = 7,
            RelayPong = 8,
            RoutePrepare = 9,
            RouteReady = 10,
            RouteCommit = 11,
            RouteAck = 12,
            RouteDone = 13,
            RouteAbort = 14
        }

        private enum RoutePhase
        {
            Relay,
            HostWaitingReady,
            HostCommitting,
            GuestHolding,
            GuestSwitched,
            Native
        }

        private sealed class PendingPacket
        {
            public uint Sequence;
            public byte[] Data;
            public int Length;
            public long NextRetryMs;
            public int RetryMs;
            public int Attempts;
        }

        private sealed class Peer
        {
            public ulong Id;
            public bool HasEpoch;
            public uint RemoteEpoch;
            public IPEndPoint RemoteEndPoint;
            public long LastSeenMs;

            // Outgoing ordered-reliable stream to this peer.
            public uint NextSequence;
            public uint SendBase;
            public readonly Dictionary<uint, PendingPacket> Pending = new Dictionary<uint, PendingPacket>();

            // Incoming ordered-reliable stream from this peer.
            public uint ReceiveNext;
            public readonly bool[] Received = new bool[ReliableWindow];
            public readonly byte[][] ReceivedData = new byte[ReliableWindow][];
            public long LastAckMs;
            public bool LoggedTraffic;

            // Initial path-quality measurement (host driven).
            public readonly PathProbeWindow Probes = new PathProbeWindow();
            public double NextProgressLogMs;

            // Relay <-> native handoff. Reliable messages are temporarily held while the old
            // relay stream drains, then flushed through native Steam in order.
            public RoutePhase Phase = RoutePhase.Relay;
            public uint RouteToken;
            public double NextRouteControlMs;
            public double SwitchStartedMs;
            public double RouteAckUntilMs;
            public double RouteDoneUntilMs;
            public double RouteAbortNotifyUntilMs;
            public readonly List<byte[]> HeldReliable = new List<byte[]>();
            public bool ConsoleForcedNative;
            public bool ManualMeasurement;
        }

        private readonly bool _isHost;
        private readonly string _secret;
        private readonly Action<string> _log;
        private readonly int _listenPort;
        private readonly string _tunnelHostName;
        private readonly int _tunnelPort;
        private readonly INativeP2PTransport _native;
        private readonly RelayAutoRouteOptions _autoOptions;
        private readonly bool _autoRouting;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly HMACSHA256 _hmac;
        private readonly Dictionary<ulong, Peer> _peers = new Dictionary<ulong, Peer>();
        private readonly byte[] _receiveBuffer = new byte[2048];
        private Socket _socket;
        private IPEndPoint _tunnelEndPoint;
        private IPAddress _tunnelAddress;
        private ulong _localSteamId;
        private ulong _hostSteamId;
        private uint _localEpoch;
        private uint _routeTokenCounter;
        private long _lastHelloSentMs = -HelloIntervalMs;
        private long _lastResolveAttemptMs = -10000;
        private long _lastSocketErrorLogMs = -10000;
        private bool _helloAcknowledged;
        private bool _disposed;
        private bool _peerListDirty;
        private bool _loggedFirstData;

        // Diagnostics (also useful to the loopback tests).
        public long PacketsSent { get; private set; }
        public long PacketsReceived { get; private set; }
        public long PacketsForwarded { get; private set; }
        public long PacketsRejected { get; private set; }
        public long ReliableSent { get; private set; }
        public long ReliableDelivered { get; private set; }
        public long DuplicatesDropped { get; private set; }
        public bool IsHost { get { return _isHost; } }
        public int PeerCount { get { return _peers.Count; } }
        public bool HasTunnelEndpoint { get { return _tunnelEndPoint != null; } }
        public int PendingCountFor(ulong peerId) { Peer p; return _peers.TryGetValue(peerId, out p) ? p.Pending.Count : -1; }
        public long AcksSent { get; private set; }
        public long AcksReceived { get; private set; }
        public long ReliableReceived { get; private set; }
        public long ReliableForwarded { get; private set; }
        public long AcksForwarded { get; private set; }
        public string LastRejectReason { get; private set; } = "";
        public bool AutoRoutingEnabled { get { return _autoRouting; } }
        public long NativeHeldReliableSent { get; private set; }
        public long NativeProbeRequestsReceived { get; private set; }
        public long NativeProbeRepliesSent { get; private set; }
        public long RelayProbeRequestsReceived { get; private set; }
        public long RelayProbeRepliesSent { get; private set; }

        private RelayNode(bool isHost, int listenPort, string tunnelHostName, int tunnelPort, string secret, Action<string> log,
            INativeP2PTransport native, RelayAutoRouteOptions autoOptions)
        {
            _isHost = isHost;
            _listenPort = listenPort;
            _tunnelHostName = tunnelHostName;
            _tunnelPort = tunnelPort;
            _secret = secret;
            _log = log ?? delegate { };
            _native = native;
            _autoRouting = native != null && autoOptions != null;
            if (_autoRouting)
            {
                _autoOptions = new RelayAutoRouteOptions
                {
                    MeasureMilliseconds = Math.Max(100, autoOptions.MeasureMilliseconds),
                    ProbeIntervalMilliseconds = Math.Max(10, autoOptions.ProbeIntervalMilliseconds),
                    ProbeTimeoutMilliseconds = Math.Max(20, autoOptions.ProbeTimeoutMilliseconds),
                    ControlIntervalMilliseconds = Math.Max(10, autoOptions.ControlIntervalMilliseconds),
                    SwitchTimeoutMilliseconds = Math.Max(50, autoOptions.SwitchTimeoutMilliseconds)
                };
            }
            _hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
            _localEpoch = NewEpoch();

            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _socket.Blocking = false;
            try { _socket.ReceiveBufferSize = 256 * 1024; } catch { }
            try { _socket.SendBufferSize = 256 * 1024; } catch { }

            if (isHost)
            {
                // Sakura's frpc runs on this PC and forwards the tunnel to 127.0.0.1. Listening
                // only on loopback avoids exposing the relay to the LAN or triggering a firewall
                // prompt. The tunnel's local target must therefore be 127.0.0.1 (not the LAN IP).
                _socket.Bind(new IPEndPoint(IPAddress.Loopback, listenPort));
                _log("主机中转已监听本机 UDP 端口 " + listenPort + "；请让樱花 UDP 隧道的本地地址填 127.0.0.1、本地端口填 " + listenPort + "。");
            }
            else
            {
                _socket.Bind(new IPEndPoint(IPAddress.Any, 0));
                _log("加入方中转已启动，目标为 " + tunnelHostName + ":" + tunnelPort + "。");
                TryResolveTunnel(true);
            }
        }

        /// <summary>Creates a host or guest node. Throws SocketException if the local UDP port cannot be bound.</summary>
        public static RelayNode Create(bool isHost, int listenPort, string tunnelHostName, int tunnelPort, string secret, Action<string> log)
        {
            return new RelayNode(isHost, listenPort, tunnelHostName, tunnelPort, secret, log, null, null);
        }

        /// <summary>
        /// Creates a node with host-driven two-path measurement and automatic handoff to native
        /// Steam P2P when it has a lower loss rate (or equal loss and lower average RTT).
        /// </summary>
        public static RelayNode CreateWithAutoRouting(bool isHost, int listenPort, string tunnelHostName, int tunnelPort,
            string secret, Action<string> log, INativeP2PTransport native, RelayAutoRouteOptions options)
        {
            if (native == null) throw new ArgumentNullException("native");
            if (options == null) throw new ArgumentNullException("options");
            return new RelayNode(isHost, listenPort, tunnelHostName, tunnelPort, secret, log, native, options);
        }

        public RelayPathSummary GetProbeSummary(ulong peerId, RelayPathKind path)
        {
            Peer peer;
            if (!_peers.TryGetValue(peerId, out peer) || !peer.Probes.Started) return null;
            return peer.Probes.GetSummary(path);
        }

        public bool IsUsingNativeFor(ulong peerId)
        {
            Peer peer;
            if (!_peers.TryGetValue(peerId, out peer)) return false;
            if (_isHost) return peer.Phase == RoutePhase.Native;
            return peerId == _hostSteamId && (peer.Phase == RoutePhase.GuestSwitched || peer.Phase == RoutePhase.Native);
        }

        public bool IsProbeMeasurementComplete(ulong peerId)
        {
            Peer peer;
            return _peers.TryGetValue(peerId, out peer) && peer.Probes.Finalized;
        }

        /// <summary>F8 command: immediately restart the two-path comparison with all relay peers.</summary>
        public string StartManualMeasurementFromConsole(int seconds)
        {
            if (_disposed) return "中转节点已停止，无法测速。";
            if (!_isHost) return "只有主机能发起双路测速。加入者请让主机输入 /oc2r test。";
            if (!_autoRouting) return "当前不是自动选路模式，无法对比 P2P 与樱花。请双方先输入 /oc2r route auto，等待重新握手后再试。";
            int measureMs = seconds > 0 ? seconds * 1000 : _autoOptions.MeasureMilliseconds;
            measureMs = Math.Max(1000, measureMs);
            double nowMs = _clock.Elapsed.TotalMilliseconds;
            int started = 0;
            List<Peer> peers = new List<Peer>(_peers.Values);
            for (int i = 0; i < peers.Count; i++)
            {
                Peer peer = peers[i];
                if (peer.Phase != RoutePhase.Relay) continue;
                peer.RouteAbortNotifyUntilMs = 0;
                peer.NextRouteControlMs = 0;
                peer.ConsoleForcedNative = false;
                peer.ManualMeasurement = true;
                peer.Probes.Begin(nowMs, measureMs, _autoOptions.ProbeIntervalMilliseconds);
                peer.NextProgressLogMs = nowMs + Math.Max(1000, measureMs / 4.0);
                _log("F8 手动测速：开始与 SteamID " + peer.Id + " 对比樱花中转和原生 Steam P2P；约 "
                    + (measureMs / 1000) + " 秒，每路约 "
                    + Math.Max(1, measureMs / Math.Max(1, _autoOptions.ProbeIntervalMilliseconds)) + " 个探测。");
                started++;
            }
            if (started == 0)
                return "没有处于樱花中转且已握手的队友可供测速。请先让队友加入；若正在交接，请等交接结束。";
            return "已开始手动测速：" + started + " 名队友，约 " + (measureMs / 1000) + " 秒。请输入 /oc2r status 查看进度与结果。";
        }

        /// <summary>
        /// F8 command: ask the existing lossless drain/handshake state machine to move immediately
        /// from relay to native P2P, without waiting for the measurement conclusion. This does not
        /// test reachability; the caller must surface the disconnect risk when P2P is unavailable.
        /// </summary>
        public string ForceNativeFromConsole()
        {
            if (_disposed) return "中转节点已停止，无法切换路径。";
            if (!_isHost) return "只有主机能切换到原生 Steam P2P。加入者需要主机操作。";
            if (!_autoRouting) return "当前不是自动选路模式，不能安全切到原生 P2P。请双方先输入 /oc2r route auto，等待重新握手后再试。";
            double nowMs = _clock.Elapsed.TotalMilliseconds;
            int started = 0;
            int already = 0;
            int busy = 0;
            List<Peer> peers = new List<Peer>(_peers.Values);
            for (int i = 0; i < peers.Count; i++)
            {
                Peer peer = peers[i];
                if (peer.Phase == RoutePhase.Native) { already++; continue; }
                if (peer.Phase != RoutePhase.Relay) { busy++; continue; }
                if (peer.Probes.Started) peer.Probes.MarkFinalized();
                peer.Phase = RoutePhase.HostWaitingReady;
                peer.RouteToken = NextRouteToken();
                peer.SwitchStartedMs = nowMs;
                peer.NextRouteControlMs = nowMs;
                peer.RouteAbortNotifyUntilMs = 0;
                peer.ConsoleForcedNative = true;
                _log("F8 手动选择原生 Steam P2P：正在与 SteamID " + peer.Id + " 排空樱花可靠队列并安全交接。");
                started++;
            }
            if (started == 0)
            {
                if (already > 0 && busy == 0) return "所有已握手队友都已使用原生 Steam P2P，无需切换。";
                if (busy > 0) return "当前队友的路径正在交接中，请稍候查看 /oc2r status。";
                return "没有已握手的队友可切换。请先让队友加入。";
            }
            string msg = "已请求立即切到原生 Steam P2P：" + started + " 名队友开始安全交接。";
            if (already > 0) msg += "另有 " + already + " 名已在原生路径。";
            if (busy > 0) msg += "另有 " + busy + " 名正在切换，本次未重复触发。";
            return msg + "此操作不等待测速结论；若原生 P2P 实际不通，本局可能掉线，超时后会自动回退樱花（新数据可能重发）。需要恢复自动选路可另开一局或输入 /oc2r route auto。";
        }

        /// <summary>Read-only textual snapshot for the F8 overlay and automated loopback checks.</summary>
        public string GetConsolePeerReport()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("中转节点：正在运行；角色=").Append(_isHost ? "主机" : "加入者")
                .Append("；自动选路=").Append(_autoRouting ? "开" : "关（始终樱花）").Append("。\r\n");
            if (_peers.Count == 0)
            {
                sb.Append(_isHost
                    ? "已握手队友：0 名。请让队友用 /oc2r join 连接；收到首条游戏数据后会自动开始测速，主机也可用 /oc2r test 立即启动。"
                    : "尚未完成樱花握手。请检查服务器地址、共享口令、樱花隧道是否在线，以及双方 AutoSelect 是否一致。");
                return sb.ToString();
            }
            foreach (Peer peer in _peers.Values)
            {
                sb.Append("SteamID ").Append(peer.Id).Append("：").Append(RoutePhaseText(peer.Phase)).Append("。\r\n");
                if (peer.Phase == RoutePhase.HostWaitingReady)
                {
                    sb.Append("  正在切换到原生 P2P：等待加入方排空中转队列。\r\n");
                    continue;
                }
                if (peer.Phase == RoutePhase.HostCommitting)
                {
                    sb.Append("  正在切换到原生 P2P：等待加入方确认。\r\n");
                    continue;
                }
                if (peer.Phase == RoutePhase.GuestHolding)
                {
                    sb.Append("  正在等待主机确认切换，确认前新可靠数据仍暂存。\r\n");
                    continue;
                }
                if (!_autoRouting)
                {
                    sb.Append("  此模式不进行双路测速；路径固定为樱花中转。\r\n");
                    continue;
                }
                if (!_isHost)
                {
                    sb.Append("  测速由主机驱动与判定，加入者只显示当前路径；详细丢包/RTT 请在主机 F8 或日志查看。\r\n");
                    continue;
                }
                if (!peer.Probes.Started)
                {
                    sb.Append(peer.Phase == RoutePhase.Native
                        ? "  未经测速即手动切换到了原生 P2P。\r\n"
                        : "  测速尚未开始：收到首条游戏数据后自动开始，或输入 /oc2r test 立即启动。\r\n");
                    continue;
                }
                RelayPathSummary relay = peer.Probes.GetSummary(RelayPathKind.SakuraRelay);
                RelayPathSummary native = peer.Probes.GetSummary(RelayPathKind.NativeSteamP2P);
                if (peer.ConsoleForcedNative)
                {
                    sb.Append("  这是 F8 手动强制切换，没有等待测速结论。");
                    sb.Append(peer.Phase == RoutePhase.Native || peer.Phase == RoutePhase.GuestSwitched
                        ? "当前已在原生 Steam P2P 路径。"
                        : "当前仍在樱花中转（强制切换尚未开始、正在进行或已回退）。");
                    if (peer.Probes.Started)
                    {
                        sb.Append("当时已收集的样本（可能不完整）：樱花中转=").Append(relay.ToDisplayString())
                            .Append("；原生 Steam P2P=").Append(native.ToDisplayString()).Append("。\r\n");
                    }
                    else sb.Append("\r\n");
                    continue;
                }
                if (!peer.Probes.Finalized)
                {
                    int window = Math.Max(1, peer.Probes.WindowMilliseconds);
                    double elapsed = _clock.Elapsed.TotalMilliseconds - peer.Probes.StartMs;
                    int percent = Math.Max(0, Math.Min(100, (int)(elapsed * 100.0 / window)));
                    sb.Append("  测速进行中：约 ").Append(percent).Append("%（尚未决定）。\r\n");
                    sb.Append("    樱花中转：").Append(relay.ToDisplayString()).Append("。\r\n");
                    sb.Append("    原生 Steam P2P：").Append(native.ToDisplayString()).Append("。\r\n");
                }
                else
                {
                    string reason;
                    RelayPathPolicy.Choose(relay, native, out reason);
                    sb.Append("  测速完成。樱花中转：").Append(relay.ToDisplayString()).Append("。\r\n");
                    sb.Append("  原生 Steam P2P：").Append(native.ToDisplayString()).Append("。\r\n");
                    sb.Append("  判定：").Append(reason).Append("。\r\n");
                    if (peer.Phase == RoutePhase.Relay && peer.ManualMeasurement)
                        sb.Append("  本次是 F8 手动测速，只报告结果，不会自动改路；请用 /oc2r route sakura 或 /oc2r route p2p 手动选择。\r\n");
                    else if (peer.Phase == RoutePhase.Relay)
                        sb.Append("  当前仍为樱花中转（尚未开始切换，或交接失败后已回退；详情看日志）。\r\n");
                }
            }
            return sb.ToString();
        }

        private string RoutePhaseText(RoutePhase phase)
        {
            switch (phase)
            {
                case RoutePhase.Relay: return "樱花中转";
                case RoutePhase.HostWaitingReady: return "主机等待原生交接就绪";
                case RoutePhase.HostCommitting: return "主机等待原生交接确认";
                case RoutePhase.GuestHolding: return "加入方暂存新可靠数据并等待确认";
                case RoutePhase.GuestSwitched: return "原生 Steam P2P（加入方已切换）";
                case RoutePhase.Native: return "原生 Steam P2P（已切换完成）";
                default: return phase.ToString();
            }
        }

        public int HeldReliableCountFor(ulong peerId)
        {
            Peer peer;
            return _peers.TryGetValue(peerId, out peer) ? peer.HeldReliable.Count : 0;
        }

        public void OnSessionOpened()
        {
            if (_disposed) return;
            // Deliberately keep the authenticated peers and reliable streams. The node pre-handshakes
            // from game startup, so the first game message in a newly joined lobby can use the relay
            // immediately instead of waiting for Hello to complete and mixing two transport paths.
            if (_autoRouting) ResetAllAutoPeers();
            _log("新的联机会话：沿用已认证的中转成员" + (_helloAcknowledged || _isHost ? "" : "（隧道握手尚未完成，期间自动使用原生 Steam）") + "。");
        }

        public void OnSessionClosed()
        {
            if (_disposed) return;
            // Keep the relay warm for a quick rejoin. Unacknowledged messages are still drained or
            // retried by Pump; the game layer owns the lifetime of each lobby/session.
            if (_autoRouting) ResetAllAutoPeers();
            _log("联机会话关闭；保留中转预热状态，游戏仍可继续使用原生 Steam。");
        }

        private static uint NewEpoch()
        {
            byte[] b = new byte[4];
            RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider();
            rng.GetBytes(b);
            uint n = ReadU32(b, 0);
            return n == 0 ? 1u : n;
        }

        private bool TryResolveTunnel(bool forceLog)
        {
            if (_isHost) return false;
            long now = _clock.ElapsedMilliseconds;
            if (!forceLog && now - _lastResolveAttemptMs < 5000) return _tunnelEndPoint != null;
            _lastResolveAttemptMs = now;
            try
            {
                IPAddress[] addresses = Dns.GetHostAddresses(_tunnelHostName);
                IPAddress chosen = null;
                for (int i = 0; i < addresses.Length; i++)
                {
                    if (addresses[i].AddressFamily == AddressFamily.InterNetwork) { chosen = addresses[i]; break; }
                }
                if (chosen == null)
                {
                    _log("樱花隧道地址没有 IPv4 记录：" + _tunnelHostName + "。将回退原生 Steam。");
                    return false;
                }
                if (_tunnelEndPoint == null || !chosen.Equals(_tunnelAddress))
                {
                    _tunnelAddress = chosen;
                    _tunnelEndPoint = new IPEndPoint(chosen, _tunnelPort);
                    _log("樱花隧道地址已解析：" + _tunnelHostName + " → " + chosen + ":" + _tunnelPort);
                }
                return true;
            }
            catch (Exception ex)
            {
                if (forceLog || _tunnelEndPoint == null)
                    _log("暂时无法解析樱花隧道地址 " + _tunnelHostName + "：" + ex.Message + "。稍后重试；期间使用原生 Steam。");
                return false;
            }
        }

        /// <summary>Drives handshakes, socket reads and retransmissions. Must be called on the Unity main thread.</summary>
        public void Pump(ulong localSteamId, Action<ulong, byte[], int> deliver)
        {
            if (_disposed || localSteamId == 0) return;
            _localSteamId = localSteamId;
            long now = _clock.ElapsedMilliseconds;

            if (!_isHost)
            {
                if (!TryResolveTunnel(false)) return;
                if (now - _lastHelloSentMs >= HelloIntervalMs)
                {
                    _lastHelloSentMs = now;
                    SendHello();
                }
            }

            int processed = 0;
            while (processed < MaxDatagramsPerPump)
            {
                int available;
                try { available = _socket.Available; }
                catch (Exception ex) { LogSocketError("Available", ex); break; }
                if (available <= 0) break;
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int length;
                try { length = _socket.ReceiveFrom(_receiveBuffer, ref from); }
                catch (SocketException ex)
                {
                    if (ex.SocketErrorCode != SocketError.WouldBlock) LogSocketError("ReceiveFrom", ex);
                    break;
                }
                catch (Exception ex) { LogSocketError("ReceiveFrom", ex); break; }
                processed++;
                PacketsReceived++;
                try { HandleDatagram(_receiveBuffer, length, (IPEndPoint)from, deliver); }
                catch (Exception ex) { _log("处理中转数据包时出错（已忽略该包）：" + ex.GetType().Name + ": " + ex.Message); }
            }

            ServiceRetries(now);
            if (_autoRouting) ServiceAutoRouting(_clock.Elapsed.TotalMilliseconds, now);

            if (_isHost && _peerListDirty)
            {
                _peerListDirty = false;
                SendPeerListToAll();
            }
        }

        private void SendHello()
        {
            if (_localSteamId == 0 || _tunnelEndPoint == null) return;
            byte[] packet = BuildPacket(Kind.Hello, 0UL, _localEpoch, null, 0, 0);
            if (packet != null) SendRaw(packet, _tunnelEndPoint);
        }

        private void SendHelloAck(Peer peer)
        {
            byte[] packet = BuildPacket(Kind.HelloAck, peer.Id, _localEpoch, null, 0, 0);
            if (packet != null) SendRaw(packet, peer.RemoteEndPoint);
        }

        private void SendPeerListToAll()
        {
            if (!_isHost || _localSteamId == 0) return;
            List<Peer> snapshot = new List<Peer>(_peers.Values);
            if (snapshot.Count == 0) return;
            byte[] payload = new byte[1 + snapshot.Count * 8];
            payload[0] = (byte)snapshot.Count;
            for (int i = 0; i < snapshot.Count; i++) WriteU64(payload, 1 + i * 8, snapshot[i].Id);
            for (int i = 0; i < snapshot.Count; i++)
            {
                byte[] packet = BuildPacket(Kind.PeerList, snapshot[i].Id, _localEpoch, payload, 0, payload.Length);
                if (packet != null) SendRaw(packet, snapshot[i].RemoteEndPoint);
            }
        }

        private void SendAck(Peer peer)
        {
            byte[] payload = new byte[8];
            WriteU32(payload, 0, peer.ReceiveNext);
            WriteU32(payload, 4, AckBits(peer));
            byte[] packet = BuildPacket(Kind.Ack, peer.Id, _localEpoch, payload, 0, payload.Length);
            if (packet != null) { AcksSent++; SendRaw(packet, EndPointFor(peer)); }
        }

        private IPEndPoint EndPointFor(Peer peer)
        {
            if (_isHost) return peer.RemoteEndPoint;
            return _tunnelEndPoint;
        }

        /// <summary>Sends application bytes, or returns PassThrough when the peer has not joined the relay.</summary>
        public RelaySendOutcome TrySend(ulong targetSteamId, byte[] data, int dataSize, bool reliable)
        {
            if (_disposed || _localSteamId == 0 || targetSteamId == 0 || targetSteamId == _localSteamId) return RelaySendOutcome.PassThrough;
            if (data == null || dataSize <= 0 || dataSize > MaxAppData || dataSize > data.Length) return RelaySendOutcome.PassThrough;
            Peer peer;
            if (!_peers.TryGetValue(targetSteamId, out peer)) return RelaySendOutcome.PassThrough;
            if (!_isHost && _tunnelEndPoint == null) return RelaySendOutcome.PassThrough;
            if (_autoRouting && _isHost) ActivateAutoMeasurement(peer, _clock.Elapsed.TotalMilliseconds);

            if (_autoRouting && (_isHost || targetSteamId == _hostSteamId))
            {
                bool guestOnNative = !_isHost && (peer.Phase == RoutePhase.GuestSwitched || peer.Phase == RoutePhase.Native);
                bool hostOnNative = _isHost && peer.Phase == RoutePhase.Native;
                if (hostOnNative || guestOnNative)
                {
                    if (!reliable) return RelaySendOutcome.PassThrough;
                    if (peer.HeldReliable.Count == 0) return RelaySendOutcome.PassThrough;
                    if (!HoldReliable(peer, data, dataSize)) return RelaySendOutcome.Dropped;
                    FlushHeldNative(peer);
                    return RelaySendOutcome.Sent;
                }

                bool switching = peer.Phase == RoutePhase.HostWaitingReady || peer.Phase == RoutePhase.HostCommitting
                    || peer.Phase == RoutePhase.GuestHolding;
                if (reliable && (switching || peer.HeldReliable.Count > 0))
                {
                    if (!HoldReliable(peer, data, dataSize)) return RelaySendOutcome.Dropped;
                    if (peer.Phase == RoutePhase.Relay) FlushHeldViaRelay(peer, _clock.ElapsedMilliseconds);
                    return RelaySendOutcome.Sent;
                }
            }

            if (reliable)
            {
                if (!EnqueueReliable(peer, data, dataSize)) return RelaySendOutcome.Dropped;
            }
            else
            {
                byte[] packet = BuildPacket(Kind.DataUnreliable, peer.Id, _localEpoch, data, 0, dataSize);
                if (packet == null) return RelaySendOutcome.Dropped;
                SendRaw(packet, EndPointFor(peer));
            }

            if (!peer.LoggedTraffic)
            {
                peer.LoggedTraffic = true;
                _log("开始经中转与 SteamID " + peer.Id + " 传输游戏数据（" + (reliable ? "可靠" : "不可靠") + "通道）。");
            }
            return RelaySendOutcome.Sent;
        }

        private bool EnqueueReliable(Peer peer, byte[] data, int dataSize)
        {
            if (peer.Pending.Count >= MaxReliableQueue) return false;
            PendingPacket pending = new PendingPacket();
            pending.Sequence = peer.NextSequence++;
            pending.Data = new byte[dataSize];
            Buffer.BlockCopy(data, 0, pending.Data, 0, dataSize);
            pending.Length = dataSize;
            pending.RetryMs = InitialRetryMs;
            // Attempts stays zero until the packet enters the send window. Messages beyond the
            // window are reliably queued here and released in sequence as ACKs advance SendBase.
            pending.NextRetryMs = 0;
            peer.Pending[pending.Sequence] = pending;
            ServiceReliable(peer, _clock.ElapsedMilliseconds);
            ReliableSent++;
            return true;
        }

        private void SendReliable(Peer peer, PendingPacket pending, long now)
        {
            int payloadLength = ReliableHeaderSize + pending.Length;
            byte[] payload = new byte[payloadLength];
            WriteU32(payload, 0, peer.ReceiveNext);
            WriteU32(payload, 4, AckBits(peer));
            WriteU32(payload, 8, pending.Sequence);
            Buffer.BlockCopy(pending.Data, 0, payload, ReliableHeaderSize, pending.Length);
            byte[] packet = BuildPacket(Kind.DataReliable, peer.Id, _localEpoch, payload, 0, payloadLength);
            if (packet != null)
            {
                SendRaw(packet, EndPointFor(peer));
                pending.Attempts++;
            }
            pending.NextRetryMs = now + pending.RetryMs;
            if (pending.RetryMs < MaxRetryMs) pending.RetryMs = Math.Min(MaxRetryMs, pending.RetryMs * 2);
        }

        private void ServiceRetries(long now)
        {
            if (_peers.Count == 0) return;
            List<Peer> peers = new List<Peer>(_peers.Values);
            for (int i = 0; i < peers.Count; i++)
                ServiceReliable(peers[i], now);
        }

        /// <summary>
        /// Sends unqueued messages in sequence order while they fit the ACK window, and retries
        /// unacknowledged messages whose timer has expired. The working set is bounded by the
        /// window (32); messages beyond it stay queued in Pending until SendBase advances.
        /// </summary>
        private void ServiceReliable(Peer peer, long now)
        {
            if (_disposed || peer.Pending.Count == 0) return;
            if (!_isHost && _tunnelEndPoint == null) return;
            uint windowEnd = peer.SendBase + ReliableWindow;
            for (uint seq = peer.SendBase; seq < peer.NextSequence && seq < windowEnd; seq++)
            {
                PendingPacket p;
                if (!peer.Pending.TryGetValue(seq, out p)) continue;
                if (p.Attempts == 0 || now >= p.NextRetryMs)
                {
                    SendReliable(peer, p, now);
                }
            }
        }

        private byte[] BuildPacket(Kind kind, ulong targetId, uint epoch, byte[] payload, int payloadOffset, int payloadLength)
        {
            if (payloadLength < 0 || payloadLength > MaxPayload) return null;
            int total = HeaderSize + payloadLength + MacSize;
            byte[] packet = new byte[total];
            packet[0] = (byte)'O'; packet[1] = (byte)'C'; packet[2] = (byte)'2'; packet[3] = (byte)'R';
            packet[4] = 1;
            packet[5] = (byte)kind;
            WriteU16(packet, 6, (ushort)payloadLength);
            WriteU64(packet, 8, _localSteamId);
            WriteU64(packet, 16, targetId);
            WriteU32(packet, 24, epoch);
            WriteU32(packet, 28, 0);
            if (payloadLength > 0) Buffer.BlockCopy(payload, payloadOffset, packet, HeaderSize, payloadLength);
            int signedLength = HeaderSize + payloadLength;
            byte[] tag = _hmac.ComputeHash(packet, 0, signedLength);
            Buffer.BlockCopy(tag, 0, packet, signedLength, MacSize);
            return packet;
        }

        private void SendRaw(byte[] packet, IPEndPoint to)
        {
            if (packet != null) SendRaw(packet, packet.Length, to);
        }

        private void SendRaw(byte[] packet, int wireLength, IPEndPoint to)
        {
            if (packet == null || to == null || _disposed || wireLength <= 0 || wireLength > packet.Length) return;
            try
            {
                _socket.SendTo(packet, wireLength, SocketFlags.None, to);
                PacketsSent++;
            }
            catch (SocketException ex)
            {
                if (ex.SocketErrorCode != SocketError.WouldBlock) LogSocketError("SendTo", ex);
            }
            catch (Exception ex) { LogSocketError("SendTo", ex); }
        }

        private void LogSocketError(string op, Exception ex)
        {
            long now = _clock.ElapsedMilliseconds;
            if (now - _lastSocketErrorLogMs < 3000 && !(ex is SocketException && ((SocketException)ex).SocketErrorCode == SocketError.WouldBlock)) return;
            _lastSocketErrorLogMs = now;
            _log("UDP " + op + " 出错：" + ex.Message + "。稍后自动重试。");
        }

        // ------------------------------------------------------------------------------------
        // Initial two-path measurement and safe relay -> native Steam handoff
        // ------------------------------------------------------------------------------------

        private void ResetAllAutoPeers()
        {
            List<Peer> peers = new List<Peer>(_peers.Values);
            for (int i = 0; i < peers.Count; i++) ResetAutoPeer(peers[i]);
        }

        private static void ResetAutoPeer(Peer peer)
        {
            peer.Probes.Reset();
            peer.NextProgressLogMs = 0;
            peer.Phase = RoutePhase.Relay;
            peer.RouteToken = 0;
            peer.NextRouteControlMs = 0;
            peer.SwitchStartedMs = 0;
            peer.RouteAckUntilMs = 0;
            peer.RouteDoneUntilMs = 0;
            peer.RouteAbortNotifyUntilMs = 0;
            peer.HeldReliable.Clear();
            peer.ConsoleForcedNative = false;
            peer.ManualMeasurement = false;
        }

        private void ActivateAutoMeasurement(Peer peer, double nowMs)
        {
            if (!_autoRouting || !_isHost || peer == null || peer.Phase != RoutePhase.Relay || peer.Probes.Started) return;
            peer.ManualMeasurement = false;
            peer.Probes.Begin(nowMs, _autoOptions.MeasureMilliseconds, _autoOptions.ProbeIntervalMilliseconds);
            peer.NextProgressLogMs = nowMs + Math.Max(1000, _autoOptions.MeasureMilliseconds / 4);
            _log("开始对比到 SteamID " + peer.Id + " 的樱花中转与原生 Steam P2P：约 "
                + (_autoOptions.MeasureMilliseconds / 1000) + " 秒，每路约 "
                + Math.Max(1, _autoOptions.MeasureMilliseconds / Math.Max(1, _autoOptions.ProbeIntervalMilliseconds))
                + " 个探测；丢包优先，样本不足保持樱花中转。");
        }

        private bool HoldReliable(Peer peer, byte[] data, int dataSize)
        {
            if (data == null || dataSize < 0 || dataSize > MaxAppData) return false;
            if (peer.Pending.Count + peer.HeldReliable.Count >= MaxReliableQueue) return false;
            byte[] copy = new byte[dataSize];
            if (dataSize > 0) Buffer.BlockCopy(data, 0, copy, 0, dataSize);
            peer.HeldReliable.Add(copy);
            return true;
        }

        private void FlushHeldViaRelay(Peer peer, long now)
        {
            while (peer.HeldReliable.Count > 0 && peer.Pending.Count < MaxReliableQueue)
            {
                byte[] data = peer.HeldReliable[0];
                if (!EnqueueReliable(peer, data, data.Length)) break;
                peer.HeldReliable.RemoveAt(0);
            }
        }

        private void FlushHeldNative(Peer peer)
        {
            if (_native == null) return;
            while (peer.HeldReliable.Count > 0)
            {
                byte[] data = peer.HeldReliable[0];
                bool sent;
                try { sent = _native.SendGameData(peer.Id, data, data.Length, true); }
                catch (Exception ex)
                {
                    _log("原生 P2P 发送暂存游戏数据时出错：" + ex.Message + "；保留队列稍后重试。");
                    sent = false;
                }
                if (!sent) break;
                peer.HeldReliable.RemoveAt(0);
                NativeHeldReliableSent++;
            }
        }

        private uint NextRouteToken()
        {
            _routeTokenCounter++;
            uint mixed = (uint)(_routeTokenCounter * 2654435761u) ^ (uint)_clock.ElapsedMilliseconds ^ _localEpoch;
            return mixed == 0 ? 1u : mixed;
        }

        private void SendRouteControl(Peer peer, Kind kind, uint token)
        {
            byte[] payload = new byte[4];
            WriteU32(payload, 0, token);
            byte[] packet = BuildPacket(kind, peer.Id, _localEpoch, payload, 0, payload.Length);
            if (packet != null) SendRaw(packet, EndPointFor(peer));
        }

        private void FinishMeasurement(Peer peer, double nowMs)
        {
            RelayPathSummary relay = peer.Probes.GetSummary(RelayPathKind.SakuraRelay);
            RelayPathSummary native = peer.Probes.GetSummary(RelayPathKind.NativeSteamP2P);
            string reason;
            RelayRouteDecision decision = RelayPathPolicy.Choose(relay, native, out reason);
            peer.Probes.MarkFinalized();
            _log("路径测速完成 SteamID " + peer.Id + "。樱花中转：" + relay.ToDisplayString()
                + "；原生 Steam P2P：" + native.ToDisplayString() + "。决策：" + reason + "。");
            if (peer.ManualMeasurement)
            {
                _log("本次是 F8 手动测速，仅报告结果、不自动改路；请用 /oc2r route sakura 或 /oc2r route p2p 手动选择。");
            }
            else if (decision == RelayRouteDecision.NativeSteamP2P && peer.Phase == RoutePhase.Relay)
            {
                peer.Phase = RoutePhase.HostWaitingReady;
                peer.RouteToken = NextRouteToken();
                peer.SwitchStartedMs = nowMs;
                peer.NextRouteControlMs = nowMs;
                _log("将切换到原生 Steam P2P；先排空樱花中转的可靠队列，再交接新数据，避免两条路径交叉乱序。");
            }
        }

        private void SendNativeProbe(ulong targetId, byte type, uint sequence, uint token)
        {
            if (_native == null) return;
            byte[] probe = new byte[NativeProbeSize];
            Buffer.BlockCopy(NativeProbeMagic, 0, probe, 0, NativeProbeMagic.Length);
            probe[8] = type;
            WriteU32(probe, 12, sequence);
            WriteU32(probe, 16, token);
            try { _native.SendProbe(targetId, probe, probe.Length); }
            catch (Exception ex) { _log("原生 P2P 探测发送出错：" + ex.Message); }
        }

        private void SendRelayProbe(Peer peer, uint sequence, uint token)
        {
            byte[] payload = new byte[8];
            WriteU32(payload, 0, sequence);
            WriteU32(payload, 4, token);
            byte[] packet = BuildPacket(Kind.RelayPing, peer.Id, _localEpoch, payload, 0, payload.Length);
            if (packet != null) SendRaw(packet, EndPointFor(peer));
        }

        private void ServiceAutoRouting(double nowMs, long now)
        {
            if (_peers.Count == 0) return;
            List<Peer> peers = new List<Peer>(_peers.Values);
            for (int i = 0; i < peers.Count; i++)
            {
                Peer peer = peers[i];
                if (_isHost) ServiceHostAuto(peer, nowMs, now);
                else if (_helloAcknowledged && peer.Id == _hostSteamId) ServiceGuestAuto(peer, nowMs, now);
            }
        }

        private void ServiceHostAuto(Peer peer, double nowMs, long now)
        {
            if (peer.Phase == RoutePhase.Relay && nowMs < peer.RouteAbortNotifyUntilMs)
            {
                if (nowMs >= peer.NextRouteControlMs)
                {
                    SendRouteControl(peer, Kind.RouteAbort, peer.RouteToken);
                    peer.NextRouteControlMs = nowMs + _autoOptions.ControlIntervalMilliseconds;
                }
            }
            if (peer.Probes.Started && !peer.Probes.Finalized)
            {
                for (int guard = 0; guard < 32; guard++)
                {
                    uint sequence, token;
                    if (!peer.Probes.TryTakeDue(RelayPathKind.SakuraRelay, nowMs, out sequence, out token)) break;
                    SendRelayProbe(peer, sequence, token);
                }
                for (int guard = 0; guard < 32; guard++)
                {
                    uint sequence, token;
                    if (!peer.Probes.TryTakeDue(RelayPathKind.NativeSteamP2P, nowMs, out sequence, out token)) break;
                    SendNativeProbe(peer.Id, NativeProbePing, sequence, token);
                }
                if (nowMs >= peer.NextProgressLogMs && nowMs < peer.Probes.SendUntilMs)
                {
                    RelayPathSummary relayNow = peer.Probes.GetSummary(RelayPathKind.SakuraRelay);
                    RelayPathSummary nativeNow = peer.Probes.GetSummary(RelayPathKind.NativeSteamP2P);
                    int windowMs = Math.Max(1, peer.Probes.WindowMilliseconds);
                    int percent = Math.Min(100, (int)((nowMs - peer.Probes.StartMs) * 100.0
                        / windowMs));
                    _log("测速进行中 SteamID " + peer.Id + "：已进行约 " + percent + "%（尚未决定）。樱花中转已发 "
                        + relayNow.Attempts + "，已收到 " + relayNow.Replies + " 个应答；原生 Steam P2P 已发 "
                        + nativeNow.Attempts + "，已收到 " + nativeNow.Replies + " 个应答。");
                    double step = Math.Max(1000, windowMs / 4.0);
                    do { peer.NextProgressLogMs += step; } while (peer.NextProgressLogMs <= nowMs);
                }
                if (peer.Probes.IsReadyToFinalize(nowMs, _autoOptions.ProbeTimeoutMilliseconds))
                    FinishMeasurement(peer, nowMs);
            }

            if (peer.Phase == RoutePhase.HostWaitingReady)
            {
                if (nowMs - peer.SwitchStartedMs >= _autoOptions.SwitchTimeoutMilliseconds)
                {
                    AbortAutoSwitch(peer, nowMs, "等待加入方排空中转队列超时");
                    return;
                }
                if (nowMs >= peer.NextRouteControlMs)
                {
                    SendRouteControl(peer, Kind.RoutePrepare, peer.RouteToken);
                    peer.NextRouteControlMs = nowMs + _autoOptions.ControlIntervalMilliseconds;
                }
            }
            else if (peer.Phase == RoutePhase.HostCommitting)
            {
                if (nowMs - peer.SwitchStartedMs >= _autoOptions.SwitchTimeoutMilliseconds)
                {
                    AbortAutoSwitch(peer, nowMs, "等待加入方确认切换超时");
                    return;
                }
                if (nowMs >= peer.NextRouteControlMs)
                {
                    SendRouteControl(peer, Kind.RouteCommit, peer.RouteToken);
                    peer.NextRouteControlMs = nowMs + _autoOptions.ControlIntervalMilliseconds;
                }
            }
            else if (peer.Phase == RoutePhase.Native)
            {
                FlushHeldNative(peer);
                if (nowMs < peer.RouteDoneUntilMs && nowMs >= peer.NextRouteControlMs)
                {
                    SendRouteControl(peer, Kind.RouteDone, peer.RouteToken);
                    peer.NextRouteControlMs = nowMs + _autoOptions.ControlIntervalMilliseconds;
                }
            }
        }

        private void BeginHostCommit(Peer peer, double nowMs)
        {
            peer.Phase = RoutePhase.HostCommitting;
            peer.NextRouteControlMs = nowMs;
            SendRouteControl(peer, Kind.RouteCommit, peer.RouteToken);
            peer.NextRouteControlMs = nowMs + _autoOptions.ControlIntervalMilliseconds;
        }

        private void CompleteHostSwitch(Peer peer, double nowMs)
        {
            peer.Phase = RoutePhase.Native;
            peer.RouteDoneUntilMs = nowMs + Math.Max(3000, _autoOptions.ControlIntervalMilliseconds * 20);
            peer.NextRouteControlMs = nowMs;
            _log("原生 Steam P2P 交接确认完成，SteamID " + peer.Id + " 的新可靠数据改走原生路径。");
            FlushHeldNative(peer);
        }

        private void AbortAutoSwitch(Peer peer, double nowMs, string why)
        {
            uint token = peer.RouteToken;
            peer.Phase = RoutePhase.Relay;
            peer.SwitchStartedMs = 0;
            peer.RouteAbortNotifyUntilMs = nowMs + Math.Max(1000, _autoOptions.ControlIntervalMilliseconds * 10);
            peer.NextRouteControlMs = nowMs;
            SendRouteControl(peer, Kind.RouteAbort, token);
            _log("放弃本次原生 P2P 切换（" + why + "）；继续使用樱花中转并恢复可靠队列。");
            FlushHeldViaRelay(peer, _clock.ElapsedMilliseconds);
        }

        private void SendGuestReady(Peer peer, double nowMs)
        {
            if (peer.Pending.Count != 0) return;
            SendRouteControl(peer, Kind.RouteReady, peer.RouteToken);
            peer.NextRouteControlMs = nowMs + _autoOptions.ControlIntervalMilliseconds;
        }

        private void SendGuestAck(Peer peer, double nowMs)
        {
            SendRouteControl(peer, Kind.RouteAck, peer.RouteToken);
            peer.NextRouteControlMs = nowMs + _autoOptions.ControlIntervalMilliseconds;
        }

        private void ServiceGuestAuto(Peer peer, double nowMs, long now)
        {
            if (peer.Phase == RoutePhase.GuestHolding)
            {
                if (nowMs - peer.SwitchStartedMs >= _autoOptions.SwitchTimeoutMilliseconds * 2.0)
                {
                    _log("等待主机下发原生 P2P 切换确认超时；回到樱花中转并恢复可靠队列。");
                    peer.Phase = RoutePhase.Relay;
                    peer.NextRouteControlMs = 0;
                    peer.SwitchStartedMs = 0;
                    FlushHeldViaRelay(peer, now);
                }
                else if (peer.Pending.Count == 0 && nowMs >= peer.NextRouteControlMs)
                    SendGuestReady(peer, nowMs);
            }
            else if (peer.Phase == RoutePhase.GuestSwitched)
            {
                if (nowMs >= peer.RouteAckUntilMs)
                {
                    peer.Phase = RoutePhase.Native;
                    peer.NextRouteControlMs = 0;
                }
                else if (nowMs >= peer.NextRouteControlMs)
                    SendGuestAck(peer, nowMs);
            }
        }

        private void HandleRelayProbe(ulong senderId, uint epoch, Kind kind, byte[] packet, IPEndPoint from)
        {
            Peer peer;
            if (!_peers.TryGetValue(senderId, out peer)) return;
            if (peer.HasEpoch && peer.RemoteEpoch != epoch) return;
            uint sequence = ReadU32(packet, HeaderSize);
            uint token = ReadU32(packet, HeaderSize + 4);
            if (_isHost)
            {
                if (kind != Kind.RelayPong || !peer.Probes.Started) return;
                peer.Probes.RecordReply(RelayPathKind.SakuraRelay, sequence, token,
                    _clock.Elapsed.TotalMilliseconds, _autoOptions.ProbeTimeoutMilliseconds);
                return;
            }
            if (!_helloAcknowledged || senderId != _hostSteamId || kind != Kind.RelayPing) return;
            RelayProbeRequestsReceived++;
            byte[] payload = new byte[8];
            WriteU32(payload, 0, sequence);
            WriteU32(payload, 4, token);
            byte[] reply = BuildPacket(Kind.RelayPong, senderId, _localEpoch, payload, 0, payload.Length);
            if (reply != null)
            {
                SendRaw(reply, from);
                RelayProbeRepliesSent++;
            }
        }

        /// <summary>
        /// Called by the plugin with a datagram read from Steam P2P diagnostic channel 7.
        /// Only an already relay-authenticated host/guest peer can elicit or supply a reply.
        /// </summary>
        public void HandleNativeProbePacket(ulong senderId, byte[] data, int length)
        {
            if (!_autoRouting || _disposed || data == null || length != NativeProbeSize) return;
            for (int i = 0; i < NativeProbeMagic.Length; i++)
                if (data[i] != NativeProbeMagic[i]) return;
            if (data[9] != 0 || data[10] != 0 || data[11] != 0) return;
            byte type = data[8];
            Peer peer;
            if (!_peers.TryGetValue(senderId, out peer)) return;
            uint sequence = ReadU32(data, 12);
            uint token = ReadU32(data, 16);
            if (_isHost)
            {
                if (type != NativeProbePong || !peer.Probes.Started) return;
                peer.Probes.RecordReply(RelayPathKind.NativeSteamP2P, sequence, token,
                    _clock.Elapsed.TotalMilliseconds, _autoOptions.ProbeTimeoutMilliseconds);
                return;
            }
            if (!_helloAcknowledged || senderId != _hostSteamId || type != NativeProbePing) return;
            NativeProbeRequestsReceived++;
            SendNativeProbe(senderId, NativeProbePong, sequence, token);
            NativeProbeRepliesSent++;
        }

        private void HandleRouteControl(ulong senderId, uint epoch, Kind kind, byte[] packet)
        {
            Peer peer;
            if (!_peers.TryGetValue(senderId, out peer)) return;
            if (peer.HasEpoch && peer.RemoteEpoch != epoch) return;
            uint token = ReadU32(packet, HeaderSize);
            double nowMs = _clock.Elapsed.TotalMilliseconds;
            if (_isHost)
            {
                if (kind == Kind.RouteReady && peer.Phase == RoutePhase.HostWaitingReady && token == peer.RouteToken)
                {
                    // Both directions must have no unacknowledged relay-reliable data before commit.
                    if (peer.Pending.Count == 0) BeginHostCommit(peer, nowMs);
                }
                else if (kind == Kind.RouteAck && peer.Phase == RoutePhase.HostCommitting && token == peer.RouteToken)
                {
                    CompleteHostSwitch(peer, nowMs);
                }
                return;
            }
            if (!_helloAcknowledged || senderId != _hostSteamId) return;
            if (kind == Kind.RoutePrepare)
            {
                if (peer.Phase == RoutePhase.Relay)
                {
                    peer.Phase = RoutePhase.GuestHolding;
                    peer.RouteToken = token;
                    peer.SwitchStartedMs = nowMs;
                    peer.NextRouteControlMs = nowMs;
                    _log("主机选择原生 Steam P2P；先暂存新可靠数据并排空中转队列。");
                    SendGuestReady(peer, nowMs);
                }
                else if (peer.Phase == RoutePhase.GuestHolding && token == peer.RouteToken)
                    SendGuestReady(peer, nowMs);
                else if ((peer.Phase == RoutePhase.GuestSwitched || peer.Phase == RoutePhase.Native) && token == peer.RouteToken)
                    SendGuestAck(peer, nowMs);
            }
            else if (kind == Kind.RouteCommit && token == peer.RouteToken)
            {
                if (peer.Phase == RoutePhase.GuestHolding)
                {
                    peer.Phase = RoutePhase.GuestSwitched;
                    peer.RouteAckUntilMs = nowMs + _autoOptions.SwitchTimeoutMilliseconds;
                    peer.NextRouteControlMs = nowMs;
                    _log("收到主机交接确认；新可靠数据改走原生 Steam P2P，并确认旧中转队列已排空。");
                    FlushHeldNative(peer);
                    SendGuestAck(peer, nowMs);
                }
                else if (peer.Phase == RoutePhase.GuestSwitched)
                    SendGuestAck(peer, nowMs);
            }
            else if (kind == Kind.RouteDone && token == peer.RouteToken)
            {
                if (peer.Phase == RoutePhase.GuestSwitched)
                {
                    peer.Phase = RoutePhase.Native;
                    peer.NextRouteControlMs = 0;
                    _log("主机已收到切换确认；原生 Steam P2P 交接完成。");
                }
            }
            else if (kind == Kind.RouteAbort && token == peer.RouteToken && peer.Phase == RoutePhase.GuestHolding)
            {
                peer.Phase = RoutePhase.Relay;
                peer.NextRouteControlMs = 0;
                peer.SwitchStartedMs = 0;
                _log("主机放弃本次原生 P2P 切换；回到樱花中转并恢复可靠队列。");
                FlushHeldViaRelay(peer, _clock.ElapsedMilliseconds);
            }
        }

        private void HandleDatagram(byte[] packet, int length, IPEndPoint from, Action<ulong, byte[], int> deliver)
        {
            if (length < HeaderSize + MacSize || length > HeaderSize + MaxPayload + MacSize) { LastRejectReason = "length " + length; PacketsRejected++; return; }
            if (packet[0] != (byte)'O' || packet[1] != (byte)'C' || packet[2] != (byte)'2' || packet[3] != (byte)'R' || packet[4] != 1) { LastRejectReason = "magic/version"; PacketsRejected++; return; }
            int payloadLength = ReadU16(packet, 6);
            if (payloadLength > MaxPayload || HeaderSize + payloadLength + MacSize != length) { LastRejectReason = "payload length " + payloadLength + " / total " + length; PacketsRejected++; return; }
            int signedLength = HeaderSize + payloadLength;

            byte[] expected = _hmac.ComputeHash(packet, 0, signedLength);
            int diff = 0;
            for (int i = 0; i < MacSize; i++) diff |= expected[i] ^ packet[signedLength + i];
            if (diff != 0) { LastRejectReason = "hmac"; PacketsRejected++; return; }

            Kind kind = (Kind)packet[5];
            ulong senderId = ReadU64(packet, 8);
            ulong targetId = ReadU64(packet, 16);
            uint epoch = ReadU32(packet, 24);
            if (senderId == 0 || senderId == _localSteamId || epoch == 0) { LastRejectReason = "sender/epoch sender=" + senderId + " local=" + _localSteamId + " epoch=" + epoch; PacketsRejected++; return; }

            // A guest does not know the host's SteamID before the handshake, so its Hello uses target 0.
            if (_isHost && kind == Kind.Hello)
            {
                if (targetId == 0 || targetId == _localSteamId) HandleHello(senderId, epoch, from);
                return;
            }

            // A host forwards opaque packets addressed to another authenticated peer.
            if (targetId != _localSteamId)
            {
                if (_isHost && targetId != 0)
                {
                    Peer sourcePeer, targetPeer;
                    if (_peers.TryGetValue(senderId, out sourcePeer) && _peers.TryGetValue(targetId, out targetPeer))
                    {
                        sourcePeer.RemoteEndPoint = from;
                        sourcePeer.LastSeenMs = _clock.ElapsedMilliseconds;
                        if (kind == Kind.DataUnreliable || kind == Kind.DataReliable || kind == Kind.Ack || kind == Kind.PeerList)
                        {
                            // `packet` may be our reusable 2048-byte receive buffer: send only the authenticated wire length.
                            SendRaw(packet, HeaderSize + payloadLength + MacSize, targetPeer.RemoteEndPoint);
                            PacketsForwarded++;
                            if (kind == Kind.Ack) AcksForwarded++;
                            if (kind == Kind.DataReliable) ReliableForwarded++;
                        }
                    }
                }
                return;
            }

            if (!_isHost && kind == Kind.HelloAck)
            {
                Peer existing;
                if (_helloAcknowledged && _peers.TryGetValue(senderId, out existing) && existing.HasEpoch && existing.RemoteEpoch != epoch)
                {
                    // The host restarted. Every pairwise reliable stream from the old host session is invalid.
                    _peers.Clear();
                }
            }

            switch (kind)
            {
                case Kind.Hello:
                    if (_isHost && targetId == _localSteamId) HandleHello(senderId, epoch, from);
                    break;
                case Kind.HelloAck:
                    if (!_isHost) HandleHelloAck(senderId, epoch);
                    break;
                case Kind.PeerList:
                    if (!_isHost) HandlePeerList(senderId, payloadLength, packet, deliver, from);
                    break;
                case Kind.DataUnreliable:
                    if (payloadLength > MaxAppData) { PacketsRejected++; return; }
                    HandleUnreliable(senderId, epoch, from, packet, payloadLength, deliver);
                    break;
                case Kind.DataReliable:
                    if (payloadLength < ReliableHeaderSize || payloadLength - ReliableHeaderSize > MaxAppData) { LastRejectReason = "reliable payloadLength=" + payloadLength; PacketsRejected++; return; }
                    HandleReliable(senderId, epoch, from, packet, payloadLength, deliver);
                    break;
                case Kind.Ack:
                    if (payloadLength != 8) { PacketsRejected++; return; }
                    HandleAck(senderId, epoch, packet);
                    break;
                case Kind.RelayPing:
                case Kind.RelayPong:
                    if (payloadLength != 8) { PacketsRejected++; return; }
                    HandleRelayProbe(senderId, epoch, kind, packet, from);
                    break;
                case Kind.RoutePrepare:
                case Kind.RouteReady:
                case Kind.RouteCommit:
                case Kind.RouteAck:
                case Kind.RouteDone:
                case Kind.RouteAbort:
                    if (payloadLength != 4) { PacketsRejected++; return; }
                    HandleRouteControl(senderId, epoch, kind, packet);
                    break;
                default:
                    PacketsRejected++;
                    break;
            }
        }

        private void HandleHello(ulong senderId, uint epoch, IPEndPoint from)
        {
            bool isNew = !_peers.ContainsKey(senderId);
            Peer peer = GetOrAddPeer(senderId, from, epoch, true);
            peer.RemoteEndPoint = from;
            peer.LastSeenMs = _clock.ElapsedMilliseconds;
            if (isNew) _log("主机收到加入者 SteamID " + senderId + " 的已认证握手。");
            SendHelloAck(peer);
            _peerListDirty = true;
        }

        private void HandleHelloAck(ulong senderId, uint epoch)
        {
            bool wasAcknowledged = _helloAcknowledged;
            Peer peer = GetOrAddPeer(senderId, null, epoch, true);
            _helloAcknowledged = true;
            _hostSteamId = senderId;
            if (!wasAcknowledged)
                _log("加入方已通过樱花隧道与主机 SteamID " + senderId + " 完成握手，游戏数据将优先走中转。");
        }

        private void HandlePeerList(ulong senderId, int payloadLength, byte[] packet, Action<ulong, byte[], int> deliver, IPEndPoint from)
        {
            if (!_helloAcknowledged) return;
            if (!_peers.ContainsKey(senderId)) return;
            if (payloadLength < 1) { PacketsRejected++; return; }
            int count = packet[HeaderSize];
            if (payloadLength != 1 + count * 8) { PacketsRejected++; return; }
            for (int i = 0; i < count; i++)
            {
                ulong id = ReadU64(packet, HeaderSize + 1 + i * 8);
                if (id == 0 || id == _localSteamId) continue;
                GetOrAddPeer(id, null, 0, false);
            }
        }

        private void HandleUnreliable(ulong senderId, uint epoch, IPEndPoint from, byte[] packet, int payloadLength, Action<ulong, byte[], int> deliver)
        {
            Peer peer = GetOrAddPeer(senderId, _isHost ? from : null, epoch, true);
            peer.LastSeenMs = _clock.ElapsedMilliseconds;
            MarkTraffic(peer);
            byte[] payload = new byte[payloadLength];
            Buffer.BlockCopy(packet, HeaderSize, payload, 0, payloadLength);
            Deliver(deliver, senderId, payload, payloadLength);
        }

        private void HandleReliable(ulong senderId, uint epoch, IPEndPoint from, byte[] packet, int payloadLength, Action<ulong, byte[], int> deliver)
        {
            ReliableReceived++;
            Peer peer = GetOrAddPeer(senderId, _isHost ? from : null, epoch, true);
            peer.LastSeenMs = _clock.ElapsedMilliseconds;
            uint ackBase = ReadU32(packet, HeaderSize);
            // ackBits is piggybacked for diagnostics; cumulative ACK drives the sender window.
            uint sequence = ReadU32(packet, HeaderSize + 8);
            int dataLength = payloadLength - ReliableHeaderSize;

            ProcessAck(peer, ackBase);

            bool isNew = false;
            byte[] data = new byte[dataLength];
            Buffer.BlockCopy(packet, HeaderSize + ReliableHeaderSize, data, 0, dataLength);
            if (sequence < peer.ReceiveNext)
            {
                DuplicatesDropped++;
            }
            else
            {
                uint delta = sequence - peer.ReceiveNext;
                if (delta < ReliableWindow)
                {
                    int index = (int)delta;
                    if (!peer.Received[index])
                    {
                        peer.Received[index] = true;
                        peer.ReceivedData[index] = data;
                        isNew = true;
                    }
                    else DuplicatesDropped++;
                }
            }

            // Advance the cumulative ACK and collect newly in-order application messages.
            List<byte[]> ready = null;
            while (peer.Received[0])
            {
                if (ready == null) ready = new List<byte[]>();
                ready.Add(peer.ReceivedData[0]);
                for (int i = 0; i < ReliableWindow - 1; i++)
                {
                    peer.Received[i] = peer.Received[i + 1];
                    peer.ReceivedData[i] = peer.ReceivedData[i + 1];
                }
                peer.Received[ReliableWindow - 1] = false;
                peer.ReceivedData[ReliableWindow - 1] = null;
                peer.ReceiveNext++;
            }

            SendAck(peer);
            peer.LastAckMs = _clock.ElapsedMilliseconds;
            if (isNew) MarkTraffic(peer);
            if (ready != null)
            {
                for (int i = 0; i < ready.Count; i++)
                {
                    ReliableDelivered++;
                    Deliver(deliver, senderId, ready[i], ready[i].Length);
                }
            }
        }

        private void HandleAck(ulong senderId, uint epoch, byte[] packet)
        {
            AcksReceived++;
            Peer peer;
            if (!_peers.TryGetValue(senderId, out peer)) return;
            if (peer.HasEpoch && peer.RemoteEpoch != epoch) return;
            peer.LastSeenMs = _clock.ElapsedMilliseconds;
            ProcessAck(peer, ReadU32(packet, HeaderSize));
        }

        private void ProcessAck(Peer peer, uint ackBase)
        {
            if (ackBase > peer.NextSequence) ackBase = peer.NextSequence;
            if (ackBase > peer.SendBase) peer.SendBase = ackBase;
            if (peer.Pending.Count == 0) return;
            List<uint> acked = null;
            foreach (KeyValuePair<uint, PendingPacket> kv in peer.Pending)
            {
                if (kv.Key < peer.SendBase)
                {
                    if (acked == null) acked = new List<uint>();
                    acked.Add(kv.Key);
                }
            }
            if (acked != null)
            {
                for (int i = 0; i < acked.Count; i++) peer.Pending.Remove(acked[i]);
            }
        }

        private static uint AckBits(Peer peer)
        {
            uint bits = 0;
            for (int i = 0; i < ReliableWindow; i++) if (peer.Received[i]) bits |= (1u << i);
            return bits;
        }

        private void MarkTraffic(Peer peer)
        {
            if (_autoRouting && _isHost) ActivateAutoMeasurement(peer, _clock.Elapsed.TotalMilliseconds);
            if (!_loggedFirstData)
            {
                _loggedFirstData = true;
                _log("已收到经中转的已认证游戏数据。");
            }
        }

        private Peer GetOrAddPeer(ulong id, IPEndPoint endpoint, uint epoch, bool epochKnown)
        {
            Peer peer;
            if (!_peers.TryGetValue(id, out peer))
            {
                peer = new Peer();
                peer.Id = id;
                peer.RemoteEndPoint = _isHost ? endpoint : null;
                if (epochKnown) { peer.RemoteEpoch = epoch; peer.HasEpoch = true; }
                _peers[id] = peer;
                return peer;
            }

            if (_isHost && endpoint != null) peer.RemoteEndPoint = endpoint;
            if (epochKnown && epoch != 0)
            {
                if (peer.HasEpoch && peer.RemoteEpoch != epoch)
                {
                    ResetPeerStreams(peer);
                    if (_autoRouting) ResetAutoPeer(peer);
                    peer.RemoteEpoch = epoch;
                    _log("SteamID " + id + " 开启了新会话，已重置双方的重传/序号状态。");
                }
                else if (!peer.HasEpoch)
                {
                    peer.RemoteEpoch = epoch;
                    peer.HasEpoch = true;
                }
            }
            return peer;
        }

        private static void ResetPeerStreams(Peer peer)
        {
            peer.NextSequence = 0;
            peer.SendBase = 0;
            peer.Pending.Clear();
            peer.ReceiveNext = 0;
            for (int i = 0; i < ReliableWindow; i++) { peer.Received[i] = false; peer.ReceivedData[i] = null; }
        }

        private void Deliver(Action<ulong, byte[], int> callback, ulong fromId, byte[] data, int length)
        {
            if (callback == null) return;
            try { callback(fromId, data, length); }
            catch (Exception ex) { _log("将中转数据交给游戏时出错：" + ex.Message); }
        }

        private static void WriteU16(byte[] b, int o, ushort v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
        private static void WriteU32(byte[] b, int o, uint v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24); }
        private static void WriteU64(byte[] b, int o, ulong v) { WriteU32(b, o, (uint)v); WriteU32(b, o + 4, (uint)(v >> 32)); }
        private static int ReadU16(byte[] b, int o) { return b[o] | (b[o + 1] << 8); }
        private static uint ReadU32(byte[] b, int o) { return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24)); }
        private static ulong ReadU64(byte[] b, int o) { return ReadU32(b, o) | ((ulong)ReadU32(b, o + 4) << 32); }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _socket.Close(); } catch { }
            _peers.Clear();
        }
    }
}
