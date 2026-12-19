using System.Security.Cryptography;
using System.Text.Json;
using Beamforge.Core.Configuration;
using Beamforge.Core.Models;

namespace Beamforge.Core.Families;

public sealed class FamilyManifest
{
    public string Version { get; set; } = "1.0.0";
    public string SourceRoot { get; set; } = "revit libs us/US";
    public List<FamilyManifestEntry> Families { get; set; } = [];
}

public sealed class FamilyManifestEntry
{
    public string Code { get; set; } = "";
    public string Category { get; set; } = "";
    public string FamilyName { get; set; } = "";
    public string DefaultTypeName { get; set; } = "";
    public string RfaPath { get; set; } = "";
    public string RfaSha256 { get; set; } = "";
    public long RfaBytes { get; set; }
    public string? TypeCatalogPath { get; set; }
    public string? TypeCatalogSha256 { get; set; }
    public long? TypeCatalogBytes { get; set; }
}

public sealed record FamilyCacheStatus(
    string Code,
    string FamilyName,
    bool Cached,
    bool HashValid,
    string LocalRfaPath,
    string? LocalTypeCatalogPath,
    string? Error);

/// <summary>
/// Manages the curated family subset defined in config/families.json.
/// Never downloads the entire Revit family library; verifies SHA-256 on every file.
/// </summary>
public sealed class FamilyManifestService(EnvConfig env, HttpClient? httpClient = null)
{
    private readonly HttpClient _http = httpClient ?? new HttpClient();

    public FamilyManifest LoadManifest()
    {
        if (!File.Exists(env.FamilyManifestPath))
            throw new FileNotFoundException($"Family manifest not found: {env.FamilyManifestPath}");

        var json = File.ReadAllText(env.FamilyManifestPath);
        return JsonSerializer.Deserialize<FamilyManifest>(json, JsonDefaults.Options)
            ?? throw new InvalidOperationException("Invalid families.json manifest.");
    }

    public List<FamilyCacheStatus> CheckCache()
    {
        var manifest = LoadManifest();
        var cacheDir = env.FamilyCacheDir;
        var results = new List<FamilyCacheStatus>();

        foreach (var entry in manifest.Families)
        {
            var rfaCachePath = GetCachedPath(cacheDir, entry.RfaPath);
            var rfaResolvedPath = File.Exists(rfaCachePath)
                ? rfaCachePath
                : (ResolveFromLinkedLibrary(entry.RfaPath) ?? rfaCachePath);

            var txtCachePath = string.IsNullOrWhiteSpace(entry.TypeCatalogPath)
                ? null
                : GetCachedPath(cacheDir, entry.TypeCatalogPath);
            var txtResolvedPath = txtCachePath is null
                ? null
                : (File.Exists(txtCachePath)
                    ? txtCachePath
                    : (ResolveFromLinkedLibrary(entry.TypeCatalogPath!) ?? txtCachePath));

            var rfaExists = File.Exists(rfaResolvedPath);
            var rfaOk = rfaExists && VerifySha256(rfaResolvedPath, entry.RfaSha256);
            var txtOk = txtResolvedPath is null ||
                        (File.Exists(txtResolvedPath) && VerifySha256(txtResolvedPath, entry.TypeCatalogSha256 ?? ""));

            string? err = null;
            if (!rfaExists) err = "Missing .rfa in cache or linked library";
            else if (!rfaOk) err = "SHA-256 mismatch on .rfa";
            else if (!txtOk) err = "Missing or corrupt type catalog .txt";

            results.Add(new FamilyCacheStatus(
                entry.Code,
                entry.FamilyName,
                rfaExists && (txtResolvedPath is null || File.Exists(txtResolvedPath)),
                rfaOk && txtOk,
                rfaResolvedPath,
                txtResolvedPath,
                err));
        }

        return results;
    }

    public async Task<List<FamilyCacheStatus>> EnsureCuratedFamiliesAsync(bool forceRepair = false, CancellationToken ct = default)
    {
        var manifest = LoadManifest();
        Directory.CreateDirectory(env.FamilyCacheDir);

        foreach (var entry in manifest.Families)
        {
            await EnsureSingleFileAsync(entry.RfaPath, entry.RfaSha256, forceRepair, ct);
            if (!string.IsNullOrWhiteSpace(entry.TypeCatalogPath) && !string.IsNullOrWhiteSpace(entry.TypeCatalogSha256))
            {
                await EnsureSingleFileAsync(entry.TypeCatalogPath, entry.TypeCatalogSha256, forceRepair, ct);
            }
        }

        return CheckCache();
    }

    private async Task EnsureSingleFileAsync(string repoRelativePath, string expectedSha256, bool forceRepair, CancellationToken ct)
    {
        var dest = GetCachedPath(env.FamilyCacheDir, repoRelativePath);
        if (File.Exists(dest) && VerifySha256(dest, expectedSha256))
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

        // 1. Check linked REVIT_LIBRARY_DIR directly first (e.g. D:\New folder (2)\beam-forge\revit libs us)
        var linkedSource = ResolveFromLinkedLibrary(repoRelativePath);
        if (linkedSource is not null && VerifySha256(linkedSource, expectedSha256))
        {
            File.Copy(linkedSource, dest, overwrite: true);
            return;
        }

        // 2. Check local workspace copy next (e.g. dev or bundled offline package)
        var localSource = Path.Combine(env.RootDirectory, repoRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(localSource) && VerifySha256(localSource, expectedSha256))
        {
            File.Copy(localSource, dest, overwrite: true);
            return;
        }

        // 3. Download curated file from FAMILY_LIBRARY_REPO_URL raw GitHub endpoint
        var rawUrl = BuildRawGitHubUrl(env.FamilyLibraryRepoUrl, env.FamilyLibraryBranch, repoRelativePath);
        var bytes = await _http.GetByteArrayAsync(rawUrl, ct);
        var actualSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(actualSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"SHA-256 verification failed for '{repoRelativePath}'. Expected {expectedSha256}, got {actualSha}.");
        }

        await File.WriteAllBytesAsync(dest, bytes, ct);
    }

    public string? ResolveEffectiveLibraryDirectory()
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(env.RevitLibraryDir))
            candidates.Add(env.RevitLibraryDir);
        candidates.Add(Path.Combine(env.RootDirectory, "revit libs us"));

        foreach (var raw in candidates)
        {
            if (Directory.Exists(raw))
                return Path.GetFullPath(raw);
        }
        return null;
    }

    public string? ResolveFromLinkedLibrary(string repoRelativePath)
    {
        var libDir = ResolveEffectiveLibraryDirectory();
        if (libDir is null) return null;

        var normRel = repoRelativePath.Replace('/', Path.DirectorySeparatorChar);
        // Handle both "revit libs us/US/..." and direct "US/..." root paths
        var candidates = new List<string> { Path.Combine(libDir, normRel) };
        if (normRel.StartsWith("revit libs us" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = normRel[("revit libs us".Length + 1)..];
            candidates.Add(Path.Combine(libDir, trimmed));
            var parent = Path.GetDirectoryName(libDir);
            if (!string.IsNullOrEmpty(parent))
                candidates.Add(Path.Combine(parent, normRel));
        }
        if (normRel.StartsWith("revit libs us" + Path.DirectorySeparatorChar + "US" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            var trimmedUs = normRel[("revit libs us/US/".Length)..];
            candidates.Add(Path.Combine(libDir, trimmedUs));
        }

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return Path.GetFullPath(path);
        }
        return null;
    }

    public object GetLibraryLinkSummary()
    {
        var libDir = ResolveEffectiveLibraryDirectory();
        int rfaCount = 0;
        if (libDir is not null)
        {
            try { rfaCount = Directory.EnumerateFiles(libDir, "*.rfa", SearchOption.AllDirectories).Count(); }
            catch { rfaCount = 0; }
        }
        var cache = CheckCache();
        return new
        {
            configuredPath = env.RevitLibraryDir,
            effectivePath = libDir,
            linked = libDir is not null && rfaCount > 0,
            totalRfaFiles = rfaCount,
            curatedTotal = cache.Count,
            curatedValid = cache.Count(c => c.HashValid),
            curatedMissing = cache.Where(c => !c.HashValid).Select(c => new { c.Code, c.FamilyName, c.Error }).ToList(),
            note = "Revit .rfa files are proprietary Autodesk binary families; Beamforge links directly to this folder and Revit 2024 loads and renders the exact family geometry."
        };
    }

    public static string BuildRawGitHubUrl(string repoUrl, string branch, string relativePath)
    {
        var uri = new Uri(repoUrl.TrimEnd('/'));
        var segments = uri.AbsolutePath.Trim('/').Split('/');
        var encodedPath = string.Join("/", relativePath.Split('/').Select(Uri.EscapeDataString));
        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) && segments.Length >= 2)
        {
            return $"https://raw.githubusercontent.com/{segments[0]}/{segments[1]}/{Uri.EscapeDataString(branch)}/{encodedPath}";
        }
        return $"{repoUrl.TrimEnd('/')}/{Uri.EscapeDataString(branch)}/{encodedPath}";
    }

    private static string GetCachedPath(string cacheDir, string repoRelativePath)
    {
        var normalized = repoRelativePath.Replace('/', Path.DirectorySeparatorChar);
        return Path.GetFullPath(Path.Combine(cacheDir, normalized));
    }

    public static bool VerifySha256(string path, string expectedSha256)
    {
        if (!File.Exists(path) || string.IsNullOrWhiteSpace(expectedSha256)) return false;
        using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
    }
}
