using System;
using System.Buffers.Binary;

namespace CnoawaProtocol
{
    /// <summary>比赛观战的完整采样。每帧独立，缺帧后下一帧即可恢复。坐标以玩家屏幕左下角为原点。</summary>
    public sealed class TouchFrame
    {
        public const int MaxTouches = 16;
        const int Header = 38;
        const int PointBytes = 8;

        public byte PlayerId;
        public int Round;
        public int TimeMs; // 谱面时间，允许负的准备时间
        public int Score, Combo, MaxPure, Pure, Far, Lost;
        public int Width, Height;
        public int Count;
        public readonly Point[] Points = new Point[MaxTouches];

        public struct Point
        {
            public int Id;
            public ushort X, Y; // 0..65535
        }

        public static ushort Normalize(float position, int size) =>
            (ushort)Math.Round(Math.Clamp(position / Math.Max(size, 1), 0f, 1f) * 65535f);

        // 每秒几十个包，单次分配，节点验证后直接写入房内玩家编号和局号再转发。
        public byte[] Encode()
        {
            if ((uint)Count > MaxTouches) throw new ArgumentOutOfRangeException(nameof(Count));
            var bytes = new byte[Header + Count * PointBytes];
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
            for (int i = 0, j = Header; i < Count; i++, j += PointBytes)
            {
                Put(bytes, j, Points[i].Id);
                Put(bytes, j + 4, Pair(Points[i].X, Points[i].Y));
            }
            return bytes;
        }

        public static bool TryStamp(byte[] bytes, byte playerId, int round)
        {
            if (!Valid(bytes)) return false;
            bytes[0] = playerId;
            Put(bytes, 2, round);
            return true;
        }

        public static bool TryDecode(byte[] bytes, out TouchFrame? frame)
        {
            frame = null;
            if (!Valid(bytes)) return false;
            frame = new TouchFrame
            {
                PlayerId = bytes[0], Count = bytes[1], Round = Get(bytes, 2),
                TimeMs = Get(bytes, 6), Score = Get(bytes, 10), Combo = Get(bytes, 14),
                MaxPure = Get(bytes, 18), Pure = Get(bytes, 22), Far = Get(bytes, 26), Lost = Get(bytes, 30),
                Width = Get(bytes, 34) & 65535, Height = (int)((uint)Get(bytes, 34) >> 16)
            };
            for (int i = 0, j = Header; i < frame.Count; i++, j += PointBytes)
            {
                int xy = Get(bytes, j + 4);
                frame.Points[i] = new Point { Id = Get(bytes, j), X = (ushort)xy, Y = (ushort)(xy >> 16) };
            }
            return true;
        }

        static bool Valid(byte[] bytes)
        {
            if (bytes == null || bytes.Length < Header || bytes[1] > MaxTouches ||
                bytes.Length != Header + bytes[1] * PointBytes) return false;
            int size = Get(bytes, 34);
            if ((size & 65535) == 0 || (size >> 16) == 0) return false;
            for (int i = 10; i <= 30; i += 4)
                if (Get(bytes, i) < 0) return false;
            return Get(bytes, 6) >= -60000 && Get(bytes, 6) <= 24 * 60 * 60 * 1000;
        }

        static int Pair(ushort x, ushort y) => x | (y << 16);
        static int Get(byte[] b, int i) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(i, 4));
        static void Put(byte[] b, int i, int n) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(i, 4), n);
    }
}
