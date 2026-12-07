namespace SE2ProtoBridgeCore.Tests;

using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SE2ProtoBridgeCore;

public sealed class BridgeLoopbackServerTests
{
    private const string TestToken = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";

    [Fact]
    public void Constructor_RejectsNullTokenUnlessUnauthenticatedExplicitlyEnabled()
    {
        Assert.Throws<ArgumentException>(() =>
            new BridgeLoopbackServer((_, _) => Task.FromResult(BridgeHttpResponse.NotFound()), port: 0, bearerToken: null, allowUnauthenticated: false));
    }

    [Fact]
    public async Task Server_EnforcesAuth_Host_Origin_ContentType_Chunked_AndRouting()
    {
        using var server = new BridgeLoopbackServer(
            routeHandler: (req, _) =>
            {
                if (req.Method == "GET" && req.Path == "/health")
                {
                    return Task.FromResult(BridgeHttpResponse.Json(200, "OK", new { status = "ok", q = req.QueryString }));
                }

                if (req.Method == "POST" && req.Path == "/echo")
                {
                    return Task.FromResult(BridgeHttpResponse.Json(200, "OK", new { echoed = req.Body }));
                }

                return Task.FromResult(BridgeHttpResponse.NotFound());
            },
            port: 0,
            bearerToken: TestToken,
            allowUnauthenticated: false,
            maxBodyBytes: 4096);

        server.Start();
        var port = server.BoundPort;
        Assert.True(port > 0);

        // 1. Missing Authorization -> 401 + WWW-Authenticate: Bearer
        var r401 = await SendRawHttpAsync(port, $"GET /health HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 401 Unauthorized", r401, StringComparison.Ordinal);
        Assert.Contains("WWW-Authenticate: Bearer", r401, StringComparison.Ordinal);

        // 2. Wrong Bearer token -> 401
        var rWrong = await SendRawHttpAsync(port, $"GET /health HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer WRONG\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 401 Unauthorized", rWrong, StringComparison.Ordinal);

        // 3. Browser Origin header -> 403 Forbidden (anti-CSRF)
        var rOrigin = await SendRawHttpAsync(port, $"GET /health HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nOrigin: http://evil.example\r\nAuthorization: Bearer {TestToken}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 403 Forbidden", rOrigin, StringComparison.Ordinal);

        // 4. Non-loopback Host header -> 403 Forbidden
        var rHost = await SendRawHttpAsync(port, $"GET /health HTTP/1.1\r\nHost: evil.example:{port}\r\nAuthorization: Bearer {TestToken}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 403 Forbidden", rHost, StringComparison.Ordinal);

        // 5. Duplicate security header -> 400 Bad Request
        var rDup = await SendRawHttpAsync(port, $"GET /health HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {TestToken}\r\nAuthorization: Bearer {TestToken}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400 Bad Request", rDup, StringComparison.Ordinal);

        // 6. Valid authenticated GET /health -> 200 OK
        var rOk = await SendRawHttpAsync(port, $"GET /health?verbose=1 HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {TestToken}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 OK", rOk, StringComparison.Ordinal);
        Assert.Contains("\"status\":\"ok\"", rOk, StringComparison.Ordinal);
        Assert.Contains("\"q\":\"verbose=1\"", rOk, StringComparison.Ordinal);

        // 7. POST without application/json -> 415 Unsupported Media Type
        var r415 = await SendRawHttpAsync(port, $"POST /echo HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {TestToken}\r\nContent-Type: text/plain\r\nContent-Length: 2\r\n\r\nhi");
        Assert.StartsWith("HTTP/1.1 415 Unsupported Media Type", r415, StringComparison.Ordinal);

        // 8. Conflicting Transfer-Encoding + Content-Length -> 400 Bad Request
        var rConflict = await SendRawHttpAsync(port, $"POST /echo HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {TestToken}\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\nContent-Length: 2\r\n\r\n{{}}");
        Assert.StartsWith("HTTP/1.1 400 Bad Request", rConflict, StringComparison.Ordinal);

        // 9. Oversized Content-Length -> 413 Payload Too Large
        var r413 = await SendRawHttpAsync(port, $"POST /echo HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {TestToken}\r\nContent-Type: application/json\r\nContent-Length: 99999\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 413 Payload Too Large", r413, StringComparison.Ordinal);

        // 10. Chunked POST body -> 200 OK
        var chunkedReq =
            $"POST /echo HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {TestToken}\r\nContent-Type: application/json; charset=utf-8\r\nTransfer-Encoding: chunked\r\n\r\n" +
            "7\r\n{\"a\":1,\r\n6\r\n\"b\":2}\r\n0\r\n\r\n";
        var rChunked = await SendRawHttpAsync(port, chunkedReq);
        Assert.StartsWith("HTTP/1.1 200 OK", rChunked, StringComparison.Ordinal);
        var bodyStart = rChunked.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(bodyStart > 0);
        using var chunkedDoc = System.Text.Json.JsonDocument.Parse(rChunked[(bodyStart + 4)..]);
        Assert.Equal("{\"a\":1,\"b\":2}", chunkedDoc.RootElement.GetProperty("echoed").GetString());

        // 11. Unknown Expect header -> 417 Expectation Failed
        var r417 = await SendRawHttpAsync(port, $"POST /echo HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAuthorization: Bearer {TestToken}\r\nContent-Type: application/json\r\nExpect: something-weird\r\nContent-Length: 2\r\n\r\n{{}}");
        Assert.StartsWith("HTTP/1.1 417 Expectation Failed", r417, StringComparison.Ordinal);

        server.Stop();
    }

    private static async Task<string> SendRawHttpAsync(int port, string rawRequest)
    {
        using var client = new TcpClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.ConnectAsync("127.0.0.1", port, cts.Token);
        await using var stream = client.GetStream();
        var reqBytes = Encoding.UTF8.GetBytes(rawRequest);
        await stream.WriteAsync(reqBytes, cts.Token);
        await stream.FlushAsync(cts.Token);

        using var ms = new MemoryStream();
        var buf = new byte[4096];
        while (true)
        {
            var n = await stream.ReadAsync(buf, cts.Token);
            if (n <= 0)
            {
                break;
            }

            ms.Write(buf, 0, n);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
