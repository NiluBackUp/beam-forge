using Beamforge.Backend;

var rootDir = ResolveRootDirectory();
var envPath = args.FirstOrDefault(a => a.StartsWith("--env=", StringComparison.OrdinalIgnoreCase))?[6..];
using var ctx = new BeamforgeAppContext(rootDir, envPath);
var app = BeamforgeServer.BuildWebApplication(ctx, args, bindLoopbackUrl: true);
app.Run();

static string ResolveRootDirectory()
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
    return Directory.GetCurrentDirectory();
}
