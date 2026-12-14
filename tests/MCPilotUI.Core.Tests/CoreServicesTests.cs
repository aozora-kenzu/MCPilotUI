using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MCPilotUI.Core.Models;
using MCPilotUI.Core.Services;

namespace MCPilotUI.Core.Tests;

[CollectionDefinition("PortablePaths", DisableParallelization = true)]
public sealed class PortablePathsCollection;

[Collection("PortablePaths")]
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
    public void CloudflareService_ConfigArgsListPointsToPortableConfig()
    {
        // Regresi bug 503: Named Tunnel harus di-start dengan --config
        // data\cloudflared\config.yml. Tanpa itu cloudflared mencari config di
        // %USERPROFILE%\.cloudflared, tidak menemukan ingress, dan mengembalikan
        // 503 "No ingress rules were defined" untuk semua request.
        Assert.Empty(CloudflareService.ConfigArgsList());

        var tunnelId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        var domain = string.Concat("mcp", ".", "example", ".", "test");
        Directory.CreateDirectory(PortablePaths.CloudflaredDir);
        var credsPath = Path.Combine(PortablePaths.CloudflaredDir, tunnelId + ".json");
        File.WriteAllText(credsPath, """{"AccountTag":"acc-123456","TunnelID":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"}""");
        File.WriteAllText(PortablePaths.CloudflaredCertPath, "dummy-cert");
        CloudflareService.WriteTunnelConfig("mcp-local", domain, 8787, credsPath, tunnelId);

        var configArgs = CloudflareService.ConfigArgsList().ToList();
        Assert.Equal(["--config", PortablePaths.CloudflaredConfigPath], configArgs);
        Assert.Contains("--config", CloudflareService.ConfigArgs());

        var certArgs = CloudflareService.OriginCertArgsList().ToList();
        Assert.Equal(["--origincert", PortablePaths.CloudflaredCertPath], certArgs);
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
    public void FrpService_ResolvePublicUrlReturnsEmptyWhenUnsetAndTrimsConfiguredUrl()
    {
        Assert.Equal(string.Empty, FrpService.ResolvePublicUrl("", "dev"));
        Assert.Equal(string.Empty, FrpService.ResolvePublicUrl(null, "dev"));
        Assert.Equal(string.Empty, FrpService.ResolvePublicUrl("   ", "dev"));
        Assert.Equal("https://custom.example.test", FrpService.ResolvePublicUrl("  https://custom.example.test  ", "dev"));
    }

    [Fact]
    public void FrpService_ValidateConfigRejectsBadPublicUrl()
    {
        CreateFrpcStub();
        var token = new string('a', 64);

        Assert.False(FrpService.ValidateConfig("10.0.0.1", 7000, token, "mcp", "not-a-url").Valid);
        Assert.False(FrpService.ValidateConfig("10.0.0.1", 7000, token, "mcp", "ftp://example.test").Valid);
        Assert.True(FrpService.ValidateConfig("10.0.0.1", 7000, token, "mcp", "https://mcp.example.test").Valid);
    }

    [Fact]
    public void FrpService_BuildFrpcConfigLowercasesSubdomain()
    {
        // Review fix round 3: "MCP" and "mcp" must produce the same proxy.
        var configPath = FrpService.BuildFrpcConfig("10.0.0.1", 7000, "test-token-1234", "MCP", 8787);
        var content = File.ReadAllText(configPath);
        Assert.Contains("subdomain = \"mcp\"", content);
        Assert.Contains("name = \"mcp-mcp\"", content);
    }

    [Fact]
    public void AppUpdateService_ParseChecksumTextStripsBom()
    {
        // Review fix round 3: Trim() alone does not remove U+FEFF.
        var hash = new string('a', 64);
        Assert.Equal(hash, AppUpdateService.ParseChecksumText("\uFEFF" + hash + "  MCPilotUI.exe"));
        Assert.Equal(hash, AppUpdateService.ParseChecksumText(hash + "\n"));
        Assert.Equal(string.Empty, AppUpdateService.ParseChecksumText(null));
    }

    [Fact]
    public void ProcessRunner_ResolveExecutableFullPathFindsOnPath()
    {
        // dotnet is on PATH wherever the tests run.
        var dotnet = ProcessRunner.ResolveExecutableFullPath("dotnet");
        Assert.NotNull(dotnet);
        Assert.True(Path.IsPathRooted(dotnet));
        Assert.True(File.Exists(dotnet));
        Assert.Null(ProcessRunner.ResolveExecutableFullPath("definitely-not-a-real-exe-xyz"));
        Assert.Null(ProcessRunner.ResolveExecutableFullPath(""));
    }

    [Fact]
    public async Task ProcessRunner_CheckPublicHealthAsyncValidatesJsonBody()
    {
        // Review fix round 3: a 200 with HTML (or status != ok) is not healthy.
        var okBody = "{\"status\": \"ok\", \"tools\": []}";
        Assert.True(await CheckPublicHealthAgainstBodyAsync(okBody));
        Assert.False(await CheckPublicHealthAgainstBodyAsync("<html><body>proxy error</body></html>"));
        Assert.False(await CheckPublicHealthAgainstBodyAsync("{\"status\": \"error\"}"));
        Assert.False(await CheckPublicHealthAgainstBodyAsync("not json at all"));
    }

    private static async Task<bool> CheckPublicHealthAgainstBodyAsync(string body)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            var buffer = new byte[4096];
            _ = await stream.ReadAsync(buffer);
            var payload = Encoding.UTF8.GetBytes(body);
            var header = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                payload.Length + "\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header);
            await stream.WriteAsync(payload);
        });
        try
        {
            return await ProcessRunner.CheckPublicHealthAsync($"http://127.0.0.1:{port}");
        }
        finally
        {
            listener.Stop();
            await serve;
        }
    }

    [Fact]
    public async Task SettingsService_SaveIsAtomicUnderParallelWrites()
    {
        // Review fix round 3: concurrent saves must not leave a truncated
        // settings.json or stray temp files behind.
        var tasks = Enumerable.Range(0, 20).Select(i => Task.Run(() =>
        {
            var settings = new AppSettings { TunnelMode = "Frp", McpPort = 8787 + i % 10 };
            SettingsService.Save(settings);
        })).ToArray();
        await Task.WhenAll(tasks);
        var loaded = SettingsService.Load();
        Assert.NotNull(loaded);
        Assert.True(File.Exists(PortablePaths.SettingsPath));
        Assert.Empty(Directory.GetFiles(PortablePaths.DataRoot, "settings.json.*.tmp"));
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

    [Fact]
    public void FrpService_FrpChecksumsUrlUsesOfficialSha256FileName()
    {
        // Review fix round 5 (kritis): frp_{version}_checksums.txt tidak ada
        // (HTTP 404); nama resmi adalah frp_sha256_checksums.txt.
        Assert.Equal(
            "https://github.com/fatedier/frp/releases/download/v0.72.1/frp_sha256_checksums.txt",
            FrpService.FrpChecksumsUrl);
        Assert.Equal("frp_sha256_checksums.txt", Path.GetFileName(FrpService.FrpChecksumsUrl));
    }

    [Fact]
    public void PortableToolsService_ParseFrpChecksumTextHandlesBomAndAsterisk()
    {
        // Format resmi sha256sum: "<hash>  <file>" (dua spasi); beberapa
        // mirror memakai "*<file>" (mode biner) dan file bisa diawali BOM.
        const string hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var withBom = "\uFEFF" + hash + "  frp_0.72.1_windows_amd64.zip\n";
        Assert.Equal(hash, PortableToolsService.ParseFrpChecksumText(withBom, "frp_0.72.1_windows_amd64.zip"));

        var withAsterisk = hash + " *frp_0.72.1_windows_amd64.zip\n";
        Assert.Equal(hash, PortableToolsService.ParseFrpChecksumText(withAsterisk, "frp_0.72.1_windows_amd64.zip"));

        Assert.Null(PortableToolsService.ParseFrpChecksumText(withBom, "frp_0.72.1_linux_amd64.tar.gz"));
        Assert.Null(PortableToolsService.ParseFrpChecksumText(null, "frp_0.72.1_windows_amd64.zip"));
    }

    [Fact]
    public void CloudflareService_ResolveCredentialsFullPathResolvesRelative()
    {
        // Review fix round 5 (kritis): config menyimpan credentials-file
        // relatif terhadap data\cloudflared; resolve harus menghasilkan full
        // path agar --credentials-file tidak bergantung pada CWD cloudflared.
        var tunnelId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        var domain = string.Concat("mcp", ".", "example", ".", "test");
        Directory.CreateDirectory(PortablePaths.CloudflaredDir);
        var credsPath = Path.Combine(PortablePaths.CloudflaredDir, tunnelId + ".json");
        File.WriteAllText(credsPath, """{"AccountTag":"acc-123456","TunnelID":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"}""");
        File.WriteAllText(PortablePaths.CloudflaredCertPath, "dummy-cert");
        CloudflareService.WriteTunnelConfig("mcp-local", domain, 8787, credsPath, tunnelId);

        var resolved = CloudflareService.ResolveCredentialsFullPath();
        Assert.Equal(credsPath, resolved);
        Assert.True(Path.IsPathRooted(resolved));

        // Path absolut di luar folder portable tetap absolut (tidak diubah).
        var outsideDir = Path.Combine(_tempRoot, "other");
        Directory.CreateDirectory(outsideDir);
        var outsideCreds = Path.Combine(outsideDir, tunnelId + ".json");
        File.WriteAllText(outsideCreds, """{"AccountTag":"acc-123456","TunnelID":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"}""");
        CloudflareService.WriteTunnelConfig("mcp-local", domain, 8787, outsideCreds, tunnelId);
        Assert.Equal(outsideCreds, CloudflareService.ResolveCredentialsFullPath());
    }

    [Fact]
    public async Task ProcessRunner_CheckPublicHealthAsyncRejectsOversizedBody()
    {
        // Review fix round 5 (rendah): body > 64 KB harus ditolak tanpa
        // di-buffer seluruhnya. Server menelan error tulis (klien menutup
        // koneksi begitu batas 64 KB terlampaui).
        Assert.False(await CheckPublicHealthAgainstLargeBodyAsync(70 * 1024));
        Assert.False(await CheckPublicHealthAgainstLargeBodyAsync(64 * 1024 + 1));
        Assert.True(await CheckPublicHealthAgainstBodyAsync("{\"status\": \"ok\"}"));
    }

    private static async Task<bool> CheckPublicHealthAgainstLargeBodyAsync(int bodyLength)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var buffer = new byte[4096];
                _ = await stream.ReadAsync(buffer);
                var header = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                    bodyLength + "\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header);
                var chunk = new byte[8192];
                Array.Fill(chunk, (byte)'x');
                var remaining = bodyLength;
                while (remaining > 0)
                {
                    var n = Math.Min(chunk.Length, remaining);
                    await stream.WriteAsync(chunk.AsMemory(0, n));
                    remaining -= n;
                }
            }
            catch
            {
                // Klien menutup koneksi setelah batas 64 KB — diharapkan.
            }
        });
        try
        {
            return await ProcessRunner.CheckPublicHealthAsync($"http://127.0.0.1:{port}");
        }
        finally
        {
            listener.Stop();
            await serve;
        }
    }

    [Fact]
    public async Task PortableToolsService_DownloadFileAsyncRejectsTruncatedBody()
    {
        // Review fix round 5 (rendah): Content-Length 1000 tapi server hanya
        // mengirim 100 byte lalu menutup koneksi — file tujuan dan .downloading
        // tidak boleh tertinggal. HttpClient melempar HttpIOException untuk
        // respons yang berakhir prematur; cek Content-Length di DownloadFileAsync
        // tetap ada sebagai pertahanan bila stream berakhir bersih (EOF).
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var buffer = new byte[4096];
                _ = await stream.ReadAsync(buffer);
                var header = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: 1000\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header);
                await stream.WriteAsync(new byte[100]);
            }
            catch
            {
                // Abaikan: klien boleh menutup lebih dulu.
            }
        });
        var destination = Path.Combine(_tempRoot, "downloads", "truncated.bin");
        try
        {
            var service = new PortableToolsService();
            await Assert.ThrowsAsync<System.Net.Http.HttpIOException>(() =>
                service.DownloadFileAsync($"http://127.0.0.1:{port}/truncated.bin", destination, "truncated.bin", progress: null, CancellationToken.None));
            Assert.False(File.Exists(destination));
            Assert.False(File.Exists(destination + ".downloading"));
        }
        finally
        {
            listener.Stop();
            await serve;
        }
    }

    [Fact]
    public void CloudflareService_ResolveCredentialsFullPathHandlesSingleQuotesAndInvalidPaths()
    {
        // Review fix round 6 (rendah): config editan manual boleh memakai
        // kutip tunggal; karakter path tidak valid harus gagal bersih (null).
        var tunnelId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        Directory.CreateDirectory(PortablePaths.CloudflaredDir);
        var credsPath = Path.Combine(PortablePaths.CloudflaredDir, tunnelId + ".json");
        File.WriteAllText(credsPath, "{}");
        File.WriteAllText(PortablePaths.CloudflaredCertPath, "dummy-cert");
        File.WriteAllText(PortablePaths.CloudflaredConfigPath,
            "tunnel: " + tunnelId + "\ncredentials-file: '" + tunnelId + ".json'\ningress:\n  - hostname: mcp.example.test\n    service: http://127.0.0.1:8787\n  - service: http_status:404\n");
        Assert.Equal(credsPath, CloudflareService.ResolveCredentialsFullPath());

        // Karakter path tidak valid (NUL) tidak boleh melempar.
        File.WriteAllText(PortablePaths.CloudflaredConfigPath,
            "tunnel: " + tunnelId + "\ncredentials-file: 'bad\u0000name.json'\ningress:\n  - hostname: mcp.example.test\n    service: http://127.0.0.1:8787\n  - service: http_status:404\n");
        Assert.Null(CloudflareService.ResolveCredentialsFullPath());
    }

    [Fact]
    public async Task ProcessRunner_CheckPublicHealthAsyncTimesOutOnHangingBody()
    {
        // Review fix round 6 (tinggi): proxy yang mengirim header 200
        // lalu menggantung harus gagal dalam ~3 detik, bukan menunggu
        // tanpa batas dan mengunci _refreshingHealth di RefreshHealthAsync.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                var buffer = new byte[4096];
                _ = await stream.ReadAsync(buffer);
                var header = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 100000\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header);
                // Kirim header lalu diam 10 detik: klien harus timeout duluan.
                await Task.Delay(TimeSpan.FromSeconds(10));
            }
            catch
            {
                // Abaikan: klien boleh menutup lebih dulu.
            }
        });
        try
        {
            var started = DateTime.UtcNow;
            Assert.False(await ProcessRunner.CheckPublicHealthAsync($"http://127.0.0.1:{port}"));
            Assert.True((DateTime.UtcNow - started).TotalSeconds < 8);
        }
        finally
        {
            listener.Stop();
            // Server masih diam sampai 10 detik: jangan tunggu penuh.
            _ = await Task.WhenAny(serve, Task.Delay(TimeSpan.FromSeconds(1)));
        }
    }

    [Fact]
    public void CloudflareApiClient_SelectTunnelDnsRecordIds_OnlyMatchesTunnelCname()
    {
        var tunnelId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        var otherTunnelId = "11111111-2222-3333-4444-555555555555";
        var domain = string.Concat("mcp", ".", "example", ".", "test");
        var json = $$"""
        {
          "success": true,
          "result": [
            {"id":"rec-target","name":"{{domain}}","type":"CNAME","content":"{{tunnelId}}.cfargotunnel.com"},
            {"id":"rec-other-tunnel","name":"{{domain}}","type":"CNAME","content":"{{otherTunnelId}}.cfargotunnel.com"},
            {"id":"rec-external-cname","name":"{{domain}}","type":"CNAME","content":"alias.other.test"},
            {"id":"rec-txt","name":"{{domain}}","type":"TXT","content":"v=spf1 ~all"},
            {"id":"rec-mx","name":"{{domain}}","type":"MX","content":"mail.example.test"},
            {"id":"rec-a","name":"{{domain}}","type":"A","content":"203.0.113.10"}
          ]
        }
        """;

        // Dengan tunnelId spesifik: hanya CNAME milik tunnel tersebut yang dipilih.
        var exactIds = CloudflareApiClient.SelectTunnelDnsRecordIdsFromJson(json, domain, tunnelId);
        Assert.Equal(["rec-target"], exactIds);

        // Tanpa tunnelId: hanya CNAME menuju *.cfargotunnel.com yang dipilih; TXT/MX/A/CNAME lain tidak tersentuh.
        var anyTunnelIds = CloudflareApiClient.SelectTunnelDnsRecordIdsFromJson(json, domain, tunnelId: null);
        Assert.Equal(["rec-target", "rec-other-tunnel"], anyTunnelIds);
    }

    [Fact]
    public async Task SettingsService_Update_PreservesUnmodifiedFieldsAcrossConcurrentWriters()
    {
        SettingsService.Save(new AppSettings
        {
            RepoPath = string.Empty,
            WindowWidth = 1280,
            WindowHeight = 800,
            ShowLogDrawer = false,
            TunnelMode = "Fallback",
            OptionalTools = ["git_log"],
        });

        // Update satu field harus mempertahankan field lain dan tetap menyimpan RepoPath="" (portable).
        var afterTools = SettingsService.Update(s => s.OptionalTools = ["git_log", "file_info"]);
        Assert.Equal(1280, afterTools.WindowWidth);
        Assert.Equal(800, afterTools.WindowHeight);
        Assert.False(afterTools.ShowLogDrawer);
        Assert.Equal("Fallback", afterTools.TunnelMode);
        Assert.Equal(2, afterTools.OptionalTools.Count);

        var rawJson = File.ReadAllText(PortablePaths.SettingsPath);
        using (var doc = JsonDocument.Parse(rawJson))
        {
            Assert.Equal(string.Empty, doc.RootElement.GetProperty("RepoPath").GetString());
        }

        // Update paralel pada field berbeda tidak boleh saling menimpa.
        await Task.WhenAll(
            Task.Run(() => SettingsService.Update(s => s.WindowWidth = 1440)),
            Task.Run(() => SettingsService.Update(s => s.ShowLogDrawer = true)),
            Task.Run(() => SettingsService.Update(s => s.TunnelMode = "Both")),
            Task.Run(() => SettingsService.Update(s => s.OptionalTools = ["git_log", "file_info", "fetch_url"])));

        var final = SettingsService.Load();
        Assert.Equal(1440, final.WindowWidth);
        Assert.True(final.ShowLogDrawer);
        Assert.Equal("Both", final.TunnelMode);
        Assert.Equal(3, final.OptionalTools.Count);
    }

    [Fact]
    public void SettingsService_Load_BacksUpCorruptSettingsFile()
    {
        PortablePaths.EnsureDataRoot();
        File.WriteAllText(PortablePaths.SettingsPath, "{corrupt json");

        var loaded = SettingsService.Load();
        Assert.Equal(8787, loaded.McpPort);

        var backupPath = PortablePaths.SettingsPath + ".corrupt.bak";
        Assert.True(File.Exists(backupPath));
        Assert.Equal("{corrupt json", File.ReadAllText(backupPath));
    }

    [Fact]
    public void EnvFile_Set_StripsNewlinesToPreventInjection()
    {
        var envPath = Path.Combine(_tempRoot, ".env");
        EnvFile.Set(envPath, "PUBLIC_BASE_URL", "https://safe.test\r\nINJECTED=evil");

        Assert.Equal(string.Empty, EnvFile.Get(envPath, "INJECTED", string.Empty));
        Assert.Equal("https://safe.testINJECTED=evil", EnvFile.Get(envPath, "PUBLIC_BASE_URL", string.Empty));
        Assert.Single(File.ReadAllLines(envPath));
    }

    [Fact]
    public async Task ToolPatchService_DefaultPatch_EditFilePreservesDollarPatternsAndBlocksCaseInsensitiveRootDelete()
    {
        var repo = Path.Combine(_tempRoot, "mock-default-repo");
        var allowedRoot = Path.Combine(_tempRoot, "AllowedRoot");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        Directory.CreateDirectory(allowedRoot);

        File.WriteAllText(
            Path.Combine(repo, "src", "tools.mjs"),
            """
            import fs from 'node:fs';
            import path from 'node:path';

            const config = { allowedRoots: [process.env.TEST_ALLOWED_ROOT] };
            function resolveSafePath(p) { return path.resolve(p); }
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

        var (okPatch, patchDetail) = await ToolPatchService.ApplyDefaultPatchAsync(repo);
        Assert.True(okPatch, patchDetail);

        var targetFile = Path.Combine(allowedRoot, "sample.txt");
        File.WriteAllText(targetFile, "before PLACEHOLDER after");

        var runnerPath = Path.Combine(repo, "run-default-check.mjs");
        File.WriteAllText(
            runnerPath,
            """
            import fs from 'node:fs';
            import { TOOL_MAP } from './src/tools.mjs';

            const sampleFile = process.env.TEST_SAMPLE_FILE;
            const rootLower = process.env.TEST_ALLOWED_ROOT_LOWER;

            const expectedReplacement = "const x = '$& $$ $` $\\' $env:PATH';";
            await TOOL_MAP.get('edit_file').handler({
              path: sampleFile,
              old_text: 'PLACEHOLDER',
              new_text: expectedReplacement,
            });
            const edited = fs.readFileSync(sampleFile, 'utf8');
            if (edited !== 'before ' + expectedReplacement + ' after') {
              throw new Error('edit_file corrupted $-patterns: ' + edited);
            }

            let refused = false;
            try {
              await TOOL_MAP.get('delete_directory').handler({ path: rootLower });
            } catch (err) {
              refused = String(err.message).includes('Refusing to delete an allowed root itself');
            }
            if (!refused) {
              throw new Error('delete_directory failed to block case-insensitive allowed root deletion');
            }
            console.log('DEFAULT_OK');
            """);

        var (exit, output) = await ProcessRunner.RunCommandAsync(
            PortablePaths.ResolveNodeExe(),
            [runnerPath],
            repo,
            timeoutSeconds: 30,
            environment: new Dictionary<string, string>
            {
                ["TEST_ALLOWED_ROOT"] = allowedRoot,
                ["TEST_ALLOWED_ROOT_LOWER"] = allowedRoot.ToLowerInvariant(),
                ["TEST_SAMPLE_FILE"] = targetFile,
            });

        Assert.True(exit == 0 && output.Contains("DEFAULT_OK", StringComparison.Ordinal), $"Exit={exit}, Output={output}");
        Assert.True(Directory.Exists(allowedRoot));
    }

    [Fact]
    public async Task ToolPatchService_OptionalTools_BlocksZipSlipRootOverwriteAndCapsStreams()
    {
        var repo = Path.Combine(_tempRoot, "mock-opt-runtime-repo");
        var allowedRoot = Path.Combine(_tempRoot, "OptAllowedRoot");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        Directory.CreateDirectory(allowedRoot);

        File.WriteAllText(
            Path.Combine(repo, "src", "tools.mjs"),
            """
            import fs from 'node:fs';
            import path from 'node:path';

            const config = { allowedRoots: [process.env.TEST_ALLOWED_ROOT] };
            function resolveSafePath(p) { return path.resolve(p); }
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

        var selectedTools = new[] { "unzip_file", "move_file", "copy_file", "download_file", "http_request", "sqlite_query" };
        var (okApply, detailApply) = await ToolPatchService.ApplyOptionalToolsPatchAsync(repo, selectedTools);
        Assert.True(okApply, detailApply);

        // Buat arsip zip valid dan arsip Zip Slip (../escaped.txt)
        var goodZip = Path.Combine(allowedRoot, "good.zip");
        using (var z = ZipFile.Open(goodZip, ZipArchiveMode.Create))
        {
            var e = z.CreateEntry("sub/hello.txt");
            using var w = new StreamWriter(e.Open());
            w.Write("hello-safe");
        }

        var slipZip = Path.Combine(allowedRoot, "slip.zip");
        using (var z = ZipFile.Open(slipZip, ZipArchiveMode.Create))
        {
            var e = z.CreateEntry("../escaped.txt");
            using var w = new StreamWriter(e.Open());
            w.Write("should-never-be-written");
        }

        var extractDir = Path.Combine(allowedRoot, "extract-here");
        var escapedPath = Path.Combine(allowedRoot, "escaped.txt");

        // HTTP server lokal untuk uji streaming limit download_file & http_request
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource();
        var serveTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await listener.AcceptTcpClientAsync(serverCts.Token);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var c = client;
                        await using var s = c.GetStream();
                        var buf = new byte[4096];
                        var read = await s.ReadAsync(buf);
                        var req = Encoding.ASCII.GetString(buf, 0, read);
                        if (req.StartsWith("GET /oversized", StringComparison.Ordinal))
                        {
                            var hdr = Encoding.ASCII.GetBytes(
                                "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: 60000000\r\nConnection: close\r\n\r\n");
                            await s.WriteAsync(hdr);
                        }
                        else if (req.StartsWith("GET /huge-text", StringComparison.Ordinal))
                        {
                            var body = new byte[350 * 1024];
                            Array.Fill(body, (byte)'A');
                            var hdr = Encoding.ASCII.GetBytes(
                                $"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                            await s.WriteAsync(hdr);
                            await s.WriteAsync(body);
                        }
                    }
                    catch
                    {
                        // Klien menutup koneksi lebih awal saat limit terlampaui — diharapkan.
                    }
                });
            }
        });

        var runnerPath = Path.Combine(repo, "run-opt-check.mjs");
        File.WriteAllText(
            runnerPath,
            """
            import fs from 'node:fs';
            import path from 'node:path';
            import { DatabaseSync } from 'node:sqlite';
            import { TOOL_MAP } from './src/tools.mjs';

            const root = process.env.TEST_ALLOWED_ROOT;
            const rootLower = process.env.TEST_ALLOWED_ROOT_LOWER;
            const goodZip = process.env.TEST_GOOD_ZIP;
            const slipZip = process.env.TEST_SLIP_ZIP;
            const extractDir = process.env.TEST_EXTRACT_DIR;
            const escapedPath = process.env.TEST_ESCAPED_PATH;
            const port = process.env.TEST_HTTP_PORT;

            // 1. Valid zip harus berhasil diekstrak
            await TOOL_MAP.get('unzip_file').handler({ zip_path: goodZip, destination_dir: extractDir });
            const extractedContent = fs.readFileSync(path.join(extractDir, 'sub', 'hello.txt'), 'utf8');
            if (extractedContent !== 'hello-safe') throw new Error('Valid zip extraction content mismatch');

            // 2. Zip Slip harus ditolak dan tidak boleh menulis keluar extractDir
            let slipBlocked = false;
            try {
              await TOOL_MAP.get('unzip_file').handler({ zip_path: slipZip, destination_dir: extractDir });
            } catch (err) {
              slipBlocked = String(err.message).includes('Zip Slip blocked');
            }
            if (!slipBlocked || fs.existsSync(escapedPath)) {
              throw new Error('Zip Slip was not blocked properly');
            }

            // 3. move_file & copy_file harus menolak root case-insensitive dan copy ke diri sendiri
            let moveRootBlocked = false;
            try {
              await TOOL_MAP.get('move_file').handler({ source_path: rootLower, destination_path: path.join(root, 'moved') });
            } catch (err) {
              moveRootBlocked = String(err.message).includes('Refusing to move an allowed root itself');
            }
            if (!moveRootBlocked) throw new Error('move_file did not block case-insensitive allowed root');

            const dirA = path.join(root, 'dirA');
            fs.mkdirSync(dirA, { recursive: true });
            fs.writeFileSync(path.join(dirA, 'a.txt'), 'a');

            let copySelfBlocked = false;
            try {
              await TOOL_MAP.get('copy_file').handler({ source_path: dirA, destination_path: path.join(dirA, 'sub') });
            } catch (err) {
              copySelfBlocked = String(err.message).includes('Refusing to copy a directory into itself');
            }
            if (!copySelfBlocked) throw new Error('copy_file did not block copying directory into itself');

            let copyRootBlocked = false;
            try {
              await TOOL_MAP.get('copy_file').handler({ source_path: dirA, destination_path: rootLower, overwrite: true });
            } catch (err) {
              copyRootBlocked = String(err.message).includes('Refusing to overwrite an allowed root itself');
            }
            if (!copyRootBlocked) throw new Error('copy_file did not block overwriting allowed root');

            // 4. download_file harus langsung menolak Content-Length > 50 MB tanpa buffer penuh
            let dlBlocked = false;
            try {
              await TOOL_MAP.get('download_file').handler({
                url: `http://127.0.0.1:${port}/oversized`,
                path: path.join(root, 'too-big.bin'),
              });
            } catch (err) {
              dlBlocked = String(err.message).includes('50 MB limit');
            }
            if (!dlBlocked) throw new Error('download_file did not reject oversized Content-Length');

            // 5. http_request harus memotong respons besar via streaming ke 65536 char dengan truncated=true
            const httpRes = await TOOL_MAP.get('http_request').handler({ url: `http://127.0.0.1:${port}/huge-text` });
            const httpPayload = JSON.parse(httpRes.content[0].text);
            if (!httpPayload.truncated || httpPayload.body.length !== 65536) {
              throw new Error('http_request did not truncate oversized body cleanly');
            }

            // 6. sqlite_query harus memotong hasil via iterate() sesuai max_rows
            const dbPath = path.join(root, 'sample.sqlite');
            const db = new DatabaseSync(dbPath);
            db.exec('CREATE TABLE items (id INTEGER PRIMARY KEY);');
            const ins = db.prepare('INSERT INTO items (id) VALUES (?)');
            for (let i = 1; i <= 50; i++) ins.run(i);
            db.close();

            const sqlRes = await TOOL_MAP.get('sqlite_query').handler({
              db_path: dbPath,
              query: 'SELECT id FROM items ORDER BY id',
              max_rows: 5,
            });
            const sqlPayload = JSON.parse(sqlRes.content[0].text);
            if (!sqlPayload.truncated || sqlPayload.rowCount !== 5 || sqlPayload.rows.length !== 5) {
              throw new Error('sqlite_query iterate cap failed: ' + JSON.stringify(sqlPayload));
            }

            console.log('OPTIONAL_OK');
            """);

        try
        {
            var (exit, output) = await ProcessRunner.RunCommandAsync(
                PortablePaths.ResolveNodeExe(),
                [runnerPath],
                repo,
                timeoutSeconds: 45,
                environment: new Dictionary<string, string>
                {
                    ["TEST_ALLOWED_ROOT"] = allowedRoot,
                    ["TEST_ALLOWED_ROOT_LOWER"] = allowedRoot.ToLowerInvariant(),
                    ["TEST_GOOD_ZIP"] = goodZip,
                    ["TEST_SLIP_ZIP"] = slipZip,
                    ["TEST_EXTRACT_DIR"] = extractDir,
                    ["TEST_ESCAPED_PATH"] = escapedPath,
                    ["TEST_HTTP_PORT"] = port.ToString(),
                });

            Assert.True(exit == 0 && output.Contains("OPTIONAL_OK", StringComparison.Ordinal), $"Exit={exit}, Output={output}");
            Assert.False(File.Exists(escapedPath));
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            _ = await Task.WhenAny(serveTask, Task.Delay(TimeSpan.FromSeconds(1)));
        }
    }

    [Fact]
    public void PortableToolsService_AssetPredicatesAndReleaseBodySha256Parser()
    {
        Assert.False(PortableToolsService.IsPortableGit64Asset("PortableGit-2.53.0.2-32-bit.7z.exe"));
        Assert.False(PortableToolsService.IsPortableGit64Asset("PortableGit-2.53.0.2-64-bit.7z.exe.asc"));
        Assert.False(PortableToolsService.IsPortableGit64Asset("Git-2.53.0.2-64-bit.exe"));
        Assert.True(PortableToolsService.IsPortableGit64Asset("PortableGit-2.53.0.2-64-bit.7z.exe"));

        Assert.False(PortableToolsService.IsCloudflaredWindowsAmd64Asset("cloudflared-windows-amd64.exe.sha256"));
        Assert.False(PortableToolsService.IsCloudflaredWindowsAmd64Asset("cloudflared-windows-amd64.msi"));
        Assert.True(PortableToolsService.IsCloudflaredWindowsAmd64Asset("cloudflared-windows-amd64.exe"));

        var hashCf = new string('a', 64);
        var hashCfSig = new string('b', 64);
        var cfBody = $"""
        SHA256 Checksums:
        cloudflared-windows-amd64.exe.sha256: {hashCfSig}
        cloudflared-windows-amd64.exe: {hashCf}
        """;
        Assert.Equal(hashCf, PortableToolsService.ParseReleaseBodySha256(cfBody, "cloudflared-windows-amd64.exe"));

        var hashGit32 = new string('1', 64);
        var hashGit64 = new string('2', 64);
        var gitBody = $"""
        | Filename | SHA-256 |
        | --- | --- |
        | `PortableGit-2.53.0.2-32-bit.7z.exe` | `{hashGit32}` |
        | `PortableGit-2.53.0.2-64-bit.7z.exe` | `{hashGit64}` |
        """;
        Assert.Equal(hashGit64, PortableToolsService.ParseReleaseBodySha256(gitBody, "PortableGit-2.53.0.2-64-bit.7z.exe"));

        var hashNode = new string('c', 64);
        var nodeBody = $"\uFEFF{hashNode}  node-v22.20.0-win-x64.zip\n";
        Assert.Equal(hashNode, PortableToolsService.ParseReleaseBodySha256(nodeBody, "node-v22.20.0-win-x64.zip"));
    }

    [Fact]
    public void CloudflareService_ReLoginDecisionAndSiblingFolderCredentialsCopy()
    {
        var t0 = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc);
        var oldCert = t0.AddDays(-5);
        var freshCert = t0.AddSeconds(5);

        // Login pertama: cert portable belum ada -> salin dari profil default.
        Assert.True(CloudflareService.ShouldCopyDefaultCertToPortable(false, DateTime.MinValue, true, oldCert, t0));
        // Re-login sukses: cert default baru ditulis selama sesi login -> timpa cert portable lama.
        Assert.True(CloudflareService.ShouldCopyDefaultCertToPortable(true, oldCert, true, freshCert, t0));
        // Cert default lama (tidak diperbarui saat sesi login) saat portable sudah ada -> jangan timpa.
        Assert.False(CloudflareService.ShouldCopyDefaultCertToPortable(true, oldCert, true, oldCert, t0));
        // Default cert tidak ada -> tidak menyalin.
        Assert.False(CloudflareService.ShouldCopyDefaultCertToPortable(false, DateTime.MinValue, false, DateTime.MinValue, t0));

        // Folder saudara `data\cloudflared-backup` TIDAK boleh dianggap sudah berada di `data\cloudflared`.
        var siblingDir = Path.Combine(PortablePaths.DataRoot, "cloudflared-backup");
        Directory.CreateDirectory(siblingDir);
        var siblingCreds = Path.Combine(siblingDir, "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee.json");
        File.WriteAllText(siblingCreds, """{"TunnelID":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"}""");

        var copiedPath = CloudflareService.EnsureCredentialsInPortableDir(siblingCreds);
        Assert.Equal(Path.Combine(PortablePaths.CloudflaredDir, "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee.json"), copiedPath);
        Assert.True(File.Exists(copiedPath));
    }

    [Fact]
    public async Task ProcessRunner_DrainsOutputSupportsCancellationAndRejectsNonZeroVersion()
    {
        var (exit, output) = await ProcessRunner.RunCommandAsync(
            PortablePaths.ResolveNodeExe(),
            ["-e", "for (let i = 0; i < 200; i++) console.log('LINE-' + i); console.error('ERR-FINAL');"],
            _tempRoot,
            timeoutSeconds: 15);
        Assert.Equal(0, exit);
        Assert.Contains("LINE-0", output);
        Assert.Contains("LINE-199", output);
        Assert.Contains("ERR-FINAL", output);

        // Pembatalan eksternal via CancellationToken harus menghentikan proses dan melempar OperationCanceledException.
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
        var started = DateTime.UtcNow;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProcessRunner.RunCommandAsync(
                PortablePaths.ResolveNodeExe(),
                ["-e", "setTimeout(() => {}, 10000);"],
                _tempRoot,
                timeoutSeconds: 30,
                ct: cts.Token));
        Assert.True((DateTime.UtcNow - started).TotalSeconds < 5);

        // Binary yang keluar non-zero sambil menulis error ke stderr tidak boleh dianggap sehat oleh GetVersionAsync.
        var badCmd = Path.Combine(_tempRoot, "broken-tool.cmd");
        File.WriteAllText(badCmd, "@echo off\r\necho Fatal error: missing DLL 1>&2\r\nexit /b 1\r\n");
        var ver = await ProcessRunner.GetVersionAsync(badCmd);
        Assert.Null(ver);
    }

    [Fact]
    public async Task ToolPatchService_OptionalTools_AsyncSpawnNonBlockingAndFetchUrlAndMasking()
    {
        var repo = Path.Combine(_tempRoot, "mock-async-repo");
        var allowedRoot = Path.Combine(_tempRoot, "AsyncRoot");
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        Directory.CreateDirectory(allowedRoot);

        File.WriteAllText(
            Path.Combine(repo, "src", "tools.mjs"),
            """
            import fs from 'node:fs';
            import path from 'node:path';

            const config = { allowedRoots: [process.env.TEST_ALLOWED_ROOT] };
            function resolveSafePath(p) { return path.resolve(p); }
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

        var (okApply, detailApply) = await ToolPatchService.ApplyOptionalToolsPatchAsync(
            repo,
            ["check_port", "fetch_url", "manage_env_var"]);
        Assert.True(okApply, detailApply);

        // HTTP server lokal untuk menguji fetch_url (entity invalid + kode HTML + tanpa double-decode).
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource();
        var serveTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await listener.AcceptTcpClientAsync(serverCts.Token);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var c = client;
                        await using var s = c.GetStream();
                        var buf = new byte[4096];
                        _ = await s.ReadAsync(buf);
                        var html = "<html><head><title>Doc &amp; Guide</title></head><body><pre><code>&lt;div&gt; &amp;lt; &#99999999;</code></pre></body></html>";
                        var payload = Encoding.UTF8.GetBytes(html);
                        var hdr = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                        await s.WriteAsync(hdr);
                        await s.WriteAsync(payload);
                    }
                    catch
                    {
                        // Abaikan error klien.
                    }
                });
            }
        });

        var dotenvPath = Path.Combine(allowedRoot, ".env");
        File.WriteAllLines(dotenvPath,
        [
            "SHORT_TOKEN=123456789",
            "LONG_SECRET=abcdefghijklmnop",
            "APP_MODE=portable",
        ]);

        var runnerPath = Path.Combine(repo, "run-async-check.mjs");
        File.WriteAllText(
            runnerPath,
            """
            import { TOOL_MAP } from './src/tools.mjs';

            const port = Number(process.env.TEST_HTTP_PORT);
            const dotenvPath = process.env.TEST_DOTENV_PATH;

            // 1. Pastikan check_port (yang menjalankan powershell via __mcpRunProcessAsync) tidak memblokir event loop
            let ticks = 0;
            const interval = setInterval(() => { ticks++; }, 20);
            try {
              const res = await TOOL_MAP.get('check_port').handler({ port });
              const data = JSON.parse(res.content[0].text);
              if (!data.inUse) throw new Error('check_port expected active listener port to be inUse');
            } finally {
              clearInterval(interval);
            }
            if (ticks < 2) {
              throw new Error('Event loop appears blocked during check_port (ticks=' + ticks + ')');
            }

            // 2. Pastikan fetch_url tidak melempar RangeError, menjaga <div> di dalam code block, dan tidak double-decode &amp;lt;
            const fetchRes = await TOOL_MAP.get('fetch_url').handler({ url: `http://127.0.0.1:${port}/doc` });
            const fetchData = JSON.parse(fetchRes.content[0].text);
            if (fetchData.title !== 'Doc & Guide') throw new Error('Unexpected title: ' + fetchData.title);
            if (!fetchData.markdown.includes('<div> &lt; &#99999999;')) {
              throw new Error('fetch_url entity decoding wrong: ' + fetchData.markdown);
            }

            // 3. Pastikan manage_env_var memakai aturan masking ketat (<12 char -> ****, >=12 -> ****last4)
            const envRes = await TOOL_MAP.get('manage_env_var').handler({ source: 'dotenv', env_path: dotenvPath });
            const envData = JSON.parse(envRes.content[0].text);
            const byKey = Object.fromEntries(envData.variables.map((v) => [v.key, v.value]));
            if (byKey.SHORT_TOKEN !== '****') throw new Error('SHORT_TOKEN should be ****, got: ' + byKey.SHORT_TOKEN);
            if (byKey.LONG_SECRET !== '****mnop') throw new Error('LONG_SECRET should be ****mnop, got: ' + byKey.LONG_SECRET);
            if (byKey.APP_MODE !== 'portable') throw new Error('APP_MODE mismatch: ' + byKey.APP_MODE);

            console.log('BATCH2_ASYNC_OK');
            """);

        try
        {
            var (exit, output) = await ProcessRunner.RunCommandAsync(
                PortablePaths.ResolveNodeExe(),
                [runnerPath],
                repo,
                timeoutSeconds: 45,
                environment: new Dictionary<string, string>
                {
                    ["TEST_ALLOWED_ROOT"] = allowedRoot,
                    ["TEST_HTTP_PORT"] = port.ToString(),
                    ["TEST_DOTENV_PATH"] = dotenvPath,
                });

            Assert.True(exit == 0 && output.Contains("BATCH2_ASYNC_OK", StringComparison.Ordinal), $"Exit={exit}, Output={output}");
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            _ = await Task.WhenAny(serveTask, Task.Delay(TimeSpan.FromSeconds(1)));
        }
    }

    [Fact]
    public async Task SetupService_CloneRepoHandlesTrailingSlashOnExistingRepo()
    {
        var repo = Path.Combine(_tempRoot, "existing-mcp");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Directory.CreateDirectory(Path.Combine(repo, "src"));
        File.WriteAllText(
            Path.Combine(repo, "src", "tools.mjs"),
            """
            export const TOOLS = [
              { name: 'write_file' },
              { name: 'edit_file' },
              { name: 'delete_file' },
              { name: 'delete_directory' },
              { name: 'create_directory' },
            ];
            """);

        var setup = new SetupService();
        var (ok, detail) = await setup.CloneRepoAsync(repo + Path.DirectorySeparatorChar, _ => { });
        Assert.True(ok, detail);
        Assert.Contains("already cloned", detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FallbackStateMachine_SwitchesAfterThreeFailuresRecoversAndDiscardsStaleGeneration()
    {
        var sm = new FallbackStateMachine();
        sm.SetPrimary("Cloudflare");

        var gen = sm.Generation;
        Assert.Equal(FallbackAction.None, sm.Evaluate(gen, true, true, false, false, true).Action);
        Assert.Equal(FallbackAction.None, sm.Evaluate(gen, true, true, false, false, true).Action);
        var switched = sm.Evaluate(gen, true, true, false, false, true);
        Assert.Equal(FallbackAction.SwitchedToBackup, switched.Action);
        Assert.Equal("Frp", switched.ActiveTunnel);
        Assert.Equal("Frp", sm.ActiveTunnel);
        Assert.NotEqual(gen, sm.Generation);

        // Hasil probe basi dengan generasi lama harus dibuang.
        Assert.Equal(FallbackAction.None, sm.Evaluate(gen, true, true, false, true, false).Action);
        Assert.Equal("Frp", sm.ActiveTunnel);

        // Primary pulih 3x berturut-turut -> kembali ke Cloudflare.
        var gen2 = sm.Generation;
        Assert.Equal(FallbackAction.None, sm.Evaluate(gen2, true, true, false, true, true).Action);
        Assert.Equal(FallbackAction.None, sm.Evaluate(gen2, true, true, false, true, true).Action);
        var recovered = sm.Evaluate(gen2, true, true, false, true, true);
        Assert.Equal(FallbackAction.SwitchedBackToPrimary, recovered.Action);
        Assert.Equal("Cloudflare", recovered.ActiveTunnel);
    }

    [Fact]
    public void FallbackStateMachine_WarnsOnceWhenBothDownAndSwitchesWhenBackupRecovers()
    {
        var sm = new FallbackStateMachine();
        sm.SetPrimary("Cloudflare");
        var gen = sm.Generation;

        Assert.Equal(FallbackAction.None, sm.Evaluate(gen, true, true, false, false, false).Action);
        Assert.Equal(FallbackAction.None, sm.Evaluate(gen, true, true, false, false, false).Action);
        var warn = sm.Evaluate(gen, true, true, false, false, false);
        Assert.Equal(FallbackAction.BothUnreachableWarning, warn.Action);
        Assert.Equal("Cloudflare", sm.ActiveTunnel);

        // Tick ke-4 saat keduanya masih mati tidak boleh mengulang warning.
        Assert.Equal(FallbackAction.None, sm.Evaluate(gen, true, true, false, false, false).Action);

        // Begitu backup pulih sementara primary masih mati (streak >= 3), langsung pindah ke backup.
        var switched = sm.Evaluate(gen, true, true, false, false, true);
        Assert.Equal(FallbackAction.SwitchedToBackup, switched.Action);
        Assert.Equal("Frp", sm.ActiveTunnel);
    }

    [Fact]
    public void FallbackStateMachine_InstantProcessExitSwitchAndBoundedQuickTunnelWarmup()
    {
        var sm = new FallbackStateMachine();
        sm.SetPrimary("Cloudflare");

        // Proses primary mati sementara backup sehat -> failover instan di tick pertama.
        var instantFailover = sm.Evaluate(sm.Generation, isTunnelRunning: false, isFrpRunning: true, false, false, true);
        Assert.Equal(FallbackAction.SwitchedToBackup, instantFailover.Action);
        Assert.Equal("Frp", sm.ActiveTunnel);

        // Proses backup mati sementara primary sehat -> pulih instan di tick pertama.
        var instantRecovery = sm.Evaluate(sm.Generation, isTunnelRunning: true, isFrpRunning: false, false, true, false);
        Assert.Equal(FallbackAction.SwitchedBackToPrimary, instantRecovery.Action);
        Assert.Equal("Cloudflare", sm.ActiveTunnel);

        // Quick Tunnel warm-up: 6 tick pertama tidak dihitung gagal; setelah itu 3 tick gagal -> failover.
        var gen = sm.Generation;
        for (var i = 0; i < FallbackStateMachine.QuickTunnelMaxWarmupTicks; i++)
        {
            Assert.Equal(FallbackAction.None, sm.Evaluate(gen, true, true, cloudflareWaitingForUrl: true, cloudflareOk: false, frpOk: true).Action);
        }

        Assert.Equal(FallbackAction.None, sm.Evaluate(gen, true, true, cloudflareWaitingForUrl: true, cloudflareOk: false, frpOk: true).Action);
        Assert.Equal(FallbackAction.None, sm.Evaluate(gen, true, true, cloudflareWaitingForUrl: true, cloudflareOk: false, frpOk: true).Action);
        var afterWarmup = sm.Evaluate(gen, true, true, cloudflareWaitingForUrl: true, cloudflareOk: false, frpOk: true);
        Assert.Equal(FallbackAction.SwitchedToBackup, afterWarmup.Action);
        Assert.Equal("Frp", sm.ActiveTunnel);
    }

    [Fact]
    public void CloudflareService_NormalizeDomainAndPortablePathsIsInsideDataRoot()
    {
        Assert.Equal("mcp.example.test", CloudflareService.NormalizeDomain("https://mcp.example.test/"));
        Assert.Equal("mcp.example.test", CloudflareService.NormalizeDomain("http://mcp.example.test/mcp"));
        Assert.Equal("mcp.example.test", CloudflareService.NormalizeDomain("https://http://mcp.example.test/path?q=1"));
        Assert.Equal("mcp.example.test", CloudflareService.NormalizeDomain("  mcp.example.test. "));
        Assert.Equal(string.Empty, CloudflareService.NormalizeDomain("   "));

        Assert.True(PortablePaths.IsInsideDataRoot(PortablePaths.DataRoot));
        Assert.True(PortablePaths.IsInsideDataRoot(PortablePaths.CloudflaredExe));
        Assert.False(PortablePaths.IsInsideDataRoot(Path.Combine(PortablePaths.AppRoot, "data-backup", "tool.exe")));
        Assert.False(PortablePaths.IsInsideDataRoot(@"C:\Windows\System32\cmd.exe"));
    }

    [Fact]
    public async Task ManagedProcess_FiresExitedOnceOnNaturalExitAndRefusesStartAfterDispose()
    {
        var exitCount = 0;
        var exitedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawHi = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var mp = new ManagedProcess();
        mp.Exited += _ =>
        {
            Interlocked.Increment(ref exitCount);
            exitedTcs.TrySetResult();
        };

        var started = mp.Start(
            PortablePaths.ResolveNodeExe(),
            ["-e", "console.log('hi-managed');"],
            _tempRoot,
            (_, line) =>
            {
                if (line.Contains("hi-managed", StringComparison.Ordinal))
                {
                    sawHi.TrySetResult();
                }
            });

        Assert.True(started);
        await Task.WhenAll(exitedTcs.Task, sawHi.Task).WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(100);
        Assert.Equal(1, Volatile.Read(ref exitCount));
        Assert.False(mp.IsRunning);

        mp.Dispose();
        Assert.False(mp.Start(PortablePaths.ResolveNodeExe(), ["-v"], _tempRoot, (_, _) => { }));
    }

    [Fact]
    public void AppUpdateService_BuildUpdateSwapScriptUsesCrlfAndAsciiTemplate()
    {
        var script = AppUpdateService.BuildUpdateSwapScript(
            12345,
            @"C:\App 100%\MCPilotUI.exe",
            @"C:\App 100%\MCPilotUI.exe.new",
            @"C:\App 100%\MCPilotUI.exe.old");

        // Every line break must be CRLF (\r\n); bare LF breaks cmd.exe after chcp 65001.
        Assert.Contains("\r\n", script);
        Assert.DoesNotContain("\n", script.Replace("\r\n", string.Empty, StringComparison.Ordinal));
        // Template must stay pure ASCII (no Unicode dashes in REM comments).
        Assert.All(script, c => Assert.True(c <= 127, $"Unexpected non-ASCII character U+{(int)c:X4} in swap script."));
        Assert.Contains(@"set ""TARGET=C:\App 100%%\MCPilotUI.exe""", script);
        Assert.Contains(@"start """" ""%TARGET%""", script);
        Assert.Contains(@"(goto) 2>NUL & del /F /Q ""%~f0""", script);
    }

    [Fact]
    public async Task AppUpdateService_UpdateSwapScriptExecutesCleanlyOnWindowsCmd()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (var dirName in new[] { "App (v1.1.2) 100%", "MCPilot \u2014 Test & Dev" })
        {
            var appDir = Path.Combine(_tempRoot, dirName);
            var dlDir = Path.Combine(appDir, "data", "downloads");
            Directory.CreateDirectory(dlDir);

            var target = Path.Combine(appDir, "MCPilotUI.exe");
            var staged = Path.Combine(appDir, "MCPilotUI.exe.new");
            var backup = Path.Combine(appDir, "MCPilotUI.exe.old");
            var marker = Path.Combine(appDir, "launched.txt");
            File.WriteAllText(target, "OLD_BINARY");
            File.WriteAllText(staged, "NEW_BINARY");

            // Start a short-lived dummy process so :wait_exit loops at least once.
            using var dummy = Process.Start(new ProcessStartInfo
            {
                FileName = "ping.exe",
                Arguments = "-n 2 127.0.0.1",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            var pid = dummy.Id;

            var scriptPath = Path.Combine(dlDir, $"mcpilotui-update-{pid}.cmd");
            var launchOverride = $"echo LAUNCHED > \"{marker.Replace("%", "%%")}\"";
            var script = AppUpdateService.BuildUpdateSwapScript(pid, target, staged, backup, launchOverride);
            File.WriteAllText(scriptPath, script, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            using var cmd = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                WorkingDirectory = appDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                Arguments = $"/d /c \"\"{scriptPath}\"\"",
            })!;

            var stderrTask = cmd.StandardError.ReadToEndAsync();
            var stdoutTask = cmd.StandardOutput.ReadToEndAsync();
            await cmd.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
            await dummy.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var stderr = await stderrTask;
            _ = await stdoutTask;

            Assert.Equal(0, cmd.ExitCode);
            Assert.Equal(string.Empty, stderr.Trim());
            Assert.True(File.Exists(target), $"Target missing for '{dirName}'.");
            Assert.Equal("NEW_BINARY", File.ReadAllText(target));
            Assert.False(File.Exists(staged), $"Staged file left behind for '{dirName}'.");
            Assert.False(File.Exists(backup), $"Backup file left behind for '{dirName}'.");
            Assert.False(File.Exists(scriptPath), $"Update .cmd left behind for '{dirName}'.");
            Assert.True(File.Exists(marker), $"Launch command did not run for '{dirName}'.");
        }
    }

    [Fact]
    public async Task AppUpdateService_UpdateSwapScriptRollsBackBackupWhenStagedFileMissing()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var appDir = Path.Combine(_tempRoot, "Rollback & Test 100%");
        var dlDir = Path.Combine(appDir, "data", "downloads");
        Directory.CreateDirectory(dlDir);

        var target = Path.Combine(appDir, "MCPilotUI.exe");
        var missingStaged = Path.Combine(appDir, "MCPilotUI.exe.new");
        var backup = Path.Combine(appDir, "MCPilotUI.exe.old");
        var marker = Path.Combine(appDir, "launched.txt");
        File.WriteAllText(target, "ORIGINAL_BINARY");

        // Use a non-existent PID so :wait_exit exits immediately and hits :swap_exe rollback.
        const int exitedPid = 999999;
        var scriptPath = Path.Combine(dlDir, "mcpilotui-rollback.cmd");
        var launchOverride = $"echo LAUNCHED > \"{marker.Replace("%", "%%")}\"";
        var script = AppUpdateService.BuildUpdateSwapScript(exitedPid, target, missingStaged, backup, launchOverride);
        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        using var cmd = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            WorkingDirectory = appDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            Arguments = $"/d /c \"\"{scriptPath}\"\"",
        })!;

        var stderrTask = cmd.StandardError.ReadToEndAsync();
        var stdoutTask = cmd.StandardOutput.ReadToEndAsync();
        await cmd.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
        var stderr = await stderrTask;
        _ = await stdoutTask;

        Assert.Equal(0, cmd.ExitCode);
        Assert.Equal(string.Empty, stderr.Trim());
        Assert.True(File.Exists(target), "Original binary must be restored after rollback.");
        Assert.Equal("ORIGINAL_BINARY", File.ReadAllText(target));
        Assert.False(File.Exists(backup), "Backup file must be moved back to target.");
        Assert.False(File.Exists(marker), "Launch command must not run when swap fails and rolls back.");
        Assert.False(File.Exists(scriptPath), "Update .cmd must still self-delete after rollback.");
    }

    [Fact]
    public async Task PortableToolsService_AssetDigestParserAndMandatorySha256Verification()
    {
        Assert.True(PortableToolsService.IsValidSha256(PortableToolsService.FallbackCloudflaredSha256));
        Assert.True(PortableToolsService.IsValidSha256(PortableToolsService.FallbackGitSha256));

        var validHash = new string('a', 64);
        Assert.Equal(validHash, PortableToolsService.ParseAssetDigestSha256("sha256:" + validHash.ToUpperInvariant()));
        Assert.Equal(validHash, PortableToolsService.ParseAssetDigestSha256(validHash));
        Assert.Null(PortableToolsService.ParseAssetDigestSha256("sha256:tooshort"));
        Assert.Null(PortableToolsService.ParseAssetDigestSha256("sha256:" + new string('z', 64)));
        Assert.Null(PortableToolsService.ParseAssetDigestSha256(null));

        // API result with valid SHA-256 is preferred.
        var live = PortableToolsService.ResolveVerifiedDownload(
            ("https://example.test/live.exe", "live.exe", validHash),
            "https://example.test/fallback.exe",
            "fallback.exe",
            PortableToolsService.FallbackCloudflaredSha256);
        Assert.False(live.UsedFallback);
        Assert.Equal("https://example.test/live.exe", live.DownloadUrl);
        Assert.Equal(validHash, live.ExpectedSha256);

        // API result missing SHA-256 MUST fall back to pinned release + pinned SHA-256.
        var noHashFallback = PortableToolsService.ResolveVerifiedDownload(
            ("https://example.test/unverified.exe", "unverified.exe", null),
            "https://example.test/fallback.exe",
            "fallback.exe",
            PortableToolsService.FallbackCloudflaredSha256);
        Assert.True(noHashFallback.UsedFallback);
        Assert.Equal("https://example.test/fallback.exe", noHashFallback.DownloadUrl);
        Assert.Equal(PortableToolsService.FallbackCloudflaredSha256, noHashFallback.ExpectedSha256);

        // Null API result (e.g. GitHub rate limit) MUST fall back to pinned release + pinned SHA-256.
        var nullApiFallback = PortableToolsService.ResolveVerifiedDownload(
            null,
            "https://example.test/git-fallback.exe",
            "PortableGit-2.53.0.2-64-bit.7z.exe",
            PortableToolsService.FallbackGitSha256);
        Assert.True(nullApiFallback.UsedFallback);
        Assert.Equal(PortableToolsService.FallbackGitSha256, nullApiFallback.ExpectedSha256);

        // Mandatory SHA-256 file verification: rejects missing, invalid, and mismatched checksums.
        var sampleFile = Path.Combine(_tempRoot, "sample.bin");
        await File.WriteAllBytesAsync(sampleFile, Encoding.UTF8.GetBytes("mcpilot-verify-payload"));
        var expectedActual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes("mcpilot-verify-payload"))).ToLowerInvariant();

        var (missingOk, missingMsg) = await PortableToolsService.VerifyFileSha256Async(sampleFile, null, "cloudflared");
        Assert.False(missingOk);
        Assert.Contains("missing or invalid", missingMsg, StringComparison.OrdinalIgnoreCase);

        var (mismatchOk, mismatchMsg) = await PortableToolsService.VerifyFileSha256Async(sampleFile, new string('0', 64), "PortableGit");
        Assert.False(mismatchOk);
        Assert.Contains("mismatch", mismatchMsg, StringComparison.OrdinalIgnoreCase);

        var (matchOk, matchMsg) = await PortableToolsService.VerifyFileSha256Async(sampleFile, expectedActual.ToUpperInvariant(), "PortableGit");
        Assert.True(matchOk, matchMsg);
        Assert.Contains("verified", matchMsg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SetupService_UsesPinnedMcpilotServerRepository()
    {
        Assert.Equal("https://github.com/aozora-kenzu/mcpilot-server.git", SetupService.RepoUrl);
        Assert.DoesNotContain("antigravity-gemini-mcp", SetupService.RepoUrl, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(40, SetupService.PinnedCommit.Length);
        Assert.All(SetupService.PinnedCommit, c => Assert.True(Uri.IsHexDigit(c), $"Invalid hex char '{c}' in PinnedCommit."));
    }
}

