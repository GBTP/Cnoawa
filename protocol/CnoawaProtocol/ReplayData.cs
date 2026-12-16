using System;

namespace CnoawaProtocol
{
    [Flags]
    public enum ArcColorFlags : byte
    {
        None = 0,
        Bound = 1,
        Touching = 2,
        Released = 4,
        Protected = 8,
        WrongHand = 16,
        Overlap = 32,
        Free = 64,
        GroupEnded = 128
    }

    // 观战与回放共享每个 colorId 的独立快照。计时器是当前剩余毫秒数。
    public struct ArcColorState
    {
        public int ColorId, TouchId; // 未绑定时 TouchId = -1
        public ArcColorFlags Flags;
        public ushort ProtectMs, WrongMs, OverlapMs;
    }

    // 以下逐逻辑帧数据仅写入本地回放。数组可复用，只有 Count 范围内的元素有效。
    public sealed class LogicFrame
    {
        public uint FrameIndex;
        public float ChartMs;
        public float Speed = 1;
        public int InputCount, JudgementCount;
        public ReplayInput[] Inputs = Array.Empty<ReplayInput>();
        public ReplayJudgement[] Judgements = Array.Empty<ReplayJudgement>();
    }

    public struct ReplayInput
    {
        public int TouchId;
        public float X, Y, TimeMs;
        public byte Phase; // 1 Down, 2 Move, 3 Stationary, 4 Up, 5 Cancel
    }

    public struct ReplayJudgement
    {
        public byte Kind;   // 0 Tap, 1 ArcTap, 2 Hold, 3 Arc
        public byte Result; // 0 MaxPure, 1 PureEarly, 2 PureLate, 3 FarEarly, 4 FarLate, 5 Lost
        public byte Flags;  // 1 autoplay, 2 missed, 4 diffKnown
        public int Group, Index, HitTimeMs, ColorId, Multiplicity;
        public float DiffMs, AtMs;
    }
}
