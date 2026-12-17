using Cnoawa.Host;
using CnoawaProtocol;
using MemoryPack;
using Xunit;

namespace Cnoawa.Tests;

public partial class RoomTests
{
    [Theory]
    [InlineData(2, false)]
    [InlineData(16, true)]
    public void SharedStartWaitsForScenesAndIgnoresSpectatorsAndStaleMessages(int players, bool match)
    {
        using var r = new Room(players, match);
        var watcher = new Peer(90);
        if (match) Assert.True(r.Host.TryWatch(watcher));
        r.Play(synchronized: true);
        var first = r.Peers.First();
        var last = r.Peers.Last();
        Assert.True(first.Messages.FindIndex(m => m.Type == MessageType.StartStatus)
            < first.Messages.FindIndex(m => m.Type == MessageType.GameStart));
        Assert.Equal(0, first.LastStart().Loaded);
        foreach (var p in r.Peers.SkipLast(1)) r.Load(p);
        r.Load(first);
        r.Load(last, round: 0);
        r.Load(watcher);
        r.Send(last, MessageType.GameplayLoaded);
        r.Send(last, MessageType.ComboUpdate, new ComboUpdateMessage { Score = 1 });
        r.Finish(last);
        r.Host.CheckDeadline((long)StartClock.NowMs + 65000);
        Assert.Equal(RoomState.Playing, r.Host.State);
        Assert.Equal(players - 1, first.LastStart().Loaded);
        Assert.Equal(0, first.LastStart().AudioZeroMs);
        Assert.DoesNotContain(first.Messages, m => m.Type is MessageType.RoomNotice or MessageType.PlayerSync);
        Assert.DoesNotContain(watcher.Messages, m => m.Type is MessageType.StartStatus or MessageType.SyncOffer);
        double before = StartClock.NowMs;
        r.Load(last);
        double after = StartClock.NowMs;
        double zero = first.LastStart().AudioZeroMs;
        Assert.InRange(zero, before + 3000, after + 3000);
        r.Load(last);
        foreach (var p in r.Peers)
        {
            Assert.Equal(players, p.LastStart().Total);
            Assert.Equal(players, p.LastStart().Loaded);
            Assert.Equal(zero, p.LastStart().AudioZeroMs);
            Assert.Equal(players + 1, p.Messages.Count(m => m.Type == MessageType.StartStatus));
        }
        r.Host.CheckDeadline((long)zero + 29500);
        Assert.DoesNotContain(first.Messages, m => m.Type == MessageType.RoomNotice);
        foreach (var p in r.Peers) r.Finish(p);
        Assert.Equal(RoomState.Lobby, r.Host.State);
    }

    [Fact]
    public void SceneWaitFollowsDeparturesAndDoesNotRescheduleAfterCountdownStarts()
    {
        using var r = new Room(4);
        r.Play(synchronized: true);
        foreach (var p in r.Peers.Skip(1)) r.Load(p);
        r.Host.RemovePlayer(r.Peers[1]);
        Assert.Equal(2, r.Peers[2].LastStart().Loaded);
        Assert.Equal(3, r.Peers[2].LastStart().Total);
        Assert.Equal(0, r.Peers[2].LastStart().AudioZeroMs);
        r.Host.RemovePlayer(r.Peers[0]);
        double zero = r.Peers[2].LastStart().AudioZeroMs;
        Assert.True(zero > 0);
        r.Host.RemovePlayer(r.Peers[3]);
        Assert.Equal(zero, r.Peers[2].LastStart().AudioZeroMs);
        r.Finish(r.Peers[2]);
        Assert.Equal(RoomState.Lobby, r.Host.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SceneFailureOrTimeoutAbortsWithoutScoreAndNextRoundIsIndependent(bool timeout)
    {
        using var r = new Room();
        r.Play(synchronized: true);
        r.Load(r.Peers[0]);
        if (timeout) r.Host.CheckDeadline((long)StartClock.NowMs + 91000);
        else r.Load(r.Peers[1], success: false);
        Assert.Equal(RoomState.Lobby, r.Host.State);
        foreach (var p in r.Peers)
        {
            Assert.Equal(timeout ? RoomNotice.SceneTimeout : RoomNotice.SceneFailed,
                p.Single<RoomNoticeMessage>(MessageType.RoomNotice).Reason);
            Assert.DoesNotContain(p.Messages, m => m.Type == MessageType.Results);
            p.Messages.Clear();
        }
        r.Play(synchronized: true);
        r.Load(r.Peers[0], round: 1);
        r.Load(r.Peers[1], round: 2);
        Assert.Equal(1, r.Peers[0].LastStart().Loaded);
        r.Load(r.Peers[0], round: 2);
        Assert.True(r.Peers[1].LastStart().AudioZeroMs > 0);
    }

    [Fact]
    public void MixedVersionsNeverBlockOnOldClient()
    {
        using var r = new Room();
        r.Vote(1);
        r.Send(r.Peers[0], MessageType.ClockProbe, new ClockProbeMessage { Round = 1, ClientSentMs = 120 });
        foreach (var p in r.Peers) r.Send(p, MessageType.DownloadComplete);
        foreach (var p in r.Peers) r.Send(p, MessageType.Ready, new ReadyMessage { IsReady = true });
        Assert.Equal(RoomState.Playing, r.Host.State);
        Assert.All(r.Peers, p => Assert.DoesNotContain(p.Messages, m => m.Type == MessageType.StartStatus));
        foreach (var p in r.Peers) r.Finish(p);
        Assert.Equal(RoomState.Lobby, r.Host.State);
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(2, 1)]
    [InlineData(4, 0)]
    [InlineData(4, 2)]
    public void LeavingDuringPlayDoesNotFinishRemainingPlayers(int players, int leaving)
    {
        using var r = new Room(players);
        r.Play();
        var last = r.Peers.Last(p => p != r.Peers[leaving]);
        r.Send(last, MessageType.ComboUpdate, new ComboUpdateMessage {Score = 2000});
        r.Host.RemovePlayer(r.Peers[leaving]);
        foreach (var p in r.Peers.Where(p => p != last && p != r.Peers[leaving]))
            r.Finish(p);
        Assert.Equal(RoomState.Playing, r.Host.State);
        r.Finish(last);
        var results = last.Single<ResultsMessage>(MessageType.Results);
        Assert.Equal(players - 1, results.Rankings!.Length);
        Assert.All(results.Rankings!, p => Assert.Equal(15000, p.Score));
        Assert.Equal(RoomState.Lobby, r.Host.State);
    }

    [Fact]
    public void FinishedLeaverIsNotCountedTwice()
    {
        using var r = new Room();
        r.Play();
        r.Finish(r.Peers[0]);
        r.Host.RemovePlayer(r.Peers[0]);
        Assert.Equal(RoomState.Playing, r.Host.State);
        r.Finish(r.Peers[1]);
        Assert.Equal(RoomState.Lobby, r.Host.State);
    }

    [Fact]
    public void RandomFailureReturnsEveryoneToLobbyWithoutDisconnect()
    {
        using var r = new Room();
        r.Vote(-1);
        Assert.Equal(RoomState.Lobby, r.Host.State);
        foreach (var p in r.Peers)
        {
            Assert.Equal(RoomNotice.RandomUnavailable, p.Single<RoomNoticeMessage>(MessageType.RoomNotice).Reason);
            Assert.DoesNotContain(p.Messages, msg => msg.Type == MessageType.Error);
        }
        r.Play();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StuckOrFailedDownloadDoesNotStartAnOrphanCountdown(bool timeout)
    {
        using var r = new Room();
        r.Vote(1);
        r.Send(r.Peers[0], MessageType.DownloadComplete);
        Assert.Equal(RoomState.Downloading, r.Host.State);
        if (timeout) r.Host.CheckDeadline(long.MaxValue);
        else r.Send(r.Peers[1], MessageType.DownloadFailed);
        Assert.Equal(RoomState.Lobby, r.Host.State);
        r.Send(r.Peers[1], MessageType.DownloadComplete);
        Assert.Equal(RoomState.Lobby, r.Host.State);
        var notice = r.Peers[0].Single<RoomNoticeMessage>(MessageType.RoomNotice);
        Assert.Equal(timeout ? RoomNotice.DownloadTimeout : RoomNotice.DownloadFailed, notice.Reason);
        r.Play();
    }

    [Fact]
    public void LoadingDeadlineIsSeparateFromScoreDeadline()
    {
        using var r = new Room();
        r.Play();
        r.Send(r.Peers[0], MessageType.GameplayLoaded);
        long now = (long)System.Diagnostics.Stopwatch.GetElapsedTime(0).TotalMilliseconds;
        r.Host.CheckDeadline(now + 22000);
        Assert.All(r.Peers, p => Assert.DoesNotContain(p.Messages, msg => msg.Type == MessageType.RoomNotice));
        r.Host.CheckDeadline(now + 35000);
        Assert.Equal(RoomState.Playing, r.Host.State);
        Assert.Equal(r.Peers[0].PlayerId, r.Peers[1].Single<RoomNoticeMessage>(MessageType.RoomNotice).PlayerId);
        r.Finish(r.Peers[1]);
        Assert.Equal(15000, r.Peers[1].Single<ResultsMessage>(MessageType.Results).Rankings![0].Score);
    }

    [Fact]
    public void WatcherCannotPlayAndOnlyReceivesInRoundFrames()
    {
        using var plain = new Room();
        using var r = new Room(match:true);
        var spectator = new Peer(99);
        Assert.False(plain.Host.TryWatch(spectator));
        Assert.True(r.Host.TryWatch(spectator));
        Assert.False(r.Host.TryWatch(spectator));
        Assert.False(r.Host.TryWatch(r.Peers[0]));
        Assert.Equal(2, r.Host.PlayerCount);
        r.Send(spectator, MessageType.EnterChartSelect);
        Assert.Equal(RoomState.Lobby, r.Host.State);
        var frame = new TouchFrame { PlayerId = 99, Count = 1, TimeMs = 300, Width = 2000, Height = 1000 };
        frame.Points[0] = new TouchFrame.Point { Id = 1234, X = 123, Y = 65535 };
        r.Host.HandleMessage(r.Peers[0], MessageType.TouchFrame, frame.Encode());
        r.Play();
        r.Finish(spectator);
        r.Host.HandleMessage(spectator, MessageType.TouchFrame, frame.Encode());
        r.Host.HandleMessage(r.Peers[1], MessageType.TouchFrame, frame.Encode());
        var received = Assert.Single(spectator.Messages, m => m.Type == MessageType.TouchFrame);
        Assert.True(TouchFrame.TryDecode(received.Payload, out var decoded));
        Assert.Equal(1, decoded!.Round);
        Assert.Equal(r.Peers[1].PlayerId, decoded.PlayerId);
        Assert.Equal(frame.Points[0], decoded.Points[0]);
        Assert.All(r.Peers, p => Assert.DoesNotContain(p.Messages, m => m.Type == MessageType.TouchFrame));
        r.Finish(r.Peers[0]);
        Assert.Equal(RoomState.Playing, r.Host.State);
        r.Finish(r.Peers[1]);
        Assert.Equal(2, spectator.Single<ResultsMessage>(MessageType.WatchResults).Rankings!.Length);
        r.Host.RemovePlayer(spectator);
        Assert.False(r.Host.HasMember(spectator));
    }

    [Fact]
    public void MidSongWatchUsesCurrentRosterAndCanLeaveWithoutChangingTheRoom()
    {
        using var r = new Room(match:true);
        r.Play();
        var observer = new Peer(91);
        Assert.True(r.Host.TryWatch(observer));
        var snap = observer.Single<WatchStateMessage>(MessageType.WatchState);
        Assert.Equal(RoomState.Playing, snap.State);
        Assert.Equal(2, snap.Players.Length);
        Assert.Equal(1, snap.LevelId);
        r.Host.RemovePlayer(observer);
        Assert.Equal(2, r.Host.PlayerCount);
        Assert.Equal(RoomState.Playing, r.Host.State);
        r.Finish(r.Peers[0]);
        r.Finish(r.Peers[1]);
        Assert.Equal(new[] { MessageType.WatchState, MessageType.WatchRoster },
            observer.Messages.Select(m => m.Type));
    }

    [Fact]
    public void PresenceStartsAndStopsCaptureWithoutChangingPlayerCapacity()
    {
        using var r = new Room(match: true);
        var viewers = Enumerable.Range(11, HostLogic.MaxSpectators).Select(id => new Peer(id)).ToList();
        foreach (var viewer in viewers) Assert.True(r.Host.TryWatch(viewer));
        Assert.False(r.Host.TryWatch(new Peer(999)));
        r.Play();
        foreach (var viewer in viewers) r.Host.RemovePlayer(viewer);
        Assert.Equal(RoomState.Playing, r.Host.State);
        Assert.Equal(2, r.Host.PlayerCount);
        foreach (var p in r.Peers)
        {
            var counts = p.Messages.Where(m => m.Type == MessageType.WatchPresence)
                .Select(m => (int)Assert.Single(m.Payload));
            Assert.Equal(Enumerable.Range(1, 8).Concat(Enumerable.Range(0, 8).Reverse()), counts);
        }
    }

    [Fact]
    public void AllViewersReceiveTheSameColorSnapshotAndLocalLogicIsNeverForwarded()
    {
        using var r = new Room(match: true);
        var first = new Peer(81);
        var second = new Peer(82);
        Assert.True(r.Host.TryWatch(first));
        r.Play(synchronized: true);
        foreach (var p in r.Peers) r.Load(p);
        Assert.True(r.Host.TryWatch(second));
        var frame = new TouchFrame
        {
            Count = 1, ColorCount = 1,
            Colors = [new ArcColorState { ColorId = 102, TouchId = 55, Flags = ArcColorFlags.Bound | ArcColorFlags.Touching }],
            Logic = new LogicFrame { InputCount = 1, Inputs = [new ReplayInput { TouchId = 55, Phase = 1 }] }
        };
        frame.Points[0] = new TouchFrame.Point { Id = 55, X = 1234, Y = 5678 };
        r.Host.HandleMessage(r.Peers[0], MessageType.TouchFrame, frame.Encode());
        frame.Logic = null;
        r.Host.HandleMessage(r.Peers[0], MessageType.TouchFrame, frame.Encode());
        var snapshot = Assert.Single(first.Messages, m => m.Type == MessageType.TouchFrame).Payload;
        Assert.Same(snapshot, Assert.Single(second.Messages, m => m.Type == MessageType.TouchFrame).Payload);
        Assert.True(TouchFrame.TryDecode(snapshot, out var decoded));
        Assert.Equal(1, decoded!.Round);
        Assert.Equal(r.Peers[0].PlayerId, decoded.PlayerId);
        Assert.Equal(frame.Points[0], decoded.Points[0]);
        Assert.Equal(frame.Colors[0], Assert.Single(decoded.Colors));
        Assert.Null(decoded.Logic);
    }

    [Fact]
    public void ProgressAndReadinessDoNotSubstituteForDownloadConfirmation()
    {
        using var r = new Room();
        r.Vote(1);
        foreach (var player in r.Peers)
        {
            player.Messages.Clear(); // 只检查下载阶段，投票也会发 Countdown
            r.Send(player, MessageType.DownloadProgress, new DownloadProgressMessage { Progress = 1f });
            r.Send(player, MessageType.Ready, new ReadyMessage { IsReady = true });
            Assert.DoesNotContain(player.Messages, m => m.Type == MessageType.Countdown);
        }
        foreach (var player in r.Peers) r.Send(player, MessageType.DownloadComplete);
        Assert.Equal(RoomState.Downloading, r.Host.State);
        foreach (var player in r.Peers) r.Send(player, MessageType.Ready, new ReadyMessage { IsReady = false });
        Assert.Equal(RoomState.Downloading, r.Host.State);
        foreach (var player in r.Peers) r.Send(player, MessageType.Ready, new ReadyMessage { IsReady = true });
        Assert.Equal(RoomState.Playing, r.Host.State);
    }

    [Fact]
    public void SwitchingSeatsPreservesOthersAndRequiresExplicitHostTransfer()
    {
        using var room = new Room(match: true);
        var host = room.Peers[0];
        var guest = room.Peers[1];
        var viewer = new Peer(12);
        Assert.True(room.Host.TryWatch(viewer));
        room.Send(guest, MessageType.Ready, new ReadyMessage { IsReady = true });
        Switch(room, host, MatchRole.Spectator, MatchRole.Unavailable);
        Switch(room, viewer, MatchRole.Player, MatchRole.Full);
        Assert.Same(host, room.Host.Creator);
        Switch(room, host, MatchRole.TransferAndWatch, MatchRole.Spectator);
        Assert.Same(guest, room.Host.Creator);
        Assert.Equal(0, host.PlayerId);
        Switch(room, guest, MatchRole.TransferAndWatch, MatchRole.LastPlayer);
        Assert.Equal(1, room.Host.PlayerCount);

        WatchRosterMessage Read(Peer peer) => MemoryPackSerializer.Deserialize<WatchRosterMessage>(
            peer.Messages.Last(m => m.Type == MessageType.WatchRoster).Payload)!;
        Assert.Equal(1, Read(viewer).LocalSeat);
        Assert.Equal(2, Read(host).LocalSeat);
        Assert.Equal(0, Read(guest).LocalSeat);
        Assert.Equal(Read(guest).UserIds, Read(host).UserIds);
        Assert.Equal(new[] { 12, 1 }, Read(guest).UserIds.Take(2));
        room.Host.RemovePlayer(viewer);
        Assert.Equal(-1, Read(host).UserIds[0]);
        Assert.Equal(2, Read(host).LocalSeat);
        Switch(room, host, MatchRole.Player, MatchRole.Player);
        Assert.Same(guest, room.Host.Creator);
        Assert.All(Read(host).UserIds, id => Assert.Equal(-1, id));
        var snap = MemoryPackSerializer.Deserialize<RoomSnapshotMessage>(
            guest.Messages.Last(m => m.Type == MessageType.RoomSnapshot).Payload)!;
        Assert.True(snap.Players!.Single(p => p.UserId == guest.UserId).IsReady);
        Assert.False(snap.Players!.Single(p => p.UserId == host.UserId).IsReady);
    }

    [Fact]
    public void RoleChangeCannotEvictViewersOrChangeStartedAndOrdinaryRooms()
    {
        using var plain = new Room();
        Switch(plain, plain.Peers[1], MatchRole.Spectator, MatchRole.Unavailable);
        using var room = new Room(match: true);
        var viewers = Enumerable.Range(10, HostLogic.MaxSpectators).Select(i => new Peer(i)).ToList();
        foreach (var v in viewers) Assert.True(room.Host.TryWatch(v));
        Switch(room, room.Peers[1], MatchRole.Spectator, MatchRole.Full);
        room.Send(room.Peers[0], MessageType.EnterChartSelect);
        room.Host.RemovePlayer(viewers[1]);
        Switch(room, room.Peers[1], MatchRole.Spectator, MatchRole.Unavailable);
        Switch(room, viewers[0], MatchRole.Player, MatchRole.Unavailable);
        Assert.Equal(2, room.Host.PlayerCount);
        Assert.Equal(RoomState.ChartSelect, room.Host.State);
    }

    static void Switch(Room room, Peer peer, MatchRole request, MatchRole expected)
    {
        var before = peer.Messages.Count;
        room.Host.HandleMessage(peer, MessageType.SwitchRole, [(byte)request]);
        var reply = peer.Messages[before];
        Assert.Equal(MessageType.RoleResult, reply.Type);
        Assert.Equal((byte)expected, Assert.Single(reply.Payload));
    }

    sealed class Room : IDisposable, IRandomLevelProvider
    {
        public HostLogic Host { get; }
        public Peer[] Peers { get; }
        public Room(int players = 2, bool match = false)
        {
            Peers = Enumerable.Range(1, players).Select(i => new Peer(i)).ToArray();
            var transport = new TcpHostTransport();
            Host = new HostLogic(123, "test", players, false, Peers[0], new MemoryPackSerializerWrapper(),
                transport, this, match);
            transport.Host = Host;
            Host.AddPlayer(Peers[0]);
            foreach (var p in Peers.Skip(1)) Host.HandleJoin(p);
        }
        public Task<RandomLevelItem[]?> GetRandomLevelsAsync(int count) => Task.FromResult<RandomLevelItem[]?>(null);
        public void Send(Peer p, MessageType type) => Host.HandleMessage(p, type, []);
        public void Send<T>(Peer p, MessageType type, T data) => Host.HandleMessage(p, type, MemoryPackSerializer.Serialize(data));
        public void Vote(int id)
        {
            Send(Peers[0], MessageType.EnterChartSelect);
            foreach (var p in Peers) Send(p, MessageType.ChartVote, new ChartVoteMessage { LevelId = id, LevelName = "test" });
        }
        public void Play(bool synchronized = false)
        {
            Vote(1);
            if (synchronized)
            {
                foreach (var p in Peers)
                {
                    int round = p.Single<SyncOfferMessage>(MessageType.SyncOffer).Round;
                    Send(p, MessageType.ClockProbe, new ClockProbeMessage { Round = round, ClientSentMs = 123 });
                    Assert.Equal(123, p.Single<ClockProbeMessage>(MessageType.ClockReply).ClientSentMs);
                }
            }
            foreach (var p in Peers) Send(p, MessageType.DownloadComplete);
            foreach (var p in Peers) Send(p, MessageType.Ready, new ReadyMessage { IsReady = true });
            Assert.Equal(RoomState.Playing, Host.State);
        }
        public void Load(Peer p, int round = 1, bool success = true) =>
            Send(p, MessageType.SceneReady, new SceneReadyMessage { Round = round, Success = success });
        public void Finish(Peer p) => Send(p, MessageType.PlayerFinished, new PlayerFinishedMessage { FinalScore = 15000 });
        public void Dispose() => Host.Dispose();
    }

    sealed class Peer(int id) : IHostPlayer
    {
        public int TransportId => id;
        public int UserId => id;
        public byte PlayerId { get; set; }
        public List<(MessageType Type, byte[] Payload)> Messages { get; } = [];
        public void SendRaw(byte type, byte[] payload) => Messages.Add(((MessageType)type, payload));
        public void SendEmpty(byte type) => SendRaw(type, []);
        public void SendError(int code, string message) => throw new Exception(message);
        public void Kick() => throw new Exception("kick");
        public StartStatusMessage LastStart() => MemoryPackSerializer.Deserialize<StartStatusMessage>(
            Messages.Last(m => m.Type == MessageType.StartStatus).Payload)!;
        public T Single<T>(MessageType type) => MemoryPackSerializer.Deserialize<T>(
            Assert.Single(Messages, m => m.Type == type).Payload)!;
    }
}
