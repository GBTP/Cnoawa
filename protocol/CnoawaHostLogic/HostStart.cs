using System.Collections.Generic;
using CnoawaProtocol;

namespace Cnoawa.Host
{
    public partial class HostLogic
    {
        readonly HashSet<byte> _clockPeers = new HashSet<byte>();
        readonly HashSet<byte> _loadedPeers = new HashSet<byte>();
        bool _waitingForScenes;

        void ResetStart()
        {
            ResetLive();
            _clockPeers.Clear();
            _loadedPeers.Clear();
            _waitingForScenes = false;
        }

        void ReplyToProbe(IHostPlayer sender, byte[] payload, double receivedMs)
        {
            if (State != RoomState.Downloading && !_waitingForScenes) return;
            var probe = _serializer.Deserialize<ClockProbeMessage>(payload);
            if (probe == null || probe.Round != _round) return;
            _clockPeers.Add(sender.PlayerId);
            probe.HostReceivedMs = receivedMs;
            probe.HostSentMs = StartClock.NowMs;
            SendToPlayer(sender, MessageType.ClockReply, probe);
        }

        void HandleSceneReady(IHostPlayer sender, byte[] payload)
        {
            if (!_waitingForScenes || _loadedPeers.Contains(sender.PlayerId)) return;
            var ready = _serializer.Deserialize<SceneReadyMessage>(payload);
            if (ready == null || ready.Round != _round) return;
            if (!ready.Success)
            {
                AbortRound(RoomNotice.SceneFailed, sender.PlayerId);
                return;
            }
            _loadedPeers.Add(sender.PlayerId);
            UpdateStartStatus();
        }

        // 进场与音频起播分开。全部过场完成后只定一次零点，倒计时中有人离开也不改期。
        void UpdateStartStatus()
        {
            if (!_waitingForScenes || _players.Count == 0) return;
            var status = new StartStatusMessage { Round = _round, Loaded = _loadedPeers.Count, Total = _players.Count };
            if (status.Loaded == status.Total)
            {
                _waitingForScenes = false;
                status.AudioZeroMs = StartClock.NowMs + StartClock.PreparationMs;
                foreach (var p in _players.Values) _lastComboTime[p.PlayerId] = (long)status.AudioZeroMs;
            }
            // 先让选手知道首帧要不要上传，再发决定起播的通知。避免两包跨客户端帧分发而漏录第 0 帧。
            if (status.AudioZeroMs > 0) StartLive(status.AudioZeroMs);
            Broadcast(MessageType.StartStatus, status);
        }
    }
}
