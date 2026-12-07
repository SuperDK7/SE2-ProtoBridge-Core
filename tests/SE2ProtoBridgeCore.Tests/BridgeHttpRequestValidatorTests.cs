namespace SE2ProtoBridgeCore.Tests;

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using SE2ProtoBridgeCore;

public sealed class BridgeHttpRequestValidatorTests
{
    private const int Port = 58421;
    private const string Token = "test-token-value";
    private static readonly byte[] ExpectedTokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(Token));

    private static ParsedRequestHeaders MakeRequest(
        string method = "GET",
        string path = "/health",
        Dictionary<string, string>? headers = null)
    {
        var h = headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = $"127.0.0.1:{Port}",
            ["authorization"] = $"Bearer {Token}",
        };
        return new ParsedRequestHeaders(method, path, h, []);
    }

    [Fact]
    public void Validate_AcceptsValidAuthenticatedGetAndPost()
    {
        var getResult = BridgeHttpRequestValidator.Validate(
            MakeRequest(),
            Port,
            allowUnauthenticated: false,
            ExpectedTokenHash,
            maxBodyBytes: 4096);
        Assert.True(getResult.IsValid);
        Assert.False(getResult.IsChunked);
        Assert.Equal(0, getResult.ContentLength);
        Assert.False(getResult.ExpectsContinue);

        var postHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = $"localhost:{Port}",
            ["authorization"] = $"Bearer {Token}",
            ["content-type"] = "application/json; charset=utf-8",
            ["content-length"] = "12",
            ["expect"] = "100-continue",
        };
        var postResult = BridgeHttpRequestValidator.Validate(
            MakeRequest("POST", "/echo", postHeaders),
            Port,
            allowUnauthenticated: false,
            ExpectedTokenHash,
            maxBodyBytes: 4096);
        Assert.True(postResult.IsValid);
        Assert.False(postResult.IsChunked);
        Assert.Equal(12, postResult.ContentLength);
        Assert.True(postResult.ExpectsContinue);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("evil.example:58421")]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.1:59999")]
    public void Validate_RejectsInvalidOrMissingHost_With403(string? host)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["authorization"] = $"Bearer {Token}",
        };
        if (host is not null)
        {
            headers["host"] = host;
        }

        var result = BridgeHttpRequestValidator.Validate(
            MakeRequest(headers: headers),
            Port,
            allowUnauthenticated: false,
            ExpectedTokenHash,
            maxBodyBytes: 4096);
        Assert.False(result.IsValid);
        Assert.Equal(403, result.ErrorCode);
    }

    [Fact]
    public void Validate_RejectsBrowserOrigin_With403()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = $"127.0.0.1:{Port}",
            ["origin"] = $"http://127.0.0.1:{Port}",
            ["authorization"] = $"Bearer {Token}",
        };

        var result = BridgeHttpRequestValidator.Validate(
            MakeRequest(headers: headers),
            Port,
            allowUnauthenticated: false,
            ExpectedTokenHash,
            maxBodyBytes: 4096);
        Assert.False(result.IsValid);
        Assert.Equal(403, result.ErrorCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Bearer wrong")]
    [InlineData("Basic abc")]
    public void Validate_RejectsMissingOrWrongBearer_With401AndAuthenticateHeader(string? auth)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = $"127.0.0.1:{Port}",
        };
        if (auth is not null)
        {
            headers["authorization"] = auth;
        }

        var result = BridgeHttpRequestValidator.Validate(
            MakeRequest(headers: headers),
            Port,
            allowUnauthenticated: false,
            ExpectedTokenHash,
            maxBodyBytes: 4096);
        Assert.False(result.IsValid);
        Assert.Equal(401, result.ErrorCode);
        Assert.Equal("WWW-Authenticate: Bearer\r\n", result.ExtraHeaders);
    }

    [Fact]
    public void Validate_EnforcesContentTypeFramingBoundsAndExpect()
    {
        var badMedia = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = $"127.0.0.1:{Port}",
            ["content-type"] = "text/plain",
        };
        Assert.Equal(415, BridgeHttpRequestValidator.Validate(MakeRequest("POST", "/x", badMedia), Port, true, null, 4096).ErrorCode);

        var conflict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = $"127.0.0.1:{Port}",
            ["content-type"] = "application/json",
            ["transfer-encoding"] = "chunked",
            ["content-length"] = "2",
        };
        Assert.Equal(400, BridgeHttpRequestValidator.Validate(MakeRequest("POST", "/x", conflict), Port, true, null, 4096).ErrorCode);

        var badTe = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = $"127.0.0.1:{Port}",
            ["content-type"] = "application/json",
            ["transfer-encoding"] = "gzip",
        };
        Assert.Equal(501, BridgeHttpRequestValidator.Validate(MakeRequest("POST", "/x", badTe), Port, true, null, 4096).ErrorCode);

        var tooBig = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = $"127.0.0.1:{Port}",
            ["content-type"] = "application/json",
            ["content-length"] = "4097",
        };
        Assert.Equal(413, BridgeHttpRequestValidator.Validate(MakeRequest("POST", "/x", tooBig), Port, true, null, 4096).ErrorCode);

        var badExpect = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = $"127.0.0.1:{Port}",
            ["content-type"] = "application/json",
            ["expect"] = "other",
        };
        Assert.Equal(417, BridgeHttpRequestValidator.Validate(MakeRequest("POST", "/x", badExpect), Port, true, null, 4096).ErrorCode);
    }
}
