using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Backend;
using Beamforge.Core.AI;
using Beamforge.Core.Configuration;
using Beamforge.Core.Dynamo;
using Beamforge.Core.EnvironmentCheck;
using Beamforge.Core.Families;
using Beamforge.Core.Models;
using Beamforge.Core.Parameters;
using Beamforge.Core.Storage;
using Beamforge.Installer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

var rootDir = ResolveRepoRoot();
var tests = new List<(string Name, Func<Task> Body)>
{
    ("01. Contracts, Configs, Icons, and Sample Fixture Integrity", () => TestContractsAndAssetsAsync(rootDir)),
    ("02. Family Manifest SHA-256 Matches revit libs us/US", () => TestFamilyManifestHashesAsync(rootDir)),
    ("03. EnvConfig, SQLite Migrations, Secret Guard, and BlobStore", () => TestDatabaseAndSecretsAsync(rootDir)),
    ("04. 5-Level Hierarchical Parameter Resolution & Targeted Updates", () => TestHierarchicalParametersAsync(rootDir)),
    ("05. Three-Pass Extraction, Disagreement Diff & Deterministic Geometry Validator", () => TestThreePassVerificationAsync(rootDir)),
    ("06. End-to-End Backend API, Approval Gate, Dynamo .dyn & Mock Revit Bridge", () => TestEndToEndBackendAndBridgeAsync(rootDir)),
    ("07. Installer: Revit 2024 Check, pyRevit Merge, Curated Cache & Uninstall Preserves Data", () => TestInstallerLifecycleAsync(rootDir))
};

int passed = 0, failed = 0;
foreach (var (name, body) in tests)
{
    try
    {
        await body();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[FAIL] {name}\n  {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
        failed++;
    }
}

Console.WriteLine($"\nBeamforge Test Summary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;

static void Assert(bool cond, string message)
{
    if (!cond) throw new InvalidOperationException("Assertion failed: " + message);
}

static string ResolveRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, ".env.example")) &&
            Directory.Exists(Path.Combine(dir.FullName, "migrations")))
            return dir.FullName;
        dir = dir.Parent;
    }
    throw new DirectoryNotFoundException("Could not locate Beamforge repository root.");
}

static Task TestContractsAndAssetsAsync(string root)
{
    string[] required =
    [
        ".env.example", ".gitignore", "LICENSE", "README.md",
        "migrations/0001_init.sql",
        "config/parameters.default.json", "config/families.json",
        "contracts/extraction.schema.json", "contracts/element.schema.json",
        "contracts/parameter.schema.json", "contracts/bridge-job.schema.json",
        "assets/icons/beamforge.ico", "assets/icons/beamforge-installer.ico",
        "src/Beamforge.Backend/wwwroot/favicon.ico", "src/Beamforge.Backend/wwwroot/favicon.svg",
        "tests/fixtures/sample-first-floor-plan.webp", "tests/fixtures/sample-first-floor-plan.expected.json",
        "revit/Beamforge.extension/startup.py",
        "revit/Beamforge.extension/lib/beamforge/builder.py",
        "revit/Beamforge.extension/Beamforge.tab/Beamforge.panel/Open Beamforge.pushbutton/icon.png",
        "revit/Beamforge.extension/Beamforge.tab/Beamforge.panel/Open Beamforge.pushbutton/icon.dark.png"
    ];
    foreach (var rel in required)
    {
        var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Assert(File.Exists(full), $"Missing required file: {rel}");
    }

    // Verify sample-first-floor-plan.webp is a valid RIFF WEBPVP8L container
    var webp = File.ReadAllBytes(Path.Combine(root, "tests", "fixtures", "sample-first-floor-plan.webp"));
    Assert(webp.Length > 32, "WebP fixture too small");
    Assert(Encoding.ASCII.GetString(webp, 0, 4) == "RIFF", "WebP missing RIFF header");
    Assert(Encoding.ASCII.GetString(webp, 8, 8) == "WEBPVP8L", "WebP missing WEBPVP8L header");

    // Verify .env.example has empty secret values
    var envEx = File.ReadAllText(Path.Combine(root, ".env.example"));
    Assert(envEx.Contains("GEMINI_API_KEY=\n") || envEx.Contains("GEMINI_API_KEY=\r\n"), ".env.example must keep GEMINI_API_KEY empty");
    Assert(envEx.Contains("BEAMFORGE_BRIDGE_TOKEN=\n") || envEx.Contains("BEAMFORGE_BRIDGE_TOKEN=\r\n"), ".env.example must keep BEAMFORGE_BRIDGE_TOKEN empty");
    return Task.CompletedTask;
}

static Task TestFamilyManifestHashesAsync(string root)
{
    var env = new EnvConfig(root);
    var svc = new FamilyManifestService(env);
    var manifest = svc.LoadManifest();
    Assert(manifest.Families.Count >= 20, "Expected curated families in manifest");

    foreach (var fam in manifest.Families)
    {
        var rfa = Path.Combine(root, fam.RfaPath.Replace('/', Path.DirectorySeparatorChar));
        Assert(File.Exists(rfa), $"Missing .rfa on disk: {fam.RfaPath}");
        Assert(FamilyManifestService.VerifySha256(rfa, fam.RfaSha256), $"SHA-256 mismatch for {fam.RfaPath}");
        if (!string.IsNullOrWhiteSpace(fam.TypeCatalogPath))
        {
            var txt = Path.Combine(root, fam.TypeCatalogPath.Replace('/', Path.DirectorySeparatorChar));
            Assert(File.Exists(txt), $"Missing .txt on disk: {fam.TypeCatalogPath}");
            Assert(FamilyManifestService.VerifySha256(txt, fam.TypeCatalogSha256!), $"SHA-256 mismatch for {fam.TypeCatalogPath}");
        }
    }
    return Task.CompletedTask;
}

static Task TestDatabaseAndSecretsAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_test_db_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var dbPath = Path.Combine(tmp, "beamforge.db");
        using var db = new SqliteDb(dbPath);
        var first = MigrationRunner.ApplyMigrations(db, Path.Combine(root, "migrations"));
        Assert(first.Count == 1 && first[0] == "0001_init", "Expected 0001_init migration applied");
        var second = MigrationRunner.ApplyMigrations(db, Path.Combine(root, "migrations"));
        Assert(second.Count == 0, "Migrations must be idempotent");

        var repo = new BeamforgeRepository(db);
        bool blockedSecret = false;
        try { repo.SetSetting("gemini_api_key", "secret"); } catch (InvalidOperationException) { blockedSecret = true; }
        Assert(blockedSecret, "Repository must refuse storing GEMINI_API_KEY in SQLite");

        var blobs = new BlobStore(Path.Combine(tmp, "blobs"));
        var b1 = blobs.PutBytes(Encoding.UTF8.GetBytes("hello beamforge"), ".txt");
        var b2 = blobs.PutBytes(Encoding.UTF8.GetBytes("hello beamforge"), ".txt");
        Assert(b1.Sha256 == b2.Sha256 && b1.FullPath == b2.FullPath, "BlobStore must deduplicate by SHA-256");
        Assert(blobs.VerifyIntegrity(b1.RelativePath, b1.Sha256), "Blob integrity verification failed");
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }
    return Task.CompletedTask;
}

static Task TestHierarchicalParametersAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_test_params_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        using var db = new SqliteDb(Path.Combine(tmp, "beamforge.db"));
        MigrationRunner.ApplyMigrations(db, Path.Combine(root, "migrations"));
        var repo = new BeamforgeRepository(db);
        var resolver = new ParameterResolver(Path.Combine(root, "config", "parameters.default.json"));

        var proj = repo.CreateProject("Param Test");
        var flr = repo.CreateFloor(proj.Id, "First Floor", 0, 10, 9, 1);

        var d1a = repo.UpsertElement(new ElementRecord { Id = "DR-A", ProjectId = proj.Id, FloorId = flr.Id, BfCode = "D1", Category = "door", GeometryJson = "{}", ParametersJson = "{}" });
        var d1b = repo.UpsertElement(new ElementRecord { Id = "DR-B", ProjectId = proj.Id, FloorId = flr.Id, BfCode = "D1", Category = "door", GeometryJson = "{}", ParametersJson = "{\"widthIn\": 42}" });
        var w2 = repo.UpsertElement(new ElementRecord { Id = "WN-2", ProjectId = proj.Id, FloorId = flr.Id, BfCode = "W2", Category = "window", GeometryJson = "{}", ParametersJson = "{}" });

        // Type-level update on D1 changes DR-A and DR-B (DR-B keeps single-element override 42), leaves WN-2 untouched
        var affected = resolver.ApplyScopeUpdate(repo, "type", "D1", new JsonObject { ["widthIn"] = 38 }, proj.Id, flr.Id);
        Assert(affected.Count == 2 && affected.All(a => a.BfCode == "D1"), "Only D1 elements should be affected by D1 type update");

        var resA = resolver.ResolveForElement(repo, proj, flr, repo.GetElement("DR-A")!);
        var resB = resolver.ResolveForElement(repo, proj, flr, repo.GetElement("DR-B")!);
        var resW2 = resolver.ResolveForElement(repo, proj, flr, repo.GetElement("WN-2")!);

        Assert(resA["widthIn"]!.GetValue<double>() == 38, "DR-A should inherit D1 type width 38\"");
        Assert(resB["widthIn"]!.GetValue<double>() == 42, "Single-element override 42\" must beat type override 38\"");
        Assert(resW2["sillIn"]!.GetValue<double>() == 36, "W2 should still have default sill 36\"");
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }
    return Task.CompletedTask;
}

static async Task TestThreePassVerificationAsync(string root)
{
    var expectedJson = await File.ReadAllTextAsync(Path.Combine(root, "tests", "fixtures", "sample-first-floor-plan.expected.json"));
    var pass1 = JsonSerializer.Deserialize<FloorExtraction>(expectedJson, JsonDefaults.Options)!;

    // Pass 3 deterministic validation on expected extraction should produce zero blocking errors
    var issues = GeometryValidator.Validate(pass1, 10.0, 5.0);
    Assert(!issues.Any(i => i.Severity == "error"), $"Expected 0 blocking errors on sample fixture, got: {string.Join("; ", issues.Where(i => i.Severity == "error").Select(i => i.Message))}");

    // Deliberately introduce an out-of-room furniture error & unhosted door to verify deterministic checks catch them
    var broken = JsonSerializer.Deserialize<FloorExtraction>(expectedJson, JsonDefaults.Options)!;
    broken.Openings.Add(new ExtractedOpening("DR-BAD", "D2", "door", "99", "WL-MISSING", new Point2D(5, 5), 30, 84, 0, 84, "inward", 0.5, "test"));
    broken.Furniture.Add(new ExtractedPlacedItem("FRN-BAD", "SOFA", "sofa", "RM-BATH", new Point2D(99, 99), 0, 0.5, "test"));
    var brokenIssues = GeometryValidator.Validate(broken);
    Assert(brokenIssues.Any(i => i.Code == "OPENING_UNHOSTED" && i.ElementBfId == "DR-BAD"), "Validator must catch unhosted door");
    Assert(brokenIssues.Any(i => i.Code == "ITEM_OUTSIDE_ROOM" && i.ElementBfId == "FRN-BAD"), "Validator must catch out-of-room furniture");

    // Pass 2 independent re-read with a modified door width must be flagged as disagreement, never silently merged
    var pass2 = JsonSerializer.Deserialize<FloorExtraction>(expectedJson, JsonDefaults.Options)!;
    pass2.Openings[0] = pass2.Openings[0] with { WidthIn = 40 };
    var diffs = ExtractionPipeline.ComparePasses(pass1, pass2);
    Assert(diffs.Any(d => d.BfId == "DR-01" && d.Field == "dimensions"), "Pass 2 comparison must flag DR-01 width disagreement");
}

static async Task TestEndToEndBackendAndBridgeAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_test_e2e_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);

    var envPath = Path.Combine(tmp, ".env");
    var dbPath = Path.Combine(tmp, "beamforge.db");
    var blobDir = Path.Combine(tmp, "blobs");
    var bridgePort = 48884;
    var backendPort = 8765;
    var bridgeToken = "test_bridge_token_123456";

    File.WriteAllText(envPath, $"""
        BEAMFORGE_HOST=127.0.0.1
        BEAMFORGE_PORT={backendPort}
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={dbPath}
        BEAMFORGE_BLOB_DIR={blobDir}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        PYREVIT_ROUTES_HOST=127.0.0.1
        PYREVIT_ROUTES_PORT={bridgePort}
        BEAMFORGE_BRIDGE_TOKEN={bridgeToken}
        GEMINI_API_KEY=test-key-never-in-db
        """);

    var expectedJson = await File.ReadAllTextAsync(Path.Combine(root, "tests", "fixtures", "sample-first-floor-plan.expected.json"));
    var mockGemini = new MockGeminiClient(expectedJson);
    var mockBridge = new MockPyRevitBridge(bridgeToken);

    var inMemServer = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, mockGemini, new HttpClient(mockBridge));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b =>
    {
        b.Services.AddSingleton<IServer>(inMemServer);
    });
    await app.StartAsync();

    try
    {
        using var client = new HttpClient(inMemServer.CreateHandler())
        {
            BaseAddress = new Uri($"http://127.0.0.1:{backendPort}")
        };

        // 1. Health check
        var health = await client.GetStringAsync("/api/health");
        Assert(health.Contains("\"reachable\":true"), "Backend health should see mock pyRevit bridge");

        // 2. Settings never return raw GEMINI_API_KEY
        var settingsJson = await client.GetStringAsync("/api/settings");
        Assert(!settingsJson.Contains("test-key-never-in-db"), "Settings API must mask GEMINI_API_KEY");

        // 3. Create project + First Floor
        var projResp = await client.PostAsync("/api/projects", JsonBody(new { name = "Sample Plan E2E", templateName = "US Imperial", revitVersion = 2024 }));
        projResp.EnsureSuccessStatusCode();
        var projId = JsonNode.Parse(await projResp.Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

        var flrResp = await client.PostAsync($"/api/projects/{projId}/floors", JsonBody(new { name = "First Floor", levelElevationFt = 0, floorHeightFt = 10, ceilingHeightFt = 9, sortOrder = 1 }));
        flrResp.EnsureSuccessStatusCode();
        var flrId = JsonNode.Parse(await flrResp.Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

        // 4. Upload sample-first-floor-plan.webp
        var webpBytes = await File.ReadAllBytesAsync(Path.Combine(root, "tests", "fixtures", "sample-first-floor-plan.webp"));
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(webpBytes), "file", "sample-first-floor-plan.webp");
        var upResp = await client.PostAsync($"/api/floors/{flrId}/plans", form);
        upResp.EnsureSuccessStatusCode();
        var planId = JsonNode.Parse(await upResp.Content.ReadAsStringAsync())!["plan"]!["id"]!.GetValue<string>();

        // 5. Run 3-pass extraction
        var extResp = await client.PostAsync($"/api/plans/{planId}/extract", null);
        extResp.EnsureSuccessStatusCode();

        // 6. Attempt build BEFORE approval -> MUST fail 409 Conflict!
        var preBuild = await client.PostAsync($"/api/floors/{flrId}/build", null);
        Assert(preBuild.StatusCode == HttpStatusCode.Conflict, $"Build before approval must return 409 Conflict, got {preBuild.StatusCode}");

        // 7. Approve coordinates
        var appResp = await client.PostAsync($"/api/floors/{flrId}/approve", null);
        appResp.EnsureSuccessStatusCode();

        // 8. Build approved floor -> generates .dyn & dispatches bridge job
        var buildResp = await client.PostAsync($"/api/floors/{flrId}/build", null);
        buildResp.EnsureSuccessStatusCode();
        var buildNode = JsonNode.Parse(await buildResp.Content.ReadAsStringAsync())!;
        Assert(buildNode["bridgeResponse"]!["ok"]!.GetValue<bool>(), "Bridge build response should succeed");
        var dynFull = buildNode["dynFullPath"]!.GetValue<string>();
        Assert(File.Exists(dynFull), "Generated .dyn file must exist on disk");
        var dynContent = await File.ReadAllTextAsync(dynFull);
        Assert(dynContent.Contains("PythonScriptNode") && dynContent.Contains("DR-01") && dynContent.Contains("BF_ID"), ".dyn must contain PythonScriptNode and approved BF_IDs");

        // 9. Edit D1 (DR-01) width and W2 (WN-02) sill height by Beamforge ID
        var editD1 = await client.PutAsync("/api/elements/DR-01", JsonBody(new { parameters = new { widthIn = 40 }, applyToRevit = true }));
        editD1.EnsureSuccessStatusCode();
        var editW2 = await client.PutAsync("/api/elements/WN-02", JsonBody(new { parameters = new { sillIn = 42 }, applyToRevit = true }));
        editW2.EnsureSuccessStatusCode();
        Assert(mockBridge.LastAction == "update_elements" && mockBridge.LastElementIds.SequenceEqual(["WN-02"]), "Targeted edit must update only the intended element");

        // 10. Remove one furniture item (FRN-01) by Beamforge ID
        var delFrn = await client.DeleteAsync("/api/elements/FRN-01?applyToRevit=true");
        delFrn.EnsureSuccessStatusCode();
        Assert(mockBridge.LastAction == "delete_elements" && mockBridge.LastElementIds.SequenceEqual(["FRN-01"]), "Delete must target FRN-01 only");

        // 11. Sync detects deleted element in Revit without recreating it
        mockBridge.SimulateMissingUniqueId = "uid-WN-03";
        var syncResp = await client.PostAsync($"/api/floors/{flrId}/sync", null);
        syncResp.EnsureSuccessStatusCode();
        var syncNode = JsonNode.Parse(await syncResp.Content.ReadAsStringAsync())!;
        Assert(syncNode["deletedInRevitCount"]!.GetValue<int>() == 1, "Sync must report element deleted in Revit");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestInstallerLifecycleAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_test_inst_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var installDir = Path.Combine(tmp, "ProgramFiles", "Beamforge");
        var dataDir = Path.Combine(tmp, "UserData", "Beamforge");
        var pyRevitCfg = Path.Combine(tmp, "pyRevit", "pyRevit_config.ini");
        var pyRevitDir = Path.Combine(tmp, "pyRevit-Master");
        Directory.CreateDirectory(Path.GetDirectoryName(pyRevitCfg)!);
        File.WriteAllText(pyRevitCfg, "[core]\nuserextensions = [\"C:\\\\OtherCompany\\\\MyTools.extension\"]\n[environment]\ntheme = dark\n");

        var engine = new InstallerEngine();

        // 1. Reject unsupported Revit version cleanly
        var bad = await engine.InstallOrRepairAsync(new InstallOptions(
            root, installDir, dataDir, pyRevitCfg, pyRevitDir, SimulateUnsupportedRevitOnly: true));
        Assert(!bad.Success && bad.Message.Contains("2024 only"), "Installer must refuse unsupported Revit versions");

        // 2. Clean install (test bypasses local registry requirement while exercising real file/DB/config/family work)
        var ok = await engine.InstallOrRepairAsync(new InstallOptions(
            root, installDir, dataDir, pyRevitCfg, pyRevitDir, SkipRevitDetectionForTest: true));
        Assert(ok.Success, $"Install failed: {ok.Message}");
        Assert(File.Exists(Path.Combine(dataDir, "beamforge.db")), "Installer must initialize SQLite DB");
        Assert(File.Exists(Path.Combine(dataDir, ".env")), "Installer must write .env");

        // Verify existing pyRevit extension was preserved alongside Beamforge
        var mergedIni = await File.ReadAllTextAsync(pyRevitCfg);
        Assert(mergedIni.Contains("MyTools.extension"), "Installer must preserve existing pyRevit extensions");
        Assert(mergedIni.Contains("Beamforge"), "Installer must register Beamforge extension");

        // Simulate user pasting API key and saving a project blob
        var env = new EnvConfig(installDir, Path.Combine(dataDir, ".env"));
        env.SetValues(new Dictionary<string, string?> { ["GEMINI_API_KEY"] = "user-secret-key-preserved" });
        var blobs = new BlobStore(Path.Combine(dataDir, "blobs"));
        var userBlob = blobs.PutBytes(Encoding.UTF8.GetBytes("user-project-data"), ".txt");

        // 3. Uninstall removes installDir & Beamforge extension registration, keeps DB, blobs, and API key
        var uninst = InstallerEngine.Uninstall(installDir);
        Assert(uninst.Success, "Uninstall must succeed");
        Assert(!Directory.Exists(installDir), "Install directory must be removed on uninstall");
        Assert(File.Exists(Path.Combine(dataDir, "beamforge.db")), "SQLite DB must be preserved on uninstall");
        Assert(File.Exists(userBlob.FullPath), "User blobs must be preserved on uninstall");
        var preservedEnv = new EnvConfig(root, Path.Combine(dataDir, ".env"));
        Assert(preservedEnv.GeminiApiKey == "user-secret-key-preserved", "User API key in .env must be preserved on uninstall");
        var afterIni = await File.ReadAllTextAsync(pyRevitCfg);
        Assert(afterIni.Contains("MyTools.extension") && !afterIni.Contains("Beamforge"), "Uninstall must remove Beamforge while preserving other pyRevit extensions");
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static StringContent JsonBody(object obj) =>
    new(JsonSerializer.Serialize(obj, JsonDefaults.Options), Encoding.UTF8, "application/json");

sealed class MockGeminiClient(string expectedJson) : IGeminiClient
{
    public Task<FloorExtraction> ExtractFloorPlanAsync(byte[] imageBytes, string mimeType, string floorName, int passNumber, JsonObject defaults, CancellationToken ct)
    {
        var ext = JsonSerializer.Deserialize<FloorExtraction>(expectedJson, JsonDefaults.Options)!;
        return Task.FromResult(ext);
    }

    public Task<string> ProposeRepairAsync(string dynJson, string buildErrorsJson, CancellationToken ct) =>
        Task.FromResult("{\"patches\":[]}");
}

sealed class InMemoryTestServer : IServer
{
    private Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? _dispatch;
    public IFeatureCollection Features { get; } = new FeatureCollection();

    public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull
    {
        _dispatch = async (request, ct) =>
        {
            var features = new FeatureCollection();
            var uri = request.RequestUri!;
            var reqFeature = new HttpRequestFeature
            {
                Protocol = "HTTP/1.1",
                Scheme = uri.Scheme,
                Method = request.Method.Method,
                Path = uri.AbsolutePath,
                PathBase = "",
                QueryString = uri.Query,
                RawTarget = uri.PathAndQuery
            };
            reqFeature.Headers["Host"] = uri.Authority;
            foreach (var h in request.Headers)
                reqFeature.Headers[h.Key] = h.Value.ToArray();

            if (request.Content is not null)
            {
                foreach (var h in request.Content.Headers)
                    reqFeature.Headers[h.Key] = h.Value.ToArray();
                var reqBytes = await request.Content.ReadAsByteArrayAsync(ct);
                reqFeature.Body = new MemoryStream(reqBytes);
            }

            var respStream = new MemoryStream();
            var respFeature = new HttpResponseFeature { Body = respStream };
            features.Set<IHttpRequestFeature>(reqFeature);
            features.Set<IHttpResponseFeature>(respFeature);
            features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(respStream));

            var context = application.CreateContext(features);
            Exception? error = null;
            try
            {
                await application.ProcessRequestAsync(context);
            }
            catch (Exception ex)
            {
                error = ex;
                throw;
            }
            finally
            {
                application.DisposeContext(context, error);
            }

            respStream.Position = 0;
            var msg = new HttpResponseMessage((HttpStatusCode)respFeature.StatusCode)
            {
                Content = new ByteArrayContent(respStream.ToArray())
            };
            foreach (var h in respFeature.Headers)
            {
                if (!msg.Headers.TryAddWithoutValidation(h.Key, h.Value.ToArray()))
                    msg.Content.Headers.TryAddWithoutValidation(h.Key, h.Value.ToArray());
            }
            return msg;
        };
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public void Dispose() { }

    public HttpMessageHandler CreateHandler() => new Handler(this);

    private sealed class Handler(InMemoryTestServer server) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            server._dispatch!(request, cancellationToken);
    }
}

sealed class MockPyRevitBridge(string token) : HttpMessageHandler
{
    public string? LastAction { get; private set; }
    public List<string> LastElementIds { get; private set; } = [];
    public string? SimulateMissingUniqueId { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!request.Headers.TryGetValues("X-Beamforge-Token", out var vals) || vals.FirstOrDefault() != token)
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        var path = request.RequestUri?.AbsolutePath ?? "";
        object responseObj;
        if (path == "/beamforge/health")
        {
            responseObj = new { ok = true, revitVersion = 2024, documentOpen = true, activeDocumentTitle = "TestModel.rvt" };
        }
        else
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var node = JsonNode.Parse(body)!;
            if (path == "/beamforge/sync")
            {
                var expected = node["expectedUniqueIds"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
                var missing = SimulateMissingUniqueId is not null && expected.Contains(SimulateMissingUniqueId)
                    ? new[] { SimulateMissingUniqueId }
                    : Array.Empty<string>();
                responseObj = new { ok = true, found = Array.Empty<object>(), missingUniqueIds = missing };
            }
            else
            {
                LastAction = node["action"]?.GetValue<string>();
                var elems = node["elements"]!.AsArray();
                LastElementIds = elems.Select(e => e!["id"]!.GetValue<string>()).ToList();
                var outcomes = elems.Select((e, idx) => new
                {
                    bfId = e!["id"]!.GetValue<string>(),
                    bfCode = e["bfCode"]!.GetValue<string>(),
                    revitUniqueId = $"uid-{e["id"]!.GetValue<string>()}",
                    revitElementId = 1000 + idx,
                    status = "built",
                    message = (string?)null
                }).ToList();
                responseObj = new { ok = true, jobId = node["jobId"]!.GetValue<string>(), outcomes, errors = Array.Empty<object>() };
            }
        }

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(responseObj, JsonDefaults.Options), Encoding.UTF8, "application/json")
        };
    }
}
