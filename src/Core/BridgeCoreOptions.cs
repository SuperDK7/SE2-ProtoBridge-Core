namespace SE2ProtoBridgeCore;

using System;
using System.IO;

/// <summary>
/// Configuration for a loopback SE2 companion plugin bridge instance (ports, env-var prefix,
/// AppData directory, token/handoff filenames, and HTTP limits).
/// </summary>
internal sealed record BridgeCoreOptions
{
    internal const int MinBodyBytes = 1024;
    internal const int MaxBodyBytesUpperBound = 64 * 1024 * 1024;
    internal const int MaxConcurrentClientsUpperBound = 128;
    internal const int MaxRequestTimeoutSeconds = 300;

    private static readonly System.Collections.Generic.HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CLOCK$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public string AppDataFolderName { get; init; } = "SE2 Proto Bridge";

    public string EnvPrefix { get; init; } = "SE2_BRIDGE";

    public int DefaultPort { get; init; } = 58421;

    public string LogFileName { get; init; } = "bridge.log";

    public string SessionTokenFileName { get; init; } = "bridge.token";

    public string LaunchHandoffFileName { get; init; } = "bridge-session.json";

    public int LaunchHandoffMaxAgeSeconds { get; init; } = 180;

    public int MaxBodyBytes { get; init; } = 4 * 1024 * 1024;

    public int MaxConcurrentClients { get; init; } = 16;

    public int RequestTimeoutSeconds { get; init; } = 30;

    /// <summary>
    /// Optional base directory override for isolated unit tests (defaults to <see cref="Environment.SpecialFolder.LocalApplicationData"/>).
    /// </summary>
    public string? BaseDirectoryOverride { get; init; }

    public string PortEnvironmentVariable => $"{EnvPrefix}_PORT";

    public string TokenEnvironmentVariable => $"{EnvPrefix}_TOKEN";

    public string AllowUnauthenticatedEnvironmentVariable => $"{EnvPrefix}_ALLOW_UNAUTHENTICATED";

    /// <summary>
    /// Validates the options and throws <see cref="ArgumentException"/> for anything that is unsafe or unusable
    /// (out-of-range port, malformed env prefix, file/folder names that could escape the AppData folder, non-positive limits).
    /// Called by the host before anything is created, so misconfiguration fails closed instead of writing to odd places.
    /// </summary>
    public void Validate()
    {
        if (DefaultPort is < 1 or > 65535)
        {
            throw new ArgumentException("DefaultPort must be between 1 and 65535.", nameof(DefaultPort));
        }

        if (!IsValidEnvPrefix(EnvPrefix))
        {
            throw new ArgumentException(
                "EnvPrefix must start with a letter or underscore and contain only letters, digits and underscores.",
                nameof(EnvPrefix));
        }

        RequireSafeSingleSegment(AppDataFolderName, nameof(AppDataFolderName));
        RequireSafeSingleSegment(LogFileName, nameof(LogFileName));
        RequireSafeSingleSegment(SessionTokenFileName, nameof(SessionTokenFileName));
        RequireSafeSingleSegment(LaunchHandoffFileName, nameof(LaunchHandoffFileName));

        if (LaunchHandoffMaxAgeSeconds < 1)
        {
            throw new ArgumentException("LaunchHandoffMaxAgeSeconds must be at least 1.", nameof(LaunchHandoffMaxAgeSeconds));
        }

        if (MaxBodyBytes is < MinBodyBytes or > MaxBodyBytesUpperBound)
        {
            throw new ArgumentException(
                $"MaxBodyBytes must be between {MinBodyBytes} and {MaxBodyBytesUpperBound}.",
                nameof(MaxBodyBytes));
        }

        if (MaxConcurrentClients is < 1 or > MaxConcurrentClientsUpperBound)
        {
            throw new ArgumentException(
                $"MaxConcurrentClients must be between 1 and {MaxConcurrentClientsUpperBound}.",
                nameof(MaxConcurrentClients));
        }

        if (RequestTimeoutSeconds is < 1 or > MaxRequestTimeoutSeconds)
        {
            throw new ArgumentException(
                $"RequestTimeoutSeconds must be between 1 and {MaxRequestTimeoutSeconds}.",
                nameof(RequestTimeoutSeconds));
        }
    }

    private static bool IsValidEnvPrefix(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            var letterOrUnderscore = ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_';
            var digit = ch is >= '0' and <= '9';
            if (!(letterOrUnderscore || (digit && i > 0)))
            {
                return false;
            }
        }

        return true;
    }

    private static void RequireSafeSingleSegment(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value is "." or ".." ||
            value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            value.EndsWith('.') ||
            value.EndsWith(' '))
        {
            throw new ArgumentException(
                $"{name} must be a single, valid file or folder name (no path separators, '..', or reserved characters).",
                name);
        }

        var dotIndex = value.IndexOf('.', StringComparison.Ordinal);
        var stem = (dotIndex >= 0 ? value[..dotIndex] : value).Trim();
        if (WindowsReservedDeviceNames.Contains(stem))
        {
            throw new ArgumentException(
                $"{name} must not use a Windows reserved device name.",
                name);
        }
    }

    public string ResolveAppDataDirectory()
    {
        if (!string.IsNullOrWhiteSpace(BaseDirectoryOverride))
        {
            return Path.GetFullPath(BaseDirectoryOverride);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }

        return Path.Combine(localAppData, AppDataFolderName);
    }

    public string ResolveLogFilePath() =>
        Path.Combine(ResolveAppDataDirectory(), "logs", LogFileName);

    public string ResolveSessionTokenFilePath() =>
        Path.Combine(ResolveAppDataDirectory(), SessionTokenFileName);

    public string ResolveLaunchHandoffFilePath() =>
        Path.Combine(ResolveAppDataDirectory(), LaunchHandoffFileName);
}
