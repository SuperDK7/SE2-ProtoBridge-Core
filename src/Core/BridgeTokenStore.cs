namespace SE2ProtoBridgeCore;

using System;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;

internal enum BridgeAuthSource
{
    Env,
    HandoffFile,
    SessionTokenFile,
    AllowUnauthenticated
}

internal sealed record BridgeLaunchHandoffPayload(
    int Port,
    string BearerToken,
    DateTimeOffset IssuedUtc)
{
    public bool IsFreshAndValid(DateTimeOffset nowUtc, int maxAgeSeconds)
    {
        if (Port is <= 0 or > 65535 || string.IsNullOrWhiteSpace(BearerToken))
        {
            return false;
        }

        if (!BridgeTokenStore.IsPrintableAsciiToken(BearerToken.Trim()))
        {
            return false;
        }

        var age = nowUtc - IssuedUtc;
        return age >= TimeSpan.FromSeconds(-30) && age <= TimeSpan.FromSeconds(Math.Max(1, maxAgeSeconds));
    }
}

internal sealed record BridgeResolvedLaunchAuth(
    int Port,
    string? BearerToken,
    bool AllowUnauthenticated,
    BridgeAuthSource AuthSource,
    string? OwnedSessionTokenFilePath,
    string? OwnedSessionTokenValue);

internal interface IBridgeTokenStore
{
    BridgeResolvedLaunchAuth ResolveLaunchAuth(BridgeCoreOptions options);

    void CleanupOwnedTokenFile(string? tokenFilePath, string? expectedTokenValue);
}

internal sealed class DefaultBridgeTokenStore : IBridgeTokenStore
{
    public static readonly DefaultBridgeTokenStore Instance = new();

    private readonly IBridgeLogger _logger;

    public DefaultBridgeTokenStore(IBridgeLogger? logger = null)
    {
        _logger = logger ?? StaticBridgeLoggerAdapter.Instance;
    }

    public BridgeResolvedLaunchAuth ResolveLaunchAuth(BridgeCoreOptions options) =>
        BridgeTokenStore.ResolveLaunchAuth(options, logger: _logger);

    public void CleanupOwnedTokenFile(string? tokenFilePath, string? expectedTokenValue) =>
        BridgeTokenStore.CleanupOwnedTokenFile(tokenFilePath, expectedTokenValue, _logger);
}

/// <summary>
/// Unified fail-closed loopback authentication &amp; Steam-relaunch handoff store combining:
/// <list type="number">
///   <item><c>&lt;EnvPrefix&gt;_TOKEN</c> env var (Process #1 — leaves <c>bridge-session.json</c> untouched for Steam's Process #2)</item>
///   <item>One-shot user-only DACL-protected <c>bridge-session.json</c> handoff (consumed &amp; deleted by Steam-relaunched Process #2)</item>
///   <item>Explicit <c>&lt;EnvPrefix&gt;_ALLOW_UNAUTHENTICATED=1|true</c> opt-in (dev/diagnostics only)</item>
///   <item>Plugin-owned user-only DACL-protected <c>bridge.token</c> (256-bit random hex, cleaned up on exit) so standalone launches remain fail-closed and reconnectable.</item>
/// </list>
/// </summary>
internal static class BridgeTokenStore
{
    /// <summary>Upper bound for a token file (in bytes).</summary>
    public const int MaxTokenFileBytes = 4096;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions HandoffJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public static string GenerateRandomToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public static bool IsPrintableAsciiToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (ch < 0x21 || ch > 0x7E)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Writes a short-lived, user-only DACL-protected launch handoff file right before spawning SE2
    /// so Steam's automatic <c>SteamAPI_RestartAppIfNecessary</c> relaunch preserves the launcher's Bearer token.
    /// </summary>
    public static string WriteLaunchHandoff(
        BridgeCoreOptions options,
        int port,
        string bearerToken,
        DateTimeOffset? issuedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (port is <= 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1 and 65535.");
        }

        var trimmed = bearerToken?.Trim() ?? string.Empty;
        if (!IsPrintableAsciiToken(trimmed))
        {
            throw new ArgumentException("Bearer token must be non-empty printable ASCII without whitespace.", nameof(bearerToken));
        }

        var handoffPath = options.ResolveLaunchHandoffFilePath();
        var payload = new BridgeLaunchHandoffPayload(port, trimmed, issuedUtc ?? DateTimeOffset.UtcNow);
        var json = JsonSerializer.Serialize(payload, HandoffJsonOptions);
        WriteProtectedFileAtomic(handoffPath, json);
        return handoffPath;
    }

    public static void DeleteLaunchHandoff(BridgeCoreOptions options, IBridgeLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var path = options.ResolveLaunchHandoffFilePath();
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            (logger ?? StaticBridgeLoggerAdapter.Instance).Warn("BridgeTokenStore", $"Failed deleting launch handoff file '{path}'.", ex);
        }
    }

    /// <summary>
    /// Reads the plugin-owned <c>bridge.token</c> file if present and valid (useful for desktop clients
    /// reconnecting mid-session to a standalone SE2 instance).
    /// </summary>
    public static string? TryReadSessionToken(BridgeCoreOptions options, IBridgeLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var path = options.ResolveSessionTokenFilePath();
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            // A genuine token file is tiny (64 hex chars). Refuse anything unreasonable before reading it.
            var length = new FileInfo(path).Length;
            if (length <= 0 || length > MaxTokenFileBytes)
            {
                return null;
            }

            var raw = File.ReadAllText(path, Utf8NoBom).Trim();
            return IsPrintableAsciiToken(raw) ? raw : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            (logger ?? StaticBridgeLoggerAdapter.Instance).Warn("BridgeTokenStore", $"Failed reading session token file '{path}'.", ex);
            return null;
        }
    }

    /// <summary>
    /// Resolves port and authentication configuration using the 4-tier fail-closed precedence chain.
    /// </summary>
    public static BridgeResolvedLaunchAuth ResolveLaunchAuth(
        BridgeCoreOptions options,
        Func<string, string?>? getEnvironmentVariable = null,
        DateTimeOffset? nowUtc = null,
        IBridgeLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var log = logger ?? StaticBridgeLoggerAdapter.Instance;
        var envLookup = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var currentUtc = nowUtc ?? DateTimeOffset.UtcNow;

        var rawPort = envLookup(options.PortEnvironmentVariable);
        var envPort = TryParsePort(rawPort);
        if (!string.IsNullOrWhiteSpace(rawPort) && envPort is null)
        {
            log.Warn(
                "BridgeTokenStore",
                $"{options.PortEnvironmentVariable} has an invalid port value; falling back to configured port.");
        }

        var envToken = envLookup(options.TokenEnvironmentVariable)?.Trim();

        // Tier 1: Explicit environment token (Process #1). Leave bridge-session.json untouched for Steam Process #2.
        if (!string.IsNullOrWhiteSpace(envToken))
        {
            if (!IsPrintableAsciiToken(envToken))
            {
                throw new InvalidOperationException($"{options.TokenEnvironmentVariable} contains non-printable or whitespace characters.");
            }

            return new BridgeResolvedLaunchAuth(
                Port: envPort ?? options.DefaultPort,
                BearerToken: envToken,
                AllowUnauthenticated: false,
                AuthSource: BridgeAuthSource.Env,
                OwnedSessionTokenFilePath: null,
                OwnedSessionTokenValue: null);
        }

        // Tier 2: One-shot Steam relaunch handoff file (consumed & deleted immediately).
        var handoff = TryConsumeFreshLaunchHandoff(options, currentUtc, log);
        if (handoff is not null)
        {
            return new BridgeResolvedLaunchAuth(
                Port: envPort ?? handoff.Port,
                BearerToken: handoff.BearerToken,
                AllowUnauthenticated: false,
                AuthSource: BridgeAuthSource.HandoffFile,
                OwnedSessionTokenFilePath: null,
                OwnedSessionTokenValue: null);
        }

        // Tier 3: Explicit opt-in unauthenticated mode (dev/diagnostics only).
        var allowRaw = envLookup(options.AllowUnauthenticatedEnvironmentVariable)?.Trim();
        if (string.Equals(allowRaw, "1", StringComparison.Ordinal) ||
            string.Equals(allowRaw, "true", StringComparison.OrdinalIgnoreCase))
        {
            log.Warn(
                "BridgeTokenStore",
                $"{options.AllowUnauthenticatedEnvironmentVariable} is enabled; loopback bridge will run unauthenticated.");
            return new BridgeResolvedLaunchAuth(
                Port: envPort ?? options.DefaultPort,
                BearerToken: null,
                AllowUnauthenticated: true,
                AuthSource: BridgeAuthSource.AllowUnauthenticated,
                OwnedSessionTokenFilePath: null,
                OwnedSessionTokenValue: null);
        }

        // Tier 4: Fail-closed plugin-owned 256-bit session token with user-only protected NTFS DACL.
        var sessionToken = GenerateRandomToken();
        var tokenPath = options.ResolveSessionTokenFilePath();
        WriteProtectedFileAtomic(tokenPath, sessionToken);

        return new BridgeResolvedLaunchAuth(
            Port: envPort ?? options.DefaultPort,
            BearerToken: sessionToken,
            AllowUnauthenticated: false,
            AuthSource: BridgeAuthSource.SessionTokenFile,
            OwnedSessionTokenFilePath: tokenPath,
            OwnedSessionTokenValue: sessionToken);
    }

    public static void CleanupOwnedTokenFile(string? tokenFilePath, string? expectedTokenValue, IBridgeLogger? logger = null)
    {
        if (string.IsNullOrWhiteSpace(tokenFilePath) || string.IsNullOrWhiteSpace(expectedTokenValue))
        {
            return;
        }

        try
        {
            var info = new FileInfo(tokenFilePath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxTokenFileBytes)
            {
                return;
            }

            var current = File.ReadAllText(tokenFilePath, Utf8NoBom).Trim();
            if (string.Equals(current, expectedTokenValue, StringComparison.Ordinal))
            {
                File.Delete(tokenFilePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            (logger ?? StaticBridgeLoggerAdapter.Instance).Warn("BridgeTokenStore", $"Failed cleaning up session token file '{tokenFilePath}'.", ex);
        }
    }

    private static int? TryParsePort(string? raw) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) &&
        port is > 0 and <= 65535
            ? port
            : null;

    private const int HandoffClaimAttempts = 10;
    private const int HandoffClaimRetryMilliseconds = 25;

    /// <summary>
    /// One-shot consumption: the handoff file is first <b>claimed</b> with an atomic rename to a unique name, so when
    /// several processes race for it exactly one wins. The claimed copy is read and always deleted.
    /// </summary>
    private static BridgeLaunchHandoffPayload? TryConsumeFreshLaunchHandoff(
        BridgeCoreOptions options,
        DateTimeOffset nowUtc,
        IBridgeLogger logger)
    {
        var path = options.ResolveLaunchHandoffFilePath();
        if (!File.Exists(path))
        {
            return null;
        }

        var claimedPath = $"{path}.{Guid.NewGuid():N}.claimed";
        if (!TryClaim(path, claimedPath, logger))
        {
            return null;
        }

        BridgeLaunchHandoffPayload? parsed = null;
        try
        {
            var json = ReadAllTextWithRetry(claimedPath);
            parsed = JsonSerializer.Deserialize<BridgeLaunchHandoffPayload>(json, HandoffJsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.Warn("BridgeTokenStore", $"Ignoring malformed launch handoff file '{path}'.", ex);
        }
        finally
        {
            try
            {
                File.Delete(claimedPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.Warn("BridgeTokenStore", $"Failed deleting consumed launch handoff file '{claimedPath}'.", ex);
            }
        }

        if (parsed is null || !parsed.IsFreshAndValid(nowUtc, options.LaunchHandoffMaxAgeSeconds))
        {
            return null;
        }

        return parsed with { BearerToken = parsed.BearerToken.Trim() };
    }

    private static string ReadAllTextWithRetry(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return File.ReadAllText(path, Utf8NoBom);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < HandoffClaimAttempts)
            {
                // A just-renamed file can be briefly held by antivirus / the indexer; do not lose the token over that.
                Thread.Sleep(HandoffClaimRetryMilliseconds * attempt);
            }
        }
    }

    private static bool TryClaim(string path, string claimedPath, IBridgeLogger logger)
    {
        for (var attempt = 1; attempt <= HandoffClaimAttempts; attempt++)
        {
            try
            {
                File.Move(path, claimedPath);
                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return false; // another process claimed (and consumed) it first
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Transient sharing violation (antivirus / indexer). Retry briefly; never fall through to a weaker tier early.
                if (attempt == HandoffClaimAttempts)
                {
                    logger.Warn("BridgeTokenStore", $"Could not claim launch handoff file '{path}'.", ex);
                    return false;
                }

                Thread.Sleep(HandoffClaimRetryMilliseconds);
            }
        }

        return false;
    }

    /// <summary>
    /// Creates <paramref name="targetPath"/> atomically with a protected, user-only DACL (<c>D:P(A;;FA;;;&lt;userSid&gt;)</c>):
    /// the temp file is created <b>with</b> that DACL (no create-then-restrict window), content is written, then it is moved
    /// into place. Windows only: any other platform throws instead of silently writing an unprotected secret.
    /// </summary>
    private static void WriteProtectedFileAtomic(string targetPath, string content)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("SE2-ProtoBridge-Core protects token files with Windows ACLs and supports Windows only.");
        }

        WriteProtectedFileAtomicWindows(targetPath, content);
    }

    [SupportedOSPlatform("windows")]
    private static void WriteProtectedFileAtomicWindows(string targetPath, string content)
    {
        var dir = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(dir);

        var tmpPath = Path.Combine(dir, $"{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var security = CreateUserOnlySecurity();
            using (var stream = new FileInfo(tmpPath).Create(
                       FileMode.CreateNew,
                       FileSystemRights.Write | FileSystemRights.ReadPermissions | FileSystemRights.ChangePermissions,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.None,
                       security))
            {
                var bytes = Utf8NoBom.GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            BridgeFileHelpers.RetryOnContention(() => File.Move(tmpPath, targetPath, overwrite: true));

            // Replacing an existing file must not leave the previous file's descriptor in place.
            BridgeFileHelpers.RetryOnContention(() => new FileInfo(targetPath).SetAccessControl(CreateUserOnlySecurity()));
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath))
                {
                    File.Delete(tmpPath);
                }
            }
            catch
            {
                // Best effort.
            }

            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity CreateUserOnlySecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User
                   ?? throw new InvalidOperationException("Unable to resolve the current Windows user SID for the protected token ACL.");

        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }
}