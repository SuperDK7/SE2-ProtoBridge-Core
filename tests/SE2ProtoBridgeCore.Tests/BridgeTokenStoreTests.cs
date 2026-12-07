namespace SE2ProtoBridgeCore.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using SE2ProtoBridgeCore;

public sealed class BridgeTokenStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly BridgeCoreOptions _options;

    public BridgeTokenStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "SE2ProtoBridgeCoreTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _options = new BridgeCoreOptions
        {
            AppDataFolderName = "TestBridge",
            EnvPrefix = "SE2_TEST_BRIDGE",
            DefaultPort = 58490,
            BaseDirectoryOverride = _tempDir,
            LaunchHandoffMaxAgeSeconds = 180
        };
    }

    [Fact]
    public void ResolveLaunchAuth_PrefersEnvToken_AndLeavesHandoffUntouchedForSteamProcess2()
    {
        var handoffToken = BridgeTokenStore.GenerateRandomToken();
        var handoffPath = BridgeTokenStore.WriteLaunchHandoff(_options, 58491, handoffToken);

        var env = new Dictionary<string, string?>
        {
            [_options.TokenEnvironmentVariable] = handoffToken,
            [_options.PortEnvironmentVariable] = "58491"
        };

        // Process #1: uses env var and MUST leave handoff file intact for Steam relaunch Process #2
        var proc1 = BridgeTokenStore.ResolveLaunchAuth(_options, k => env.GetValueOrDefault(k));
        Assert.Equal(BridgeAuthSource.Env, proc1.AuthSource);
        Assert.Equal(58491, proc1.Port);
        Assert.Equal(handoffToken, proc1.BearerToken);
        Assert.False(proc1.AllowUnauthenticated);
        Assert.Null(proc1.OwnedSessionTokenFilePath);
        Assert.True(File.Exists(handoffPath));

        // Process #2 (Steam relaunch — custom env vars stripped): consumes and deletes handoff file
        var proc2 = BridgeTokenStore.ResolveLaunchAuth(_options, _ => null);
        Assert.Equal(BridgeAuthSource.HandoffFile, proc2.AuthSource);
        Assert.Equal(58491, proc2.Port);
        Assert.Equal(handoffToken, proc2.BearerToken);
        Assert.False(proc2.AllowUnauthenticated);
        Assert.False(File.Exists(handoffPath));
    }

    [Fact]
    public void ResolveLaunchAuth_RejectsExpiredHandoff_DeletesIt_AndFallsBackToOwnedSessionToken()
    {
        var now = DateTimeOffset.UtcNow;
        var expiredIssued = now.AddSeconds(-240);
        var handoffPath = BridgeTokenStore.WriteLaunchHandoff(_options, 58492, BridgeTokenStore.GenerateRandomToken(), expiredIssued);
        Assert.True(File.Exists(handoffPath));

        var resolved = BridgeTokenStore.ResolveLaunchAuth(_options, _ => null, now);
        Assert.False(File.Exists(handoffPath));
        Assert.Equal(BridgeAuthSource.SessionTokenFile, resolved.AuthSource);
        Assert.False(resolved.AllowUnauthenticated);
        Assert.NotNull(resolved.BearerToken);
        Assert.Equal(64, resolved.BearerToken!.Length);
        Assert.NotNull(resolved.OwnedSessionTokenFilePath);
        Assert.True(File.Exists(resolved.OwnedSessionTokenFilePath));
        Assert.Equal(resolved.BearerToken, BridgeTokenStore.TryReadSessionToken(_options));
    }

    [Fact]
    public void ResolveLaunchAuth_IgnoresMalformedHandoff_AndDeletesIt()
    {
        var handoffPath = _options.ResolveLaunchHandoffFilePath();
        File.WriteAllText(handoffPath, "{not-valid-json");

        var resolved = BridgeTokenStore.ResolveLaunchAuth(_options, _ => null);
        Assert.False(File.Exists(handoffPath));
        Assert.Equal(BridgeAuthSource.SessionTokenFile, resolved.AuthSource);
        Assert.False(resolved.AllowUnauthenticated);
    }

    [Fact]
    public void ResolveLaunchAuth_ExplicitAllowUnauthenticatedOptIn()
    {
        var env = new Dictionary<string, string?>
        {
            [_options.AllowUnauthenticatedEnvironmentVariable] = "1"
        };

        var resolved = BridgeTokenStore.ResolveLaunchAuth(_options, k => env.GetValueOrDefault(k));
        Assert.Equal(BridgeAuthSource.AllowUnauthenticated, resolved.AuthSource);
        Assert.True(resolved.AllowUnauthenticated);
        Assert.Null(resolved.BearerToken);
        Assert.False(File.Exists(_options.ResolveSessionTokenFilePath()));
    }

    [Fact]
    public void CleanupOwnedTokenFile_DeletesOnlyWhenTokenMatches()
    {
        var resolved = BridgeTokenStore.ResolveLaunchAuth(_options, _ => null);
        var tokenPath = resolved.OwnedSessionTokenFilePath!;
        Assert.True(File.Exists(tokenPath));

        // Mismatched expected token must NOT delete a newer instance's token file
        BridgeTokenStore.CleanupOwnedTokenFile(tokenPath, "DIFFERENT_TOKEN_VALUE");
        Assert.True(File.Exists(tokenPath));

        // Matching token deletes cleanly
        BridgeTokenStore.CleanupOwnedTokenFile(tokenPath, resolved.OwnedSessionTokenValue);
        Assert.False(File.Exists(tokenPath));
    }

    [Fact]
    public void ProtectedTokenFiles_HaveUserOnlyProtectedNtfsDaclOnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var resolved = BridgeTokenStore.ResolveLaunchAuth(_options, _ => null);
        var tokenPath = resolved.OwnedSessionTokenFilePath!;

        var security = new FileInfo(tokenPath).GetAccessControl(AccessControlSections.Access);
        Assert.True(security.AreAccessRulesProtected);

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        using var identity = WindowsIdentity.GetCurrent();
        var currentSid = identity.User!;
        var rule = Assert.IsType<FileSystemAccessRule>(Assert.Single(rules));
        Assert.Equal(currentSid, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
    }

    [Fact]
    public void WriteLaunchHandoff_ValidatesPortAndToken()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => BridgeTokenStore.WriteLaunchHandoff(_options, 0, "abc123"));
        Assert.Throws<ArgumentException>(() => BridgeTokenStore.WriteLaunchHandoff(_options, 58422, "bad token with spaces"));
    }

    public void Dispose()
    {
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
