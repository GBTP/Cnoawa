// 房主权威房间状态机。从 Cnoawa/src/Cnoawa/NodeRoom.cs 抽出，与传输无关。
//
// 本文件是共享代码：服务端（Cnoawa .NET 10）和 Unity 客户端各一份，必须逐字节一致。
// 同步纪律与 CnoawaProtocol 相同：改这里后原样复制到
// Anoawa/Assets/Plugins/CnoawaHostLogic/HostLogic.cs。
//
// 语法限制：兼容 C# 9（Unity）。禁集合表达式 = []、required、文件作用域命名空间。
//
// 与原 NodeRoom 的差异：
//   - NodeConnection → IHostPlayer（transport 无关的玩家句柄）
//   - ConcurrentDictionary → Dictionary（_stateLock 已保护，不需要并发字典）
//   - Broadcast/BroadcastExcept → _transport.SendToAll/SendToAllExcept
//   - conn.SendMessage/SendRaw/SendError/CloseAfterSend → IHostPlayer 对应方法
//   - Random.Shared → ThreadSafeRandom.Next
//   - 超时统一使用单调时钟，支持 Unity 和独立节点。
//   - HttpClient 随机选曲 → IRandomLevelProvider
//   - _players.IsEmpty → _players.Count == 0
//   - 服务端 RoomInfo → HostRoomInfo（避免与 TapTap RoomInfo 同名）
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CnoawaProtocol;
using MemoryPack;

namespace Cnoawa.Host
{
    public partial class HostLogic : IDisposable
    {
        /// <summary>允许的房间人数。社区线 + LAN 线统一。TapTap 线在 TapTapBackend 自己校验。</summary>
        public static readonly int[] AllowedRoomSizes = { 2, 4, 8, 16 };

        /// <summary>校验人数是否在允许的集合里。不在返回 false。</summary>
        public static bool IsAllowedRoomSize(int maxPlayers)
        {
            foreach (var s in AllowedRoomSizes)
                if (s == maxPlayers) return true;
            return false;
        }
        // key = IHostPlayer.TransportId（社区线是 ConnId，其他线可复用 PlayerId）
        readonly Dictionary<int, IHostPlayer> _players = new Dictionary<int, IHostPlayer>();
        readonly Dictionary<byte, bool> _readyState = new Dictionary<byte, bool>();
        readonly Dictionary<byte, VoteEntry> _votes = new Dictionary<byte, VoteEntry>();
        readonly Dictionary<byte, float> _downloadProgress = new Dictionary<byte, float>();
        readonly HashSet<byte> _finishedPlayers = new HashSet<byte>();
        readonly Dictionary<byte, long> _lastComboTime = new Dictionary<byte, long>();
        readonly Dictionary<byte, int> _lastReportedScore = new Dictionary<byte, int>();
        readonly Dictionary<byte, int> _lastReportedMaxCombo = new Dictionary<byte, int>();
        readonly Dictionary<byte, PlayerFinishedMessage> _finishedData = new Dictionary<byte, PlayerFinishedMessage>();
        // 干扰动画的占位时长。动画资源接入后由客户端按自身长度播放，这里只是消息里的上限值。
        const float DistractDuration = 5f;
        bool _disposed;
        bool _archivePlayers;

        readonly object _stateLock = new object();

        readonly ISerializer _serializer;
        readonly IHostTransport _transport;
        readonly IRandomLevelProvider _randomLevelProvider;

        public int RoomId { get; }
        public string RoomName { get; }
        public int MaxPlayers { get; }
        // 私密房的隔离是"不进公开列表、凭房间号直进"，没有密码功能，所以这里没有 Password。
        public bool IsPrivate { get; }
        public IHostPlayer? Creator { get; private set; }
        public RoomState State { get; private set; } = RoomState.Lobby;
        public RoomType RoomType { get; private set; } = RoomType.Competitive;
        public int? SelectedLevelId { get; private set; }
        public string? SelectedLevelName { get; private set; }
        public bool IsEmpty { get { lock (_stateLock) return _players.Count == 0; } }
        public int PlayerCount { get { lock (_stateLock) return _players.Count; } }
        /// <summary>IHostTransport 实现用它遍历成员做广播。只读视图，外部不得修改。</summary>
        public IReadOnlyCollection<IHostPlayer> Players { get { lock (_stateLock) return _players.Values.ToArray(); } }
        public bool HasMember(IHostPlayer player)
        {
            lock (_stateLock) return _players.ContainsKey(player.TransportId) || _watchers.ContainsKey(player.TransportId);
        }
        public Action? OnStateChanged { get; set; }
        public Action<int>? OnRoomEmpty { get; set; }

        public HostLogic(int roomId, string roomName, int maxPlayers, bool isPrivate,
            IHostPlayer creator, ISerializer serializer, IHostTransport transport, IRandomLevelProvider randomLevelProvider, bool isMatch = false)
        {
            if (!IsAllowedRoomSize(maxPlayers))
                throw new System.ArgumentException($"房间人数 {maxPlayers} 不在允许的集合 {{2,4,8,16}} 内", nameof(maxPlayers));
            IsMatch = isMatch;
            RoomId = roomId;
            RoomName = roomName;
            MaxPlayers = maxPlayers;
            IsPrivate = isPrivate;
            Creator = creator;
            _serializer = serializer;
            _transport = transport;
            _randomLevelProvider = randomLevelProvider;
        }

        public void AddPlayer(IHostPlayer player)
        {
            lock (_stateLock)
            {
                if (_disposed || State != RoomState.Lobby || _players.Count >= MaxPlayers || HasMember(player)) return;
                AddPlayerInternal(player);
                BroadcastSnapshot();
                NotifyRoomChanged();
            }
        }

        public void RemovePlayer(IHostPlayer player)
        {
            lock (_stateLock)
            {
                RemovePlayerInternal(player);
            }
        }

        void RemovePlayerInternal(IHostPlayer player, bool switching = false)
        {
            if (_watchers.TryGetValue(player.TransportId, out var watcher))
            {
                UnseatWatcher(watcher);
                AnnounceWatchers();
                return;
            }
            if (!_players.Remove(player.TransportId)) return;
            EndFeed(player.PlayerId);
            _feeds.Remove(player.PlayerId);
            _demand.Remove(player.PlayerId);
            _lastStandings.Remove(player.PlayerId);
            _touchRates.Remove(player.PlayerId);

            _readyState.Remove(player.PlayerId);

            if (IsEmpty)
            {
                OnRoomEmpty?.Invoke(RoomId);
                return;
            }

            if (Creator != null && player.TransportId == Creator.TransportId)
            {
                var next = _players.Values.FirstOrDefault();
                Creator = next;
                if (next != null)
                    OnHostTransferred(RoomId, next);
            }

            if (switching) return;
            if (State == RoomState.Playing)
            {
                _finishedPlayers.Remove(player.PlayerId);
                _lastComboTime.Remove(player.PlayerId);
                _loadedPeers.Remove(player.PlayerId);
                if (_waitingForScenes) UpdateStartStatus();
                else CheckAllFinished();
            }
            else if (State == RoomState.ChartSelect)
            {
                _votes.Remove(player.PlayerId);
                if (_votes.Count >= _players.Count && _players.Count > 0)
                    FinalizeVote();
            }
            else if (State == RoomState.Downloading)
            {
                _downloadProgress.Remove(player.PlayerId);
                _readyForPlay.Remove(player.PlayerId);
                CheckAllDownloaded();

            }

            BroadcastSnapshot();
            NotifyRoomChanged();
        }

        /// <summary>房主转移给新玩家时触发。服务端打日志；TapTap/LAN 线由子类或外部覆盖。</summary>
        protected virtual void OnHostTransferred(int roomId, IHostPlayer newHost) { }

        public void HandleJoin(IHostPlayer player)
        {
            lock (_stateLock)
            {
                if (_disposed)
                {
                    SendToPlayer(player, MessageType.JoinRoomResult, new JoinRoomResultMessage { Success = false, Reason = "房间正在解散" });
                    return;
                }

                if (HasMember(player)) return;
                if (State != RoomState.Lobby)
                {
                    SendToPlayer(player, MessageType.JoinRoomResult, new JoinRoomResultMessage { Success = false, Reason = "房间已在游戏中" });
                    return;
                }

                if (_players.Count >= MaxPlayers)
                {
                    SendToPlayer(player, MessageType.JoinRoomResult, new JoinRoomResultMessage { Success = false, Reason = "房间已满" });
                    return;
                }

                AddPlayerInternal(player);

                SendToPlayer(player, MessageType.JoinRoomResult, new JoinRoomResultMessage
                {
                    Success = true,
                    Players = _players.Values.Select(p => new CnoawaProtocol.PlayerInfo { PlayerId = p.PlayerId, UserId = p.UserId }).ToArray(),
                    State = (byte)State,
                    RoomType = (byte)RoomType
                });

                BroadcastSnapshot();
                NotifyRoomChanged();
            }
        }

        void AddPlayerInternal(IHostPlayer player, bool switching = false)
        {
            byte id = 1;
            var usedIds = _players.Values.Select(p => p.PlayerId).ToHashSet();
            while (usedIds.Contains(id) && id < 255) id++;
            player.PlayerId = id;
            _players[player.TransportId] = player;
            if (_archivePlayers) player.SendRaw((byte)MessageType.MatchArchive, new byte[] { 1 });
            if (!IsMatch || switching) return;
            SendToPlayer(player, MessageType.WatchRoster, Roster());
            if (_watchers.Count > 0)
                player.SendRaw((byte)MessageType.WatchPresence, new[] { (byte)_watchers.Count });
        }

        public void HandleMessage(IHostPlayer sender, MessageType type, byte[] payload, double? receivedMs = null)
        {
            if (type == MessageType.ClockProbe) receivedMs ??= StartClock.NowMs;
            lock (_stateLock)
            {
                // 观众和已离开的连接不能推动状态机。LAN 自己的消息也映射到最初加入的玩家。
                if (_disposed) return;
                if (type == MessageType.SwitchRole)
                {
                    if (payload.Length == 1 && (_players.TryGetValue(sender.TransportId, out var connection) ||
                        _watchers.TryGetValue(sender.TransportId, out connection)))
                        SwitchRole(connection, (MatchRole)payload[0]);
                    return;
                }
                if (_watchers.TryGetValue(sender.TransportId, out var watcher))
                {
                    HandleWatcher(watcher, type, payload, receivedMs.GetValueOrDefault());
                    return;
                }
                if (!_players.TryGetValue(sender.TransportId, out var member)) return;
                sender = member;
                if (_waitingForScenes && type != MessageType.ClockProbe && type != MessageType.SceneReady &&
                    type != MessageType.LeaveRoom && type != MessageType.Kick) return;
                switch (type)
                {
                    case MessageType.ClockProbe:
                        ReplyToProbe(sender, payload, receivedMs.GetValueOrDefault());
                        break;
                    case MessageType.SceneReady:
                        HandleSceneReady(sender, payload);
                        break;
                    case MessageType.LeaveRoom:
                        break;

                    case MessageType.Ready:
                        HandleReady(sender, payload);
                        break;

                    case MessageType.MatchArchive:
                        if (IsMatch && State == RoomState.Lobby && IsCreator(sender) &&
                            payload.Length == 1 && payload[0] <= 1 && _archivePlayers != (payload[0] == 1))
                        {
                            _archivePlayers = payload[0] == 1;
                            _transport.SendToAll((byte)MessageType.MatchArchive, payload);
                        }
                        break;

                    case MessageType.RoomConfig:
                        HandleRoomConfig(sender, payload);
                        break;

                    case MessageType.EnterChartSelect:
                        if (State == RoomState.Lobby && IsCreator(sender))
                            SetState(RoomState.ChartSelect);
                        break;

                    case MessageType.ChartVote:
                        HandleVote(sender, payload);
                        break;

                    case MessageType.DownloadProgress:
                        HandleDownloadProgress(sender, payload);
                        break;

                    case MessageType.DownloadComplete:
                        HandleDownloadComplete(sender);
                        break;

                    case MessageType.DownloadFailed:
                        if (State == RoomState.Downloading) AbortRound(RoomNotice.DownloadFailed, sender.PlayerId);
                        break;

                    case MessageType.GameplayLoaded:
                        if (State == RoomState.Playing && !_lastComboTime.ContainsKey(sender.PlayerId))
                            _lastComboTime[sender.PlayerId] = NowMs;
                        break;

                    case MessageType.LiveStart:
                    case MessageType.LiveHistory:
                    case MessageType.LiveFrames:
                    case MessageType.LiveScore:
                    case MessageType.LiveEnd:
                        PublishLive(sender, type, payload);
                        break;

                    case MessageType.TouchFrame:
                        ForwardTouches(sender, payload);
                        break;

                    case MessageType.ComboUpdate:
                        HandleComboUpdate(sender, payload);
                        break;

                    case MessageType.PlayerFinished:
                        HandlePlayerFinished(sender, payload);
                        break;

                    case MessageType.SkillCast:
                        HandleSkillCast(sender, payload);
                        break;

                    case MessageType.BackToLobby:
                        break;

                    case MessageType.Kick:
                        HandleKick(sender, payload);
                        break;
                }
            }
        }

        public void HandleLeaveRoom(IHostPlayer sender)
        {
            RemovePlayer(sender);
            sender.SendEmpty((byte)MessageType.LeaveRoom);
        }

        bool IsCreator(IHostPlayer player) => Creator != null && player.TransportId == Creator.TransportId;

        void HandleReady(IHostPlayer sender, byte[] payload)
        {
            var msg = _serializer.Deserialize<ReadyMessage>(payload);
            if (msg == null) return;

            if (State == RoomState.Downloading)
            {
                if (msg.IsReady) HandleReadyForPlay(sender);
                return;
            }

            if (State == RoomState.Lobby)
            {
                _readyState[sender.PlayerId] = msg.IsReady;
                BroadcastSnapshot();
            }
        }

        void HandleRoomConfig(IHostPlayer sender, byte[] payload)
        {
            if (!IsCreator(sender) || State != RoomState.Lobby || IsMatch) return;
            var msg = _serializer.Deserialize<RoomConfigMessage>(payload);
            if (msg == null) return;
            RoomType = (RoomType)msg.RoomType;
            Broadcast(MessageType.RoomConfig, msg);
            BroadcastSnapshot();
        }

        void HandleVote(IHostPlayer sender, byte[] payload)
        {
            if (State != RoomState.ChartSelect || _selectingRandom) return;
            var msg = _serializer.Deserialize<ChartVoteMessage>(payload);
            if (msg == null) return;

            _votes[sender.PlayerId] = new VoteEntry
            {
                PlayerId = sender.PlayerId,
                LevelId = msg.LevelId,
                LevelName = msg.LevelName
            };

            BroadcastVoteStatus();

            if (_votes.Count >= _players.Count)
                FinalizeVote();
        }

        void FinalizeVote()
        {
            if (State != RoomState.ChartSelect || _selectingRandom) return;

            var pool = _votes.Values.Where(v => v.LevelId >= 0).ToList();

            if (pool.Count == 0)
            {
                _selectingRandom = true;
                CancelTimer(ref _voteTimeoutCts);
                _ = FinalizeVoteRandomAsync(_round);
                return;
            }

            var pick = pool[ThreadSafeRandom.Next(pool.Count)];
            SelectedLevelId = pick.LevelId;
            SelectedLevelName = pick.LevelName;

            var candidates = pool.Select(v => v.LevelName).Distinct().ToArray();

            Broadcast(MessageType.ChartResult, new ChartResultMessage
            {
                LevelId = pick.LevelId,
                LevelName = pick.LevelName,
                Candidates = candidates
            });

            SetState(RoomState.Downloading);
        }

        bool _selectingRandom;

        async Task FinalizeVoteRandomAsync(int round)
        {
            RandomLevelItem[]? items = null;
            try { items = await _randomLevelProvider.GetRandomLevelsAsync(5); }
            catch (Exception ex) { OnLog($"[HostLogic] 随机选曲失败: {ex.Message}"); }

            lock (_stateLock)
            {
                if (_disposed || State != RoomState.ChartSelect || _round != round || !_selectingRandom) return;
                _selectingRandom = false;
                if (items == null || items.Length == 0)
                {
                    AbortRound(RoomNotice.RandomUnavailable);
                    return;
                }

                var pick = items[ThreadSafeRandom.Next(items.Length)];
                SelectedLevelId = pick.Id;
                SelectedLevelName = pick.LevelName;
                Broadcast(MessageType.ChartResult, new ChartResultMessage
                {
                    LevelId = pick.Id, LevelName = pick.LevelName,
                    Candidates = items.Select(i => i.LevelName).ToArray()
                });
                SetState(RoomState.Downloading);
            }
        }

        /// <summary>日志钩子。服务端指向 Console.WriteLine，Unity 侧指向 Debug.Log。</summary>
        protected virtual void OnLog(string message) { }

        void HandleDownloadProgress(IHostPlayer sender, byte[] payload)
        {
            if (State != RoomState.Downloading || _readyPhaseCts != null) return;
            var msg = _serializer.Deserialize<DownloadProgressMessage>(payload);
            if (msg == null || float.IsNaN(msg.Progress)) return;
            // 完成必须由 DownloadComplete 确认，迟到的进度包不能撤销完成状态。
            if (_downloadProgress.TryGetValue(sender.PlayerId, out var prev) && prev >= 1f) return;
            _downloadProgress[sender.PlayerId] = Math.Clamp(msg.Progress, 0f, 0.99f);
            BroadcastDownloadStatus();
        }

        void HandleDownloadComplete(IHostPlayer sender)
        {
            if (State != RoomState.Downloading) return;
            _downloadProgress[sender.PlayerId] = 1f;
            BroadcastDownloadStatus();
            CheckAllDownloaded();
        }

        const int DownloadDeadlineMs = 180000;
        const int ScoreDeadlineMs = 30000;
        static long NowMs => (long)StartClock.NowMs;
        long _phaseStart;
        CancellationTokenSource? _readyPhaseCts;
        CancellationTokenSource? _deadlineCts;
        readonly HashSet<byte> _readyForPlay = new HashSet<byte>();

        void CheckAllDownloaded()
        {
            if (State != RoomState.Downloading || _players.Count == 0 ||
                !_players.Values.All(p => _downloadProgress.TryGetValue(p.PlayerId, out var prog) && prog >= 1f)) return;
            CancelTimer(ref _deadlineCts);
            if (_players.Values.All(p => _readyForPlay.Contains(p.PlayerId)))
            {
                StartGame();
                return;
            }
            if (_readyPhaseCts != null) return;
            BroadcastSnapshot();
            _readyPhaseCts = new CancellationTokenSource();
            _ = ReadyCountdown(_readyPhaseCts.Token);
        }

        async Task ReadyCountdown(CancellationToken ct)
        {
            try
            {
                for (int i = 30; i >= 1; i--)
                {
                    lock (_stateLock)
                    {
                        if (_disposed || ct.IsCancellationRequested || State != RoomState.Downloading) return;
                        Broadcast(MessageType.Countdown, new CountdownMessage { Seconds = i });
                    }
                    await Task.Delay(1000, ct);
                }
                lock (_stateLock)
                    if (!_disposed && !ct.IsCancellationRequested && State == RoomState.Downloading) StartGame();
            }
            catch (OperationCanceledException) { }
        }

        void StartGame()
        {
            if (_disposed || State != RoomState.Downloading || _players.Count == 0) return;
            _finishedPlayers.Clear();
            _lastComboTime.Clear();
            _lastReportedScore.Clear();
            _lastReportedMaxCombo.Clear();
            // 旧版不响应 SyncOffer。仅全员支持时启用同步，进场前先通知所有人要等待。
            _waitingForScenes = _players.Values.All(p => _clockPeers.Contains(p.PlayerId));
            UpdateStartStatus();
            SetState(RoomState.Playing);
            BroadcastLiveStatus();
            Broadcast(MessageType.GameStart, new StateChangeMessage { State = (byte)RoomState.Playing });
        }

        async Task WatchDeadline(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(1000, ct);
                    lock (_stateLock)
                        if (!_disposed && !ct.IsCancellationRequested) CheckDeadline(NowMs);
                }
            }
            catch (OperationCanceledException) { }
        }

        // 慢设备在 GameplayLoaded 或首个成绩之前使用加载宽限，旧客户端靠首个成绩自动切换。
        internal void CheckDeadline(long now)
        {
            if (State == RoomState.Downloading && _readyPhaseCts == null && now - _phaseStart >= DownloadDeadlineMs)
                AbortRound(RoomNotice.DownloadTimeout);
            if (State != RoomState.Playing) return;
            if (_waitingForScenes)
            {
                if (now - _phaseStart >= StartClock.LoadTimeoutMs)
                    AbortRound(RoomNotice.SceneTimeout);
                return;
            }
            foreach (var p in _players.Values)
            {
                if (_finishedPlayers.Contains(p.PlayerId)) continue;
                bool loaded = _lastComboTime.TryGetValue(p.PlayerId, out var last);
                if (loaded ? now - last < ScoreDeadlineMs : now - _phaseStart < StartClock.LoadTimeoutMs) continue;
                _finishedPlayers.Add(p.PlayerId);
                EndFeed(p.PlayerId);
                Broadcast(MessageType.RoomNotice, new RoomNoticeMessage { Reason = RoomNotice.PlayerTimedOut, PlayerId = p.PlayerId });
            }
            CheckAllFinished();
        }

        void HandleReadyForPlay(IHostPlayer sender)
        {
            if (!_downloadProgress.TryGetValue(sender.PlayerId, out var progress) || progress < 1f) return;
            _readyForPlay.Add(sender.PlayerId);
            BroadcastSnapshot();
            CheckAllDownloaded();
        }

        void HandleComboUpdate(IHostPlayer sender, byte[] payload)
        {
            if (State != RoomState.Playing) return;
            if (_finishedPlayers.Contains(sender.PlayerId)) return;

            var msg = _serializer.Deserialize<ComboUpdateMessage>(payload);
            if (msg == null) return;

            if (msg.Score < 0 || msg.Combo < 0 || msg.MaxCombo < 0)
                return;

            if (_lastReportedScore.TryGetValue(sender.PlayerId, out var lastScore) && msg.Score < lastScore)
                return;
            _lastReportedScore[sender.PlayerId] = msg.Score;
            _lastReportedMaxCombo[sender.PlayerId] = msg.MaxCombo;

            _lastComboTime[sender.PlayerId] = NowMs;

            BroadcastExcept(sender.TransportId, MessageType.PlayerSync, new PlayerSyncMessage
            {
                PlayerId = sender.PlayerId,
                Combo = msg.Combo,
                Score = msg.Score,
                MaxCombo = msg.MaxCombo
            });
        }

        void HandlePlayerFinished(IHostPlayer sender, byte[] payload)
        {
            if (State != RoomState.Playing) return;
            var msg = _serializer.Deserialize<PlayerFinishedMessage>(payload);
            if (msg == null || !_finishedPlayers.Add(sender.PlayerId)) return;

            EndFeed(sender.PlayerId);
            msg.PlayerId = sender.PlayerId;
            _finishedData[sender.PlayerId] = msg;
            BroadcastExcept(sender.TransportId, MessageType.PlayerFinished, msg);
            CheckAllFinished();
        }

        void CheckAllFinished()
        {
            if (State != RoomState.Playing || _players.Count == 0 ||
                _players.Values.Any(p => !_finishedPlayers.Contains(p.PlayerId))) return;

            _lastComboTime.Clear();

            var rankings = _players.Values
                .Select(p =>
                {
                    _finishedData.TryGetValue(p.PlayerId, out var f);
                    return new PlayerResult
                    {
                        PlayerId = p.PlayerId,
                        UserId = p.UserId,
                        Score = f?.FinalScore ?? (_lastReportedScore.TryGetValue(p.PlayerId, out var s) ? s : 0),
                        MaxCombo = f?.MaxCombo ?? (_lastReportedMaxCombo.TryGetValue(p.PlayerId, out var mc) ? mc : 0),
                        MaxPure = f?.MaxPure ?? 0,
                        Pure = f?.Pure ?? 0,
                        Far = f?.Far ?? 0,
                        Lost = f?.Lost ?? 0
                    };
                })
                .OrderByDescending(r => r.Score)
                .ToArray();

            for (int i = 0; i < rankings.Length; i++)
                rankings[i].Rank = i + 1;

            var results = new ResultsMessage { Rankings = rankings };
            Broadcast(MessageType.Results, results);
            SendWatchers(MessageType.WatchResults, results);
            SetState(RoomState.Lobby);
        }

        void HandleSkillCast(IHostPlayer sender, byte[] payload)
        {
            if (State != RoomState.Playing || RoomType != RoomType.Casual) return;
            if (_finishedPlayers.Contains(sender.PlayerId)) return;

            var msg = _serializer.Deserialize<SkillCastMessage>(payload);
            if (msg == null) return;

            // 现在只剩「干扰别人」这一种网络技能，目标固定是所有其他玩家。
            // SelfBoost（增强自己）纯客户端本地生效，正常客户端不会发到这里；
            // 只认白名单里的 ID，改过的客户端塞别的值进来也广播不出去。
            if (msg.SkillId != (byte)SkillId.DistractOthers) return;

            // 不做冷却限制：技能消耗血条，血条本身就是限流（干扰一次 25 点，回满要上百个 note）。
            // 之前那道 5 秒冷却只会回一条 Error，而客户端把任何 Error 都当断线处理，连点就被踢出对局。

            var effect = new SkillEffectMessage
            {
                CasterPlayerId = sender.PlayerId,
                SkillId = msg.SkillId,
                // 占位时长：动画资源接入后由客户端按自身长度播放，这个值只是上限。
                Duration = DistractDuration
            };

            BroadcastExcept(sender.TransportId, MessageType.SkillEffect, effect);
        }

        void HandleKick(IHostPlayer sender, byte[] payload)
        {
            if (!IsCreator(sender)) return;
            var msg = _serializer.Deserialize<KickMessage>(payload);
            if (msg == null) return;

            var target = _players.Values.FirstOrDefault(p => p.PlayerId == msg.PlayerId);
            if (target == null || IsCreator(target) || target == ServerPlayer) return;

            SendToPlayer(target, MessageType.Kick, msg);
            target.Kick();
            RemovePlayerInternal(target);
        }

        CancellationTokenSource? _voteTimeoutCts;

        void SetState(RoomState state)
        {
            CancelTimer(ref _voteTimeoutCts);
            CancelTimer(ref _readyPhaseCts);
            CancelTimer(ref _deadlineCts);
            _selectingRandom = false;
            _phaseStart = NowMs;
            State = state;
            if (state == RoomState.Lobby || state == RoomState.ChartSelect) ResetStart();
            if (state == RoomState.Downloading)
                Broadcast(MessageType.SyncOffer, new SyncOfferMessage { Round = _round });
            Broadcast(MessageType.StateChange, new StateChangeMessage { State = (byte)state });

            if (state == RoomState.Downloading || state == RoomState.Playing)
            {
                _deadlineCts = new CancellationTokenSource();
                _ = WatchDeadline(_deadlineCts.Token);
            }

            if (state == RoomState.Lobby)
            {
                _votes.Clear();
                _downloadProgress.Clear();
                _finishedPlayers.Clear();
                _finishedData.Clear();
                _lastReportedScore.Clear();
                _lastReportedMaxCombo.Clear();
                _readyState.Clear();
                _readyForPlay.Clear();
                SelectedLevelId = null;
                SelectedLevelName = null;
            }
            else if (state == RoomState.ChartSelect)
            {
                _votes.Clear();
                _downloadProgress.Clear();
                _readyState.Clear();
                _touchRates.Clear();
                _round++;
                _voteTimeoutCts = new CancellationTokenSource();
                _ = VoteCountdown(_voteTimeoutCts.Token);
            }

            BroadcastSnapshot();
            NotifyRoomChanged();
        }

        async Task VoteCountdown(CancellationToken ct)
        {
            try
            {
                for (int i = 30; i >= 1; i--)
                {
                    lock (_stateLock)
                    {
                        if (_disposed || ct.IsCancellationRequested || State != RoomState.ChartSelect) return;
                        Broadcast(MessageType.Countdown, new CountdownMessage { Seconds = i });
                    }
                    await Task.Delay(1000, ct);
                }
            }
            catch (TaskCanceledException) { return; }

            lock (_stateLock)
            {
                if (_disposed || ct.IsCancellationRequested || State != RoomState.ChartSelect) return;

                foreach (var p in _players.Values)
                {
                    if (!_votes.ContainsKey(p.PlayerId))
                    {
                        _votes[p.PlayerId] = new VoteEntry
                        {
                            PlayerId = p.PlayerId,
                            LevelId = -1,
                            LevelName = "任意"
                        };
                    }
                }

                BroadcastVoteStatus();
                FinalizeVote();
            }
        }

        SnapshotPlayer[] SnapshotPlayers() => _players.Values.Select(p => new SnapshotPlayer
        {
            PlayerId = p.PlayerId,
            UserId = p.UserId,
            IsReady = State == RoomState.Downloading ? _readyForPlay.Contains(p.PlayerId)
                : _readyState.TryGetValue(p.PlayerId, out var r) && r,
            DownloadProgress = _downloadProgress.TryGetValue(p.PlayerId, out var prog) ? prog : 0f
        }).ToArray();

        void BroadcastSnapshot()
        {
            var hostPlayerId = Creator?.PlayerId ?? (byte)0;
            var players = SnapshotPlayers();
            if (State == RoomState.Downloading) BroadcastLiveStatus(players);

            foreach (var p in _players.Values)
            {
                var msg = new RoomSnapshotMessage
                {
                    State = (byte)State,
                    RoomType = (byte)RoomType,
                    HostPlayerId = hostPlayerId,
                    LocalPlayerId = p.PlayerId,
                    Players = players,
                    SelectedLevelId = SelectedLevelId,
                    SelectedLevelName = SelectedLevelName
                };
                SendToPlayer(p, MessageType.RoomSnapshot, msg);
            }
        }

        void BroadcastVoteStatus()
        {
            Broadcast(MessageType.VoteStatus, new VoteStatusMessage { Votes = _votes.Values.ToArray() });
        }

        void BroadcastDownloadStatus()
        {
            var status = _players.Values.Select(p => new PlayerDownloadInfo
            {
                PlayerId = p.PlayerId,
                Progress = _downloadProgress.TryGetValue(p.PlayerId, out var prog) ? prog : 0f,
                Complete = _downloadProgress.TryGetValue(p.PlayerId, out var c) && c >= 1f
            }).ToArray();
            Broadcast(MessageType.DownloadStatus, new DownloadStatusMessage { Players = status });
            BroadcastLiveStatus();
        }

        void Broadcast<T>(MessageType type, T message) where T : class
        {
            var payload = _serializer.Serialize(message);
            _transport.SendToAll((byte)type, payload);
        }

        void BroadcastExcept<T>(int excludeTransportId, MessageType type, T message) where T : class
        {
            var payload = _serializer.Serialize(message);
            _transport.SendToAllExcept(excludeTransportId, (byte)type, payload);
        }

        // 发序列化消息给单个玩家。原 NodeConnection.SendMessage<T> 的 transport 无关版。
        void SendToPlayer<T>(IHostPlayer player, MessageType type, T message) where T : class
        {
            var payload = _serializer.Serialize(message);
            player.SendRaw((byte)type, payload);
        }

        void AbortRound(RoomNotice reason, byte playerId = 0)
        {
            Broadcast(MessageType.RoomNotice, new RoomNoticeMessage { Reason = reason, PlayerId = playerId });
            SetState(RoomState.Lobby);
        }

        static void CancelTimer(ref CancellationTokenSource? timer)
        {
            var current = timer;
            timer = null;
            if (current == null) return;
            current.Cancel();
            current.Dispose();
        }

        public HostRoomInfo GetInfo()
        {
            lock (_stateLock) return SnapshotInfo();
        }

        HostRoomInfo SnapshotInfo() => new HostRoomInfo
        {
            RoomId = RoomId,
            RoomName = RoomName,
            HostUserId = Creator?.UserId ?? 0,
            CurrentPlayers = _players.Count,
            MaxPlayers = MaxPlayers,
            Status = State.ToString(),
            IsPrivate = IsPrivate,
            SelectedLevelId = SelectedLevelId,
            SelectedLevelName = SelectedLevelName
        };

        public void Dispose()
        {
            lock (_stateLock)
            {
                if (_disposed) return;
                _disposed = true;
                CancelTimer(ref _deadlineCts);
                CancelTimer(ref _readyPhaseCts);
                CancelTimer(ref _voteTimeoutCts);
                _players.Clear();
                _watchers.Clear();
                Array.Clear(_watchSeats, 0, _watchSeats.Length);
            }
        }
    }
}
