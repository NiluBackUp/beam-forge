using System.Drawing;
using System.Windows.Forms;
using Beamforge.Core.EnvironmentCheck;

namespace Beamforge.Installer;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var silent = args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase));
        var repair = args.Any(a => a.Equals("--repair", StringComparison.OrdinalIgnoreCase));
        var uninstall = args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase));
        var checkOnly = args.Any(a => a.Equals("--check-only", StringComparison.OrdinalIgnoreCase));
        var targetArg = args.FirstOrDefault(a => a.StartsWith("--target=", StringComparison.OrdinalIgnoreCase))?[9..];

        var defaultInstall = targetArg ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Beamforge");
        var defaultData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Beamforge");
        var pyRevitCfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "pyRevit", "pyRevit_config.ini");
        var pyRevitDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "pyRevit-Master");

        if (checkOnly)
        {
            var report = RevitEnvironmentDetector.Inspect();
            var (ok, msg) = InstallerEngine.ValidateRevitPrerequisites(report);
            Console.WriteLine(msg);
            return ok ? 0 : 1;
        }

        if (uninstall && silent)
        {
            var res = InstallerEngine.Uninstall(defaultInstall);
            Console.WriteLine(res.Message);
            return res.Success ? 0 : 1;
        }

        if (silent)
        {
            var sourceRoot = ResolveSourceRoot();
            var engine = new InstallerEngine();
            var res = engine.InstallOrRepairAsync(new InstallOptions(
                sourceRoot, defaultInstall, defaultData, pyRevitCfg, pyRevitDir, RepairMode: repair),
                Console.WriteLine).GetAwaiter().GetResult();
            if (res.Success)
            {
                InstallerEngine.RegisterShortcutsAndUninstaller(defaultInstall, Environment.ProcessPath ?? "");
            }
            Console.WriteLine(res.Message);
            return res.Success ? 0 : 1;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new InstallerForm(ResolveSourceRoot(), defaultInstall, defaultData, pyRevitCfg, pyRevitDir, repair, uninstall));
        return 0;
    }

    private static string ResolveSourceRoot()
    {
        var bundledApp = Path.Combine(AppContext.BaseDirectory, "app");
        if (File.Exists(Path.Combine(bundledApp, ".env.example")) &&
            Directory.Exists(Path.Combine(bundledApp, "migrations")))
            return bundledApp;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, ".env.example")) &&
                Directory.Exists(Path.Combine(dir.FullName, "migrations")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return AppContext.BaseDirectory;
    }
}

internal sealed class InstallerForm : Form
{
    private readonly string _sourceRoot;
    private readonly string _installDir;
    private readonly string _dataDir;
    private readonly string _pyRevitCfg;
    private readonly string _pyRevitDir;
    private readonly TextBox _logBox;
    private readonly Button _btnInstall;
    private readonly Button _btnRepair;
    private readonly Button _btnUninstall;

    public InstallerForm(string sourceRoot, string installDir, string dataDir, string pyRevitCfg, string pyRevitDir, bool repair, bool uninstall)
    {
        _sourceRoot = sourceRoot;
        _installDir = installDir;
        _dataDir = dataDir;
        _pyRevitCfg = pyRevitCfg;
        _pyRevitDir = pyRevitDir;

        Text = "Beamforge Setup — Revit 2024";
        Width = 640;
        Height = 460;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(15, 20, 27);
        ForeColor = Color.FromArgb(230, 237, 243);

        var ico = Path.Combine(sourceRoot, "assets", "icons", "beamforge-installer.ico");
        if (File.Exists(ico)) Icon = new Icon(ico);

        var title = new Label
        {
            Dock = DockStyle.Top,
            Height = 44,
            Text = "  Beamforge by Jodiac (Revit 2024 · Local-First)",
            Font = new Font("Segoe UI", 12, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft
        };

        _logBox = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Color.FromArgb(11, 16, 22),
            ForeColor = Color.FromArgb(203, 213, 225),
            Font = new Font("Consolas", 9.5f)
        };

        var btnPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 56,
            Padding = new Padding(12, 10, 12, 10),
            BackColor = Color.FromArgb(23, 31, 41)
        };

        _btnInstall = new Button { Text = "Install Beamforge", AutoSize = true, MinimumSize = new Size(140, 34), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(2, 132, 199), ForeColor = Color.White };
        _btnRepair = new Button { Text = "Repair", AutoSize = true, MinimumSize = new Size(100, 34), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(31, 42, 55), ForeColor = Color.White };
        _btnUninstall = new Button { Text = "Uninstall (Keep Data)", AutoSize = true, MinimumSize = new Size(160, 34), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(153, 27, 27), ForeColor = Color.White };

        _btnInstall.Click += async (_, _) => await RunActionAsync(repairMode: false);
        _btnRepair.Click += async (_, _) => await RunActionAsync(repairMode: true);
        _btnUninstall.Click += (_, _) =>
        {
            var res = InstallerEngine.Uninstall(_installDir);
            AppendLog(res.Message);
        };

        btnPanel.Controls.Add(_btnInstall);
        btnPanel.Controls.Add(_btnRepair);
        btnPanel.Controls.Add(_btnUninstall);

        Controls.Add(_logBox);
        Controls.Add(title);
        Controls.Add(btnPanel);

        Load += async (_, _) =>
        {
            var report = RevitEnvironmentDetector.Inspect();
            var (_, msg) = InstallerEngine.ValidateRevitPrerequisites(report);
            AppendLog(msg);
            if (repair) await RunActionAsync(repairMode: true);
            else if (uninstall)
            {
                var res = InstallerEngine.Uninstall(_installDir);
                AppendLog(res.Message);
            }
        };
    }

    private async Task RunActionAsync(bool repairMode)
    {
        _btnInstall.Enabled = _btnRepair.Enabled = false;
        try
        {
            var engine = new InstallerEngine();
            var res = await engine.InstallOrRepairAsync(
                new InstallOptions(_sourceRoot, _installDir, _dataDir, _pyRevitCfg, _pyRevitDir, repairMode),
                AppendLog);
            if (res.Success)
            {
                InstallerEngine.RegisterShortcutsAndUninstaller(_installDir, Environment.ProcessPath ?? "");
            }
            AppendLog(res.Message);
        }
        finally
        {
            _btnInstall.Enabled = _btnRepair.Enabled = true;
        }
    }

    private void AppendLog(string line)
    {
        if (InvokeRequired) { BeginInvoke(() => AppendLog(line)); return; }
        _logBox.AppendText(line + Environment.NewLine);
    }
}
