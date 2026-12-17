using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using CnoawaProtocol;
using MemoryPack;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Cnoawa.Tests;

// Every listener binds to an ephemeral loopback port. No account, DNS, CDN or external service required.
public sealed class NodeIntegrationTests
{
    [Theory]
    [InlineData("ack")]
    [InlineData("dispose")]
    [InlineData("silent")]
    [InlineData("shutdown")]
    public async Task WebSocketProbeDeliversReplyBeforeClosing(string peer)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        using var tls = Certificate();
        var node = new GameNode(new IPEndPoint(IPAddress.Loopback, 0));
        var serving = node.RunAsync(ct);
        await using var web = WebSocketListener.Create(node, 0, tls);
        try
        {
            await node.ListeningReady.Task.WaitAsync(ct);
            await web.StartAsync(ct);
            var url = new Uri(web.Urls.Single().Replace("https:", "wss:") + "/ws");
            int count = peer is "silent" or "shutdown" ? 1 : 8;
            for (int i = 0; i < count; i++)
            {
                using var socket = new ClientWebSocket();
                socket.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => tls.Equals(cert);
                await socket.ConnectAsync(url, ct);
                await socket.SendAsync(new byte[] { 3, 0, 0, 0, 0xAA, 0x55, 1 }, WebSocketMessageType.Binary, true, ct);
                var buffer = new byte[32];
                var reply = await FrameCodec.ReadWebSocketAsync(socket, buffer, ct);
                Assert.True(reply.HasValue);
                Assert.Equal((MessageType)0xAA, reply.Value.type);
                Assert.Equal(new byte[] { 0x55, 2 }, reply.Value.payload);
                // Bnoawa 的可达性检查收到完整应答就释放连接。
                if (peer == "dispose") continue;
                Assert.Null(await FrameCodec.ReadWebSocketAsync(socket, buffer, ct));
                Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.CloseStatus);
                if (peer == "ack") await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", ct);
                if (peer == "silent")
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    while (node.ActiveConnectionCount != 0) await Task.Delay(20, timeout.Token);
                }
                if (peer == "shutdown")
                {
                    await deadline.CancelAsync();
                    await serving.WaitAsync(TimeSpan.FromSeconds(2));
                }
            }
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (node.ActiveConnectionCount != 0) await Task.Delay(20, cleanup.Token);
        }
        finally
        {
            await deadline.CancelAsync();
            await serving;
            await web.StopAsync();
        }
        Assert.Equal(0, node.ActiveConnectionCount);
    }

    [Fact]
    public async Task MixedMatchSurvivesRegistrationLossAndStreamsOnlyToObservers()
    {
        bool stress = Environment.GetEnvironmentVariable("CNOAWA_LIVE_STRESS") == "1";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(stress ? 55 : 20));
        var ct = deadline.Token;
        using var key = RSA.Create(2048);
        using var tls = Certificate();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var api = builder.Build();
        int registrations = 0;
        JsonElement? syncedRoom = null;
        api.MapPost("/api/nodes/register", () =>
        {
            int id = Interlocked.Increment(ref registrations);
            return Results.Json(new { id, token = $"registration-{id}", jwtPublicKey = key.ExportSubjectPublicKeyInfoPem(),
                jwtIssuer = "test", jwtAudience = "node" });
        });
        api.MapPost("/api/nodes/1/heartbeat", () => Results.NotFound());
        api.MapPost("/api/nodes/2/heartbeat", async (HttpRequest request) =>
        {
            if (request.Headers["X-Node-Token"] != "registration-2") return Results.BadRequest();
            var posted = await request.ReadFromJsonAsync<JsonElement>();
            syncedRoom = posted.GetProperty("rooms")[0];
            return Results.Json(new { forceUpdate = false });
        });
        api.MapGet("/api/nodes/random-levels", (HttpRequest request) =>
            request.Headers["X-Node-Token"] == "registration-2"
                ? Results.Json(new { items = new[] { new { id = 42, levelName = "群星 ⭐" } } })
                : Results.BadRequest());
        await api.StartAsync(ct);

        var drain = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var node = new GameNode(new IPEndPoint(IPAddress.Loopback, 0))
        {
            MaxRooms = 1, ApiUrl = api.Urls.Single(), DrainFile = drain, OnRoomStateChanged = () => Task.CompletedTask
        };
        var serving = node.RunAsync(ct);
        await using var web = WebSocketListener.Create(node, 0, tls);
        try
        {
            var port = await node.ListeningReady.Task.WaitAsync(ct);
            await web.StartAsync(ct);
            var wss = new Uri(web.Urls.Single().Replace("https:", "wss:") + "/ws");
            var registration = new ApiRegistration(node.ApiUrl, "127.0.0.1", port, "test", "", "local", node);
            Assert.True(await registration.RegisterAsync());
            using var creator = await Client.Tcp(port, ct);
            using var guest = await Client.Wss(wss, tls, ct);
            using var viewer = await Client.Wss(wss, tls, ct);
            await creator.Auth(key, 100, 7);
            await guest.Auth(key, 101);
            await viewer.Auth(key, 100, watch: true);
            using var extra = await Client.Tcp(port, ct);
            await extra.Auth(key, 102, 8);

            var create = new CreateRoomMessage { RoomName = "match", MaxPlayers = 2 };
            File.WriteAllText(drain, "");
            await creator.Send(MessageType.CreateMatch, create);
            Assert.Equal(409, (await creator.Expect<ErrorMessage>(MessageType.Error)).Code);
            File.Delete(drain);
            await creator.Send(MessageType.CreateMatch, create);
            Assert.True((await creator.Expect<CreateRoomResultMessage>(MessageType.CreateRoomResult)).Success);
            await extra.Send(MessageType.CreateRoom, create);
            Assert.Equal(409, (await extra.Expect<ErrorMessage>(MessageType.Error)).Code);
            await viewer.Send(MessageType.CreateRoom, create);
            Assert.Equal(403, (await viewer.Expect<ErrorMessage>(MessageType.Error)).Code);
            var join = new JoinRoomMessage { RoomId = 7 };
            await guest.Send(MessageType.JoinMatch, join);
            Assert.True((await guest.Expect<JoinRoomResultMessage>(MessageType.JoinRoomResult)).Success);
            await creator.Raw(MessageType.MatchArchive, [1]);
            foreach (var player in new[] { creator, guest })
                Assert.Equal(new byte[] { 1 }, await player.Expect(MessageType.MatchArchive));
            await viewer.Send(MessageType.WatchRoom, join);
            Assert.Equal(2, (await viewer.Expect<WatchStateMessage>(MessageType.WatchState)).Players.Length);
            var seats = await viewer.Expect<WatchRosterMessage>(MessageType.WatchRoster);
            Assert.Equal(100, seats.UserIds[seats.LocalSeat - 1]);
            await guest.Raw(MessageType.SwitchRole, [(byte)MatchRole.Spectator]);
            Assert.Equal((byte)MatchRole.Spectator, Assert.Single(await guest.Expect(MessageType.RoleResult)));
            Assert.Single((await guest.Expect<WatchStateMessage>(MessageType.WatchState)).Players);
            await viewer.Raw(MessageType.SwitchRole, [(byte)MatchRole.Player]);
            Assert.Equal((byte)MatchRole.AlreadyPlaying, Assert.Single(await viewer.Expect(MessageType.RoleResult)));
            await guest.Raw(MessageType.SwitchRole, [(byte)MatchRole.Player]);
            Assert.Equal((byte)MatchRole.Player, Assert.Single(await guest.Expect(MessageType.RoleResult)));
            Assert.Equal(new byte[] { 1 }, await guest.Expect(MessageType.MatchArchive));
            Assert.Equal(2, (await guest.Expect<RoomSnapshotMessage>(MessageType.RoomSnapshot)).Players!.Length);
            await registration.SendHeartbeatAsync();
            Assert.Equal(2, registrations);
            Assert.Equal(7, syncedRoom!.Value.GetProperty("roomId").GetInt32());
            Assert.True(syncedRoom.Value.GetProperty("isMatch").GetBoolean());

            await creator.Send(MessageType.EnterChartSelect);
            await guest.Expect(MessageType.StateChange);
            foreach (var p in new[] { creator, guest })
                await p.Send(MessageType.ChartVote, new ChartVoteMessage { LevelId = -1 });
            foreach (var p in new[] { creator, guest })
            {
                Assert.Equal(42, (await p.Expect<ChartResultMessage>(MessageType.ChartResult)).LevelId);
                var offer = await p.Expect<SyncOfferMessage>(MessageType.SyncOffer);
                p.Clock.Reset(offer.Round);
                await p.Send(MessageType.ClockProbe, p.Clock.Probe(StartClock.NowMs)!);
                p.Clock.Observe(await p.Expect<ClockProbeMessage>(MessageType.ClockReply), StartClock.NowMs);
                await p.Send(MessageType.DownloadComplete);
            }
            foreach (var p in new[] { creator, guest })
            {
                await p.Expect(MessageType.Countdown);
                await p.Send(MessageType.Ready, new ReadyMessage { IsReady = true });
            }
            foreach (var p in new[] { creator, guest })
            {
                p.Clock.Apply(await p.Expect<StartStatusMessage>(MessageType.StartStatus), StartClock.NowMs);
                await p.Expect(MessageType.GameStart);
                Assert.True(p.Clock.Waiting);
            }
            var ready = new SceneReadyMessage { Round = creator.Clock.Round, Success = true };
            await creator.Send(MessageType.SceneReady, ready);
            foreach (var p in new[] { creator, guest })
            {
                p.Clock.Apply(await p.Expect<StartStatusMessage>(MessageType.StartStatus), StartClock.NowMs);
                Assert.Equal(1, p.Clock.Loaded);
                Assert.True(p.Clock.Waiting);
            }
            double before = StartClock.NowMs;
            await guest.Send(MessageType.SceneReady, ready);
            double? shared = null;
            foreach (var p in new[] { creator, guest })
            {
                var status = await p.Expect<StartStatusMessage>(MessageType.StartStatus);
                p.Clock.Apply(status, StartClock.NowMs);
                Assert.False(p.Clock.Waiting);
                Assert.InRange(status.AudioZeroMs, before + 3000, StartClock.NowMs + 3000);
                shared ??= status.AudioZeroMs;
                Assert.Equal(shared, status.AudioZeroMs);
            }
            var touches = new TouchFrame { Width = 1920, Height = 1080, Count = 1, TimeMs = 1234, Combo = 32 };
            touches.Points[0] = new TouchFrame.Point { Id = 88, X = 40000, Y = 22222 };
            await guest.Raw(MessageType.TouchFrame, touches.Encode());
            Assert.True(TouchFrame.TryDecode(await viewer.Expect(MessageType.TouchFrame), out var received));
            Assert.Equal(2, received!.PlayerId);
            Assert.Equal(1, received.Round);
            Assert.Equal(touches.Points[0], received.Points[0]);
            touches.Count = 0;
            touches.ColorCount = 1;
            touches.Colors = [new ArcColorState { ColorId = 4, TouchId = -1, Flags = ArcColorFlags.Released }];
            await guest.Raw(MessageType.TouchFrame, touches.Encode());
            Assert.True(TouchFrame.TryDecode(await viewer.Expect(MessageType.TouchFrame), out var lifted));
            Assert.Equal(0, lifted!.Count);
            Assert.Equal(touches.Colors[0], Assert.Single(lifted.Colors));
            // 升级到 Gameplay 观战。WSS 选手和 WSS 观众先开播，TCP 观众稍后补到同一帧。
            var selection = new LiveSelectMessage { Round = 1, Primary = 2 };
            await viewer.Send(MessageType.LiveSelect, selection);
            var live = await viewer.Expect<LiveStatusMessage>(MessageType.LiveStatus);
            Assert.Equal(shared, live.AudioZeroMs);
            Assert.True(live.Synchronized);
            await viewer.Send(MessageType.ClockProbe, new ClockProbeMessage { Round = 1, ClientSentMs = 135 });
            var answer = await viewer.Expect<ClockProbeMessage>(MessageType.ClockReply);
            Assert.Equal(135, answer.ClientSentMs);
            Assert.True(answer.HostSentMs >= answer.HostReceivedMs);

            var demand = await guest.Expect<LiveDemandMessage>(MessageType.LiveDemand);
            while (demand.Stream == 0) demand = await guest.Expect<LiveDemandMessage>(MessageType.LiveDemand);
            Assert.Equal(1, demand.Viewers);
            Assert.Equal(0, demand.LegacyViewers);
            var start = new LiveStartMessage
            {
                Round = 1, PlayerId = 2, Stream = demand.Stream, OnlineId = 42,
                BaseBpm = 120, ScrollSpeed = 3.5f, Fov = 10, MusicBytes = 4096,
                ChartHash = new string('A', 64), MusicHash = new string('B', 64)
            };
            await guest.Send(MessageType.LiveStart, start);
            Assert.Equal(start.Stream, (await viewer.Expect<LiveStartMessage>(MessageType.LiveStart)).Stream);
            touches.Round = start.Round;
            touches.PlayerId = 2;
            touches.Logic = new LogicFrame
            {
                FrameIndex = 0, Tilt = .0125f, ChartMs = 1400.25f, JudgementCount = 1,
                Judgements = [new ReplayJudgement { Kind = 2, Multiplicity = 1, HitTimeMs = 1400 }]
            };
            var batch = new byte[LiveBatch.Header + LiveBatch.Size(touches, 1)];
            LiveBatch.WriteHeader(batch, 2, 1, demand.Stream);
            LiveBatch.WriteFrame(batch.AsSpan(LiveBatch.Header), 1400, touches, true, [12L]);
            await guest.Raw(MessageType.LiveFrames, batch);
            Assert.Equal(batch, await viewer.Expect(MessageType.LiveFrames));

            using var lateViewer = await Client.Tcp(port, ct);
            await lateViewer.Auth(key, 109, watch: true);
            await lateViewer.Send(MessageType.WatchRoom, join);
            Assert.Equal(RoomState.Playing, (await lateViewer.Expect<WatchStateMessage>(MessageType.WatchState)).State);
            await lateViewer.Send(MessageType.LiveSelect, selection);
            Assert.Equal(shared, (await lateViewer.Expect<LiveStatusMessage>(MessageType.LiveStatus)).AudioZeroMs);
            Assert.Equal(start.Stream, (await lateViewer.Expect<LiveStartMessage>(MessageType.LiveStart)).Stream);
            Assert.Equal(batch, await lateViewer.Expect(MessageType.LiveFrames));
            // 切断已有 WSS，保留 TCP 订阅。重连先用空选择校验房间，再恢复原视角。
            Assert.NotEqual(Guid.Empty, live.RoomInstance);
            viewer.Dispose();
            using var resumed = await Client.Wss(wss, tls, ct);
            await resumed.Auth(key, 100, watch: true);
            await resumed.Send(MessageType.WatchRoom, join);
            var room = await resumed.Expect<WatchStateMessage>(MessageType.WatchState);
            Assert.Equal(1, room.Round);
            await resumed.Send(MessageType.LiveSelect, new LiveSelectMessage
                { Round = room.Round, RoomInstance = live.RoomInstance });
            var hello = await resumed.Expect<LiveStatusMessage>(MessageType.LiveStatus);
            Assert.Equal(live.RoomInstance, hello.RoomInstance);
            Assert.Equal(shared, hello.AudioZeroMs);
            Assert.False(hello.AllFeeds);
            selection.RoomInstance = hello.RoomInstance;
            selection.RecordAll = true;
            await resumed.Send(MessageType.LiveSelect, selection);
            Assert.False((await resumed.Expect<LiveStatusMessage>(MessageType.LiveStatus)).AllFeeds);
            Assert.Equal(start.Stream, (await resumed.Expect<LiveStartMessage>(MessageType.LiveStart)).Stream);
            Assert.Equal(batch, await resumed.Expect(MessageType.LiveFrames));

            int finalFrame = stress ? await SlowSpectator(key, port, guest, resumed, lateViewer, start, ct) : 1;
            await creator.Send(MessageType.LiveScore, new LiveScoreMessage
                { Round = 1, AudioMs = 1401, Score = 13000, Combo = 17 });
            foreach (var watcher in new[] { resumed, lateViewer })
            {
                var score = await watcher.Expect<LiveScoreMessage>(MessageType.LiveScore);
                Assert.Equal((1, 13000, 17), ((int)score.PlayerId, score.Score, score.Combo));
            }
            await guest.Send(MessageType.LiveEnd, new LiveEndMessage
                { PlayerId = 2, Round = 1, Stream = start.Stream, Complete = true, NextFrame = finalFrame });
            foreach (var watcher in new[] { resumed, lateViewer })
                Assert.True((await watcher.Expect<LiveEndMessage>(MessageType.LiveEnd)).Complete);
            await guest.Send(MessageType.PlayerFinished, new PlayerFinishedMessage { FinalScore = 2000 });
            await creator.Send(MessageType.PlayerFinished, new PlayerFinishedMessage { FinalScore = 15000 });
            foreach (var p in new[] { creator, guest, resumed, lateViewer })
            {
                var results = await p.Expect<ResultsMessage>(p == resumed || p == lateViewer ? MessageType.WatchResults : MessageType.Results);
                Assert.Equal(new[] { 15000, 2000 }, results.Rankings!.Select(r => r.Score));
            }
            await guest.Send(MessageType.LeaveRoom);
            await guest.Expect(MessageType.LeaveRoom);
            await creator.Send(MessageType.LeaveRoom);
            await creator.Expect(MessageType.LeaveRoom);
            Assert.Empty(node.GetRoomInfos());
            Assert.Null(await lateViewer.ReadUntilClosed());
            Assert.Null(await resumed.ReadUntilClosed());
        }
        finally
        {
            File.Delete(drain);
            await deadline.CancelAsync();
            await serving;
            await web.StopAsync();
            await api.StopAsync();
        }
    }

    static X509Certificate2 Certificate()
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
    }

    // CNOAWA_LIVE_STRESS=1 时第三名观众停止读取二十秒。其余两人必须实时收到完全一致的每一帧。
    static async Task<int> SlowSpectator(RSA key, ushort port, Client player, Client watchingWss,
        Client watchingTcp, LiveStartMessage start, CancellationToken ct)
    {
        using var slow = await Client.Tcp(port, ct, 32768);
        await slow.Auth(key, 125, watch: true);
        await slow.Send(MessageType.WatchRoom, new JoinRoomMessage { RoomId = 7 });
        var select = new LiveSelectMessage { Round = 1, Primary = 2 };
        await slow.Send(MessageType.LiveSelect, select);
        await slow.Expect(MessageType.LiveFrames);
        var sample = new TouchFrame
        {
            PlayerId = 2, Round = 1, Width = 1280, Height = 720, Logic = new LogicFrame(),
            ColorCount = 512, Colors = Enumerable.Range(0, 512).Select(i => new ArcColorState { ColorId = i }).ToArray()
        };
        var packet = new byte[LiveBatch.Header + LiveBatch.Size(sample, 0)];
        LiveBatch.WriteHeader(packet, 2, 1, start.Stream);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        int sent = 1;
        while (timer.ElapsedMilliseconds < 20000)
        {
            sample.Logic.FrameIndex = (uint)sent++;
            sample.TimeMs = 1500 + (int)timer.ElapsedMilliseconds;
            sample.Logic.ChartMs = sample.TimeMs;
            LiveBatch.WriteFrame(packet.AsSpan(LiveBatch.Header), sample.TimeMs, sample, false, default);
            await player.Raw(MessageType.LiveFrames, packet);
            Assert.Equal(packet, await watchingWss.Expect(MessageType.LiveFrames));
            Assert.Equal(packet, await watchingTcp.Expect(MessageType.LiveFrames));
            await Task.Delay(14, ct);
        }
        Assert.True(sent > 600);
        // 用一次校时回包划定已排队旧数据的结束位置，然后重取历史及连续窗口。
        await slow.Send(MessageType.ClockProbe, new ClockProbeMessage { Round = 1, ClientSentMs = 12 });
        await slow.Expect(MessageType.ClockReply);
        select.Refresh = 2;
        await slow.Send(MessageType.LiveSelect, select);
        var resumed = await slow.Expect<LiveStartMessage>(MessageType.LiveStart);
        Assert.Equal(start.Stream, resumed.Stream);
        Assert.True(resumed.FirstFrame > 0);
        var cursor = new LiveBatch.Cursor(resumed);
        while (cursor.RemainingHistory != 0)
            Assert.True(cursor.Accept(await slow.Expect(MessageType.LiveHistory), resumed, true));
        while (cursor.NextFrame < sent)
            Assert.True(cursor.Accept(await slow.Expect(MessageType.LiveFrames), resumed, false));
        Assert.Equal(sent, cursor.NextFrame);
        return sent;
    }

    sealed class Client(TcpClient? tcp, ClientWebSocket? ws, CancellationToken ct) : IDisposable
    {
        public StartClock Clock { get; } = new();
        readonly byte[] header = new byte[4];
        readonly byte[] buffer = new byte[FrameCodec.MaxFrameSize + 4];

        public static async Task<Client> Tcp(ushort port, CancellationToken ct, int capacity = 0)
        {
            var socket = new TcpClient { NoDelay = true };
            if (capacity > 0) socket.ReceiveBufferSize = capacity;
            await socket.ConnectAsync(IPAddress.Loopback, port, ct);
            return new Client(socket, null, ct);
        }
        public static async Task<Client> Wss(Uri uri, X509Certificate2 pin, CancellationToken ct)
        {
            var socket = new ClientWebSocket();
            socket.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => pin.Equals(cert);
            await socket.ConnectAsync(uri, ct);
            return new Client(null, socket, ct);
        }
        public async Task Auth(RSA key, int id, int? roomId = null, bool watch = false)
        {
            var claims = new List<Claim> { new("sub", id.ToString()) };
            if (roomId.HasValue) claims.Add(new Claim("roomId", roomId.Value.ToString()));
            var jwt = new JwtSecurityToken("test", "node", claims, expires: DateTime.UtcNow.AddMinutes(1),
                signingCredentials: new SigningCredentials(new RsaSecurityKey(key), SecurityAlgorithms.RsaSha256));
            await Send(watch ? MessageType.WatchAuth : MessageType.Auth, new AuthMessage { Token = new JwtSecurityTokenHandler().WriteToken(jwt) });
            Assert.True((await Expect<AuthResultMessage>(MessageType.AuthResult)).Success);
        }
        public Task Send<T>(MessageType type, T data) => Raw(type, MemoryPackSerializer.Serialize(data));
        public Task Send(MessageType type) => Raw(type, []);
        public async Task Raw(MessageType type, byte[] payload)
        {
            var bytes = FrameCodec.Encode(type, payload);
            if (ws == null) await tcp!.GetStream().WriteAsync(bytes, ct);
            else
            {
                // Include a split length header to exercise reassembly for every message.
                await ws.SendAsync(bytes.AsMemory(0, 2), WebSocketMessageType.Binary, false, ct);
                await ws.SendAsync(bytes.AsMemory(2), WebSocketMessageType.Binary, true, ct);
            }
        }
        Task<(MessageType type, byte[] payload)?> Next() => ws == null
            ? FrameCodec.ReadFrameAsync(tcp!.GetStream(), header, buffer, ct)
            : FrameCodec.ReadWebSocketAsync(ws, buffer, ct);
        public async Task<byte[]> Expect(MessageType type)
        {
            async Task<(MessageType type, byte[] payload)?> WaitForPacket()
            {
                try { return await Next().WaitAsync(TimeSpan.FromSeconds(5), ct); }
                catch (TimeoutException) { throw new TimeoutException($"Expected {type} over {(ws == null ? "TCP" : "WSS")}"); }
            }
            while (await WaitForPacket() is { } item)
            {
                if (item.type == type) return item.payload;
                Assert.NotEqual(MessageType.Error, item.type);
                Assert.NotEqual(MessageType.TouchFrame, item.type);
            }
            throw new EndOfStreamException($"Expected {type}");
        }
        public async Task<T> Expect<T>(MessageType type) => MemoryPackSerializer.Deserialize<T>(await Expect(type))!;
        public async Task<MessageType?> ReadUntilClosed()
        {
            try { while (await Next() is { } item) if (item.type != MessageType.WatchState) return item.type; }
            catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely) { }
            return null;
        }
        public void Dispose() { tcp?.Dispose(); ws?.Dispose(); }
    }
}
