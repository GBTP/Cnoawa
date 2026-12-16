using System.Buffers.Binary;
using CnoawaProtocol;
using Xunit;

namespace Cnoawa.Tests;

public class TouchFrameTests
{
    static TouchFrame Sample() => new()
    {
        PlayerId = 7, Round = 3, Width = 1920, Height = 1080, TimeMs = -10,
        ColorCount = 1, ColorsTruncated = true,
        Colors = [new ArcColorState
        {
            ColorId = 777, TouchId = -1, Flags = ArcColorFlags.Released | ArcColorFlags.Protected,
            ProtectMs = 95, OverlapMs = 65535
        }, default],
        Logic = new LogicFrame
        {
            FrameIndex = uint.MaxValue, ChartMs = -10.5f, Speed = 0.5f,
            InputCount = 1,
            Inputs = [new ReplayInput { TouchId = 44, X = 1.5f, Y = -2, TimeMs = -10, Phase = 4 }, default],
            JudgementCount = 1,
            Judgements = [new ReplayJudgement
            {
                Kind = 3, Result = 2, Flags = 4, Group = 8, Index = 55, HitTimeMs = -11,
                ColorId = 777, Multiplicity = 2, DiffMs = 0.5f, AtMs = -10.5f
            }, default]
        }
    };

    [Fact]
    public void LocalBufferWritesOnlyActiveRecordsAndRoundTripsExactly()
    {
        var frame = Sample();
        var expected = Convert.FromHexString(
            "070003000000F6FFFFFF00000000000000000000000000000000000000000000000080073804" +
            "01030100" + "09030000FFFFFFFF0C005F000000FFFF" +
            "FFFFFFFF000028C10000003F01000100" +
            "2C0000000000C03F000000C0000020C104000000" +
            "030204000800000037000000F5FFFFFF09030000020000000000003F000028C1");
        Assert.Equal(expected.Length, frame.EncodedSize);
        var buffer = Enumerable.Repeat((byte)0xFF, expected.Length + 1).ToArray();
        Assert.Equal(expected.Length, frame.Encode(buffer));
        Assert.Equal(0xFF, buffer[^1]);
        Assert.Equal(expected, buffer[..^1]);
        Assert.False(TouchFrame.TryStamp(expected, 99, 7));
        Assert.True(TouchFrame.TryDecode(expected, out var decoded));
        Assert.True(decoded!.ColorsTruncated);
        Assert.Equal(frame.Colors[0], Assert.Single(decoded.Colors));
        Assert.Equal(uint.MaxValue, decoded.Logic!.FrameIndex);
        Assert.Equal(frame.Logic!.Inputs[0], Assert.Single(decoded.Logic.Inputs));
        Assert.Equal(frame.Logic.Judgements[0], Assert.Single(decoded.Logic.Judgements));
        Assert.Equal(expected, decoded.Encode());
    }

    [Fact]
    public void OnlyNonzeroTiltAddsFourBytesAndEachFrameStandsAlone()
    {
        var frame = Sample();
        var logic = frame.Logic!;
        var flat = frame.Encode();
        var buffer = new byte[flat.Length + sizeof(float)];
        const int flags = 38 + 1, afterLogicHeader = 38 + 4 + 16 + 16;
        foreach (float tilt in new[] { 0.05f, -0.05f, 0f, 0.000001f, -0f })
        {
            logic.Tilt = tilt;
            int size = frame.Encode(buffer);
            Assert.Equal(tilt == 0f ? flat.Length : buffer.Length, size);
            Assert.Equal(size, frame.EncodedSize);
            var bytes = buffer[..size];
            if (tilt == 0f)
                Assert.Equal(flat, bytes);
            else
            {
                Assert.Equal((byte)(flat[flags] | 4), bytes[flags]);
                Assert.Equal(tilt, BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(afterLogicHeader)));
            }
            Assert.False(TouchFrame.TryStamp(bytes, 1, 1));
            Assert.True(TouchFrame.TryReadIndex(bytes, out _, out _, out bool hasHits));
            Assert.True(hasHits);
            Assert.True(TouchFrame.TryDecode(bytes, out var decoded));
            Assert.Equal(tilt, decoded!.Logic!.Tilt);
            Assert.Equal(logic.Inputs[0], Assert.Single(decoded.Logic.Inputs));
            Assert.Equal(logic.Judgements[0], Assert.Single(decoded.Logic.Judgements));
            Assert.Equal(bytes, decoded.Encode());
        }
    }

    [Fact]
    public void TiltRequiresACompleteLocalFrameAndInRangeValue()
    {
        var frame = new TouchFrame { Logic = new LogicFrame { Tilt = 0.01f } };
        var bytes = frame.Encode();
        Assert.Equal(38 + 4 + 16 + 4, bytes.Length);
        for (int missing = 1; missing <= sizeof(float); missing++)
            Assert.False(TouchFrame.TryDecode(bytes.AsSpan(0, bytes.Length - missing), out _));
        foreach (float bad in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0.051f, -0.051f })
        {
            frame.Logic.Tilt = bad;
            Assert.Throws<ArgumentOutOfRangeException>(() => frame.Encode());
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(bytes.Length - sizeof(float)), bad);
            Assert.False(TouchFrame.TryDecode(bytes, out _));
            Assert.False(TouchFrame.TryReadIndex(bytes, out _, out _, out _));
        }

        frame.Logic = null;
        frame.ColorsTruncated = true;
        var network = frame.Encode();
        network[39] |= 4;
        Assert.False(TouchFrame.TryStamp(network, 1, 1));
        Assert.False(TouchFrame.IsValid(network));
    }

    [Fact]
    public void UnknownExtensionsRoundTripAfterJudgementsAndClearWithoutOverhead()
    {
        var frame = Sample();
        var logic = frame.Logic!;
        logic.Tilt = -0.02f;
        var original = frame.Encode();
        logic.AddExtension(0x1234, [0xab, 0xcd]);
        logic.AddExtension(ushort.MaxValue, []);
        logic.AddExtension(0x1234, [0xef]);
        byte[] expected = [.. original, .. Convert.FromHexString("34120200ABCD" + "FFFF0000" + "34120100EF")];
        expected[39] |= 8;
        var bytes = frame.Encode();
        Assert.Equal(expected, bytes);
        Assert.False(TouchFrame.TryStamp(bytes, 1, 1));
        Assert.True(TouchFrame.TryReadIndex(bytes, out _, out _, out bool hasHits));
        Assert.True(hasHits);
        Assert.True(TouchFrame.TryDecode(bytes, out var decoded));
        Array.Clear(bytes); // The reader reuses its input buffer.
        var read = decoded!.Logic!;
        Assert.True(read.TryGetExtension(0x1234, out var last));
        Assert.True(last.SequenceEqual([(byte)0xef]));
        Assert.True(read.TryGetExtension(ushort.MaxValue, out var empty));
        Assert.True(empty.IsEmpty);
        Assert.False(read.TryGetExtension(1, out _));
        Assert.Equal(expected, decoded.Encode());
        read.ClearExtensions();
        Assert.False(read.TryGetExtension(0x1234, out _));
        Assert.Equal(original, decoded.Encode());
    }

    [Fact]
    public void InvalidExtensionFlagsIdsAndLengthsFailIndexingAndDecoding()
    {
        static void Reject(byte[] bytes)
        {
            Assert.False(TouchFrame.TryReadIndex(bytes, out _, out _, out bool hasHits));
            Assert.False(hasHits);
            Assert.False(TouchFrame.TryDecode(bytes, out _));
        }

        var frame = Sample();
        var prefix = frame.Encode();
        byte[] field = [1, 0, 2, 0, 11, 22];
        Reject([.. prefix, .. field]); // Missing flag.
        prefix[39] |= 8;
        for (int length = 0; length < field.Length; length++)
            Reject([.. prefix, .. field[..length]]);
        Reject([.. prefix, .. field, 0, 0, 0, 0]); // Zero ID after a valid field.
        Reject([.. prefix, .. field, 2, 0, 255, 255]);
        frame.Logic = null;
        var network = frame.Encode();
        network[39] |= 8;
        Reject(network);
        Assert.False(TouchFrame.TryStamp(network, 1, 1));
    }

    [Fact]
    public void ExtensionsRespectBothFieldAndFrameSizeLimits()
    {
        var frame = new TouchFrame { Logic = new LogicFrame() };
        var logic = frame.Logic;
        Assert.Throws<ArgumentOutOfRangeException>(() => logic.AddExtension(0, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => logic.AddExtension(1, new byte[ushort.MaxValue + 1]));
        logic.AddExtension(1, new byte[TouchFrame.MaxPayloadSize - frame.EncodedSize - 4]);
        var bytes = frame.Encode();
        Assert.Equal(TouchFrame.MaxPayloadSize, bytes.Length);
        Assert.True(TouchFrame.TryReadIndex(bytes, out _, out _, out bool hasHits));
        Assert.False(hasHits);
        logic.AddExtension(2, []);
        Assert.Throws<ArgumentOutOfRangeException>(() => frame.Encode());
        Assert.Throws<ArgumentOutOfRangeException>(() => logic.AddExtension(3, new byte[64]));
    }

    [Fact]
    public void ReusingTheRecordingBufferAndReadingItsIndexAllocatesNothingPerFrame()
    {
        var frame = Sample();
        var logic = frame.Logic!;
        logic.Tilt = 0.025f;
        ReadOnlySpan<byte> data = [1, 2, 3];
        logic.AddExtension(1, data);
        var bytes = new byte[frame.EncodedSize];
        frame.Encode(bytes);
        Assert.True(TouchFrame.TryReadIndex(bytes, out _, out _, out _));
        int indexed = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (uint i = 0; i < 10000; i++)
        {
            logic.FrameIndex = i;
            logic.ClearExtensions();
            logic.AddExtension(1, data);
            frame.Encode(bytes);
            if (TouchFrame.TryReadIndex(bytes, out _, out _, out bool hasHits) && hasHits) indexed++;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(10000, indexed);
        Assert.Equal(0L, allocated);
    }

    [Fact]
    public void IndexOnlyMarksValidLocalFramesWithJudgements()
    {
        var frame = Sample();
        var bytes = frame.Encode();
        Assert.True(TouchFrame.TryReadIndex(bytes, out int round, out byte player, out bool hasHits));
        Assert.Equal(frame.Round, round);
        Assert.Equal(frame.PlayerId, player);
        Assert.True(hasHits);
        Assert.False(TouchFrame.TryReadIndex(bytes.AsSpan(0, bytes.Length - 1), out _, out _, out hasHits));
        Assert.False(hasHits);
        frame.Logic!.JudgementCount = 0;
        Assert.True(TouchFrame.TryReadIndex(frame.Encode(), out _, out _, out hasHits));
        Assert.False(hasHits);
        frame.Logic = null;
        Assert.True(TouchFrame.TryReadIndex(frame.Encode(), out _, out _, out hasHits));
        Assert.False(hasHits);
    }

    [Fact]
    public void EmptyColorsUseNoExtraBytesAndNetworkAndFileLimitsAreEnforced()
    {
        var frame = new TouchFrame { Count = TouchFrame.MaxTouches };
        var pointsOnly = frame.Encode();
        Assert.Equal(38 + 16 * 8, pointsOnly.Length);
        Assert.True(TouchFrame.TryStamp(pointsOnly, 0, 0));
        frame.Colors = new ArcColorState[TouchFrame.MaxLocalColors + 1];
        frame.ColorCount = TouchFrame.MaxNetworkColors;
        var network = frame.Encode();
        Assert.Equal(pointsOnly, network[..pointsOnly.Length]);
        Assert.True(TouchFrame.TryStamp(network, 2, 3));
        frame.ColorCount++;
        Assert.Throws<ArgumentOutOfRangeException>(() => frame.Encode());
        Array.Resize(ref network, network.Length + 16);
        network[pointsOnly.Length + 2]++;
        Assert.False(TouchFrame.TryStamp(network, 2, 3));
        frame.Logic = new LogicFrame();
        frame.ColorCount = TouchFrame.MaxLocalColors;
        Assert.True(TouchFrame.IsValid(frame.Encode()));
        frame.ColorCount++;
        Assert.Throws<ArgumentOutOfRangeException>(() => frame.Encode());
        frame.ColorCount = 0;
        frame.Logic.JudgementCount = 2048;
        frame.Logic.Judgements = new ReplayJudgement[2048];
        Assert.True(frame.EncodedSize > TouchFrame.MaxPayloadSize);
        Assert.Throws<ArgumentOutOfRangeException>(() => frame.Encode());
    }

    [Fact]
    public void TruncatedAndMalformedFramesAreRejectedBeforeDecoding()
    {
        var bytes = Sample().Encode();
        for (int length = 0; length < bytes.Length; length++)
            Assert.Equal(length == 38, TouchFrame.IsValid(bytes.AsSpan(0, length)));
        Assert.False(TouchFrame.IsValid([.. bytes, 0]));
        var nonFinite = bytes.ToArray();
        BinaryPrimitives.WriteSingleLittleEndian(nonFinite.AsSpan(62), float.NaN);
        Assert.False(TouchFrame.IsValid(nonFinite));
        foreach (var (offset, value) in new (int, byte)[] {
            (38, 2), (39, 16), (40, 255), (51, 1), // version, flags, color count, reserved
            (70, 255), (90, 0), (91, 1), // count, phase, reserved
            (94, 4), (95, 6), (96, 8), (97, 1) }) // kind, result, flags, reserved
        {
            var bad = bytes.ToArray();
            bad[offset] = value;
            Assert.False(TouchFrame.TryDecode(bad, out var result), $"offset {offset}");
            Assert.Null(result);
        }
    }
}
