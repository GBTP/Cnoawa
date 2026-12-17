using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Cnoawa.Host;
using System.Security.Cryptography;
using CnoawaProtocol;
using Microsoft.IdentityModel.Tokens;

namespace Cnoawa;

public class GameNode
{
    const int MaxPlayersPerRoom = 16;

    readonly IPEndPoint? _tcpEndpoint;
    readonly object _roomLock = new();
    readonly object _connectionLock = new();
    readonly ConcurrentDictionary<int, NodeConnection> _connections = new();
    readonly ConcurrentDictionary<int, NodeRoom> _rooms = new();
    TcpListener _listener = null!;
    CancellationTokenSource _cts = new();
    int _nextConnId;

    RsaSecurityKey? _jwtPublicKey;
    string _jwtIssuer = "";
    string _jwtAudience = "";

    public string ApiUrl { get; set; } = "";
    public volatile string NodeToken = "";
    public ushort WebSocketPort { get; init; }
    public bool AcceptingRooms => string.IsNullOrEmpty(DrainFile) || !File.Exists(DrainFile);
    public string? DrainFile { get; init; }
    public int MaxRooms { get; init; } = 50;
    public int MaxConnections => MaxRooms * (MaxPlayersPerRoom + HostLogic.MaxSpectators) + 4;
    public int ActiveRoomCount => _rooms.Count;
    public int ActiveConnectionCount => _connections.Count;
    public Func<Task>? OnRoomStateChanged { get; set; }
    public TaskCompletionSource<ushort> ListeningReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public GameNode(ushort port) : this(port == 0 ? null : new IPEndPoint(IPAddress.Any, port)) { }

    internal GameNode(IPEndPoint? tcpEndpoint) => _tcpEndpoint = tcpEndpoint;

    public void ConfigureJwt(string publicKeyPem, string issuer, string audience)
    {
        var rsa = RSA.Create();
        rsa.ImportFromPem(publicKeyPem);
        _jwtPublicKey = new RsaSecurityKey(rsa);
        _jwtIssuer = issuer;
        _jwtAudience = audience;
        Console.WriteLine("[Cnoawa] JWT 公钥已配置，本地验签就绪");
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_tcpEndpoint == null && WebSocketPort == 0)
            throw new InvalidOperationException("必须启用 TCP 或 WebSocket 端口");
        await using var web = WebSocketPort == 0 ? null : WebSocketListener.Create(this, WebSocketPort);
        try
        {
            using var stopping = web?.Lifetime.ApplicationStopping.Register(_cts.Cancel);
            if (web != null) await web.StartAsync(_cts.Token);
            if (_tcpEndpoint != null)
            {
                _listener = new TcpListener(_tcpEndpoint);
                _listener.Start();
                Console.WriteLine($"[Cnoawa] TCP 监听 {_listener.LocalEndpoint}");
            }
            ListeningReady.TrySetResult(_listener == null ? (ushort)0 : (ushort)((IPEndPoint)_listener.LocalEndpoint).Port);
            _ = CleanupLoop(_cts.Token);
            if (_listener == null)
            {
                await Task.Delay(Timeout.Infinite, _cts.Token);
                return;
            }
            while (!_cts.IsCancellationRequested)
            {
                var tcp = await _listener.AcceptTcpClientAsync(_cts.Token);
                tcp.NoDelay = true;
                tcp.SendBufferSize = 256 * 1024;
                tcp.ReceiveBufferSize = 256 * 1024;
                var conn = Admit(id => new NodeConnection(id, tcp, this));
                if (conn == null) tcp.Dispose();
                else _ = conn.RunAsync(_cts.Token);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { ListeningReady.TrySetCanceled(); }
        catch (Exception ex)
        {
            ListeningReady.TrySetException(ex);
            throw;
        }
        finally
        {
            _cts.Cancel();
            _listener?.Stop();
            NodeConnection[] connections;
            lock (_connectionLock) connections = _connections.Values.ToArray();
            foreach (var conn in connections) conn.Close();
            await Task.WhenAll(connections.Select(conn => conn.Completion));
            if (web != null) await web.StopAsync();
            Console.WriteLine("[Cnoawa] 节点已停止");
        }
    }

    NodeConnection? Admit(Func<int, NodeConnection> make)
    {
        lock (_connectionLock)
        {
            if (_cts.IsCancellationRequested || _connections.Count >= MaxConnections) return null;
            var conn = make(++_nextConnId);
            _connections[conn.ConnId] = conn;
            return conn;
        }
    }

    internal async Task RunWebSocketAsync(WebSocket socket, CancellationToken request)
    {
        var conn = Admit(id => new NodeConnection(id, socket, this));
        if (conn == null) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, request);
        await conn.RunAsync(lifetime.Token);
    }

    // 普通登录仍按原规则顶号。观众申请参赛时只能占用空闲账号，不能挤掉其他设备。
    internal object RoleLock { get; } = new();
    internal bool HasOtherPlayer(int userId, int exceptConnId) =>
        _connections.Values.Any(c => c.UserId == userId && c.IsAuthenticated &&
            !c.IsWatchConnection && c.ConnId != exceptConnId);

    internal void DisconnectExistingUser(int userId, int exceptConnId)
    {
        foreach (var conn in _connections.Values)
        {
            if (conn.UserId == userId && conn.IsAuthenticated && !conn.IsWatchConnection && conn.ConnId != exceptConnId)
            {
                Console.WriteLine($"[Cnoawa] 顶号: userId={userId}, 踢掉旧连接 #{conn.ConnId}");
                conn.Close();
            }
        }
    }

    public void RemoveConnection(int connId)
    {
        if (_connections.TryRemove(connId, out var conn))
        {
            if (conn.CurrentRoom != null)
                conn.CurrentRoom.RemovePlayer(conn);
            if (conn.DroppedTouchFrames > 0)
                Console.WriteLine($"[Cnoawa] 观战 #{connId} 发送积压，跳过 {conn.DroppedTouchFrames} 帧");
            Console.WriteLine($"[Cnoawa] 连接断开: #{connId}");
        }
    }

    public NodeRoom? GetRoom(int roomId)
    {
        _rooms.TryGetValue(roomId, out var room);
        return room;
    }

    public NodeRoom? CreateRoom(int roomId, string roomName, int maxPlayers, bool isPrivate, NodeConnection creator,
        bool isMatch = false)
    {
        lock (_roomLock)
        {
            if (!AcceptingRooms || _rooms.Count >= MaxRooms || _rooms.ContainsKey(roomId)) return null;
            var room = new NodeRoom(roomId, roomName, maxPlayers, isPrivate, creator, ApiUrl, () => NodeToken, isMatch);
            room.AddPlayer(creator);
            room.OnStateChanged = NotifyRoomStateChanged;
            room.OnRoomEmpty = RemoveRoom;
            _rooms[roomId] = room;
            Console.WriteLine($"[Cnoawa] 创建房间 #{roomId}");
            NotifyRoomStateChanged();
            return room;
        }
    }

    public void RemoveRoom(int roomId)
    {
        if (_rooms.TryRemove(roomId, out var room))
        {
            room.Dispose();
            Console.WriteLine($"[Cnoawa] 房间移除: #{roomId}");
            NotifyRoomStateChanged();
        }
    }

    public List<RoomInfo> GetRoomInfos()
    {
        return _rooms.Values.Select(r =>
        {
            var info = r.GetInfo();
            return new RoomInfo
            {
                RoomId = info.RoomId,
                RoomName = info.RoomName,
                HostUserId = info.HostUserId,
                CurrentPlayers = info.CurrentPlayers,
                MaxPlayers = info.MaxPlayers,
                Status = info.Status,
                IsPrivate = info.IsPrivate,
                IsMatch = r.IsMatch,
                SelectedLevelId = info.SelectedLevelId,
                SelectedLevelName = info.SelectedLevelName
            };
        }).ToList();
    }

    void NotifyRoomStateChanged()
    {
        if (OnRoomStateChanged == null)
        {
            Console.WriteLine("[Cnoawa] 警告: OnRoomStateChanged 未注册");
            return;
        }
        _ = OnRoomStateChanged.Invoke();
    }

    async Task CleanupLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(30_000, ct);
            var empty = _rooms.Where(kv => kv.Value.IsEmpty).Select(kv => kv.Key).ToList();
            foreach (var id in empty)
                RemoveRoom(id);
            if (_rooms.Count > 0)
                Console.WriteLine($"[Cnoawa] 活跃: {_rooms.Count} 房间, {_connections.Count} 连接");
        }
    }

    public (int userId, int? roomId)? ValidateToken(string token)
    {
        if (_jwtPublicKey == null) return null;

        try
        {
            var handler = new JwtSecurityTokenHandler();
            var parameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = _jwtIssuer,
                ValidateAudience = true,
                ValidAudience = _jwtAudience,
                ValidateLifetime = true,
                // 默认 ClockSkew 是 5 分钟，会把主 API 精心设计的 60 秒连接 token 变成 6 分钟，
                // 恶意节点有充足时间把玩家交上来的 token 中继到别的节点冒名。
                // 主 API 和节点都用 UTC、都在公网上，10 秒足够容忍时钟漂移。
                ClockSkew = TimeSpan.FromSeconds(10),
                IssuerSigningKey = _jwtPublicKey,
                ValidateIssuerSigningKey = true
            };

            var principal = handler.ValidateToken(token, parameters, out _);
            var userIdClaim = principal.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                ?? principal.FindFirst("sub")?.Value
                ?? principal.FindFirst("userId")?.Value;

            if (userIdClaim == null || !int.TryParse(userIdClaim, out var userId))
                return null;

            int? roomId = null;
            var roomIdClaim = principal.FindFirst("roomId")?.Value;
            if (roomIdClaim != null && int.TryParse(roomIdClaim, out var rid))
                roomId = rid;

            return (userId, roomId);
        }
        catch
        {
            return null;
        }
    }
}

public class RoomInfo
{
    public int RoomId { get; set; }
    public string RoomName { get; set; } = "";
    public int HostUserId { get; set; }
    public int CurrentPlayers { get; set; }
    public int MaxPlayers { get; set; }
    public string Status { get; set; } = "Lobby";
    public bool IsPrivate { get; set; }
    public bool IsMatch { get; set; }
    public int? SelectedLevelId { get; set; }
    public string? SelectedLevelName { get; set; }
}
