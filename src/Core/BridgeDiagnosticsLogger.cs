namespace SE2ProtoBridgeCore;

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

internal interface IBridgeLogger
{
    void Info(string category, string message);

    void Warn(string category, string message, Exception? exception = null);

    void Error(string category, string message, Exception? exception = null);
}

internal sealed class StaticBridgeLoggerAdapter : IBridgeLogger
{
    public static readonly StaticBridgeLoggerAdapter Instance = new();

    private StaticBridgeLoggerAdapter()
    {
    }

    public void Info(string category, string message) => BridgeDiagnosticsLogger.Info(category, message);

    public void Warn(string category, string message, Exception? exception = null) =>
        BridgeDiagnosticsLogger.Warn(category, message, exception);

    public void Error(string category, string message, Exception? exception = null) =>
        BridgeDiagnosticsLogger.Error(category, message, exception);
}

/// <summary>
/// Lightweight, zero-dependency rolling diagnostic logger for isolated SE2 companion bridge plugins.
/// Emits entries to <see cref="Trace"/> and a size-rotated UTF-8 log file under
/// <c>%LocalAppData%\&lt;AppDataFolderName&gt;\logs\&lt;LogFileName&gt;</c>. Never throws into Space Engineers 2.
/// </summary>
internal static class BridgeDiagnosticsLogger
{
    private const long MaxLogFileBytes = 2 * 1024 * 1024;
    private static readonly Lock WriteLock = new();
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static string _logFilePath = new BridgeCoreOptions().ResolveLogFilePath();

    public static string CurrentLogPath
    {
        get
        {
            lock (WriteLock)
            {
                return _logFilePath;
            }
        }
    }

    public static void Configure(BridgeCoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        ConfigurePath(options.ResolveLogFilePath());
    }

    public static void ConfigurePath(string logFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logFilePath);
        lock (WriteLock)
        {
            _logFilePath = Path.GetFullPath(logFilePath);
        }
    }

    public static void Info(string category, string message) =>
        WriteEntry("INFO", category, message, null);

    public static void Warn(string category, string message, Exception? exception = null) =>
        WriteEntry("WARN", category, message, exception);

    public static void Error(string category, string message, Exception? exception = null) =>
        WriteEntry("ERROR", category, message, exception);

    private static void WriteEntry(string level, string category, string message, Exception? exception)
    {
        var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
        var cleanCategory = string.IsNullOrWhiteSpace(category) ? "SE2Bridge" : category.Trim();

        var sb = new StringBuilder(256);
        sb.Append('[').Append(timestamp).Append("] [").Append(level).Append("] [")
          .Append(cleanCategory).Append("] ").AppendLine(message ?? string.Empty);

        if (exception is not null)
        {
            sb.AppendLine(exception.ToString());
        }

        var payload = sb.ToString();
        try
        {
            if (string.Equals(level, "ERROR", StringComparison.Ordinal))
            {
                Trace.TraceError("{0}", payload);
            }
            else if (string.Equals(level, "WARN", StringComparison.Ordinal))
            {
                Trace.TraceWarning("{0}", payload);
            }
            else
            {
                Trace.TraceInformation("{0}", payload);
            }
        }
        catch
        {
            // A faulty TraceListener must never throw into Space Engineers 2.
        }

        try
        {
            lock (WriteLock)
            {
                var dir = Path.GetDirectoryName(_logFilePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                RotateIfOversized_NoLock(_logFilePath);
                File.AppendAllText(_logFilePath, payload, Utf8NoBom);
            }
        }
        catch
        {
            // Diagnostic logging must never throw into Space Engineers 2.
        }
    }

    private static void RotateIfOversized_NoLock(string logFilePath)
    {
        try
        {
            if (!File.Exists(logFilePath))
            {
                return;
            }

            var info = new FileInfo(logFilePath);
            if (info.Length < MaxLogFileBytes)
            {
                return;
            }

            File.Move(logFilePath, logFilePath + ".bak", overwrite: true);
        }
        catch
        {
            // Ignore transient rotation errors.
        }
    }
}
