using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading.Channels;
using Cnoawa.Host;
using CnoawaProtocol;
using MemoryPack;

namespace Cnoawa;

public class NodeConnection : IHostPlayer, IMatchRoleConnection
{
    readonly int _connId;
    readonly TcpClient? _tcp;
    readonly NetworkStream? _stream;
    readonly WebSocket? _webSocket;
    readonly GameNode _node;
    readonly Channel<byte[]> _sendQueue = Channel.CreateBounded<byte[]>(512);
    readonly CancellationTokenSource _cts = new();
    readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Completion => _completed.Task;

    long _lastRecv = Environment.TickCount64;
    int _droppedTouches;
    int _pendingBytes;
    public int DroppedTouchFrames => Volatile.Read(ref _droppedTouches);
    const int HeartbeatTimeoutSec = 30;
    const int PingIntervalSec = 15;

    public int ConnId => _connId;
    public bool IsAuthenticated { get; private set; }
    public int UserId { get; private set; }
    public bool IsWatchConnection { get; private set; }

    bool IMatchRoleConnection.TrySetSpectator(bool spectator)
    {
        lock (_node.RoleLock)
        {
            if (!spectator && _node.HasOtherPlayer(UserId, _connId)) return false;
            IsWatchConnection = spectator;
            return true;
        }
    }
    public int? AuthorizedRoomId { get; private set; }
    public byte PlayerId { get; set; }
    public volatile NodeRoom? CurrentRoom;

    // === IHostPlayer ===
    int IHostPlayer.TransportId => _connId;
    void IHostPlayer.Kick() => CloseAfterSend();

    public NodeConnection(int connId, TcpClient tcp, GameNode node)
    {
        _connId = connId;
        _tcp = tcp;
        _stream = tcp.GetStream();
        _node = node;
    }

    public NodeConnection(int connId, WebSocket webSocket, GameNode node)
    {
        _connId = connId;
        _webSocket = webSocket;
        _node = node;
    }

    public async Task RunAsync(CancellationToken externalCt)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt, _cts.Token);
        var ct = linkedCts.Token;

        var writeTask = WriteLoop(ct);
        var pingTask = PingLoop(ct);
        var authTimeoutTask = AuthTimeoutAsync(ct);

        try
        {
            var headerBuf = new byte[4];
            var payloadBuf = new byte[FrameCodec.MaxFrameSize + FrameCodec.HeaderSize];

            while (!ct.IsCancellationRequested)
            {
                var frame = _webSocket == null
                    ? await FrameCodec.ReadFrameAsync(_stream!, headerBuf, payloadBuf, ct)
                    : await FrameCodec.ReadWebSocketAsync(_webSocket, payloadBuf, ct);
                if (frame == null || _gracefulClose) break;

                Interlocked.Exchange(ref _lastRecv, Environment.TickCount64);
                var (type, payload) = frame.Value;

                if (type == (MessageType)0xAA && payload.Length >= 2 && payload[0] == 0x55 && payload[1] == 0x01)
                {
                    _closingProbe = _webSocket != null && !IsAuthenticated;
                    Send(FrameCodec.Encode((MessageType)0xAA, new byte[] { 0x55, 0x02 }));
                    CloseAfterSend();
                    // 等待期间仍计入连接上限，停服时也能取消该连接。
                    if (_closingProbe) await writeTask;
                    break;
                }

                HandleMessage(type, payload);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (WebSocketException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[Cnoawa] 连接 #{_connId} 异常: {ex.Message}");
        }
        finally
        {
            try
            {
                if (!_gracefulClose) Close();
                _node.RemoveConnection(_connId);
                await Task.WhenAll(writeTask, pingTask, authTimeoutTask);
            }
            finally { _completed.TrySetResult(); }
        }
    }

    void HandleMessage(MessageType type, byte[] payload)
    {
        try
        {
            switch (type)
            {
                case MessageType.WatchAuth:
                case MessageType.Auth:
                    HandleAuth(payload, type == MessageType.WatchAuth);
                    break;
                case MessageType.Ping:
                    Send(FrameCodec.EncodeEmpty(MessageType.Pong));
                    break;
                case MessageType.Pong:
                    break;
                default:
                    if (!IsAuthenticated)
                    {
                        SendError(401, "未认证");
                        return;
                    }
                    if (type == MessageType.LeaveRoom && CurrentRoom != null)
                    {
                        CurrentRoom.HandleLeaveRoom(this);
                        return;
                    }
                    if (IsWatchConnection != (type == MessageType.WatchRoom) && CurrentRoom == null)
                    {
                        SendError(403, "连接角色与房间操作不符");
                        return;
                    }
                    if (CurrentRoom != null)
                        CurrentRoom.HandleMessage(this, type, payload);
                    else
                        HandleLobbyMessage(type, payload);
                    break;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Cnoawa] #{_connId} 消息处理异常 ({type}): {ex.Message}");
        }
    }

    async Task AuthTimeoutAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(5000, ct);
            if (!IsAuthenticated)
            {
                Console.WriteLine($"[Cnoawa] #{_connId} 认证超时，断开");
                Close();
            }
        }
        catch (OperationCanceledException) { }
    }

    void HandleAuth(byte[] payload, bool watch)
    {
        if (IsAuthenticated) return;

        var msg = MemoryPackSerializer.Deserialize<AuthMessage>(payload);
        if (msg == null || string.IsNullOrEmpty(msg.Token))
        {
            SendMessage(MessageType.AuthResult, new AuthResultMessage { Success = false, Reason = "无效的认证消息" });
            return;
        }

        const byte CurrentProtocolVersion = 2;
        if (msg.ProtocolVersion != CurrentProtocolVersion)
        {
            SendMessage(MessageType.AuthResult, new AuthResultMessage
            {
                Success = false,
                Reason = $"协议版本不匹配，需要 v{CurrentProtocolVersion}，收到 v{msg.ProtocolVersion}。请更新客户端。"
            });
            return;
        }

        var result = _node.ValidateToken(msg.Token);
        if (result == null)
        {
            SendMessage(MessageType.AuthResult, new AuthResultMessage { Success = false, Reason = "Token 无效或已过期" });
            return;
        }

        IsWatchConnection = watch;
        UserId = result.Value.userId;
        AuthorizedRoomId = result.Value.roomId;

        lock (_node.RoleLock)
        {
            IsAuthenticated = true;
            if (!watch) _node.DisconnectExistingUser(UserId, _connId);
        }

        SendMessage(MessageType.AuthResult, new AuthResultMessage
        {
            Success = true,
            UserId = UserId,
            PlayerId = PlayerId
        });

        Console.WriteLine($"[Cnoawa] #{_connId} 认证成功: userId={UserId}");
    }

    void HandleLobbyMessage(MessageType type, byte[] payload)
    {
        switch (type)
        {
            case MessageType.CreateMatch:
            case MessageType.CreateRoom:
                var create = MemoryPackSerializer.Deserialize<CreateRoomMessage>(payload);
                if (create == null) return;
                if (AuthorizedRoomId == null)
                {
                    SendError(403, "连接令牌中未包含房间ID");
                    return;
                }
                if (!HostLogic.IsAllowedRoomSize(create.MaxPlayers))
                {
                    SendError(400, "人数应为 2、4、8 或 16");
                    return;
                }
                var maxPlayers = create.MaxPlayers;
                var roomName = string.IsNullOrEmpty(create.RoomName) ? "未命名房间" : create.RoomName.Length > 50 ? create.RoomName[..50] : create.RoomName;
                var room = _node.CreateRoom(AuthorizedRoomId.Value, roomName, maxPlayers, create.IsPrivate, this, type == MessageType.CreateMatch);
                if (room == null)
                {
                    SendError(409, "节点已满或房间号已被使用，请重新建房");
                    return;
                }
                SendMessage(MessageType.CreateRoomResult, new CreateRoomResultMessage { Success = true });
                break;

            case MessageType.WatchRoom:
            case MessageType.JoinMatch:
            case MessageType.JoinRoom:
                var join = MemoryPackSerializer.Deserialize<JoinRoomMessage>(payload);
                if (join == null) return;
                var target = _node.GetRoom(join.RoomId);
                if (target == null)
                {
                    SendMessage(MessageType.JoinRoomResult, new JoinRoomResultMessage { Success = false, Reason = "房间不存在" });
                    return;
                }
                if (type == MessageType.WatchRoom)
                {
                    if (!target.TryWatch(this)) SendError(409, "该房间未开放观战或观战席已满");
                    return;
                }
                if (target.IsMatch != (type == MessageType.JoinMatch))
                {
                    SendError(409, "该房间的比赛模式已改变，请刷新后重试");
                    return;
                }
                target.HandleJoin(this);
                break;

            default:
                SendError(400, "未加入房间");
                break;
        }
    }

    public void SendMessage<T>(MessageType type, T message) where T : class
    {
        var payload = MemoryPackSerializer.Serialize(message);
        var frame = FrameCodec.Encode(type, payload);
        Send(frame);
    }

    public void SendRaw(byte messageType, byte[] payload)
    {
        Send(FrameCodec.Encode((MessageType)messageType, payload));
    }

    public void SendEmpty(byte messageType)
    {
        Send(FrameCodec.EncodeEmpty((MessageType)messageType));
    }

    public void SendError(int code, string message)
    {
        SendMessage(MessageType.Error, new ErrorMessage { Code = code, Message = message });
    }

    void Send(byte[] frame)
    {
        // 观战快照可丢弃。为名单、结算等控制消息预留队列空间。
        if (frame[4] == (byte)MessageType.TouchFrame && _sendQueue.Reader.Count >= 128)
        {
            Interlocked.Increment(ref _droppedTouches);
            return;
        }
        // 成绩是定期快照，优先让位于按放和判定。过载只影响这名观众，客户端通过帧号请求重同步。
        var type = (MessageType)frame[4];
        if (type == MessageType.LiveScore && _sendQueue.Reader.Count >= 128) return;
        if (type is MessageType.LiveFrames or MessageType.LiveHistory &&
            (_sendQueue.Reader.Count >= 448 || Volatile.Read(ref _pendingBytes) > 7 * 1024 * 1024)) return;
        Interlocked.Add(ref _pendingBytes, frame.Length);
        if (_sendQueue.Writer.TryWrite(frame)) return;
        Interlocked.Add(ref _pendingBytes, -frame.Length);
        if (!_cts.IsCancellationRequested && !_gracefulClose)
        {
            Console.WriteLine($"[Cnoawa] #{_connId} 发送队列满，断开连接");
            Close();
        }
    }

    async Task WriteLoop(CancellationToken ct)
    {
        try
        {
            await foreach (var frame in _sendQueue.Reader.ReadAllAsync(ct))
            {
                if (_webSocket == null) await _stream!.WriteAsync(frame, ct);
                else await _webSocket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, ct);
                Interlocked.Add(ref _pendingBytes, -frame.Length);
            }
        }
        catch { Close(); return; }

        if (_gracefulClose)
        {
            if (_webSocket?.State == WebSocketState.Open)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(1000);
                try
                {
                    // 探针分支已结束接收，可以等对端确认关闭。立即 Abort 会让代理丢弃刚发出的应答。
                    // 踢人时可能仍在读消息，保持单读者，只关闭输出。
                    if (_closingProbe)
                    {
                        await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token);
                        _cts.Cancel();
                        return;
                    }
                    await _webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", timeout.Token);
                    if (IsWatchConnection)
                    {
                        // 保持已有的接收循环处理关闭应答，不与它并发读取。
                        _cts.CancelAfter(1000);
                        return;
                    }
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or InvalidOperationException) { }
            }
            Close();
        }
    }

    async Task PingLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(PingIntervalSec * 1000, ct);

                if (Environment.TickCount64 - Interlocked.Read(ref _lastRecv) > HeartbeatTimeoutSec * 1000L)
                {
                    Console.WriteLine($"[Cnoawa] #{_connId} 心跳超时，断开");
                    Close();
                    return;
                }

                Send(FrameCodec.EncodeEmpty(MessageType.Ping));
            }
        }
        catch { }
    }

    volatile bool _gracefulClose;
    volatile bool _closingProbe;

    internal void FinishWatching()
    {
        _cts.CancelAfter(2000);
        CloseAfterSend();
    }

    public void CloseAfterSend()
    {
        _gracefulClose = true;
        _sendQueue.Writer.TryComplete();
    }

    public void Close()
    {
        _cts.Cancel();
        _sendQueue.Writer.TryComplete();
        try { _tcp?.Close(); _webSocket?.Abort(); } catch { }
    }
}
