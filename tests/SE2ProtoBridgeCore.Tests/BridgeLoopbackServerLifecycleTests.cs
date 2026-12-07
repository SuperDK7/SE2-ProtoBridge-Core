namespace SE2ProtoBridgeCore.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using SE2ProtoBridgeCore;

/// <summary>Server lifecycle: client tracking, stop/drain, restart, capacity, idle probes.</summary>
[Collection(LoggerTestGroup.Name)]
public sealed class BridgeLoopbackServerLifecycleTests
{
    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(20);
        }

        return condition();
    }

    [Fact]
    public async Task ActiveClientCount_ReturnsToZero_AfterBurstOfFastRequests()
    {
        using var server = RawHttp.StartServer(maxConcurrentClients: 16);
        using var gate = new SemaphoreSlim(8);

        var tasks = Enumerable.Range(0, 300).Select(async _ =>
        {
            await gate.WaitAsync();
            try
            {
                await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1"));
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);
        Assert.True(await WaitUntilAsync(() => server.ActiveClientCount == 0), $"Leaked tracked clients: {server.ActiveClientCount}");
    }

    [Fact]
    public async Task Stop_DuringInFlightRequests_DrainsTrackingAndNeverThrows()
    {
        var server = RawHttp.StartServer();
        var port = server.BoundPort;

        // Open connections that send a partial request and then stall.
        var stalled = new List<TcpClient>();
        for (var i = 0; i < 5; i++)
        {
            var c = new TcpClient();
            await c.ConnectAsync("127.0.0.1", port);
            var bytes = System.Text.Encoding.ASCII.GetBytes("GET /health HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\n");
            await c.GetStream().WriteAsync(bytes);
            stalled.Add(c);
        }

        Assert.True(await WaitUntilAsync(() => server.ActiveClientCount > 0));

        var ex = Record.Exception(() =>
        {
            server.Stop();
            server.Stop();
            server.Dispose();
        });
        Assert.Null(ex);

        Assert.True(await WaitUntilAsync(() => server.ActiveClientCount == 0), $"Clients not drained: {server.ActiveClientCount}");
        foreach (var c in stalled)
        {
            c.Dispose();
        }
    }

    [Fact]
    public async Task Server_CanBeStoppedAndStartedAgain()
    {
        using var server = RawHttp.StartServer();
        var first = server.BoundPort;
        Assert.StartsWith("HTTP/1.1 200", await RawHttp.SendAsync(first, RawHttp.Build(first, "GET /health HTTP/1.1")), StringComparison.Ordinal);

        server.Stop();
        server.Start();
        var second = server.BoundPort;
        Assert.True(second > 0);
        Assert.StartsWith("HTTP/1.1 200", await RawHttp.SendAsync(second, RawHttp.Build(second, "GET /health HTTP/1.1")), StringComparison.Ordinal);
    }

    [Fact]
    public void Start_AfterDispose_IsNoOp()
    {
        var server = RawHttp.StartServer();
        server.Dispose();
        var ex = Record.Exception(() => server.Start());
        Assert.Null(ex);
    }

    [Fact]
    public async Task Answers503WhenAllClientSlotsAreBusy()
    {
        using var server = RawHttp.StartServer(maxConcurrentClients: 1);

        // Hold the only slot with an idle connection.
        using var idle = new TcpClient();
        await idle.ConnectAsync("127.0.0.1", server.BoundPort);
        Assert.True(await WaitUntilAsync(() => server.ActiveClientCount == 1));

        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1"));
        Assert.StartsWith("HTTP/1.1 503 Service Unavailable", r, StringComparison.Ordinal);
        Assert.Contains("Retry-After: 1", r, StringComparison.Ordinal);
        Assert.DoesNotContain(RawHttp.Token, r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ErrorResponsesReachClientEvenWhenClientKeepsSendingBody()
    {
        using var server = RawHttp.StartServer();
        // Unauthenticated POST declaring a body, then writing lots of it: the 401 must still be readable.
        var head = RawHttp.Build(server.BoundPort, "POST /echo HTTP/1.1", ["Content-Type: application/json", "Content-Length: 40000"], defaultAuth: false);
        var pieces = new List<string> { head };
        pieces.Add(new string('a', 30000));
        var r = await RawHttp.SendPiecesAsync(server.BoundPort, pieces, 0);
        Assert.StartsWith("HTTP/1.1 401", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdleConnectAndClose_DoesNotLogWarningsOrErrors()
    {
        var dir = Path.Combine(Path.GetTempPath(), "SE2PB_srv_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var previous = BridgeDiagnosticsLogger.CurrentLogPath;
        var logPath = Path.Combine(dir, "idle.log");
        try
        {
            BridgeDiagnosticsLogger.ConfigurePath(logPath);
            using var server = RawHttp.StartServer();
            for (var i = 0; i < 5; i++)
            {
                using var c = new TcpClient();
                await c.ConnectAsync("127.0.0.1", server.BoundPort);
            }

            Assert.True(await WaitUntilAsync(() => server.ActiveClientCount == 0));
            await Task.Delay(100);

            var content = File.Exists(logPath) ? File.ReadAllText(logPath) : string.Empty;
            Assert.DoesNotContain("closed with error", content, StringComparison.Ordinal);
            Assert.DoesNotContain("Unexpected EOF", content, StringComparison.Ordinal);
        }
        finally
        {
            BridgeDiagnosticsLogger.ConfigurePath(previous);
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
