#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using CnoawaProtocol;

namespace Cnoawa.Host
{
    public partial class HostLogic
    {
        // 只在 _stateLock 中访问。每个连接最多保留当前和正在切换的两个视角。
        readonly Dictionary<int, LiveViewer> _liveViewers = new Dictionary<int, LiveViewer>();
        readonly Dictionary<byte, Feed> _feeds = new Dictionary<byte, Feed>();
        readonly Dictionary<byte, LiveDemandMessage> _demand = new Dictionary<byte, LiveDemandMessage>();
        readonly Dictionary<byte, int> _lastStandings = new Dictionary<byte, int>();
        // 房号、端口、轮次都可能在重建房间后重复。实例号只在该房间存活期间保持不变。
        readonly Guid _roomInstance = Guid.NewGuid();
        int _generation;
        double _audioZeroMs;

        sealed class LiveViewer
        {
            public LiveSelectMessage Selection = new LiveSelectMessage();
            public long Since;
            public int Requests;
            public bool Follows(byte player) => player != 0 &&
                (Selection.RecordAll || Selection.Primary == player || Selection.Candidate == player);
        }

        // 一个视角只有一条上行。保存近期的原始批次，更早的帧只留判定和按放记录。
        sealed class Feed
        {
            public int Stream;
            public LiveStartMessage? Source;
            public LiveBatch.Cursor Cursor;
            readonly LiveBatch.History _prefix = new LiveBatch.History();
            readonly Queue<(int Next, int Time, byte[] Bytes)> _recent = new Queue<(int, int, byte[])>();
            int _oldest, _bytes;
            public long Since;
            public int Packets, Traffic;
            public bool Ended, CleanEnd;

            public bool Accept(byte[] packet, bool history)
            {
                var source = Source;
                if (source == null || !Cursor.Accept(packet, source, history)) return false;
                if (history)
                {
                    _prefix.Append(packet.AsSpan(LiveBatch.Header), source.PlayerId, source.Round);
                    return !_prefix.Full;
                }
                _recent.Enqueue((Cursor.NextFrame, Cursor.LastTime, packet));
                _bytes += packet.Length;
                while (_bytes > LiveBatch.WindowBytes || Cursor.LastTime - _recent.Peek().Time > LiveBatch.WindowMs)
                {
                    var previous = _recent.Dequeue();
                    _oldest = previous.Next;
                    _prefix.Append(previous.Bytes.AsSpan(LiveBatch.Header), source.PlayerId, source.Round);
                    _bytes -= previous.Bytes.Length;
                }
                return true;
            }

            public bool Replay(IHostPlayer viewer, ISerializer serializer)
            {
                if (Ended || _prefix.Full) return false;
                if (Source == null) return true;
                var start = Source.Copy();
                if (_oldest != 0) start.FirstFrame = _oldest;
                start.HistoryCount = _prefix.Count + Cursor.RemainingHistory;
                viewer.SendRaw((byte)MessageType.LiveStart, serializer.Serialize(start));
                int offset = 0;
                while (offset < _prefix.Length)
                    viewer.SendRaw((byte)MessageType.LiveHistory,
                        _prefix.Packet(start.PlayerId, start.Round, Stream, ref offset, _prefix.Length));

                // 再订阅时合并最近的小包，避免把 3 秒历史变成几百次写入。
                if (_recent.Count == 0) return true;
                var batch = new byte[Math.Min(_bytes, TouchFrame.MaxPayloadSize)];
                LiveBatch.WriteHeader(batch, start.PlayerId, start.Round, Stream);
                int pos = LiveBatch.Header;
                foreach (var entry in _recent)
                {
                    var body = entry.Bytes.AsSpan(LiveBatch.Header);
                    if (pos + body.Length > batch.Length)
                    {
                        viewer.SendRaw((byte)MessageType.LiveFrames, batch.AsSpan(0, pos).ToArray());
                        pos = LiveBatch.Header;
                    }
                    body.CopyTo(batch.AsSpan(pos));
                    pos += body.Length;
                }
                if (pos > LiveBatch.Header)
                    viewer.SendRaw((byte)MessageType.LiveFrames, batch.AsSpan(0, pos).ToArray());
                return true;
            }
        }

        void ResetLive()
        {
            _audioZeroMs = 0;
            _feeds.Clear();
            _demand.Clear();
            _lastStandings.Clear();
            foreach (var viewer in _liveViewers.Values) viewer.Selection = new LiveSelectMessage();
        }

        LiveStatusMessage Status(SnapshotPlayer[]? players = null) => new LiveStatusMessage
        {
            Round = _round, RoomInstance = _roomInstance, HostNowMs = StartClock.NowMs, AudioZeroMs = _audioZeroMs,
            Synchronized = State != RoomState.Playing || _waitingForScenes || _audioZeroMs > 0,
            Players = State == RoomState.Downloading ? players ?? SnapshotPlayers() : Array.Empty<SnapshotPlayer>()
        };

        void BroadcastLiveStatus(SnapshotPlayer[]? players = null)
        {
            if (_liveViewers.Count == 0) return;
            var packet = _serializer.Serialize(Status(players));
            foreach (var pair in _liveViewers) _watchers[pair.Key].SendRaw((byte)MessageType.LiveStatus, packet);
        }

        void StartLive(double zero)
        {
            if (!IsMatch) return;
            _audioZeroMs = zero;
            BroadcastLiveStatus();
            UpdateDemand();
        }

        void UpdateDemand()
        {
            if (!IsMatch || State != RoomState.Playing || _audioZeroMs <= 0) return;
            foreach (var player in _players.Values)
            {
                byte id = player.PlayerId;
                if (_finishedPlayers.Contains(id)) continue;
                bool wanted = false;
                foreach (var viewer in _liveViewers.Values)
                    if (viewer.Follows(id)) { wanted = true; break; }
                if (!wanted) _feeds.Remove(id);
                else if (!_feeds.ContainsKey(id)) _feeds[id] = new Feed { Stream = ++_generation };
                int stream = wanted ? _feeds[id].Stream : 0;
                int legacy = _watchers.Count - _liveViewers.Count;
                if (_demand.TryGetValue(id, out var last) && last.Stream == stream &&
                    last.Viewers == _liveViewers.Count && last.LegacyViewers == legacy) continue;
                if (last == null && _watchers.Count == 0) continue;
                var demand = new LiveDemandMessage
                {
                    Round = _round, Stream = stream, Viewers = _liveViewers.Count, LegacyViewers = legacy
                };
                _demand[id] = demand;
                SendToPlayer(player, MessageType.LiveDemand, demand);
            }
        }

        void HandleWatcher(IHostPlayer watcher, MessageType type, byte[] payload, double receivedMs)
        {
            if (!IsMatch || payload.Length > 128) return;
            if (type == MessageType.ClockProbe && _liveViewers.ContainsKey(watcher.TransportId))
            {
                var probe = _serializer.Deserialize<ClockProbeMessage>(payload);
                if (probe == null || probe.Round != _round) return;
                probe.HostReceivedMs = receivedMs;
                probe.HostSentMs = StartClock.NowMs;
                SendToPlayer(watcher, MessageType.ClockReply, probe);
                return;
            }
            if (type != MessageType.LiveSelect) return;
            var select = _serializer.Deserialize<LiveSelectMessage>(payload);
            if (select == null || select.Round != _round || select.Version != LiveBatch.Version) return;
            if (select.RoomInstance != Guid.Empty && select.RoomInstance != _roomInstance)
            {
                SendToPlayer(watcher, MessageType.LiveStatus, Status());
                return;
            }
            if (!_liveViewers.TryGetValue(watcher.TransportId, out var state))
                _liveViewers[watcher.TransportId] = state = new LiveViewer();
            if (NowMs - state.Since >= 1000) { state.Since = NowMs; state.Requests = 0; }
            if (++state.Requests > 20) return;
            var prior = state.Selection;
            // 只有开局前才能订阅全员。禁止在局中一次性拉取全房历史。
            if (_audioZeroMs > 0 && !prior.RecordAll) select.RecordAll = false;
            if (select.Primary == select.Candidate) select.Candidate = 0;
            state.Selection = select;
            var ack = Status();
            ack.AllFeeds = select.RecordAll;
            SendToPlayer(watcher, MessageType.LiveStatus, ack);
            // 一个视角因拥堵或帧缺口终止后，显式重订阅可以开启新代。已正常完赛的流保持封存。
            if (select.Refresh != 0 && state.Follows(select.Refresh) &&
                _feeds.TryGetValue(select.Refresh, out var failed) && failed.Ended && !failed.CleanEnd &&
                !_finishedPlayers.Contains(select.Refresh)) _feeds.Remove(select.Refresh);
            UpdateDemand();
            Subscribe(select.Primary);
            Subscribe(select.Candidate);

            void Subscribe(byte id)
            {
                if (id == 0 || State != RoomState.Playing || _audioZeroMs <= 0 ||
                    (select.Refresh != id && (prior.RecordAll || prior.Primary == id || prior.Candidate == id))) return;
                if (!_feeds.TryGetValue(id, out var feed) || !feed.Replay(watcher, _serializer))
                    SendToPlayer(watcher, MessageType.LiveEnd, new LiveEndMessage
                        { Round = _round, PlayerId = id, Stream = feed?.Stream ?? 0 });
            }
        }

        void SendLive(byte id, MessageType type, byte[] bytes)
        {
            foreach (var pair in _liveViewers)
                if (pair.Value.Follows(id)) _watchers[pair.Key].SendRaw((byte)type, bytes);
        }

        void EndFeed(byte id, bool complete = false, bool retry = false)
        {
            if (!_feeds.TryGetValue(id, out var feed) || feed.Ended) return;
            feed.Ended = true;
            feed.CleanEnd = complete;
            SendLive(id, MessageType.LiveEnd, _serializer.Serialize(new LiveEndMessage
            {
                PlayerId = id, Round = _round, Stream = feed.Stream, Complete = complete,
                NextFrame = feed.Cursor.NextFrame, Retry = retry
            }));
        }

        void PublishLive(IHostPlayer player, MessageType type, byte[] bytes)
        {
            byte id = player.PlayerId;
            if (!IsMatch || State != RoomState.Playing || _audioZeroMs <= 0 ||
                _finishedPlayers.Contains(id) || bytes.Length > TouchFrame.MaxPayloadSize) return;
            if (type == MessageType.LiveScore)
            {
                if (_liveViewers.Count == 0 || bytes.Length > 64) return;
                var score = _serializer.Deserialize<LiveScoreMessage>(bytes);
                if (score == null || score.Round != _round || score.Score < 0 || score.Combo < 0 ||
                    score.AudioMs < -60000 || score.AudioMs > 86400000) return;
                if (_lastStandings.TryGetValue(id, out int last) && score.AudioMs - last < 80) return;
                _lastStandings[id] = score.AudioMs;
                score.PlayerId = id;
                byte[] sample = _serializer.Serialize(score);
                foreach (var pair in _liveViewers) _watchers[pair.Key].SendRaw((byte)type, sample);
                return;
            }

            if (!_feeds.TryGetValue(id, out var feed) || feed.Ended) return;
            if (type == MessageType.LiveEnd)
            {
                if (bytes.Length > 64) return;
                var end = _serializer.Deserialize<LiveEndMessage>(bytes);
                if (end != null && end.Round == _round && end.Stream == feed.Stream)
                    EndFeed(id, end.Complete && feed.Source != null && feed.Cursor.RemainingHistory == 0 &&
                        feed.Cursor.NextFrame == end.NextFrame, retry: !end.Complete && end.Retry);
                return;
            }
            if (type == MessageType.LiveStart)
            {
                if (feed.Source != null || bytes.Length > 1024) return;
                var source = _serializer.Deserialize<LiveStartMessage>(bytes);
                if (source == null || source.Stream != feed.Stream || source.Round != _round ||
                    source.OnlineId != SelectedLevelId || source.PlayerId != id || !source.Valid()) return;
                feed.Source = source;
                feed.Cursor = new LiveBatch.Cursor(source);
                SendLive(id, type, _serializer.Serialize(source));
                return;
            }
            if (!LiveBatch.Matches(bytes, id, _round, feed.Stream)) return;
            if (NowMs - feed.Since >= 1000) { feed.Since = NowMs; feed.Packets = feed.Traffic = 0; }
            if (++feed.Packets > 360 || (feed.Traffic += bytes.Length) > LiveBatch.PrefixLimit + LiveBatch.WindowBytes ||
                !feed.Accept(bytes, type == MessageType.LiveHistory))
            {
                EndFeed(id, retry: true);
                return;
            }
            SendLive(id, type, bytes);
        }
    }
}
