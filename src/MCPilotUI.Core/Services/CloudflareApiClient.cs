using System.Net.Http.Headers;
using System.Text.Json;

namespace MCPilotUI.Core.Services;

/// <summary>
/// Klien Cloudflare API minimal untuk menghapus Tunnel Zero Trust dan DNS record
/// secara remote hanya bermodalkan API Token (Account ID & Zone ID dideteksi otomatis).
/// </summary>
public static class CloudflareApiClient
{
    private const string ApiHost = "api.cloudflare.com";
    private static readonly string ApiBase = "https://" + ApiHost + "/client/v4";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    static CloudflareApiClient()
    {
        var ver = AppUpdateService.GetCurrentVersionTag().TrimStart('v');
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("MCPilotUI/" + ver);
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    private static HttpRequestMessage BuildRequest(HttpMethod method, string pathAndQuery, string token)
    {
        var request = new HttpRequestMessage(method, ApiBase + pathAndQuery);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    /// <summary>Memparsing status success & pesan error pertama dari respons JSON Cloudflare API.</summary>
    public static (bool Success, string Message) ParseApiResult(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("success", out var ok) && ok.GetBoolean())
            {
                return (true, string.Empty);
            }

            if (root.TryGetProperty("errors", out var errors) &&
                errors.ValueKind == JsonValueKind.Array &&
                errors.GetArrayLength() > 0)
            {
                var first = errors[0];
                var code = first.TryGetProperty("code", out var c) ? c.GetRawText() : "?";
                var message = first.TryGetProperty("message", out var m) ? m.GetString() ?? string.Empty : string.Empty;
                return (false, $"Cloudflare API error {code}: {message}");
            }

            return (false, "Cloudflare API returned success=false with no error detail.");
        }
        catch
        {
            return (false, "Cloudflare API returned an unreadable response.");
        }
    }

    /// <summary>
    /// Mencocokkan domain ke zona yang paling spesifik dari respons JSON `GET /zones`,
    /// sekaligus mengambil `account.id` milik zona tersebut.
    /// </summary>
    public static (string? ZoneId, string? AccountId, string? ZoneName) FindMatchingZoneFromJson(string json, string domain)
    {
        var cleanDomain = domain.Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(cleanDomain))
        {
            return (null, null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                result.ValueKind != JsonValueKind.Array)
            {
                return (null, null, null);
            }

            string? bestZoneId = null;
            string? bestAccountId = null;
            string? bestZoneName = null;

            foreach (var zone in result.EnumerateArray())
            {
                var zId = zone.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                var zName = zone.TryGetProperty("name", out var nameEl) ? nameEl.GetString()?.Trim().TrimEnd('.') : null;
                if (string.IsNullOrWhiteSpace(zId) || string.IsNullOrWhiteSpace(zName))
                {
                    continue;
                }

                var isMatch = cleanDomain.Equals(zName, StringComparison.OrdinalIgnoreCase) ||
                              cleanDomain.EndsWith("." + zName, StringComparison.OrdinalIgnoreCase);
                if (!isMatch)
                {
                    continue;
                }

                if (bestZoneName is null || zName.Length > bestZoneName.Length)
                {
                    bestZoneId = zId;
                    bestZoneName = zName;
                    bestAccountId = zone.TryGetProperty("account", out var acc) &&
                                    acc.ValueKind == JsonValueKind.Object &&
                                    acc.TryGetProperty("id", out var accId)
                        ? accId.GetString()
                        : null;
                }
            }

            return (bestZoneId, bestAccountId, bestZoneName);
        }
        catch
        {
            return (null, null, null);
        }
    }

    /// <summary>Mengambil Account ID pertama dari respons JSON `GET /accounts`.</summary>
    public static string? ParseFirstAccountIdFromJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                result.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var account in result.EnumerateArray())
            {
                if (account.TryGetProperty("id", out var idEl))
                {
                    var id = idEl.GetString();
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        return id;
                    }
                }
            }
        }
        catch
        {
            // Abaikan JSON tidak valid.
        }

        return null;
    }

    /// <summary>Mendeteksi Zone ID (dan Account ID) secara otomatis dari domain memakai API Token saja.</summary>
    public static async Task<(bool Ok, string? ZoneId, string? AccountId, string Detail)> ResolveZoneForDomainAsync(
        string token,
        string domain)
    {
        try
        {
            for (var page = 1; page <= 5; page++)
            {
                var path = $"/zones?per_page=50&page={page}";
                using var response = await Http.SendAsync(BuildRequest(HttpMethod.Get, path, token));
                var body = await response.Content.ReadAsStringAsync();
                var (ok, message) = ParseApiResult(body);
                if (!ok)
                {
                    return (false, null, null, "Could not resolve Cloudflare zone: " + message);
                }

                var (zoneId, accountId, zoneName) = FindMatchingZoneFromJson(body, domain);
                if (!string.IsNullOrWhiteSpace(zoneId))
                {
                    return (true, zoneId, accountId, $"Resolved zone '{zoneName}' automatically.");
                }

                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("result_info", out var info) &&
                    info.TryGetProperty("total_pages", out var totalPages) &&
                    totalPages.TryGetInt32(out var total) &&
                    page >= total)
                {
                    break;
                }
            }

            return (false, null, null, $"No matching Cloudflare zone found for '{domain}' with this API token.");
        }
        catch (Exception ex)
        {
            return (false, null, null, "Could not reach Cloudflare API to resolve zone: " + ex.Message);
        }
    }

    /// <summary>Mendeteksi Account ID dari `GET /accounts` sebagai fallback jika belum didapat dari kredensial/zona.</summary>
    public static async Task<(bool Ok, string? AccountId, string Detail)> ResolveAccountIdAsync(string token)
    {
        try
        {
            using var response = await Http.SendAsync(BuildRequest(HttpMethod.Get, "/accounts?per_page=50", token));
            var body = await response.Content.ReadAsStringAsync();
            var (ok, message) = ParseApiResult(body);
            if (!ok)
            {
                return (false, null, "Could not resolve Cloudflare Account ID: " + message);
            }

            var accountId = ParseFirstAccountIdFromJson(body);
            return string.IsNullOrWhiteSpace(accountId)
                ? (false, null, "No Cloudflare account returned for this API token.")
                : (true, accountId, "Resolved Cloudflare Account ID automatically.");
        }
        catch (Exception ex)
        {
            return (false, null, "Could not reach Cloudflare API to resolve Account ID: " + ex.Message);
        }
    }

    /// <summary>Menghapus tunnel di Zero Trust: DELETE /accounts/{accountId}/cfd_tunnel/{tunnelId}.</summary>
    public static async Task<(bool Ok, string Detail)> DeleteTunnelAsync(string token, string accountId, string tunnelId)
    {
        try
        {
            var path = $"/accounts/{Uri.EscapeDataString(accountId)}/cfd_tunnel/{Uri.EscapeDataString(tunnelId)}";
            using var response = await Http.SendAsync(BuildRequest(HttpMethod.Delete, path, token));
            var body = await response.Content.ReadAsStringAsync();
            var (success, message) = ParseApiResult(body);
            if (success)
            {
                return (true, $"Tunnel {tunnelId} deleted in Cloudflare Zero Trust.");
            }

            if (message.Contains("404", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("not found", StringComparison.OrdinalIgnoreCase))
            {
                return (true, $"Tunnel {tunnelId} was already removed in Cloudflare Zero Trust.");
            }

            return (false, "Could not delete tunnel in Cloudflare Zero Trust: " + message);
        }
        catch (Exception ex)
        {
            return (false, "Could not reach Cloudflare API to delete tunnel: " + ex.Message);
        }
    }

    /// <summary>Menghapus semua DNS record pada zona yang namanya persis sama dengan domain.</summary>
    public static async Task<(bool Ok, string Detail, int DeletedCount)> DeleteDnsRecordsAsync(
        string token,
        string zoneId,
        string domain)
    {
        try
        {
            var listPath = $"/zones/{Uri.EscapeDataString(zoneId)}/dns_records?name={Uri.EscapeDataString(domain)}&per_page=100";
            using var listResponse = await Http.SendAsync(BuildRequest(HttpMethod.Get, listPath, token));
            var listBody = await listResponse.Content.ReadAsStringAsync();
            var (listOk, listMessage) = ParseApiResult(listBody);
            if (!listOk)
            {
                return (false, $"Could not list DNS records for {domain}: {listMessage}", 0);
            }

            var recordIds = new List<string>();
            using (var doc = JsonDocument.Parse(listBody))
            {
                if (doc.RootElement.TryGetProperty("result", out var result) &&
                    result.ValueKind == JsonValueKind.Array)
                {
                    foreach (var record in result.EnumerateArray())
                    {
                        var name = record.TryGetProperty("name", out var n) ? n.GetString() : null;
                        var id = record.TryGetProperty("id", out var i) ? i.GetString() : null;
                        if (string.Equals(name, domain, StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(id))
                        {
                            recordIds.Add(id!);
                        }
                    }
                }
            }

            if (recordIds.Count == 0)
            {
                return (true, $"No DNS record found for {domain} in Cloudflare (already deleted).", 0);
            }

            var deleted = 0;
            foreach (var recordId in recordIds)
            {
                var deletePath = $"/zones/{Uri.EscapeDataString(zoneId)}/dns_records/{Uri.EscapeDataString(recordId)}";
                using var deleteResponse = await Http.SendAsync(BuildRequest(HttpMethod.Delete, deletePath, token));
                var deleteBody = await deleteResponse.Content.ReadAsStringAsync();
                var (ok, message) = ParseApiResult(deleteBody);
                if (!ok)
                {
                    return (false, $"Deleted {deleted} DNS record(s) for {domain}, then failed: {message}", deleted);
                }

                deleted++;
            }

            return (true, $"Deleted {deleted} DNS record(s) for {domain} in Cloudflare.", deleted);
        }
        catch (Exception ex)
        {
            return (false, "Could not reach Cloudflare API to delete DNS record: " + ex.Message, 0);
        }
    }
}
