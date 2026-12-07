namespace SE2ProtoBridgeCore;

using System;
using System.IO;
using System.Threading;

/// <summary>
/// Atomic file persistence and contention-retry helpers shared across HTTP and token storage.
/// </summary>
internal static class BridgeFileHelpers
{
    public static void WriteBytesAtomic(string targetPath, byte[] bytes, IBridgeLogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(bytes);

        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(
                       tmp,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       bufferSize: 4096,
                       FileOptions.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            RetryOnContention(() => File.Move(tmp, targetPath, overwrite: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            (logger ?? StaticBridgeLoggerAdapter.Instance).Warn("BridgeFileHelpers", $"Failed writing atomic file '{targetPath}'.", ex);
            DeleteBestEffort(tmp);
            throw;
        }
        catch
        {
            DeleteBestEffort(tmp);
            throw;
        }
    }

    /// <summary>Two instances replacing the same file (or an indexer holding it) can collide briefly; retry instead of failing.</summary>
    public static void RetryOnContention(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        const int attempts = 10;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < attempts)
            {
                Thread.Sleep(20 * attempt);
            }
        }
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
}
