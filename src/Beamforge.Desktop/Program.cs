using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using Beamforge.Core.Configuration;

namespace Beamforge.Desktop;

internal static class Program
{
    private const string MutexName = @"Local\BeamforgeDesktopSingleInstance";
    private const string FocusEventName = @"Local\BeamforgeDesktopFocus";

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var isFirstInstance);
        using var focusEvent = new EventWaitHandle(false, EventResetMode.AutoReset, FocusEventName);

        if (!isFirstInstance)
        {
            focusEvent.Set();
            return;
        }

        var rootDir = ResolveRootDirectory();
        var env = new EnvConfig(rootDir);
        using var form = new BeamforgePopupForm(env, focusEvent);
        Application.Run(form);
    }

    private static string ResolveRootDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, ".env.example")) &&
                Directory.Exists(Path.Combine(dir.FullName, "migrations")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return AppContext.BaseDirectory;
    }
}

internal sealed class BeamforgePopupForm : Form
{
    private readonly EnvConfig _env;
    private readonly EventWaitHandle _focusEvent;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly Label _statusLabel;
    private readonly Button _btnOpenUi;
    private readonly Button _btnRestartBackend;
    private Process? _backendProcess;
    private Control? _webViewControl;
    private CancellationTokenSource _cts = new();

    public string AppUrl => $"http://{_env.Host}:{_env.Port}";

    public BeamforgePopupForm(EnvConfig env, EventWaitHandle focusEvent)
    {
        _env = env;
        _focusEvent = focusEvent;

        Text = "Beamforge by Jodiac";
        Width = 1280;
        Height = 840;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(15, 20, 27);
        ForeColor = Color.FromArgb(230, 237, 243);

        var iconPath = Path.Combine(env.RootDirectory, "assets", "icons", "beamforge.ico");
        if (File.Exists(iconPath))
            Icon = new Icon(iconPath);

        var bar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 42,
            BackColor = Color.FromArgb(23, 31, 41),
            Padding = new Padding(10, 6, 10, 6)
        };

        _statusLabel = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Text = $"Starting local backend on {AppUrl} ...",
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular)
        };

        _btnOpenUi = new Button
        {
            Dock = DockStyle.Right,
            Width = 150,
            Text = "Open in Browser",
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(2, 132, 199),
            ForeColor = Color.White,
            Margin = new Padding(6, 0, 0, 0)
        };
        _btnOpenUi.Click += (_, _) => LaunchEdgeAppWindow();

        _btnRestartBackend = new Button
        {
            Dock = DockStyle.Right,
            Width = 140,
            Text = "Restart Backend",
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(31, 42, 55),
            ForeColor = Color.White
        };
        _btnRestartBackend.Click += async (_, _) =>
        {
            StopOwnedBackend();
            await EnsureBackendAndNavigateAsync();
        };

        bar.Controls.Add(_statusLabel);
        bar.Controls.Add(_btnRestartBackend);
        bar.Controls.Add(_btnOpenUi);
        Controls.Add(bar);

        Load += async (_, _) =>
        {
            StartFocusListener();
            await EnsureBackendAndNavigateAsync();
        };

        FormClosing += (_, _) =>
        {
            _cts.Cancel();
            StopOwnedBackend();
        };
    }

    private void StartFocusListener()
    {
        Task.Run(() =>
        {
            while (!_cts.IsCancellationRequested)
            {
                if (_focusEvent.WaitOne(500))
                {
                    if (!IsDisposed)
                    {
                        BeginInvoke(() =>
                        {
                            if (WindowState == FormWindowState.Minimized)
                                WindowState = FormWindowState.Normal;
                            Activate();
                            BringToFront();
                        });
                    }
                }
            }
        }, _cts.Token);
    }

    private async Task EnsureBackendAndNavigateAsync()
    {
        if (!await IsBackendHealthyAsync())
        {
            StartBackendProcess();
            for (int i = 0; i < 30; i++)
            {
                if (await IsBackendHealthyAsync()) break;
                await Task.Delay(350);
            }
        }

        var healthy = await IsBackendHealthyAsync();
        if (!healthy)
        {
            _statusLabel.Text = $"Backend failed to start on {AppUrl}. Check .env and logs.";
            return;
        }

        _statusLabel.Text = $"Connected to local backend ({AppUrl}) · 127.0.0.1 only";
        if (!TryAttachWebView2())
        {
            LaunchEdgeAppWindow();
        }
    }

    private async Task<bool> IsBackendHealthyAsync()
    {
        try
        {
            using var resp = await _http.GetAsync($"{AppUrl}/api/health");
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private void StartBackendProcess()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Beamforge.Backend.exe"),
            Path.Combine(_env.RootDirectory, "src", "Beamforge.Backend", "bin", "Release", "net8.0", "Beamforge.Backend.exe"),
            Path.Combine(_env.RootDirectory, "src", "Beamforge.Backend", "bin", "Debug", "net8.0", "Beamforge.Backend.exe")
        };

        var exe = candidates.FirstOrDefault(File.Exists);
        if (exe is not null)
        {
            _backendProcess = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = _env.RootDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            return;
        }

        var csproj = Path.Combine(_env.RootDirectory, "src", "Beamforge.Backend", "Beamforge.Backend.csproj");
        if (File.Exists(csproj))
        {
            _backendProcess = Process.Start(new ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"run --project \"{csproj}\"",
                WorkingDirectory = _env.RootDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
    }

    private void StopOwnedBackend()
    {
        try
        {
            if (_backendProcess is { HasExited: false })
            {
                _backendProcess.Kill(entireProcessTree: true);
                _backendProcess.Dispose();
            }
        }
        catch { }
        _backendProcess = null;
    }

    private bool TryAttachWebView2()
    {
        if (_webViewControl is not null) return true;
        try
        {
            var dllPath = Path.Combine(AppContext.BaseDirectory, "Microsoft.Web.WebView2.WinForms.dll");
            if (!File.Exists(dllPath)) return false;

            var asm = Assembly.LoadFrom(dllPath);
            var wvType = asm.GetType("Microsoft.Web.WebView2.WinForms.WebView2");
            if (wvType is null) return false;

            var wv = (Control)Activator.CreateInstance(wvType)!;
            wv.Dock = DockStyle.Fill;
            Controls.Add(wv);
            wv.BringToFront();
            wvType.GetProperty("Source")?.SetValue(wv, new Uri(AppUrl));
            _webViewControl = wv;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void LaunchEdgeAppWindow()
    {
        var edgePaths = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe")
        };
        var edge = edgePaths.FirstOrDefault(File.Exists);
        if (edge is not null)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = edge,
                Arguments = $"--app={AppUrl} --window-size=1320,860",
                UseShellExecute = false
            });
            return;
        }

        Process.Start(new ProcessStartInfo { FileName = AppUrl, UseShellExecute = true });
    }
}
