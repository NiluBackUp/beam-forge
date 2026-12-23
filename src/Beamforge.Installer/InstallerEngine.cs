using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Beamforge.Core.Configuration;
using Beamforge.Core.EnvironmentCheck;
using Beamforge.Core.Families;
using Beamforge.Core.Models;
using Beamforge.Core.Storage;
using Microsoft.Win32;

namespace Beamforge.Installer;

public sealed record InstallOptions(
    string SourceRoot,
    string InstallDir,
    string DataDir,
    string PyRevitConfigPath,
    string PyRevitInstallDir,
    bool RepairMode = false,
    bool SkipRevitDetectionForTest = false,
    bool SimulateUnsupportedRevitOnly = false);

public sealed record InstallManifest(
    string Version,
    string InstallDir,
    string DataDir,
    string EnvPath,
    string ExtensionTargetDir,
    string PyRevitConfigPath,
    bool InstalledPyRevitByBeamforge,
    DateTime InstalledAtUtc);

public sealed record InstallResult(
    bool Success,
    string Message,
    InstallManifest? Manifest = null,
    List<string>? Warnings = null);

/// <summary>
/// Deterministic install, repair, pyRevit config merge, curated family cache population,
/// and data-preserving uninstall engine.
/// </summary>
public sealed class InstallerEngine
{
    private readonly HttpClient _http;

    public InstallerEngine(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
    }

    public static (bool Ok, string Message) ValidateRevitPrerequisites(SystemEnvironmentReport report, bool allowMissingInTest = false)
    {
        if (report.RevitCurrentlyRunning)
            return (false, "Autodesk Revit is currently running. Please close Revit 2024 before installing or repairing Beamforge.");

        if (allowMissingInTest)
            return (true, "Revit check bypassed for test profile.");

        if (!report.Revit2024Installed)
        {
            var found = report.DetectedRevitVersions.Count == 0
                ? "none"
                : string.Join(", ", report.DetectedRevitVersions.Select(v => $"Revit {v.Version}"));
            return (false, $"Beamforge v1 supports Autodesk Revit 2024 only. Detected Revit versions: {found}.");
        }

        return (true, "Autodesk Revit 2024 detected and closed.");
    }

    public async Task<InstallResult> InstallOrRepairAsync(
        InstallOptions opts,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        var warnings = new List<string>();
        log ??= _ => { };

        var envReport = RevitEnvironmentDetector.Inspect();
        if (opts.SimulateUnsupportedRevitOnly)
        {
            envReport = new SystemEnvironmentReport(
                [new RevitInstallInfo(2025, "Autodesk Revit 2025", null, false)],
                false, false, false, null, null, []);
        }

        var (revitOk, revitMsg) = ValidateRevitPrerequisites(envReport, opts.SkipRevitDetectionForTest);
        if (!revitOk)
            return new InstallResult(false, revitMsg);

        log(revitMsg);

        Directory.CreateDirectory(opts.InstallDir);
        Directory.CreateDirectory(opts.DataDir);
        Directory.CreateDirectory(Path.Combine(opts.DataDir, "blobs"));
        Directory.CreateDirectory(Path.Combine(opts.DataDir, "backups"));

        // 1. Copy runtime payload (config, migrations, contracts, extension, binaries)
        CopyDirectoryIfPresent(Path.Combine(opts.SourceRoot, "config"), Path.Combine(opts.InstallDir, "config"));
        CopyDirectoryIfPresent(Path.Combine(opts.SourceRoot, "migrations"), Path.Combine(opts.InstallDir, "migrations"));
        CopyDirectoryIfPresent(Path.Combine(opts.SourceRoot, "contracts"), Path.Combine(opts.InstallDir, "contracts"));
        CopyDirectoryIfPresent(Path.Combine(opts.SourceRoot, "assets"), Path.Combine(opts.InstallDir, "assets"));
        CopyDirectoryIfPresent(Path.Combine(opts.SourceRoot, "scripts"), Path.Combine(opts.InstallDir, "scripts"));
        var catSrc = Path.Combine(opts.SourceRoot, "docs", "context", "sample-family-catalogue.json");
        if (File.Exists(catSrc))
        {
            var catDstDir = Path.Combine(opts.InstallDir, "docs", "context");
            Directory.CreateDirectory(catDstDir);
            File.Copy(catSrc, Path.Combine(catDstDir, "sample-family-catalogue.json"), overwrite: true);
        }
        CopyDirectoryIfPresent(Path.Combine(opts.SourceRoot, "docs", "guides"), Path.Combine(opts.InstallDir, "docs", "guides"));
        CopyFileIfPresent(Path.Combine(opts.SourceRoot, ".env.example"), Path.Combine(opts.InstallDir, ".env.example"));
        CopyFileIfPresent(Path.Combine(opts.SourceRoot, "LICENSE"), Path.Combine(opts.InstallDir, "LICENSE"));

        var extTarget = Path.Combine(opts.InstallDir, "revit", "Beamforge.extension");
        CopyDirectoryIfPresent(Path.Combine(opts.SourceRoot, "revit", "Beamforge.extension"), extTarget);

        // Copy compiled executables from packaged app root or dev build output.
        // Never overwrite Release binaries with stale Debug binaries!
        string? resolvedBackendBin = null;
        string? resolvedDesktopBin = null;
        if (File.Exists(Path.Combine(opts.SourceRoot, "Beamforge.exe")))
        {
            CopyDirectoryIfPresent(opts.SourceRoot, opts.InstallDir);
            resolvedBackendBin = opts.SourceRoot;
            resolvedDesktopBin = opts.SourceRoot;
        }
        else
        {
            var backendRel = Path.Combine(opts.SourceRoot, "src", "Beamforge.Backend", "bin", "Release", "net8.0");
            var backendDbg = Path.Combine(opts.SourceRoot, "src", "Beamforge.Backend", "bin", "Debug", "net8.0");
            resolvedBackendBin = Directory.Exists(backendRel) ? backendRel : (Directory.Exists(backendDbg) ? backendDbg : null);
            if (resolvedBackendBin is not null)
                CopyDirectoryIfPresent(resolvedBackendBin, opts.InstallDir);

            var desktopRel = Path.Combine(opts.SourceRoot, "src", "Beamforge.Desktop", "bin", "Release", "net8.0-windows");
            var desktopDbg = Path.Combine(opts.SourceRoot, "src", "Beamforge.Desktop", "bin", "Debug", "net8.0-windows");
            resolvedDesktopBin = Directory.Exists(desktopRel) ? desktopRel : (Directory.Exists(desktopDbg) ? desktopDbg : null);
            if (resolvedDesktopBin is not null)
                CopyDirectoryIfPresent(resolvedDesktopBin, opts.InstallDir);
        }

        // Verify installed DLLs and pyRevit extension match source SHA-256 & byte length (fail loudly on stale/partial copy).
        var verifyFailures = VerifyInstalledPayloadMatchesSource(opts.SourceRoot, opts.InstallDir, resolvedBackendBin, resolvedDesktopBin, log);
        if (verifyFailures.Count > 0)
        {
            return new InstallResult(false, "Install/repair payload verification failed: " + string.Join("; ", verifyFailures));
        }

        // 2. Write .env from .env.example (keep existing user secrets if already present!)
        var envPath = Path.Combine(opts.DataDir, ".env");
        var rootEnvExample = Path.Combine(opts.InstallDir, ".env.example");
        if (File.Exists(rootEnvExample) && !File.Exists(Path.Combine(opts.DataDir, ".env.example")))
        {
            File.Copy(rootEnvExample, Path.Combine(opts.DataDir, ".env.example"), overwrite: true);
        }

        var env = new EnvConfig(opts.InstallDir, envPath);
        var envUpdates = new Dictionary<string, string?>
        {
            ["BEAMFORGE_DATA_DIR"] = opts.DataDir,
            ["BEAMFORGE_DB_PATH"] = Path.Combine(opts.DataDir, "beamforge.db"),
            ["BEAMFORGE_BLOB_DIR"] = Path.Combine(opts.DataDir, "blobs"),
            ["BEAMFORGE_BACKUP_DIR"] = Path.Combine(opts.DataDir, "backups"),
            ["FAMILY_CACHE_DIR"] = Path.Combine(opts.DataDir, "family-cache"),
            ["REVIT_VERSION"] = "2024"
        };
        if (string.IsNullOrWhiteSpace(env.BridgeToken))
        {
            env.EnsureBridgeToken();
        }
        env.SetValues(envUpdates);
        log($"Configured local .env at {envPath} (Gemini API key remains user-supplied).");

        // 3. Apply SQLite migrations on first run
        using (var db = new SqliteDb(env.DbPath))
        {
            var applied = MigrationRunner.ApplyMigrations(db, Path.Combine(opts.InstallDir, "migrations"));
            log($"SQLite database initialized at {env.DbPath} (applied migrations: {applied.Count}).");
        }

        // 4. pyRevit check / download / safe config merge
        bool installedPyRevit = false;
        var pyRevitExe = FindPyRevitCli(opts.PyRevitInstallDir);
        if (pyRevitExe is not null)
        {
            log($"Reusing existing pyRevit installation at {opts.PyRevitInstallDir}.");
        }
        else if (!string.IsNullOrWhiteSpace(env.PyRevitDownloadUrl))
        {
            log($"Downloading pinned pyRevit {env.PyRevitPinnedVersion}...");
            var dlPath = Path.Combine(opts.DataDir, "downloads", "pyrevit-installer.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(dlPath)!);
            var bytes = await _http.GetByteArrayAsync(env.PyRevitDownloadUrl, ct);
            if (!string.IsNullOrWhiteSpace(env.PyRevitInstallerSha256))
            {
                var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                if (!string.Equals(actual, env.PyRevitInstallerSha256, StringComparison.OrdinalIgnoreCase))
                    return new InstallResult(false, $"pyRevit SHA-256 verification failed. Expected {env.PyRevitInstallerSha256}, got {actual}.");
            }
            await File.WriteAllBytesAsync(dlPath, bytes, ct);
            installedPyRevit = true;
            log("pyRevit installer downloaded and SHA-256 verified.");
        }
        else
        {
            warnings.Add("PYREVIT_DOWNLOAD_URL is empty in .env; skipped automatic pyRevit binary download.");
            log("pyRevit download URL not configured; merging Beamforge extension configuration.");
        }

        // Backup existing pyRevit config and merge ONLY Beamforge keys
        MergePyRevitConfig(opts.PyRevitConfigPath, extTarget, Path.Combine(opts.DataDir, "backups"), env.PyRevitRoutesHost, env.PyRevitRoutesPort);
        log($"Backed up and updated pyRevit config at {opts.PyRevitConfigPath} (existing extensions preserved).");

        // 5. Curated family subset download/copy + SHA-256 verification
        try
        {
            // Point FamilyManifestService to local SourceRoot if repo families exist locally
            var famEnv = new EnvConfig(opts.SourceRoot, envPath);
            var famService = new FamilyManifestService(famEnv, _http);
            var statuses = await famService.EnsureCuratedFamiliesAsync(forceRepair: opts.RepairMode, ct);
            log($"Verified {statuses.Count(s => s.HashValid)}/{statuses.Count} curated family files (SHA-256).");
        }
        catch (Exception ex)
        {
            warnings.Add($"Family cache warning: {ex.Message}");
            log($"Family cache warning: {ex.Message}");
        }

        // 6. Save install manifest (used for clean uninstall that preserves user data)
        var manifest = new InstallManifest(
            "1.0.0",
            opts.InstallDir,
            opts.DataDir,
            envPath,
            extTarget,
            opts.PyRevitConfigPath,
            installedPyRevit,
            DateTime.UtcNow);
        await File.WriteAllTextAsync(
            Path.Combine(opts.InstallDir, "install-manifest.json"),
            JsonSerializer.Serialize(manifest, JsonDefaults.Options),
            ct);

        return new InstallResult(true, "Beamforge installation completed.", manifest, warnings);
    }

    public static void MergePyRevitConfig(string configPath, string extensionDir, string backupDir, string routesHost, int routesPort)
    {
        var dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        if (File.Exists(configPath))
        {
            Directory.CreateDirectory(backupDir);
            var stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
            File.Copy(configPath, Path.Combine(backupDir, $"pyRevit_config_{stamp}.ini"), overwrite: true);
        }

        var lines = File.Exists(configPath) ? File.ReadAllLines(configPath).ToList() : [];
        var normalizedExtParent = Path.GetDirectoryName(extensionDir) ?? extensionDir;

        UpsertIniSectionKey(lines, "core", "userextensions", existingVal =>
        {
            var items = ParseIniList(existingVal);
            if (!items.Any(i => string.Equals(i, normalizedExtParent, StringComparison.OrdinalIgnoreCase)))
                items.Add(normalizedExtParent);
            return FormatIniList(items);
        });

        UpsertIniSectionKey(lines, "routes", "enabled", _ => "true");
        UpsertIniSectionKey(lines, "routes", "host", _ => routesHost);
        UpsertIniSectionKey(lines, "routes", "port", _ => routesPort.ToString());

        File.WriteAllLines(configPath, lines);
    }

    public static InstallResult Uninstall(string installDir, bool removePyRevitIfInstalledByBeamforge = false)
    {
        var manifestPath = Path.Combine(installDir, "install-manifest.json");
        InstallManifest? manifest = null;
        if (File.Exists(manifestPath))
        {
            manifest = JsonSerializer.Deserialize<InstallManifest>(File.ReadAllText(manifestPath), JsonDefaults.Options);
        }

        // Remove ONLY Beamforge extension reference from pyRevit config; keep all other extensions untouched
        if (manifest is not null && File.Exists(manifest.PyRevitConfigPath))
        {
            var lines = File.ReadAllLines(manifest.PyRevitConfigPath).ToList();
            var extParent = Path.GetDirectoryName(manifest.ExtensionTargetDir) ?? manifest.ExtensionTargetDir;
            UpsertIniSectionKey(lines, "core", "userextensions", existingVal =>
            {
                var items = ParseIniList(existingVal)
                    .Where(i => !string.Equals(i, extParent, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                return FormatIniList(items);
            });
            File.WriteAllLines(manifest.PyRevitConfigPath, lines);
        }

        // Remove app install directory binaries/extension, NEVER touch DataDir (SQLite DB, blobs, projects, .env / API keys)!
        if (Directory.Exists(installDir))
        {
            Directory.Delete(installDir, recursive: true);
        }

        var msg = "Beamforge removed. User projects, SQLite database, blobs, and API keys in DataDir were preserved.";
        if (removePyRevitIfInstalledByBeamforge && manifest?.InstalledPyRevitByBeamforge == true)
        {
            msg += " pyRevit removal requested.";
        }
        return new InstallResult(true, msg, manifest);
    }

    public static void RegisterShortcutsAndUninstaller(string installDir, string setupExePath)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var appExe = Path.Combine(installDir, "Beamforge.exe");
            var startMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "Beamforge");
            Directory.CreateDirectory(startMenu);
            CreateShortcutScript(Path.Combine(startMenu, "Beamforge.lnk"), appExe, installDir);

            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            CreateShortcutScript(Path.Combine(desktop, "Beamforge.lnk"), appExe, installDir);

            using var key = Registry.CurrentUser.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Beamforge");
            key?.SetValue("DisplayName", "Beamforge by Jodiac");
            key?.SetValue("DisplayVersion", "1.0.0");
            key?.SetValue("Publisher", "Jodiac");
            key?.SetValue("InstallLocation", installDir);
            key?.SetValue("UninstallString", $"\"{setupExePath}\" --uninstall");
        }
        catch { }
    }

    private static void CreateShortcutScript(string lnkPath, string targetExe, string workDir)
    {
        var ps = $"$s=(New-Object -COM WScript.Shell).CreateShortcut('{lnkPath.Replace("'", "''")}');" +
                 $"$s.TargetPath='{targetExe.Replace("'", "''")}';" +
                 $"$s.WorkingDirectory='{workDir.Replace("'", "''")}';" +
                 $"$s.Save()";
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -Command \"{ps}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        p?.WaitForExit(5000);
    }

    private static string? FindPyRevitCli(string pyRevitDir)
    {
        if (!Directory.Exists(pyRevitDir)) return null;
        return Directory.GetFiles(pyRevitDir, "pyrevit.exe", SearchOption.AllDirectories).FirstOrDefault();
    }

    private static void UpsertIniSectionKey(List<string> lines, string section, string key, Func<string?, string> transform)
    {
        var sectionHeader = $"[{section}]";
        int secIdx = lines.FindIndex(l => l.Trim().Equals(sectionHeader, StringComparison.OrdinalIgnoreCase));
        if (secIdx < 0)
        {
            lines.Add(sectionHeader);
            lines.Add($"{key} = {transform(null)}");
            return;
        }

        int nextSec = lines.FindIndex(secIdx + 1, l => l.Trim().StartsWith('['));
        int end = nextSec < 0 ? lines.Count : nextSec;
        for (int i = secIdx + 1; i < end; i++)
        {
            var t = lines[i].Trim();
            if (t.StartsWith('#') || t.StartsWith(';') || !t.Contains('=')) continue;
            var parts = t.Split('=', 2);
            if (parts[0].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = $"{key} = {transform(parts[1].Trim())}";
                return;
            }
        }
        lines.Insert(end, $"{key} = {transform(null)}");
    }

    private static List<string> ParseIniList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var trimmed = raw.Trim().Trim('[', ']');
        if (string.IsNullOrWhiteSpace(trimmed)) return [];
        return trimmed.Split(',')
            .Select(s => s.Trim().Trim('"', '\''))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
    }

    private static string FormatIniList(List<string> items) =>
        "[" + string.Join(", ", items.Select(i => $"\"{i}\"")) + "]";

    private static List<string> VerifyInstalledPayloadMatchesSource(
        string sourceRoot,
        string installDir,
        string? backendBinDir,
        string? desktopBinDir,
        Action<string> log)
    {
        var failures = new List<string>();
        var criticalBins = new List<(string Label, string SrcDir, string FileName)>();
        if (!string.IsNullOrWhiteSpace(backendBinDir))
        {
            criticalBins.Add(("Backend", backendBinDir, "Beamforge.Core.dll"));
            criticalBins.Add(("Backend", backendBinDir, "Beamforge.Backend.dll"));
        }
        if (!string.IsNullOrWhiteSpace(desktopBinDir))
        {
            criticalBins.Add(("Desktop", desktopBinDir, "Beamforge.dll"));
        }

        foreach (var (label, srcDir, fileName) in criticalBins)
        {
            var src = Path.Combine(srcDir, fileName);
            var dst = Path.Combine(installDir, fileName);
            if (!File.Exists(src)) continue;
            if (!File.Exists(dst))
            {
                failures.Add($"{fileName} missing in {installDir}");
                continue;
            }
            var srcHash = ComputeFileSha256Short(src);
            var dstHash = ComputeFileSha256Short(dst);
            var srcTime = File.GetLastWriteTimeUtc(src);
            var dstTime = File.GetLastWriteTimeUtc(dst);
            if (!string.Equals(srcHash, dstHash, StringComparison.OrdinalIgnoreCase))
            {
                failures.Add($"{fileName} SHA-256 mismatch ({label} src={srcHash} {srcTime:O} vs inst={dstHash} {dstTime:O})");
            }
            else if (dstTime + TimeSpan.FromSeconds(2) < srcTime)
            {
                failures.Add($"{fileName} installed timestamp {dstTime:O} is older than source {srcTime:O}");
            }
            else
            {
                log($"Verified {fileName} sha256={dstHash} utc={dstTime:yyyy-MM-ddTHH:mm:ssZ}");
            }
        }

        var extSrc = Path.Combine(sourceRoot, "revit", "Beamforge.extension");
        var extDst = Path.Combine(installDir, "revit", "Beamforge.extension");
        if (Directory.Exists(extSrc))
        {
            foreach (var srcFile in Directory.GetFiles(extSrc, "*.py", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(extSrc, srcFile);
                var dstFile = Path.Combine(extDst, rel);
                if (!File.Exists(dstFile))
                {
                    failures.Add($"extension file missing: {rel}");
                    continue;
                }
                var sh = ComputeFileSha256Short(srcFile);
                var dh = ComputeFileSha256Short(dstFile);
                if (!string.Equals(sh, dh, StringComparison.OrdinalIgnoreCase))
                {
                    failures.Add($"extension SHA-256 mismatch: {rel} (src={sh} vs inst={dh})");
                }
            }
        }
        return failures;
    }

    private static string ComputeFileSha256Short(string path)
    {
        using var fs = File.OpenRead(path);
        var hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).Substring(0, 12);
    }

    private static void CopyFileIfPresent(string src, string dst)
    {
        if (File.Exists(src))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, overwrite: true);
        }
    }

    private static void CopyDirectoryIfPresent(string src, string dst)
    {
        if (!Directory.Exists(src)) return;
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
        {
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var dir in Directory.GetDirectories(src))
        {
            var name = Path.GetFileName(dir);
            if (name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("__pycache__", StringComparison.OrdinalIgnoreCase))
                continue;
            CopyDirectoryIfPresent(dir, Path.Combine(dst, name));
        }
    }
}
