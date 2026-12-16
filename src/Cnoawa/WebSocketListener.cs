using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace Cnoawa;

internal static class WebSocketListener
{
    // 生产由同机 nginx 终结 TLS，WebSocket 回源只监听回环。集成测试用临时证书验证端到端 WSS。
    internal static WebApplication Create(GameNode node, int port, X509Certificate2? certificate = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port, listen =>
        {
            listen.Protocols = HttpProtocols.Http1;
            if (certificate != null) listen.UseHttps(certificate);
        }));
        var web = builder.Build();
        web.UseWebSockets();
        web.MapGet("/ws", async (HttpContext context) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await node.RunWebSocketAsync(socket, context.RequestAborted);
        });
        return web;
    }
}
