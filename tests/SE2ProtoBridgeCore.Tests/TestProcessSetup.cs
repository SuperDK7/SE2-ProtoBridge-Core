namespace SE2ProtoBridgeCore.Tests;

using System;
using System.IO;
using System.Runtime.CompilerServices;
using SE2ProtoBridgeCore;

internal static class TestProcessSetup
{
    internal static readonly string DefaultTestLogPath = Path.Combine(
        Path.GetTempPath(),
        $"SE2ProtoBridgeTests_{Environment.ProcessId}_{Guid.NewGuid():N}",
        "bridge.log");

#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize()
    {
        BridgeDiagnosticsLogger.ConfigurePath(DefaultTestLogPath);
    }
}
