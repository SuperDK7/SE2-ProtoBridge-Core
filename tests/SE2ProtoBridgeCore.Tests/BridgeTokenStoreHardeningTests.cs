namespace SE2ProtoBridgeCore.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using SE2ProtoBridgeCore;

public sealed class BridgeTokenStoreHardeningTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SE2PB_tokh_" + Guid.NewGuid().ToString("N"));
    private readonly BridgeCoreOptions _options;

    public BridgeTokenStoreHardeningTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new BridgeCoreOptions { BaseDirectoryOverride = _dir, EnvPrefix = "SE2_HARDEN" };
    }

    [Fact]
    public async Task HandoffFile_IsConsumedByExactlyOneConcurrentResolver()
    {
        var token = BridgeTokenStore.GenerateRandomToken();
        BridgeTokenStore.WriteLaunchHandoff(_options, 58444, token);

        using var gate = new System.Threading.ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 12).Select(_ => Task.Run(() =>
        {
            gate.Wait();
            return BridgeTokenStore.ResolveLaunchAuth(_options, _ => null);
        })).ToArray();

        gate.Set();
        var results = await Task.WhenAll(tasks);

        var winners = results.Where(r => r.AuthSource == BridgeAuthSource.HandoffFile).ToList();
        Assert.Single(winners);
        Assert.Equal(token, winners[0].BearerToken);
        Assert.Equal(58444, winners[0].Port);
        Assert.All(results.Where(r => r.AuthSource != BridgeAuthSource.HandoffFile), r => Assert.Equal(BridgeAuthSource.SessionTokenFile, r.AuthSource));
        Assert.False(File.Exists(_options.ResolveLaunchHandoffFilePath()));
        Assert.Empty(Directory.GetFiles(_dir, "*.claimed"));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void HandoffFile_ClaimLeavesNoResidue_WhenMalformedOrExpired()
    {
        File.WriteAllText(_options.ResolveLaunchHandoffFilePath(), "{not json");
        BridgeTokenStore.ResolveLaunchAuth(_options, _ => null);
        Assert.Empty(Directory.GetFiles(_dir, "*.claimed"));
        Assert.False(File.Exists(_options.ResolveLaunchHandoffFilePath()));

        BridgeTokenStore.WriteLaunchHandoff(_options, 58445, BridgeTokenStore.GenerateRandomToken(), DateTimeOffset.UtcNow.AddMinutes(-10));
        BridgeTokenStore.ResolveLaunchAuth(_options, _ => null);
        Assert.Empty(Directory.GetFiles(_dir, "*.claimed"));
        Assert.False(File.Exists(_options.ResolveLaunchHandoffFilePath()));
    }

    [Fact]
    public void HandoffFile_FutureDatedBeyondSkewTolerance_IsRejected()
    {
        BridgeTokenStore.WriteLaunchHandoff(_options, 58446, BridgeTokenStore.GenerateRandomToken(), DateTimeOffset.UtcNow.AddMinutes(5));
        var resolved = BridgeTokenStore.ResolveLaunchAuth(_options, _ => null);
        Assert.Equal(BridgeAuthSource.SessionTokenFile, resolved.AuthSource);
    }

    [Fact]
    public void HandoffFile_HasUserOnlyProtectedDacl()
    {
        var path = BridgeTokenStore.WriteLaunchHandoff(_options, 58447, BridgeTokenStore.GenerateRandomToken());
        AssertUserOnlyProtected(path);
    }

    [Fact]
    public void SessionTokenFile_HasUserOnlyProtectedDacl_AfterOverwrite()
    {
        BridgeTokenStore.ResolveLaunchAuth(_options, _ => null);
        var second = BridgeTokenStore.ResolveLaunchAuth(_options, _ => null); // overwrites the first file
        AssertUserOnlyProtected(second.OwnedSessionTokenFilePath!);
    }

    [Fact]
    public void InvalidEnvToken_ThrowsInsteadOfSilentlyDowngrading()
    {
        var env = new Dictionary<string, string?> { [_options.TokenEnvironmentVariable] = "has space" };
        Assert.Throws<InvalidOperationException>(() => BridgeTokenStore.ResolveLaunchAuth(_options, k => env.GetValueOrDefault(k)));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("70000")]
    [InlineData("abc")]
    [InlineData("")]
    public void InvalidPortEnvironmentVariable_FallsBackToDefaultPort(string port)
    {
        var env = new Dictionary<string, string?>
        {
            [_options.TokenEnvironmentVariable] = "tok",
            [_options.PortEnvironmentVariable] = port,
        };
        var resolved = BridgeTokenStore.ResolveLaunchAuth(_options, k => env.GetValueOrDefault(k));
        Assert.Equal(_options.DefaultPort, resolved.Port);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("TRUE")]
    public void AllowUnauthenticated_RequiresExplicitOptIn_AndWinsOverGeneratedToken(string value)
    {
        var env = new Dictionary<string, string?> { [_options.AllowUnauthenticatedEnvironmentVariable] = value };
        var resolved = BridgeTokenStore.ResolveLaunchAuth(_options, k => env.GetValueOrDefault(k));
        Assert.Equal(BridgeAuthSource.AllowUnauthenticated, resolved.AuthSource);
        Assert.True(resolved.AllowUnauthenticated);
        Assert.Null(resolved.BearerToken);
        Assert.False(File.Exists(_options.ResolveSessionTokenFilePath()));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("yes")]
    [InlineData("")]
    public void AllowUnauthenticated_OtherValuesStayFailClosed(string value)
    {
        var env = new Dictionary<string, string?> { [_options.AllowUnauthenticatedEnvironmentVariable] = value };
        var resolved = BridgeTokenStore.ResolveLaunchAuth(_options, k => env.GetValueOrDefault(k));
        Assert.Equal(BridgeAuthSource.SessionTokenFile, resolved.AuthSource);
        Assert.False(resolved.AllowUnauthenticated);
        Assert.NotNull(resolved.BearerToken);
    }

    [Fact]
    public void ResolutionOrder_EnvBeatsHandoffBeatsOptInBeatsGeneratedToken()
    {
        var token = BridgeTokenStore.GenerateRandomToken();
        BridgeTokenStore.WriteLaunchHandoff(_options, 58448, token);
        var env = new Dictionary<string, string?>
        {
            [_options.AllowUnauthenticatedEnvironmentVariable] = "1",
        };

        // Handoff present + opt-in present: handoff (authenticated) wins over the opt-in.
        var first = BridgeTokenStore.ResolveLaunchAuth(_options, k => env.GetValueOrDefault(k));
        Assert.Equal(BridgeAuthSource.HandoffFile, first.AuthSource);

        // Handoff consumed: opt-in wins over generating a token.
        var second = BridgeTokenStore.ResolveLaunchAuth(_options, k => env.GetValueOrDefault(k));
        Assert.Equal(BridgeAuthSource.AllowUnauthenticated, second.AuthSource);

        // Env token beats everything.
        BridgeTokenStore.WriteLaunchHandoff(_options, 58449, token);
        env[_options.TokenEnvironmentVariable] = "ENVTOK";
        var third = BridgeTokenStore.ResolveLaunchAuth(_options, k => env.GetValueOrDefault(k));
        Assert.Equal(BridgeAuthSource.Env, third.AuthSource);
        Assert.True(File.Exists(_options.ResolveLaunchHandoffFilePath()), "Env tier must leave the handoff for Steam's Process #2.");
    }

    [Fact]
    public void CleanupOwnedTokenFile_LeavesOversizedFileUntouched()
    {
        var tokenPath = _options.ResolveSessionTokenFilePath();
        var oversized = new string('A', BridgeTokenStore.MaxTokenFileBytes + 64);
        File.WriteAllText(tokenPath, oversized);

        var ex = Record.Exception(() => BridgeTokenStore.CleanupOwnedTokenFile(tokenPath, oversized));
        Assert.Null(ex);
        Assert.True(File.Exists(tokenPath));
    }

    [Fact]
    public void TokenStoreMethods_ValidateOptionsBeforeTouchingDisk()
    {
        var badTokenFile = _options with { SessionTokenFileName = "..\\escape.token" };
        var badHandoffFile = _options with { LaunchHandoffFileName = "..\\escape.json" };
        var badFolder = _options with { AppDataFolderName = "CON" };

        Assert.Throws<ArgumentException>(() => BridgeTokenStore.WriteLaunchHandoff(badHandoffFile, 58450, BridgeTokenStore.GenerateRandomToken()));
        Assert.Throws<ArgumentException>(() => BridgeTokenStore.DeleteLaunchHandoff(badHandoffFile));
        Assert.Throws<ArgumentException>(() => BridgeTokenStore.TryReadSessionToken(badTokenFile));
        Assert.Throws<ArgumentException>(() => BridgeTokenStore.ResolveLaunchAuth(badFolder, _ => null));
    }

    private static void AssertUserOnlyProtected(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the product is Windows-only; ACL assertions are meaningful on Windows
        }
        var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        Assert.True(security.AreAccessRulesProtected, "DACL must not inherit.");
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        var rule = Assert.IsType<FileSystemAccessRule>(Assert.Single(rules));
        using var identity = WindowsIdentity.GetCurrent();
        Assert.Equal(identity.User, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }
}

public sealed class BridgeCoreOptionsValidationTests
{
    [Fact]
    public void Defaults_AreValid() => new BridgeCoreOptions().Validate();

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void RejectsInvalidDefaultPort(int port) =>
        Assert.Throws<ArgumentException>(() => new BridgeCoreOptions { DefaultPort = port }.Validate());

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("a b")]
    [InlineData("a-b")]
    [InlineData("1ABC")]
    public void RejectsInvalidEnvPrefix(string prefix) =>
        Assert.Throws<ArgumentException>(() => new BridgeCoreOptions { EnvPrefix = prefix }.Validate());

    [Theory]
    [InlineData("..\\evil.token")]
    [InlineData("a/b.token")]
    [InlineData("a\\b.token")]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("bad|name")]
    public void RejectsFileNamesThatCouldEscapeTheAppDataFolder(string name)
    {
        Assert.Throws<ArgumentException>(() => new BridgeCoreOptions { SessionTokenFileName = name }.Validate());
        Assert.Throws<ArgumentException>(() => new BridgeCoreOptions { LaunchHandoffFileName = name }.Validate());
        Assert.Throws<ArgumentException>(() => new BridgeCoreOptions { LogFileName = name }.Validate());
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("a\\..\\b")]
    [InlineData("C:\\absolute")]
    [InlineData("a|b")]
    public void RejectsUnsafeAppDataFolderNames(string name) =>
        Assert.Throws<ArgumentException>(() => new BridgeCoreOptions { AppDataFolderName = name }.Validate());

    [Fact]
    public void AcceptsMultiPluginPresets()
    {
        new BridgeCoreOptions
        {
            EnvPrefix = "SE2_PLUGIN_ALPHA",
            AppDataFolderName = "SE2 Plugin Alpha",
            LogFileName = "se2-bridge.log",
            DefaultPort = 58421,
            MaxBodyBytes = 32 * 1024 * 1024,
        }.Validate();

        new BridgeCoreOptions
        {
            EnvPrefix = "SE2_PLUGIN_BETA",
            AppDataFolderName = "SE2 Plugin Beta",
            DefaultPort = 58423,
        }.Validate();
    }

    [Theory]
    [InlineData(0, 1, 1, 1)]
    [InlineData(1024, 0, 1, 1)]
    [InlineData(1024, 1, 0, 1)]
    [InlineData(1024, 1, 1, 0)]
    public void RejectsNonPositiveLimits(int body, int clients, int timeout, int handoffAge) =>
        Assert.Throws<ArgumentException>(() => new BridgeCoreOptions
        {
            MaxBodyBytes = body,
            MaxConcurrentClients = clients,
            RequestTimeoutSeconds = timeout,
            LaunchHandoffMaxAgeSeconds = handoffAge,
        }.Validate());

    [Theory]
    [InlineData("CON")]
    [InlineData("prn")]
    [InlineData("AUX")]
    [InlineData("NUL")]
    [InlineData("COM1")]
    [InlineData("COM9")]
    [InlineData("LPT1")]
    [InlineData("LPT9")]
    [InlineData("NUL.log")]
    [InlineData("con.token")]
    [InlineData("CLOCK$")]
    public void RejectsWindowsReservedDeviceNames(string name)
    {
        Assert.Throws<ArgumentException>(() => new BridgeCoreOptions { AppDataFolderName = name }.Validate());
        Assert.Throws<ArgumentException>(() => new BridgeCoreOptions { LogFileName = name }.Validate());
        Assert.Throws<ArgumentException>(() => new BridgeCoreOptions { SessionTokenFileName = name }.Validate());
        Assert.Throws<ArgumentException>(() => new BridgeCoreOptions { LaunchHandoffFileName = name }.Validate());
    }

    [Theory]
    [InlineData(1023, 1, 1)]
    [InlineData(64 * 1024 * 1024 + 1, 1, 1)]
    [InlineData(1024, 129, 1)]
    [InlineData(1024, 1, 301)]
    public void RejectsOutOfBoundsServerLimits(int body, int clients, int timeout) =>
        Assert.Throws<ArgumentException>(() => new BridgeCoreOptions
        {
            MaxBodyBytes = body,
            MaxConcurrentClients = clients,
            RequestTimeoutSeconds = timeout,
        }.Validate());

    [Fact]
    public void AcceptsBoundaryServerLimits()
    {
        new BridgeCoreOptions
        {
            MaxBodyBytes = 1024,
            MaxConcurrentClients = 1,
            RequestTimeoutSeconds = 1,
            LaunchHandoffMaxAgeSeconds = 1,
        }.Validate();

        new BridgeCoreOptions
        {
            MaxBodyBytes = 64 * 1024 * 1024,
            MaxConcurrentClients = 128,
            RequestTimeoutSeconds = 300,
        }.Validate();
    }
}

[Collection(LoggerTestGroup.Name)]
public sealed class BridgeTokenStoreLoggingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SE2PB_toklog_" + Guid.NewGuid().ToString("N"));
    private readonly string _previousLogPath;
    private readonly string _logPath;
    private readonly BridgeCoreOptions _options;

    public BridgeTokenStoreLoggingTests()
    {
        Directory.CreateDirectory(_dir);
        _previousLogPath = BridgeDiagnosticsLogger.CurrentLogPath;
        _logPath = Path.Combine(_dir, "token-store.log");
        BridgeDiagnosticsLogger.ConfigurePath(_logPath);
        _options = new BridgeCoreOptions { BaseDirectoryOverride = _dir, EnvPrefix = "SE2_LOGWARN" };
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("70000")]
    public void ResolveLaunchAuth_LogsWarning_WhenPortEnvironmentVariableIsInvalid(string invalidPort)
    {
        var env = new Dictionary<string, string?>
        {
            [_options.TokenEnvironmentVariable] = "tok",
            [_options.PortEnvironmentVariable] = invalidPort,
        };

        var resolved = BridgeTokenStore.ResolveLaunchAuth(_options, k => env.GetValueOrDefault(k));
        Assert.Equal(_options.DefaultPort, resolved.Port);

        var log = File.Exists(_logPath) ? File.ReadAllText(_logPath) : string.Empty;
        Assert.Contains("[WARN] [BridgeTokenStore]", log, StringComparison.Ordinal);
        Assert.Contains(_options.PortEnvironmentVariable, log, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveLaunchAuth_LogsWarning_WhenAllowUnauthenticatedIsEnabled()
    {
        var env = new Dictionary<string, string?>
        {
            [_options.AllowUnauthenticatedEnvironmentVariable] = "1",
        };

        var resolved = BridgeTokenStore.ResolveLaunchAuth(_options, k => env.GetValueOrDefault(k));
        Assert.Equal(BridgeAuthSource.AllowUnauthenticated, resolved.AuthSource);

        var log = File.Exists(_logPath) ? File.ReadAllText(_logPath) : string.Empty;
        Assert.Contains("[WARN] [BridgeTokenStore]", log, StringComparison.Ordinal);
        Assert.Contains("unauthenticated", log, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        BridgeDiagnosticsLogger.ConfigurePath(_previousLogPath);
        try { Directory.Delete(_dir, true); } catch { }
    }
}
