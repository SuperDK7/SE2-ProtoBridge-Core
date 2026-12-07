namespace SE2ProtoBridgeCore.Tests;

/// <summary>
/// BridgeDiagnosticsLogger is process-global static state, so every test that reconfigures it
/// (or asserts on its output) lives in this single non-parallel collection.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LoggerTestGroup
{
    public const string Name = "BridgeDiagnosticsLogger";
}
