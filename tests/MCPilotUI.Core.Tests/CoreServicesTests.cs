using MCPilotUI.Core.Models;
using MCPilotUI.Core.Services;

namespace MCPilotUI.Core.Tests;

public sealed class CoreServicesTests : IDisposable
{
    private readonly string _tempRoot;

    public CoreServicesTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "mcpilotui-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        PortablePaths.SetBaseDirectoryForTests(_tempRoot);
    }

    public void Dispose()
    {
        PortablePaths.SetBaseDirectoryForTests(null);
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Abaikan error cleanup folder sementara.
        }
    }

    [Fact]
    public void SettingsService_SavesAndLoadsUnderPortableDataFolder()
    {
        var sampleUrl = string.Concat("https://", "mcp", ".", "example", ".", "test");
        var input = new AppSettings
        {
            TunnelName = "mcp-dev",
            PublicUrl = sampleUrl,
            McpPort = 9090,
            UseNamedTunnel = true,
            ShowLogDrawer = false,
            OptionalTools = ["download_file", "git_commit"],
        };

        SettingsService.Save(input);

        Assert.True(File.Exists(PortablePaths.SettingsPath));
        var loaded = SettingsService.Load();
        Assert.Equal("mcp-dev", loaded.TunnelName);
        Assert.Equal(sampleUrl, loaded.PublicUrl);
        Assert.Equal(9090, loaded.McpPort);
        Assert.False(loaded.ShowLogDrawer);
        Assert.Equal(2, loaded.OptionalTools.Count);
    }

    [Fact]
    public void EnvFile_PreservesCommentsAndUpdatesKeys()
    {
        var envPath = Path.Combine(_tempRoot, ".env");
        File.WriteAllLines(envPath,
        [
            "# Comment line must stay",
            "HOST=127.0.0.1",
            "PORT=8787",
        ]);

        EnvFile.Set(envPath, "PORT", "8899");
        EnvFile.Set(envPath, "ALLOWED_ROOTS", @"C:\Projects\Demo");

        Assert.Equal("8899", EnvFile.Get(envPath, "PORT", ""));
        Assert.Equal(@"C:\Projects\Demo", EnvFile.Get(envPath, "ALLOWED_ROOTS", ""));
        var content = File.ReadAllText(envPath);
        Assert.Contains("# Comment line must stay", content);
        Assert.Contains("HOST=127.0.0.1", content);
    }

    [Fact]
    public void EnvFile_ParsesAndJoinsAllowedRootsWithoutDuplicates()
    {
        var parsed = EnvFile.ParseAllowedRoots(@" C:\Projects\A , D:\Work\B , c:\projects\a , ");
        Assert.Equal(2, parsed.Count);
        Assert.Equal(@"C:\Projects\A", parsed[0]);
        Assert.Equal(@"D:\Work\B", parsed[1]);

        var joined = EnvFile.JoinAllowedRoots([@" C:\Projects\A ", "", @"D:\Work\B", @"c:\projects\a"]);
        Assert.Equal(@"C:\Projects\A,D:\Work\B", joined);

        Assert.EndsWith(Path.Combine("data", "local-mcp"), PortablePaths.DefaultRepoPath);
    }

    [Fact]
    public void ProcessRunner_ParsesHealthJsonAndQuickTunnelUrl()
    {
        var health = ProcessRunner.ParseHealthJson(
            """{"status":"ok","tools":["read_file","write_file"],"allowed_roots":["C:\\Work"]}""");

        Assert.NotNull(health);
        Assert.Equal("ok", health!.Status);
        Assert.Equal(2, health.ToolCount);
        Assert.Single(health.AllowedRoots);

        var expectedQuick = string.Concat("https://", "demo-node-123", ".trycloudflare", ".com");
        var url = ProcessRunner.ParseQuickTunnelUrl("2026-12-12 INF |  " + expectedQuick + "  |");
        Assert.Equal(expectedQuick, url);
    }

    [Fact]
    public void CloudflareService_SelectsNewestDuplicateTunnelId()
    {
        const string json = """
        [
          {"id":"11111111-1111-1111-1111-111111111111","name":"mcp-local","created_at":"2026-01-01T00:00:00Z"},
          {"id":"22222222-2222-2222-2222-222222222222","name":"mcp-local","created_at":"2026-12-09T12:00:00Z"}
        ]
        """;

        var selected = CloudflareService.SelectNewestTunnelIdFromJson(json, "mcp-local");
        Assert.Equal("22222222-2222-2222-2222-222222222222", selected);
    }

    [Fact]
    public void CloudflareService_ValidatesConfigStrictlyAndDeletesPortableFiles()
    {
        var tunnelId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        var domain = string.Concat("mcp", ".", "example", ".", "test");
        var otherDomain = string.Concat("other", ".", "example", ".", "test");
        Directory.CreateDirectory(PortablePaths.CloudflaredDir);
        var credsPath = Path.Combine(PortablePaths.CloudflaredDir, tunnelId + ".json");
        File.WriteAllText(credsPath, """{"AccountTag":"acc-123456","TunnelID":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"}""");
        File.WriteAllText(PortablePaths.CloudflaredCertPath, "dummy-cert");

        CloudflareService.WriteTunnelConfig("mcp-local", domain, 8787, credsPath, tunnelId);

        Assert.True(CloudflareService.TryGetPortableTunnelInfo(out var foundId, out var foundDomain, out var foundAccountId));
        Assert.Equal(tunnelId, foundId);
        Assert.Equal(domain, foundDomain);
        Assert.Equal("acc-123456", foundAccountId);

        var (ok, _) = CloudflareService.ValidateConfig(domain, tunnelId, 8787);
        Assert.True(ok);

        var (badDomain, _) = CloudflareService.ValidateConfig(otherDomain, tunnelId, 8787);
        Assert.False(badDomain);

        var (badPort, _) = CloudflareService.ValidateConfig(domain, tunnelId, 9999);
        Assert.False(badPort);

        var (deletedCount, _) = CloudflareService.DeleteLocalCloudflaredSettings();
        Assert.Equal(3, deletedCount);
        Assert.False(File.Exists(PortablePaths.CloudflaredConfigPath));
        Assert.False(File.Exists(PortablePaths.CloudflaredCertPath));
    }

    [Fact]
    public void CloudflareService_MasksAuthSecretSafely()
    {
        var masked = CloudflareService.MaskAuthSecret("abcde1234567890vwxyz");
        Assert.Equal("abcde**********vwxyz", masked);
        Assert.DoesNotContain("1234567890", masked);
    }

    [Fact]
    public void CloudflareApiClient_ParsesSuccessAndErrors()
    {
        var (ok, _) = CloudflareApiClient.ParseApiResult("""{"success":true,"errors":[]}""");
        Assert.True(ok);

        var (fail, msg) = CloudflareApiClient.ParseApiResult(
            """{"success":false,"errors":[{"code":10000,"message":"Authentication error"}]}""");
        Assert.False(fail);
        Assert.Contains("10000", msg);
        Assert.Contains("Authentication error", msg);
    }

    [Fact]
    public void CloudflareApiClient_ResolvesMatchingZoneAndAccountFromJson()
    {
        const string zonesJson = """
        {
          "success": true,
          "result": [
            {"id":"zone-root","name":"example.test","account":{"id":"acc-root"}},
            {"id":"zone-sub","name":"dev.example.test","account":{"id":"acc-sub"}}
          ]
        }
        """;

        var targetDomain = string.Concat("mcp", ".", "dev", ".", "example", ".", "test");
        var (zoneId, accountId, zoneName) = CloudflareApiClient.FindMatchingZoneFromJson(zonesJson, targetDomain);
        Assert.Equal("zone-sub", zoneId);
        Assert.Equal("acc-sub", accountId);
        Assert.Equal("dev.example.test", zoneName);

        const string accountsJson = """{"success":true,"result":[{"id":"acc-first","name":"Primary"}]}""";
        Assert.Equal("acc-first", CloudflareApiClient.ParseFirstAccountIdFromJson(accountsJson));
    }

    [Fact]
    public void AppUpdateService_ParsesSemverTags()
    {
        Assert.True(AppUpdateService.TryParseTagVersion("v1.2.3", out var v1));
        Assert.Equal(new Version(1, 2, 3), v1);

        Assert.True(AppUpdateService.TryParseTagVersion("v2.0.0-beta.1", out var v2));
        Assert.Equal(new Version(2, 0, 0), v2);

        Assert.False(AppUpdateService.TryParseTagVersion("invalid-tag", out _));
    }

    [Fact]
    public void ToolPatchService_DetectsPresentToolsInMockRepo()
    {
        var repo = Path.Combine(_tempRoot, "mock-repo");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        File.WriteAllText(
            Path.Combine(repo, "src", "tools.mjs"),
            """
            export const TOOLS = [
              { name: 'read_file' },
              { name: 'write_file' },
              { name: 'edit_file' },
              { name: 'delete_file' },
              { name: 'delete_directory' },
              { name: 'create_directory' },
            ];
            """);

        var present = ToolPatchService.GetPresentTools(repo);
        Assert.Equal(6, present.Count);
        Assert.True(ToolPatchService.IsPatched(repo));
    }

    [Fact]
    public async Task ToolPatchService_AppliesAndRemovesAll22OptionalToolsWithValidSyntax()
    {
        var repo = Path.Combine(_tempRoot, "mock-optional-repo");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        File.WriteAllText(
            Path.Combine(repo, "src", "tools.mjs"),
            """
            import fs from 'node:fs';
            import path from 'node:path';

            const config = { allowedRoots: [] };
            function resolveSafePath(p) { return p; }
            function okJson(obj) { return { content: [{ type: 'text', text: JSON.stringify(obj) }] }; }
            async function toolListSessions() { return okJson([]); }

            export const TOOLS = [
              {
                name: 'list_antigravity_sessions',
                description: 'List sessions',
                inputSchema: { type: 'object', properties: {} },
                handler: toolListSessions,
              },
            ];

            export const TOOL_MAP = new Map(TOOLS.map((t) => [t.name, t]));
            """);

        var allOptional = ToolPatchService.OptionalTools.Select(t => t.Name).ToArray();
        Assert.Equal(22, allOptional.Length);

        var (okApply, detailApply) = await ToolPatchService.ApplyOptionalToolsPatchAsync(repo, allOptional);
        Assert.True(okApply, detailApply);

        var presentAfterApply = ToolPatchService.GetPresentTools(repo);
        foreach (var tool in allOptional)
        {
            Assert.Contains(tool, presentAfterApply);
        }

        var (okRemove, detailRemove) = await ToolPatchService.ApplyOptionalToolsPatchAsync(repo, Array.Empty<string>());
        Assert.True(okRemove, detailRemove);

        var presentAfterRemove = ToolPatchService.GetPresentTools(repo);
        foreach (var tool in allOptional)
        {
            Assert.DoesNotContain(tool, presentAfterRemove);
        }
    }

    [Fact]
    public void FrpService_BuildsConfigAndMasksToken()
    {
        // PortablePaths base dir is the temp root in these tests.
        var configPath = FrpService.BuildFrpcConfig("203.0.113.10", 7000, "test-token-1234", "mcp", 8787);
        Assert.True(File.Exists(configPath));
        Assert.EndsWith(Path.Combine("data", "frp", "frpc.toml"), configPath);
        var content = File.ReadAllText(configPath);
        Assert.Contains("serverAddr = \"203.0.113.10\"", content);
        Assert.Contains("serverPort = 7000", content);
        Assert.Contains("subdomain = \"mcp\"", content);
        Assert.Contains("localPort = 8787", content);
        Assert.Equal("****1234", FrpService.MaskToken("test-token-1234"));
        Assert.Equal("Not configured", FrpService.MaskToken(""));
        Assert.EndsWith(Path.Combine("data", "frp", "frpc.exe"), PortablePaths.FrpcExe);
    }

    [Fact]
    public void FrpService_EscapesTomlSpecialCharacters()
    {
        // A token containing a quote and a backslash must be escaped in frpc.toml
        // so the generated TOML stays valid (review fix: no raw interpolation).
        var configPath = FrpService.BuildFrpcConfig("10.0.0.1", 7000, "tok\"en\\with", "mcp", 8787);
        var content = File.ReadAllText(configPath);
        Assert.Contains("auth.token = \"tok\\\"en\\\\with\"", content);
        Assert.Contains("serverAddr = \"10.0.0.1\"", content);
        Assert.Contains("subdomain = \"mcp\"", content);
    }

    [Fact]
    public void FrpService_ValidateConfigRejectsBadSubdomainAndAcceptsHexToken()
    {
        // ValidateConfig first checks for a portable frpc.exe; create a stub so
        // the validation logic itself is exercised.
        var frpcExe = PortablePaths.FrpcExe;
        Directory.CreateDirectory(Path.GetDirectoryName(frpcExe)!);
        File.WriteAllText(frpcExe, string.Empty);

        var (badValid, _) = FrpService.ValidateConfig("10.0.0.1", 7000, "abc123", "bad\"sub");
        Assert.False(badValid);

        var (goodValid, _) = FrpService.ValidateConfig("10.0.0.1", 7000, new string('a', 64), "mcp");
        Assert.True(goodValid);
    }

    private void CreateFrpcStub()
    {
        var frpcExe = PortablePaths.FrpcExe;
        Directory.CreateDirectory(Path.GetDirectoryName(frpcExe)!);
        File.WriteAllText(frpcExe, string.Empty);
    }

    [Fact]
    public void FrpService_BuildsConfigWithLoginFailExitLocalIpAndUniqueProxyName()
    {
        // Review fix round 2: frpc must reconnect after a transient login
        // failure, bind local traffic to 127.0.0.1, and use a proxy name that
        // is unique per subdomain on the shared frps.
        var configPath = FrpService.BuildFrpcConfig("10.0.0.1", 7000, "test-token-1234", "dev", 8787);
        var content = File.ReadAllText(configPath);
        Assert.Contains("loginFailExit = false", content);
        Assert.Contains("localIP = \"127.0.0.1\"", content);
        Assert.Contains("name = \"mcp-dev\"", content);
        Assert.Contains("subdomain = \"dev\"", content);
    }

    [Fact]
    public void FrpService_ValidateConfigRejectsUnicodeSubdomainAndBadServerAddr()
    {
        CreateFrpcStub();
        var token = new string('a', 64);

        Assert.False(FrpService.ValidateConfig("10.0.0.1", 7000, token, "mcp\u00e9").Valid);
        Assert.False(FrpService.ValidateConfig("10.0.0.1", 7000, token, "-mcp").Valid);
        Assert.False(FrpService.ValidateConfig("10.0.0.1", 7000, token, "mcp-").Valid);
        Assert.False(FrpService.ValidateConfig("10.0.0.1", 7000, token, new string('a', 64)).Valid);
        Assert.False(FrpService.ValidateConfig("https://10.0.0.1", 7000, token, "mcp").Valid);
        Assert.False(FrpService.ValidateConfig("10.0.0.1:7000", 7000, token, "mcp").Valid);
        Assert.False(FrpService.ValidateConfig("10.0.0 .1", 7000, token, "mcp").Valid);
        Assert.True(FrpService.ValidateConfig("10.0.0.1", 7000, token, "mcp").Valid);
        Assert.True(FrpService.ValidateConfig("frps.example.test", 7000, token, "mcp").Valid);
    }

    [Fact]
    public void FrpService_MaskTokenOnlyRevealsLastFourForLongTokens()
    {
        // Short tokens must not leak most of their content.
        Assert.Equal("****", FrpService.MaskToken("abc"));
        Assert.Equal("****", FrpService.MaskToken("12345678"));
        Assert.Equal("****1234", FrpService.MaskToken("test-token-1234"));
    }

    [Fact]
    public void FrpService_ResolvePublicUrlDerivesFromSubdomainWhenEmpty()
    {
        Assert.Equal("https://dev.example.com", FrpService.ResolvePublicUrl("", "dev"));
        Assert.Equal("https://dev.example.com", FrpService.ResolvePublicUrl(null, "dev"));
        Assert.Equal("https://custom.example.test", FrpService.ResolvePublicUrl("https://custom.example.test", "dev"));
    }

    [Fact]
    public void FrpService_ValidateConfigRejectsBadPublicUrl()
    {
        CreateFrpcStub();
        var token = new string('a', 64);

        Assert.False(FrpService.ValidateConfig("10.0.0.1", 7000, token, "mcp", "not-a-url").Valid);
        Assert.False(FrpService.ValidateConfig("10.0.0.1", 7000, token, "mcp", "ftp://example.test").Valid);
        Assert.True(FrpService.ValidateConfig("10.0.0.1", 7000, token, "mcp", "https://mcp.example.com").Valid);
    }

    [Fact]
    public void FrpService_BuildFrpcConfigHandlesNullInputsAndRejectsBadPorts()
    {
        // Null inputs must not throw NullReferenceException (review fix round 2).
        var configPath = FrpService.BuildFrpcConfig("10.0.0.1", 7000, null!, "mcp", 8787);
        Assert.Contains("auth.token = \"\"", File.ReadAllText(configPath));

        Assert.Throws<ArgumentOutOfRangeException>(() => FrpService.BuildFrpcConfig("10.0.0.1", 0, "abc123", "mcp", 8787));
        Assert.Throws<ArgumentOutOfRangeException>(() => FrpService.BuildFrpcConfig("10.0.0.1", 7000, "abc123", "mcp", 70000));
    }
}
