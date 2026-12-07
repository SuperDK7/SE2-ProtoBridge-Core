namespace SE2ProtoBridgeCore;

using System;
using System.Collections.Generic;
using System.Globalization;
using static SE2ProtoBridgeCore.BridgeHttpWireProtocol;

internal sealed record BridgeValidatedRequest(
    bool IsValid,
    bool IsChunked,
    int ContentLength,
    bool ExpectsContinue,
    int ErrorCode,
    string ErrorReason,
    string ErrorMessage,
    string? ExtraHeaders)
{
    public static BridgeValidatedRequest Success(bool isChunked, int contentLength, bool expectsContinue) =>
        new(true, isChunked, contentLength, expectsContinue, 0, string.Empty, string.Empty, null);

    public static BridgeValidatedRequest Fail(int code, string reason, string message, string? extraHeaders = null) =>
        new(false, false, 0, false, code, reason, message, extraHeaders);
}

/// <summary>
/// Pure HTTP request security and framing validator (loopback Host, Origin rejection, Bearer auth,
/// JSON media type, Transfer-Encoding/Content-Length limits, and Expect validation).
/// </summary>
internal static class BridgeHttpRequestValidator
{
    public static BridgeValidatedRequest Validate(
        ParsedRequestHeaders reqHead,
        int boundPort,
        bool allowUnauthenticated,
        byte[]? expectedTokenHash,
        int maxBodyBytes)
    {
        ArgumentNullException.ThrowIfNull(reqHead);

        if (!IsLoopbackHost(reqHead.Headers.GetValueOrDefault("host"), boundPort))
        {
            return BridgeValidatedRequest.Fail(403, "Forbidden", "Non-loopback or mismatched-port Host rejected.");
        }

        if (reqHead.Headers.ContainsKey("origin"))
        {
            return BridgeValidatedRequest.Fail(403, "Forbidden", "Browser Origin header rejected on loopback bridge.");
        }

        if (!allowUnauthenticated &&
            (expectedTokenHash is null || !ValidateBearer(reqHead.Headers.GetValueOrDefault("authorization"), expectedTokenHash)))
        {
            return BridgeValidatedRequest.Fail(401, "Unauthorized", "Unauthorized.", "WWW-Authenticate: Bearer\r\n");
        }

        if (reqHead.Method.Equals("POST", StringComparison.OrdinalIgnoreCase) ||
            reqHead.Method.Equals("PUT", StringComparison.OrdinalIgnoreCase) ||
            reqHead.Method.Equals("PATCH", StringComparison.OrdinalIgnoreCase))
        {
            var contentType = reqHead.Headers.GetValueOrDefault("content-type");
            if (string.IsNullOrWhiteSpace(contentType) || !IsJsonMediaType(contentType))
            {
                return BridgeValidatedRequest.Fail(415, "Unsupported Media Type", "Content-Type must be application/json.");
            }
        }

        var hasTe = reqHead.Headers.TryGetValue("transfer-encoding", out var teVal);
        var hasCl = reqHead.Headers.TryGetValue("content-length", out var clVal);
        if (hasTe && hasCl)
        {
            return BridgeValidatedRequest.Fail(400, "Bad Request", "Conflicting Transfer-Encoding and Content-Length headers.");
        }

        var isChunked = false;
        var contentLength = 0;
        if (hasTe)
        {
            if (!string.Equals(teVal?.Trim(), "chunked", StringComparison.OrdinalIgnoreCase))
            {
                return BridgeValidatedRequest.Fail(501, "Not Implemented", "Unsupported Transfer-Encoding.");
            }

            isChunked = true;
        }
        else if (hasCl)
        {
            if (!long.TryParse(clVal, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLen) || parsedLen < 0)
            {
                return BridgeValidatedRequest.Fail(400, "Bad Request", "Invalid Content-Length header.");
            }

            if (parsedLen > maxBodyBytes)
            {
                return BridgeValidatedRequest.Fail(
                    413,
                    "Payload Too Large",
                    $"Request payload exceeds {maxBodyBytes:N0} byte limit.");
            }

            contentLength = (int)parsedLen;
        }

        var expectsContinue = false;
        if (reqHead.Headers.TryGetValue("expect", out var expect))
        {
            if (!string.Equals(expect.Trim(), "100-continue", StringComparison.OrdinalIgnoreCase))
            {
                return BridgeValidatedRequest.Fail(417, "Expectation Failed", "Unsupported Expect header.");
            }

            expectsContinue = true;
        }

        return BridgeValidatedRequest.Success(isChunked, contentLength, expectsContinue);
    }
}
