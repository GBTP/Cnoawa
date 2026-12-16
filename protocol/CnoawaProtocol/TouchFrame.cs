using System;
using System.Buffers.Binary;

namespace CnoawaProtocol
{
    /// <summary>比赛观战与本地回放的独立采样。坐标以玩家屏幕左下角为原点。</summary>
    public sealed class TouchFrame
    {
        public const int MaxTouches = 16;
        public const int MaxNetworkColors = 64;
        public const int MaxLocalColors = 512;
        public const int MaxPayloadSize = FrameCodec.MaxFrameSize - 1;
        const int Header = 38;
        const int PointBytes = 8;

        // 按需追加版本、标记、颜色数和颜色快照。旧触点消息不带逻辑帧，LiveBatch 和本地文件单独校验。
        const byte Version = 1, HasLogic = 1, Truncated = 2, HasTilt = 4, HasExtensions = 8;
        const int ExtensionHeader = 4, ColorBytes = 16;
        const int LogicHeader = 16, InputBytes = 20, JudgementBytes = 32;

        public byte PlayerId;
        public int Round;
        public int TimeMs; // 谱面时间，允许负的准备时间
        public int Score, Combo, MaxPure, Pure, Far, Lost;
        public int Width, Height;
        public int Count;
        public readonly Point[] Points = new Point[MaxTouches];
        public int ColorCount;
        public bool ColorsTruncated;
        public ArcColorState[] Colors = Array.Empty<ArcColorState>();
        public LogicFrame? Logic;

        public struct Point
        {
            public int Id;
            public ushort X, Y; // 0..65535
        }

        public static ushort Normalize(float position, int size) =>
            (ushort)Math.Round(Math.Clamp(position / Math.Max(size, 1), 0f, 1f) * 65535f);

        bool IncludesTilt => Logic != null && Logic.Tilt != 0f;

        public int EncodedSize
        {
            get
            {
                int size = Header + Count * PointBytes;
                if (ColorCount != 0 || ColorsTruncated || Logic != null)
                    size += ExtensionHeader + ColorCount * ColorBytes;
                if (Logic != null)
                    size += LogicHeader + (IncludesTilt ? sizeof(float) : 0)
                        + Logic.InputCount * InputBytes + Logic.JudgementCount * JudgementBytes
                        + Logic.Extensions.Length;
                return size;
            }
        }

        int CheckedSize()
        {
            if ((uint)Count > MaxTouches) throw new ArgumentOutOfRangeException(nameof(Count));
            if ((uint)ColorCount > (Logic == null ? MaxNetworkColors : MaxLocalColors) || ColorCount > Colors.Length)
                throw new ArgumentOutOfRangeException(nameof(ColorCount));
            if (Logic != null && (!ValidTilt(Logic.Tilt) ||
                (uint)Logic.InputCount > ushort.MaxValue || Logic.InputCount > Logic.Inputs.Length ||
                (uint)Logic.JudgementCount > ushort.MaxValue || Logic.JudgementCount > Logic.Judgements.Length))
                throw new ArgumentOutOfRangeException(nameof(Logic));
            int size = EncodedSize;
            if (size > MaxPayloadSize) throw new ArgumentOutOfRangeException(nameof(EncodedSize));
            return size;
        }

        public byte[] Encode()
        {
            var bytes = new byte[CheckedSize()];
            Write(bytes);
            return bytes;
        }

        // 录制可复用缓冲区，写满保留字节，避免带入上一帧数据。
        public int Encode(Span<byte> destination)
        {
            int size = CheckedSize();
            Write(destination.Slice(0, size));
            return size;
        }

        void Write(Span<byte> bytes)
        {
            bytes[0] = PlayerId;
            bytes[1] = (byte)Count;
            Put(bytes, 2, Round);
            Put(bytes, 6, TimeMs);
            Put(bytes, 10, Score);
            Put(bytes, 14, Combo);
            Put(bytes, 18, MaxPure);
            Put(bytes, 22, Pure);
            Put(bytes, 26, Far);
            Put(bytes, 30, Lost);
            Put(bytes, 34, Pair((ushort)Math.Clamp(Width, 1, 65535), (ushort)Math.Clamp(Height, 1, 65535)));
            int j = Header;
            for (int i = 0; i < Count; i++, j += PointBytes)
            {
                Put(bytes, j, Points[i].Id);
                Put(bytes, j + 4, Pair(Points[i].X, Points[i].Y));
            }
            if (j == bytes.Length) return;

            bytes[j] = Version;
            bytes[j + 1] = (byte)((Logic != null ? HasLogic : 0) | (ColorsTruncated ? Truncated : 0)
                | (IncludesTilt ? HasTilt : 0) | (Logic != null && !Logic.Extensions.IsEmpty ? HasExtensions : 0));
            Put16(bytes, j + 2, (ushort)ColorCount);
            j += ExtensionHeader;
            for (int i = 0; i < ColorCount; i++, j += ColorBytes)
            {
                var c = Colors[i];
                Put(bytes, j, c.ColorId);
                Put(bytes, j + 4, c.TouchId);
                bytes[j + 8] = (byte)c.Flags;
                bytes[j + 9] = 0;
                Put16(bytes, j + 10, c.ProtectMs);
                Put16(bytes, j + 12, c.WrongMs);
                Put16(bytes, j + 14, c.OverlapMs);
            }
            var logic = Logic;
            if (logic == null) return;
            Put(bytes, j, unchecked((int)logic.FrameIndex));
            PutFloat(bytes, j + 4, logic.ChartMs);
            PutFloat(bytes, j + 8, logic.Speed);
            Put(bytes, j + 12, Pair((ushort)logic.InputCount, (ushort)logic.JudgementCount));
            j += LogicHeader;
            if (IncludesTilt)
            {
                PutFloat(bytes, j, logic.Tilt);
                j += sizeof(float);
            }
            for (int i = 0; i < logic.InputCount; i++, j += InputBytes)
            {
                var input = logic.Inputs[i];
                Put(bytes, j, input.TouchId);
                PutFloat(bytes, j + 4, input.X);
                PutFloat(bytes, j + 8, input.Y);
                PutFloat(bytes, j + 12, input.TimeMs);
                Put(bytes, j + 16, input.Phase);
            }
            for (int i = 0; i < logic.JudgementCount; i++, j += JudgementBytes)
            {
                var hit = logic.Judgements[i];
                Put(bytes, j, hit.Kind | (hit.Result << 8) | (hit.Flags << 16));
                Put(bytes, j + 4, hit.Group);
                Put(bytes, j + 8, hit.Index);
                Put(bytes, j + 12, hit.HitTimeMs);
                Put(bytes, j + 16, hit.ColorId);
                Put(bytes, j + 20, hit.Multiplicity);
                PutFloat(bytes, j + 24, hit.DiffMs);
                PutFloat(bytes, j + 28, hit.AtMs);
            }
            logic.Extensions.CopyTo(bytes.Slice(j));
        }

        public static bool TryStamp(byte[] bytes, byte playerId, int round)
        {
            if (!Valid(bytes, false, out _)) return false;
            bytes[0] = playerId;
            Put(bytes, 2, round);
            return true;
        }

        public static bool IsValid(ReadOnlySpan<byte> bytes) => Valid(bytes, true, out _);

        // 只用于协商过的只读直播通道。逐帧输入和本机 TLV 不离开设备。
        internal static bool InspectLive(ReadOnlySpan<byte> bytes, byte player, int round, out int index, out int hitsAt)
        {
            index = hitsAt = 0;
            if (!Valid(bytes, true, out _) || bytes[0] != player || Get(bytes, 2) != round) return false;
            int j = Header + bytes[1] * PointBytes;
            if (j == bytes.Length || (bytes[j + 1] & (HasLogic | HasExtensions)) != HasLogic) return false;
            bool tilt = (bytes[j + 1] & HasTilt) != 0;
            int colors = Get16(bytes, j + 2);
            j += ExtensionHeader + colors * ColorBytes;
            index = Get(bytes, j);
            if ((uint)index >= LiveBatch.MaxFrames || Get16(bytes, j + 12) != 0 ||
                GetFloat(bytes, j + 8) != 1f || Math.Abs(GetFloat(bytes, j + 4)) > 86400000f) return false;
            hitsAt = j + LogicHeader + (tilt ? sizeof(float) : 0);
            for (int i = hitsAt; i < bytes.Length; i += JudgementBytes)
                if (Get(bytes, i + 4) < 0 || Get(bytes, i + 8) < 0 || Get(bytes, i + 20) < 1)
                    return false;
            return true;
        }

        // 只保留判定及必要的时间和计数。回补历史不需要过往触点、颜色和镜头。
        internal static int CopyHistory(ReadOnlySpan<byte> bytes, int hitsAt, Span<byte> destination)
        {
            int j = Header + bytes[1] * PointBytes;
            int logic = j + ExtensionHeader + Get16(bytes, j + 2) * ColorBytes;
            bytes.Slice(0, Header).CopyTo(destination);
            destination[1] = 0;
            destination[Header] = Version;
            destination[Header + 1] = HasLogic;
            Put16(destination, Header + 2, 0);
            bytes.Slice(logic, LogicHeader).CopyTo(destination.Slice(Header + ExtensionHeader));
            bytes.Slice(hitsAt).CopyTo(destination.Slice(Header + ExtensionHeader + LogicHeader));
            return Header + ExtensionHeader + LogicHeader + bytes.Length - hitsAt;
        }

        // 建立回放索引时跳过对象构造，判定导航与完整解码使用同一套校验。
        public static bool TryReadIndex(ReadOnlySpan<byte> bytes, out int round, out byte playerId, out bool hasJudgements)
        {
            round = playerId = 0;
            if (!Valid(bytes, true, out hasJudgements)) return false;
            round = Get(bytes, 2);
            playerId = bytes[0];
            return true;
        }

        public static bool TryDecode(ReadOnlySpan<byte> bytes, out TouchFrame? frame)
        {
            frame = null;
            if (!Valid(bytes, true, out _)) return false;
            frame = new TouchFrame
            {
                PlayerId = bytes[0], Count = bytes[1], Round = Get(bytes, 2),
                TimeMs = Get(bytes, 6), Score = Get(bytes, 10), Combo = Get(bytes, 14),
                MaxPure = Get(bytes, 18), Pure = Get(bytes, 22), Far = Get(bytes, 26), Lost = Get(bytes, 30),
                Width = Get16(bytes, 34), Height = Get16(bytes, 36)
            };
            int j = Header;
            for (int i = 0; i < frame.Count; i++, j += PointBytes)
                frame.Points[i] = new Point { Id = Get(bytes, j), X = Get16(bytes, j + 4), Y = Get16(bytes, j + 6) };
            if (bytes.Length == j) return true;

            byte flags = bytes[j + 1];
            frame.ColorsTruncated = (flags & Truncated) != 0;
            frame.ColorCount = Get16(bytes, j + 2);
            if (frame.ColorCount > 0) frame.Colors = new ArcColorState[frame.ColorCount];
            j += ExtensionHeader;
            for (int i = 0; i < frame.ColorCount; i++, j += ColorBytes)
                frame.Colors[i] = new ArcColorState
                {
                    ColorId = Get(bytes, j), TouchId = Get(bytes, j + 4), Flags = (ArcColorFlags)bytes[j + 8],
                    ProtectMs = Get16(bytes, j + 10), WrongMs = Get16(bytes, j + 12), OverlapMs = Get16(bytes, j + 14)
                };
            if ((flags & HasLogic) == 0) return true;

            var logic = frame.Logic = new LogicFrame
            {
                FrameIndex = unchecked((uint)Get(bytes, j)), ChartMs = GetFloat(bytes, j + 4), Speed = GetFloat(bytes, j + 8),
                InputCount = Get16(bytes, j + 12), JudgementCount = Get16(bytes, j + 14)
            };
            if (logic.InputCount > 0) logic.Inputs = new ReplayInput[logic.InputCount];
            if (logic.JudgementCount > 0) logic.Judgements = new ReplayJudgement[logic.JudgementCount];
            j += LogicHeader;
            if ((flags & HasTilt) != 0)
            {
                logic.Tilt = GetFloat(bytes, j);
                j += sizeof(float);
            }
            for (int i = 0; i < logic.InputCount; i++, j += InputBytes)
                logic.Inputs[i] = new ReplayInput
                {
                    TouchId = Get(bytes, j), X = GetFloat(bytes, j + 4), Y = GetFloat(bytes, j + 8),
                    TimeMs = GetFloat(bytes, j + 12), Phase = bytes[j + 16]
                };
            for (int i = 0; i < logic.JudgementCount; i++, j += JudgementBytes)
                logic.Judgements[i] = new ReplayJudgement
                {
                    Kind = bytes[j], Result = bytes[j + 1], Flags = bytes[j + 2], Group = Get(bytes, j + 4),
                    Index = Get(bytes, j + 8), HitTimeMs = Get(bytes, j + 12), ColorId = Get(bytes, j + 16),
                    Multiplicity = Get(bytes, j + 20), DiffMs = GetFloat(bytes, j + 24), AtMs = GetFloat(bytes, j + 28)
                };
            if ((flags & HasExtensions) != 0) logic.LoadExtensions(bytes.Slice(j));
            return true;
        }

        // 在分配数组或转发前验证长度和版本。节点不接受本地输入和判定记录。
        static bool Valid(ReadOnlySpan<byte> bytes, bool allowLogic, out bool hasJudgements)
        {
            hasJudgements = false;
            if (bytes.Length < Header || bytes.Length > MaxPayloadSize || bytes[1] > MaxTouches) return false;
            int j = Header + bytes[1] * PointBytes;
            if (bytes.Length < j || Get16(bytes, 34) == 0 || Get16(bytes, 36) == 0) return false;
            for (int i = 10; i <= 30; i += 4)
                if (Get(bytes, i) < 0) return false;
            if (Get(bytes, 6) < -60000 || Get(bytes, 6) > 24 * 60 * 60 * 1000) return false;
            if (j == bytes.Length) return true;

            if (bytes.Length - j < ExtensionHeader || bytes[j] != Version) return false;
            byte flags = bytes[j + 1];
            bool local = (flags & HasLogic) != 0;
            if ((flags & ~(HasLogic | Truncated | HasTilt | HasExtensions)) != 0 || (local && !allowLogic)) return false;
            if (!local && (flags & (HasTilt | HasExtensions)) != 0) return false;
            int count = Get16(bytes, j + 2);
            j += ExtensionHeader;
            if (count > (local ? MaxLocalColors : MaxNetworkColors) || bytes.Length - j < count * ColorBytes) return false;
            for (int i = 0; i < count; i++, j += ColorBytes)
                if (bytes[j + 9] != 0) return false;
            if (!local) return bytes.Length == j;

            if (bytes.Length - j < LogicHeader || !Finite(bytes, j + 4) || !Finite(bytes, j + 8)) return false;
            int inputs = Get16(bytes, j + 12), hits = Get16(bytes, j + 14);
            j += LogicHeader;
            if ((flags & HasTilt) != 0)
            {
                if (bytes.Length - j < sizeof(float) || !ValidTilt(GetFloat(bytes, j))) return false;
                j += sizeof(float);
            }
            int tail = j + inputs * InputBytes + hits * JudgementBytes;
            if (tail > bytes.Length) return false;
            if ((flags & HasExtensions) != 0)
            {
                if (!LogicFrame.ValidExtensions(bytes.Slice(tail))) return false;
            }
            else if (tail != bytes.Length) return false;
            for (int i = 0; i < inputs; i++, j += InputBytes)
            {
                int phase = Get(bytes, j + 16); // 包含三个必须为零的保留字节
                if (phase < 1 || phase > 5 || !Finite(bytes, j + 4) || !Finite(bytes, j + 8) || !Finite(bytes, j + 12))
                    return false;
            }
            for (int i = 0; i < hits; i++, j += JudgementBytes)
                if (bytes[j] > 3 || bytes[j + 1] > 5 || bytes[j + 2] > 7 || bytes[j + 3] != 0 ||
                    !Finite(bytes, j + 24) || !Finite(bytes, j + 28)) return false;
            hasJudgements = hits != 0;
            return true;
        }

        static bool ValidTilt(float tilt) => Math.Abs(tilt) <= LogicFrame.MaxTilt;
        static int Pair(ushort x, ushort y) => x | (y << 16);
        static ushort Get16(ReadOnlySpan<byte> b, int i) => BinaryPrimitives.ReadUInt16LittleEndian(b.Slice(i));
        static int Get(ReadOnlySpan<byte> b, int i) => BinaryPrimitives.ReadInt32LittleEndian(b.Slice(i));
        static float GetFloat(ReadOnlySpan<byte> b, int i) => BitConverter.Int32BitsToSingle(Get(b, i));
        static bool Finite(ReadOnlySpan<byte> b, int i) => (Get(b, i) & 0x7f800000) != 0x7f800000;
        static void Put16(Span<byte> b, int i, ushort n) => BinaryPrimitives.WriteUInt16LittleEndian(b.Slice(i), n);
        static void Put(Span<byte> b, int i, int n) => BinaryPrimitives.WriteInt32LittleEndian(b.Slice(i), n);
        static void PutFloat(Span<byte> b, int i, float n) => Put(b, i, BitConverter.SingleToInt32Bits(n));
    }
}
