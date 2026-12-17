#nullable enable
using System;
using System.Buffers.Binary;

namespace CnoawaProtocol
{
    // 包头 [座号 1][轮次 4][流代次 4]，后接多个不可分割的逻辑帧。
    // 单帧 [后续长度 2][相对音乐零点 4][按住数量 2][按住物件...][TouchFrame]。
    // 数量 0xffff 表示沿用，0 表示全部释放。按放变化与判定不能跨包拆开。
    public static class LiveBatch
    {
        public const byte Version = 2;
        public const int MaxFrames = 2000000;
        public const int Header = 9;
        public const int MaxRecord = TouchFrame.MaxPayloadSize - Header;
        public const int PrefixLimit = 2 * 1024 * 1024;
        public const int WindowBytes = 1024 * 1024;
        public const int WindowMs = 3000;
        public static void WriteHeader(Span<byte> bytes, byte player, int round, int stream)
        {
            bytes[0] = player;
            BinaryPrimitives.WriteInt32LittleEndian(bytes.Slice(1), round);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.Slice(5), stream);
        }

        public static bool Matches(ReadOnlySpan<byte> bytes, byte player, int round, int stream) =>
            bytes.Length > Header && bytes.Length <= TouchFrame.MaxPayloadSize && bytes[0] == player &&
            BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(1)) == round &&
            BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(5)) == stream;

        public static int Size(TouchFrame frame, int contacts) => 8 + contacts * sizeof(long) + frame.EncodedSize;

        public static int WriteFrame(Span<byte> bytes, int audioMs, TouchFrame frame, bool changed,
            ReadOnlySpan<long> contacts)
        {
            if (!changed) contacts = default;
            int length = Size(frame, contacts.Length);
            if (length > MaxRecord) throw new ArgumentOutOfRangeException(nameof(frame));
            BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)(length - 2));
            BinaryPrimitives.WriteInt32LittleEndian(bytes.Slice(2), audioMs);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.Slice(6), changed ? (ushort)contacts.Length : ushort.MaxValue);
            int offset = 8;
            foreach (long key in contacts)
            {
                BinaryPrimitives.WriteInt64LittleEndian(bytes.Slice(offset), key);
                offset += sizeof(long);
            }
            return offset + frame.Encode(bytes.Slice(offset));
        }

        public readonly ref struct Record
        {
            public readonly int FrameIndex, AudioMs;
            public readonly bool Changes, HasContacts;
            public readonly ReadOnlySpan<byte> Frame;
            readonly ReadOnlySpan<byte> _prefix;
            readonly int _hitsAt;

            internal Record(ReadOnlySpan<byte> bytes, int offset, int frame, int audioMs, bool changed, int hitsAt)
            {
                FrameIndex = frame;
                AudioMs = audioMs;
                HasContacts = changed;
                _prefix = bytes.Slice(0, offset);
                Frame = bytes.Slice(offset);
                _hitsAt = hitsAt;
                Changes = changed || hitsAt < Frame.Length;
            }

            public long[]? Contacts()
            {
                if (!HasContacts) return null;
                if (_prefix.Length == 8) return Array.Empty<long>();
                var result = new long[(_prefix.Length - 8) / 8];
                for (int i = 0; i < result.Length; i++)
                    result[i] = BinaryPrimitives.ReadInt64LittleEndian(_prefix.Slice(8 + i * 8));
                return result;
            }

            public int Size => _prefix.Length + Frame.Length;
            internal int CopyHistory(Span<byte> destination)
            {
                _prefix.CopyTo(destination);
                int length = _prefix.Length + TouchFrame.CopyHistory(Frame, _hitsAt, destination.Slice(_prefix.Length));
                BinaryPrimitives.WriteUInt16LittleEndian(destination, (ushort)(length - 2));
                return length;
            }
        }

        public static bool TryRead(ReadOnlySpan<byte> bytes, byte player, int round, out Record record)
        {
            record = default;
            if (bytes.Length < 8) return false;
            int length = BinaryPrimitives.ReadUInt16LittleEndian(bytes) + 2;
            int time = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(2));
            int count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6));
            bool change = count != ushort.MaxValue;
            int offset = 8 + (change ? count * sizeof(long) : 0);
            if (time < -60000 || time > 86400000 || length > MaxRecord || length > bytes.Length || length < offset)
                return false;
            for (int i = 8; i < offset; i += 8)
                if (BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(i + 4)) < 0) return false;
            bytes = bytes.Slice(0, length);
            if (!TouchFrame.InspectLive(bytes.Slice(offset), player, round, out int index, out int hitsAt)) return false;
            record = new Record(bytes, offset, index, time, change, hitsAt);
            return true;
        }

        // 先验证整批，成功后才推进游标，不能先转发半包再发现尾部非法。
        public struct Cursor
        {
            public int NextFrame, RemainingHistory, LastHistory, LastTime;
            public Cursor(LiveStartMessage source)
            {
                NextFrame = source.FirstFrame;
                RemainingHistory = source.HistoryCount;
                LastHistory = -1;
                LastTime = int.MinValue;
            }

            public bool Accept(ReadOnlySpan<byte> packet, LiveStartMessage source, bool history)
            {
                if (!Matches(packet, source.PlayerId, source.Round, source.Stream)) return false;
                var rest = packet.Slice(Header);
                var next = this;
                while (rest.Length != 0)
                {
                    if (!TryRead(rest, source.PlayerId, source.Round, out var entry) || entry.AudioMs < next.LastTime)
                        return false;
                    if (history)
                    {
                        if (!entry.Changes || next.RemainingHistory == 0 || entry.FrameIndex >= next.NextFrame ||
                            entry.FrameIndex <= next.LastHistory) return false;
                        next.RemainingHistory--;
                        next.LastHistory = entry.FrameIndex;
                    }
                    else if (next.RemainingHistory != 0 || entry.FrameIndex != next.NextFrame++) return false;
                    next.LastTime = entry.AudioMs;
                    rest = rest.Slice(entry.Size);
                }
                this = next;
                return true;
            }
        }

        // 稀疏历史只存改变音符状态的帧。按需分块，只有订阅视角时才生成出站包。
        public sealed class History
        {
            byte[] _data = Array.Empty<byte>();
            public int Length { get; private set; }
            public int Count { get; private set; }
            public bool Full { get; private set; }

            public void Append(ReadOnlySpan<byte> records, byte player, int round)
            {
                while (!records.IsEmpty && !Full)
                {
                    if (!TryRead(records, player, round, out var entry)) { Full = true; return; }
                    if (entry.Changes)
                    {
                        int needed = Length + entry.Size;
                        if (needed > PrefixLimit) { Full = true; return; }
                        if (needed > _data.Length)
                            Array.Resize(ref _data, Math.Min(PrefixLimit, Math.Max(needed, Math.Max(4096, _data.Length * 2))));
                        Length += entry.CopyHistory(_data.AsSpan(Length));
                        Count++;
                    }
                    records = records.Slice(entry.Size);
                }
            }

            public byte[] Packet(byte player, int round, int stream, ref int offset, int end)
            {
                if (offset < 0 || offset >= end || end > Length) throw new ArgumentOutOfRangeException(nameof(offset));
                int start = offset;
                while (offset < end)
                {
                    int size = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(offset)) + 2;
                    if (offset > start && offset - start + size > 32768) break;
                    offset += size;
                }
                var packet = new byte[Header + offset - start];
                WriteHeader(packet, player, round, stream);
                _data.AsSpan(start, offset - start).CopyTo(packet.AsSpan(Header));
                return packet;
            }
        }
    }
}
