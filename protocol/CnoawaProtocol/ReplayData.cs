using System;
using System.Buffers.Binary;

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

    // 逐逻辑帧数据供回放和只读直播共用。原始输入和 TLV 仅保存在本机。数组可复用，只有 Count 范围内的元素有效。
    public sealed class LogicFrame
    {
        public const float MaxTilt = 0.05f;
        public uint FrameIndex;
        public float ChartMs;
        public float Speed = 1;
        public float Tilt; // 本帧平滑后的相机倾斜量，省略时为 0，不继承上一帧。
        public int InputCount, JudgementCount;
        public ReplayInput[] Inputs = Array.Empty<ReplayInput>();
        public ReplayJudgement[] Judgements = Array.Empty<ReplayJudgement>();

        // 帧尾 TLV，共用一个可复用的缓冲区。未知字段保持原始顺序，不为每个字段分配对象。
        const int FieldHeader = 4;
        byte[] _extensions = Array.Empty<byte>();
        int _extensionBytes;
        internal ReadOnlySpan<byte> Extensions => _extensions.AsSpan(0, _extensionBytes);

        public void AddExtension(ushort id, ReadOnlySpan<byte> value)
        {
            if (id == 0) throw new ArgumentOutOfRangeException(nameof(id));
            if (value.Length > TouchFrame.MaxPayloadSize - _extensionBytes - FieldHeader)
                throw new ArgumentOutOfRangeException(nameof(value));
            int end = _extensionBytes + FieldHeader + value.Length;
            if (end > _extensions.Length)
                Array.Resize(ref _extensions, Math.Min(TouchFrame.MaxPayloadSize, Math.Max(end, _extensions.Length * 2)));
            var field = _extensions.AsSpan(_extensionBytes);
            BinaryPrimitives.WriteUInt16LittleEndian(field, id);
            BinaryPrimitives.WriteUInt16LittleEndian(field.Slice(2), (ushort)value.Length);
            value.CopyTo(field.Slice(FieldHeader));
            _extensionBytes = end;
        }

        public void ClearExtensions() => _extensionBytes = 0;

        // 同一编号重复出现时取最后一项。返回的值仅在本帧缓冲区复用前有效。
        public bool TryGetExtension(ushort id, out ReadOnlySpan<byte> value)
        {
            if (id == 0) throw new ArgumentOutOfRangeException(nameof(id));
            return ScanExtensions(Extensions, id, out value);
        }

        internal static bool ValidExtensions(ReadOnlySpan<byte> data) =>
            !data.IsEmpty && ScanExtensions(data, 0, out _);

        static bool ScanExtensions(ReadOnlySpan<byte> data, ushort wanted, out ReadOnlySpan<byte> value)
        {
            value = default;
            bool found = wanted == 0; // 0 保留给建索引时的纯校验。
            while (!data.IsEmpty)
            {
                if (data.Length < FieldHeader) return false;
                ushort id = BinaryPrimitives.ReadUInt16LittleEndian(data);
                int length = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(2));
                data = data.Slice(FieldHeader);
                if (id == 0 || length > data.Length) return false;
                if (id == wanted)
                {
                    value = data.Slice(0, length);
                    found = true;
                }
                data = data.Slice(length);
            }
            return found;
        }

        // 仅由解码器在整帧校验通过后调用。读取器的输入缓冲区会在下一帧被覆盖。
        internal void LoadExtensions(ReadOnlySpan<byte> data)
        {
            _extensions = data.ToArray();
            _extensionBytes = data.Length;
        }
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
