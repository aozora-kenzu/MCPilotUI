using System.Net;
using System.Net.Sockets;
using System.Text;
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
}

