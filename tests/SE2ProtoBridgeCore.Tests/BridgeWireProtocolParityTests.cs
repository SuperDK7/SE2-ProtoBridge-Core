namespace SE2ProtoBridgeCore.Tests;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using SE2ProtoBridgeCore;

/// <summary>
/// Wire-protocol strictness and security regression tests for the loopback HTTP/1.1 server.
/// </summary>
public sealed class BridgeWireProtocolParityTests
{
    private const string Json = "Content-Type: application/json";

    // ---------------------------------------------------------------- request line

    [Theory]
    [InlineData("HTTP/2.0")]
    [InlineData("HTTP/1.9")]
    [InlineData("HTTP/1.")]
    [InlineData("HTTP/1.10")]
    [InlineData("http/1.1")]
    public async Task RejectsUnsupportedHttpVersion(string version)
    {
        using var server = RawHttp.StartServer();
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, $"GET /health {version}"));
        Assert.StartsWith("HTTP/1.1 400 Bad Request", r, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("HTTP/1.0")]
    [InlineData("HTTP/1.1")]
    public async Task AcceptsHttp10And11(string version)
    {
        using var server = RawHttp.StartServer();
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, $"GET /health {version}"));
        Assert.StartsWith("HTTP/1.1 200 OK", r, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET /health")]
    [InlineData("GET  /health HTTP/1.1")]
    [InlineData("GET /health HTTP/1.1 extra")]
    public async Task RejectsMalformedRequestLine(string line)
    {
        using var server = RawHttp.StartServer();
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, line));
        Assert.StartsWith("HTTP/1.1 400 Bad Request", r, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- header syntax

    [Theory]
    [InlineData(" folded: x")]
    [InlineData("\tfolded: x")]
    public async Task RejectsObsoleteHeaderFolding(string headerLine)
    {
        using var server = RawHttp.StartServer();
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1", [headerLine]));
        Assert.StartsWith("HTTP/1.1 400 Bad Request", r, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("X-Custom : value")]
    [InlineData("X-Custom\t: value")]
    public async Task RejectsWhitespaceBeforeHeaderColon(string headerLine)
    {
        using var server = RawHttp.StartServer();
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1", [headerLine]));
        Assert.StartsWith("HTTP/1.1 400 Bad Request", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsWhitespaceBeforeColonOnSecurityHeaders()
    {
        using var server = RawHttp.StartServer();
        var raw = $"GET /health HTTP/1.1\r\nHost : 127.0.0.1:{server.BoundPort}\r\nAuthorization: Bearer {RawHttp.Token}\r\n\r\n";
        var r = await RawHttp.SendAsync(server.BoundPort, raw);
        Assert.StartsWith("HTTP/1.1 400 Bad Request", r, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Bad(Name): x")]
    [InlineData("Bad Name: x")]
    [InlineData("X-A: 1\nX-B: 2")]
    [InlineData("X-A: va\rlue")]
    public async Task RejectsInvalidHeaderNamesAndBareCrLf(string headerLine)
    {
        using var server = RawHttp.StartServer();
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1", [headerLine]));
        Assert.StartsWith("HTTP/1.1 400 Bad Request", r, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Origin")]
    [InlineData("Authorization")]
    [InlineData("Content-Length")]
    [InlineData("Transfer-Encoding")]
    [InlineData("Content-Type")]
    public async Task RejectsDuplicateSingleValueSecurityHeaders(string name)
    {
        using var server = RawHttp.StartServer();
        var raw = RawHttp.Build(server.BoundPort, "POST /echo HTTP/1.1", [$"{name}: a", $"{name}: b", Json], "{}");
        var r = await RawHttp.SendAsync(server.BoundPort, raw);
        Assert.StartsWith("HTTP/1.1 400 Bad Request", r, StringComparison.Ordinal);
    }

    /// <summary>
    /// Duplicate <c>Host</c> is verified at the parser level (MemoryStream), not over TCP: on the original development
    /// machine a local network filter silently strips the second <c>Host:</c> line from loopback traffic
    /// (pure-socket probe: 36 bytes sent, 27 received), so a TCP-level test cannot observe the server's behaviour there.
    /// </summary>
    [Fact]
    public async Task ParserRejectsDuplicateHostHeader()
    {
        var raw = "GET /health HTTP/1.1\r\nHost: 127.0.0.1:1\r\nHost: 127.0.0.1:2\r\n\r\n";
        using var stream = new System.IO.MemoryStream(System.Text.Encoding.ASCII.GetBytes(raw));
        var result = await BridgeHttpWireProtocol.ReadHeadersAsync(stream, System.Threading.CancellationToken.None);
        Assert.Equal(400, result.ErrorCode);
        Assert.Contains("Duplicate 'Host'", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET /x HTTP/1.1\r\nHost: a\r\n\r\n", 0)]
    [InlineData("GET /x HTTP/1.1\r\nHost : a\r\n\r\n", 400)]
    [InlineData("GET /x HTTP/1.1\r\n folded\r\n\r\n", 400)]
    [InlineData("GET /x HTTP/2.0\r\nHost: a\r\n\r\n", 400)]
    [InlineData("GET /x HTTP/1.1\r\nHost: a\r\nX-A: 1\nX-B: 2\r\n\r\n", 400)]
    public async Task ParserEnforcesStrictSyntax(string raw, int expectedError)
    {
        using var stream = new System.IO.MemoryStream(System.Text.Encoding.ASCII.GetBytes(raw));
        var result = await BridgeHttpWireProtocol.ReadHeadersAsync(stream, System.Threading.CancellationToken.None);
        Assert.Equal(expectedError, result.ErrorCode);
    }

    [Fact]
    public async Task ParserReportsCleanEofOnlyForZeroBytes()
    {
        using var empty = new System.IO.MemoryStream();
        var clean = await BridgeHttpWireProtocol.ReadHeadersAsync(empty, System.Threading.CancellationToken.None);
        Assert.True(clean.IsCleanEof);
        Assert.Equal(0, clean.ErrorCode);

        using var partial = new System.IO.MemoryStream(System.Text.Encoding.ASCII.GetBytes("GET / HT"));
        var truncated = await BridgeHttpWireProtocol.ReadHeadersAsync(partial, System.Threading.CancellationToken.None);
        Assert.False(truncated.IsCleanEof);
        Assert.Equal(400, truncated.ErrorCode);
    }

    [Fact]
    public async Task ToleratesDuplicateNonSecurityHeaders()
    {
        using var server = RawHttp.StartServer();
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1", ["Accept: a", "Accept: b"]));
        Assert.StartsWith("HTTP/1.1 200 OK", r, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- media type

    [Theory]
    [InlineData("application/json", "200")]
    [InlineData("application/json; charset=utf-8", "200")]
    [InlineData("APPLICATION/JSON", "200")]
    [InlineData("application/problem+json", "415")]
    [InlineData("text/json", "415")]
    [InlineData("text/plain+json", "415")]
    [InlineData("+json", "415")]
    [InlineData("text/plain", "415")]
    public async Task EnforcesExactJsonMediaTypeOnBodies(string contentType, string expectedStatus)
    {
        using var server = RawHttp.StartServer();
        foreach (var method in new[] { "POST", "PUT", "PATCH" })
        {
            var raw = RawHttp.Build(server.BoundPort, $"{method} /echo HTTP/1.1", [$"Content-Type: {contentType}", "Content-Length: 2"], "{}");
            var r = await RawHttp.SendAsync(server.BoundPort, raw);
            Assert.StartsWith($"HTTP/1.1 {expectedStatus}", r, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RequiresContentTypeOnBodilessPost()
    {
        using var server = RawHttp.StartServer();
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "POST /echo HTTP/1.1"));
        Assert.StartsWith("HTTP/1.1 415", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DoesNotRequireContentTypeOnGetOrDelete()
    {
        using var server = RawHttp.StartServer();
        foreach (var method in new[] { "GET", "DELETE" })
        {
            var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, $"{method} /health HTTP/1.1"));
            Assert.StartsWith("HTTP/1.1 200 OK", r, StringComparison.Ordinal);
        }
    }

    // ---------------------------------------------------------------- Host

    [Theory]
    [InlineData("127.0.0.1:{port}", "200")]
    [InlineData("localhost:{port}", "200")]
    [InlineData("LOCALHOST:{port}", "200")]
    [InlineData("[::1]:{port}", "200")]
    [InlineData("127.0.0.1", "403")]
    [InlineData("localhost", "403")]
    [InlineData("127.0.0.1:1", "403")]
    [InlineData("user@127.0.0.1:{port}", "403")]
    [InlineData("127.0.0.1:{port}/x", "403")]
    [InlineData("127.0.0.1:{port}?x=1", "403")]
    [InlineData("evil.example:{port}", "403")]
    [InlineData("127.0.0.1.evil.example:{port}", "403")]
    public async Task EnforcesPortStrictLoopbackHost(string hostTemplate, string expectedStatus)
    {
        using var server = RawHttp.StartServer();
        var host = hostTemplate.Replace("{port}", server.BoundPort.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        var raw = RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1", [$"Host: {host}"], defaultHost: false);
        var r = await RawHttp.SendAsync(server.BoundPort, raw);
        Assert.StartsWith($"HTTP/1.1 {expectedStatus}", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsMissingHost()
    {
        using var server = RawHttp.StartServer();
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.0", defaultHost: false));
        Assert.StartsWith("HTTP/1.1 403 Forbidden", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsAnyOriginHeaderEvenWhenAuthenticated()
    {
        using var server = RawHttp.StartServer();
        foreach (var origin in new[] { "http://evil.example", "null", "http://127.0.0.1:" + server.BoundPort })
        {
            var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1", [$"Origin: {origin}"]));
            Assert.StartsWith("HTTP/1.1 403 Forbidden", r, StringComparison.Ordinal);
        }
    }

    // ---------------------------------------------------------------- auth ordering and modes

    [Fact]
    public async Task AuthenticatesBeforeReadingBody()
    {
        using var server = RawHttp.StartServer();
        // Declares a huge body but is unauthenticated: must be answered 401 without waiting for the body.
        var raw = RawHttp.Build(server.BoundPort, "POST /echo HTTP/1.1", [Json, "Content-Length: 4000"], defaultAuth: false);
        var r = await RawHttp.SendAsync(server.BoundPort, raw);
        Assert.StartsWith("HTTP/1.1 401 Unauthorized", r, StringComparison.Ordinal);
        Assert.Contains("WWW-Authenticate: Bearer", r, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Bearer")]
    [InlineData("Bearer ")]
    [InlineData("Basic abc")]
    [InlineData("bearer WRONG")]
    public async Task RejectsMalformedOrWrongAuthorization(string value)
    {
        using var server = RawHttp.StartServer();
        var raw = RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1", [$"Authorization: {value}"], defaultAuth: false);
        var r = await RawHttp.SendAsync(server.BoundPort, raw);
        Assert.StartsWith("HTTP/1.1 401 Unauthorized", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AcceptsLowerCaseBearerScheme()
    {
        using var server = RawHttp.StartServer();
        var raw = RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1", [$"authorization: bearer {RawHttp.Token}"], defaultAuth: false);
        var r = await RawHttp.SendAsync(server.BoundPort, raw);
        Assert.StartsWith("HTTP/1.1 200 OK", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnauthenticatedModeStillEnforcesHostAndOrigin()
    {
        using var server = RawHttp.StartServer(allowUnauthenticated: true);
        var ok = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1", defaultAuth: false));
        Assert.StartsWith("HTTP/1.1 200 OK", ok, StringComparison.Ordinal);

        var badOrigin = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1", ["Origin: http://evil.example"], defaultAuth: false));
        Assert.StartsWith("HTTP/1.1 403", badOrigin, StringComparison.Ordinal);

        var badHost = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1", ["Host: evil.example:1"], defaultAuth: false, defaultHost: false));
        Assert.StartsWith("HTTP/1.1 403", badHost, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- bodies

    [Fact]
    public async Task RejectsConflictingTransferEncodingAndContentLength()
    {
        using var server = RawHttp.StartServer();
        var raw = RawHttp.Build(server.BoundPort, "POST /echo HTTP/1.1", [Json, "Transfer-Encoding: chunked", "Content-Length: 2"], "{}");
        Assert.StartsWith("HTTP/1.1 400", await RawHttp.SendAsync(server.BoundPort, raw), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("identity")]
    [InlineData("chunked, gzip")]
    public async Task RejectsUnsupportedTransferEncoding(string te)
    {
        using var server = RawHttp.StartServer();
        var raw = RawHttp.Build(server.BoundPort, "POST /echo HTTP/1.1", [Json, $"Transfer-Encoding: {te}"], "0\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 501", await RawHttp.SendAsync(server.BoundPort, raw), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("+5")]
    [InlineData("0x10")]
    public async Task RejectsInvalidContentLength(string value)
    {
        using var server = RawHttp.StartServer();
        var raw = RawHttp.Build(server.BoundPort, "POST /echo HTTP/1.1", [Json, $"Content-Length: {value}"], "{}");
        Assert.StartsWith("HTTP/1.1 400", await RawHttp.SendAsync(server.BoundPort, raw), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsOversizedFixedBodyBeforeReadingIt()
    {
        using var server = RawHttp.StartServer(maxBodyBytes: 2048);
        var raw = RawHttp.Build(server.BoundPort, "POST /echo HTTP/1.1", [Json, "Content-Length: 99999"]);
        Assert.StartsWith("HTTP/1.1 413", await RawHttp.SendAsync(server.BoundPort, raw), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TruncatedFixedBodyIsBadRequest()
    {
        using var server = RawHttp.StartServer();
        var raw = RawHttp.Build(server.BoundPort, "POST /echo HTTP/1.1", [Json, "Content-Length: 50"], "{\"a\":1}");
        var r = await RawHttp.SendAsync(server.BoundPort, raw, shutdownSend: true);
        Assert.StartsWith("HTTP/1.1 400", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadsFixedBodySplitAcrossPackets()
    {
        using var server = RawHttp.StartServer();
        var head = RawHttp.Build(server.BoundPort, "POST /echo HTTP/1.1", [Json, "Content-Length: 13"]);
        var r = await RawHttp.SendPiecesAsync(server.BoundPort, [head + "{\"hel", "lo\":", "\"w\"}"], 40);
        Assert.StartsWith("HTTP/1.1 200 OK", r, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(RawHttp.BodyOf(r));
        Assert.Equal("{\"hello\":\"w\"}", doc.RootElement.GetProperty("echoed").GetString());
    }

    [Fact]
    public async Task Honors100ContinueThenResponds()
    {
        using var server = RawHttp.StartServer();
        var raw = RawHttp.Build(server.BoundPort, "POST /echo HTTP/1.1", [Json, "Expect: 100-continue", "Content-Length: 2"], "{}");
        var r = await RawHttp.SendAsync(server.BoundPort, raw);
        Assert.StartsWith("HTTP/1.1 100 Continue", r, StringComparison.Ordinal);
        Assert.Contains("HTTP/1.1 200 OK", r, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("something-weird")]
    [InlineData("100-Continue, extra")]
    public async Task RejectsUnknownExpectation(string expect)
    {
        using var server = RawHttp.StartServer();
        var raw = RawHttp.Build(server.BoundPort, "POST /echo HTTP/1.1", [Json, $"Expect: {expect}", "Content-Length: 2"], "{}");
        Assert.StartsWith("HTTP/1.1 417", await RawHttp.SendAsync(server.BoundPort, raw), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OversizedHeaderBlockIsRejectedWith431()
    {
        using var server = RawHttp.StartServer();
        var big = new string('a', 17 * 1024);
        var raw = RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1", [$"X-Big: {big}"]);
        Assert.StartsWith("HTTP/1.1 431", await RawHttp.SendAsync(server.BoundPort, raw), StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- chunked corpus

    private static string ChunkedRequest(int port, string chunkedBody) =>
        RawHttp.Build(port, "POST /echo HTTP/1.1", [Json, "Transfer-Encoding: chunked"], chunkedBody);

    public static IEnumerable<object[]> ChunkedOkCases() =>
    [
        ["7\r\n{\"a\":1,\r\n6\r\n\"b\":2}\r\n0\r\n\r\n", "{\"a\":1,\"b\":2}"],
        ["7;ext=1\r\n{\"a\":1,\r\n6;foo\r\n\"b\":2}\r\n0\r\n\r\n", "{\"a\":1,\"b\":2}"],
        ["7\r\n{\"a\":1,\r\n6\r\n\"b\":2}\r\n0\r\nX-Trailer: a\r\nY-Trailer: b\r\n\r\n", "{\"a\":1,\"b\":2}"],
        ["0\r\n\r\n", ""],
        ["1\r\n{\r\n1\r\n}\r\n0\r\n\r\n", "{}"],
        ["00000002\r\n{}\r\n0\r\n\r\n", "{}"],
        ["2\r\n{}\r\n0000\r\n\r\n", "{}"],
        ["A\r\n0123456789\r\na\r\nabcdefghij\r\n0\r\n\r\n", "0123456789abcdefghij"],
    ];

    [Theory]
    [MemberData(nameof(ChunkedOkCases))]
    public async Task DecodesChunkedBodies(string chunkedBody, string expected)
    {
        using var server = RawHttp.StartServer();
        var r = await RawHttp.SendAsync(server.BoundPort, ChunkedRequest(server.BoundPort, chunkedBody));
        Assert.StartsWith("HTTP/1.1 200 OK", r, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(RawHttp.BodyOf(r));
        Assert.Equal(expected, doc.RootElement.GetProperty("echoed").GetString());
    }

    [Fact]
    public async Task DecodesChunkedBodySplitAtEveryAwkwardBoundary()
    {
        using var server = RawHttp.StartServer();
        var head = RawHttp.Build(server.BoundPort, "POST /echo HTTP/1.1", [Json, "Transfer-Encoding: chunked"]);
        string[] pieces =
        [
            head + "7\r",
            "\n{\"a\"",
            ":1,\r\n6",
            "\r\n\"b\":2}\r",
            "\n0\r",
            "\n\r",
            "\n",
        ];
        var r = await RawHttp.SendPiecesAsync(server.BoundPort, pieces, 40);
        Assert.StartsWith("HTTP/1.1 200 OK", r, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(RawHttp.BodyOf(r));
        Assert.Equal("{\"a\":1,\"b\":2}", doc.RootElement.GetProperty("echoed").GetString());
    }

    [Fact]
    public async Task DecodesChunkedBodyDeliveredOneByteAtATime()
    {
        using var server = RawHttp.StartServer();
        var body = "5\r\nhello\r\n0\r\n\r\n";
        var head = RawHttp.Build(server.BoundPort, "POST /echo HTTP/1.1", [Json, "Transfer-Encoding: chunked"]);
        var pieces = new List<string> { head };
        foreach (var ch in body)
        {
            pieces.Add(ch.ToString());
        }

        var r = await RawHttp.SendPiecesAsync(server.BoundPort, pieces, 2);
        Assert.StartsWith("HTTP/1.1 200 OK", r, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(RawHttp.BodyOf(r));
        Assert.Equal("hello", doc.RootElement.GetProperty("echoed").GetString());
    }

    public static IEnumerable<object[]> ChunkedBadCases() =>
    [
        ["ZZ\r\nab\r\n0\r\n\r\n", "400"],
        ["FFFFFFFF\r\nab\r\n0\r\n\r\n", "400"],
        ["80000000\r\nab\r\n0\r\n\r\n", "400"],
        ["-1\r\nab\r\n0\r\n\r\n", "400"],
        ["\r\nab\r\n0\r\n\r\n", "400"],
        ["2\r\nhiXX0\r\n\r\n", "400"],
        ["2\nhi\r\n0\r\n\r\n", "400"],
        ["2\r\nhi\n0\r\n\r\n", "400"],
        ["7FFFFFFF\r\nab", "413"],
        ["1001\r\n", "413"],
    ];

    [Theory]
    [MemberData(nameof(ChunkedBadCases))]
    public async Task RejectsMalformedOrOversizedChunkedBodies(string chunkedBody, string expectedStatus)
    {
        using var server = RawHttp.StartServer(maxBodyBytes: 4096);
        // maxBodyBytes clamps to >= 1024; 0x1001 = 4097 > 4096.
        var r = await RawHttp.SendAsync(server.BoundPort, ChunkedRequest(server.BoundPort, chunkedBody), shutdownSend: true);
        Assert.StartsWith($"HTTP/1.1 {expectedStatus}", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsChunkSizeLineLongerThanLimit()
    {
        using var server = RawHttp.StartServer();
        var longExt = new string('x', 400);
        var r = await RawHttp.SendAsync(server.BoundPort, ChunkedRequest(server.BoundPort, $"2;{longExt}\r\nhi\r\n0\r\n\r\n"), shutdownSend: true);
        Assert.StartsWith("HTTP/1.1 400", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsOversizedChunkTrailers()
    {
        using var server = RawHttp.StartServer();
        var line = "X-T: " + new string('a', 990) + "\r\n";
        var trailers = string.Concat(System.Linq.Enumerable.Repeat(line, 10));
        var r = await RawHttp.SendAsync(server.BoundPort, ChunkedRequest(server.BoundPort, "0\r\n" + trailers + "\r\n"), shutdownSend: true);
        Assert.StartsWith("HTTP/1.1 431", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TruncatedChunkedBodyIsBadRequest()
    {
        using var server = RawHttp.StartServer();
        var r = await RawHttp.SendAsync(server.BoundPort, ChunkedRequest(server.BoundPort, "5\r\nab"), shutdownSend: true);
        Assert.StartsWith("HTTP/1.1 400", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChunkedBodiesAreCappedByTotalSizeAcrossChunks()
    {
        using var server = RawHttp.StartServer(maxBodyBytes: 1024);
        var chunk = "400\r\n" + new string('a', 0x400) + "\r\n";
        var r = await RawHttp.SendAsync(server.BoundPort, ChunkedRequest(server.BoundPort, chunk + chunk + "0\r\n\r\n"), shutdownSend: true);
        Assert.StartsWith("HTTP/1.1 413", r, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- handler errors, extra headers, methods

    [Fact]
    public async Task HandlerExceptionBecomes500WithoutLeakingDetails()
    {
        using var server = RawHttp.StartServer((_, _) => throw new InvalidOperationException("secret detail"));
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1"));
        Assert.StartsWith("HTTP/1.1 500 Internal Server Error", r, StringComparison.Ordinal);
        Assert.DoesNotContain("secret detail", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AsyncHandlerExceptionBecomes500()
    {
        using var server = RawHttp.StartServer(async (_, _) =>
        {
            await Task.Yield();
            throw new InvalidOperationException("boom");
        });
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1"));
        Assert.StartsWith("HTTP/1.1 500", r, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("X-Test: 1", "X-Test: 1\r\nConnection: close")]
    [InlineData("Retry-After: 1\r\n", "Retry-After: 1\r\nConnection: close")]
    [InlineData("X-A: 1\r\nX-B: 2", "X-A: 1\r\nX-B: 2\r\nConnection: close")]
    public async Task NormalizesWellFormedExtraHeaders(string extra, string expectedFragment)
    {
        using var server = RawHttp.StartServer((_, _) => Task.FromResult(new BridgeHttpResponse(200, "OK", "{}", extra)));
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1"));
        Assert.StartsWith("HTTP/1.1 200 OK", r, StringComparison.Ordinal);
        Assert.Contains(expectedFragment, r, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Content-Length: 5\r\n")]
    [InlineData("Transfer-Encoding: chunked\r\n")]
    [InlineData("Connection: keep-alive\r\n")]
    [InlineData("X-Test: a\nb")]
    [InlineData("X-Test: a\r\nSet-Cookie")]
    [InlineData("Bad Name: x\r\n")]
    [InlineData("X-Test: a\r\n\r\n<html>")]
    public async Task RejectsMalformedOrFramingExtraHeadersWith500(string extra)
    {
        using var server = RawHttp.StartServer((_, _) => Task.FromResult(new BridgeHttpResponse(200, "OK", "{\"x\":1}", extra)));
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1"));
        Assert.StartsWith("HTTP/1.1 500", r, StringComparison.Ordinal);
        Assert.DoesNotContain("<html>", r, StringComparison.Ordinal);
        Assert.DoesNotContain("Set-Cookie", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConnectAndCloseWithoutBytesDoesNotDestabiliseServer()
    {
        using var server = RawHttp.StartServer();
        for (var i = 0; i < 5; i++)
        {
            using var c = new System.Net.Sockets.TcpClient();
            await c.ConnectAsync("127.0.0.1", server.BoundPort);
        }

        await Task.Delay(100);
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1"));
        Assert.StartsWith("HTTP/1.1 200 OK", r, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QueryStringIsSplitFromPath()
    {
        using var server = RawHttp.StartServer();
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health?a=1&b=2 HTTP/1.1"));
        using var doc = JsonDocument.Parse(RawHttp.BodyOf(r));
        Assert.Equal("a=1&b=2", doc.RootElement.GetProperty("q").GetString());
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("a", false)]
    [InlineData("a=1", false)]
    [InlineData("a=1&flag", true)]
    [InlineData("flag", true)]
    [InlineData("flag=true", true)]
    [InlineData("flag=TRUE", true)]
    [InlineData("flag=1", true)]
    [InlineData("flag=0", false)]
    [InlineData("FLAG=1", true)]
    public void TryParseQueryBoolParsesFlags(string query, bool expected) =>
        Assert.Equal(expected, BridgeHttpWireProtocol.TryParseQueryBool(query, "flag"));

    public static IEnumerable<object[]> InvalidResponseMetadataCases() =>
    [
        [200, "Bad\r\nHeader: x"],
        [200, "Bad\u007f"],
        [200, "Bad\u00e9"],
        [99, "OK"],
        [600, "OK"],
    ];

    [Theory]
    [MemberData(nameof(InvalidResponseMetadataCases))]
    public async Task RejectsInvalidResponseStatusOrReasonWith500InsteadOfDroppingSocket(int statusCode, string reasonPhrase)
    {
        using var server = RawHttp.StartServer((_, _) => Task.FromResult(new BridgeHttpResponse(statusCode, reasonPhrase, "{\"ok\":true}")));
        var r = await RawHttp.SendAsync(server.BoundPort, RawHttp.Build(server.BoundPort, "GET /health HTTP/1.1"));
        Assert.StartsWith("HTTP/1.1 500 Internal Server Error", r, StringComparison.Ordinal);
        Assert.DoesNotContain("Bad", r, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(InvalidResponseMetadataCases))]
    public async Task WriteJsonAsync_ThrowsArgumentException_OnInvalidStatusOrReasonPhrase(int statusCode, string reasonPhrase)
    {
        Assert.False(BridgeHttpWireProtocol.IsValidStatusAndReason(statusCode, reasonPhrase));
        using var ms = new System.IO.MemoryStream();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            BridgeHttpWireProtocol.WriteJsonAsync(ms, statusCode, reasonPhrase, "{}", System.Threading.CancellationToken.None));
    }

    [Fact]
    public async Task ReadHeadersAsync_ReadsHeadersSplitAcrossManySmallChunksNearLimit()
    {
        var padValue = new string('x', 200);
        var sb = new System.Text.StringBuilder("GET /health HTTP/1.1\r\nHost: 127.0.0.1:1\r\n");
        for (var i = 0; i < 65; i++)
        {
            sb.Append("X-Pad-").Append(i).Append(": ").Append(padValue).Append("\r\n");
        }

        sb.Append("\r\n");
        var bytes = System.Text.Encoding.ASCII.GetBytes(sb.ToString());
        Assert.True(bytes.Length is > 13000 and < BridgeHttpWireProtocol.MaxHeaderBytes);

        using var stream = new ChunkedReadMemoryStream(bytes, maxReadChunk: 7);
        var result = await BridgeHttpWireProtocol.ReadHeadersAsync(stream, System.Threading.CancellationToken.None);
        Assert.Equal(0, result.ErrorCode);
        Assert.NotNull(result.Headers);
        Assert.Equal("GET", result.Headers!.Method);
        Assert.Equal("/health", result.Headers.Path);
        Assert.Equal(padValue, result.Headers.Headers["X-Pad-64"]);
    }

    private sealed class ChunkedReadMemoryStream(byte[] data, int maxReadChunk) : System.IO.MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) =>
            base.Read(buffer, offset, Math.Min(count, maxReadChunk));

        public override System.Threading.Tasks.ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            System.Threading.CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, maxReadChunk)], cancellationToken);
    }
}
