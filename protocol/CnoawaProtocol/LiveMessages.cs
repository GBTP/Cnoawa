using System;
using MemoryPack;

namespace CnoawaProtocol
{
    [MemoryPackable]
    public partial class LiveSelectMessage
    {
        public byte Version { get; set; } = LiveBatch.Version;
        public int Round { get; set; }
        public byte Primary { get; set; }
        public byte Candidate { get; set; }
        public byte Refresh { get; set; }
        public Guid RoomInstance { get; set; }
        public bool RecordAll { get; set; }
    }

    [MemoryPackable]
    public partial class LiveStatusMessage
    {
        public byte Version { get; set; } = LiveBatch.Version;
        public int Round { get; set; }
        public double HostNowMs { get; set; }
        public double AudioZeroMs { get; set; }
        public bool Synchronized { get; set; }
        public Guid RoomInstance { get; set; }
        public bool? AllFeeds { get; set; } // 仅在订阅应答中返回实际生效的模式
        public SnapshotPlayer[] Players { get; set; } = Array.Empty<SnapshotPlayer>();
    }

    [MemoryPackable]
    public partial class LiveDemandMessage
    {
        public int Round { get; set; }
        public int Stream { get; set; } // 0 仅发送榜单，非零时上传该代的详细数据
        public int Viewers { get; set; }
        public int LegacyViewers { get; set; }
    }

    // 仅传重建所需的字段。标题、作者等来自在线谱，绝不把本地文件或整份录像配置发到节点。
    [MemoryPackable]
    public partial class LiveStartMessage
    {
        public int Round { get; set; }
        public byte PlayerId { get; set; }
        public int Stream { get; set; }
        public int FirstFrame { get; set; }
        public int HistoryCount { get; set; }
        public int OnlineId { get; set; }
        public int ResourceVersion { get; set; }
        public string ChartHash { get; set; } = "";
        public string MusicHash { get; set; } = "";
        public int MusicBytes { get; set; }
        public float BaseBpm { get; set; }
        public float ScrollSpeed { get; set; }
        public int Fov { get; set; }
        public bool Mirror { get; set; }
        public bool NoTilt { get; set; }
        public bool Platinum { get; set; }
        public bool HpReduction { get; set; }
        public float DurationSeconds { get; set; }

        public LiveStartMessage Copy() => (LiveStartMessage)MemberwiseClone();

        public bool Valid() => Round > 0 && PlayerId > 0 && Stream > 0 && OnlineId >= 0 &&
            FirstFrame >= 0 && FirstFrame < LiveBatch.MaxFrames && HistoryCount >= 0 && HistoryCount <= FirstFrame &&
            ResourceVersion >= 0 && MusicBytes > 0 && Hash(ChartHash) && Hash(MusicHash) &&
            BaseBpm > 0 && BaseBpm <= 100000 && ScrollSpeed >= 0 && ScrollSpeed <= 10000 &&
            Fov >= 1 && Fov <= 100 && DurationSeconds >= 0 && DurationSeconds <= 86400;

        static bool Hash(string value)
        {
            if (value == null || value.Length != 64) return false;
            foreach (char c in value) if (!Uri.IsHexDigit(c)) return false;
            return true;
        }
    }

    [MemoryPackable]
    public partial class LiveEndMessage
    {
        public int Round { get; set; }
        public byte PlayerId { get; set; }
        public int Stream { get; set; }
        public int NextFrame { get; set; }
        public bool Complete { get; set; }
        public bool Retry { get; set; }
    }

    [MemoryPackable]
    public partial class LiveScoreMessage
    {
        public int Round { get; set; }
        public byte PlayerId { get; set; }
        public int AudioMs { get; set; }
        public int Score { get; set; }
        public int Combo { get; set; }
    }
}
