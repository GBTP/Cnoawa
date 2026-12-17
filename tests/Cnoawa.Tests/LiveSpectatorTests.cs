using CnoawaProtocol;
using MemoryPack;
using Xunit;

namespace Cnoawa.Tests;

public partial class RoomTests
{
    static int StreamId(Peer p) => MemoryPackSerializer.Deserialize<LiveDemandMessage>(
        p.Messages.Last(m => m.Type == MessageType.LiveDemand).Payload)!.Stream;

    static LiveStartMessage Profile(Peer p, int round = 1) => new()
    {
        PlayerId = p.PlayerId, OnlineId = 1, Round = round, Stream = StreamId(p),
        ChartHash = new string('A', 64), MusicHash = new string('0', 64), MusicBytes = 8192,
        BaseBpm = 120, ScrollSpeed = 3.5f, Fov = 10, DurationSeconds = 30
    };

    static TouchFrame SampleLive(int index, byte player = 1, bool hit = false)
    {
        var f = new TouchFrame
        {
            Count = 1, Width = 1280, Height = 720, Round = 1, PlayerId = player,
            ColorCount = 1, Colors = [new ArcColorState { ColorId = 21 }],
            Logic = new LogicFrame { FrameIndex = (uint)index, ChartMs = index * 8.3f, Tilt = -.02f }
        };
        if (hit)
        {
            f.Logic.JudgementCount = 1;
            f.Logic.Judgements = [new ReplayJudgement { Kind = 3, Multiplicity = 1, Index = 8 }];
        }
        return f;
    }

    static byte[] Frames(LiveStartMessage start, params (int audio, TouchFrame data, long[]? contacts)[] frames)
    {
        byte[] data = new byte[65535];
        LiveBatch.WriteHeader(data, start.PlayerId, start.Round, start.Stream);
        int offset = LiveBatch.Header;
        foreach (var entry in frames)
            offset += LiveBatch.WriteFrame(data.AsSpan(offset), entry.audio, entry.data, entry.contacts != null, entry.contacts);
        return data[..offset];
    }

    static void Select(Room room, Peer viewer, byte primary, byte candidate = 0, byte refresh = 0, int round = 1) =>
        room.Send(viewer, MessageType.LiveSelect,
            new LiveSelectMessage { Primary = primary, Candidate = candidate, Refresh = refresh, Round = round });

    [Fact]
    public void PlayerArchiveIsMatchHostOnlyAndLockedAfterLobby()
    {
        using var normal = new Room();
        normal.Host.HandleMessage(normal.Peers[0], MessageType.MatchArchive, [1]);
        Assert.DoesNotContain(normal.Peers[1].Messages, m => m.Type == MessageType.MatchArchive);
        using var r = new Room(2, true);
        var spectator = new Peer(99);
        Assert.True(r.Host.TryWatch(spectator));
        foreach (var peer in new[] { r.Peers[1], spectator })
            r.Host.HandleMessage(peer, MessageType.MatchArchive, [1]);
        r.Host.HandleMessage(r.Peers[0], MessageType.MatchArchive, [2]);
        Assert.DoesNotContain(r.Peers[0].Messages, m => m.Type == MessageType.MatchArchive);
        r.Host.HandleMessage(r.Peers[0], MessageType.MatchArchive, [1]);
        foreach (var p in r.Peers)
            Assert.Equal((byte)1, Assert.Single(p.Messages, m => m.Type == MessageType.MatchArchive).Payload.Single());
        Assert.DoesNotContain(spectator.Messages, m => m.Type == MessageType.MatchArchive);
        r.Host.RemovePlayer(r.Peers[1]);
        var late = new Peer(55);
        r.Host.HandleJoin(late);
        Assert.Equal((byte)1, Assert.Single(late.Messages, m => m.Type == MessageType.MatchArchive).Payload.Single());
        r.Send(r.Peers[0], MessageType.EnterChartSelect);
        r.Host.HandleMessage(r.Peers[0], MessageType.MatchArchive, [0]);
        Assert.Single(late.Messages, m => m.Type == MessageType.MatchArchive);
    }

    [Fact]
    public void RecordingAllIsPerViewerAndSwitchesWithoutReplayingOrStoppingFeeds()
    {
        using var r = new Room(16, true);
        var recorder = new Peer(71);
        var single = new Peer(72);
        Assert.True(r.Host.TryWatch(recorder));
        Assert.True(r.Host.TryWatch(single));
        r.Play(true);
        var select = new LiveSelectMessage { Primary = 1, Round = 1, RecordAll = true };
        r.Send(recorder, MessageType.LiveSelect, select);
        Assert.True(recorder.Single<LiveStatusMessage>(MessageType.LiveStatus).AllFeeds);
        Select(r, single, 1);
        foreach (var p in r.Peers) r.Load(p);
        var streams = r.Peers.Select(StreamId).ToArray();
        Assert.All(streams, s => Assert.True(s > 0));
        foreach (var p in r.Peers)
        {
            var start = Profile(p);
            r.Send(p, MessageType.LiveStart, start);
            r.Host.HandleMessage(p, MessageType.LiveFrames, Frames(start, (-2300, SampleLive(0, p.PlayerId), null)));
        }
        select.Candidate = 16;
        r.Send(recorder, MessageType.LiveSelect, select);
        select.Primary = 16;
        select.Candidate = 0;
        r.Send(recorder, MessageType.LiveSelect, select);
        Assert.Equal(streams, r.Peers.Select(StreamId));
        Assert.Equal(16, recorder.Messages.Count(m => m.Type == MessageType.LiveFrames));
        Assert.Equal(16, recorder.Messages.Count(m => m.Type == MessageType.LiveStart));
        Assert.Single(single.Messages, m => m.Type == MessageType.LiveFrames);
        r.Host.RemovePlayer(recorder);
        Assert.Equal(streams[0], StreamId(r.Peers[0]));
        Assert.All(r.Peers.Skip(1), p => Assert.Equal(0, StreamId(p)));
        // 局中不能动态打开全员录制。
        r.Send(single, MessageType.LiveSelect, new LiveSelectMessage { Primary = 1, RecordAll = true, Round = 1 });
        Assert.False(MemoryPackSerializer.Deserialize<LiveStatusMessage>(
            single.Messages.Last(m => m.Type == MessageType.LiveStatus).Payload)!.AllFeeds);
        Assert.All(r.Peers.Skip(1), p => Assert.Equal(0, StreamId(p)));
    }

    [Fact]
    public void ReusedRoomNumberCannotResumeThePreviousRoom()
    {
        using var old = new Room(2, true);
        using var next = new Room(2, true);
        Assert.Equal(old.Host.RoomId, next.Host.RoomId);
        var viewer = new Peer(72);
        Assert.True(old.Host.TryWatch(viewer));
        Select(old, viewer, 1, round: 0);
        var instance = viewer.Single<LiveStatusMessage>(MessageType.LiveStatus).RoomInstance;
        Assert.NotEqual(Guid.Empty, instance);
        old.Host.RemovePlayer(viewer);
        viewer.Messages.Clear();
        Assert.True(next.Host.TryWatch(viewer));
        next.Play(true);
        next.Send(viewer, MessageType.LiveSelect, new LiveSelectMessage
            { RoomInstance = instance, Primary = 1, RecordAll = true, Round = 1 });
        Assert.NotEqual(instance, viewer.Single<LiveStatusMessage>(MessageType.LiveStatus).RoomInstance);
        foreach (var p in next.Peers) next.Load(p);
        Assert.All(next.Peers, p => Assert.Equal(0, StreamId(p)));
        Assert.DoesNotContain(viewer.Messages, m => m.Type == MessageType.LiveStart);
    }

    [Fact]
    public void LiveSelectionSharesOneFeedAndDetachesWhenLastViewerLeaves()
    {
        using var r = new Room(2, true);
        var (a, b) = (new Peer(71), new Peer(72));
        Assert.True(r.Host.TryWatch(a));
        r.Play(true);
        var (p, other) = (r.Peers[0], r.Peers[1]);
        Select(r, a, 1);
        r.Load(p);
        r.Load(other);
        Assert.Equal(p.LastStart().AudioZeroMs,
            MemoryPackSerializer.Deserialize<LiveStatusMessage>(a.Messages.Last(m => m.Type == MessageType.LiveStatus).Payload)!.AudioZeroMs);
        r.Send(a, MessageType.ClockProbe, new ClockProbeMessage { Round = 1, ClientSentMs = 777 });
        Assert.Equal(777, a.Single<ClockProbeMessage>(MessageType.ClockReply).ClientSentMs);
        var first = Profile(p);
        Assert.True(first.Stream > 0);
        Assert.Equal(0, StreamId(other));
        r.Send(p, MessageType.LiveStart, first);
        r.Host.HandleMessage(p, MessageType.LiveFrames, Frames(first, (-2000, SampleLive(0), null)));
        Assert.True(r.Host.TryWatch(b));
        Select(r, b, 1);
        Assert.Equal(first.Stream, StreamId(p));
        Assert.Equal(first.Stream, b.Single<LiveStartMessage>(MessageType.LiveStart).Stream);
        var bytes = Frames(first, (-1998, SampleLive(1), [~3u]));
        r.Host.HandleMessage(p, MessageType.LiveFrames, bytes);
        foreach (var watcher in new[] { a, b })
            Assert.Same(bytes, watcher.Messages.Last(m => m.Type == MessageType.LiveFrames).Payload);
        Select(r, a, 1, 2);
        int secondStream = StreamId(other);
        Assert.True(secondStream > 0);
        r.Send(other, MessageType.LiveStart, Profile(other));
        Assert.DoesNotContain(b.Messages, m => m.Type == MessageType.LiveStart &&
            MemoryPackSerializer.Deserialize<LiveStartMessage>(m.Payload)!.PlayerId == 2);
        Select(r, a, 2);
        Assert.Equal(first.Stream, StreamId(p));
        r.Host.RemovePlayer(b);
        Assert.Equal(0, StreamId(p));
        Assert.Equal(secondStream, StreamId(other));
        Select(r, a, 1);
        Assert.NotEqual(first.Stream, StreamId(p));
        var count = a.Messages.Count;
        r.Host.HandleMessage(p, MessageType.LiveFrames, bytes);
        r.Send(p, MessageType.LiveStart, first);
        Assert.Equal(count, a.Messages.Count);
        r.Host.RemovePlayer(a);
        Assert.Equal(0, StreamId(p));
    }

    [Fact]
    public void LateJoinHasSparseHistoryWithNoOldTouchPointsAndRecentFullFrames()
    {
        using var r = new Room(2, true);
        r.Play(true);
        var (p, v, late) = (r.Peers[0], new Peer(40), new Peer(41));
        foreach (var peer in r.Peers) r.Load(peer);
        Assert.True(r.Host.TryWatch(v));
        Select(r, v, 1);
        var start = Profile(p);
        start.FirstFrame = 50;
        start.HistoryCount = 1;
        r.Send(p, MessageType.LiveStart, start);
        r.Host.HandleMessage(p, MessageType.LiveHistory, Frames(start, (10, SampleLive(10, hit: true), [3])));
        r.Host.HandleMessage(p, MessageType.LiveFrames, Frames(start,
            (500, SampleLive(50), null), (510, SampleLive(51, hit:true), [~5u]), (510, SampleLive(52), [])));
        r.Host.HandleMessage(p, MessageType.LiveFrames, Frames(start, (4000, SampleLive(53), null)));
        Assert.True(r.Host.TryWatch(late));
        Select(r, late, 1);
        var source = late.Single<LiveStartMessage>(MessageType.LiveStart);
        Assert.Equal(53, source.FirstFrame);
        Assert.Equal(3, source.HistoryCount);
        var cursor = new LiveBatch.Cursor(source);
        var history = late.Messages.Single(m => m.Type == MessageType.LiveHistory).Payload;
        Assert.True(cursor.Accept(history, source, true));
        var rest = history.AsSpan(LiveBatch.Header);
        foreach (int expected in new[] { 10, 51, 52 })
        {
            Assert.True(LiveBatch.TryRead(rest, 1, 1, out var record));
            Assert.Equal(expected, record.FrameIndex);
            Assert.True(TouchFrame.TryDecode(record.Frame, out var f));
            Assert.Equal(0, f!.ColorCount);
            Assert.Equal(0, f.Count);
            Assert.Equal(0f, f.Logic!.Tilt);
            if (expected == 52) Assert.Empty(record.Contacts()!);
            else Assert.Equal(8, Assert.Single(f.Logic.Judgements).Index);
            rest = rest[record.Size..];
        }
        Assert.True(rest.IsEmpty);
        Assert.True(cursor.Accept(late.Messages.Single(m => m.Type == MessageType.LiveFrames).Payload, source, false));
        Assert.Equal(54, cursor.NextFrame);
        r.Send(p, MessageType.LiveEnd, new LiveEndMessage { Round = 1, Stream = start.Stream, NextFrame = 54, Complete = true });
        foreach (var peer in r.Peers) r.Finish(peer);
        Assert.True(late.Single<LiveEndMessage>(MessageType.LiveEnd).Complete);
        Assert.True(late.Messages.FindIndex(m => m.Type == MessageType.LiveEnd) <
            late.Messages.FindIndex(m => m.Type == MessageType.WatchResults));
    }

    [Fact]
    public void LiveBatchRequiresContinuousFramesAndAllowsNeitherInputNorLocalExtensions()
    {
        var source = new LiveStartMessage { PlayerId = 1, Round = 1, Stream = 5 };
        var cursor = new LiveBatch.Cursor(source);
        var good = Frames(source, (-120, SampleLive(0), [~4u]), (-120, SampleLive(1, hit:true), null));
        Assert.False(cursor.Accept(good.AsSpan(0, good.Length - 1), source, false));
        Assert.Equal(0, cursor.NextFrame);
        Assert.True(cursor.Accept(good, source, false));
        Assert.False(cursor.Accept(good, source, false));
        Assert.False(cursor.Accept(Frames(source, (1, SampleLive(3), null)), source, false));
        Assert.False(cursor.Accept(Frames(source, (-130, SampleLive(2), null)), source, false));
        Assert.False(cursor.Accept(Frames(source, (1, SampleLive(2, 2), null)), source, false));
        var frame = SampleLive(2);
        frame.Logic!.Inputs = [new ReplayInput { Phase = 1 }];
        frame.Logic.InputCount = 1;
        Assert.False(cursor.Accept(Frames(source, (1, frame, null)), source, false));
        frame.Logic.InputCount = 0;
        frame.Logic.AddExtension(9, [1]);
        Assert.False(cursor.Accept(Frames(source, (1, frame, null)), source, false));
        Assert.Equal(2, cursor.NextFrame);
    }

    [Fact]
    public void SixteenPlayersEightSpectatorsShareSameFeedThenChooseIndependentPairs()
    {
        using var room = new Room(16, true);
        var viewers = Enumerable.Range(90, 8).Select(id => new Peer(id)).ToArray();
        foreach (var v in viewers) Assert.True(room.Host.TryWatch(v));
        Assert.False(room.Host.TryWatch(new Peer(100)));
        room.Play(true);
        foreach (var v in viewers) Select(room, v, 1);
        foreach (var p in room.Peers) room.Load(p);
        Assert.Equal(1, room.Peers.Count(p => StreamId(p) != 0));
        var first = room.Peers[0];
        var start = Profile(first);
        int head = first.Messages.FindIndex(m => m.Type == MessageType.LiveDemand);
        Assert.InRange(head, 0, first.Messages.FindLastIndex(m => m.Type == MessageType.StartStatus) - 1);
        room.Send(first, MessageType.LiveStart, start);
        for (int n = 0; n < 180; n++)
        {
            byte[] batch = Frames(start, (-3000 + n * 16, SampleLive(n), null));
            room.Host.HandleMessage(first, MessageType.LiveFrames, batch);
            foreach (var v in viewers) Assert.Same(batch, v.Messages.Last().Payload);
        }
        for (byte i = 0; i < viewers.Length; i++) Select(room, viewers[i], (byte)(i * 2 + 1), (byte)(i * 2 + 2));
        Assert.Equal(16, room.Peers.Select(StreamId).Distinct().Count());
        foreach (var v in viewers) v.Messages.Clear();
        foreach (var p in room.Peers)
        {
            var source = Profile(p);
            int index = p == first ? 180 : 0;
            if (p != first) room.Send(p, MessageType.LiveStart, source);
            room.Host.HandleMessage(p, MessageType.LiveFrames,
                Frames(source, (1, SampleLive(index, p.PlayerId, hit: true), null)));
            for (int i = 0; i < 30; i++)
                room.Send(p, MessageType.LiveScore, new LiveScoreMessage
                    { Round = 1, AudioMs = 1000 + i, PlayerId = 255, Score = 111 * p.PlayerId });
        }
        for (int i = 0; i < viewers.Length; i++)
        {
            var packets = viewers[i].Messages;
            Assert.Equal(new byte[] { (byte)(2 * i + 1), (byte)(2 * i + 2) },
                packets.Where(m => m.Type == MessageType.LiveFrames).Select(m => m.Payload[0]));
            var scores = packets.Where(m => m.Type == MessageType.LiveScore)
                .Select(m => MemoryPackSerializer.Deserialize<LiveScoreMessage>(m.Payload)!).ToArray();
            Assert.Equal(16, scores.Length);
            Assert.All(scores, score => Assert.Equal(111 * score.PlayerId, score.Score));
        }
        foreach (var v in viewers) room.Host.RemovePlayer(v);
        Assert.All(room.Peers, p => Assert.Equal(0, StreamId(p)));
    }

    [Fact]
    public void AGapCanRecoverWithNewGenerationAndOldPacketsStayOutOfNextRound()
    {
        using var room = new Room(2, true);
        var viewer = new Peer(70);
        var p = room.Peers[0];
        Assert.True(room.Host.TryWatch(viewer));
        room.Play(true);
        Select(room, viewer, 1);
        foreach (var peer in room.Peers) room.Load(peer);
        var original = Profile(p);
        room.Send(p, MessageType.LiveStart, original);
        var delayed = Frames(original, (100, SampleLive(1), null));
        room.Host.HandleMessage(p, MessageType.LiveFrames, delayed);
        var interruption = viewer.Single<LiveEndMessage>(MessageType.LiveEnd);
        Assert.False(interruption.Complete);
        Assert.True(interruption.Retry);
        Select(room, viewer, 1, refresh: 1);
        var fresh = Profile(p);
        Assert.NotEqual(original.Stream, fresh.Stream);
        fresh.FirstFrame = 2;
        fresh.HistoryCount = 1;
        room.Send(p, MessageType.LiveStart, fresh);
        room.Host.HandleMessage(p, MessageType.LiveHistory, Frames(fresh, (100, SampleLive(1, hit: true), [1L])));
        room.Host.HandleMessage(p, MessageType.LiveFrames, delayed);
        room.Host.HandleMessage(p, MessageType.LiveFrames, Frames(fresh, (101, SampleLive(2), [])));
        Assert.Single(viewer.Messages, m => m.Type == MessageType.LiveFrames);
        room.Send(p, MessageType.LiveEnd, new LiveEndMessage
            { Round = 1, Stream = fresh.Stream, Complete = true, NextFrame = 3 });
        Assert.True(MemoryPackSerializer.Deserialize<LiveEndMessage>(
            viewer.Messages.Last(m => m.Type == MessageType.LiveEnd).Payload)!.Complete);
        foreach (var peer in room.Peers) room.Finish(peer);
        foreach (var peer in room.Peers) peer.Messages.Clear();
        viewer.Messages.Clear();
        room.Play(true);
        Select(room, viewer, 1, round: 2);
        foreach (var peer in room.Peers) room.Load(peer, round: 2);
        int nextStream = StreamId(p);
        Assert.True(nextStream > fresh.Stream);
        Select(room, viewer, 2, round: 1);
        room.Send(p, MessageType.LiveStart, fresh);
        room.Host.HandleMessage(p, MessageType.LiveFrames, delayed);
        Assert.Equal(nextStream, StreamId(p));
        Assert.DoesNotContain(viewer.Messages, m => m.Type is MessageType.LiveStart or MessageType.LiveFrames);
    }
}
