namespace SE2ProtoBridgeCore;

/// <summary>
/// Version of the SE2-ProtoBridge-Core source kit that was compiled into the consuming plugin.
/// Surface it in <c>/health</c> so a desktop app can tell which kit revision a running game has loaded.
/// Keep in sync with <c>CHANGELOG.md</c>.
/// </summary>
internal static class BridgeCoreInfo
{
    public const string Version = "2.0.0";
}
