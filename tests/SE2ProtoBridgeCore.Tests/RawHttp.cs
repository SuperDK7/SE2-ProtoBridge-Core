namespace SE2ProtoBridgeCore.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SE2ProtoBridgeCore;

/// <summary>
/// Shared raw-socket helpers so wire-protocol tests can send byte-exact (and deliberately malformed) HTTP.
/// </summary>
internal static class RawHttp
{
    public const string Token = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";

    public static Task<BridgeHttpResponse> Ok(BridgeHttpRequest request, CancellationToken ct) =>
        Task.FromResult(request.Path switch
        {
            "/echo" => BridgeHttpResponse.Json(200, "OK", new { echoed = request.Body }),
            _ => BridgeHttpResponse.Json(200, "OK", new { status = "ok", q = request.QueryString }),
        });

    public static BridgeLoopbackServer StartServer(
        Func<BridgeHttpRequest, CancellationToken, Task<BridgeHttpResponse>>? handler = null,
        int maxBodyBytes = 4096,
        bool allowUnauthenticated = false,
        int maxConcurrentClients = 16,
        int requestTimeoutSeconds = 30)
    {
        var server = new BridgeLoopbackServer(
            handler ?? Ok,
            port: 0,
            bearerToken: allowUnauthenticated ? null : Token,
            allowUnauthenticated: allowUnauthenticated,
            maxBodyBytes: maxBodyBytes,
            maxConcurrentClients: maxConcurrentClients,
            requestTimeoutSeconds: requestTimeoutSeconds);
        server.Start();
        return server;
    }

    /// <summary>Builds a request with the mandatory Host and Authorization headers unless overridden.</summary>
    public static string Build(
        int port,
        string requestLine,
        IEnumerable<string>? headers = null,
        string body = "",
        bool defaultHost = true,
        bool defaultAuth = true)
    {
        var sb = new StringBuilder();
        sb.Append(requestLine).Append("\r\n");
        if (defaultHost)
        {
            sb.Append("Host: 127.0.0.1:").Append(port).Append("\r\n");
        }

        if (defaultAuth)
        {
            sb.Append("Authorization: Bearer ").Append(Token).Append("\r\n");
        }

        if (headers is not null)
        {
            foreach (var h in headers)
            {
                sb.Append(h).Append("\r\n");
            }
        }

        sb.Append("\r\n").Append(body);
        return sb.ToString();
    }

    public static Task<string> SendAsync(int port, string raw, bool shutdownSend = false) =>
        SendPiecesAsync(port, [raw], 0, shutdownSend);

    public static async Task<string> SendPiecesAsync(int port, IReadOnlyList<string> pieces, int delayMs, bool shutdownSend = false)
    {
        using var client = new TcpClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.ConnectAsync("127.0.0.1", port, cts.Token);
        await using var stream = client.GetStream();

        for (var i = 0; i < pieces.Count; i++)
        {
            var bytes = Encoding.UTF8.GetBytes(pieces[i]);
            await stream.WriteAsync(bytes, cts.Token);
            await stream.FlushAsync(cts.Token);
            if (delayMs > 0 && i < pieces.Count - 1)
            {
                await Task.Delay(delayMs, cts.Token);
            }
        }

        if (shutdownSend)
        {
            client.Client.Shutdown(SocketShutdown.Send);
        }

        using var ms = new MemoryStream();
        var buf = new byte[4096];
        while (true)
        {
            int n;
            try
            {
                n = await stream.ReadAsync(buf, cts.Token);
            }
            catch (IOException)
            {
                break;
            }

            if (n <= 0)
            {
                break;
            }

            ms.Write(buf, 0, n);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static string BodyOf(string response)
    {
        var idx = response.LastIndexOf("\r\n\r\n", StringComparison.Ordinal);
        return idx < 0 ? string.Empty : response[(idx + 4)..];
    }
}
