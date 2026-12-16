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
    public void ReusingTheRecordingBufferAndReadingItsIndexAllocatesNothingPerFrame()
    {
        var frame = Sample();
        var bytes = new byte[frame.EncodedSize];
        frame.Encode(bytes);
        Assert.True(TouchFrame.TryReadIndex(bytes, out _, out _, out _));
        int indexed = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (uint i = 0; i < 10000; i++)
        {
            frame.Logic!.FrameIndex = i;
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
        System.Buffers.Binary.BinaryPrimitives.WriteSingleLittleEndian(nonFinite.AsSpan(62), float.NaN);
        Assert.False(TouchFrame.IsValid(nonFinite));
        foreach (var (offset, value) in new (int, byte)[] {
            (38, 2), (39, 4), (40, 255), (51, 1), // version, flags, color count, reserved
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
