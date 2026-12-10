namespace SE2ProtoBridgeCore;

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;

/// <summary>
/// Snapshot of a companion plugin entry stored in the shared user-local SE2-ProtoBridge co-launch registry
/// (<c>%LocalAppData%\SE2-ProtoBridge\plugins.json</c>), enriched with live <see cref="DllExists"/> status.
/// </summary>
internal sealed record BridgeRegisteredPlugin(
    string PluginId,
    string AppName,
    string DllPath,
    int? DefaultPort,
    bool Enabled,
    DateTimeOffset UpdatedUtc,
    bool DllExists);

/// <summary>
/// Injectable abstraction over <see cref="BridgePluginRegistry"/> for desktop companion launchers and tests.
/// </summary>
internal interface IBridgePluginRegistry
{
    BridgeRegisteredPlugin RegisterOrUpdatePlugin(
        string pluginId,
        string appName,
        string dllPath,
        int? defaultPort = null,
        bool enabled = true,
        DateTimeOffset? updatedUtc = null);

    bool SetPluginEnabled(
        string pluginId,
        bool enabled,
        DateTimeOffset? updatedUtc = null);

    bool UnregisterPlugin(string pluginId);

    IReadOnlyList<BridgeRegisteredPlugin> GetRegisteredPlugins();

    IReadOnlyList<string> ResolveLaunchPluginDllPaths(
        string primaryPluginDllPath,
        int? primaryPort = null);
}

internal sealed class DefaultBridgePluginRegistry : IBridgePluginRegistry
{
    public static readonly DefaultBridgePluginRegistry Instance = new();

    private readonly string? _baseDirectoryOverride;
    private readonly IBridgeLogger _logger;

    public DefaultBridgePluginRegistry(
        string? baseDirectoryOverride = null,
        IBridgeLogger? logger = null)
    {
        _baseDirectoryOverride = baseDirectoryOverride;
        _logger = logger ?? StaticBridgeLoggerAdapter.Instance;
    }

    public BridgeRegisteredPlugin RegisterOrUpdatePlugin(
        string pluginId,
        string appName,
        string dllPath,
        int? defaultPort = null,
        bool enabled = true,
        DateTimeOffset? updatedUtc = null) =>
        BridgePluginRegistry.RegisterOrUpdatePlugin(
            pluginId,
            appName,
            dllPath,
            defaultPort,
            enabled,
            _baseDirectoryOverride,
            updatedUtc,
            _logger);

    public bool SetPluginEnabled(
        string pluginId,
        bool enabled,
        DateTimeOffset? updatedUtc = null) =>
        BridgePluginRegistry.SetPluginEnabled(
            pluginId,
            enabled,
            _baseDirectoryOverride,
            updatedUtc,
            _logger);

    public bool UnregisterPlugin(string pluginId) =>
        BridgePluginRegistry.UnregisterPlugin(
            pluginId,
            _baseDirectoryOverride,
            _logger);

    public IReadOnlyList<BridgeRegisteredPlugin> GetRegisteredPlugins() =>
        BridgePluginRegistry.GetRegisteredPlugins(_baseDirectoryOverride, _logger);

    public IReadOnlyList<string> ResolveLaunchPluginDllPaths(
        string primaryPluginDllPath,
        int? primaryPort = null) =>
        BridgePluginRegistry.ResolveLaunchPluginDllPaths(
            primaryPluginDllPath,
            _baseDirectoryOverride,
            primaryPort,
            _logger);
}

/// <summary>
/// Shared, fail-closed user-local registry (<c>%LocalAppData%\SE2-ProtoBridge\plugins.json</c>) allowing multiple
/// desktop companion apps built on <c>SE2-ProtoBridge-Core</c> to co-launch all enabled, installed <c>IPlugin</c>
/// <c>.dll</c>s together via Space Engineers 2's semicolon-delimited <c>"-plugins:&lt;A.dll&gt;;&lt;B.dll&gt;"</c> switch.
/// </summary>
internal static class BridgePluginRegistry
{
    public const int CurrentSchemaVersion = 1;
    public const string DefaultRegistryFolderName = "SE2-ProtoBridge";
    public const string RegistryFileName = "plugins.json";
    public const int MaxRegistryFileBytes = 64 * 1024;
    public const string RegistryMutexName = @"Local\SE2ProtoBridge_PluginRegistry";

    private const string LogCategory = "BridgePluginRegistry";
    private const int MaxPluginIdLength = 128;
    private const int MaxAppNameLength = 256;
    private static readonly TimeSpan MutexAcquireTimeout = TimeSpan.FromSeconds(10);
    private static readonly char[] PathSeparators = ['\\', '/'];

    private static readonly JsonSerializerOptions RegistryJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CLOCK$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string ResolveRegistryDirectory(string? baseDirectoryOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(baseDirectoryOverride))
        {
            return Path.GetFullPath(baseDirectoryOverride);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            throw new InvalidOperationException("Unable to resolve %LocalAppData% for the SE2-ProtoBridge plugin registry.");
        }

        return Path.Combine(localAppData, DefaultRegistryFolderName);
    }

    public static string ResolveRegistryFilePath(string? baseDirectoryOverride = null) =>
        Path.Combine(ResolveRegistryDirectory(baseDirectoryOverride), RegistryFileName);

    /// <summary>
    /// Validates and normalizes a local <c>.dll</c> file path suitable for SE2's <c>-plugins:</c> switch.
    /// Rejects relative paths, UNC/device paths, traversal segments (<c>.</c> / <c>..</c>), non-<c>.dll</c> extensions,
    /// <c>;</c>, <c>"</c>, control characters, NTFS alternate data streams, and Windows reserved device names.
    /// </summary>
    public static string ValidateAndNormalizeDllPath(string dllPath, string paramName = "dllPath")
    {
        if (string.IsNullOrWhiteSpace(dllPath))
        {
            throw new ArgumentException("Plugin DLL path must not be null or whitespace.", paramName);
        }

        if (dllPath.Length != dllPath.Trim().Length)
        {
            throw new ArgumentException("Plugin DLL path must not have leading or trailing whitespace.", paramName);
        }

        foreach (var ch in dllPath)
        {
            if (char.IsControl(ch))
            {
                throw new ArgumentException("Plugin DLL path must not contain control characters.", paramName);
            }

            if (ch is ';' or '"')
            {
                throw new ArgumentException("Plugin DLL path must not contain ';' or '\"' characters.", paramName);
            }

            if (ch is '<' or '>' or '|' or '*' or '?')
            {
                throw new ArgumentException("Plugin DLL path contains invalid path or wildcard characters.", paramName);
            }
        }

        if (dllPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            dllPath.StartsWith("//", StringComparison.Ordinal))
        {
            throw new ArgumentException("Plugin DLL path must be a rooted local drive path, not a UNC or device path.", paramName);
        }

        if (dllPath.Length < 7 ||
            !IsAsciiDriveLetter(dllPath[0]) ||
            dllPath[1] != ':' ||
            dllPath[2] is not ('\\' or '/') ||
            !Path.IsPathFullyQualified(dllPath))
        {
            throw new ArgumentException("Plugin DLL path must be a fully-qualified local drive path (e.g. 'C:\\Path\\Plugin.dll').", paramName);
        }

        if (dllPath.IndexOf(':', 2) >= 0)
        {
            throw new ArgumentException("Plugin DLL path must not contain ':' outside the drive prefix.", paramName);
        }

        if (dllPath[^1] is '\\' or '/')
        {
            throw new ArgumentException("Plugin DLL path must reference a '.dll' file, not a directory.", paramName);
        }

        var segments = dllPath[3..].Split(PathSeparators, StringSplitOptions.None);
        foreach (var segment in segments)
        {
            if (segment.Length == 0)
            {
                throw new ArgumentException("Plugin DLL path must not contain empty path segments.", paramName);
            }

            if (segment is "." or "..")
            {
                throw new ArgumentException("Plugin DLL path must not contain relative traversal segments ('.' or '..').", paramName);
            }

            if (segment.EndsWith('.') || segment.EndsWith(' '))
            {
                throw new ArgumentException("Plugin DLL path segments must not end with '.' or whitespace.", paramName);
            }
        }

        var normalized = Path.GetFullPath(dllPath);
        if (!normalized.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Plugin DLL path must end with '.dll'.", paramName);
        }

        var fileName = Path.GetFileName(normalized);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(stem))
        {
            throw new ArgumentException("Plugin DLL file name must have a non-empty name before '.dll'.", paramName);
        }

        var dotIndex = stem.IndexOf('.', StringComparison.Ordinal);
        var primaryStem = (dotIndex >= 0 ? stem[..dotIndex] : stem).Trim();
        if (WindowsReservedDeviceNames.Contains(primaryStem))
        {
            throw new ArgumentException("Plugin DLL file name must not use a Windows reserved device name.", paramName);
        }

        if (normalized.Contains(';', StringComparison.Ordinal) ||
            normalized.Contains('"', StringComparison.Ordinal))
        {
            throw new ArgumentException("Normalized plugin DLL path contains forbidden CLI delimiter characters.", paramName);
        }

        return normalized;
    }

    /// <summary>
    /// Registers a companion plugin <c>.dll</c> (or updates an existing entry with the same <paramref name="pluginId"/>)
    /// inside the user-only DACL-protected co-launch manifest.
    /// </summary>
    public static BridgeRegisteredPlugin RegisterOrUpdatePlugin(
        string pluginId,
        string appName,
        string dllPath,
        int? defaultPort = null,
        bool enabled = true,
        string? baseDirectoryOverride = null,
        DateTimeOffset? updatedUtc = null,
        IBridgeLogger? logger = null)
    {
        var cleanId = ValidatePluginId(pluginId, nameof(pluginId));
        var cleanAppName = ValidateAppName(appName, nameof(appName));
        var normalizedDllPath = ValidateAndNormalizeDllPath(dllPath, nameof(dllPath));
        ValidateOptionalPort(defaultPort, nameof(defaultPort));

        var log = logger ?? StaticBridgeLoggerAdapter.Instance;
        var timestamp = updatedUtc ?? DateTimeOffset.UtcNow;
        var registryPath = ResolveRegistryFilePath(baseDirectoryOverride);

        return ExecuteWithRegistryMutex(log, () =>
        {
            var entries = ReadValidatedEntriesNoLock(registryPath, log);
            var updatedEntry = new ValidatedRegistryEntry(
                cleanId,
                cleanAppName,
                normalizedDllPath,
                defaultPort,
                enabled,
                timestamp);

            var existingIndex = FindIndexByPluginId(entries, cleanId);
            if (existingIndex >= 0)
            {
                entries[existingIndex] = updatedEntry;
            }
            else
            {
                entries.Add(updatedEntry);
            }

            WriteRegistryEntriesNoLock(registryPath, entries);
            return ToPublicModel(updatedEntry);
        });
    }

    /// <summary>
    /// Enables or disables an existing registered plugin entry by <paramref name="pluginId"/> (case-insensitive).
    /// Returns <see langword="true"/> if found and updated; <see langword="false"/> if not registered.
    /// </summary>
    public static bool SetPluginEnabled(
        string pluginId,
        bool enabled,
        string? baseDirectoryOverride = null,
        DateTimeOffset? updatedUtc = null,
        IBridgeLogger? logger = null)
    {
        var cleanId = ValidatePluginId(pluginId, nameof(pluginId));
        var log = logger ?? StaticBridgeLoggerAdapter.Instance;
        var timestamp = updatedUtc ?? DateTimeOffset.UtcNow;
        var registryPath = ResolveRegistryFilePath(baseDirectoryOverride);

        return ExecuteWithRegistryMutex(log, () =>
        {
            if (!File.Exists(registryPath))
            {
                return false;
            }

            var entries = ReadValidatedEntriesNoLock(registryPath, log);
            var existingIndex = FindIndexByPluginId(entries, cleanId);
            if (existingIndex < 0)
            {
                return false;
            }

            entries[existingIndex] = entries[existingIndex] with
            {
                Enabled = enabled,
                UpdatedUtc = timestamp
            };

            WriteRegistryEntriesNoLock(registryPath, entries);
            return true;
        });
    }

    /// <summary>
    /// Removes a plugin entry from <c>plugins.json</c> by <paramref name="pluginId"/> (case-insensitive).
    /// Returns <see langword="true"/> if an entry was removed; <see langword="false"/> if not present.
    /// </summary>
    public static bool UnregisterPlugin(
        string pluginId,
        string? baseDirectoryOverride = null,
        IBridgeLogger? logger = null)
    {
        var cleanId = ValidatePluginId(pluginId, nameof(pluginId));
        var log = logger ?? StaticBridgeLoggerAdapter.Instance;
        var registryPath = ResolveRegistryFilePath(baseDirectoryOverride);

        return ExecuteWithRegistryMutex(log, () =>
        {
            if (!File.Exists(registryPath))
            {
                return false;
            }

            var entries = ReadValidatedEntriesNoLock(registryPath, log);
            var existingIndex = FindIndexByPluginId(entries, cleanId);
            if (existingIndex < 0)
            {
                return false;
            }

            entries.RemoveAt(existingIndex);
            WriteRegistryEntriesNoLock(registryPath, entries);
            return true;
        });
    }

    /// <summary>
    /// Reads all valid registered plugin entries from <c>plugins.json</c> and reports whether each <c>.dll</c>
    /// currently exists on disk. Never throws on missing, corrupt, or oversized JSON (logs a warning and returns empty).
    /// </summary>
    public static IReadOnlyList<BridgeRegisteredPlugin> GetRegisteredPlugins(
        string? baseDirectoryOverride = null,
        IBridgeLogger? logger = null)
    {
        EnsureWindowsSupported();
        var log = logger ?? StaticBridgeLoggerAdapter.Instance;
        var registryPath = ResolveRegistryFilePath(baseDirectoryOverride);

        var entries = ReadValidatedEntriesNoLock(registryPath, log);
        if (entries.Count == 0)
        {
            return [];
        }

        var result = new List<BridgeRegisteredPlugin>(entries.Count);
        foreach (var entry in entries)
        {
            result.Add(ToPublicModel(entry));
        }

        return result;
    }

    /// <summary>
    /// Resolves the ordered list of plugin <c>.dll</c> paths to pass to <c>SpaceEngineers2.exe</c>:
    /// <list type="number">
    ///   <item>Always places the validated <paramref name="primaryPluginDllPath"/> first.</item>
    ///   <item>Appends all other enabled registered entries whose <c>.dll</c> exists on disk, deduplicating by normalized path and <c>pluginId</c> (case-insensitive).</item>
    ///   <item>Skips any secondary entry whose <c>defaultPort</c> collides with <paramref name="primaryPort"/> or an earlier included plugin's port, logging a warning instead of failing the launch.</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<string> ResolveLaunchPluginDllPaths(
        string primaryPluginDllPath,
        string? baseDirectoryOverride = null,
        int? primaryPort = null,
        IBridgeLogger? logger = null)
    {
        EnsureWindowsSupported();
        var normalizedPrimary = ValidateAndNormalizeDllPath(primaryPluginDllPath, nameof(primaryPluginDllPath));
        ValidateOptionalPort(primaryPort, nameof(primaryPort));

        var log = logger ?? StaticBridgeLoggerAdapter.Instance;
        var registryPath = ResolveRegistryFilePath(baseDirectoryOverride);
        var entries = ReadValidatedEntriesNoLock(registryPath, log);

        var resolvedPaths = new List<string>(entries.Count + 1) { normalizedPrimary };
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { normalizedPrimary };
        var seenPluginIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var claimedPorts = new Dictionary<int, string>();

        if (primaryPort.HasValue)
        {
            claimedPorts[primaryPort.Value] = $"primary plugin ('{normalizedPrimary}')";
        }

        // Identify the primary plugin in the registry (if registered) before evaluating secondaries so its
        // pluginId and fallback defaultPort always take precedence regardless of registration order.
        foreach (var entry in entries)
        {
            if (string.Equals(entry.DllPath, normalizedPrimary, StringComparison.OrdinalIgnoreCase))
            {
                seenPluginIds.Add(entry.PluginId);
                if (!primaryPort.HasValue && entry.DefaultPort.HasValue)
                {
                    claimedPorts.TryAdd(entry.DefaultPort.Value, $"primary plugin '{entry.PluginId}'");
                }
            }
        }

        foreach (var entry in entries)
        {
            if (string.Equals(entry.DllPath, normalizedPrimary, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!entry.Enabled)
            {
                continue;
            }

            if (seenPluginIds.Contains(entry.PluginId) || seenPaths.Contains(entry.DllPath))
            {
                continue;
            }

            if (!File.Exists(entry.DllPath))
            {
                continue;
            }

            if (entry.DefaultPort.HasValue)
            {
                var candidatePort = entry.DefaultPort.Value;
                if (claimedPorts.TryGetValue(candidatePort, out var existingOwner))
                {
                    log.Warn(
                        LogCategory,
                        $"Skipping co-launch plugin '{entry.PluginId}' ('{entry.DllPath}') because its defaultPort {candidatePort} collides with {existingOwner}.");
                    continue;
                }

                claimedPorts[candidatePort] = $"plugin '{entry.PluginId}'";
            }

            seenPluginIds.Add(entry.PluginId);
            seenPaths.Add(entry.DllPath);
            resolvedPaths.Add(entry.DllPath);
        }

        return resolvedPaths;
    }

    /// <summary>
    /// Validates every path in <paramref name="dllPaths"/> (deduplicating normalized paths case-insensitively) and
    /// returns the quoted Space Engineers 2 CLI argument <c>"-plugins:&lt;dll1&gt;;&lt;dll2&gt;;..."</c> ready for
    /// <c>ProcessStartInfo.Arguments</c>.
    /// </summary>
    public static string FormatSe2PluginsArgument(IEnumerable<string> dllPaths)
    {
        ArgumentNullException.ThrowIfNull(dllPaths);

        var normalizedPaths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawPath in dllPaths)
        {
            var normalized = ValidateAndNormalizeDllPath(rawPath, nameof(dllPaths));
            if (seen.Add(normalized))
            {
                normalizedPaths.Add(normalized);
            }
        }

        if (normalizedPaths.Count == 0)
        {
            throw new ArgumentException("At least one valid plugin DLL path is required to format the SE2 -plugins: switch.", nameof(dllPaths));
        }

        return $"\"-plugins:{string.Join(';', normalizedPaths)}\"";
    }

    private static BridgeRegisteredPlugin ToPublicModel(ValidatedRegistryEntry entry) =>
        new(
            PluginId: entry.PluginId,
            AppName: entry.AppName,
            DllPath: entry.DllPath,
            DefaultPort: entry.DefaultPort,
            Enabled: entry.Enabled,
            UpdatedUtc: entry.UpdatedUtc,
            DllExists: File.Exists(entry.DllPath));

    private static int FindIndexByPluginId(List<ValidatedRegistryEntry> entries, string pluginId)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static string ValidatePluginId(string pluginId, string paramName)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            throw new ArgumentException("Plugin ID must not be null or whitespace.", paramName);
        }

        var trimmed = pluginId.Trim();
        if (trimmed.Length > MaxPluginIdLength)
        {
            throw new ArgumentException($"Plugin ID must not exceed {MaxPluginIdLength} characters.", paramName);
        }

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || ch is ';' or '"')
            {
                throw new ArgumentException("Plugin ID must not contain control characters, ';', or '\"'.", paramName);
            }
        }

        return trimmed;
    }

    private static string ValidateAppName(string appName, string paramName)
    {
        if (string.IsNullOrWhiteSpace(appName))
        {
            throw new ArgumentException("Application name must not be null or whitespace.", paramName);
        }

        var trimmed = appName.Trim();
        if (trimmed.Length > MaxAppNameLength)
        {
            throw new ArgumentException($"Application name must not exceed {MaxAppNameLength} characters.", paramName);
        }

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
            {
                throw new ArgumentException("Application name must not contain control characters.", paramName);
            }
        }

        return trimmed;
    }

    private static void ValidateOptionalPort(int? port, string paramName)
    {
        if (port.HasValue && port.Value is <= 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(paramName, "Port must be between 1 and 65535 when specified.");
        }
    }

    private static bool IsAsciiDriveLetter(char ch) =>
        ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');

    private static void EnsureWindowsSupported()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("SE2-ProtoBridge-Core protects the plugin registry with Windows ACLs and named mutexes and supports Windows only.");
        }
    }

    private static T ExecuteWithRegistryMutex<T>(IBridgeLogger logger, Func<T> action)
    {
        EnsureWindowsSupported();

        using var mutex = new Mutex(initiallyOwned: false, RegistryMutexName);
        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(MutexAcquireTimeout);
            }
            catch (AbandonedMutexException ex)
            {
                acquired = true;
                logger.Warn(LogCategory, $"Recovered abandoned plugin registry mutex '{RegistryMutexName}'.", ex);
            }

            if (!acquired)
            {
                throw new TimeoutException($"Timed out waiting for plugin registry mutex '{RegistryMutexName}'.");
            }

            return action();
        }
        finally
        {
            if (acquired)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch (ApplicationException ex)
                {
                    logger.Warn(LogCategory, $"Failed releasing plugin registry mutex '{RegistryMutexName}'.", ex);
                }
            }
        }
    }

    private static List<ValidatedRegistryEntry> ReadValidatedEntriesNoLock(string registryPath, IBridgeLogger logger)
    {
        if (!File.Exists(registryPath))
        {
            return [];
        }

        byte[]? rawBytes = null;
        var rejectedOversizedOrInvalid = false;

        try
        {
            BridgeFileHelpers.RetryOnContention(() =>
            {
                if (!File.Exists(registryPath))
                {
                    rawBytes = null;
                    return;
                }

                var fileInfo = new FileInfo(registryPath);
                if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    logger.Warn(LogCategory, $"Ignoring plugin registry file '{registryPath}' because it is a reparse point.");
                    rejectedOversizedOrInvalid = true;
                    return;
                }

                using var stream = new FileStream(
                    registryPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                var length = stream.Length;
                if (length <= 0 || length > MaxRegistryFileBytes)
                {
                    logger.Warn(
                        LogCategory,
                        $"Ignoring plugin registry file '{registryPath}' because its size ({length} bytes) is outside 1..{MaxRegistryFileBytes} bytes.");
                    rejectedOversizedOrInvalid = true;
                    return;
                }

                var buffer = new byte[(int)length];
                stream.ReadExactly(buffer);
                rawBytes = buffer;
            });
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.Warn(LogCategory, $"Failed reading plugin registry file '{registryPath}'; recovering with an empty list.", ex);
            return [];
        }

        if (rejectedOversizedOrInvalid || rawBytes is null)
        {
            return [];
        }

        RegistryDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<RegistryDocument>(rawBytes, RegistryJsonOptions);
        }
        catch (JsonException ex)
        {
            logger.Warn(LogCategory, $"Ignoring malformed JSON in plugin registry file '{registryPath}'.", ex);
            return [];
        }

        if (document is null)
        {
            logger.Warn(LogCategory, $"Ignoring null JSON document in plugin registry file '{registryPath}'.");
            return [];
        }

        if (document.SchemaVersion != CurrentSchemaVersion)
        {
            logger.Warn(
                LogCategory,
                $"Ignoring plugin registry file '{registryPath}' with unsupported schemaVersion {document.SchemaVersion} (expected {CurrentSchemaVersion}).");
            return [];
        }

        if (document.Plugins is null || document.Plugins.Count == 0)
        {
            return [];
        }

        var validated = new List<ValidatedRegistryEntry>(document.Plugins.Count);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in document.Plugins)
        {
            if (raw is null)
            {
                continue;
            }

            try
            {
                var cleanId = ValidatePluginId(raw.PluginId ?? string.Empty, nameof(raw.PluginId));
                var cleanAppName = ValidateAppName(raw.AppName ?? string.Empty, nameof(raw.AppName));
                var normalizedDll = ValidateAndNormalizeDllPath(raw.DllPath ?? string.Empty, nameof(raw.DllPath));
                ValidateOptionalPort(raw.DefaultPort, nameof(raw.DefaultPort));

                if (!seenIds.Add(cleanId))
                {
                    logger.Warn(LogCategory, $"Skipping duplicate pluginId '{cleanId}' in '{registryPath}'.");
                    continue;
                }

                validated.Add(new ValidatedRegistryEntry(
                    cleanId,
                    cleanAppName,
                    normalizedDll,
                    raw.DefaultPort,
                    raw.Enabled,
                    raw.UpdatedUtc == default ? DateTimeOffset.UtcNow : raw.UpdatedUtc));
            }
            catch (ArgumentException ex)
            {
                logger.Warn(
                    LogCategory,
                    $"Skipping invalid plugin entry '{raw.PluginId ?? "<null>"}' in '{registryPath}': {ex.Message}");
            }
        }

        return validated;
    }

    private static void WriteRegistryEntriesNoLock(string registryPath, List<ValidatedRegistryEntry> entries)
    {
        EnsureWindowsSupported();

        var dtoPlugins = new List<RegistryPluginEntry>(entries.Count);
        foreach (var entry in entries)
        {
            dtoPlugins.Add(new RegistryPluginEntry
            {
                PluginId = entry.PluginId,
                AppName = entry.AppName,
                DllPath = entry.DllPath,
                DefaultPort = entry.DefaultPort,
                Enabled = entry.Enabled,
                UpdatedUtc = entry.UpdatedUtc
            });
        }

        var document = new RegistryDocument
        {
            SchemaVersion = CurrentSchemaVersion,
            Plugins = dtoPlugins
        };

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(document, RegistryJsonOptions);
        if (jsonBytes.Length > MaxRegistryFileBytes)
        {
            throw new InvalidOperationException(
                $"Serialized plugin registry ({jsonBytes.Length} bytes) exceeds maximum allowed size of {MaxRegistryFileBytes} bytes.");
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("SE2-ProtoBridge-Core protects the plugin registry with Windows ACLs and named mutexes and supports Windows only.");
        }

        WriteProtectedRegistryAtomicWindows(registryPath, jsonBytes);
    }

    [SupportedOSPlatform("windows")]
    private static void WriteProtectedRegistryAtomicWindows(string targetPath, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(targetPath)
                  ?? throw new ArgumentException("Registry file path must include a parent directory.", nameof(targetPath));

        EnsureProtectedDirectoryWindows(dir);

        if (File.Exists(targetPath))
        {
            var existingInfo = new FileInfo(targetPath);
            if ((existingInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException($"Refusing to overwrite reparse point at '{targetPath}'.");
            }
        }

        var tmpPath = Path.Combine(dir, $"{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var fileSecurity = CreateUserOnlyFileSecurity();
            using (var stream = new FileInfo(tmpPath).Create(
                       FileMode.CreateNew,
                       FileSystemRights.Write | FileSystemRights.ReadPermissions | FileSystemRights.ChangePermissions,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.None,
                       fileSecurity))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            BridgeFileHelpers.RetryOnContention(() => File.Move(tmpPath, targetPath, overwrite: true));

            // Replacing an existing file must not retain a weaker DACL from the previous target file.
            BridgeFileHelpers.RetryOnContention(() => new FileInfo(targetPath).SetAccessControl(CreateUserOnlyFileSecurity()));
        }
        catch
        {
            DeleteBestEffort(tmpPath);
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void EnsureProtectedDirectoryWindows(string directoryPath)
    {
        var dirSecurity = CreateUserOnlyDirectorySecurity();
        var dirInfo = new DirectoryInfo(directoryPath);
        if (!dirInfo.Exists)
        {
            BridgeFileHelpers.RetryOnContention(() => dirInfo.Create(dirSecurity));
        }

        BridgeFileHelpers.RetryOnContention(() => new DirectoryInfo(directoryPath).SetAccessControl(dirSecurity));
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity CreateUserOnlyFileSecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User
                   ?? throw new InvalidOperationException("Unable to resolve the current Windows user SID for the protected plugin registry ACL.");

        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }

    [SupportedOSPlatform("windows")]
    private static DirectorySecurity CreateUserOnlyDirectorySecurity()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User
                   ?? throw new InvalidOperationException("Unable to resolve the current Windows user SID for the protected plugin registry directory ACL.");

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            user,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    private static void DeleteBestEffort(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record ValidatedRegistryEntry(
        string PluginId,
        string AppName,
        string DllPath,
        int? DefaultPort,
        bool Enabled,
        DateTimeOffset UpdatedUtc);

    private sealed class RegistryDocument
    {
        public int SchemaVersion { get; init; }

        public List<RegistryPluginEntry>? Plugins { get; init; }
    }

    private sealed class RegistryPluginEntry
    {
        public string? PluginId { get; init; }

        public string? AppName { get; init; }

        public string? DllPath { get; init; }

        public int? DefaultPort { get; init; }

        public bool Enabled { get; init; } = true;

        public DateTimeOffset UpdatedUtc { get; init; }
    }
}
