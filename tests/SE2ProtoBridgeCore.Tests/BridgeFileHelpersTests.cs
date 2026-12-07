namespace SE2ProtoBridgeCore.Tests;

using System;
using System.IO;
using System.Text;
using SE2ProtoBridgeCore;

public sealed class BridgeFileHelpersTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SE2PB_files_" + Guid.NewGuid().ToString("N"));

    public BridgeFileHelpersTests()
    {
        Directory.CreateDirectory(_dir);
    }

    [Fact]
    public void WriteBytesAtomic_CreatesParentDirectory_WritesExactBytes_AndLeavesNoTempFiles()
    {
        var nestedDir = Path.Combine(_dir, "nested", "sub");
        var targetPath = Path.Combine(nestedDir, "data.bin");
        var payload = Encoding.UTF8.GetBytes("hello-atomic-world");

        BridgeFileHelpers.WriteBytesAtomic(targetPath, payload);

        Assert.True(File.Exists(targetPath));
        Assert.Equal(payload, File.ReadAllBytes(targetPath));
        Assert.Empty(Directory.GetFiles(nestedDir, "*.tmp"));
    }

    [Fact]
    public void WriteBytesAtomic_OverwritesExistingFileAtomically()
    {
        var targetPath = Path.Combine(_dir, "replace.bin");
        BridgeFileHelpers.WriteBytesAtomic(targetPath, [1, 2, 3, 4]);
        BridgeFileHelpers.WriteBytesAtomic(targetPath, [9, 8]);

        Assert.Equal(new byte[] { 9, 8 }, File.ReadAllBytes(targetPath));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void BridgeHttpWireProtocol_WriteBytesAtomic_ForwardsToHelper()
    {
        var targetPath = Path.Combine(_dir, "wire.bin");
        var payload = new byte[] { 42, 43, 44 };

        BridgeHttpWireProtocol.WriteBytesAtomic(targetPath, payload);

        Assert.Equal(payload, File.ReadAllBytes(targetPath));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void WriteBytesAtomic_ValidatesArguments()
    {
        Assert.ThrowsAny<ArgumentException>(() => BridgeFileHelpers.WriteBytesAtomic(" ", [1]));
        Assert.Throws<ArgumentNullException>(() => BridgeFileHelpers.WriteBytesAtomic(Path.Combine(_dir, "x.bin"), null!));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }
}
