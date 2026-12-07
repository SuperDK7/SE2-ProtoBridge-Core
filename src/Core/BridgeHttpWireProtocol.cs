namespace SE2ProtoBridgeCore;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal sealed record ParsedRequestHeaders(
    string Method,
    string Path,
    Dictionary<string, string> Headers,
    byte[] BufferedBodyPrefix);

internal sealed record HeaderReadResult(
    ParsedRequestHeaders? Headers,
    int ErrorCode,
    string ErrorReason,
    string ErrorMessage)
{
    /// <summary>True when the peer connected and closed without sending a single byte (health probe / port scan).</summary>
    public bool IsCleanEof { get; init; }

    public static HeaderReadResult CleanEofResult { get; } = new(null, 0, string.Empty, string.Empty) { IsCleanEof = true };

    public static HeaderReadResult Success(ParsedRequestHeaders headers) => new(headers, 0, string.Empty, string.Empty);
    public static HeaderReadResult Fail(int code, string reason, string message) => new(null, code, reason, message);
}

internal sealed record BodyReadResult(
    string? Body,
    int ErrorCode,
    string ErrorReason,
    string ErrorMessage)
{
    public static BodyReadResult Success(string body) => new(body, 0, string.Empty, string.Empty);
    public static BodyReadResult Fail(int code, string reason, string message) => new(null, code, reason, message);
}

/// <summary>
/// Wire-level HTTP/1.1 framing, single-value security header enforcement, loopback Host checks,
/// constant-time SHA-256 Bearer validation, fixed &amp; chunked body decoding, and atomic file helpers.
/// </summary>
internal static class BridgeHttpWireProtocol
{
    public const int MaxHeaderBytes = 16 * 1024;
    public const int MaxTrailerBytes = 8 * 1024;
    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> SingleValueSecurityHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "host",
        "origin",
        "authorization",
        "content-length",
        "transfer-encoding",
        "content-type"
    };

    public static void WriteBytesAtomic(string targetPath, byte[] bytes) =>
        BridgeFileHelpers.WriteBytesAtomic(targetPath, bytes);

    public static async Task<HeaderReadResult> ReadHeadersAsync(Stream stream, CancellationToken ct)
    {
        var buf = new byte[4096];
        using var ms = new MemoryStream(1024);
        var headerEnd = -1;

        while (ms.Length < MaxHeaderBytes)
        {
            var remaining = (int)Math.Min(buf.Length, MaxHeaderBytes - ms.Length);
            var n = await stream.ReadAsync(buf.AsMemory(0, remaining), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                return ms.Length == 0
                    ? HeaderReadResult.CleanEofResult
                    : HeaderReadResult.Fail(400, "Bad Request", "Unexpected EOF while reading HTTP headers.");
            }

            var scanFrom = Math.Max(0, (int)ms.Length - 3);
            ms.Write(buf, 0, n);
            var arr = ms.GetBuffer();
            var len = (int)ms.Length;
            for (var i = scanFrom; i <= len - 4; i++)
            {
                if (arr[i] == '\r' && arr[i + 1] == '\n' && arr[i + 2] == '\r' && arr[i + 3] == '\n')
                {
                    headerEnd = i;
                    break;
                }
            }

            if (headerEnd >= 0)
            {
                break;
            }
        }

        if (headerEnd < 0)
        {
            return HeaderReadResult.Fail(431, "Request Header Fields Too Large", "HTTP headers exceed 16 KB limit.");
        }

        var raw = ms.GetBuffer();
        var total = (int)ms.Length;
        var headerText = Encoding.ASCII.GetString(raw, 0, headerEnd);
        var lines = headerText.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 ||
            first[0].Length == 0 ||
            first[1].Length == 0 ||
            !IsHeaderToken(first[0]) ||
            HasControlCharacters(first[1], allowTab: false) ||
            !(first[2].Equals("HTTP/1.1", StringComparison.Ordinal) || first[2].Equals("HTTP/1.0", StringComparison.Ordinal)))
        {
            return HeaderReadResult.Fail(400, "Bad Request", "Malformed HTTP request line.");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];

            // Obsolete line folding (RFC 9112 §5.2) and empty lines inside the header block are rejected.
            if (line.Length == 0 || line[0] == ' ' || line[0] == '\t')
            {
                return HeaderReadResult.Fail(400, "Bad Request", "Malformed HTTP header folding.");
            }

            // Bare CR / LF and other control characters inside a line (smuggling vector).
            if (HasControlCharacters(line, allowTab: true))
            {
                return HeaderReadResult.Fail(400, "Bad Request", "Control characters in HTTP header are disallowed.");
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                return HeaderReadResult.Fail(400, "Bad Request", "Malformed HTTP header syntax.");
            }

            var name = line[..colon];
            if (name.AsSpan().IndexOfAny(' ', '\t') >= 0)
            {
                return HeaderReadResult.Fail(400, "Bad Request", "Whitespace before HTTP header colon is disallowed.");
            }

            if (!IsHeaderToken(name))
            {
                return HeaderReadResult.Fail(400, "Bad Request", "Invalid HTTP header name.");
            }

            var val = line[(colon + 1)..].Trim(' ', '\t');
            if (headers.TryGetValue(name, out var existingValue))
            {
                if (SingleValueSecurityHeaders.Contains(name))
                {
                    return HeaderReadResult.Fail(400, "Bad Request", $"Duplicate '{name}' header rejected.");
                }

                headers[name] = existingValue + ", " + val;
            }
            else
            {
                headers[name] = val;
            }
        }

        var bodyStart = headerEnd + 4;
        var prefixLen = Math.Max(0, total - bodyStart);
        var prefix = new byte[prefixLen];
        if (prefixLen > 0)
        {
            Buffer.BlockCopy(raw, bodyStart, prefix, 0, prefixLen);
        }

        return HeaderReadResult.Success(new ParsedRequestHeaders(first[0], first[1], headers, prefix));
    }

    public static async Task<BodyReadResult> ReadFixedBodyAsync(
        Stream stream,
        byte[] bufferedPrefix,
        int contentLength,
        int maxBodyBytes,
        CancellationToken ct)
    {
        if (contentLength < 0)
        {
            return BodyReadResult.Fail(400, "Bad Request", "Invalid Content-Length header.");
        }

        if (contentLength == 0)
        {
            return BodyReadResult.Success(string.Empty);
        }

        if (contentLength > maxBodyBytes)
        {
            return BodyReadResult.Fail(413, "Payload Too Large", $"Request payload exceeds {maxBodyBytes:N0} byte limit.");
        }

        var bodyBytes = new byte[contentLength];
        var copied = Math.Min(bufferedPrefix.Length, contentLength);
        if (copied > 0)
        {
            Buffer.BlockCopy(bufferedPrefix, 0, bodyBytes, 0, copied);
        }

        while (copied < contentLength)
        {
            var n = await stream.ReadAsync(bodyBytes.AsMemory(copied, contentLength - copied), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                return BodyReadResult.Fail(400, "Bad Request", "Unexpected EOF while reading request body.");
            }

            copied += n;
        }

        return BodyReadResult.Success(Encoding.UTF8.GetString(bodyBytes));
    }

    public static async Task<BodyReadResult> ReadChunkedBodyAsync(
        Stream stream,
        byte[] bufferedPrefix,
        int maxBodyBytes,
        CancellationToken ct)
    {
        var reader = new BufferedSocketReader(stream, bufferedPrefix);
        using var output = new MemoryStream(1024);

        while (true)
        {
            var sizeLine = await reader.ReadCrlfLineAsync(256, ct).ConfigureAwait(false);
            if (sizeLine is null)
            {
                return BodyReadResult.Fail(400, "Bad Request", "Invalid or truncated chunked transfer size line.");
            }

            var semi = sizeLine.IndexOf(';', StringComparison.Ordinal);
            var hexPart = (semi >= 0 ? sizeLine[..semi] : sizeLine).Trim();
            if (string.IsNullOrEmpty(hexPart) ||
                !int.TryParse(hexPart, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var chunkSize) ||
                chunkSize < 0)
            {
                return BodyReadResult.Fail(400, "Bad Request", "Malformed chunked transfer size.");
            }

            if (chunkSize == 0)
            {
                var trailerBytes = 0;
                while (true)
                {
                    var trailerLine = await reader.ReadCrlfLineAsync(1024, ct).ConfigureAwait(false);
                    if (trailerLine is null)
                    {
                        return BodyReadResult.Fail(400, "Bad Request", "Truncated chunked trailer section.");
                    }

                    if (trailerLine.Length == 0)
                    {
                        break;
                    }

                    trailerBytes += trailerLine.Length + 2;
                    if (trailerBytes > MaxTrailerBytes)
                    {
                        return BodyReadResult.Fail(431, "Request Header Fields Too Large", "Chunked trailers exceed limit.");
                    }
                }

                break;
            }

            if (output.Length + chunkSize > maxBodyBytes)
            {
                return BodyReadResult.Fail(413, "Payload Too Large", $"Chunked request payload exceeds {maxBodyBytes:N0} byte limit.");
            }

            if (!await reader.CopyExactAsync(output, chunkSize, ct).ConfigureAwait(false))
            {
                return BodyReadResult.Fail(400, "Bad Request", "Unexpected EOF inside chunked payload.");
            }

            var term = await reader.ReadCrlfLineAsync(4, ct).ConfigureAwait(false);
            if (term is null || term.Length != 0)
            {
                return BodyReadResult.Fail(400, "Bad Request", "Missing CRLF after chunk data.");
            }
        }

        return BodyReadResult.Success(Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length));
    }

    public static bool IsLoopbackHost(string? hostHeader, int expectedPort)
    {
        if (string.IsNullOrWhiteSpace(hostHeader))
        {
            return false;
        }

        var h = hostHeader.Trim();
        var portStr = expectedPort.ToString(CultureInfo.InvariantCulture);
        return h.Equals($"127.0.0.1:{portStr}", StringComparison.OrdinalIgnoreCase) ||
               h.Equals($"localhost:{portStr}", StringComparison.OrdinalIgnoreCase) ||
               h.Equals($"[::1]:{portStr}", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Exactly <c>application/json</c> (parameters such as <c>charset</c> allowed). Structured-syntax
    /// suffixes (<c>*+json</c>) are intentionally NOT accepted: both production companions enforce the exact type.
    /// </summary>
    public static bool IsJsonMediaType(string contentType)
    {
        var semi = contentType.IndexOf(';', StringComparison.Ordinal);
        var media = (semi >= 0 ? contentType[..semi] : contentType).Trim();
        return media.Equals("application/json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>RFC 9110 §5.6.2 <c>token</c>: one or more visible ASCII characters excluding delimiters.</summary>
    public static bool IsHeaderToken(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var ch in value)
        {
            var ok = ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' ||
                     "!#$%&'*+-.^_`|~".Contains(ch, StringComparison.Ordinal);
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasControlCharacters(string value, bool allowTab)
    {
        foreach (var ch in value)
        {
            if (ch < 0x20 && !(allowTab && ch == '\t'))
            {
                return true;
            }

            if (ch == 0x7F)
            {
                return true;
            }
        }

        return false;
    }

    private static readonly HashSet<string> ServerControlledResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "content-length",
        "transfer-encoding",
        "connection",
        "keep-alive",
        "upgrade",
        "content-type",
        "content-encoding",
        "cache-control",
        "x-content-type-options"
    };

    private const int MaxExtraHeaderChars = 4096;

    /// <summary>
    /// Validates and normalizes caller-supplied extra response headers (one or more complete
    /// <c>Name: value</c> lines separated by CRLF; a trailing CRLF is optional). Rejects header-block
    /// termination, bare CR/LF, malformed lines, and headers that control message framing.
    /// </summary>
    public static bool TryNormalizeExtraHeaders(string? extraHeaders, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrEmpty(extraHeaders))
        {
            return true;
        }

        if (extraHeaders.Length > MaxExtraHeaderChars)
        {
            return false;
        }

        var parts = extraHeaders.Split("\r\n");
        var count = parts.Length;
        if (count > 0 && parts[count - 1].Length == 0)
        {
            count--; // optional trailing CRLF
        }

        if (count == 0)
        {
            return false;
        }

        var sb = new StringBuilder(extraHeaders.Length + 2);
        for (var i = 0; i < count; i++)
        {
            var line = parts[i];
            if (line.Length == 0 || HasControlCharacters(line, allowTab: true))
            {
                return false;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                return false;
            }

            var name = line[..colon];
            if (!IsHeaderToken(name) || ServerControlledResponseHeaders.Contains(name))
            {
                return false;
            }

            sb.Append(line).Append("\r\n");
        }

        normalized = sb.ToString();
        return true;
    }

    public static bool ValidateBearer(string? authorizationHeader, byte[] expectedTokenHash)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
        {
            return false;
        }

        const string prefix = "Bearer ";
        if (!authorizationHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var supplied = authorizationHeader[prefix.Length..].Trim();
        if (string.IsNullOrEmpty(supplied))
        {
            return false;
        }

        var suppliedHash = SHA256.HashData(Utf8NoBom.GetBytes(supplied));
        return CryptographicOperations.FixedTimeEquals(suppliedHash, expectedTokenHash);
    }

    public static bool TryParseQueryBool(string queryString, string key)
    {
        if (string.IsNullOrWhiteSpace(queryString))
        {
            return false;
        }

        foreach (var pair in queryString.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            var k = eq >= 0 ? pair[..eq] : pair;
            if (!k.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (eq < 0)
            {
                return true;
            }

            var val = pair[(eq + 1)..].Trim();
            return val.Equals("1", StringComparison.Ordinal) ||
                   val.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public static bool IsValidStatusAndReason(int statusCode, string? reasonPhrase)
    {
        if (statusCode is < 100 or > 599 || reasonPhrase is null)
        {
            return false;
        }

        foreach (var ch in reasonPhrase)
        {
            if (!((ch >= 0x20 && ch <= 0x7E) || ch == '\t'))
            {
                return false;
            }
        }

        return true;
    }

    public static async Task WriteJsonAsync(
        Stream stream,
        int statusCode,
        string reasonPhrase,
        string jsonBody,
        CancellationToken ct,
        string? extraHeaders = null)
    {
        if (!TryNormalizeExtraHeaders(extraHeaders, out var normalizedExtra))
        {
            throw new ArgumentException("Extra response headers are malformed or attempt to control framing.", nameof(extraHeaders));
        }

        if (!IsValidStatusAndReason(statusCode, reasonPhrase))
        {
            throw new ArgumentException(
                "Status code must be between 100 and 599 and reason phrase must contain only printable ASCII or tab characters.",
                nameof(reasonPhrase));
        }

        var bodyBytes = Utf8NoBom.GetBytes(jsonBody);
        var headers =
            $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            normalizedExtra +
            "Connection: close\r\n\r\n";
        var headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private sealed class BufferedSocketReader
    {
        private readonly Stream _stream;
        private readonly byte[] _ioBuffer = new byte[4096];
        private byte[] _buffer;
        private int _pos;
        private int _len;

        public BufferedSocketReader(Stream stream, byte[] initial)
        {
            _stream = stream;
            _buffer = initial.Length > 0 ? (byte[])initial.Clone() : Array.Empty<byte>();
            _pos = 0;
            _len = initial.Length;
        }

        public async Task<string?> ReadCrlfLineAsync(int maxLength, CancellationToken ct)
        {
            using var line = new MemoryStream(64);
            while (line.Length <= maxLength + 2)
            {
                if (_pos >= _len)
                {
                    if (!await RefillAsync(ct).ConfigureAwait(false))
                    {
                        return null;
                    }
                }

                var b = _buffer[_pos++];
                if (b == '\n')
                {
                    var len = (int)line.Length;
                    if (len == 0 || line.GetBuffer()[len - 1] != '\r')
                    {
                        return null;
                    }

                    return Encoding.ASCII.GetString(line.GetBuffer(), 0, len - 1);
                }

                line.WriteByte(b);
            }

            return null;
        }

        public async Task<bool> CopyExactAsync(Stream destination, int count, CancellationToken ct)
        {
            var remaining = count;
            while (remaining > 0)
            {
                if (_pos >= _len)
                {
                    if (!await RefillAsync(ct).ConfigureAwait(false))
                    {
                        return false;
                    }
                }

                var take = Math.Min(remaining, _len - _pos);
                destination.Write(_buffer, _pos, take);
                _pos += take;
                remaining -= take;
            }

            return true;
        }

        private async Task<bool> RefillAsync(CancellationToken ct)
        {
            var n = await _stream.ReadAsync(_ioBuffer.AsMemory(0, _ioBuffer.Length), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                return false;
            }

            if (_buffer.Length < n)
            {
                _buffer = new byte[n];
            }

            Buffer.BlockCopy(_ioBuffer, 0, _buffer, 0, n);
            _pos = 0;
            _len = n;
            return true;
        }
    }
}
