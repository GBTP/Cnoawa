using System;
using System.Collections.Generic;
using System.Linq;
using CnoawaProtocol;

namespace Cnoawa.Host
{
    public partial class HostLogic
    {
        // 不参与 _players 的任何计数、房主转移或状态机操作。
        public const int MaxSpectators = 8;
        public bool IsMatch { get; }
        readonly Dictionary<int, IHostPlayer> _watchers = new Dictionary<int, IHostPlayer>();
        readonly Dictionary<byte, (long Start, int Frames)> _touchRates =
            new Dictionary<byte, (long Start, int Frames)>();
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
                _watchers.Add(watcher.TransportId, watcher);
                SendToPlayer(watcher, MessageType.WatchState, WatchState());
                AnnounceWatchers();
                return true;
            }
        }

        void AnnounceWatchers()
        {
            _transport.SendToAll((byte)MessageType.WatchPresence, new[] { (byte)_watchers.Count });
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
