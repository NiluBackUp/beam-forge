using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Beamforge.Core.EnvironmentCheck;

public sealed record RevitInstallInfo(
    int Version,
    string DisplayName,
    string? InstallLocation,
    bool IsSupported);

public sealed record SystemEnvironmentReport(
    List<RevitInstallInfo> DetectedRevitVersions,
    bool Revit2024Installed,
    bool RevitCurrentlyRunning,
    bool PyRevitInstalled,
    string? PyRevitPath,
    string? PyRevitConfigPath,
    List<string> ExistingExtensions);

/// <summary>
/// Detects installed Revit versions, running Revit processes, and existing pyRevit installation/extensions.
/// </summary>
public static class RevitEnvironmentDetector
{
    public static SystemEnvironmentReport Inspect()
    {
        var revits = DetectInstalledRevitVersions();
        var revit2024 = revits.Any(r => r.Version == 2024 && r.IsSupported);
        var running = IsRevitRunning();
        var (pyRevitInstalled, pyRevitPath, configPath, extensions) = DetectPyRevit();

        return new SystemEnvironmentReport(
            revits,
            revit2024,
            running,
            pyRevitInstalled,
            pyRevitPath,
            configPath,
            extensions);
    }

    public static List<RevitInstallInfo> DetectInstalledRevitVersions()
    {
        var list = new List<RevitInstallInfo>();
        if (!OperatingSystem.IsWindows()) return list;

        try
        {
            using var uninstall = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (uninstall is not null)
            {
                foreach (var subName in uninstall.GetSubKeyNames())
                {
                    using var sub = uninstall.OpenSubKey(subName);
                    var display = sub?.GetValue("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(display)) continue;

                    if (display.StartsWith("Autodesk Revit ", StringComparison.OrdinalIgnoreCase))
                    {
                        var yearToken = display["Autodesk Revit ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                        if (int.TryParse(yearToken, out var year))
                        {
                            var loc = sub?.GetValue("InstallLocation") as string;
                            if (!list.Any(r => r.Version == year))
                            {
                                list.Add(new RevitInstallInfo(year, display, loc, year == 2024));
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Registry access may be restricted in sandboxed test environments
        }

        return list.OrderBy(r => r.Version).ToList();
    }

    public static bool IsRevitRunning()
    {
        try
        {
            return Process.GetProcessesByName("Revit").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static (bool Installed, string? InstallPath, string? ConfigPath, List<string> Extensions) DetectPyRevit()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var candidates = new[]
        {
            Path.Combine(appData, "pyRevit-Master"),
            Path.Combine(appData, "pyRevit"),
            Path.Combine(programData, "pyRevit-Master"),
            Path.Combine(programData, "pyRevit"),
            @"C:\Program Files\pyRevit"
        };

        string? installPath = candidates.FirstOrDefault(Directory.Exists);
        var configCandidate = Path.Combine(appData, "pyRevit", "pyRevit_config.ini");
        string? configPath = File.Exists(configCandidate) ? configCandidate : null;

        var extensions = new List<string>();
        var extDir = Path.Combine(appData, "pyRevit", "Extensions");
        if (Directory.Exists(extDir))
        {
            try
            {
                extensions.AddRange(Directory.GetDirectories(extDir, "*.extension").Select(Path.GetFileName)!);
            }
            catch { }
        }

        var installed = installPath is not null || configPath is not null;
        return (installed, installPath, configPath, extensions);
    }
}
