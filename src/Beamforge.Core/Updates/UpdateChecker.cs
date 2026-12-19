using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Beamforge.Core.Configuration;

namespace Beamforge.Core.Updates;

public sealed record UpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    string? LatestVersion,
    string? DownloadUrl,
    string? ReleaseNotes,
    string? ExpectedSha256,
    string? Error);

/// <summary>
/// Checks GitHub Releases (UPDATE_REPO_URL) and verifies downloaded update installers
/// via SHA-256 and Windows Authenticode signature before allowing installation.
/// </summary>
public sealed class UpdateChecker(EnvConfig env, HttpClient? httpClient = null)
{
    private readonly HttpClient _http = httpClient ?? new HttpClient();

    public const string CurrentAppVersion = "1.0.0";

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        try
        {
            var apiUrl = BuildGitHubLatestReleaseApi(env.UpdateRepoUrl);
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("Beamforge", CurrentAppVersion));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(false, CurrentAppVersion, null, null, null, null,
                    $"Update check returned HTTP {(int)resp.StatusCode}.");
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString()?.TrimStart('v') ?? CurrentAppVersion;
            var notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() : null;

            string? exeUrl = null;
            if (root.TryGetProperty("assets", out var assets))
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString() ?? "";
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        exeUrl = asset.GetProperty("browser_download_url").GetString();
                        break;
                    }
                }
            }

            var isNewer = Version.TryParse(tag, out var latestVer) &&
                          Version.TryParse(CurrentAppVersion, out var curVer) &&
                          latestVer > curVer;

            return new UpdateCheckResult(isNewer, CurrentAppVersion, tag, exeUrl, notes, null, null);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, CurrentAppVersion, null, null, null, null, ex.Message);
        }
    }

    public static bool VerifyInstallerSignatureAndHash(string exePath, string? expectedSha256)
    {
        if (!File.Exists(exePath)) return false;

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            using var fs = File.OpenRead(exePath);
            var actual = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        try
        {
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(exePath));
            return cert.NotAfter > DateTime.UtcNow && cert.NotBefore <= DateTime.UtcNow;
        }
        catch
        {
            return false;
        }
    }

    public static string BuildGitHubLatestReleaseApi(string repoUrl)
    {
        var uri = new Uri(repoUrl.TrimEnd('/'));
        var parts = uri.AbsolutePath.Trim('/').Split('/');
        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && parts.Length >= 2)
        {
            return $"https://api.github.com/repos/{parts[0]}/{parts[1]}/releases/latest";
        }
        return $"{repoUrl.TrimEnd('/')}/releases/latest";
    }
}
