using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Cnoawa;

public class ApiRegistration
{
    readonly string _apiUrl;
    readonly string _publicAddress;
    readonly ushort _port;
    readonly string _name;
    readonly string _message;
    readonly string _registrationKey;
    readonly GameNode _node;
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    readonly string _commitHash;

    int _nodeId;
    string _token = "";

    public Action? OnForceUpdate { get; set; }

    public ApiRegistration(string apiUrl, string publicAddress, ushort port, string name, string message, string registrationKey, GameNode node)
    {
        _apiUrl = apiUrl.TrimEnd('/');
        _publicAddress = publicAddress;
        _port = port;
        _name = name;
        _message = message;
        _registrationKey = registrationKey;
        _node = node;
        _commitHash = GetGitCommitHash();
    }

    static string GetGitCommitHash()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git", "rev-parse --short HEAD")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            var hash = proc?.StandardOutput.ReadToEnd().Trim() ?? "";
            proc?.WaitForExit(3000);
            return hash;
        }
        catch { return "unknown"; }
    }

    public async Task<bool> RegisterAsync()
    {
        try
        {
            var request = new
            {
                address = _publicAddress,
                port = _port,
                name = _name,
                message = _message,
                maxRooms = _node.MaxRooms,
                supportsWebSockets = _node.WebSocketPort != 0,
                supportsMatches = true,
                acceptingRooms = _node.AcceptingRooms,
                registrationKey = _registrationKey
            };

            using var response = await _http.PostAsJsonAsync($"{_apiUrl}/api/nodes/register", request);
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync();
                Console.WriteLine($"[注册] 失败: {response.StatusCode} - {error}");
                return false;
            }

            var result = await response.Content.ReadFromJsonAsync<RegisterResponse>();
            if (result == null) return false;

            _nodeId = result.Id;
            _token = result.Token;

            _node.NodeToken = result.Token;
            _node.ConfigureJwt(result.JwtPublicKey, result.JwtIssuer, result.JwtAudience);

            Console.WriteLine($"[注册] 成功! 节点 ID: {_nodeId}");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[注册] 异常: {ex.Message}");
            return false;
        }
    }

    // 状态改变时合并通知，避免在心跳间隔取消/创建任务的窗口错过更新。
    readonly SemaphoreSlim _changed = new(1, 1);

    public async Task HeartbeatLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _changed.WaitAsync(29000, ct);
                await SendHeartbeatAsync();
                await Task.Delay(1000, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public void TriggerHeartbeat()
    {
        try { _changed.Release(); }
        catch (SemaphoreFullException) { }
    }

    public async Task SendHeartbeatAsync(bool allowRegistration = true)
    {
        try
        {
            var rooms = _node.GetRoomInfos();
            var request = new
            {
                activeRooms = _node.ActiveRoomCount,
                activeConnections = _node.ActiveConnectionCount,
                rooms,
                acceptingRooms = _node.AcceptingRooms,
                commitHash = _commitHash
            };

            using var msg = new HttpRequestMessage(HttpMethod.Post, $"{_apiUrl}/api/nodes/{_nodeId}/heartbeat")
            {
                Content = JsonContent.Create(request)
            };
            msg.Headers.Add("X-Node-Token", _token);

            using var response = await _http.SendAsync(msg);
            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadFromJsonAsync<HeartbeatResponse>();
                if (body?.RoomsToClose != null)
                {
                    foreach (var roomId in body.RoomsToClose)
                    {
                        Console.WriteLine($"[心跳] 收到管理员指令：关闭房间 #{roomId}");
                        _node.RemoveRoom(roomId);
                    }
                }
                if (body?.ForceUpdate == true)
                {
                    Console.WriteLine("[心跳] 收到强制更新指令，准备关闭节点...");
                    OnForceUpdate?.Invoke();
                }
                Console.WriteLine($"[心跳] 已发送 (房间:{rooms.Count}, 连接:{_node.ActiveConnectionCount})");
            }
            else if (allowRegistration && response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                Console.WriteLine("[心跳] 收到 404，尝试重新注册...");
                var reRegistered = await RegisterAsync();
                if (reRegistered)
                {
                    Console.WriteLine("[心跳] 重新注册成功，正在同步房间");
                    await SendHeartbeatAsync(allowRegistration: false);
                }
                else
                    Console.WriteLine("[心跳] 重新注册失败");
            }
            else if (!response.IsSuccessStatusCode)
            {
                Console.WriteLine($"[心跳] 失败: {response.StatusCode}");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[心跳] 异常: {ex.Message}");
        }
    }

    public async Task UnregisterAsync()
    {
        try
        {
            using var msg = new HttpRequestMessage(HttpMethod.Delete, $"{_apiUrl}/api/nodes/{_nodeId}");
            msg.Headers.Add("X-Node-Token", _token);
            using var response = await _http.SendAsync(msg);
            Console.WriteLine("[注册] 已注销");
        }
        catch { }
    }

    class RegisterResponse
    {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("token")] public string Token { get; set; } = "";
        [JsonPropertyName("jwtPublicKey")] public string JwtPublicKey { get; set; } = "";
        [JsonPropertyName("jwtIssuer")] public string JwtIssuer { get; set; } = "";
        [JsonPropertyName("jwtAudience")] public string JwtAudience { get; set; } = "";
    }

    class HeartbeatResponse
    {
        [JsonPropertyName("roomsToClose")] public List<int>? RoomsToClose { get; set; }
        [JsonPropertyName("forceUpdate")] public bool ForceUpdate { get; set; }
    }
}
