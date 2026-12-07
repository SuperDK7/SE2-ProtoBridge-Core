namespace SE2ProtoBridgeCore.Tests;

using System;
using System.IO;
using SE2ProtoBridgeCore;

[Collection(LoggerTestGroup.Name)]
public sealed class BridgeDiagnosticsLoggerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _previousLogPath;

    public BridgeDiagnosticsLoggerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "SE2ProtoBridgeLoggerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _previousLogPath = BridgeDiagnosticsLogger.CurrentLogPath;
    }

    [Fact]
    public void ConfigureAndWrite_CreatesLogFileAndExposesCurrentLogPath()
    {
        var options = new BridgeCoreOptions
        {
            AppDataFolderName = "TestLogApp",
            LogFileName = "test-bridge.log",
            BaseDirectoryOverride = _tempDir
        };

        BridgeDiagnosticsLogger.Configure(options);
        Assert.Equal(options.ResolveLogFilePath(), BridgeDiagnosticsLogger.CurrentLogPath);

        BridgeDiagnosticsLogger.Info("UnitTest", "Hello from SE2-ProtoBridge-Core");
        BridgeDiagnosticsLogger.Warn("UnitTest", "Sample warning");

        var content = File.ReadAllText(BridgeDiagnosticsLogger.CurrentLogPath);
        Assert.Contains("[INFO] [UnitTest] Hello from SE2-ProtoBridge-Core", content, StringComparison.Ordinal);
        Assert.Contains("[WARN] [UnitTest] Sample warning", content, StringComparison.Ordinal);
    }

    [Fact]
    public void Configure_ThrowsArgumentException_OnInvalidOptions()
    {
        Assert.Throws<ArgumentException>(() => BridgeDiagnosticsLogger.Configure(new BridgeCoreOptions { LogFileName = "..\\escape.log" }));
        Assert.Throws<ArgumentException>(() => BridgeDiagnosticsLogger.Configure(new BridgeCoreOptions { AppDataFolderName = "NUL" }));
    }

    public void Dispose()
    {
        BridgeDiagnosticsLogger.ConfigurePath(_previousLogPath);
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }
}
