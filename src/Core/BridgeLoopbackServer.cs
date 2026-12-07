namespace SE2ProtoBridgeCore;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static SE2ProtoBridgeCore.BridgeHttpWireProtocol;

internal sealed record BridgeHttpRequest(
    string Method,
    string RawPath,
    string Path,
    string QueryString,
    IReadOnlyDictionary<string, string> Headers,
    string Body);

internal sealed record BridgeHttpResponse(
    int StatusCode,
    string ReasonPhrase,
    string JsonBody,
    string? ExtraHeaders = null)
{
    private static readonly JsonSerializerOptions DefaultJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static BridgeHttpResponse OkJson(string jsonBody) => new(200, "OK", jsonBody);

    public static BridgeHttpResponse Json(int statusCode, string reasonPhrase, object payload, JsonSerializerOptions? options = null) =>
        new(statusCode, reasonPhrase, JsonSerializer.Serialize(payload, options ?? DefaultJsonOptions));

    public static BridgeHttpResponse NotFound(string message = "Endpoint not found.") =>
        Json(404, "Not Found", new { ok = false, error = message });

    public static BridgeHttpResponse BadRequest(string message) =>
        Json(400, "Bad Request", new { ok = false, error = message });

    /// <summary>
    /// The canonical answer when the game thread / SE2 runtime is not available yet:
    /// <c>503</c> with <c>Retry-After: 1</c>. Never fall back to touching the engine off the game thread.
    /// </summary>
    public static BridgeHttpResponse ServiceUnavailable(string message) =>
        new(
            503,
            "Service Unavailable",
            JsonSerializer.Serialize(new { ok = false, error = message }, DefaultJsonOptions),
            "Retry-After: 1\r\n");
}

/// <summary>
/// Reusable loopback-only (<c>127.0.0.1</c>) raw-socket HTTP/1.1 bridge server.
/// Enforces fail-closed Bearer authentication (constant-time SHA-256) unless explicitly opted out,
/// rejects non-loopback <c>Host</c> and browser <c>Origin</c> headers (<c>403</c>), enforces
/// <c>application/json</c> on <c>POST</c>/<c>PUT</c>/<c>PATCH</c> (<c>415</c>), handles fixed and chunked bodies safely,
/// honors <c>Expect: 100-continue</c>, bounds concurrent clients (<c>503</c> when full), and stops non-blockingly.
/// </summary>
internal sealed class BridgeLoopbackServer : IDisposable
{
    private const int LingerMaxBytes = 64 * 1024;
    private const int LingerMilliseconds = 250;
    private const int MaxConcurrentBusyRejections = 32;

    private static readonly JsonSerializerOptions ErrorJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly byte[] BusyResponseBytes = BuildBusyResponse();

    private readonly Func<BridgeHttpRequest, CancellationToken, Task<BridgeHttpResponse>> _routeHandler;
    private readonly byte[]? _expectedTokenHash;
    private readonly bool _allowUnauthenticated;
    private readonly int _requestedPort;
    private readonly int _maxBodyBytes;
    private readonly int _requestTimeoutSeconds;
    private readonly IBridgeLogger _logger;
    private readonly Lock _lifecycleLock = new();
    private readonly SemaphoreSlim _clientSlots;
    private readonly SemaphoreSlim _busyRejectSlots = new(MaxConcurrentBusyRejections, MaxConcurrentBusyRejections);
    private readonly ConcurrentDictionary<long, Task> _activeClients = new();
    private long _nextClientId;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private int _boundPort;
    private int _disposed;

    public BridgeLoopbackServer(
        Func<BridgeHttpRequest, CancellationToken, Task<BridgeHttpResponse>> routeHandler,
        int port,
        string? bearerToken,
        bool allowUnauthenticated = false,
        int maxBodyBytes = 4 * 1024 * 1024,
        int maxConcurrentClients = 16,
        int requestTimeoutSeconds = 30,
        IBridgeLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(routeHandler);
        if (port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be 0 (ephemeral) or 1..65535.");
        }

        var trimmed = string.IsNullOrWhiteSpace(bearerToken) ? null : bearerToken.Trim();
        if (trimmed is null && !allowUnauthenticated)
        {
            throw new ArgumentException(
                "A non-empty Bearer token is required unless allowUnauthenticated is explicitly enabled.",
                nameof(bearerToken));
        }

        _routeHandler = routeHandler;
        _requestedPort = port;
        _boundPort = port;
        _allowUnauthenticated = allowUnauthenticated;
        _expectedTokenHash = trimmed is null ? null : SHA256.HashData(Utf8NoBom.GetBytes(trimmed));
        _maxBodyBytes = Math.Clamp(maxBodyBytes, BridgeCoreOptions.MinBodyBytes, BridgeCoreOptions.MaxBodyBytesUpperBound);
        _requestTimeoutSeconds = Math.Clamp(requestTimeoutSeconds, 1, BridgeCoreOptions.MaxRequestTimeoutSeconds);
        _logger = logger ?? StaticBridgeLoggerAdapter.Instance;
        var slots = Math.Clamp(maxConcurrentClients, 1, BridgeCoreOptions.MaxConcurrentClientsUpperBound);
        _clientSlots = new SemaphoreSlim(slots, slots);
    }

    public int BoundPort => Volatile.Read(ref _boundPort);

    /// <summary>Number of client connections currently being served (diagnostics and tests).</summary>
    internal int ActiveClientCount => _activeClients.Count;

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0 || _listener is not null)
            {
                return;
            }

            var cts = new CancellationTokenSource();
            var listener = new TcpListener(IPAddress.Loopback, _requestedPort);
            try
            {
                listener.Start();
            }
            catch (Exception ex)
            {
                _logger.Error("BridgeServer", $"Failed to bind loopback listener on 127.0.0.1:{_requestedPort}.", ex);
                try { listener.Stop(); } catch { }
                cts.Dispose();
                throw;
            }

            if (listener.LocalEndpoint is IPEndPoint boundEndpoint)
            {
                Volatile.Write(ref _boundPort, boundEndpoint.Port);
            }

            _cts = cts;
            _listener = listener;
            _acceptTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token), CancellationToken.None);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        TcpListener? listener;
        Task? acceptTask;

        lock (_lifecycleLock)
        {
            cts = _cts;
            listener = _listener;
            acceptTask = _acceptTask;
            _cts = null;
            _listener = null;
            _acceptTask = null;
        }

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }

        var inFlight = new List<Task>();
        if (acceptTask is not null)
        {
            inFlight.Add(acceptTask);
        }

        foreach (var kv in _activeClients)
        {
            inFlight.Add(kv.Value);
        }

        if (cts is not null)
        {
            if (inFlight.Count == 0)
            {
                try { cts.Dispose(); } catch { }
            }
            else
            {
                // Never block the game's shutdown thread: dispose the CTS only after handlers drained.
                _ = Task.WhenAll(inFlight).ContinueWith(
                    _ =>
                    {
                        try { cts.Dispose(); } catch { }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        var consecutiveErrors = 0;
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                consecutiveErrors = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                consecutiveErrors++;
                if (consecutiveErrors == 1 || consecutiveErrors % 100 == 0)
                {
                    _logger.Warn(
                        "BridgeServer",
                        $"AcceptTcpClientAsync failed while bridge listener was active (consecutive failures: {consecutiveErrors}).",
                        ex);
                }

                try
                {
                    // Exponential backoff (50 ms .. 1 s) so a persistent socket fault cannot spin a core inside SE2.
                    var delay = Math.Min(1000, 50 * (1 << Math.Min(consecutiveErrors - 1, 5)));
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                continue;
            }

            if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                try { client.Dispose(); } catch { }
                break;
            }

            if (!_clientSlots.Wait(0, CancellationToken.None))
            {
                RejectBusy(client);
                continue;
            }

            // Register BEFORE the work can start so the completion path can never race ahead of registration.
            var clientId = Interlocked.Increment(ref _nextClientId);
            var registration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeClients[clientId] = registration.Task;

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleClientAsync(client, ct).ConfigureAwait(false);
                }
                finally
                {
                    _activeClients.TryRemove(clientId, out _);
                    try { _clientSlots.Release(); } catch { }
                    registration.TrySetResult();
                }
            }, CancellationToken.None);
        }
    }

    /// <summary>Answers <c>503 + Retry-After</c> on a best-effort basis and closes; never blocks the accept loop.</summary>
    private void RejectBusy(TcpClient client)
    {
        if (!_busyRejectSlots.Wait(0, CancellationToken.None))
        {
            try { client.Dispose(); } catch { }
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var stream = client.GetStream();
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(LingerMilliseconds * 2));
                await stream.WriteAsync(BusyResponseBytes, cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(cts.Token).ConfigureAwait(false);
                await LingerAsync(client, stream, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best effort only.
            }
            finally
            {
                try { client.Dispose(); } catch { }
                try { _busyRejectSlots.Release(); } catch { }
            }
        }, CancellationToken.None);
    }

    private static byte[] BuildBusyResponse()
    {
        const string body = "{\"ok\":false,\"error\":\"Bridge is busy; retry shortly.\"}";
        var text =
            "HTTP/1.1 503 Service Unavailable\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {Encoding.ASCII.GetByteCount(body)}\r\n" +
            "Retry-After: 1\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Connection: close\r\n\r\n" +
            body;
        return Encoding.ASCII.GetBytes(text);
    }

    /// <summary>
    /// Lingering close (RFC 9112 \u00a79.6): half-close our side, then briefly drain unread request bytes so the
    /// peer receives our response instead of a connection reset.
    /// </summary>
    private static async Task LingerAsync(TcpClient client, NetworkStream stream, CancellationToken serverCt)
    {
        try
        {
            // Note: TcpClient.GetStream() throws after Shutdown(), so the stream is passed in.
            client.Client.Shutdown(SocketShutdown.Send);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
            cts.CancelAfter(LingerMilliseconds);
            var buffer = new byte[4096];
            var total = 0;
            while (total < LingerMaxBytes)
            {
                var n = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                if (n <= 0)
                {
                    break;
                }

                total += n;
            }
        }
        catch
        {
            // Closing is best effort.
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverCt)
    {
        using (client)
        {
            try
            {
                if (client.Client.RemoteEndPoint is IPEndPoint ep && !IPAddress.IsLoopback(ep.Address))
                {
                    return;
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(_requestTimeoutSeconds));
                var ct = timeoutCts.Token;

                await using var stream = client.GetStream();
                try
                {
                    await ServeAsync(stream, ct).ConfigureAwait(false);
                }
                finally
                {
                    await LingerAsync(client, stream, serverCt).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                // Peer reset/aborted the connection; routine on loopback, not worth a log line.
            }
            catch (Exception ex)
            {
                _logger.Warn("BridgeServer", "Client connection handler terminated unexpectedly.", ex);
            }
        }
    }

    private async Task ServeAsync(NetworkStream stream, CancellationToken ct)
    {
        var headerResult = await ReadHeadersAsync(stream, ct).ConfigureAwait(false);
        if (headerResult.IsCleanEof)
        {
            return; // connect-and-close probe: nothing to answer, nothing to log.
        }

        if (headerResult.ErrorCode != 0)
        {
            await WriteJsonAsync(
                stream,
                headerResult.ErrorCode,
                headerResult.ErrorReason,
                JsonSerializer.Serialize(new { ok = false, error = headerResult.ErrorMessage }, ErrorJsonOptions),
                ct).ConfigureAwait(false);
            return;
        }

        var reqHead = headerResult.Headers!;
        var validation = BridgeHttpRequestValidator.Validate(
            reqHead,
            BoundPort,
            _allowUnauthenticated,
            _expectedTokenHash,
            _maxBodyBytes);
        if (!validation.IsValid)
        {
            await WriteJsonAsync(
                stream,
                validation.ErrorCode,
                validation.ErrorReason,
                JsonSerializer.Serialize(new { ok = false, error = validation.ErrorMessage }, ErrorJsonOptions),
                ct,
                validation.ExtraHeaders).ConfigureAwait(false);
            return;
        }

        if (validation.ExpectsContinue)
        {
            var cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            await stream.WriteAsync(cont, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        var bodyResult = validation.IsChunked
            ? await ReadChunkedBodyAsync(stream, reqHead.BufferedBodyPrefix, _maxBodyBytes, ct).ConfigureAwait(false)
            : await ReadFixedBodyAsync(stream, reqHead.BufferedBodyPrefix, validation.ContentLength, _maxBodyBytes, ct).ConfigureAwait(false);
        if (bodyResult.ErrorCode != 0)
        {
            await WriteJsonAsync(
                stream,
                bodyResult.ErrorCode,
                bodyResult.ErrorReason,
                JsonSerializer.Serialize(new { ok = false, error = bodyResult.ErrorMessage }, ErrorJsonOptions),
                ct).ConfigureAwait(false);
            return;
        }

        var qIdx = reqHead.Path.IndexOf('?', StringComparison.Ordinal);
        var cleanPath = qIdx >= 0 ? reqHead.Path[..qIdx] : reqHead.Path;
        var queryString = qIdx >= 0 ? reqHead.Path[(qIdx + 1)..] : string.Empty;

        var request = new BridgeHttpRequest(
            Method: reqHead.Method.ToUpperInvariant(),
            RawPath: reqHead.Path,
            Path: cleanPath,
            QueryString: queryString,
            Headers: reqHead.Headers,
            Body: bodyResult.Body ?? string.Empty);

        BridgeHttpResponse response;
        try
        {
            response = await _routeHandler(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error("BridgeServer", $"Unhandled error dispatching {request.Method} {request.Path}.", ex);
            response = BridgeHttpResponse.Json(500, "Internal Server Error", new { ok = false, error = "Internal bridge error." });
        }

        if (!IsValidStatusAndReason(response.StatusCode, response.ReasonPhrase) ||
            !TryNormalizeExtraHeaders(response.ExtraHeaders, out var extra))
        {
            _logger.Error(
                "BridgeServer",
                $"Route handler for {request.Method} {request.Path} returned invalid HTTP response metadata; answering 500.");
            response = BridgeHttpResponse.Json(500, "Internal Server Error", new { ok = false, error = "Internal bridge error." });
            extra = string.Empty;
        }

        await WriteJsonAsync(
            stream,
            response.StatusCode,
            response.ReasonPhrase,
            response.JsonBody,
            ct,
            extra).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Stop();
        // _clientSlots / _busyRejectSlots stay undisposed until in-flight tasks drain; GC reclaims them.
    }
}
