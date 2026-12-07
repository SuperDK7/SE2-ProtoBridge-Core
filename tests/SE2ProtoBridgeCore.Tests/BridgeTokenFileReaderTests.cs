namespace SE2ProtoBridgeCore.Tests;

using System;
using System.IO;
using SE2ProtoBridgeCore;

/// <summary>
/// Token-file reader guards (size cap, printable ASCII, and non-empty validation).
/// </summary>
public sealed class BridgeTokenFileReaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SE2PB_tok_" + Guid.NewGuid().ToString("N"));
    private readonly BridgeCoreOptions _options;

    public BridgeTokenFileReaderTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new BridgeCoreOptions { BaseDirectoryOverride = _dir };
    }

    private void Write(string content) => File.WriteAllText(_options.ResolveSessionTokenFilePath(), content);

    [Fact]
    public void ReturnsNull_WhenFileMissing() => Assert.Null(BridgeTokenStore.TryReadSessionToken(_options));

    [Fact]
    public void ReturnsNull_WhenEmptyOrWhitespaceOnly()
    {
        Write(string.Empty);
        Assert.Null(BridgeTokenStore.TryReadSessionToken(_options));
        Write("   \r\n  ");
        Assert.Null(BridgeTokenStore.TryReadSessionToken(_options));
    }

    [Fact]
    public void ReturnsNull_WhenLargerThan4096Bytes()
    {
        Write(new string('a', 5000));
        Assert.Null(BridgeTokenStore.TryReadSessionToken(_options));
    }

    [Fact]
    public void Accepts_ExactlyAtTheLimit()
    {
        Write(new string('a', 4096));
        Assert.Equal(new string('a', 4096), BridgeTokenStore.TryReadSessionToken(_options));
    }

    [Theory]
    [InlineData("abc def")]
    [InlineData("abc\u0001def")]
    [InlineData("abc\u00e9def")]
    public void ReturnsNull_WhenTokenHasNonPrintableOrWhitespace(string content)
    {
        Write(content);
        Assert.Null(BridgeTokenStore.TryReadSessionToken(_options));
    }

    [Fact]
    public void TrimsSurroundingWhitespace()
    {
        Write("  deadbeef0123456789abcdef  \r\n");
        Assert.Equal("deadbeef0123456789abcdef", BridgeTokenStore.TryReadSessionToken(_options));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }
}
