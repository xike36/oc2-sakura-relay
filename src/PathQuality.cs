using System;
using System.Collections.Generic;
using System.Globalization;

namespace OC2SakuraRelay
{
    public enum RelayPathKind
    {
        SakuraRelay = 0,
        NativeSteamP2P = 1
    }

    public enum RelayRouteDecision
    {
        SakuraRelay = 0,
        NativeSteamP2P = 1
    }

    /// <summary>
    /// Thin boundary around SteamNetworking. Game data is sent on the same Steam P2P channel
    /// the game uses; probes use a separate diagnostic channel handled by the plugin.
    /// </summary>
    public interface INativeP2PTransport
    {
        bool SendProbe(ulong targetSteamId, byte[] data, int length);
        bool SendGameData(ulong targetSteamId, byte[] data, int length, bool reliable);
    }

    public sealed class RelayAutoRouteOptions
    {
        public int MeasureMilliseconds = 20000;
        public int ProbeIntervalMilliseconds = 500;
        public int ProbeTimeoutMilliseconds = 1500;
        public int ControlIntervalMilliseconds = 100;
        public int SwitchTimeoutMilliseconds = 10000;
    }

    /// <summary>A snapshot of one path's round-trip probe results.</summary>
    public sealed class RelayPathSummary
    {
        private readonly double _averageRttMs;
        private readonly double _medianRttMs;
        private readonly double _p95RttMs;

        public int Attempts { get; private set; }
        public int Replies { get; private set; }
        public int Lost { get { return Math.Max(0, Attempts - Replies); } }
        public double LossRate { get { return Attempts <= 0 ? 1.0 : (double)Lost / Attempts; } }
        public double AverageRttMs { get { return _averageRttMs; } }
        public double MedianRttMs { get { return _medianRttMs; } }
        public double P95RttMs { get { return _p95RttMs; } }

        internal RelayPathSummary(int attempts, List<double> rttSamples)
        {
            Attempts = attempts;
            List<double> sorted = new List<double>(rttSamples ?? new List<double>());
            Replies = sorted.Count;
            if (sorted.Count == 0) return;
            double total = 0;
            for (int i = 0; i < sorted.Count; i++) total += sorted[i];
            _averageRttMs = total / sorted.Count;
            sorted.Sort();
            int middle = sorted.Count / 2;
            _medianRttMs = sorted.Count % 2 == 0 ? (sorted[middle - 1] + sorted[middle]) / 2.0 : sorted[middle];
            int p95Index = (int)Math.Ceiling(sorted.Count * 0.95) - 1;
            if (p95Index < 0) p95Index = 0;
            if (p95Index >= sorted.Count) p95Index = sorted.Count - 1;
            _p95RttMs = sorted[p95Index];
        }

        public string ToDisplayString()
        {
            string loss = string.Format(CultureInfo.InvariantCulture, "丢包 {0}/{1} ({2:0.00}%)",
                Lost, Attempts, LossRate * 100.0);
            if (Replies == 0) return loss + "，无有效 RTT 样本";
            return string.Format(CultureInfo.InvariantCulture, "{0}，平均 RTT {1:0.0} ms（中位 {2:0.0} ms，P95 {3:0.0} ms）",
                loss, AverageRttMs, MedianRttMs, P95RttMs);
        }
    }

    /// <summary>
    /// Route selection is deliberately loss-first: an unanswered probe counts as lost, and
    /// only exactly equal loss rates fall through to the lower average round-trip time.
    /// </summary>
    public static class RelayPathPolicy
    {
        public const int MinimumSamples = 8;

        public static RelayRouteDecision Choose(RelayPathSummary relay, RelayPathSummary native,
            out string reason)
        {
            if (relay == null || native == null || relay.Attempts < MinimumSamples || native.Attempts < MinimumSamples)
            {
                reason = "有效探测样本不足，保持樱花中转";
                return RelayRouteDecision.SakuraRelay;
            }

            long relayWeighted = (long)relay.Lost * native.Attempts;
            long nativeWeighted = (long)native.Lost * relay.Attempts;
            if (nativeWeighted < relayWeighted)
            {
                reason = "原生 Steam P2P 的丢包率更低";
                return RelayRouteDecision.NativeSteamP2P;
            }
            if (nativeWeighted > relayWeighted)
            {
                reason = "樱花中转的丢包率更低";
                return RelayRouteDecision.SakuraRelay;
            }
            if (relay.Replies == 0)
            {
                reason = "两条路径都没有收到探测应答，保持樱花中转";
                return RelayRouteDecision.SakuraRelay;
            }
            if (native.AverageRttMs < relay.AverageRttMs)
            {
                reason = "丢包率相同，原生 Steam P2P 的平均延迟更低";
                return RelayRouteDecision.NativeSteamP2P;
            }
            reason = "丢包率相同，樱花中转的平均延迟不高于原生 Steam P2P";
            return RelayRouteDecision.SakuraRelay;
        }
    }

    /// <summary>
    /// Tracks the initial measurement window for one peer. Only the host sends probes; the
    /// guest echoes them immediately on the same path. Timeouts count as loss and late
    /// replies are ignored.
    /// </summary>
    internal sealed class PathProbeWindow
    {
        private sealed class PendingProbe
        {
            public long Sequence;
            public uint Token;
            public double SentMs;
        }

        private readonly Dictionary<long, PendingProbe> _relayPending = new Dictionary<long, PendingProbe>();
        private readonly Dictionary<long, PendingProbe> _nativePending = new Dictionary<long, PendingProbe>();
        private readonly List<double> _relayRtts = new List<double>();
        private readonly List<double> _nativeRtts = new List<double>();
        private long _nextRelaySequence = 1;
        private long _nextNativeSequence = 1;
        private double _intervalMs;
        private double _nextRelaySendMs;
        private double _nextNativeSendMs;

        public bool Started { get; private set; }
        public bool Finalized { get; private set; }
        public double StartMs { get; private set; }
        public double SendUntilMs { get; private set; }
        public int WindowMilliseconds { get; private set; }
        public int RelayAttempts { get; private set; }
        public int NativeAttempts { get; private set; }

        public void Reset()
        {
            Started = false;
            Finalized = false;
            StartMs = 0;
            SendUntilMs = 0;
            WindowMilliseconds = 0;
            RelayAttempts = 0;
            NativeAttempts = 0;
            _relayPending.Clear();
            _nativePending.Clear();
            _relayRtts.Clear();
            _nativeRtts.Clear();
            _nextRelaySequence = 1;
            _nextNativeSequence = 1;
            _intervalMs = 0;
            _nextRelaySendMs = 0;
            _nextNativeSendMs = 0;
        }

        public void Begin(double nowMs, int measureMs, int intervalMs)
        {
            Reset();
            Started = true;
            StartMs = nowMs;
            SendUntilMs = nowMs + measureMs;
            WindowMilliseconds = measureMs;
            _intervalMs = intervalMs;
            _nextRelaySendMs = nowMs;
            // Stagger the native probes by half an interval so the two paths do not transmit
            // at the exact same instant.
            _nextNativeSendMs = nowMs + intervalMs / 2.0;
        }

        public void MarkFinalized() { Finalized = true; }

        public bool IsReadyToFinalize(double nowMs, int timeoutMs)
        {
            return Started && !Finalized && nowMs >= SendUntilMs + timeoutMs;
        }

        public bool TryTakeDue(RelayPathKind path, double nowMs, out uint sequence, out uint token)
        {
            sequence = 0;
            token = 0;
            if (!Started || Finalized || nowMs >= SendUntilMs) return false;
            if (path == RelayPathKind.SakuraRelay)
            {
                if (nowMs < _nextRelaySendMs) return false;
                sequence = (uint)_nextRelaySequence++;
                token = NextToken(sequence);
                _relayPending[sequence] = new PendingProbe { Sequence = sequence, Token = token, SentMs = nowMs };
                RelayAttempts++;
                _nextRelaySendMs += _intervalMs;
                if (_nextRelaySendMs <= nowMs) _nextRelaySendMs = nowMs + _intervalMs;
                return true;
            }
            if (nowMs < _nextNativeSendMs) return false;
            sequence = (uint)_nextNativeSequence++;
            token = NextToken(sequence);
            _nativePending[sequence] = new PendingProbe { Sequence = sequence, Token = token, SentMs = nowMs };
            NativeAttempts++;
            _nextNativeSendMs += _intervalMs;
            if (_nextNativeSendMs <= nowMs) _nextNativeSendMs = nowMs + _intervalMs;
            return true;
        }

        private static uint NextToken(uint sequence)
        {
            // Correlation token, not a security nonce: the datagram is already HMAC-authenticated
            // (relay) or delivered with a Steam-authenticated sender id (native path).
            uint mixed = (uint)(sequence * 2654435761u) ^ 0x9E3779B9u;
            return mixed == 0 ? 1u : mixed;
        }

        public bool RecordReply(RelayPathKind path, uint sequence, uint token, double nowMs, int timeoutMs)
        {
            if (!Started || Finalized) return false;
            Dictionary<long, PendingProbe> pending = path == RelayPathKind.SakuraRelay ? _relayPending : _nativePending;
            PendingProbe probe;
            if (!pending.TryGetValue(sequence, out probe) || probe.Token != token) return false;
            pending.Remove(sequence);
            double rtt = nowMs - probe.SentMs;
            if (rtt < 0 || rtt > timeoutMs) return false;
            if (path == RelayPathKind.SakuraRelay) _relayRtts.Add(rtt);
            else _nativeRtts.Add(rtt);
            return true;
        }

        public RelayPathSummary GetSummary(RelayPathKind path)
        {
            return path == RelayPathKind.SakuraRelay
                ? new RelayPathSummary(RelayAttempts, _relayRtts)
                : new RelayPathSummary(NativeAttempts, _nativeRtts);
        }
    }
}
