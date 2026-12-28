using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace BatteryH.Services;

public sealed class UpdateCheckResult
{
    public bool Success { get; init; }
    public bool HasUpdate { get; init; }
    public Version CurrentVersion { get; init; } = new(1, 0, 0);
    public Version? LatestVersion { get; init; }
    public string? LatestTag { get; init; }
    public string? InstallerDownloadUrl { get; init; }
    public string? InstallerFileName { get; init; }
    public string? ReleasePageUrl { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Checks the latest BatteryH release on GitHub via the rate-limit-free /releases/latest
/// HTTP 302 redirect (immune to api.github.com 60 req/hr HTTP 403 limits on shared networks),
/// with GitHub REST API as fallback. Downloads &amp; launches the installer only when requested by the user.
/// </summary>
public sealed class UpdateService
{
    private const string RepoSlug = "TanNX072906/BatteryH";
    private const string LatestReleaseRedirectUrl = $"https://github.com/{RepoSlug}/releases/latest";
    private const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoSlug}/releases/latest";

    private static readonly HttpClient NoRedirectHttp = CreateHttpClient(allowAutoRedirect: false);
    private static readonly HttpClient ApiHttp = CreateHttpClient(allowAutoRedirect: true);

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? new Version(1, 0, 0) : new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    public static string CurrentVersionDisplay => $"v{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    private static HttpClient CreateHttpClient(bool allowAutoRedirect)
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = allowAutoRedirect,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"BatteryH/{CurrentVersionDisplay}");
        return client;
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        var current = CurrentVersion;

        // 1. Primary: Rate-limit-free GitHub /releases/latest 302 redirect (never hits HTTP 403!)
        var redirectResult = await CheckViaRedirectAsync(current, ct);
        if (redirectResult.Success)
        {
            return redirectResult;
        }

        // 2. Fallback: GitHub REST API
        return await CheckViaApiAsync(current, ct);
    }

    private static async Task<UpdateCheckResult> CheckViaRedirectAsync(Version current, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, LatestReleaseRedirectUrl);
            using var resp = await NoRedirectHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

            var location = resp.Headers.Location?.ToString();
            if (string.IsNullOrWhiteSpace(location))
            {
                // Retry with GET if HEAD was rejected
                using var getResp = await NoRedirectHttp.GetAsync(LatestReleaseRedirectUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                location = getResp.Headers.Location?.ToString();
            }

            if (string.IsNullOrWhiteSpace(location))
            {
                return new UpdateCheckResult { Success = false, CurrentVersion = current, ErrorMessage = "Không nhận được chuyển hướng từ GitHub." };
            }

            // Expected format: https://github.com/TanNX072906/BatteryH/releases/tag/v1.3.2
            const string marker = "/releases/tag/";
            var idx = location.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return new UpdateCheckResult { Success = false, CurrentVersion = current, ErrorMessage = "Không tìm thấy tag phiên bản mới." };
            }

            var tag = location[(idx + marker.Length)..].Trim().TrimEnd('/');
            if (!TryParseVersion(tag, out var latest))
            {
                return new UpdateCheckResult { Success = false, CurrentVersion = current, ErrorMessage = $"Không đọc được phiên bản ({tag})." };
            }

            var verStr = $"{latest.Major}.{latest.Minor}.{latest.Build}";
            var installerName = $"BatteryH-Setup-{verStr}.exe";
            var downloadUrl = $"https://github.com/{RepoSlug}/releases/download/{tag}/{installerName}";
            var releaseUrl = location.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? location
                : $"https://github.com{location}";

            return new UpdateCheckResult
            {
                Success = true,
                HasUpdate = latest > current,
                CurrentVersion = current,
                LatestVersion = latest,
                LatestTag = tag,
                InstallerFileName = installerName,
                InstallerDownloadUrl = downloadUrl,
                ReleasePageUrl = releaseUrl
            };
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult { Success = false, CurrentVersion = current, ErrorMessage = "Hết thời gian kết nối tới GitHub." };
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult { Success = false, CurrentVersion = current, ErrorMessage = $"Lỗi kết nối: {ex.Message}" };
        }
    }

    private static async Task<UpdateCheckResult> CheckViaApiAsync(Version current, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await ApiHttp.SendAsync(req, ct);
            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = current,
                    ErrorMessage = $"Không thể kiểm tra cập nhật (HTTP {(int)response.StatusCode})."
                };
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;

            var tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : null;
            var htmlUrl = root.TryGetProperty("html_url", out var urlProp) ? urlProp.GetString() : null;

            if (!TryParseVersion(tagName, out var latest))
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = current,
                    ErrorMessage = "Không đọc được phiên bản từ GitHub Release."
                };
            }

            string? installerUrl = null;
            string? installerName = null;

            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsProp.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nProp) ? nProp.GetString() : null;
                    var dlUrl = asset.TryGetProperty("browser_download_url", out var dProp) ? dProp.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(name) &&
                        !string.IsNullOrWhiteSpace(dlUrl) &&
                        name.StartsWith("BatteryH-Setup-", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        installerName = name;
                        installerUrl = dlUrl;
                        break;
                    }
                }
            }

            return new UpdateCheckResult
            {
                Success = true,
                HasUpdate = latest > current,
                CurrentVersion = current,
                LatestVersion = latest,
                LatestTag = tagName,
                InstallerDownloadUrl = installerUrl,
                InstallerFileName = installerName,
                ReleasePageUrl = htmlUrl
            };
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                Success = false,
                CurrentVersion = current,
                ErrorMessage = $"Lỗi kết nối: {ex.Message}"
            };
        }
    }

    public async Task<string> DownloadInstallerAsync(
        UpdateCheckResult update,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.InstallerDownloadUrl))
        {
            throw new InvalidOperationException("Không tìm thấy file cài đặt (.exe) trong bản phát hành mới.");
        }

        var fileName = string.IsNullOrWhiteSpace(update.InstallerFileName)
            ? $"BatteryH-Setup-{update.LatestVersion}.exe"
            : update.InstallerFileName;

        var destPath = Path.Combine(Path.GetTempPath(), fileName);

        using var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd($"BatteryH/{CurrentVersionDisplay}");

        using var response = await downloadClient.GetAsync(update.InstallerDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var totalBytes = response.Content.Headers.ContentLength ?? -1L;
        await using var contentStream = await response.Content.ReadAsStreamAsync(ct);
        await using var fileStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long totalRead = 0;
        int read;
        while ((read = await contentStream.ReadAsync(buffer, ct)) > 0)
        {
            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
            totalRead += read;
            if (totalBytes > 0)
            {
                progress?.Report(Math.Clamp(totalRead * 100.0 / totalBytes, 0, 100));
            }
        }

        progress?.Report(100);
        return destPath;
    }

    public static void LaunchInstallerForUpgrade(string installerPath)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = installerPath,
            Arguments = "/SILENT /NORESTART",
            UseShellExecute = true
        });
    }

    private static bool TryParseVersion(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;

        var cleaned = tag.Trim().TrimStart('v', 'V');
        var dashIdx = cleaned.IndexOf('-');
        if (dashIdx > 0) cleaned = cleaned[..dashIdx];

        if (!Version.TryParse(cleaned, out var parsed)) return false;
        version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
        return true;
    }
}
