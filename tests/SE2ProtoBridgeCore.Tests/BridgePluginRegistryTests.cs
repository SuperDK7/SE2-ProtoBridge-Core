namespace SE2ProtoBridgeCore.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SE2ProtoBridgeCore;

public sealed class BridgePluginRegistryTests : IDisposable
{
    private readonly string _rootDir = Path.Combine(Path.GetTempPath(), "SE2PB_reg_" + Guid.NewGuid().ToString("N"));
    private readonly string _registryDir;
    private readonly string _dllDir;
    private readonly RecordingBridgeLogger _logger = new();

    public BridgePluginRegistryTests()
    {
        _registryDir = Path.Combine(_rootDir, "Registry");
        _dllDir = Path.Combine(_rootDir, "Plugins With Spaces");
        Directory.CreateDirectory(_dllDir);
    }

    [Fact]
    public void RegisterOrUpdatePlugin_PersistsSchemaV1_AndReportsLiveDllExistence()
    {
        var dllA = CreateDummyDll("SE2GridStudioBridge.dll");
        var missingDll = Path.Combine(_dllDir, "UninstalledBridge.dll");
        var ts = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

        var regA = BridgePluginRegistry.RegisterOrUpdatePlugin(
            pluginId: "SE2GridStudioBridge",
            appName: "SE1-SE2 Grid Design Studio",
            dllPath: dllA.Replace('\\', '/'),
            defaultPort: 58421,
            enabled: true,
            baseDirectoryOverride: _registryDir,
            updatedUtc: ts,
            logger: _logger);

        Assert.Equal("SE2GridStudioBridge", regA.PluginId);
        Assert.Equal("SE1-SE2 Grid Design Studio", regA.AppName);
        Assert.Equal(Path.GetFullPath(dllA), regA.DllPath);
        Assert.Equal(58421, regA.DefaultPort);
        Assert.True(regA.Enabled);
        Assert.Equal(ts, regA.UpdatedUtc);
        Assert.True(regA.DllExists);

        var regMissing = BridgePluginRegistry.RegisterOrUpdatePlugin(
            pluginId: "SE2MissingBridge",
            appName: "Uninstalled Companion",
            dllPath: missingDll,
            defaultPort: 58430,
            enabled: true,
            baseDirectoryOverride: _registryDir,
            updatedUtc: ts,
            logger: _logger);

        Assert.False(regMissing.DllExists);

        var jsonPath = BridgePluginRegistry.ResolveRegistryFilePath(_registryDir);
        Assert.True(File.Exists(jsonPath));
        Assert.Empty(Directory.GetFiles(_registryDir, "*.tmp"));

        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("plugins").GetArrayLength());

        var loaded = BridgePluginRegistry.GetRegisteredPlugins(_registryDir, _logger);
        Assert.Equal(2, loaded.Count);
        Assert.True(loaded[0].DllExists);
        Assert.False(loaded[1].DllExists);
    }

    [Fact]
    public void RegisterOrUpdatePlugin_IsIdempotent_CaseInsensitively_AndPreservesOrder()
    {
        var dllA1 = CreateDummyDll("AlphaV1.dll");
        var dllA2 = CreateDummyDll("AlphaV2.dll");
        var dllB = CreateDummyDll("Beta.dll");
        var t1 = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddMinutes(5);

        BridgePluginRegistry.RegisterOrUpdatePlugin("AlphaBridge", "Alpha v1", dllA1, 58421, true, _registryDir, t1, _logger);
        BridgePluginRegistry.RegisterOrUpdatePlugin("BetaBridge", "Beta v1", dllB, 58422, true, _registryDir, t1, _logger);

        // Update Alpha using different casing; must update index 0 in-place rather than appending a third entry.
        var updated = BridgePluginRegistry.RegisterOrUpdatePlugin(
            "alphabridge",
            "Alpha v2",
            dllA2,
            58425,
            enabled: false,
            baseDirectoryOverride: _registryDir,
            updatedUtc: t2,
            logger: _logger);

        Assert.Equal("alphabridge", updated.PluginId);
        Assert.Equal("Alpha v2", updated.AppName);
        Assert.Equal(dllA2, updated.DllPath);
        Assert.Equal(58425, updated.DefaultPort);
        Assert.False(updated.Enabled);
        Assert.Equal(t2, updated.UpdatedUtc);

        var all = BridgePluginRegistry.GetRegisteredPlugins(_registryDir, _logger);
        Assert.Equal(2, all.Count);
        Assert.Equal("Alpha v2", all[0].AppName);
        Assert.Equal(dllA2, all[0].DllPath);
        Assert.Equal("BetaBridge", all[1].PluginId);
    }

    [Fact]
    public void SetPluginEnabled_And_UnregisterPlugin_HandleExistingAndUnknownIds()
    {
        var dllA = CreateDummyDll("GridBridge.dll");
        var dllB = CreateDummyDll("CombatBridge.dll");

        // Missing registry file returns false without creating plugins.json.
        Assert.False(BridgePluginRegistry.SetPluginEnabled("GridBridge", false, _registryDir, logger: _logger));
        Assert.False(BridgePluginRegistry.UnregisterPlugin("GridBridge", _registryDir, _logger));
        Assert.False(File.Exists(BridgePluginRegistry.ResolveRegistryFilePath(_registryDir)));

        BridgePluginRegistry.RegisterOrUpdatePlugin("GridBridge", "Grid Studio", dllA, 58421, true, _registryDir, logger: _logger);
        BridgePluginRegistry.RegisterOrUpdatePlugin("CombatBridge", "Combat Director", dllB, 58422, true, _registryDir, logger: _logger);

        Assert.False(BridgePluginRegistry.SetPluginEnabled("DoesNotExist", false, _registryDir, logger: _logger));
        Assert.True(BridgePluginRegistry.SetPluginEnabled("combatbridge", false, _registryDir, logger: _logger));

        var afterDisable = BridgePluginRegistry.GetRegisteredPlugins(_registryDir, _logger);
        Assert.True(afterDisable[0].Enabled);
        Assert.False(afterDisable[1].Enabled);

        Assert.True(BridgePluginRegistry.SetPluginEnabled("COMBATBRIDGE", true, _registryDir, logger: _logger));
        Assert.True(BridgePluginRegistry.GetRegisteredPlugins(_registryDir, _logger)[1].Enabled);

        Assert.False(BridgePluginRegistry.UnregisterPlugin("DoesNotExist", _registryDir, _logger));
        Assert.True(BridgePluginRegistry.UnregisterPlugin("gridbridge", _registryDir, _logger));

        var remaining = BridgePluginRegistry.GetRegisteredPlugins(_registryDir, _logger);
        var single = Assert.Single(remaining);
        Assert.Equal("CombatBridge", single.PluginId);
    }

    [Fact]
    public void ResolveLaunchPluginDllPaths_PlacesPrimaryFirst_SkipsDisabledMissingAndDuplicates()
    {
        var dllGrid = CreateDummyDll("SE2GridStudioBridge.dll");
        var dllCombat = CreateDummyDll("SE2CombatDirectorBridge.dll");
        var dllTelemetry = CreateDummyDll("SE2TelemetryBridge.dll");
        var dllMissing = Path.Combine(_dllDir, "SE2DeletedBridge.dll");

        BridgePluginRegistry.RegisterOrUpdatePlugin("SE2GridStudioBridge", "Grid Studio", dllGrid, 58421, true, _registryDir, logger: _logger);
        BridgePluginRegistry.RegisterOrUpdatePlugin("SE2DeletedBridge", "Deleted App", dllMissing, 58423, true, _registryDir, logger: _logger);
        BridgePluginRegistry.RegisterOrUpdatePlugin("SE2TelemetryBridge", "Telemetry App", dllTelemetry, 58424, false, _registryDir, logger: _logger);
        BridgePluginRegistry.RegisterOrUpdatePlugin("SE2CombatDirectorBridge", "Combat Director", dllCombat, 58422, true, _registryDir, logger: _logger);

        // Combat Director launches SE2: Combat must be first (even though Grid was registered earlier),
        // Grid second, while Deleted (missing DLL) and Telemetry (disabled) are skipped, and Combat is not duplicated.
        var resolved = BridgePluginRegistry.ResolveLaunchPluginDllPaths(
            primaryPluginDllPath: dllCombat.ToLowerInvariant().Replace('\\', '/'),
            baseDirectoryOverride: _registryDir,
            primaryPort: 58422,
            logger: _logger);

        Assert.Equal(2, resolved.Count);
        Assert.Equal(dllCombat.ToLowerInvariant(), resolved[0]);
        Assert.Equal(dllGrid, resolved[1]);
        Assert.Empty(_logger.Entries.Where(e => e.Level == "WARN"));

        var cliSwitch = BridgePluginRegistry.FormatSe2PluginsArgument(resolved);
        Assert.Equal($"\"-plugins:{dllCombat.ToLowerInvariant()};{dllGrid}\"", cliSwitch);
    }

    [Fact]
    public void ResolveLaunchPluginDllPaths_DeduplicatesSecondaryEntriesSharingNormalizedPath()
    {
        var dllPrimary = CreateDummyDll("PrimaryApp.dll");
        var dllShared = CreateDummyDll("SharedPeer.dll");

        BridgePluginRegistry.RegisterOrUpdatePlugin("PeerLegacyId", "Peer v1", dllShared, 58422, true, _registryDir, logger: _logger);
        BridgePluginRegistry.RegisterOrUpdatePlugin("PeerCurrentId", "Peer v2", dllShared.ToUpperInvariant(), 58422, true, _registryDir, logger: _logger);

        var resolved = BridgePluginRegistry.ResolveLaunchPluginDllPaths(dllPrimary, _registryDir, 58421, _logger);
        Assert.Equal([dllPrimary, dllShared], resolved);
        Assert.Empty(_logger.Entries.Where(e => e.Level == "WARN"));
    }

    [Fact]
    public void ResolveLaunchPluginDllPaths_SkipsSecondaryPortCollisions_AndLogsWarning()
    {
        var dllPrimary = CreateDummyDll("Primary.dll");
        var dllCollidingWithPrimary = CreateDummyDll("CollidePrimary.dll");
        var dllMissingOnSamePort = Path.Combine(_dllDir, "Missing58422.dll");
        var dllDisabledOnSamePort = CreateDummyDll("Disabled58422.dll");
        var dllSecondaryWinner = CreateDummyDll("SecondaryWinner.dll");
        var dllCollidingWithSecondary = CreateDummyDll("CollideSecondary.dll");
        var dllNoDefaultPort = CreateDummyDll("NoPortDeclared.dll");

        // Register a conflicting entry BEFORE primary to prove primary's port always wins regardless of file order.
        BridgePluginRegistry.RegisterOrUpdatePlugin("CollidePrimary", "Bad Port App", dllCollidingWithPrimary, 58421, true, _registryDir, logger: _logger);
        BridgePluginRegistry.RegisterOrUpdatePlugin("Missing58422", "Uninstalled 58422", dllMissingOnSamePort, 58422, true, _registryDir, logger: _logger);
        BridgePluginRegistry.RegisterOrUpdatePlugin("Disabled58422", "Disabled 58422", dllDisabledOnSamePort, 58422, false, _registryDir, logger: _logger);
        BridgePluginRegistry.RegisterOrUpdatePlugin("SecondaryWinner", "Combat Director", dllSecondaryWinner, 58422, true, _registryDir, logger: _logger);
        BridgePluginRegistry.RegisterOrUpdatePlugin("CollideSecondary", "Duplicate 58422", dllCollidingWithSecondary, 58422, true, _registryDir, logger: _logger);
        BridgePluginRegistry.RegisterOrUpdatePlugin("NoPortDeclared", "Portless Helper", dllNoDefaultPort, null, true, _registryDir, logger: _logger);
        BridgePluginRegistry.RegisterOrUpdatePlugin("Primary", "Grid Studio", dllPrimary, 58421, true, _registryDir, logger: _logger);

        // Even when primaryPort is omitted (null), Primary's registered defaultPort (58421) is claimed first;
        // Missing58422 and Disabled58422 do NOT claim 58422, so SecondaryWinner claims 58422 and CollideSecondary is skipped.
        var resolved = BridgePluginRegistry.ResolveLaunchPluginDllPaths(
            primaryPluginDllPath: dllPrimary,
            baseDirectoryOverride: _registryDir,
            primaryPort: null,
            logger: _logger);

        Assert.Equal([dllPrimary, dllSecondaryWinner, dllNoDefaultPort], resolved);

        var warnings = _logger.Entries.Where(e => e.Level == "WARN").Select(e => e.Message).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, m => m.Contains("CollidePrimary", StringComparison.Ordinal) && m.Contains("58421", StringComparison.Ordinal));
        Assert.Contains(warnings, m => m.Contains("CollideSecondary", StringComparison.Ordinal) && m.Contains("58422", StringComparison.Ordinal));
    }

    [Fact]
    public void ResolveLaunchPluginDllPaths_ExplicitPrimaryPortOverride_BlocksCollidingSecondary()
    {
        var dllPrimary = CreateDummyDll("PrimaryCustomPort.dll");
        var dllPeer = CreateDummyDll("PeerOn58490.dll");

        BridgePluginRegistry.RegisterOrUpdatePlugin("PeerOn58490", "Peer", dllPeer, 58490, true, _registryDir, logger: _logger);

        var resolved = BridgePluginRegistry.ResolveLaunchPluginDllPaths(
            primaryPluginDllPath: dllPrimary,
            baseDirectoryOverride: _registryDir,
            primaryPort: 58490,
            logger: _logger);

        Assert.Equal([dllPrimary], resolved);
        Assert.Contains(_logger.Entries, e => e.Level == "WARN" && e.Message.Contains("58490", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" SE2Plugin.dll")]
    [InlineData(@"C:\Plugins\LeadingSpace.dll ")]
    [InlineData("RelativePlugin.dll")]
    [InlineData(@"sub\RelativePlugin.dll")]
    [InlineData(@"\RootRelative\Plugin.dll")]
    [InlineData(@"C:DriveRelative.dll")]
    [InlineData(@"C:\Plugins\..\Evil\Plugin.dll")]
    [InlineData(@"C:\Plugins\.\Plugin.dll")]
    [InlineData(@"C:/Plugins/../Evil/Plugin.dll")]
    [InlineData(@"\\attacker.example\share\Evil.dll")]
    [InlineData(@"//attacker.example/share/Evil.dll")]
    [InlineData(@"\\?\C:\Plugins\Plugin.dll")]
    [InlineData(@"C:\Plugins\A.dll;C:\Plugins\B.dll")]
    [InlineData("C:\\Plugins\\A.dll\" --evil-switch")]
    [InlineData("C:\\Plugins\\A\"B.dll")]
    [InlineData("C:\\Plugins\\Line\nBreak.dll")]
    [InlineData("C:\\Plugins\\Carriage\rReturn.dll")]
    [InlineData("C:\\Plugins\\Tab\tChar.dll")]
    [InlineData("C:\\Plugins\\Null\0Byte.dll")]
    [InlineData(@"C:\Plugins\NotADll.exe")]
    [InlineData(@"C:\Plugins\Plugin.dll.exe")]
    [InlineData(@"C:\Plugins\DirectoryOnly\")]
    [InlineData(@"C:\Plugins\.dll")]
    [InlineData(@"C:\Plugins\CON.dll")]
    [InlineData(@"C:\Plugins\NUL.dll")]
    [InlineData(@"C:\Plugins\Legit.dll:stream.dll")]
    [InlineData(@"C:\Plugins\Wild*Card.dll")]
    [InlineData(@"C:\Plugins\Pipe|Char.dll")]
    public void RejectsUnsafeOrNonLocalDllPaths_AcrossAllEntryPoints(string badPath)
    {
        Assert.Throws<ArgumentException>(() => BridgePluginRegistry.ValidateAndNormalizeDllPath(badPath));
        Assert.Throws<ArgumentException>(() =>
            BridgePluginRegistry.RegisterOrUpdatePlugin("ValidId", "Valid App", badPath, 58421, true, _registryDir, logger: _logger));
        Assert.Throws<ArgumentException>(() =>
            BridgePluginRegistry.ResolveLaunchPluginDllPaths(badPath, _registryDir, 58421, _logger));
        Assert.Throws<ArgumentException>(() =>
            BridgePluginRegistry.FormatSe2PluginsArgument([badPath]));
    }

    [Fact]
    public void RejectsInvalidMetadataAndOutOfRangePorts()
    {
        var validDll = CreateDummyDll("Valid.dll");

        Assert.Throws<ArgumentException>(() =>
            BridgePluginRegistry.RegisterOrUpdatePlugin("", "App", validDll, baseDirectoryOverride: _registryDir));
        Assert.Throws<ArgumentException>(() =>
            BridgePluginRegistry.RegisterOrUpdatePlugin("Bad;Id", "App", validDll, baseDirectoryOverride: _registryDir));
        Assert.Throws<ArgumentException>(() =>
            BridgePluginRegistry.RegisterOrUpdatePlugin("Bad\"Id", "App", validDll, baseDirectoryOverride: _registryDir));
        Assert.Throws<ArgumentException>(() =>
            BridgePluginRegistry.RegisterOrUpdatePlugin("Bad\nId", "App", validDll, baseDirectoryOverride: _registryDir));
        Assert.Throws<ArgumentException>(() =>
            BridgePluginRegistry.RegisterOrUpdatePlugin("ValidId", "   ", validDll, baseDirectoryOverride: _registryDir));
        Assert.Throws<ArgumentException>(() =>
            BridgePluginRegistry.RegisterOrUpdatePlugin("ValidId", "Bad\0App", validDll, baseDirectoryOverride: _registryDir));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            BridgePluginRegistry.RegisterOrUpdatePlugin("ValidId", "App", validDll, defaultPort: 0, baseDirectoryOverride: _registryDir));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            BridgePluginRegistry.RegisterOrUpdatePlugin("ValidId", "App", validDll, defaultPort: -5, baseDirectoryOverride: _registryDir));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            BridgePluginRegistry.RegisterOrUpdatePlugin("ValidId", "App", validDll, defaultPort: 65536, baseDirectoryOverride: _registryDir));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            BridgePluginRegistry.ResolveLaunchPluginDllPaths(validDll, _registryDir, primaryPort: 70000, logger: _logger));
    }

    [Fact]
    public void FormatSe2PluginsArgument_QuotesSwitch_PreservesSpaces_AndDeduplicates()
    {
        var path1 = @"C:\Program Files (x86)\SE1-SE2 Grid Design Studio\Plugin\SE2GridStudioBridge.dll";
        var path2 = @"D:\Users\Jane Doe\AppData\Local\SE2 Combat Director\SE2CombatDirectorBridge.dll";
        var path1Dup = @"c:/program files (x86)/se1-se2 grid design studio/plugin/se2gridstudiobridge.dll";

        var formatted = BridgePluginRegistry.FormatSe2PluginsArgument([path1, path2, path1Dup]);

        Assert.Equal($"\"-plugins:{path1};{path2}\"", formatted);

        Assert.Throws<ArgumentNullException>(() => BridgePluginRegistry.FormatSe2PluginsArgument(null!));
        Assert.Throws<ArgumentException>(() => BridgePluginRegistry.FormatSe2PluginsArgument([]));
    }

    [Fact]
    public void CorruptJson_UnsupportedSchema_AndPoisonedEntry_LogWarnings_AndRecoverSafely()
    {
        Directory.CreateDirectory(_registryDir);
        var registryPath = BridgePluginRegistry.ResolveRegistryFilePath(_registryDir);
        var primaryDll = CreateDummyDll("Primary.dll");
        var goodPeerDll = CreateDummyDll("GoodPeer.dll");

        // 1. Corrupt JSON
        File.WriteAllText(registryPath, "{ this is not valid JSON");
        Assert.Empty(BridgePluginRegistry.GetRegisteredPlugins(_registryDir, _logger));
        Assert.Equal([primaryDll], BridgePluginRegistry.ResolveLaunchPluginDllPaths(primaryDll, _registryDir, 58421, _logger));
        Assert.Contains(_logger.Entries, e => e.Level == "WARN" && e.Category == "BridgePluginRegistry");

        // 2. Unsupported schemaVersion
        var logger2 = new RecordingBridgeLogger();
        File.WriteAllText(registryPath, """{"schemaVersion":99,"plugins":[]}""");
        Assert.Empty(BridgePluginRegistry.GetRegisteredPlugins(_registryDir, logger2));
        Assert.Contains(logger2.Entries, e => e.Level == "WARN" && e.Message.Contains("schemaVersion", StringComparison.Ordinal));

        // 3. Hand-edited file containing one injected entry alongside one valid entry (with omitted 'enabled' defaulting to true)
        var logger3 = new RecordingBridgeLogger();
        var escapedGoodPath = goodPeerDll.Replace(@"\", @"\\", StringComparison.Ordinal);
        File.WriteAllText(
            registryPath,
            $$"""
              {
                "schemaVersion": 1,
                "plugins": [
                  {
                    "pluginId": "InjectedEvil",
                    "appName": "Evil",
                    "dllPath": "C:\\Plugins\\A.dll;C:\\Evil\\B.dll",
                    "defaultPort": 58450,
                    "enabled": true
                  },
                  {
                    "pluginId": "GoodPeer",
                    "appName": "Good Peer App",
                    "dllPath": "{{escapedGoodPath}}",
                    "defaultPort": 58422
                  }
                ]
              }
              """);

        var survived = BridgePluginRegistry.GetRegisteredPlugins(_registryDir, logger3);
        var single = Assert.Single(survived);
        Assert.Equal("GoodPeer", single.PluginId);
        Assert.True(single.Enabled);
        Assert.Contains(logger3.Entries, e => e.Level == "WARN" && e.Message.Contains("InjectedEvil", StringComparison.Ordinal));

        // 4. Subsequent RegisterOrUpdatePlugin heals the file cleanly
        BridgePluginRegistry.RegisterOrUpdatePlugin("Primary", "Primary App", primaryDll, 58421, true, _registryDir, logger: logger3);
        var healed = BridgePluginRegistry.GetRegisteredPlugins(_registryDir, logger3);
        Assert.Equal(2, healed.Count);
        AssertUserOnlyProtectedFile(registryPath);
    }

    [Fact]
    public void OversizedRegistryFile_IsRejectedBeforeReading_AndLogsWarning()
    {
        Directory.CreateDirectory(_registryDir);
        var registryPath = BridgePluginRegistry.ResolveRegistryFilePath(_registryDir);
        var primaryDll = CreateDummyDll("Primary.dll");

        var oversizedPayload = new string('X', BridgePluginRegistry.MaxRegistryFileBytes + 2048);
        File.WriteAllText(registryPath, oversizedPayload);

        var loaded = BridgePluginRegistry.GetRegisteredPlugins(_registryDir, _logger);
        Assert.Empty(loaded);

        var resolved = BridgePluginRegistry.ResolveLaunchPluginDllPaths(primaryDll, _registryDir, 58421, _logger);
        Assert.Equal([primaryDll], resolved);
        Assert.Contains(_logger.Entries, e => e.Level == "WARN" && e.Message.Contains("65536", StringComparison.Ordinal));
    }

    [Fact]
    public void RegistryDirectory_And_PluginsJson_HaveUserOnlyProtectedDacl_IncludingAfterOverwrite()
    {
        var dll1 = CreateDummyDll("PluginOne.dll");
        var dll2 = CreateDummyDll("PluginTwo.dll");

        BridgePluginRegistry.RegisterOrUpdatePlugin("PluginOne", "App One", dll1, 58421, true, _registryDir, logger: _logger);
        BridgePluginRegistry.RegisterOrUpdatePlugin("PluginTwo", "App Two", dll2, 58422, true, _registryDir, logger: _logger);

        var registryFilePath = BridgePluginRegistry.ResolveRegistryFilePath(_registryDir);
        AssertUserOnlyProtectedDirectory(_registryDir);
        AssertUserOnlyProtectedFile(registryFilePath);
    }

    [Fact]
    public async Task ConcurrentRegistrations_NeverClobberEachOther_OrLeaveTempFiles()
    {
        const int workerCount = 16;
        var dllPaths = Enumerable.Range(0, workerCount)
            .Select(i => CreateDummyDll($"ConcurrentPlugin_{i:D2}.dll"))
            .ToArray();

        using var startGate = new ManualResetEventSlim(false);
        var writerTasks = Enumerable.Range(0, workerCount).Select(i => Task.Run(() =>
        {
            startGate.Wait();
            BridgePluginRegistry.RegisterOrUpdatePlugin(
                pluginId: $"ConcurrentPlugin_{i:D2}",
                appName: $"Companion {i:D2}",
                dllPath: dllPaths[i],
                defaultPort: 58500 + i,
                enabled: true,
                baseDirectoryOverride: _registryDir,
                logger: _logger);
        }));

        var readerTasks = Enumerable.Range(0, 4).Select(readerIndex => Task.Run(() =>
        {
            _ = readerIndex;
            startGate.Wait();
            for (var round = 0; round < 8; round++)
            {
                _ = BridgePluginRegistry.GetRegisteredPlugins(_registryDir, _logger);
                _ = BridgePluginRegistry.ResolveLaunchPluginDllPaths(dllPaths[0], _registryDir, 58500, _logger);
            }
        }));

        startGate.Set();
        await Task.WhenAll(writerTasks.Concat(readerTasks));

        var all = BridgePluginRegistry.GetRegisteredPlugins(_registryDir, _logger);
        Assert.Equal(workerCount, all.Count);
        for (var i = 0; i < workerCount; i++)
        {
            var expectedId = $"ConcurrentPlugin_{i:D2}";
            Assert.Contains(all, p => string.Equals(p.PluginId, expectedId, StringComparison.Ordinal) && p.DllExists);
        }

        var launchList = BridgePluginRegistry.ResolveLaunchPluginDllPaths(dllPaths[0], _registryDir, 58500, _logger);
        Assert.Equal(workerCount, launchList.Count);
        Assert.Equal(dllPaths[0], launchList[0]);
        Assert.Empty(Directory.GetFiles(_registryDir, "*.tmp"));
        Assert.Empty(_logger.Entries.Where(e => e.Level is "WARN" or "ERROR"));
    }

    [Fact]
    public void DefaultBridgePluginRegistry_SupportsDependencyInjectionIsolation()
    {
        var diDir = Path.Combine(_rootDir, "DiRegistry");
        var diLogger = new RecordingBridgeLogger();
        ExerciseRegistryInterface(new DefaultBridgePluginRegistry(diDir, diLogger));
    }

    internal void ExerciseRegistryInterface(IBridgePluginRegistry registry)
    {
        var dllA = CreateDummyDll("DiAlpha.dll");
        var dllB = CreateDummyDll("DiBeta.dll");

        registry.RegisterOrUpdatePlugin("DiAlpha", "DI Alpha", dllA, 58421);
        registry.RegisterOrUpdatePlugin("DiBeta", "DI Beta", dllB, 58422);
        Assert.True(registry.SetPluginEnabled("DiBeta", false));

        var resolved = registry.ResolveLaunchPluginDllPaths(dllA, 58421);
        Assert.Equal([dllA], resolved);

        Assert.True(registry.SetPluginEnabled("DiBeta", true));
        Assert.Equal([dllA, dllB], registry.ResolveLaunchPluginDllPaths(dllA, 58421));

        Assert.True(registry.UnregisterPlugin("DiBeta"));
        Assert.Single(registry.GetRegisteredPlugins());
    }

    private string CreateDummyDll(string fileName)
    {
        var path = Path.Combine(_dllDir, fileName);
        File.WriteAllBytes(path, [0x4D, 0x5A]);
        return path;
    }

    private static void AssertUserOnlyProtectedFile(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        Assert.True(security.AreAccessRulesProtected, "File DACL must be protected against inheritance.");
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        var rule = Assert.IsType<FileSystemAccessRule>(Assert.Single(rules));
        using var identity = WindowsIdentity.GetCurrent();
        Assert.Equal(identity.User, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
    }

    private static void AssertUserOnlyProtectedDirectory(string directoryPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var security = new DirectoryInfo(directoryPath).GetAccessControl(AccessControlSections.Access);
        Assert.True(security.AreAccessRulesProtected, "Directory DACL must be protected against inheritance.");
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        var rule = Assert.IsType<FileSystemAccessRule>(Assert.Single(rules));
        using var identity = WindowsIdentity.GetCurrent();
        Assert.Equal(identity.User, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
            {
                Directory.Delete(_rootDir, recursive: true);
            }
        }
        catch
        {
        }
    }
}
