#nullable enable

using System;
using System.Diagnostics;

namespace CnoawaProtocol
{
    /// <summary>一局的起播时钟。两端只用各自的单调时钟，不要求系统日期、时区或开机时间一致。</summary>
    public sealed class StartClock
    {
        public const int PreparationMs = 3000;
        public const int LoadTimeoutMs = 90000;
        public static double NowMs => Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency);

        public int Round { get; private set; }
        public int Loaded { get; private set; }
        public int Total { get; private set; }
        public bool Synchronized => Total > 0;
        public bool Waiting => Synchronized && !LocalAudioZeroMs.HasValue;
        public double? LocalAudioZeroMs { get; private set; }

        int _probes;
        double _nextProbeMs;
        double _bestRttMs;
        double _sampleAtMs;
        double _hostOffsetMs;

        public void Reset(int round = 0)
        {
            Round = round;
            Loaded = Total = _probes = 0;
            LocalAudioZeroMs = null;
            _nextProbeMs = _sampleAtMs = _hostOffsetMs = 0;
            _bestRttMs = double.PositiveInfinity;
        }

        // 先密集采样，再在长下载和等候期间定期刷新。加载完成后再采一次。
        public ClockProbeMessage? Probe(double nowMs, bool force = false)
        {
            if (Round <= 0 || LocalAudioZeroMs.HasValue || (!force && nowMs < _nextProbeMs)) return null;
            _nextProbeMs = nowMs + (++_probes < 5 ? 120 : 5000);
            return new ClockProbeMessage { Round = Round, ClientSentMs = nowMs };
        }

        public void Observe(ClockProbeMessage reply, double receivedMs)
        {
            if (Round <= 0 || reply.Round != Round || LocalAudioZeroMs.HasValue) return;
            // 四个时间戳扣掉房主主线程排队，取近期网络往返最短的样本，减少抖动。
            double work = reply.HostSentMs - reply.HostReceivedMs;
            double rtt = receivedMs - reply.ClientSentMs - work;
            if (!(work >= 0 && rtt >= -0.01 && rtt <= 10000)) return;
            if (rtt >= _bestRttMs && receivedMs - _sampleAtMs < 15000) return;
            double offset = ((reply.HostReceivedMs - reply.ClientSentMs) + (reply.HostSentMs - receivedMs)) * 0.5;
            if (double.IsNaN(offset) || double.IsInfinity(offset)) return;
            _bestRttMs = rtt;
            _sampleAtMs = receivedMs;
            _hostOffsetMs = offset;
        }

        public void Apply(StartStatusMessage status, double receivedMs)
        {
            if (Round <= 0 || status.Round != Round || LocalAudioZeroMs.HasValue ||
                status.Total <= 0 || status.Loaded < 0 || status.Loaded > status.Total) return;
            Loaded = status.Loaded;
            Total = status.Total;
            if (Loaded != Total || !(status.AudioZeroMs > 0)) return;

            // 同一有序连接中对时回包先于开局包。异常样本全部失效时也不能无限等待。
            double target = status.AudioZeroMs - _hostOffsetMs;
            LocalAudioZeroMs = double.IsPositiveInfinity(_bestRttMs)
                ? receivedMs + PreparationMs
                : Math.Min(receivedMs + PreparationMs, target);
        }
    }
}
