#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using CnoawaProtocol;

namespace Cnoawa.Host
{
    // 社区节点切换身份时还需原子更新账号的参赛占用。LAN 没有账号互斥。
    public interface IMatchRoleConnection
    {
        bool TrySetSpectator(bool spectator);
    }

    public partial class HostLogic
    {
        // 不参与 _players 的任何计数、房主转移或状态机操作。
        public const int MaxSpectators = 8;
        public bool IsMatch { get; }
        // LAN 移交房主权限后，原设备仍在运行房间服务，不能被新房主踢出。
        public IHostPlayer? ServerPlayer { get; set; }
        readonly Dictionary<int, IHostPlayer> _watchers = new Dictionary<int, IHostPlayer>();
        readonly Dictionary<byte, (long Start, int Frames)> _touchRates =
            new Dictionary<byte, (long Start, int Frames)>();
        readonly IHostPlayer?[] _watchSeats = new IHostPlayer?[MaxSpectators];
        int _round;

        public IHostPlayer[] AllConnections()
        {
            lock (_stateLock) return _players.Values.Concat(_watchers.Values).ToArray();
        }

        public bool TryWatch(IHostPlayer watcher)
        {
            lock (_stateLock)
            {
                if (_disposed || !IsMatch || _players.Count == 0 || _watchers.Count >= MaxSpectators ||
                    HasMember(watcher)) return false;
                SeatWatcher(watcher);
                SendToPlayer(watcher, MessageType.WatchState, WatchState());
                AnnounceWatchers();
                return true;
            }
        }

        void SeatWatcher(IHostPlayer watcher)
        {
            watcher.PlayerId = 0;
            _watchers.Add(watcher.TransportId, watcher);
            _watchSeats[Array.IndexOf(_watchSeats, null)] = watcher;
        }

        void UnseatWatcher(IHostPlayer watcher)
        {
            _watchers.Remove(watcher.TransportId);
            _liveViewers.Remove(watcher.TransportId);
            _watchSeats[Array.IndexOf(_watchSeats, watcher)] = null;
        }

        WatchRosterMessage Roster() => new WatchRosterMessage
        {
            MaxPlayers = (byte)MaxPlayers,
            ServerPlayerId = ServerPlayer?.PlayerId ?? 0,
            UserIds = _watchSeats.Select(p => p == null ? -1 : Math.Max(0, p.UserId)).ToArray()
        };

        // 调用方持有 _stateLock。验证完才换席，失败不动原来的准备状态和观战订阅。
        void SwitchRole(IHostPlayer sender, MatchRole target)
        {
            void Reply(MatchRole result) => sender.SendRaw((byte)MessageType.RoleResult, new[] { (byte)result });
            bool watch = target == MatchRole.Spectator || target == MatchRole.TransferAndWatch;
            if (!IsMatch || State != RoomState.Lobby || (!watch && target != MatchRole.Player) ||
                _watchers.ContainsKey(sender.TransportId) == watch ||
                (watch && IsCreator(sender) != (target == MatchRole.TransferAndWatch)))
            {
                Reply(MatchRole.Unavailable);
                return;
            }
            if (watch && _players.Count == 1) { Reply(MatchRole.LastPlayer); return; }
            if (watch ? _watchers.Count >= MaxSpectators : _players.Count >= MaxPlayers)
            {
                Reply(MatchRole.Full);
                return;
            }
            if (sender is IMatchRoleConnection connection && !connection.TrySetSpectator(watch))
            {
                Reply(MatchRole.AlreadyPlaying);
                return;
            }

            Reply(watch ? MatchRole.Spectator : MatchRole.Player);
            if (watch)
            {
                RemovePlayerInternal(sender, switching: true);
                SeatWatcher(sender);
            }
            else
            {
                UnseatWatcher(sender);
                AddPlayerInternal(sender, switching: true);
            }
            BroadcastSnapshot();
            NotifyRoomChanged();
            AnnounceWatchers();
        }

        void AnnounceWatchers()
        {
            _transport.SendToAll((byte)MessageType.WatchPresence, new[] { (byte)_watchers.Count });
            var roster = Roster();
            _transport.SendToAll((byte)MessageType.WatchRoster, _serializer.Serialize(roster));
            for (int i = 0; i < _watchSeats.Length; i++)
            {
                var viewer = _watchSeats[i];
                if (viewer == null) continue;
                roster.LocalSeat = (byte)(i + 1);
                SendToPlayer(viewer, MessageType.WatchRoster, roster);
            }
            UpdateDemand();
        }

        WatchStateMessage WatchState() => new WatchStateMessage
        {
            RoomId = RoomId, Round = _round, State = State,
            LevelId = SelectedLevelId ?? -1, LevelName = SelectedLevelName ?? "",
            Players = _players.Values.Select(p => new PlayerInfo { PlayerId = p.PlayerId, UserId = p.UserId }).ToArray()
        };

        void NotifyRoomChanged()
        {
            if (_watchers.Count != 0) SendWatchers(MessageType.WatchState, WatchState());
            OnStateChanged?.Invoke();
        }

        void SendWatchers<T>(MessageType type, T data) where T : class
        {
            if (_watchers.Count == 0) return;
            var payload = _serializer.Serialize(data);
            foreach (var watcher in _watchers.Values) watcher.SendRaw((byte)type, payload);
        }

        void ForwardTouches(IHostPlayer sender, byte[] frame)
        {
            if (!IsMatch || _watchers.Count == 0 || State != RoomState.Playing ||
                _finishedPlayers.Contains(sender.PlayerId)) return;
            // 每人每秒最多 90 帧，允许 60 Hz 采样在网络抖动后小幅突发。
            long now = NowMs;
            if (!_touchRates.TryGetValue(sender.PlayerId, out var rate) || now - rate.Start >= 1000)
                rate = (now, 0);
            if (rate.Frames >= 90 || !TouchFrame.TryStamp(frame, sender.PlayerId, _round)) return;
            _touchRates[sender.PlayerId] = (rate.Start, rate.Frames + 1);
            foreach (var watcher in _watchers.Values)
                if (!_liveViewers.ContainsKey(watcher.TransportId)) watcher.SendRaw((byte)MessageType.TouchFrame, frame);
        }
    }
}
