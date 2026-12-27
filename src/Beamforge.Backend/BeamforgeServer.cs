using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Core.AI;
using Beamforge.Core.Bridge;
using Beamforge.Core.Cad;
using Beamforge.Core.Configuration;
using Beamforge.Core.Dynamo;
using Beamforge.Core.EnvironmentCheck;
using Beamforge.Core.Families;
using Beamforge.Core.Geometry;
using Beamforge.Core.Models;
using Beamforge.Core.Parameters;
using Beamforge.Core.Pdf;
using Beamforge.Core.Revit;
using Beamforge.Core.Storage;
using Beamforge.Core.Updates;

namespace Beamforge.Backend;

public sealed class BeamforgeAppContext : IDisposable
{
    public EnvConfig Env { get; }
    public SqliteDb Db { get; }
    public BeamforgeRepository Repo { get; }
    public BlobStore Blobs { get; }
    public ParameterResolver Parameters { get; }
    public FamilyManifestService Families { get; }
    public CsmLibraryService Csm { get; }
    public UpdateChecker Updates { get; }
    public RevitBridgeClient Bridge { get; }
    public IGeminiClient Gemini { get; }
    public bool HasInjectedSingleClient { get; }
    public AiOrchestratorTeam Orchestrator { get; }
    public SelfLearningStore Learning { get; }
    public AutoRunOrchestrator AutoRun { get; }
    public AutonomousGuideLoader Guides { get; }
    public SixAgentPlanner SixAgents { get; }
    public SixAgentStore SixAgentStore { get; }
    public ExtractionPipeline Pipeline { get; }
    public ProgressTracker Progress { get; }
    public IReadOnlyList<string> AppliedMigrations { get; }

    public BeamforgeAppContext(
        string rootDirectory,
        string? envFilePath = null,
        IGeminiClient? geminiClient = null,
        HttpClient? bridgeHttpClient = null)
    {
        Env = new EnvConfig(rootDirectory, envFilePath);
        Env.EnsureBridgeToken();
        Directory.CreateDirectory(Env.DataDir);
        Directory.CreateDirectory(Env.BlobDir);
        Directory.CreateDirectory(Env.BackupDir);

        Db = new SqliteDb(Env.DbPath);
        AppliedMigrations = MigrationRunner.ApplyMigrations(Db, Env.MigrationsDir);
        Repo = new BeamforgeRepository(Db);
        Blobs = new BlobStore(Env.BlobDir);
        Parameters = new ParameterResolver(Env.DefaultParametersPath);
        Families = new FamilyManifestService(Env);
        Csm = new CsmLibraryService(Db, Env.RootDirectory);
        Updates = new UpdateChecker(Env);
        Bridge = new RevitBridgeClient(Env, bridgeHttpClient);
        HasInjectedSingleClient = geminiClient is not null;
        Gemini = geminiClient ?? AiProviderFactory.Create(Env);
        Orchestrator = new AiOrchestratorTeam(Env);
        Learning = new SelfLearningStore(Db, Env.DataDir);
        AutoRun = new AutoRunOrchestrator(Db, Learning);
        Guides = new AutonomousGuideLoader(Env.RootDirectory);
        SixAgents = new SixAgentPlanner(Guides);
        SixAgentStore = new SixAgentStore(Db);
        Pipeline = new ExtractionPipeline(Env, Repo, Parameters, Gemini);
        Progress = new ProgressTracker();
    }

    public void Dispose() => Db.Dispose();
}

public static class BeamforgeServer
{
    public static WebApplication BuildWebApplication(
        BeamforgeAppContext ctx,
        string[]? args = null,
        bool bindLoopbackUrl = true,
        Action<WebApplicationBuilder>? configureBuilder = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args ?? [],
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = ResolveWebRoot(ctx.Env.RootDirectory)
        });

        builder.Logging.ClearProviders();
        builder.Logging.AddConsole();

        if (bindLoopbackUrl)
        {
            var host = ctx.Env.Host;
            if (host != "127.0.0.1" && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Security rule: Beamforge backend must bind to 127.0.0.1 only (configured: '{host}').");
            }
            builder.WebHost.UseUrls($"http://{host}:{ctx.Env.Port}");
        }

        configureBuilder?.Invoke(builder);

        builder.Services.AddSingleton(ctx);
        builder.Services.AddHostedService<ExtractionWatchdogService>();
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            o.SerializerOptions.PropertyNameCaseInsensitive = true;
        });

        var app = builder.Build();
        // Run stale-run watchdog immediately at backend startup (in addition to background timer).
        ctx.Repo.FailStaleExtractionRuns(TimeSpan.FromSeconds(Math.Max(5, ctx.Env.GeminiWatchdogTimeoutSeconds)));
        app.UseDefaultFiles();
        app.UseStaticFiles();
        MapApiEndpoints(app);
        return app;
    }

    private static string ResolveWebRoot(string rootDir)
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "wwwroot"),
            Path.Combine(rootDir, "src", "Beamforge.Backend", "wwwroot")
        };
        return candidates.FirstOrDefault(Directory.Exists) ?? Path.Combine(AppContext.BaseDirectory, "wwwroot");
    }

    private static IResult DomainRefusalResponse(ProjectDomainResult check, int pagesIndexed, bool domainReused) =>
        Results.UnprocessableEntity(new
        {
            ok = false,
            unsupportedDomain = check.Domain,
            signalCount = check.SignalCount,
            matchedSignals = check.MatchedSignals,
            message = check.Message,
            qaReport = check.QaReport,
            revisionCloudNote = check.RevisionCloudNote,
            plannedElements = 0,
            fakeWallsColumnsFootings = 0,
            pagesIndexed,
            domainReused
        });

    public static void MapApiEndpoints(WebApplication app)
    {
        var api = app.MapGroup("/api");

        // --- Health ---
        api.MapGet("/health", async (BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var envReport = RevitEnvironmentDetector.Inspect();
            var bridgeHealth = await ctx.Bridge.CheckHealthAsync(ct);
            var familyCache = ctx.Families.CheckCache();
            return Results.Ok(new
            {
                status = "ok",
                appVersion = UpdateChecker.CurrentAppVersion,
                host = ctx.Env.Host,
                port = ctx.Env.Port,
                dbPath = ctx.Env.DbPath,
                appliedMigrations = ctx.AppliedMigrations,
                hasGeminiApiKey = !string.IsNullOrWhiteSpace(ctx.Env.GeminiApiKey),
                standalone = ctx.Env.StandaloneMode,
                licence = BuildLicenceStatus(ctx.Env),
                revit = envReport,
                bridge = bridgeHealth,
                families = new
                {
                    total = familyCache.Count,
                    valid = familyCache.Count(f => f.HashValid)
                }
            });
        });

        // --- Licence / standalone status (local serial only; never calls an online licence server) ---
        api.MapGet("/licence/status", (BeamforgeAppContext ctx) => Results.Ok(BuildLicenceStatus(ctx.Env)));

        // --- Settings (secrets stay in .env, never returned raw) ---
        api.MapGet("/settings", (BeamforgeAppContext ctx) =>
            Results.Ok(ctx.Env.GetSafeSettingsSummary()));

        api.MapPut("/settings", async (HttpRequest req, BeamforgeAppContext ctx) =>
        {
            var body = await JsonNode.ParseAsync(req.Body) as JsonObject ?? new JsonObject();
            var updates = new Dictionary<string, string?>();
            MapIfPresent(body, "geminiApiKey", "GEMINI_API_KEY", updates);
            MapIfPresent(body, "geminiModel", "GEMINI_MODEL", updates);
            MapIfPresent(body, "geminiApiBaseUrl", "GEMINI_API_BASE_URL", updates);
            MapIfPresent(body, "geminiTimeoutSeconds", "GEMINI_TIMEOUT_SECONDS", updates);
            MapIfPresent(body, "geminiMaxRetries", "GEMINI_MAX_RETRIES", updates);
            MapIfPresent(body, "pyRevitRoutesHost", "PYREVIT_ROUTES_HOST", updates);
            MapIfPresent(body, "pyRevitRoutesPort", "PYREVIT_ROUTES_PORT", updates);
            MapIfPresent(body, "updateCheckOnStart", "UPDATE_CHECK_ON_START", updates);
            MapIfPresent(body, "familyCacheDir", "FAMILY_CACHE_DIR", updates);
            MapIfPresent(body, "revitLibraryDir", "REVIT_LIBRARY_DIR", updates);

            if (updates.Count > 0)
            {
                ctx.Env.SetValues(updates);
            }
            return Results.Ok(ctx.Env.GetSafeSettingsSummary());
        });

        // --- Parameters (5-level hierarchy) ---
        api.MapGet("/parameters/defaults", (BeamforgeAppContext ctx) =>
            Results.Ok(ctx.Parameters.GetEffectiveGlobal(ctx.Repo)));

        api.MapPut("/parameters", async (HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body) as JsonObject
                ?? throw new BadHttpRequestException("Invalid JSON body.");
            var scope = body["scope"]?.GetValue<string>() ?? "global";
            var targetId = body["targetId"]?.GetValue<string>() ?? "default";
            var projectId = body["projectId"]?.GetValue<string>();
            var floorId = body["floorId"]?.GetValue<string>();
            var applyToRevit = body["applyToRevit"]?.GetValue<bool>() ?? false;
            var overrides = body["overrides"] as JsonObject ?? new JsonObject();

            var affected = ctx.Parameters.ApplyScopeUpdate(ctx.Repo, scope, targetId, overrides, projectId, floorId);
            BridgeBuildResponse? bridgeResp = null;

            if (applyToRevit)
            {
                var builtAffected = affected.Where(e => !string.IsNullOrWhiteSpace(e.RevitUniqueId)).ToList();
                if (builtAffected.Count > 0 && builtAffected[0].FloorId is not null)
                {
                    var flr = ctx.Repo.GetFloor(builtAffected[0].FloorId!)!;
                    var job = BuildJobFromElements("update_elements", flr, builtAffected, null);
                    bridgeResp = await ctx.Bridge.SendJobAsync(job, ct);
                }
            }

            return Results.Ok(new
            {
                scope,
                targetId,
                affectedCount = affected.Count,
                affectedElementIds = affected.Select(a => a.Id).ToList(),
                bridgeResult = bridgeResp
            });
        });

        // --- Projects & Floors ---
        api.MapGet("/projects", (BeamforgeAppContext ctx) =>
            Results.Ok(ctx.Repo.ListProjects()));

        api.MapPost("/projects", async (HttpRequest req, BeamforgeAppContext ctx) =>
        {
            var body = await JsonNode.ParseAsync(req.Body) as JsonObject ?? new JsonObject();
            var name = body["name"]?.GetValue<string>() ?? "Untitled Project";
            var templateName = body["templateName"]?.GetValue<string>() ?? "US Imperial";
            var revitVersion = body["revitVersion"]?.GetValue<int>() ?? 2024;
            if (revitVersion != 2024)
            {
                return Results.BadRequest(new { error = "Only Revit 2024 is supported in v1." });
            }
            var parmsJson = body["parameters"]?.ToJsonString() ?? "{}";
            var proj = ctx.Repo.CreateProject(name, revitVersion, templateName, parmsJson);
            return Results.Created($"/api/projects/{proj.Id}", proj);
        });

        api.MapGet("/projects/{projectId}", (string projectId, BeamforgeAppContext ctx) =>
        {
            var proj = ctx.Repo.GetProject(projectId);
            if (proj is null) return Results.NotFound();
            var floors = ctx.Repo.ListFloors(projectId);
            var effectiveParams = ctx.Parameters.ResolveForProject(ctx.Repo, proj);
            return Results.Ok(new { project = proj, floors, effectiveParameters = effectiveParams });
        });

        api.MapGet("/projects/{projectId}/domain", (string projectId, BeamforgeAppContext ctx) =>
        {
            var stored = ctx.Repo.GetProjectDomain(projectId);
            return stored is null
                ? Results.NotFound(new { error = "No stored domain profile for this project." })
                : Results.Ok(stored);
        });

        api.MapGet("/projects/{projectId}/floors", (string projectId, BeamforgeAppContext ctx) =>
            Results.Ok(ctx.Repo.ListFloors(projectId)));

        api.MapPost("/projects/{projectId}/floors", async (string projectId, HttpRequest req, BeamforgeAppContext ctx) =>
        {
            var proj = ctx.Repo.GetProject(projectId);
            if (proj is null) return Results.NotFound(new { error = "Project not found" });

            var body = await JsonNode.ParseAsync(req.Body) as JsonObject ?? new JsonObject();
            var name = body["name"]?.GetValue<string>() ?? "First Floor";
            var elev = body["levelElevationFt"]?.GetValue<double>() ?? 0.0;
            var fh = body["floorHeightFt"]?.GetValue<double>() ?? 10.0;
            var ch = body["ceilingHeightFt"]?.GetValue<double>() ?? 9.0;
            var sort = body["sortOrder"]?.GetValue<int>() ?? 0;

            var floor = ctx.Repo.CreateFloor(projectId, name, elev, fh, ch, sort);
            return Results.Created($"/api/floors/{floor.Id}", floor);
        });

        // --- Floor Plan Upload (Image or PDF) ---
        api.MapPost("/floors/{floorId}/plans", async (string floorId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found" });

            byte[] bytes;
            string fileName;
            string mimeType;

            if (req.HasFormContentType)
            {
                var form = await req.ReadFormAsync(ct);
                var file = form.Files.FirstOrDefault();
                if (file is null || file.Length == 0)
                    return Results.BadRequest(new { error = "No plan file uploaded." });

                fileName = file.FileName;
                mimeType = (string.IsNullOrWhiteSpace(file.ContentType) || file.ContentType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
                    ? GuessMime(fileName)
                    : file.ContentType;
                using var ms = new MemoryStream();
                await file.CopyToAsync(ms, ct);
                bytes = ms.ToArray();
            }
            else
            {
                var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject
                    ?? throw new BadHttpRequestException("Expected multipart file or JSON payload.");
                fileName = body["fileName"]?.GetValue<string>() ?? "floor-plan.webp";
                mimeType = body["mimeType"]?.GetValue<string>() ?? GuessMime(fileName);
                var b64 = body["base64Data"]?.GetValue<string>() ?? "";
                bytes = Convert.FromBase64String(b64);
            }

            if (mimeType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                var pdfBlob = ctx.Blobs.PutBytes(bytes, ".pdf");
                var pages = await LocalPdfRenderer.RenderPdfToPngPagesAsync(pdfBlob.FullPath, ctx.Env.DataDir, ct);
                var createdPlans = new List<PlanFileRecord>();
                foreach (var page in pages)
                {
                    var pngBlob = ctx.Blobs.PutBytes(page.PngBytes, ".png");
                    var rec = ctx.Repo.CreatePlanFile(
                        floor.ProjectId,
                        floor.Id,
                        $"{Path.GetFileNameWithoutExtension(fileName)}_page{page.PageNumber}.png",
                        pngBlob,
                        "image/png",
                        pages.Count);
                    createdPlans.Add(rec);
                }
                return Results.Created($"/api/floors/{floor.Id}/plans", new { renderedFromPdf = true, pages = createdPlans });
            }

            if (AutoCadPlanParser.IsAutoCadExtension(fileName))
            {
                if (AutoCadPlanParser.IsAppleDiskImage(bytes))
                {
                    return Results.BadRequest(new { error = "Only AutoCAD DWG/DXF CAD files, PDFs, or plan images are supported; this .dmg is not an AutoCAD drawing." });
                }

                var cadExt = Path.GetExtension(fileName).ToLowerInvariant();
                var cadBlob = ctx.Blobs.PutBytes(bytes, cadExt);
                var cadMime = cadExt == ".dxf" ? "image/vnd.dxf" : "application/acad";
                var cadPlan = ctx.Repo.CreatePlanFile(floor.ProjectId, floor.Id, fileName, cadBlob, cadMime, 1);

                try
                {
                    var tmpCad = Path.Combine(Path.GetTempPath(), $"bf_cad_{Guid.NewGuid():N}{cadExt}");
                    await File.WriteAllBytesAsync(tmpCad, bytes, ct);
                    try
                    {
                        var cadRes = ACadSharpDwgReader.ReadCadFile(tmpCad);
                        var previewBlob = ctx.Blobs.PutBytes(cadRes.PreviewPngBytes, ".png");
                        ctx.Repo.SetSetting($"planPreview.{cadPlan.Id}", previewBlob.RelativePath);
                        var jsonBlob = ctx.Blobs.PutBytes(System.Text.Encoding.UTF8.GetBytes(cadRes.SummaryJson), ".json");
                        ctx.Repo.SetSetting($"planCadJson.{cadPlan.Id}", jsonBlob.RelativePath);
                    }
                    finally
                    {
                        try { File.Delete(tmpCad); } catch { }
                    }
                }
                catch
                {
                    if (AutoCadPlanParser.IsAsciiDxf(bytes))
                    {
                        var parsed = AutoCadPlanParser.ParseAsciiDxf(bytes, cadExt.TrimStart('.'));
                        var extPreview = AutoCadPlanParser.BuildExtractionFromCad(parsed, floor.Name, floor.FloorHeightFt);
                        var pngBytes = AutoCadPlanParser.RenderCadPreviewPng(extPreview);
                        var previewBlob = ctx.Blobs.PutBytes(pngBytes, ".png");
                        ctx.Repo.SetSetting($"planPreview.{cadPlan.Id}", previewBlob.RelativePath);
                    }
                }

                return Results.Created($"/api/plans/{cadPlan.Id}", new { renderedFromPdf = false, cadPlan = true, plan = cadPlan, pages = new[] { cadPlan } });
            }

            var ext = Path.GetExtension(fileName);
            var blob = ctx.Blobs.PutBytes(bytes, string.IsNullOrEmpty(ext) ? ".webp" : ext);
            var plan = ctx.Repo.CreatePlanFile(floor.ProjectId, floor.Id, fileName, blob, mimeType, 1);
            return Results.Created($"/api/plans/{plan.Id}", new { renderedFromPdf = false, plan, pages = new[] { plan } });
        });

        api.MapGet("/floors/{floorId}/plans", (string floorId, BeamforgeAppContext ctx) =>
            Results.Ok(ctx.Repo.ListPlanFilesForFloor(floorId)));

        api.MapGet("/plans/{planId}/image", (string planId, HttpResponse resp, BeamforgeAppContext ctx) =>
        {
            var plan = ctx.Repo.GetPlanFile(planId);
            if (plan is null) return Results.NotFound();

            resp.Headers.CacheControl = "no-store, no-cache, must-revalidate";
            resp.Headers.Pragma = "no-cache";

            var previewJson = ctx.Repo.GetSettingJson($"planPreview.{planId}");
            if (!string.IsNullOrWhiteSpace(previewJson))
            {
                var rel = JsonSerializer.Deserialize<string>(previewJson);
                if (!string.IsNullOrWhiteSpace(rel))
                {
                    var previewFull = ctx.Blobs.ResolveFullPath(rel);
                    if (File.Exists(previewFull))
                        return Results.File(previewFull, "image/png");
                }
            }

            var fullPath = ctx.Blobs.ResolveFullPath(plan.BlobPath);
            if (!File.Exists(fullPath)) return Results.NotFound();
            return Results.File(fullPath, plan.MimeType);
        });

        // --- Three-Pass AI Extraction (or Vector CAD Extraction for DWG/DXF/DMG) ---
        api.MapPost("/plans/{planId}/extract", async (string planId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var plan = ctx.Repo.GetPlanFile(planId);
            if (plan is null) return Results.NotFound(new { error = "Plan file not found" });
            if (plan.FloorId is null) return Results.BadRequest(new { error = "Plan file is not linked to a floor." });

            var floor = ctx.Repo.GetFloor(plan.FloorId)!;
            var project = ctx.Repo.GetProject(plan.ProjectId)!;
            var force = req.Query["force"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase);

            // Reuse approved compact plan context cache immediately unless ?force=true is requested
            if (!force)
            {
                var cached = ctx.Pipeline.ContextCache.TryLoadApproved(plan.BlobSha256);
                if (cached is not null)
                {
                    var cachedBundle = ctx.Pipeline.RunFromCachedApprovedContext(plan, cached, floor, project);
                    if (AutoCadPlanParser.IsAutoCadExtension(plan.OriginalName))
                    {
                        var cachedPreviewPng = AutoCadPlanParser.RenderCadPreviewPng(cachedBundle.Extraction);
                        var cachedPreviewBlob = ctx.Blobs.PutBytes(cachedPreviewPng, ".png");
                        ctx.Repo.SetSetting($"planPreview.{plan.Id}", cachedPreviewBlob.RelativePath);
                    }
                    var cachedElements = ctx.Repo.ListElementsForFloor(floor.Id);
                    return Results.Ok(new { verification = cachedBundle, elements = cachedElements, fromCache = true });
                }
            }

            var fullPath = ctx.Blobs.ResolveFullPath(plan.BlobPath);
            var fileBytes = await File.ReadAllBytesAsync(fullPath, ct);

            ctx.Progress.Start(floor.Id, "extract", "Reading uploaded floor plan...", 10);

            if (AutoCadPlanParser.IsAutoCadExtension(plan.OriginalName))
            {
                var defaults = ctx.Parameters.ResolveForFloor(ctx.Repo, project, floor);
                ParsedCadDrawing parsedCad;
                var cadExt = Path.GetExtension(plan.OriginalName).TrimStart('.').ToLowerInvariant();

                if (AutoCadPlanParser.IsAsciiDxf(fileBytes))
                {
                    ctx.Progress.Advance(floor.Id, "Parsing ASCII DXF vector entities...", 25);
                    parsedCad = AutoCadPlanParser.ParseAsciiDxf(fileBytes, cadExt);
                }
                else if (AutoCadPlanParser.IsBinaryDwgHeader(fileBytes))
                {
                    ctx.Progress.Advance(floor.Id, "Extracting binary DWG entities via Revit 2024 RealDWG bridge...", 25);
                    var (cadOk, bridgeJson, bridgeErr) = await ctx.Bridge.ExtractCadEntitiesAsync(fullPath, ct);
                    if (!cadOk || string.IsNullOrWhiteSpace(bridgeJson))
                    {
                        ctx.Progress.Complete(floor.Id, bridgeErr ?? "DWG extraction failed.", "error");
                        return Results.UnprocessableEntity(new
                        {
                            error = $"Binary DWG extraction failed via Revit 2024 bridge: {bridgeErr ?? "empty response"}"
                        });
                    }
                    parsedCad = AutoCadPlanParser.ParseFromBridgeJson(bridgeJson, cadExt);
                }
                else
                {
                    ctx.Progress.Complete(floor.Id, "Unrecognized AutoCAD drawing format.", "error");
                    return Results.BadRequest(new { error = "File is not a recognized AutoCAD DWG or DXF drawing." });
                }

                ctx.Progress.Advance(floor.Id, "Splitting multi-plan sheets (Right → Level 1, Left → Level 2)...", 42);
                var splitPlans = AutoCadPlanParser.SplitSideBySidePlans(parsedCad);
                var primaryCad = splitPlans[0]; // Right plan -> Level 1 (or single plan if not split)

                ctx.Progress.Advance(floor.Id, "Collapsing solid walls, unifying widths (E / E÷2), squaring columns & trimming faces...", 62);
                var cadExtResult = AutoCadPlanParser.BuildExtractionFromCad(primaryCad.Drawing, floor.Name, floor.FloorHeightFt, defaults);
                AutoCadPlanParser.ApplyFloorIdPrefix(cadExtResult, "L1");
                var cadBundle = ctx.Pipeline.RunCadExtractionVerification(plan, cadExtResult, floor, project);

                ctx.Progress.Advance(floor.Id, "Rendering aligned AutoCAD underlay & caching plan context...", 80);
                var (originX, originY) = ParseCadOriginOffset(cadBundle.Extraction.Notes);
                ctx.Repo.SetSetting($"cadOrigin.{plan.Id}", JsonSerializer.Serialize(new { x = originX, y = originY }));

                var previewPng = AutoCadPlanParser.RenderCadPreviewPng(cadBundle.Extraction, primaryCad.Drawing, originX, originY);
                var previewBlob = ctx.Blobs.PutBytes(previewPng, ".png");
                ctx.Repo.SetSetting($"planPreview.{plan.Id}", previewBlob.RelativePath);

                // If CAD contains two side-by-side plans, place the RIGHT plan on Level 1 and the LEFT plan on Level 2 stacked directly above!
                string? level2FloorId = null;
                if (splitPlans.Count >= 2)
                {
                    ctx.Progress.Advance(floor.Id, "Building stacked Level 2 floor from left CAD plan...", 90);
                    var secondary = splitPlans[1];
                    var existingFloors = ctx.Repo.ListFloors(project.Id);
                    var lvl2Elev = floor.LevelElevationFt + floor.FloorHeightFt;
                    var level2 = existingFloors.FirstOrDefault(f =>
                        f.Id != floor.Id &&
                        (f.Name.Equals("Level 2", StringComparison.OrdinalIgnoreCase) ||
                         f.Name.Equals("Second Floor", StringComparison.OrdinalIgnoreCase) ||
                         Math.Abs(f.LevelElevationFt - lvl2Elev) < 0.25));
                    if (level2 is null)
                    {
                        level2 = ctx.Repo.CreateFloor(project.Id, "Level 2", lvl2Elev, floor.FloorHeightFt, floor.CeilingHeightFt ?? 9.0, floor.SortOrder + 1);
                    }
                    level2FloorId = level2.Id;

                    var lvl2Plan = ctx.Repo.ListPlanFilesForFloor(level2.Id).FirstOrDefault(p => p.BlobSha256 == plan.BlobSha256);
                    if (lvl2Plan is null)
                    {
                        var fullBlob = new StoredBlob(plan.BlobSha256, plan.BlobPath, fullPath, plan.SizeBytes);
                        lvl2Plan = ctx.Repo.CreatePlanFile(project.Id, level2.Id, $"{Path.GetFileNameWithoutExtension(plan.OriginalName)}_Level2{Path.GetExtension(plan.OriginalName)}", fullBlob, plan.MimeType, 1);
                    }

                    var lvl2Defaults = ctx.Parameters.ResolveForFloor(ctx.Repo, project, level2);
                    var lvl2Ext = AutoCadPlanParser.BuildExtractionFromCad(secondary.Drawing, level2.Name, level2.FloorHeightFt, lvl2Defaults);
                    AutoCadPlanParser.ApplyFloorIdPrefix(lvl2Ext, "L2");
                    var lvl2Bundle = ctx.Pipeline.RunCadExtractionVerification(lvl2Plan, lvl2Ext, level2, project);

                    var (ox2, oy2) = ParseCadOriginOffset(lvl2Bundle.Extraction.Notes);
                    ctx.Repo.SetSetting($"cadOrigin.{lvl2Plan.Id}", JsonSerializer.Serialize(new { x = ox2, y = oy2 }));

                    var lvl2Png = AutoCadPlanParser.RenderCadPreviewPng(lvl2Bundle.Extraction, secondary.Drawing, ox2, oy2);
                    var lvl2PreviewBlob = ctx.Blobs.PutBytes(lvl2Png, ".png");
                    ctx.Repo.SetSetting($"planPreview.{lvl2Plan.Id}", lvl2PreviewBlob.RelativePath);
                }

                var cadElements = ctx.Repo.ListElementsForFloor(floor.Id);
                ctx.Progress.Complete(
                    floor.Id,
                    $"Extracted {cadBundle.Extraction.Walls.Count} solid walls, {cadBundle.Extraction.Columns.Count} square columns, {cadBundle.Extraction.Openings.Count(o => o.Kind == "door")} doors, {cadBundle.Extraction.Openings.Count(o => o.Kind == "window")} windows" + (splitPlans.Count >= 2 ? " (Level 1 & Level 2 created)." : "."),
                    cadBundle.HasBlockingErrors ? "warnings" : "ready");
                return Results.Ok(new
                {
                    verification = cadBundle,
                    elements = cadElements,
                    multiLevelDetected = splitPlans.Count >= 2,
                    level2FloorId
                });
            }

            try
            {
                // LIVE PRODUCTION PATH: Route raster extraction through Deterministic CV + Online 5-Agent Orchestrator Team!
                // (Only unit tests that explicitly inject a single MockGeminiClient bypass this to test legacy 3-pass spies.)
                if (!ctx.HasInjectedSingleClient && !plan.MimeType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase))
                {
                    var cal = ctx.Repo.GetFloorCalibration(floor.Id);
                    if (cal is null || cal.PixelsPerFoot <= 0)
                    {
                        var errCal = "Calibration required before 5-agent extraction: set Origin & Pixels/ft in Step 2 first.";
                        ctx.Progress.Complete(floor.Id, errCal, "failed-with-reason");
                        return Results.UnprocessableEntity(new { error = errCal });
                    }

                    ctx.Progress.Advance(floor.Id, "Running deterministic CV (locked IDs) & OCR...", 25);
                    var scriptPath = ResolvePixelHelperScript(ctx.Env.RootDirectory);
                    if (scriptPath is null)
                    {
                        var errScr = "Missing scripts/plan_pixels_ocr.ps1 required for deterministic CV. Run BeamforgeSetup.exe --repair.";
                        ctx.Progress.Complete(floor.Id, errScr, "failed-with-reason");
                        return Results.Problem(errScr, statusCode: 500);
                    }

                    var tmpDir = Path.Combine(ctx.Env.DataDir, "tmp-cv", Guid.NewGuid().ToString("N")[..8]);
                    Directory.CreateDirectory(tmpDir);
                    CandidatePlanGeometry cv;
                    try
                    {
                        var outPix = Path.Combine(tmpDir, "plan.bfpx");
                        var outOcr = Path.Combine(tmpDir, "ocr.json");
                        var psi = new System.Diagnostics.ProcessStartInfo("powershell",
                            $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -ImagePath \"{fullPath}\" -OutPixels \"{outPix}\" -OutOcrJson \"{outOcr}\"")
                        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                        using var proc = System.Diagnostics.Process.Start(psi)
                            ?? throw new InvalidOperationException("Failed to launch plan_pixels_ocr.ps1");
                        proc.WaitForExit(30000);
                        if (proc.ExitCode != 0)
                            throw new InvalidOperationException($"plan_pixels_ocr.ps1 failed ({proc.ExitCode}): {proc.StandardError.ReadToEnd()}");

                        var rgb = RgbImage.LoadBfpx(outPix);
                        if (cal.ImageWPx > 0 && cal.ImageHPx > 0 &&
                            (Math.Abs(cal.ImageWPx - rgb.Width) > 2 || Math.Abs(cal.ImageHPx - rgb.Height) > 2))
                        {
                            var errDim = $"Calibration mismatch: saved calibration is for {cal.ImageWPx}x{cal.ImageHPx} px, but this sheet is {rgb.Width}x{rgb.Height} px. Recalibrate Origin & Pixels/ft for this sheet (or use a fresh floor) before extracting.";
                            ctx.Progress.Complete(floor.Id, errDim, "failed-with-reason");
                            return Results.UnprocessableEntity(new { error = errDim, calibrationMismatch = true, expectedW = cal.ImageWPx, expectedH = cal.ImageHPx, actualW = rgb.Width, actualH = rgb.Height });
                        }
                        var tf = new PlanTransform(cal.PixelsPerFoot, new Point2D(cal.OriginXPx, cal.OriginYPx), new ImageBoundsPx(rgb.Width, rgb.Height));
                        var ocrTokens = new List<OcrToken>();
                        if (File.Exists(outOcr))
                        {
                            try
                            {
                                var ocrArr = JsonNode.Parse(await File.ReadAllTextAsync(outOcr, ct)) as JsonArray;
                                if (ocrArr is not null)
                                {
                                    foreach (var item in ocrArr.OfType<JsonObject>())
                                    {
                                        var txt = item["text"]?.GetValue<string>() ?? "";
                                        var cx = item["x"]?.GetValue<double>() ?? 0.0;
                                        var cy = item["y"]?.GetValue<double>() ?? 0.0;
                                        if (!string.IsNullOrWhiteSpace(txt))
                                            ocrTokens.Add(new OcrToken(txt, txt, "room_label", tf.ImageToWorld(cx, cy), new PixelBounds((int)cx, (int)cy, 1, 1), 0.85));
                                    }
                                }
                            }
                            catch { /* non-fatal OCR parse */ }
                        }
                        cv = DeterministicPlanDetector.Detect(rgb, tf, floor.Name, ocrTokens);
                    }
                    finally
                    {
                        try { Directory.Delete(tmpDir, true); } catch { }
                    }

                    if (cv.Walls.Count == 0 && cv.Columns.Count == 0)
                    {
                        var errEmptyCv =
                            "Deterministic CV found 0 poché walls on this sheet (it may be a color-filled or thin-line architectural PDF, or the saved calibration may belong to a different image). " +
                            "No AI vote tokens were spent. Recalibrate Origin/Scale for this sheet or provide an AutoCAD DXF/DWG or dark-poché raster plan.";
                        ctx.Progress.Complete(floor.Id, errEmptyCv, "failed-with-reason");
                        return Results.UnprocessableEntity(new { error = errEmptyCv, zeroWallsDetected = true });
                    }

                    ctx.Progress.Advance(floor.Id, "Running 5-agent team (Gemini + Z.ai + Groq -> OpenRouter sub -> Laya tie-only)...", 55);
                    var defaults = ctx.Parameters.ResolveForFloor(ctx.Repo, project, floor);
                    var voteReport = await ctx.Orchestrator.ClassifyWithTeamAsync(fileBytes, plan.MimeType, cv, floor.Name, defaults, ct);

                    var merged = AiOrchestratorTeam.ApplyTeamReportToLockedGeometry(cv, voteReport, floor.FloorHeightFt);
                    StructuralLayoutRules.ApplyWallIntersectionColumns(merged, floor.FloorHeightFt, defaults);
                    var slabThickIn = defaults["structure"]?["slabThicknessIn"]?.GetValue<double>() ?? 5.0;
                    var issues = GeometryValidator.Validate(merged, floor.FloorHeightFt, slabThickIn);
                    var overallConf = Math.Round(Math.Clamp(voteReport.AgreementRate > 0 ? voteReport.AgreementRate : 0.75, 0.1, 0.99), 3);

                    ctx.Repo.SaveExtraction(plan.Id, 1, $"orchestrator-{voteReport.OrchestratorMode}",
                        JsonSerializer.Serialize(new { extraction = merged, voteReport }, JsonDefaults.Options),
                        overallConf, voteReport.CanAutoApprove ? "ready_for_approval" : "needs_selector");

                    var materialized = ExtractionPipeline.MaterializeElements(project.Id, floor, merged);
                    ctx.Repo.ReplaceFloorElementsFromDraft(project.Id, floor.Id, materialized);

                    var bundleOrch = new VerificationBundle(
                        merged, merged, [], issues, overallConf, issues.Any(i => i.Severity == "error"));

                    ctx.Progress.Complete(floor.Id,
                        $"5-agent team complete ({merged.Walls.Count} walls, {merged.Columns.Count} cols, {merged.Openings.Count} openings, agreement={voteReport.AgreementRate:P0}, selectors={voteReport.SelectorItems.Count}, cacheHit={voteReport.CacheHit}).",
                        (bundleOrch.HasBlockingErrors || voteReport.SelectorItems.Count > 0) ? "warnings" : "ready");
                    var orchElements = ctx.Repo.ListElementsForFloor(floor.Id);
                    return Results.Ok(new
                    {
                        verification = bundleOrch,
                        elements = orchElements,
                        fromCache = voteReport.CacheHit,
                        orchestrator = voteReport,
                        voteReportPath = voteReport.ReportPath
                    });
                }

                ctx.Progress.Advance(floor.Id, "Running 3-Pass AI Extraction & Verification (single-client mode)...", 45);
                var bundle = await ctx.Pipeline.RunThreePassVerificationAsync(plan, fileBytes, floor, project, ct);
                ctx.Progress.Complete(floor.Id, $"3-pass verification complete ({bundle.Extraction.Walls.Count} walls, {bundle.Extraction.Columns.Count} columns, {bundle.Extraction.Openings.Count} openings).", bundle.HasBlockingErrors ? "warnings" : "ready");
                var elements = ctx.Repo.ListElementsForFloor(floor.Id);
                return Results.Ok(new { verification = bundle, elements });
            }
            catch (Exception ex)
            {
                ctx.Progress.Complete(floor.Id, $"Extraction failed: {ex.Message}", "failed-with-reason");
                return Results.Json(new { error = ex.Message }, statusCode: 502);
            }
        });

        api.MapGet("/floors/{floorId}/extractions", (string floorId, BeamforgeAppContext ctx) =>
        {
            var plans = ctx.Repo.ListPlanFilesForFloor(floorId);
            if (plans.Count == 0) return Results.Ok(new { plan = (PlanFileRecord?)null, extractions = Array.Empty<ExtractionRecord>() });
            var latestPlan = plans[0];
            var exts = ctx.Repo.ListExtractions(latestPlan.Id);
            return Results.Ok(new { plan = latestPlan, extractions = exts });
        });

        // --- Elements & Overlay Edits (by Beamforge ID) ---
        api.MapGet("/floors/{floorId}/elements", (string floorId, BeamforgeAppContext ctx) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound();
            var proj = ctx.Repo.GetProject(floor.ProjectId)!;
            var items = ctx.Repo.ListElementsForFloor(floorId).Select(el => new
            {
                element = el,
                resolvedParameters = ctx.Parameters.ResolveForElement(ctx.Repo, proj, floor, el)
            });
            return Results.Ok(items);
        });

        api.MapPost("/floors/{floorId}/elements/replace", async (string floorId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            if (!HasValidBridgeToken(req, ctx.Env))
                return Results.Unauthorized();
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found." });

            var node = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var arr = node?["elements"] as JsonArray;
            if (arr is null)
                return Results.BadRequest(new { error = "Expected { elements: [...] } payload." });

            var records = new List<ElementRecord>();
            foreach (var item in arr)
            {
                if (item is not JsonObject obj) continue;
                var id = obj["id"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(id)) continue;
                var geomNode = obj["geometry"];
                var paramNode = obj["parameters"];
                records.Add(new ElementRecord
                {
                    Id = id,
                    ProjectId = floor.ProjectId,
                    FloorId = floor.Id,
                    BfCode = obj["bfCode"]?.GetValue<string>() ?? "",
                    Category = (obj["category"]?.GetValue<string>() ?? "").ToLowerInvariant(),
                    FamilyName = obj["familyName"]?.GetValue<string>() ?? "",
                    TypeName = obj["typeName"]?.GetValue<string>() ?? "",
                    GeometryJson = geomNode is null ? "{}" : geomNode.ToJsonString(JsonDefaults.Options),
                    ParametersJson = paramNode is null ? "{}" : paramNode.ToJsonString(JsonDefaults.Options),
                    Status = obj["status"]?.GetValue<string>() ?? "draft"
                });
            }
            ctx.Repo.ReplaceFloorElementsFromDraft(floor.ProjectId, floor.Id, records);
            return Results.Ok(new { floorId = floor.Id, count = records.Count });
        });

        api.MapPost("/floors/{floorId}/elements", async (string floorId, HttpRequest req, BeamforgeAppContext ctx) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound();

            var el = await JsonSerializer.DeserializeAsync<ElementRecord>(req.Body, JsonDefaults.Options)
                ?? throw new BadHttpRequestException("Invalid element payload.");
            if (string.IsNullOrWhiteSpace(el.Id))
                el.Id = $"EL-{Guid.NewGuid():N}"[..10].ToUpperInvariant();
            el.ProjectId = floor.ProjectId;
            el.FloorId = floor.Id;
            el.Status = "planned";
            var saved = ctx.Repo.UpsertElement(el);
            return Results.Created($"/api/elements/{saved.Id}", saved);
        });

        api.MapPut("/elements/{bfId}", async (string bfId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var existing = ctx.Repo.GetElement(bfId);
            if (existing is null) return Results.NotFound(new { error = $"Element '{bfId}' not found." });

            var patch = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject ?? new JsonObject();
            if (patch["bfCode"] is not null) existing.BfCode = patch["bfCode"]!.GetValue<string>();
            if (patch["familyName"] is not null) existing.FamilyName = patch["familyName"]!.GetValue<string>();
            if (patch["typeName"] is not null) existing.TypeName = patch["typeName"]!.GetValue<string>();
            if (patch["geometry"] is JsonObject geomObj)
            {
                var curGeom = ParameterResolver.ParseObject(existing.GeometryJson);
                ParameterResolver.MergeInto(curGeom, geomObj);
                existing.GeometryJson = curGeom.ToJsonString(JsonDefaults.Options);
            }
            if (patch["parameters"] is JsonObject parmObj)
            {
                var curParms = ParameterResolver.ParseObject(existing.ParametersJson);
                ParameterResolver.MergeInto(curParms, parmObj);
                existing.ParametersJson = curParms.ToJsonString(JsonDefaults.Options);
            }
            if (patch["status"] is not null)
            {
                existing.Status = patch["status"]!.GetValue<string>();
            }
            else if (existing.Status == "built")
            {
                existing.Status = "modified";
            }

            var updated = ctx.Repo.UpsertElement(existing);
            BridgeBuildResponse? bridgeResp = null;

            var pushToRevit = patch["applyToRevit"]?.GetValue<bool>() ?? false;
            if (pushToRevit && !string.IsNullOrWhiteSpace(updated.RevitUniqueId) && updated.FloorId is not null)
            {
                var flr = ctx.Repo.GetFloor(updated.FloorId)!;
                var job = BuildJobFromElements("update_elements", flr, [updated], null);
                bridgeResp = await ctx.Bridge.SendJobAsync(job, ct);
                if (bridgeResp.Ok)
                {
                    ctx.Repo.MarkElementBuilt(updated.Id, updated.RevitUniqueId, updated.RevitElementId, "built");
                    updated = ctx.Repo.GetElement(updated.Id)!;
                }
            }

            return Results.Ok(new { element = updated, bridgeResult = bridgeResp });
        });

        api.MapDelete("/elements/{bfId}", async (string bfId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var existing = ctx.Repo.GetElement(bfId);
            if (existing is null) return Results.NotFound();

            var applyToRevit = req.Query["applyToRevit"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase);
            BridgeBuildResponse? bridgeResp = null;
            if (applyToRevit && !string.IsNullOrWhiteSpace(existing.RevitUniqueId) && existing.FloorId is not null)
            {
                var flr = ctx.Repo.GetFloor(existing.FloorId)!;
                var job = BuildJobFromElements("delete_elements", flr, [existing], null);
                bridgeResp = await ctx.Bridge.SendJobAsync(job, ct);
                if (!bridgeResp.Ok)
                {
                    return Results.StatusCode(StatusCodes.Status502BadGateway);
                }
            }

            ctx.Repo.DeleteElement(bfId);
            return Results.Ok(new { deleted = bfId, bridgeResult = bridgeResp });
        });

        // --- Explicit Approval Gate ---
        api.MapPost("/floors/{floorId}/approve", (string floorId, BeamforgeAppContext ctx) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound();

            var elements = ctx.Repo.ListElementsForFloor(floorId);
            if (elements.Count == 0)
                return Results.BadRequest(new { error = "Cannot approve an empty floor with no extracted or placed elements." });

            var approvedCount = ctx.Repo.ApproveFloorElements(floorId);
            var floorPlans = ctx.Repo.ListPlanFilesForFloor(floorId);
            foreach (var p in floorPlans)
            {
                ctx.Repo.UpdateExtractionStatus(p.Id, "approved");
            }

            bool contextCached = false;
            var latestPlan = floorPlans.FirstOrDefault();
            if (latestPlan is not null && !string.IsNullOrWhiteSpace(latestPlan.BlobSha256))
            {
                ScaleInfo? scale = null;
                var pass1 = ctx.Repo.ListExtractions(latestPlan.Id).FirstOrDefault(x => x.PassNumber == 1);
                if (pass1 is not null && !string.IsNullOrWhiteSpace(pass1.ResultJson))
                {
                    try
                    {
                        scale = JsonSerializer.Deserialize<FloorExtraction>(pass1.ResultJson, JsonDefaults.Options)?.Scale;
                    }
                    catch { }
                }

                var updatedElements = ctx.Repo.ListElementsForFloor(floorId);
                contextCached = ctx.Pipeline.ContextCache.SaveFromElements(
                    latestPlan.BlobSha256,
                    floor.Name,
                    floor.FloorHeightFt,
                    updatedElements,
                    scale,
                    approved: true) is not null;
            }

            int trainingPairsExported = 0;
            try
            {
                var approvedEls = ctx.Repo.ListElementsForFloor(floorId);
                trainingPairsExported = LearningLoopExporter.ExportApprovedFloor(
                    ctx.Env.DataDir, floorId, floor.Name, approvedEls, latestPlan?.BlobSha256);
            }
            catch { /* non-blocking learning loop export */ }

            return Results.Ok(new { floorId, approvedCount, totalElements = elements.Count, contextCached, trainingPairsExported });
        });

        // --- Build Approved Floor (Generates .dyn + sends bridge job) ---
        api.MapPost("/floors/{floorId}/build", async (string floorId, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound();
            var project = ctx.Repo.GetProject(floor.ProjectId)!;
            var elements = ctx.Repo.ListElementsForFloor(floorId);

            if (elements.Count == 0)
                return Results.BadRequest(new { error = "Floor has no elements to build." });

            // Hard non-negotiable gate: no approval, no build!
            var unapproved = elements.Where(e => e.Status is "planned" or "error").ToList();
            if (unapproved.Count > 0)
            {
                return Results.Conflict(new
                {
                    error = $"Approval required before building: {unapproved.Count} element(s) have not been approved on the overlay.",
                    unapprovedIds = unapproved.Select(u => u.Id).ToList()
                });
            }

            ctx.Progress.Start(floorId, "build", "Checking explicit approval gate...", 10);
            var job = BuildJobFromElements("build_floor", floor, elements, project.TemplateName, ctx, project);
            if (ctx.Repo.ListPlanFilesForFloor(floorId).FirstOrDefault() is { } activePlan &&
                AutoCadPlanParser.IsAutoCadExtension(activePlan.OriginalName))
            {
                var cadFull = ctx.Blobs.ResolveFullPath(activePlan.BlobPath);
                if (File.Exists(cadFull))
                {
                    double ox = 0.0, oy = 0.0;
                    var originJson = ctx.Repo.GetSettingJson($"cadOrigin.{activePlan.Id}");
                    if (!string.IsNullOrWhiteSpace(originJson))
                    {
                        try
                        {
                            var originObj = JsonNode.Parse(originJson) as JsonObject;
                            ox = originObj?["x"]?.GetValue<double>() ?? 0.0;
                            oy = originObj?["y"]?.GetValue<double>() ?? 0.0;
                        }
                        catch { }
                    }
                    job.CadUnderlay = new CadUnderlayInfo { FilePath = cadFull, OffsetXFt = ox, OffsetYFt = oy };
                }
            }
            ctx.Progress.Advance(floorId, "Generating floor Dynamo .dyn workspace...", 30);
            var dynJson = DynamoGraphGenerator.GenerateFloorGraphJson(job);
            var dynBlob = ctx.Blobs.PutBytes(System.Text.Encoding.UTF8.GetBytes(dynJson), ".dyn");
            job.DynPath = dynBlob.FullPath;

            var run = ctx.Repo.CreateBuildRun(project.Id, floor.Id, dynBlob.RelativePath);
            ctx.Progress.Advance(floorId, "Building in Revit 2024 (Columns → Walls → Doors & Windows)...", 60);
            var bridgeResp = await ctx.Bridge.SendJobAsync(job, ct);

            foreach (var outcome in bridgeResp.Outcomes)
            {
                if (!string.IsNullOrWhiteSpace(outcome.RevitUniqueId))
                {
                    ctx.Repo.MarkElementBuilt(outcome.BfId, outcome.RevitUniqueId, outcome.RevitElementId, outcome.Status);
                }
            }

            foreach (var err in bridgeResp.Errors)
            {
                ctx.Repo.AddBuildError(run.Id, err.BfId, "error", err.Message, JsonSerializer.Serialize(err, JsonDefaults.Options));
                if (!string.IsNullOrWhiteSpace(err.BfId))
                {
                    ctx.Repo.MarkElementBuilt(err.BfId, null, null, "error");
                }
            }

            var status = bridgeResp.Ok ? "succeeded" : "failed";
            ctx.Repo.CompleteBuildRun(run.Id, status, JsonSerializer.Serialize(bridgeResp, JsonDefaults.Options));
            ctx.Progress.Complete(
                floorId,
                bridgeResp.Ok
                    ? $"Built {bridgeResp.Outcomes.Count} elements in Revit 2024 successfully."
                    : $"Build returned {bridgeResp.Errors.Count} error(s) — check Build Runs.",
                bridgeResp.Ok ? "ready" : "error");

            return Results.Ok(new
            {
                buildRun = ctx.Repo.GetBuildRun(run.Id),
                dynBlobPath = dynBlob.RelativePath,
                dynFullPath = dynBlob.FullPath,
                bridgeResponse = bridgeResp
            });
        });

        api.MapGet("/floors/{floorId}/dyn", (string floorId, BeamforgeAppContext ctx) =>
        {
            var runs = ctx.Repo.ListBuildRuns(floorId);
            var latestWithDyn = runs.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.DynBlobPath));
            if (latestWithDyn?.DynBlobPath is null)
            {
                var floor = ctx.Repo.GetFloor(floorId);
                if (floor is null) return Results.NotFound();
                var elements = ctx.Repo.ListElementsForFloor(floorId);
                if (elements.Any(e => e.Status is "planned"))
                    return Results.Conflict(new { error = "Floor coordinates must be approved before generating .dyn." });

                var proj = ctx.Repo.GetProject(floor.ProjectId)!;
                var job = BuildJobFromElements("build_floor", floor, elements, proj.TemplateName, ctx, proj);
                var dynText = DynamoGraphGenerator.GenerateFloorGraphJson(job);
                return Results.Content(dynText, "application/json");
            }

            var full = ctx.Blobs.ResolveFullPath(latestWithDyn.DynBlobPath);
            if (!File.Exists(full)) return Results.NotFound();
            return Results.File(full, "application/json", $"{SanitizeFileName(floorId)}.dyn");
        });

        api.MapGet("/floors/{floorId}/builds", (string floorId, BeamforgeAppContext ctx) =>
        {
            var runs = ctx.Repo.ListBuildRuns(floorId);
            return Results.Ok(runs.Select(r => new
            {
                buildRun = r,
                errors = ctx.Repo.ListBuildErrors(r.Id)
            }));
        });

        // --- AI Repair Loop (feeds generated .dyn + build errors back to Gemini) ---
        api.MapPost("/floors/{floorId}/repair-ai", async (string floorId, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var runs = ctx.Repo.ListBuildRuns(floorId);
            var latest = runs.FirstOrDefault();
            if (latest is null || string.IsNullOrWhiteSpace(latest.DynBlobPath))
                return Results.BadRequest(new { error = "No build run with .dyn found for this floor." });

            var errors = ctx.Repo.ListBuildErrors(latest.Id);
            var dynText = await File.ReadAllTextAsync(ctx.Blobs.ResolveFullPath(latest.DynBlobPath), ct);
            var proposalJson = await ctx.Gemini.ProposeRepairAsync(
                dynText,
                JsonSerializer.Serialize(errors, JsonDefaults.Options),
                ct);

            return Results.Ok(new
            {
                buildRunId = latest.Id,
                proposal = JsonNode.Parse(proposalJson),
                requiresHumanApproval = true
            });
        });

        // --- Sync Elements (detect deleted in Revit without silently recreating) ---
        api.MapPost("/floors/{floorId}/sync", async (string floorId, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound();
            var elements = ctx.Repo.ListElementsForFloor(floorId);
            var built = elements.Where(e => !string.IsNullOrWhiteSpace(e.RevitUniqueId)).ToList();

            var sync = await ctx.Bridge.SyncFloorAsync(floorId, built.Select(b => b.RevitUniqueId!), ct);
            if (!sync.Ok)
                return Results.StatusCode(StatusCodes.Status502BadGateway);

            var missingSet = sync.MissingUniqueIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var deletedElements = new List<ElementRecord>();
            foreach (var el in built)
            {
                if (el.RevitUniqueId is not null && missingSet.Contains(el.RevitUniqueId))
                {
                    ctx.Repo.MarkElementBuilt(el.Id, el.RevitUniqueId, el.RevitElementId, "deleted_in_revit");
                    deletedElements.Add(ctx.Repo.GetElement(el.Id)!);
                }
            }

            return Results.Ok(new
            {
                checkedCount = built.Count,
                deletedInRevitCount = deletedElements.Count,
                deletedElements
            });
        });

        // --- Live AI Progress Bar ---
        api.MapGet("/floors/{floorId}/progress", (string floorId, BeamforgeAppContext ctx) =>
            Results.Ok(ctx.Progress.Get(floorId)));

        // --- Pre-Build AI Think & Verify (Columns -> Walls -> Doors/Windows -> Revit Library Link) ---
        api.MapPost("/floors/{floorId}/verify-before-build", async (string floorId, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found." });
            var elements = ctx.Repo.ListElementsForFloor(floorId);
            if (elements.Count == 0)
                return Results.BadRequest(new { error = "No elements extracted for this floor yet." });

            ctx.Progress.Start(floorId, "verify", "Checking linked Revit family library (revit libs us)...", 12);
            var libStatus = ctx.Families.GetLibraryLinkSummary();
            var familyCache = ctx.Families.CheckCache();
            var missingCore = familyCache
                .Where(f => !f.HashValid && f.Code is "COL" or "D1" or "D2" or "D3" or "W1" or "W2" or "W3")
                .Select(f => f.Code).ToList();

            ctx.Progress.Advance(floorId, "Verifying columns & walls first (square E×E columns, solid walls, E÷2 interior)...", 34);
            var walls = elements.Where(e => e.Category == "wall").ToList();
            var cols = elements.Where(e => e.Category == "column").ToList();
            var doors = elements.Where(e => e.Category == "door").ToList();
            var wins = elements.Where(e => e.Category == "window").ToList();
            var rawOpenings = elements.Where(e => e.Category == "opening").ToList();
            var wallIds = walls.Select(w => w.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var extWallWidths = new List<double>();
            var intWallWidths = new List<double>();
            var extWallIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in walls)
            {
                var g = ParameterResolver.ParseObject(w.GeometryJson);
                var p = ParameterResolver.ParseObject(w.ParametersJson);
                var isExt = string.Equals(g["kind"]?.GetValue<string>(), "external", StringComparison.OrdinalIgnoreCase);
                var thk = p["thicknessIn"]?.GetValue<double>() ?? 0;
                if (isExt) { extWallWidths.Add(thk); extWallIds.Add(w.Id); }
                else intWallWidths.Add(thk);
            }

            var nonSquareCols = cols.Count(c =>
            {
                var p = ParameterResolver.ParseObject(c.ParametersJson);
                var cw = p["widthIn"]?.GetValue<double>() ?? 0;
                var cd = p["depthIn"]?.GetValue<double>() ?? 0;
                if (Math.Abs(cw - cd) <= 0.25) return false;
                var ev = p["evidence"]?.GetValue<string>() ?? "";
                // Intentional architectural structural piers / shear piers from the drawing are valid rectangular columns.
                return !ev.Contains("pier", StringComparison.OrdinalIgnoreCase);
            });

            ctx.Progress.Advance(floorId, "Verifying doors & exterior-only windows hosted on solid walls...", 58);
            var unhostedOpenings = new List<string>();
            var interiorWindows = new List<string>();
            foreach (var op in doors.Concat(wins))
            {
                var g = ParameterResolver.ParseObject(op.GeometryJson);
                var hostId = g["hostWallBfId"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(hostId) || !wallIds.Contains(hostId))
                    unhostedOpenings.Add(op.Id);
                else if (op.Category == "window" && extWallIds.Count > 0 && !extWallIds.Contains(hostId))
                    interiorWindows.Add(op.Id);
            }

            var deterministicWarnings = new List<string>();
            if (missingCore.Count > 0) deterministicWarnings.Add($"Missing core library families in cache: {string.Join(", ", missingCore)}");
            if (nonSquareCols > 0) deterministicWarnings.Add($"{nonSquareCols} column(s) are not square.");
            if (unhostedOpenings.Count > 0) deterministicWarnings.Add($"{unhostedOpenings.Count} opening(s) have missing host walls: {string.Join(", ", unhostedOpenings.Take(6))}");
            if (interiorWindows.Count > 0) deterministicWarnings.Add($"{interiorWindows.Count} window(s) are hosted on interior walls: {string.Join(", ", interiorWindows.Take(6))}");
            if (rawOpenings.Count > 0) deterministicWarnings.Add($"{rawOpenings.Count} generic raw opening(s) remain (should be doors/windows only).");

            var summaryPayload = new
            {
                floorName = floor.Name,
                levelElevationFt = floor.LevelElevationFt,
                floorHeightFt = floor.FloorHeightFt,
                counts = new { walls = walls.Count, columns = cols.Count, doors = doors.Count, windows = wins.Count, genericOpenings = rawOpenings.Count },
                exteriorWallWidthsIn = extWallWidths.Distinct().OrderBy(x => x).ToList(),
                interiorWallWidthsIn = intWallWidths.Distinct().OrderBy(x => x).ToList(),
                nonSquareColumns = nonSquareCols,
                unhostedOpenings,
                interiorWindows,
                missingCoreFamilies = missingCore,
                deterministicWarnings
            };

            ctx.Progress.Advance(floorId, "AI is thinking & verifying build sequence (Columns → Walls → Doors & Windows)...", 78);
            string aiRawJson;
            try
            {
                aiRawJson = await ctx.Gemini.ThinkAndVerifyBeforeBuildAsync(JsonSerializer.Serialize(summaryPayload, JsonDefaults.Options), ct);
            }
            catch (Exception ex)
            {
                aiRawJson = JsonSerializer.Serialize(new
                {
                    approvedForBuild = deterministicWarnings.Count == 0,
                    confidence = deterministicWarnings.Count == 0 ? 0.9 : 0.65,
                    thinkingSteps = new[] { $"AI reasoning call skipped ({ex.Message}); deterministic checks completed." },
                    warnings = deterministicWarnings,
                    recommendations = Array.Empty<string>()
                }, JsonDefaults.Options);
            }

            JsonNode? aiNode = null;
            try { aiNode = JsonNode.Parse(aiRawJson); } catch { aiNode = JsonValue.Create(aiRawJson); }

            var hasWarnings = deterministicWarnings.Count > 0 || (aiNode is JsonObject ao && ao["approvedForBuild"]?.GetValue<bool>() == false);
            var verdict = hasWarnings ? "warnings" : "ready";
            var finalMsg = hasWarnings
                ? $"Verification finished with {deterministicWarnings.Count} warning(s) — review before building in Revit 2024."
                : $"Verified OK: {cols.Count} square columns, {walls.Count} solid walls, {doors.Count} doors, {wins.Count} exterior windows ready to build.";
            ctx.Progress.Complete(floorId, finalMsg, verdict);

            return Results.Ok(new
            {
                verdict,
                summary = summaryPayload,
                library = libStatus,
                aiReview = aiNode,
                warnings = deterministicWarnings
            });
        });

        // --- Floor Calibration ---
        // GET is intentionally read-only and token-exempt on 127.0.0.1 (matches /api/health, /elements, /builds):
        // exposes zero secrets and performs no mutation, allowing the localhost read-only dashboard to display status.
        // All state-changing endpoints (PUT /calibration, POST /runs/*/cancel, POST /runs/*/resume) require X-Beamforge-Token.
        api.MapGet("/floors/{floorId}/calibration", (string floorId, BeamforgeAppContext ctx) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found." });
            var cal = ctx.Repo.GetFloorCalibration(floorId);
            return cal is null
                ? Results.Ok(new { calibrated = false, calibration = (object?)null, error = "Calibration required: originPx / pixelsPerFoot not set for this floor." })
                : Results.Ok(new { calibrated = true, calibration = cal, error = (string?)null });
        });

        api.MapPut("/floors/{floorId}/calibration", async (string floorId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            if (!HasValidBridgeToken(req, ctx.Env))
                return Results.Unauthorized();
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found." });
            var body = await JsonSerializer.DeserializeAsync<FloorCalibrationRecord>(req.Body, JsonDefaults.Options, ct);
            if (body is null || body.PixelsPerFoot <= 0 || body.ImageWPx <= 0 || body.ImageHPx <= 0)
                return Results.BadRequest(new { error = "pixelsPerFoot, imageWPx, and imageHPx must be positive." });
            body.FloorId = floorId;
            ctx.Repo.SaveFloorCalibration(body);
            return Results.Ok(new { calibrated = true, calibration = ctx.Repo.GetFloorCalibration(floorId) });
        });

        // --- Gemini Model Verification & Extraction Run Lifecycle (token-protected mutations) ---
        api.MapGet("/gemini/verify-model", async (BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var result = await ctx.Gemini.VerifyModelAsync(ct);
            return Results.Ok(result);
        });

        // Read-only provider matrix (real health from live usage/probe — never static 'configured', never returns API keys)
        api.MapGet("/ai/providers", (BeamforgeAppContext ctx) =>
        {
            string[] names = ["gemini", "zai", "groq", "openrouter", "cloudflare", "sambanova", "ollama", "muse"];
            var list = names.Select(n =>
            {
                var caps = ProviderCapabilityRegistry.Get(n, ctx.Env);
                var entry = ctx.Orchestrator.Usage.GetEntry(n);
                var used = entry?.Requests ?? 0;
                var configured = AiProviderFactory.IsProviderConfigured(n, ctx.Env);
                var blocked = ProviderCapabilityRegistry.IsBlockedByFreeOnlyRule(n, out _);
                var lastStatus = entry?.LastStatus ?? "unknown";
                string healthStatus;
                if (blocked || lastStatus == "disabled") healthStatus = "DISABLED";
                else if (!configured) healthStatus = "OFFLINE";
                else if (lastStatus == "ok") healthStatus = "PASS";
                else if (lastStatus is "429" or "timeout") healthStatus = "DEGRADED";
                else if (lastStatus == "error") healthStatus = "ERROR";
                else if (entry is not null && entry.Successes > 0 && entry.Errors == 0) healthStatus = "PASS";
                else if (entry is not null && entry.RateLimited429 > 0 && entry.Successes == 0) healthStatus = "DEGRADED";
                else healthStatus = "READY";
                return new
                {
                    name = n,
                    role = caps.Role,
                    configured,
                    healthStatus,
                    lastStatus,
                    lastCheckedUtc = entry?.LastCheckedUtc ?? "",
                    lastLatencyMs = entry?.LastLatencyMs ?? 0,
                    lastError = entry?.LastError ?? "",
                    dormant = n == "muse" && ctx.Env.AiProvider != "muse",
                    vision = caps.Vision,
                    strictJsonSchema = caps.StrictJsonSchema,
                    maxConcurrent = caps.MaxConcurrent,
                    dailyBudget = caps.ApproxDailyRequests == int.MaxValue ? -1 : caps.ApproxDailyRequests,
                    usedToday = used,
                    remainingToday = caps.ApproxDailyRequests == int.MaxValue ? -1 : Math.Max(0, caps.ApproxDailyRequests - used),
                    privacyLabel = caps.PrivacyLabel,
                    freeTierVerified = caps.FreeTierVerified,
                    model = n switch
                    {
                        "gemini" => ctx.Env.GeminiModel,
                        "zai" => ctx.Env.ZaiModel,
                        "groq" => ctx.Env.GroqModel,
                        "openrouter" => ctx.Env.OpenRouterModel,
                        "cloudflare" => ctx.Env.CloudflareModel,
                        "sambanova" => ctx.Env.SambaNovaModel,
                        "ollama" => ctx.Env.OllamaModel,
                        "muse" => ctx.Env.MuseModel,
                        _ => ""
                    }
                };
            }).ToList();
            return Results.Ok(new
            {
                activeProvider = ctx.Env.AiProvider,
                secondOpinion = ctx.Env.AiSecondOpinion,
                orchestratorMode = ctx.Env.AiOrchestratorMode,
                voteProviders = ctx.Env.AiVoteProviders,
                substituteChain = ctx.Env.AiSubstituteChain,
                fallbackChain = ctx.Env.AiFallbackChain,
                layaOnlyOnTie = ctx.Env.LayaOnlyOnTie,
                layaBaseUrl = ctx.Env.LayaBaseUrl,
                layaThreshold = ctx.Env.LayaProbabilityThreshold,
                blockedProviders = ProviderCapabilityRegistry.BlockedProviders.Keys.ToList(),
                providers = list
            });
        });

        // Live single-shot probe (zero retry loop) updating real provider health in ProviderUsageTracker.
        // Resolves OpenRouter 'auto-free-vision-structured' via OpenRouterCataloguePicker identically to live orchestrator.
        api.MapPost("/ai/providers/probe", async (BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            string[] names = ["gemini", "zai", "groq", "openrouter", "cloudflare", "sambanova"];
            var results = new List<object>();
            foreach (var n in names)
            {
                if (!AiProviderFactory.IsProviderConfigured(n, ctx.Env))
                {
                    results.Add(new { name = n, ok = false, status = "OFFLINE", resolvedModel = "", voteType = "none", latencyMs = 0, message = "Not configured" });
                    continue;
                }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    string resolvedModel = n switch
                    {
                        "gemini" => ctx.Env.GeminiModel,
                        "zai" => ctx.Env.ZaiModel,
                        "groq" => ctx.Env.GroqModel,
                        "openrouter" => await ctx.Orchestrator.ResolveOpenRouterModelAsync(ct),
                        "cloudflare" => ctx.Env.CloudflareModel,
                        "sambanova" => ctx.Env.SambaNovaModel,
                        _ => ""
                    };
                    var probeHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                    IGeminiClient prov = n == "openrouter"
                        ? new OpenAiCompatibleFreeProvider(
                            ctx.Env, "openrouter", ctx.Env.OpenRouterApiBaseUrl, resolvedModel, ctx.Env.OpenRouterApiKey,
                            "OPENROUTER_API_KEY", "OPENROUTER_MODEL", requiresApiKey: true, supportsStrictJsonSchema: true, httpClient: probeHttp)
                        : AiProviderFactory.CreateByName(n, ctx.Env, probeHttp);
                    var voteType = OpenAiCompatibleFreeProvider.IsTextOnlyModel(n, resolvedModel) ? "text-features" : "vision";
                    var chk = await prov.VerifyModelAsync(ct);
                    sw.Stop();
                    bool is429 = chk.StatusCode == 429;
                    bool is402 = chk.StatusCode == 402 || (chk.Message ?? "").Contains("PAYMENT_METHOD_REQUIRED", StringComparison.OrdinalIgnoreCase);
                    bool isDisabled = is402 || (chk.StatusCode is 401 or 404 && (chk.Message ?? "").Contains("ZDR", StringComparison.OrdinalIgnoreCase));
                    // If OpenRouter's picked model returns 503/404/429, cool it down and try up to 3 distinct free vision models
                    if (n == "openrouter" && !chk.Ok && chk.StatusCode is 503 or 404 or 429)
                    {
                        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { resolvedModel };
                        ctx.Orchestrator.MarkOpenRouterModelFailed(resolvedModel);
                        for (int attempt = 0; attempt < 3; attempt++)
                        {
                            var altModel = await ctx.Orchestrator.ResolveOpenRouterModelAsync(ct);
                            if (string.IsNullOrWhiteSpace(altModel) || !tried.Add(altModel)) break;
                            using var altHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                            var altProv = new OpenAiCompatibleFreeProvider(
                                ctx.Env, "openrouter", ctx.Env.OpenRouterApiBaseUrl, altModel, ctx.Env.OpenRouterApiKey,
                                "OPENROUTER_API_KEY", "OPENROUTER_MODEL", requiresApiKey: true, supportsStrictJsonSchema: true, httpClient: altHttp);
                            var altChk = await altProv.VerifyModelAsync(ct);
                            resolvedModel = altModel;
                            chk = altChk;
                            if (altChk.Ok)
                            {
                                is429 = false;
                                isDisabled = false;
                                break;
                            }
                            if (altChk.StatusCode is 503 or 404 or 429)
                                ctx.Orchestrator.MarkOpenRouterModelFailed(altModel);
                            else
                                break;
                        }
                    }
                    ctx.Orchestrator.Usage.Record(n, chk.Ok, sw.ElapsedMilliseconds, is429, false, false, chk.Message, isDisabled);
                    results.Add(new { name = n, ok = chk.Ok, status = chk.Ok ? "PASS" : (isDisabled ? "DISABLED" : (is429 ? "DEGRADED" : "ERROR")), statusCode = chk.StatusCode, resolvedModel, voteType, latencyMs = sw.ElapsedMilliseconds, message = chk.Message });
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    bool isTimeout = ex.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("canceled", StringComparison.OrdinalIgnoreCase);
                    ctx.Orchestrator.Usage.Record(n, false, sw.ElapsedMilliseconds, false, false, isTimeout, ex.Message);
                    results.Add(new { name = n, ok = false, status = isTimeout ? "DEGRADED" : "ERROR", resolvedModel = "", voteType = "unknown", latencyMs = sw.ElapsedMilliseconds, message = HttpGeminiClient.Truncate(ex.Message, 140) });
                }
            }
            return Results.Ok(new { checkedUtc = DateTimeOffset.UtcNow.ToString("O"), results });
        });

        // Read-only daily free-tier usage/budget summary (no secrets, accurate UTC reset)
        api.MapGet("/ai/usage", (BeamforgeAppContext ctx) =>
        {
            var snap = ctx.Orchestrator.Usage.SnapshotToday().Select(e =>
            {
                var budget = ctx.Env.GetDailyBudget(e.Provider);
                var avgMs = e.Requests > 0 ? Math.Round(e.TotalLatencyMs / (double)e.Requests, 1) : 0.0;
                return new
                {
                    e.Provider,
                    e.DateUtc,
                    e.Requests,
                    e.Successes,
                    e.RateLimited429,
                    e.SchemaVoids,
                    e.Errors,
                    e.TotalLatencyMs,
                    avgLatencyMs = avgMs,
                    dailyBudget = budget == int.MaxValue ? -1 : budget,
                    remainingToday = budget == int.MaxValue ? -1 : Math.Max(0, budget - e.Requests)
                };
            }).ToList();
            return Results.Ok(new { dateUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd"), usage = snap });
        });

        // Read-only list of saved per-run vote report JSON files
        api.MapGet("/ai/vote-reports", (BeamforgeAppContext ctx) =>
        {
            var files = AiOrchestratorTeam.ListLatestVoteReports(ctx.Env.DataDir, 20);
            return Results.Ok(new { count = files.Count, reports = files });
        });

        // Dry-run orchestrator roster & privacy inspection (zero API calls spent)
        api.MapPost("/ai/orchestrate/plan", (BeamforgeAppContext ctx) =>
            Results.Ok(ctx.Orchestrator.BuildPlanSummary()));

        // Project-agnostic reusable grid & level guideline templates (rules ONLY — no project coordinates)
        api.MapGet("/guidelines/template", (BeamforgeAppContext ctx) =>
        {
            var gDir = Path.Combine(ctx.Env.RootDirectory, "docs", "guidelines");
            var gridsPath = Path.Combine(gDir, "grids-guideline-template.csv");
            var levelsPath = Path.Combine(gDir, "levels-guideline-template.csv");
            var rulesPath = Path.Combine(gDir, "grid-and-level-rules.md");
            return Results.Ok(new
            {
                rulesOnly = true,
                gridsTemplateCsv = File.Exists(gridsPath) ? File.ReadAllText(gridsPath) : "",
                levelsTemplateCsv = File.Exists(levelsPath) ? File.ReadAllText(levelsPath) : "",
                rulesMarkdown = File.Exists(rulesPath) ? File.ReadAllText(rulesPath) : ""
            });
        });

        // Export project grids & level elevations spreadsheet (CSV) + reusable guidelines markdown
        api.MapGet("/projects/{projectId}/grids-levels/export", (string projectId, BeamforgeAppContext ctx) =>
        {
            var project = ctx.Repo.GetProject(projectId);
            if (project is null) return Results.NotFound(new { error = "Project not found." });
            var floors = ctx.Repo.ListFloors(projectId).OrderBy(f => f.LevelElevationFt).ThenBy(f => f.SortOrder).ToList();
            var grids = new List<GridLine>();
            var firstFloor = floors.FirstOrDefault();
            if (firstFloor is not null)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var el in ctx.Repo.ListElementsForFloor(firstFloor.Id).Where(e => e.Category == "column"))
                {
                    if (JsonNode.Parse(string.IsNullOrWhiteSpace(el.GeometryJson) ? "{}" : el.GeometryJson) is JsonObject geo &&
                        geo["centerFt"] is JsonObject co)
                    {
                        var gx = Math.Round(co["x"]?.GetValue<double>() ?? 0.0, 2);
                        var gy = Math.Round(co["y"]?.GetValue<double>() ?? 0.0, 2);
                        if (seen.Add($"X:{gx:0.0}"))
                            grids.Add(new GridLine($"GRD-X-{grids.Count + 1}", $"X{grids.Count(g => g.Axis == "X") + 1}", "X", gx, 1.0, "Column-hosting axis"));
                        if (seen.Add($"Y:{gy:0.0}"))
                            grids.Add(new GridLine($"GRD-Y-{grids.Count + 1}", $"Y{grids.Count(g => g.Axis == "Y") + 1}", "Y", gy, 1.0, "Column-hosting axis"));
                    }
                }
            }
            var bundle = GridLevelGuidelineExporter.BuildProjectExport(project.Name, grids, floors);
            bundle = GridLevelGuidelineExporter.WriteExportFiles(bundle, ctx.Env.DataDir);
            return Results.Ok(bundle);
        });

        // Token-protected selector answer export (feeds active-learning -> approved-decisions.jsonl)
        api.MapPost("/floors/{floorId}/selector-answer", async (string floorId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            if (!HasValidBridgeToken(req, ctx.Env))
                return Results.Unauthorized();
            var node = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var elementId = node?["elementId"]?.GetValue<string>() ?? "";
            var field = node?["field"]?.GetValue<string>() ?? "";
            var chosenValue = node?["chosenValue"]?.GetValue<string>() ?? "";
            var source = node?["source"]?.GetValue<string>() ?? "manual_selector";
            if (string.IsNullOrWhiteSpace(elementId) || string.IsNullOrWhiteSpace(field) || string.IsNullOrWhiteSpace(chosenValue))
                return Results.BadRequest(new { error = "elementId, field, and chosenValue are required." });

            var options = (node?["options"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList();
            double? prob = node?["probability"]?.GetValue<double>();
            LearningLoopExporter.ExportSelectorAnswer(ctx.Env.DataDir, floorId, elementId, field, chosenValue, source, options, prob);
            var (lblId, prio) = ctx.Learning.RecordSelectorLabel(null, floorId, elementId, field, options ?? [], chosenValue, prob, source);
            return Results.Ok(new { floorId, elementId, field, chosenValue, exported = true, labelId = lblId, priorityScore = prio });
        });

        // Read-only active-learning queue inspection (Laya low-confidence + provider disagreements)
        api.MapGet("/training/active-learning-queue", (BeamforgeAppContext ctx) =>
        {
            var items = LearningLoopExporter.ReadActiveLearningQueue(ctx.Env.DataDir, 100);
            return Results.Ok(new { count = items.Count, items });
        });

        // --- Self-Learning Loop Slice 1 API (scoreboard, lessons, selector labels, replay eval, rule registry, study folder) ---
        api.MapGet("/learning/scoreboard", (BeamforgeAppContext ctx) =>
        {
            var rows = ctx.Learning.BuildProviderScoreboard(usage: ctx.Orchestrator.Usage);
            return Results.Ok(new { count = rows.Count, providers = rows });
        });

        api.MapGet("/learning/lessons", (string? signature, string? elementType, string? provider, BeamforgeAppContext ctx) =>
        {
            var lessons = ctx.Learning.RetrieveLessons(signature, elementType, provider, 50);
            return Results.Ok(new { count = lessons.Count, lessons });
        });

        api.MapGet("/learning/selector-labels", (BeamforgeAppContext ctx) =>
        {
            var labels = ctx.Learning.ListSelectorLabels(100);
            return Results.Ok(new { count = labels.Count, labels });
        });

        api.MapPost("/learning/selector-label", async (HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var elId = body?["elementId"]?.GetValue<string>() ?? "";
            var field = body?["field"]?.GetValue<string>() ?? "wallClass";
            var choice = body?["userChoice"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(elId) || string.IsNullOrWhiteSpace(choice))
                return Results.BadRequest(new { error = "elementId and userChoice are required." });
            var floorName = body?["floorName"]?.GetValue<string>() ?? "floor";
            var runId = body?["runId"]?.GetValue<string>();
            var options = (body?["options"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").Where(x => !string.IsNullOrEmpty(x)).ToList() ?? [];
            double? prob = body?["probability"] is JsonValue pv && pv.TryGetValue<double>(out var dp) ? dp : null;
            var (lblId, prio) = ctx.Learning.RecordSelectorLabel(runId, floorName, elId, field, options, choice, prob);
            return Results.Ok(new { labelId = lblId, elementId = elId, field, userChoice = choice, priorityScore = prio });
        });

        api.MapGet("/learning/registry", (BeamforgeAppContext ctx) =>
        {
            var items = ctx.Learning.ListRegistry();
            return Results.Ok(new { count = items.Count, versions = items });
        });

        api.MapPost("/learning/registry/candidate", async (HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var scope = body?["scope"]?.GetValue<string>() ?? "cv_thresholds";
            var desc = body?["description"]?.GetValue<string>() ?? "";
            var paramsJson = body?["paramsJson"]?.GetValue<string>() ?? "{}";
            var baseScore = body?["baselineScore"]?.GetValue<double>() ?? 1.0;
            var candScore = body?["candidateScore"]?.GetValue<double>() ?? 0.0;
            var id = ctx.Learning.RegisterCandidate(scope, desc, paramsJson, baseScore, candScore);
            return Results.Ok(new { versionId = id, status = "candidate" });
        });

        api.MapPost("/learning/registry/{versionId}/promote", async (string versionId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var approvedBy = body?["approvedBy"]?.GetValue<string>() ?? "user";
            var userApproved = body?["userApproved"]?.GetValue<bool>() ?? false;
            var gate = ctx.Learning.PromoteVersion(versionId, approvedBy, userApproved);
            return gate.Allowed && userApproved ? Results.Ok(gate) : Results.Conflict(gate);
        });

        api.MapPost("/learning/registry/{versionId}/rollback", (string versionId, BeamforgeAppContext ctx) =>
        {
            var ok = ctx.Learning.RollbackVersion(versionId);
            return ok ? Results.Ok(new { versionId, status = "rolled_back" }) : Results.NotFound();
        });

        api.MapPost("/learning/replay", (BeamforgeAppContext ctx) =>
        {
            var rep = ctx.Learning.RunFixtureReplayEval(ctx.Env.RootDirectory);
            return Results.Ok(rep);
        });

        api.MapGet("/learning/study-folders", (BeamforgeAppContext ctx) =>
        {
            var folders = ctx.Learning.ListStudyFolders();
            return Results.Ok(new { count = folders.Count, folders });
        });

        api.MapPost("/learning/ingest-folder", async (HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var folderPath = body?["folderPath"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                return Results.BadRequest(new { error = "Valid existing folderPath is required." });
            var res = ctx.Learning.IngestStudyFolder(folderPath);
            return Results.Ok(res);
        });

        // --- Autonomous Grid Calibration endpoint (used by Start Auto Run before /extract) ---
        api.MapPost("/floors/{floorId}/auto-calibrate", async (string floorId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { ok = false, calibrated = false, error = "Floor not found." });

            var existing = ctx.Repo.GetFloorCalibration(floorId);
            if (existing is not null && existing.Confirmed && existing.PixelsPerFoot > 0)
            {
                return Results.Ok(new
                {
                    ok = true,
                    calibrated = true,
                    alreadyCalibrated = true,
                    pixelsPerFoot = existing.PixelsPerFoot,
                    originXPx = existing.OriginXPx,
                    originYPx = existing.OriginYPx,
                    source = existing.Source,
                    reason = "Existing confirmed calibration reused."
                });
            }

            string rawBody;
            using (var sr = new StreamReader(req.Body))
                rawBody = await sr.ReadToEndAsync(ct);
            var body = string.IsNullOrWhiteSpace(rawBody) ? null : JsonNode.Parse(rawBody) as JsonObject;
            var ocrHint = body?["ocrHint"]?.GetValue<string>() ?? "";
            var unitHint = body?["unitHint"]?.GetValue<string>();

            var plan = ctx.Repo.ListPlanFilesForFloor(floorId).OrderByDescending(p => p.CreatedAt).FirstOrDefault();
            if (plan is null)
                return Results.Ok(new { ok = false, calibrated = false, reason = "No plan file uploaded for this floor yet." });

            var planPath = ctx.Blobs.ResolveFullPath(plan.BlobPath);
            if (string.IsNullOrWhiteSpace(planPath) || !File.Exists(planPath))
                return Results.Ok(new { ok = false, calibrated = false, reason = "Plan image blob missing on disk." });

            var scriptPath = ResolvePixelHelperScript(ctx.Env.RootDirectory);
            if (scriptPath is null)
                return Results.Ok(new { ok = false, calibrated = false, reason = "Pixel helper script (scripts/plan_pixels_ocr.ps1) not found." });

            var tmpDir = Path.Combine(ctx.Env.DataDir, "tmp-cv", Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tmpDir);
            try
            {
                var outPix = Path.Combine(tmpDir, "plan.bfpx");
                var outOcr = Path.Combine(tmpDir, "ocr.json");
                var psi = new System.Diagnostics.ProcessStartInfo("powershell",
                    $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -ImagePath \"{planPath}\" -OutPixels \"{outPix}\" -OutOcrJson \"{outOcr}\"")
                { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                using var proc = System.Diagnostics.Process.Start(psi)!;
                var tOut = proc.StandardOutput.ReadToEndAsync(ct);
                var tErr = proc.StandardError.ReadToEndAsync(ct);
                await proc.WaitForExitAsync(ct);
                await Task.WhenAll(tOut, tErr);

                if (proc.ExitCode != 0 || !File.Exists(outPix))
                    return Results.Ok(new { ok = false, calibrated = false, reason = $"Pixel helper exited {proc.ExitCode}." });

                var rgb = RgbImage.LoadBfpx(outPix);
                var combinedOcr = ocrHint;
                if (File.Exists(outOcr))
                {
                    try
                    {
                        var arr = JsonNode.Parse(await File.ReadAllTextAsync(outOcr, ct)) as JsonArray;
                        if (arr is not null)
                            combinedOcr += " " + string.Join(" ", arr.OfType<JsonObject>().Select(o => o["text"]?.GetValue<string>() ?? ""));
                    }
                    catch { }
                }

                var autoCal = AutoGridCalibrator.TryCalibrate(rgb, combinedOcr, unitHint);
                if (!autoCal.Ok)
                    return Results.Ok(new { ok = false, calibrated = false, reason = autoCal.Reason });

                ctx.Repo.SaveFloorCalibration(new FloorCalibrationRecord
                {
                    FloorId = floor.Id,
                    PixelsPerFoot = autoCal.PixelsPerFoot,
                    OriginXPx = autoCal.OriginXPx,
                    OriginYPx = autoCal.OriginYPx,
                    ImageWPx = rgb.Width,
                    ImageHPx = rgb.Height,
                    RotationDeg = 0,
                    CalibrationPointsJson = "[]",
                    Source = autoCal.Source,
                    Confirmed = true
                });

                return Results.Ok(new
                {
                    ok = true,
                    calibrated = true,
                    alreadyCalibrated = false,
                    pixelsPerFoot = autoCal.PixelsPerFoot,
                    originXPx = autoCal.OriginXPx,
                    originYPx = autoCal.OriginYPx,
                    source = autoCal.Source,
                    reason = autoCal.Reason
                });
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        });

        // --- Auto-Run UI v2 Slice 2: Batch Intake & Drawing Register ---
        // --- One-Click Full Auto-Run: approves & serially builds all 0-error calibrated floors from a 6-agent run ---
        api.MapPost("/autorun/build-detected-floors", async (HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            string rawBody;
            using (var sr = new StreamReader(req.Body))
                rawBody = await sr.ReadToEndAsync(ct);
            var body = string.IsNullOrWhiteSpace(rawBody) ? null : JsonNode.Parse(rawBody) as JsonObject;
            bool confirmed = body?["confirmed"] is JsonValue cv && cv.TryGetValue<bool>(out var cb) && cb;
            if (!confirmed)
                return Results.BadRequest(new { ok = false, error = "Explicit confirmation (confirmed=true) is required before building detected floors in Revit." });

            var floorIds = body?["floorIds"]?.AsArray()?
                .Select(x => x?.GetValue<string>() ?? "")
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToList() ?? [];
            if (floorIds.Count == 0)
                return Results.BadRequest(new { ok = false, error = "Provide at least one floorId returned by /api/autorun/pdf-auto-detect." });

            double ResolveFootingOffsetFt(ProjectRecord prj)
            {
                if (!string.IsNullOrWhiteSpace(prj.ParametersJson))
                {
                    try
                    {
                        var pj = JsonNode.Parse(prj.ParametersJson) as JsonObject;
                        if (pj?["footingTopOffsetFt"] is JsonValue fv && fv.TryGetValue<double>(out var fvd) && fvd <= -0.5)
                            return fvd;
                    }
                    catch { }
                }
                return -4.0;
            }

            var results = new List<object>();
            int totalNew = 0, totalVerified = 0, totalDisconnected = 0;
            bool allOk = true;
            string? stopReason = null;

            foreach (var fid in floorIds)
            {
                var floor = ctx.Repo.GetFloor(fid);
                if (floor is null)
                {
                    allOk = false; stopReason = $"Floor '{fid}' not found.";
                    results.Add(new { floorId = fid, ok = false, error = stopReason });
                    break;
                }
                var project = ctx.Repo.GetProject(floor.ProjectId)!;
                var snap = ctx.SixAgentStore.GetLatestForFloor(fid);
                if (snap is null)
                {
                    allOk = false; stopReason = $"No 6-agent plan found for '{floor.Name}'. Run pdf-auto-detect first.";
                    results.Add(new { floorId = fid, floorName = floor.Name, ok = false, error = stopReason });
                    break;
                }
                SixAgentPlanner.RecomputeGatesAndTotals(snap);
                if (snap.ValidatorErrorCount > 0)
                {
                    allOk = false; stopReason = $"Validator blocked '{floor.Name}' with {snap.ValidatorErrorCount} error(s).";
                    results.Add(new { floorId = fid, floorName = floor.Name, ok = false, error = stopReason, run = snap });
                    break;
                }

                // Single confirmed approval grants Structure + Architecture + Intake on clean 0-error floors
                var now = DateTimeOffset.UtcNow.ToString("O");
                foreach (var a in snap.Agents.Where(x => x.AgentId is SixAgentIds.Intake or SixAgentIds.Structure or SixAgentIds.Architecture))
                {
                    a.Approved = true;
                    a.ApprovedAtUtc = now;
                }
                SixAgentPlanner.RecomputeGatesAndTotals(snap);
                ctx.SixAgentStore.SaveRun(snap);

                var allElems = ctx.Repo.ListElementsForFloor(fid);
                var alreadyBuilt = allElems.Where(e => !string.IsNullOrWhiteSpace(e.RevitUniqueId))
                    .Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

                var job = BuildJobFromElements("build_floor", floor, allElems, project.TemplateName, ctx, project);
                job.FootingTopOffsetFt = ResolveFootingOffsetFt(project);
                job.TransactionOrder = [.. SixAgentIds.LockedBuildPhaseOrder];
                var pdocSetup = ctx.SixAgentStore.GetDocumentationSetup(project.Id);
                job.CreateAnnotations = pdocSetup.Phase2Enabled || ctx.Env.Phase2Enabled;
                BridgeBuildResponse buildRes;
                try
                {
                    buildRes = await ctx.Bridge.SendJobAsync(job, ct);
                }
                catch (Exception ex)
                {
                    allOk = false;
                    stopReason = $"Revit bridge error on '{floor.Name}': {ex.Message}";
                    results.Add(new { floorId = fid, floorName = floor.Name, ok = false, error = stopReason, run = snap });
                    break;
                }
                // Persist any elements that DID get placed in Revit even if a later item errored
                foreach (var oc in buildRes.Outcomes)
                {
                    if (!string.IsNullOrWhiteSpace(oc.RevitUniqueId))
                    {
                        var exEl = allElems.FirstOrDefault(e => e.Id.Equals(oc.BfId, StringComparison.OrdinalIgnoreCase));
                        if (exEl is not null)
                        {
                            exEl.RevitUniqueId = oc.RevitUniqueId ?? exEl.RevitUniqueId;
                            exEl.RevitElementId = oc.RevitElementId ?? exEl.RevitElementId;
                            exEl.Status = "built";
                            ctx.Repo.UpsertElement(exEl);
                        }
                    }
                }
                if (!buildRes.Ok)
                {
                    allOk = false;
                    stopReason = buildRes.Errors.Count > 0
                        ? string.Join("; ", buildRes.Errors.Take(3).Select(e => string.IsNullOrWhiteSpace(e.BfId) ? e.Message : $"{e.BfId}: {e.Message}"))
                        : $"Revit build failed on '{floor.Name}'.";
                    results.Add(new { floorId = fid, floorName = floor.Name, ok = false, error = stopReason, errors = buildRes.Errors, run = snap });
                    break;
                }

                int newCnt = 0;
                var verifiedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var oc in buildRes.Outcomes)
                {
                    var st = (oc.Status ?? "").ToLowerInvariant();
                    if (st is "new" or "built" or "created" or "updated" or "skipped" or "existing")
                    {
                        if (!string.IsNullOrWhiteSpace(oc.RevitUniqueId) && !alreadyBuilt.Contains(oc.BfId) && st is "new" or "built" or "created")
                            newCnt++;
                        if (!string.IsNullOrWhiteSpace(oc.RevitUniqueId))
                            verifiedIds.Add(oc.BfId);
                    }
                }

                var refreshed = ctx.Repo.ListElementsForFloor(fid);
                foreach (var a in snap.Agents)
                {
                    if (a.AgentId == SixAgentIds.Structure)
                        a.VerifiedPlacedCount = refreshed.Count(e => verifiedIds.Contains(e.Id) && (e.Category.ToLowerInvariant() is "column" or "footing" or "foundation" or "beam" or "framing" or "slab" or "floor" or "grid" or "level"));
                    else if (a.AgentId == SixAgentIds.Architecture)
                        a.VerifiedPlacedCount = refreshed.Count(e => verifiedIds.Contains(e.Id) && (e.Category.ToLowerInvariant() is "wall" or "door" or "window" or "opening" or "stair" or "room" or "furniture" or "fixture" or "roof" or "railing"));
                    else if (a.AgentId == SixAgentIds.Mep)
                        a.VerifiedPlacedCount = refreshed.Count(e => verifiedIds.Contains(e.Id) && (e.Category.ToLowerInvariant() is "mep" or "fire" or "lighting" or "plumbing" or "electrical"));
                }

                int disc = 0;
                var syncRes = await ctx.Bridge.SyncFloorAsync(fid, buildRes.Outcomes.Where(o => !string.IsNullOrWhiteSpace(o.RevitUniqueId)).Select(o => o.RevitUniqueId!), ct);
                if (syncRes.Ok) disc = syncRes.MissingUniqueIds.Count;
                snap.NewElementsLastBuild = newCnt;
                snap.DisconnectedCount = disc;
                SixAgentPlanner.RecomputeGatesAndTotals(snap);
                ctx.SixAgentStore.SaveRun(snap);

                totalNew += newCnt;
                totalVerified += snap.TotalVerifiedPlacedCount;
                totalDisconnected += disc;
                results.Add(new
                {
                    floorId = fid,
                    floorName = floor.Name,
                    ok = true,
                    plannedCount = snap.TotalPlannedCount,
                    verifiedPlacedCount = snap.TotalVerifiedPlacedCount,
                    newElements = newCnt,
                    disconnectedCount = disc,
                    run = snap
                });
            }

            object? docRunSummary = null;
            bool runDocRequested = body?["runDocumentation"] is JsonValue rdv && rdv.TryGetValue<bool>(out var rdb) ? rdb : ctx.Env.Phase2Enabled;
            if (allOk && floorIds.Count > 0 && runDocRequested)
            {
                var firstFlr = ctx.Repo.GetFloor(floorIds[0]);
                if (firstFlr is not null)
                {
                    var dSetup = ctx.SixAgentStore.GetDocumentationSetup(firstFlr.ProjectId);
                    if (dSetup.Phase2Enabled || ctx.Env.Phase2Enabled)
                    {
                        var (docOk, docJson, docErr) = await ctx.Bridge.RunDocumentationAsync(
                            new { projectId = firstFlr.ProjectId, titleBlockName = dSetup.TitleBlockName }, ct);
                        docRunSummary = new { ok = docOk, error = docErr, result = docOk ? JsonNode.Parse(docJson) : null };
                    }
                }
            }

            return Results.Ok(new
            {
                ok = allOk,
                stopReason,
                floorsAttempted = results.Count,
                totalNewElements = totalNew,
                totalVerifiedPlacedCount = totalVerified,
                totalDisconnectedCount = totalDisconnected,
                floors = results,
                documentationRun = docRunSummary
            });
        });

        // --- One-Click Autonomous PDF Detect: render -> OCR -> classify -> auto-calibrate -> CV -> 6-agent parallel plan ---
        api.MapPost("/domain/check", async (HttpRequest req, CancellationToken ct) =>
        {
            string rawBody;
            using (var sr = new StreamReader(req.Body))
                rawBody = await sr.ReadToEndAsync(ct);
            var body = string.IsNullOrWhiteSpace(rawBody) ? null : JsonNode.Parse(rawBody) as JsonObject;
            var lines = body?["ocrLines"]?.AsArray()?
                .Select(x => x?.GetValue<string>() ?? "")
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToList() ?? [];
            var fileName = body?["fileName"]?.GetValue<string>();
            var check = ProjectDomainClassifier.Analyze(lines, fileName);
            return check.HttpStatus == 422 ? Results.UnprocessableEntity(check) : Results.Ok(check);
        });

        api.MapPost("/autorun/pdf-auto-detect", async (HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            string rawBody;
            using (var sr = new StreamReader(req.Body))
                rawBody = await sr.ReadToEndAsync(ct);
            var body = string.IsNullOrWhiteSpace(rawBody) ? null : JsonNode.Parse(rawBody) as JsonObject;
            var pdfPath = body?["pdfPath"]?.GetValue<string>();
            var projectId = body?["projectId"]?.GetValue<string>();
            double? requestedFloorHt = body?["floorHeightFt"] is JsonValue fh && fh.TryGetValue<double>(out var fhd) && fhd > 0 ? fhd : null;

            if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
                return Results.BadRequest(new { error = "Provide an existing pdfPath to auto-detect." });

            var project = !string.IsNullOrWhiteSpace(projectId) ? ctx.Repo.GetProject(projectId) : null;
            project ??= ctx.Repo.ListProjects().FirstOrDefault() ?? ctx.Repo.CreateProject(Path.GetFileNameWithoutExtension(pdfPath), 2024);

            // Reuse the stored per-project domain profile when present (set refreshDomain=true to re-classify).
            bool refreshDomain = body?["refreshDomain"] is JsonValue rdv0 && rdv0.TryGetValue<bool>(out var refreshDomainFlag) && refreshDomainFlag;
            var storedDomain = refreshDomain ? null : ctx.Repo.GetProjectDomain(project.Id);
            if (storedDomain is not null && storedDomain.HttpStatus == 422)
            {
                return DomainRefusalResponse(storedDomain.ToResult(), pagesIndexed: 0, domainReused: true);
            }

            var runId = $"ar_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}"[..24];
            var learnedLabels = ctx.Learning.ListSelectorLabels(500)
                .Where(l => string.Equals(Convert.ToString(l.GetValueOrDefault("field")), "sheet_role", StringComparison.OrdinalIgnoreCase))
                .GroupBy(l => Convert.ToString(l.GetValueOrDefault("element_id")) ?? "", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => Convert.ToString(g.First().GetValueOrDefault("user_choice")), StringComparer.OrdinalIgnoreCase);

            var batchOcrScript = ResolveBatchOcrScript(ctx.Env.RootDirectory);
            var reg = await DrawingIntakeClassifier.ScanAsync(
                runId, null, [pdfPath], ctx.Env.DataDir, renderPdfThumbs: true, ct,
                batchOcrScriptPath: batchOcrScript, runOfflineOcr: true,
                learnedRoleLookup: key => learnedLabels.TryGetValue(key, out var lr) ? lr : null);

            // Domain Guard: fail cleanly on marine/vessel GA PDFs before creating any floors/walls/columns/footings.
            // The verdict is stored per projectId in SQLite once, before extraction, then reused on later runs.
            var ocrLinesForDomain = reg.Items
                .SelectMany(i => new[] { i.FileName, i.ExtractedTextSnippet, i.SuggestedFloorName })
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s!)
                .ToList();
            ProjectDomainResult domainCheck;
            bool domainReused = storedDomain is not null;
            if (storedDomain is not null)
            {
                domainCheck = storedDomain.ToResult();
            }
            else
            {
                domainCheck = ProjectDomainClassifier.Analyze(ocrLinesForDomain, Path.GetFileName(pdfPath));
                ctx.Repo.SaveProjectDomain(project.Id, domainCheck);
            }
            if (domainCheck.HttpStatus == 422)
            {
                return DomainRefusalResponse(domainCheck, reg.Items.Count, domainReused);
            }

            // Civil site/civil domain: Phase 2 Site & Environment only. Never build walls, columns, or footings.
            if (domainCheck.Domain == ProjectDomainClassifier.CivilSite)
            {
                var siteSetup = ctx.SixAgentStore.GetDocumentationSetup(project.Id);
                bool phase2Flag = body?["phase2"] is JsonValue p2vSite && p2vSite.TryGetValue<bool>(out var p2Site) && p2Site;
                bool phase2Unlocked = phase2Flag || ctx.Env.Phase2Enabled || siteSetup.Phase2Enabled;
                if (phase2Unlocked && !siteSetup.Phase2Enabled)
                {
                    siteSetup.Phase2Enabled = true;
                    siteSetup.UserConfirmed = true;
                    siteSetup = ctx.SixAgentStore.SaveDocumentationSetup(project.Id, siteSetup);
                }
                var sitePlan = SiteEnvironmentSynthesizer.SynthesizeFromPdfEvidence(
                    project.Id, ocrLinesForDomain, 0, 0, 40, 30,
                    groundElevFt: 0.0, upperElevFt: 9.8425, roofElevFt: 19.685,
                    trueNorthDeg: null, includeContextEntourage: true);
                bool envBridgeOk = false;
                string? envBridgeErr = phase2Unlocked ? null : "Site & Environment layer is Phase 2 only; unlock Phase 2 (phase2=true or /environment/run unlockPhase2) before running.";
                JsonNode? envParsed = null;
                if (phase2Unlocked)
                {
                    var sitePayload = new
                    {
                        projectId = project.Id,
                        plannedCount = sitePlan.PlannedCount,
                        propAnchorXFt = -24.0,
                        propAnchorYFt = -24.0,
                        topoPointsFt = sitePlan.TopoPointsFt.Select(p => new { xFt = p.XFt, yFt = p.YFt, zFt = p.ZFt }).ToList(),
                        propertyBearings = sitePlan.PropertyBearings,
                        elements = sitePlan.Elements,
                        qaIssues = sitePlan.QaIssues,
                    };
                    var (eOk, eJson, eErr) = await ctx.Bridge.RunEnvironmentAsync(sitePayload, ct);
                    envBridgeOk = eOk;
                    envBridgeErr = eOk ? null : (eErr ?? "Environment run failed.");
                    if (eOk)
                    {
                        try { envParsed = JsonNode.Parse(eJson); } catch { }
                    }
                }
                return Results.Ok(new
                {
                    ok = true,
                    projectId = project.Id,
                    projectName = project.Name,
                    domain = domainCheck.Domain,
                    domainReused,
                    pipelineAction = domainCheck.Settings.PipelineAction,
                    structureBuilt = false,
                    plannedElements = 0,
                    fakeWallsColumnsFootings = 0,
                    structurePlannedCount = 0,
                    structureVerifiedCount = 0,
                    floors = Array.Empty<object>(),
                    phaseStatus = !phase2Unlocked ? "deferred-phase-2" : (envBridgeOk ? "phase-2-active" : "phase-2-site-environment-bridge-failed"),
                    phase2Enabled = siteSetup.Phase2Enabled,
                    detectedUnitSystem = reg.DetectedUnitSystem,
                    register = reg,
                    environmentPlannedCount = sitePlan.PlannedCount,
                    environmentVerifiedCount = envParsed?["environmentVerifiedCount"]?.GetValue<int>() ?? 0,
                    environmentNewCount = envParsed?["environmentNewCount"]?.GetValue<int>() ?? 0,
                    environmentSkippedCount = envParsed?["environmentSkippedCount"]?.GetValue<int>() ?? 0,
                    skippedWeakInputCount = sitePlan.SkippedWeakInputCount,
                    plantingScheduleCount = sitePlan.PlantingSchedule.Count,
                    propertyBearingCount = sitePlan.PropertyBearings.Count,
                    summaryNotes = sitePlan.SummaryNotes,
                    qaIssues = sitePlan.QaIssues,
                    environmentBridgeOk = envBridgeOk,
                    environmentBridgeError = envBridgeErr,
                    qaReport = domainCheck.QaReport,
                    revisionCloudNote = domainCheck.RevisionCloudNote
                });
            }

            // Unknown / unsupported domain: pause for review with a QA note. Never guess scale/origin or build structure.
            if (domainCheck.Domain == ProjectDomainClassifier.UnknownUnsupported)
            {
                return Results.Ok(new
                {
                    ok = false,
                    paused = true,
                    projectId = project.Id,
                    projectName = project.Name,
                    domain = domainCheck.Domain,
                    domainReused,
                    pipelineAction = domainCheck.Settings.PipelineAction,
                    structureBuilt = false,
                    plannedElements = 0,
                    fakeWallsColumnsFootings = 0,
                    structurePlannedCount = 0,
                    structureVerifiedCount = 0,
                    floors = Array.Empty<object>(),
                    detectedUnitSystem = reg.DetectedUnitSystem,
                    register = reg,
                    message = domainCheck.Message,
                    qaReport = domainCheck.QaReport,
                    revisionCloudNote = domainCheck.RevisionCloudNote
                });
            }

            // Extract real floor-to-floor & foundation datum heights from elevation sheets when present
            var (elevFloorHtFt, elevFootingOffFt) = ExtractElevationDatumHeightsFt(reg.Items);
            double floorHeightFt = requestedFloorHt ?? elevFloorHtFt ?? 10.0;
            if (elevFootingOffFt.HasValue || elevFloorHtFt.HasValue)
            {
                try
                {
                    var pObj = string.IsNullOrWhiteSpace(project.ParametersJson) ? new JsonObject() : (JsonNode.Parse(project.ParametersJson) as JsonObject ?? new JsonObject());
                    if (elevFootingOffFt.HasValue) pObj["footingTopOffsetFt"] = Math.Round(elevFootingOffFt.Value, 4);
                    if (elevFloorHtFt.HasValue) pObj["floorHeightFt"] = Math.Round(elevFloorHtFt.Value, 4);
                    project.ParametersJson = pObj.ToJsonString();
                    ctx.Repo.UpdateProjectParameters(project.Id, project.ParametersJson);
                }
                catch { }
            }

            var runDir = Path.Combine(ctx.Env.DataDir, "autorun", runId);
            Directory.CreateDirectory(runDir);
            await File.WriteAllTextAsync(Path.Combine(runDir, "register.json"), JsonSerializer.Serialize(reg, JsonDefaults.Options), ct);
            var autoRunSnap = ctx.AutoRun.CreateRunFromRegister(reg, project.Id);

            var scriptPath = ResolvePixelHelperScript(ctx.Env.RootDirectory);
            var detectedFloors = new List<object>();
            var buildable = reg.Items
                .Where(i => DrawingIntakeClassifier.IsBuildableRole(i.Role))
                .OrderBy(i => i.FloorOrder)
                .ThenBy(i => i.PageNumber)
                .ToList();

            var docSetup = ctx.SixAgentStore.GetDocumentationSetup(project.Id);
            bool enablePhase2 = body?["phase2"] is JsonValue p2v && p2v.TryGetValue<bool>(out var p2b)
                ? p2b
                : (ctx.Env.Phase2Enabled || docSetup.Phase2Enabled);
            if (enablePhase2 && !docSetup.Phase2Enabled)
            {
                docSetup.Phase2Enabled = true;
                docSetup.UserConfirmed = true;
                docSetup = ctx.SixAgentStore.SaveDocumentationSetup(project.Id, docSetup);
            }
            double? sunkenLivingIn = null;
            foreach (var it in reg.Items)
            {
                var snk = it.ExtractedTextSnippet ?? "";
                if (snk.Contains("Living", StringComparison.OrdinalIgnoreCase) &&
                    (snk.Contains("-550") || snk.Contains("-500")))
                {
                    sunkenLivingIn = -Math.Round(550.0 / 25.4, 2);
                    break;
                }
            }
            var pendingPhase2 = new List<(FloorRecord Floor, List<ElementRecord> BaseElems, List<OcrToken> Ocr, string CombinedOcr, List<Point2D> FootprintFt)>();
            int seqIdx = 0;
            double? refExtMinX = null, refExtMinY = null;
            foreach (var item in buildable)
            {
                var floorName = string.IsNullOrWhiteSpace(item.SuggestedFloorName)
                    ? (seqIdx == 0 ? "Ground Floor" : $"Level {seqIdx + 1}")
                    : item.SuggestedFloorName;
                double elevFt = item.Role == "foundation" ? -4.0 : (seqIdx * floorHeightFt);
                var floor = ctx.Repo.CreateFloor(project.Id, floorName, elevFt, floorHeightFt);

                string? pngPath = item.ThumbnailPath;
                bool calibrated = false;
                string calReason = "No rendered PNG available.";
                double ppf = 0, ox = 0, oy = 0;
                int wallCount = 0, colCount = 0, opCount = 0;
                SixAgentRunSnapshot? saSnap = null;

                if (!string.IsNullOrWhiteSpace(pngPath) && File.Exists(pngPath) && scriptPath is not null)
                {
                    var pngBytes = await File.ReadAllBytesAsync(pngPath, ct);
                    var pngBlob = ctx.Blobs.PutBytes(pngBytes, ".png");
                    ctx.Repo.CreatePlanFile(project.Id, floor.Id, Path.GetFileName(pngPath), pngBlob, "image/png", 1);

                    var tmpDir = Path.Combine(ctx.Env.DataDir, "tmp-cv", Guid.NewGuid().ToString("N")[..8]);
                    Directory.CreateDirectory(tmpDir);
                    try
                    {
                        var outPix = Path.Combine(tmpDir, "plan.bfpx");
                        var outOcr = Path.Combine(tmpDir, "ocr.json");
                        var psi = new System.Diagnostics.ProcessStartInfo("powershell",
                            $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -ImagePath \"{pngPath}\" -OutPixels \"{outPix}\" -OutOcrJson \"{outOcr}\"")
                        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                        using var proc = System.Diagnostics.Process.Start(psi)!;
                        var tOut = proc.StandardOutput.ReadToEndAsync(ct);
                        var tErr = proc.StandardError.ReadToEndAsync(ct);
                        await proc.WaitForExitAsync(ct);
                        await Task.WhenAll(tOut, tErr);

                        if (proc.ExitCode == 0 && File.Exists(outPix))
                        {
                            var rgb = RgbImage.LoadBfpx(outPix);
                            var combinedOcr = item.ExtractedTextSnippet ?? "";
                            if (File.Exists(outOcr))
                            {
                                try
                                {
                                    var arr = JsonNode.Parse(await File.ReadAllTextAsync(outOcr, ct)) as JsonArray;
                                    if (arr is not null)
                                        combinedOcr += " " + string.Join(" ", arr.OfType<JsonObject>().Select(o => o["text"]?.GetValue<string>() ?? ""));
                                }
                                catch { }
                            }

                            var autoCal = AutoGridCalibrator.TryCalibrate(rgb, combinedOcr, item.UnitHint ?? reg.DetectedUnitSystem);
                            calibrated = autoCal.Ok;
                            calReason = autoCal.Reason;
                            if (autoCal.Ok)
                            {
                                ppf = autoCal.PixelsPerFoot;
                                ox = autoCal.OriginXPx;
                                oy = autoCal.OriginYPx;
                                ctx.Repo.SaveFloorCalibration(new FloorCalibrationRecord
                                {
                                    FloorId = floor.Id,
                                    PixelsPerFoot = ppf,
                                    OriginXPx = ox,
                                    OriginYPx = oy,
                                    ImageWPx = rgb.Width,
                                    ImageHPx = rgb.Height,
                                    RotationDeg = 0,
                                    CalibrationPointsJson = "[]",
                                    Source = autoCal.Source,
                                    Confirmed = true
                                });

                                var tf = new PlanTransform(ppf, new Point2D(ox, oy), new ImageBoundsPx(rgb.Width, rgb.Height));
                                var ocrList = File.Exists(outOcr) ? DeterministicPlanDetector.LoadOcrTokensFromJson(outOcr) : [];
                                var cv = DeterministicPlanDetector.Detect(rgb, tf, floor.Name, ocrList);

                                // Lock upper floors' North-West W1 envelope flush onto Ground Floor's structural origin (zero multi-floor X/Y overhang)
                                var extW = cv.Walls.Where(w => w.SuggestedKind == "external").ToList();
                                if (extW.Count > 0)
                                {
                                    double curMinX = extW.Min(w => Math.Min(w.StartFt.X, w.EndFt.X));
                                    double curMinY = extW.Min(w => Math.Min(w.StartFt.Y, w.EndFt.Y));
                                    if (seqIdx == 0)
                                    {
                                        refExtMinX = curMinX;
                                        refExtMinY = curMinY;
                                    }
                                    else if (refExtMinX.HasValue && refExtMinY.HasValue)
                                    {
                                        double dxFt = curMinX - refExtMinX.Value;
                                        double dyFt = curMinY - refExtMinY.Value;
                                        if ((Math.Abs(dxFt) > 0.25 && Math.Abs(dxFt) < 20.0) || (Math.Abs(dyFt) > 0.25 && Math.Abs(dyFt) < 20.0))
                                        {
                                            ox = Math.Round(ox + dxFt * ppf, 1);
                                            oy = Math.Round(oy + dyFt * ppf, 1);
                                            ctx.Repo.SaveFloorCalibration(new FloorCalibrationRecord
                                            {
                                                FloorId = floor.Id, PixelsPerFoot = ppf, OriginXPx = ox, OriginYPx = oy,
                                                ImageWPx = rgb.Width, ImageHPx = rgb.Height, RotationDeg = 0,
                                                CalibrationPointsJson = "[]", Source = autoCal.Source + "+aligned_l1", Confirmed = true
                                            });
                                            tf = new PlanTransform(ppf, new Point2D(ox, oy), new ImageBoundsPx(rgb.Width, rgb.Height));
                                            cv = DeterministicPlanDetector.Detect(rgb, tf, floor.Name, ocrList);
                                        }
                                    }
                                }
                                wallCount = cv.Walls.Count;
                                colCount = cv.Columns.Count;
                                opCount = cv.Openings.Count;

                                var ext = cv.ToPreliminaryExtraction(floorHeightFt);
                                var mat = ExtractionPipeline.MaterializeElements(project.Id, floor, ext);
                                var fpFt = cv.Walls.Where(w => w.SuggestedKind == "external")
                                    .SelectMany(w => new[] { w.StartFt, w.EndFt }).ToList();
                                if (enablePhase2)
                                {
                                    pendingPhase2.Add((floor, mat, ocrList, combinedOcr, fpFt));
                                }
                                else
                                {
                                    ctx.Repo.ReplaceFloorElementsFromDraft(project.Id, floor.Id, mat);
                                    saSnap = await ctx.SixAgents.PlanParallelAsync(
                                        project, floor, mat, intakeConfirmed: true, docSetup,
                                        intakeTextHints: [combinedOcr], verifiedRevitBfIds: [], maxParallelProviderSlots: 2, ct);
                                    ctx.SixAgentStore.SaveRun(saSnap);
                                }
                            }
                        }
                        else
                        {
                            calReason = $"Pixel helper exited {proc.ExitCode}.";
                        }
                    }
                    finally
                    {
                        try { Directory.Delete(tmpDir, true); } catch { }
                    }
                }

                detectedFloors.Add(new
                {
                    floorId = floor.Id,
                    floorName = floor.Name,
                    elevationFt = elevFt,
                    pageNumber = item.PageNumber,
                    role = item.Role,
                    calibrated,
                    pixelsPerFoot = ppf,
                    originXPx = ox,
                    originYPx = oy,
                    calibrationReason = calReason,
                    walls = wallCount,
                    columns = colCount,
                    openings = opCount,
                    sixAgentRun = saSnap
                });
                if (item.Role != "foundation") seqIdx++;
            }

            if (enablePhase2 && pendingPhase2.Count > 0)
            {
                for (int fi = 0; fi < pendingPhase2.Count; fi++)
                {
                    var (flr, baseElems, ocrToks, combOcr, _) = pendingPhase2[fi];
                    bool isTop = (fi == pendingPhase2.Count - 1) || flr.LevelElevationFt > 0.1;
                    var upperPoly = (fi + 1 < pendingPhase2.Count) ? pendingPhase2[fi + 1].FootprintFt : null;
                    var p2Res = ArchitecturePhase2Synthesizer.Synthesize(
                        project.Id, flr, baseElems, ocrToks, upperPoly, isTopFloor: isTop, sunkenLivingOffsetIn: sunkenLivingIn);
                    var mergedElems = baseElems.Concat(p2Res.AddedElements).ToList();
                    ctx.Repo.ReplaceFloorElementsFromDraft(project.Id, flr.Id, mergedElems);

                    var p2Snap = await ctx.SixAgents.PlanParallelAsync(
                        project, flr, mergedElems, intakeConfirmed: true, docSetup,
                        intakeTextHints: [combOcr], verifiedRevitBfIds: [], maxParallelProviderSlots: 2, ct);
                    ctx.SixAgentStore.SaveRun(p2Snap);
                }
            }

            return Results.Ok(new
            {
                ok = true,
                projectId = project.Id,
                projectName = project.Name,
                phase2Enabled = enablePhase2,
                detectedUnitSystem = reg.DetectedUnitSystem,
                register = reg,
                run = autoRunSnap,
                floors = detectedFloors
            });
        });

        api.MapPost("/autorun/intake", async (HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var folderPath = body?["folderPath"]?.GetValue<string>();
            var filePaths = body?["filePaths"]?.AsArray()
                ?.Select(n => n?.GetValue<string>() ?? "")
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
            bool renderPdfThumbs = body?["renderPdfThumbs"]?.GetValue<bool>() ?? true;
            bool runOfflineOcr = body?["runOfflineOcr"]?.GetValue<bool>() ?? true;

            if (string.IsNullOrWhiteSpace(folderPath) && (filePaths is null || filePaths.Count == 0))
                return Results.BadRequest(new { error = "Provide either folderPath or filePaths." });

            var runId = $"ar_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}"[..24];
            try
            {
                // Tier 0: lookup previously learned sheet_role overrides from user corrections in SQLite
                var learnedLabels = ctx.Learning.ListSelectorLabels(500)
                    .Where(l => string.Equals(Convert.ToString(l.GetValueOrDefault("field")), "sheet_role", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(l => Convert.ToString(l.GetValueOrDefault("element_id")) ?? "", StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => Convert.ToString(g.First().GetValueOrDefault("user_choice")), StringComparer.OrdinalIgnoreCase);

                var batchOcrScript = ResolveBatchOcrScript(ctx.Env.RootDirectory);
                var reg = await DrawingIntakeClassifier.ScanAsync(
                    runId, folderPath, filePaths, ctx.Env.DataDir, renderPdfThumbs, ct,
                    batchOcrScriptPath: batchOcrScript, runOfflineOcr: runOfflineOcr,
                    learnedRoleLookup: key => learnedLabels.TryGetValue(key, out var lr) ? lr : null);
                var runDir = Path.Combine(ctx.Env.DataDir, "autorun", runId);
                Directory.CreateDirectory(runDir);
                var regPath = Path.Combine(runDir, "register.json");
                await File.WriteAllTextAsync(regPath, JsonSerializer.Serialize(reg, JsonDefaults.Options), ct);
                // Persist Slice 3 SQLite job + items + intake gallery step in waiting_approval state
                var snap = ctx.AutoRun.CreateRunFromRegister(reg, body?["projectId"]?.GetValue<string>());
                return Results.Ok(new { register = reg, run = snap });
            }
            catch (DirectoryNotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 422);
            }
        });

        api.MapGet("/autorun/runs/{runId}/thumb/{itemId}", async (string runId, string itemId, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(runId) || runId.Contains("..") || runId.Contains('/') || runId.Contains('\\'))
                return Results.BadRequest(new { error = "Invalid runId." });
            if (string.IsNullOrWhiteSpace(itemId) || itemId.Contains("..") || itemId.Contains('/') || itemId.Contains('\\'))
                return Results.BadRequest(new { error = "Invalid itemId." });
            var regPath = Path.Combine(ctx.Env.DataDir, "autorun", runId, "register.json");
            if (!File.Exists(regPath))
                return Results.NotFound(new { error = "Auto-run register not found." });
            var reg = JsonSerializer.Deserialize<DrawingRegisterResult>(await File.ReadAllTextAsync(regPath, ct), JsonDefaults.Options);
            var item = reg?.Items.FirstOrDefault(i => string.Equals(i.ItemId, itemId, StringComparison.OrdinalIgnoreCase));
            if (item is null || string.IsNullOrWhiteSpace(item.ThumbnailPath) || !File.Exists(item.ThumbnailPath))
                return Results.NotFound(new { error = "Thumbnail not available for this item." });
            var ext = Path.GetExtension(item.ThumbnailPath).ToLowerInvariant();
            var mime = ext switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".bmp" => "image/bmp",
                _ => "image/png"
            };
            var bytes = await File.ReadAllBytesAsync(item.ThumbnailPath, ct);
            return Results.Bytes(bytes, mime);
        });

        // --- Auto-Run UI v2 Slice 3-5: State machine, checkpoints, confidence gate, gallery & resume ---
        api.MapGet("/autorun/runs", (BeamforgeAppContext ctx) =>
        {
            ctx.AutoRun.FailStaleRuns(TimeSpan.FromSeconds(180));
            var runs = ctx.AutoRun.ListRuns(25);
            return Results.Ok(new { count = runs.Count, runs });
        });

        api.MapGet("/autorun/runs/{runId}", (string runId, BeamforgeAppContext ctx) =>
        {
            ctx.AutoRun.FailStaleRuns(TimeSpan.FromSeconds(180));
            var snap = ctx.AutoRun.GetRun(runId);
            return snap is null ? Results.NotFound(new { error = "Auto-run not found." }) : Results.Ok(snap);
        });

        api.MapPut("/autorun/runs/{runId}/register", async (string runId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var arr = body?["items"]?.AsArray();
            if (arr is null || arr.Count == 0)
                return Results.BadRequest(new { error = "items array is required." });
            var edits = arr.OfType<JsonObject>().Select(o => new RegisterItemUpdate(
                o["itemId"]?.GetValue<string>() ?? "",
                o["role"]?.GetValue<string>() ?? "reference",
                o["floorOrder"]?.GetValue<int>() ?? -1,
                o["floorName"]?.GetValue<string>() ?? "",
                o["selected"]?.GetValue<bool>() ?? false)).ToList();
            // Snapshot previous roles BEFORE update so we only learn ACTUAL user corrections (never unchanged rows!)
            var prevByItem = ctx.AutoRun.GetRun(runId)?.Items
                .ToDictionary(i => i.ItemId, i => i.Role, StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var (ok, status, err, snap) = ctx.AutoRun.UpdateRegister(runId, edits);
            if (ok && snap is not null)
            {
                foreach (var e in edits)
                {
                    if (prevByItem.TryGetValue(e.ItemId, out var oldRole) &&
                        string.Equals(oldRole, e.Role, StringComparison.OrdinalIgnoreCase))
                        continue; // unchanged -> do NOT pollute self-learning memory!

                    var match = snap.Items.FirstOrDefault(i => string.Equals(i.ItemId, e.ItemId, StringComparison.OrdinalIgnoreCase));
                    if (match is not null && !string.IsNullOrWhiteSpace(match.Sha256Hex))
                    {
                        var pageNum = 1;
                        var mPage = System.Text.RegularExpressions.Regex.Match(match.FileName, @"\bp(\d+)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (mPage.Success) int.TryParse(mPage.Groups[1].Value, out pageNum);
                        ctx.Learning.RecordSelectorLabel(runId, match.FloorName, $"{match.Sha256Hex}:p{pageNum}", "sheet_role",
                            ["ground_plan", "first_floor_plan", "second_floor_plan", "foundation", "section", "elevation", "schedule", "reference", "ignore"],
                            e.Role, probability: 0.5, source: "register_override");
                    }
                }
            }
            return ok ? Results.Ok(snap) : Results.Json(new { error = err, run = snap }, statusCode: status);
        });

        // --- CSM Content Manager Library (SQLite metadata, SHA-256 dedupe, search, missing report) ---
        api.MapGet("/csm/summary", (BeamforgeAppContext ctx) => Results.Ok(ctx.Csm.GetSummary()));

        api.MapGet("/csm/search", (string? q, string? category, string? phase, BeamforgeAppContext ctx) =>
        {
            var rows = ctx.Csm.Search(q, category, phase, 200);
            return Results.Ok(new { count = rows.Count, families = rows });
        });

        api.MapGet("/csm/families/{familyId}", (string familyId, BeamforgeAppContext ctx) =>
        {
            var row = ctx.Csm.GetById(familyId);
            return row is null ? Results.NotFound(new { error = "CSM family not found." }) : Results.Ok(row);
        });

        api.MapPost("/csm/import-folder", async (HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var folderPath = body?["folderPath"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                return Results.BadRequest(new { error = "Valid existing folderPath is required." });
            return Results.Ok(ctx.Csm.ImportFolder(folderPath));
        });

        api.MapGet("/csm/missing-report", (string? required, BeamforgeAppContext ctx) =>
        {
            var reqList = (required ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return Results.Ok(ctx.Csm.GetMissingReport(reqList));
        });

        api.MapGet("/csm/mapping-rules", (BeamforgeAppContext ctx) =>
        {
            var rules = ctx.Csm.ListMappingRules();
            return Results.Ok(new { count = rules.Count, rules });
        });

        api.MapPost("/csm/mapping-rule", async (HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var sk = body?["symbolKey"]?.GetValue<string>() ?? "";
            var cat = body?["categoryHint"]?.GetValue<string>() ?? "Generic Models";
            var fn = body?["familyName"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(sk))
                return Results.BadRequest(new { error = "symbolKey is required." });
            ctx.Csm.UpsertMappingRule(sk, cat, fn, body?["preferredType"]?.GetValue<string>(), body?["notes"]?.GetValue<string>() ?? "");
            return Results.Ok(new { ok = true, symbolKey = sk });
        });

        api.MapPost("/autorun/runs/{runId}/approve", (string runId, BeamforgeAppContext ctx) =>
        {
            var (ok, status, err, snap) = ctx.AutoRun.ApproveAndStartRun(runId);
            return ok ? Results.Ok(snap) : Results.Json(new { error = err, run = snap }, statusCode: status);
        });

        api.MapPost("/autorun/runs/{runId}/heartbeat", async (string runId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var snap = ctx.AutoRun.Heartbeat(runId, body?["currentLabel"]?.GetValue<string>());
            return snap is null ? Results.NotFound(new { error = "Auto-run not found." }) : Results.Ok(snap);
        });

        api.MapPost("/autorun/runs/{runId}/item-state", async (string runId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var itemId = body?["itemId"]?.GetValue<string>() ?? "";
            var stage = body?["stage"]?.GetValue<string>() ?? "queued";
            if (string.IsNullOrWhiteSpace(itemId))
                return Results.BadRequest(new { error = "itemId is required." });
            double? agr = body?["agreementRate"] is JsonValue av && av.TryGetValue<double>(out var ad) ? ad : null;
            bool? lc = body?["loopClosed"] is JsonValue lv && lv.TryGetValue<bool>(out var lb) ? lb : null;
            int? un = body?["unhostedOpenings"] is JsonValue uv && uv.TryGetValue<int>(out var ui) ? ui : null;
            int? sel = body?["selectorCount"] is JsonValue sv && sv.TryGetValue<int>(out var si) ? si : null;
            var errMsg = body?["errorMessage"]?.GetValue<string>();
            var (snap, gate) = ctx.AutoRun.AdvanceItemCheckpoint(runId, itemId, stage, agr, lc, un, sel, errMsg);
            return snap is null ? Results.NotFound(new { error = "Auto-run not found." }) : Results.Ok(new { run = snap, confidenceGate = gate });
        });

        api.MapPost("/autorun/runs/{runId}/selector-answer", async (string runId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var itemId = body?["itemId"]?.GetValue<string>() ?? "";
            var elementId = body?["elementId"]?.GetValue<string>() ?? "";
            var field = body?["field"]?.GetValue<string>() ?? "category";
            var choice = body?["userChoice"]?.GetValue<string>() ?? "";
            var opts = body?["options"]?.AsArray()?.Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToList() ?? [];
            if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(elementId) || string.IsNullOrWhiteSpace(choice))
                return Results.BadRequest(new { error = "itemId, elementId, and userChoice are required." });
            var snap = ctx.AutoRun.AnswerSelector(runId, itemId, elementId, field, choice, opts);
            return snap is null ? Results.NotFound(new { error = "Auto-run not found." }) : Results.Ok(snap);
        });

        api.MapPost("/autorun/runs/{runId}/step", async (string runId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            int floorOrder = body?["floorOrder"]?.GetValue<int>() ?? -1;
            var stageKey = body?["stageKey"]?.GetValue<string>() ?? "step";
            var title = body?["title"]?.GetValue<string>() ?? stageKey;
            var status = body?["status"]?.GetValue<string>() ?? "done";
            var summary = body?["summary"]?.GetValue<string>() ?? "";
            var thumbPath = body?["thumbPath"]?.GetValue<string>();
            var detailJson = body?["detail"]?.ToJsonString() ?? "{}";
            var stepId = ctx.AutoRun.RecordStep(runId, floorOrder, stageKey, title, status, summary, thumbPath, detailJson);
            return Results.Ok(new { stepId, run = ctx.AutoRun.GetRun(runId) });
        });

        // --- Prompt-driven Visibility/Graphics, Live Revit Family Fetch, Bidirectional Sync & Per-Room Slab Edits ---
        api.MapPost("/revit/vg/parse", async (HttpRequest req, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var prompt = body?["prompt"]?.GetValue<string>() ?? "";
            var scope = body?["scope"]?.GetValue<string>();
            var selected = body?["selectedBfIds"]?.AsArray()?
                .Select(x => x?.GetValue<string>() ?? "")
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToList() ?? [];

            var patch = VisibilityCommandParser.ParsePrompt(prompt, selected, scope);
            return Results.Ok(patch);
        });

        api.MapPost("/revit/vg/apply", async (HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            bool confirmed = body?["confirmed"] is JsonValue cv && cv.TryGetValue<bool>(out var cb) && cb;
            if (!confirmed)
                return Results.BadRequest(new { error = "Explicit confirmation (confirmed=true) is required before applying VG/Sync actions to Revit." });

            var patchNode = body?["patch"] ?? body;
            VisibilityActionPatch? patch;
            try
            {
                patch = patchNode.Deserialize<VisibilityActionPatch>(JsonDefaults.Options);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = $"Invalid VG action patch JSON: {ex.Message}" });
            }
            if (patch is null)
                return Results.BadRequest(new { error = "VG action patch is required." });
            if (!VisibilityAllowList.ValidatePatch(patch, out var errs))
                return Results.BadRequest(new { error = "VG action patch rejected by allow-list.", errors = errs });

            var res = await ctx.Bridge.ApplyVisibilityPatchAsync(patch, ct);
            return res.Ok ? Results.Ok(res) : Results.UnprocessableEntity(res);
        });

        api.MapGet("/revit/live-families", async (string? category, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var res = await ctx.Bridge.GetLiveFamiliesAsync(category, ct);
            return res.Ok ? Results.Ok(res) : Results.UnprocessableEntity(res);
        });

        api.MapPost("/floors/{floorId}/sync-from-revit", async (string floorId, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found." });

            var sync = await ctx.Bridge.SyncModelFromRevitAsync(floorId, ct);
            if (!sync.Ok)
                return Results.UnprocessableEntity(sync);

            var floorElems = ctx.Repo.ListElementsForFloor(floorId).ToDictionary(e => e.Id, StringComparer.OrdinalIgnoreCase);
            int updatedCount = 0;
            foreach (var live in sync.Elements)
            {
                if (string.IsNullOrWhiteSpace(live.BfId) || !floorElems.TryGetValue(live.BfId, out var existing))
                    continue;
                var parms = ParameterResolver.ParseObject(existing.ParametersJson);
                parms["pinned"] = live.Pinned;
                parms["hiddenInActiveView"] = live.HiddenInActiveView;
                if (live.ElevationOffsetIn.HasValue) parms["elevationOffsetIn"] = live.ElevationOffsetIn.Value;
                if (!string.IsNullOrWhiteSpace(live.RoomName)) parms["roomName"] = live.RoomName;

                var geom = ParameterResolver.ParseObject(existing.GeometryJson);
                if (live.BoundaryFt is { Count: >= 3 })
                {
                    var arr = new JsonArray();
                    foreach (var pt in live.BoundaryFt)
                        arr.Add(new JsonObject { ["x"] = pt.X, ["y"] = pt.Y });
                    geom["boundaryFt"] = arr;
                }

                var updated = new ElementRecord
                {
                    Id = existing.Id,
                    ProjectId = existing.ProjectId,
                    FloorId = existing.FloorId,
                    BfCode = existing.BfCode,
                    Category = existing.Category,
                    FamilyName = string.IsNullOrWhiteSpace(live.FamilyName) ? existing.FamilyName : live.FamilyName,
                    TypeName = string.IsNullOrWhiteSpace(live.TypeName) ? existing.TypeName : live.TypeName,
                    GeometryJson = geom.ToJsonString(),
                    ParametersJson = parms.ToJsonString(),
                    RevitUniqueId = string.IsNullOrWhiteSpace(live.RevitUniqueId) ? existing.RevitUniqueId : live.RevitUniqueId,
                    RevitElementId = live.RevitElementId ?? existing.RevitElementId,
                    Status = "synced"
                };
                ctx.Repo.UpsertElement(updated);
                updatedCount++;
            }

            return Results.Ok(new
            {
                ok = true,
                floorId,
                activeDocumentTitle = sync.ActiveDocumentTitle,
                activeViewName = sync.ActiveViewName,
                displayStyle = sync.DisplayStyle,
                liveCount = sync.Elements.Count,
                syncedDbElements = updatedCount,
                elements = sync.Elements
            });
        });

        api.MapPost("/floors/{floorId}/slabs/{elementId}/update", async (string floorId, string elementId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found." });
            var el = ctx.Repo.ListElementsForFloor(floorId).FirstOrDefault(e => e.Id.Equals(elementId, StringComparison.OrdinalIgnoreCase));
            if (el is null) return Results.NotFound(new { error = $"Slab element '{elementId}' not found on floor." });
            if (!el.Category.Equals("slab", StringComparison.OrdinalIgnoreCase) && !el.Category.Equals("floor", StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = $"Element '{elementId}' is category '{el.Category}', not a floor slab." });

            var update = await JsonSerializer.DeserializeAsync<RoomSlabUpdateRequest>(req.Body, JsonDefaults.Options, ct);
            if (update is null) return Results.BadRequest(new { error = "Slab update payload is required." });

            var geom = ParameterResolver.ParseObject(el.GeometryJson);
            var parms = ParameterResolver.ParseObject(el.ParametersJson);

            double? prevOff = parms["elevationOffsetIn"] is JsonValue pov && pov.TryGetValue<double>(out var pod) ? pod : 0.0;
            var prevBoundary = new List<Point2D>();
            if (geom["boundaryFt"] is JsonArray pba)
            {
                foreach (var n in pba.OfType<JsonObject>())
                {
                    if (n["x"] is JsonValue xv && xv.TryGetValue<double>(out var px) &&
                        n["y"] is JsonValue yv && yv.TryGetValue<double>(out var py))
                        prevBoundary.Add(new Point2D(px, py));
                }
            }

            if (update.BoundaryFt is { Count: > 0 and < 3 })
                return Results.BadRequest(new { error = "Slab boundary must contain at least 3 vertices." });

            var newOff = update.ElevationOffsetIn ?? prevOff;
            var newBoundary = update.BoundaryFt is { Count: >= 3 } ? update.BoundaryFt : prevBoundary;
            var summary = $"Slab '{el.Id}'{(string.IsNullOrWhiteSpace(update.RoomName) ? "" : $" ({update.RoomName})")}: " +
                          $"offset {prevOff:0.##} in -> {newOff:0.##} in, boundary {prevBoundary.Count} -> {newBoundary.Count} pts.";

            if (!update.Confirmed)
            {
                return Results.Ok(new RoomSlabUpdateResult
                {
                    Ok = true,
                    ElementId = el.Id,
                    Summary = summary + " Confirm to apply in both Revit and Beamforge.",
                    PreviousOffsetIn = prevOff,
                    NewOffsetIn = newOff,
                    PreviousBoundaryFt = prevBoundary,
                    NewBoundaryFt = newBoundary,
                    RequiresConfirmation = true,
                    AppliedToRevit = false
                });
            }

            if (update.ElevationOffsetIn.HasValue) parms["elevationOffsetIn"] = update.ElevationOffsetIn.Value;
            if (update.ThicknessIn.HasValue && update.ThicknessIn.Value > 0) parms["thicknessIn"] = update.ThicknessIn.Value;
            if (!string.IsNullOrWhiteSpace(update.RoomName)) parms["roomName"] = update.RoomName;
            if (update.BoundaryFt is { Count: >= 3 })
            {
                var arr = new JsonArray();
                foreach (var pt in update.BoundaryFt)
                    arr.Add(new JsonObject { ["x"] = pt.X, ["y"] = pt.Y });
                geom["boundaryFt"] = arr;
            }

            var updatedEl = new ElementRecord
            {
                Id = el.Id,
                ProjectId = el.ProjectId,
                FloorId = el.FloorId,
                BfCode = el.BfCode,
                Category = el.Category,
                FamilyName = string.IsNullOrWhiteSpace(update.TargetFamilyName) ? el.FamilyName : update.TargetFamilyName,
                TypeName = string.IsNullOrWhiteSpace(update.TargetTypeName) ? el.TypeName : update.TargetTypeName,
                GeometryJson = geom.ToJsonString(),
                ParametersJson = parms.ToJsonString(),
                RevitUniqueId = el.RevitUniqueId,
                RevitElementId = el.RevitElementId,
                Status = "updated"
            };
            ctx.Repo.UpsertElement(updatedEl);

            var patch = new VisibilityActionPatch
            {
                Prompt = summary,
                Scope = "active_view",
                RequiresConfirmation = true,
                Summary = summary,
                Actions =
                [
                    new VisibilityActionItem
                    {
                        Action = update.BoundaryFt is { Count: >= 3 } ? "update_slab_boundary" : "set_slab_offset",
                        Scope = "active_view",
                        Categories = ["slabs"],
                        TargetBfIds = [el.Id],
                        RoomKeyword = update.RoomName,
                        ElevationOffsetIn = newOff,
                        BoundaryFt = update.BoundaryFt is { Count: >= 3 } ? update.BoundaryFt : null,
                        TargetFamilyName = update.TargetFamilyName,
                        TargetTypeName = update.TargetTypeName,
                        Description = summary
                    }
                ]
            };

            bool appliedRevit = false;
            string? revitErr = null;
            var bridgeRes = await ctx.Bridge.ApplyVisibilityPatchAsync(patch, ct);
            if (bridgeRes.Ok) appliedRevit = true;
            else revitErr = bridgeRes.Error;

            return Results.Ok(new RoomSlabUpdateResult
            {
                Ok = true,
                ElementId = el.Id,
                Summary = appliedRevit ? summary + " Updated in BOTH Beamforge and Revit." : summary + $" Saved in Beamforge (Revit bridge offline/note: {revitErr}).",
                PreviousOffsetIn = prevOff,
                NewOffsetIn = newOff,
                PreviousBoundaryFt = prevBoundary,
                NewBoundaryFt = newBoundary,
                RequiresConfirmation = false,
                AppliedToRevit = appliedRevit,
                Error = revitErr
            });
        });

        // --- Brand-New-Device Portable Guides & Generalized Phase 3 Validator ---
        api.MapGet("/guides/summary", (BeamforgeAppContext ctx) => Results.Ok(ctx.Guides.Summary));

        api.MapGet("/guides/digest", (BeamforgeAppContext ctx) => Results.Ok(new
        {
            loaded = ctx.Guides.Summary.Loaded,
            schemaVersion = ctx.Guides.Summary.SchemaVersion,
            digest = ctx.Guides.BuildPromptDigest()
        }));

        api.MapGet("/guides/calibration-formula", (double? measuredPx, double? knownFeet) =>
        {
            if (!measuredPx.HasValue || !knownFeet.HasValue)
                return Results.Ok(new { calibrated = false, formula = "pixelsPerFoot = measuredPx / knownFeet", note = "Supply explicit measuredPx and knownFeet; Beamforge never invents silent scale defaults." });
            var (ok, ppf, err) = AutonomousGuideLoader.ComputeExplicitCalibration(measuredPx.Value, knownFeet.Value);
            return ok
                ? Results.Ok(new { calibrated = true, measuredPx, knownFeet, pixelsPerFoot = ppf })
                : Results.BadRequest(new { calibrated = false, error = err });
        });

        api.MapPost("/floors/{floorId}/phase-validate", (string floorId, BeamforgeAppContext ctx) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found." });
            var elems = ctx.Repo.ListElementsForFloor(floorId);
            var report = ctx.Guides.RunPhaseValidationGate(floor, elems);
            return Results.Ok(report);
        });

        // --- Six-Agent Parallel Mode (Agents 1-5 plan in parallel, Validator gate, serial Revit build) ---
        api.MapGet("/projects/{projectId}/documentation/setup", (string projectId, BeamforgeAppContext ctx) =>
        {
            var proj = ctx.Repo.GetProject(projectId);
            if (proj is null) return Results.NotFound(new { error = "Project not found." });
            return Results.Ok(ctx.SixAgentStore.GetDocumentationSetup(projectId));
        });

        api.MapPut("/projects/{projectId}/documentation/setup", async (string projectId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var proj = ctx.Repo.GetProject(projectId);
            if (proj is null) return Results.NotFound(new { error = "Project not found." });
            var setup = await JsonSerializer.DeserializeAsync<DocumentationSetupConfig>(req.Body, JsonDefaults.Options, ct);
            if (setup is null) return Results.BadRequest(new { error = "Documentation setup payload is required." });
            // Keep existing Phase2Enabled state (false until explicit phase2/unlock or BEAMFORGE_PHASE2_ENABLED=true)
            var current = ctx.SixAgentStore.GetDocumentationSetup(projectId);
            setup.Phase2Enabled = current.Phase2Enabled || ctx.Env.Phase2Enabled;
            var saved = ctx.SixAgentStore.SaveDocumentationSetup(projectId, setup);
            return Results.Ok(saved);
        });

        api.MapPost("/projects/{projectId}/phase2/unlock", async (string projectId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var proj = ctx.Repo.GetProject(projectId);
            if (proj is null) return Results.NotFound(new { error = "Project not found." });
            string rawBody;
            using (var sr = new StreamReader(req.Body))
                rawBody = await sr.ReadToEndAsync(ct);
            var body = string.IsNullOrWhiteSpace(rawBody) ? null : JsonNode.Parse(rawBody) as JsonObject;
            bool enable = body?["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var eb) ? eb : true;

            var setup = ctx.SixAgentStore.GetDocumentationSetup(projectId);
            setup.Phase2Enabled = enable;
            setup.UserConfirmed = true;
            var saved = ctx.SixAgentStore.SaveDocumentationSetup(projectId, setup);

            bool synth = body?["synthesizeFloors"] is JsonValue sv && sv.TryGetValue<bool>(out var sb) ? sb : true;
            var updatedFloors = new List<object>();
            if (enable && synth)
            {
                var floors = ctx.Repo.ListFloors(projectId).OrderBy(f => f.LevelElevationFt).ToList();
                var floorPts = new List<List<Point2D>>();
                foreach (var f in floors)
                {
                    var fe = ctx.Repo.ListElementsForFloor(f.Id);
                    var pts = new List<Point2D>();
                    foreach (var el in fe.Where(e => e.Category.Equals("wall", StringComparison.OrdinalIgnoreCase) && e.BfCode.StartsWith("W1", StringComparison.OrdinalIgnoreCase)))
                    {
                        try
                        {
                            var g = JsonNode.Parse(el.GeometryJson);
                            var s = g?["startFt"]; var en = g?["endFt"];
                            if (s is not null && en is not null)
                            {
                                pts.Add(new Point2D(s["x"]!.GetValue<double>(), s["y"]!.GetValue<double>()));
                                pts.Add(new Point2D(en["x"]!.GetValue<double>(), en["y"]!.GetValue<double>()));
                            }
                        }
                        catch { }
                    }
                    floorPts.Add(pts);
                }

                for (int fi = 0; fi < floors.Count; fi++)
                {
                    var flr = floors[fi];
                    var existingElems = ctx.Repo.ListElementsForFloor(flr.Id);
                    var baseOnly = existingElems.Where(e => !e.Id.Contains("-P2-", StringComparison.OrdinalIgnoreCase)).ToList();
                    bool isTop = fi == floors.Count - 1;
                    var upperPoly = (fi + 1 < floorPts.Count) ? floorPts[fi + 1] : null;
                    var p2Res = ArchitecturePhase2Synthesizer.Synthesize(
                        projectId, flr, baseOnly, upperFloorPolyFt: upperPoly, isTopFloor: isTop);
                    var merged = baseOnly.Concat(p2Res.AddedElements).ToList();
                    ctx.Repo.ReplaceFloorElementsFromDraft(projectId, flr.Id, merged);

                    var verifiedIds = merged.Where(e => !string.IsNullOrWhiteSpace(e.RevitUniqueId)).Select(e => e.Id).ToList();
                    var snap = await ctx.SixAgents.PlanParallelAsync(proj, flr, merged, intakeConfirmed: true, docSetup: saved, verifiedRevitBfIds: verifiedIds, maxParallelProviderSlots: 2, ct: ct);
                    ctx.SixAgentStore.SaveRun(snap);
                    updatedFloors.Add(new { floorId = flr.Id, floorName = flr.Name, addedCount = p2Res.AddedElements.Count, summary = p2Res.Summary, plannedCount = snap.TotalPlannedCount });
                }
            }

            return Results.Ok(new { ok = true, projectId, phase2Enabled = saved.Phase2Enabled, setup = saved, floors = updatedFloors });
        });

        api.MapPost("/projects/{projectId}/documentation/run", async (string projectId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var proj = ctx.Repo.GetProject(projectId);
            if (proj is null) return Results.NotFound(new { error = "Project not found." });
            var setup = ctx.SixAgentStore.GetDocumentationSetup(projectId);
            string rawBody;
            using (var sr = new StreamReader(req.Body))
                rawBody = await sr.ReadToEndAsync(ct);
            var body = string.IsNullOrWhiteSpace(rawBody) ? null : JsonNode.Parse(rawBody) as JsonObject;
            bool forceUnlock = body?["unlockPhase2"] is JsonValue uv && uv.TryGetValue<bool>(out var ub) && ub;

            if (!setup.Phase2Enabled && !ctx.Env.Phase2Enabled && !forceUnlock)
            {
                return Results.Conflict(new
                {
                    ok = false,
                    phaseStatus = "deferred-phase-2",
                    error = "Documentation 02 Run / 03 Update (incl. aluminium schedule sheet creation) are locked in deferred-phase-2 until Phase 2 is explicitly opened."
                });
            }

            if (forceUnlock && !setup.Phase2Enabled)
            {
                setup.Phase2Enabled = true;
                setup.UserConfirmed = true;
                ctx.SixAgentStore.SaveDocumentationSetup(projectId, setup);
            }

            var (ok, json, err) = await ctx.Bridge.RunDocumentationAsync(
                new { projectId, titleBlockName = setup.TitleBlockName, sheetSize = setup.SheetSize }, ct);
            if (!ok)
                return Results.UnprocessableEntity(new { ok = false, phaseStatus = "phase-2-active", error = err ?? "Revit documentation run failed." });

            JsonNode? parsed = null;
            try { parsed = JsonNode.Parse(json); } catch { }
            int verifiedSheets = parsed?["totalSheets"]?.GetValue<int>() ?? 0;
            foreach (var flr in ctx.Repo.ListFloors(projectId))
            {
                var snap = ctx.SixAgentStore.GetLatestForFloor(flr.Id);
                var docAgent = snap?.Agents.FirstOrDefault(a => a.AgentId == SixAgentIds.Documentation);
                if (snap is not null && docAgent is not null)
                {
                    docAgent.PhaseScope = "phase-2";
                    docAgent.VerifiedPlacedCount = verifiedSheets;
                    docAgent.Note = $"Phase 2 Documentation built: {verifiedSheets} sheet(s), {parsed?["totalSchedules"]?.GetValue<int>() ?? 0} schedule(s), {parsed?["verifiedAluminiumCount"]?.GetValue<int>() ?? 0} verified aluminium item(s).";
                    SixAgentPlanner.RecomputeGatesAndTotals(snap);
                    ctx.SixAgentStore.SaveRun(snap);
                }
            }

            return Results.Ok(new { ok = true, phaseStatus = "phase-2-active", documentation = parsed });
        });

        api.MapGet("/projects/{projectId}/documentation/schedules.csv", async (string projectId, string? kind, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var proj = ctx.Repo.GetProject(projectId);
            if (proj is null) return Results.NotFound(new { error = "Project not found." });
            var fileName = (kind ?? "elements").ToLowerInvariant() switch
            {
                "aluminium" or "alum" => "aluminium_items.csv",
                "beams" or "framing" => "beams_readback.csv",
                _ => "elements_readback.csv"
            };
            var csvPath = Path.Combine(ctx.Env.DataDir, "exports", projectId, fileName);
            if (!File.Exists(csvPath))
                return Results.NotFound(new { error = $"Exported CSV '{fileName}' not found. Run Documentation 02 Run first." });
            var content = await File.ReadAllTextAsync(csvPath, ct);
            return Results.Text(content, "text/csv");
        });

        // --- Public Site Context APIs (curated 4 providers, feature-flagged OFF by default) ---
        api.MapGet("/public-apis/registry", (BeamforgeAppContext ctx) =>
        {
            var svc = new Beamforge.Core.Site.PublicSiteApiService(Path.Combine(ctx.Env.RootDirectory, "config", "public-apis.json"));
            return Results.Ok(svc.Registry);
        });

        api.MapPost("/public-apis/{providerId}/query", async (string providerId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var svc = new Beamforge.Core.Site.PublicSiteApiService(Path.Combine(ctx.Env.RootDirectory, "config", "public-apis.json"));
            string rawBody;
            using (var sr = new StreamReader(req.Body))
                rawBody = await sr.ReadToEndAsync(ct);
            var body = string.IsNullOrWhiteSpace(rawBody) ? null : JsonNode.Parse(rawBody) as JsonObject;
            double? lat = body?["latitude"] is JsonValue lv && lv.TryGetValue<double>(out var ld) ? ld : null;
            double? lon = body?["longitude"] is JsonValue ln && ln.TryGetValue<double>(out var lnd) ? lnd : null;
            string? addr = body?["address"]?.GetValue<string>();
            bool consent = body?["userConsent"] is JsonValue cv && cv.TryGetValue<bool>(out var cb) && cb;
            var res = await svc.QueryAsync(providerId, lat, lon, addr, consent, overrideEnabledForTest: false, ct);
            if (!res.Ok && res.SkippedWithQaNote)
                return Results.Conflict(res);
            return Results.Ok(res);
        });

        api.MapPost("/projects/{projectId}/qa/base-points", async (string projectId, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var proj = ctx.Repo.GetProject(projectId);
            if (proj is null) return Results.NotFound(new { error = "Project not found." });
            var (ok, json, err) = await ctx.Bridge.PostQaAsync("base-points", new { projectId }, ct);
            if (!ok) return Results.UnprocessableEntity(new { ok = false, error = err ?? "Base point read failed." });
            JsonNode? parsed = null;
            try { parsed = JsonNode.Parse(json); } catch { }
            return Results.Ok(parsed ?? JsonNode.Parse("{}"));
        });

        api.MapPost("/projects/{projectId}/qa/filters-and-views", async (string projectId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var proj = ctx.Repo.GetProject(projectId);
            if (proj is null) return Results.NotFound(new { error = "Project not found." });
            string rawBody;
            using (var sr = new StreamReader(req.Body))
                rawBody = await sr.ReadToEndAsync(ct);
            object payload = string.IsNullOrWhiteSpace(rawBody)
                ? new { projectId }
                : (JsonNode.Parse(rawBody) as JsonObject ?? new JsonObject());
            var (ok, json, err) = await ctx.Bridge.PostQaAsync("filters-and-views", payload, ct);
            if (!ok) return Results.UnprocessableEntity(new { ok = false, error = err ?? "QA filters/views apply failed.", raw = json });
            JsonNode? parsed = null;
            try { parsed = JsonNode.Parse(json); } catch { }
            return Results.Ok(parsed ?? JsonNode.Parse("{}"));
        });

        api.MapPost("/projects/{projectId}/qa/revision-clouds", async (string projectId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var proj = ctx.Repo.GetProject(projectId);
            if (proj is null) return Results.NotFound(new { error = "Project not found." });
            string rawBody;
            using (var sr = new StreamReader(req.Body))
                rawBody = await sr.ReadToEndAsync(ct);
            object payload = string.IsNullOrWhiteSpace(rawBody)
                ? new { projectId, issues = Array.Empty<object>() }
                : (JsonNode.Parse(rawBody) as JsonObject ?? new JsonObject());
            var (ok, json, err) = await ctx.Bridge.PostQaAsync("revision-clouds", payload, ct);
            if (!ok) return Results.UnprocessableEntity(new { ok = false, error = err ?? "QA revision clouds failed.", raw = json });
            JsonNode? parsed = null;
            try { parsed = JsonNode.Parse(json); } catch { }
            return Results.Ok(parsed ?? JsonNode.Parse("{}"));
        });

        // --- Offline constructability / clash check (zero AI, never invents geometry) ---
        api.MapPost("/floors/{floorId}/constructability", async (string floorId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { ok = false, error = "Floor not found." });
            string rawBody;
            using (var sr = new StreamReader(req.Body))
                rawBody = await sr.ReadToEndAsync(ct);
            var body = string.IsNullOrWhiteSpace(rawBody) ? null : JsonNode.Parse(rawBody) as JsonObject;
            var elements = ctx.Repo.ListElementsForFloor(floorId);
            var extraction = BuildQaExtractionFromElements(floor, elements);
            bool requireMep = ReadBoolValue(body, "requireMepData", true);
            bool requireEquipment = ReadBoolValue(body, "requireEquipmentData", true);
            double floorHeightFt = ReadNumberValue(body, "floorHeightFt") is double fh && fh > 0 ? fh : floor.FloorHeightFt;
            var report = ConstructabilityChecker.Check(
                extraction, floorHeightFt,
                ParseMepInputs(body), ParseEquipmentInputs(body),
                requireMep, requireEquipment);
            int planned = elements.Count;
            int verified = elements.Count(e => !string.IsNullOrWhiteSpace(e.RevitUniqueId));
            var snap = ctx.SixAgentStore.GetLatestForFloor(floorId);
            int lastNew = snap?.NewElementsLastBuild ?? 0;
            var issuesOut = report.Issues.Select(i => new
            {
                key = i.Key,
                category = i.Category,
                elementBfId = i.ElementBfId,
                severity = i.Severity,
                problemText = i.ProblemText,
                revisionCloudNote = i.RevisionCloudNote,
                sectionRef = i.SectionRef,
                x = i.XFt,
                y = i.YFt,
                xFt = i.XFt,
                yFt = i.YFt,
                padFt = i.PadFt
            }).ToList();
            var result = new
            {
                ok = true,
                floorId,
                floorName = floor.Name,
                passed = report.Passed,
                issues = issuesOut,
                missingInfo = report.MissingInfo,
                counters = new
                {
                    planned,
                    verified,
                    derived = report.CheckedOpenings + report.CheckedMep + report.CheckedEquipment,
                    @new = lastNew
                },
                checkedChecks = new
                {
                    openings = report.CheckedOpenings,
                    mep = report.CheckedMep,
                    equipment = report.CheckedEquipment
                },
                storedAt = DateTimeOffset.UtcNow.ToString("o")
            };
            ctx.Repo.SetSetting($"constructability.{floorId}", result);
            return Results.Ok(result);
        });

        api.MapGet("/floors/{floorId}/constructability/latest", (string floorId, BeamforgeAppContext ctx) =>
        {
            var raw = ctx.Repo.GetSettingJson($"constructability.{floorId}");
            if (string.IsNullOrWhiteSpace(raw))
                return Results.NotFound(new { ok = false, error = "No constructability report stored for this floor yet." });
            try { return Results.Ok(JsonNode.Parse(raw)); }
            catch { return Results.Ok(new { ok = false, error = "Stored constructability report is unreadable." }); }
        });

        // --- Overlay diff heatmap (planned vs verified vs QA issues on the underlay grid) ---
        api.MapGet("/floors/{floorId}/overlay-diff", (string floorId, BeamforgeAppContext ctx) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { ok = false, error = "Floor not found." });
            var cal = ctx.Repo.GetFloorCalibration(floorId);
            int imgW = cal is not null && cal.ImageWPx > 0 ? cal.ImageWPx : 709;
            int imgH = cal is not null && cal.ImageHPx > 0 ? cal.ImageHPx : 1050;
            const int cols = 16, rows = 20;
            var states = new string?[cols, rows];
            void MarkCell(double wx, double wy, string state)
            {
                double px, py;
                if (cal is not null && cal.PixelsPerFoot > 0)
                {
                    px = cal.OriginXPx + wx * cal.PixelsPerFoot;
                    py = cal.OriginYPx + wy * cal.PixelsPerFoot;
                }
                else { px = wx; py = wy; }
                int cx = (int)Math.Floor(px / imgW * cols);
                int cy = (int)Math.Floor(py / imgH * rows);
                if (cx < 0 || cy < 0 || cx >= cols || cy >= rows) return;
                int Rank(string? s) => s == "issue" ? 3 : (s == "verified" ? 2 : (s == "planned" ? 1 : 0));
                if (Rank(state) > Rank(states[cx, cy])) states[cx, cy] = state;
            }
            var elements = ctx.Repo.ListElementsForFloor(floorId);
            int plannedWalls = 0, verifiedWalls = 0;
            foreach (var el in elements)
            {
                var cat = (el.Category ?? "").Trim().ToLowerInvariant();
                if (cat != "wall" && cat != "column") continue;
                bool verified = !string.IsNullOrWhiteSpace(el.RevitUniqueId);
                if (cat == "wall") { if (verified) verifiedWalls++; else plannedWalls++; }
                var g = ParseJsonObjectOrEmpty(el.GeometryJson);
                string state = verified ? "verified" : "planned";
                if (cat == "wall")
                {
                    var s = ReadPoint2D(g, "startFt");
                    var e = ReadPoint2D(g, "endFt");
                    if (s is null || e is null) continue;
                    for (int i = 0; i <= 24; i++)
                    {
                        double t = i / 24.0;
                        MarkCell(s.X + (e.X - s.X) * t, s.Y + (e.Y - s.Y) * t, state);
                    }
                }
                else
                {
                    var c = ReadPoint2D(g, "centerFt");
                    if (c is not null) MarkCell(c.X, c.Y, state);
                }
            }
            int issueCells = 0;
            var reportRaw = ctx.Repo.GetSettingJson($"constructability.{floorId}");
            if (!string.IsNullOrWhiteSpace(reportRaw))
            {
                try
                {
                    var rep = JsonNode.Parse(reportRaw) as JsonObject;
                    if (rep?["issues"] is JsonArray issueArr)
                    {
                        foreach (var it in issueArr.OfType<JsonObject>())
                        {
                            var x = ReadNumberValue(it, "x") ?? 0.0;
                            var y = ReadNumberValue(it, "y") ?? 0.0;
                            MarkCell(x, y, "issue");
                        }
                    }
                }
                catch { }
            }
            var cells = new List<object>();
            int cIssue = 0, cVerified = 0, cPlanned = 0;
            for (int cy = 0; cy < rows; cy++)
            {
                for (int cx = 0; cx < cols; cx++)
                {
                    var st = states[cx, cy] ?? "none";
                    if (st == "issue") { cIssue++; issueCells++; }
                    else if (st == "verified") cVerified++;
                    else if (st == "planned") cPlanned++;
                    cells.Add(new { col = cx, row = cy, state = st });
                }
            }
            return Results.Ok(new
            {
                ok = true,
                floorId,
                imageWPx = imgW,
                imageHPx = imgH,
                pixelsPerFoot = cal?.PixelsPerFoot ?? 0.0,
                originXPx = cal?.OriginXPx ?? 0.0,
                originYPx = cal?.OriginYPx ?? 0.0,
                calibrated = cal is not null && cal.PixelsPerFoot > 0,
                cols,
                rows,
                cells,
                counts = new { issues = cIssue, verified = cVerified, planned = cPlanned, issuePoints = issueCells, plannedWalls, verifiedWalls },
                legend = new
                {
                    issue = "Red = QA issue / clash location",
                    verified = "Green = built and BF_ID verified",
                    planned = "Amber = planned only (not yet built)",
                    none = "Grey = no extracted element in this cell"
                }
            });
        });

        api.MapPost("/projects/{projectId}/environment/run", async (string projectId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var proj = ctx.Repo.GetProject(projectId);
            if (proj is null) return Results.NotFound(new { error = "Project not found." });
            var setup = ctx.SixAgentStore.GetDocumentationSetup(projectId);
            string rawBody;
            using (var sr = new StreamReader(req.Body))
                rawBody = await sr.ReadToEndAsync(ct);
            var body = string.IsNullOrWhiteSpace(rawBody) ? null : JsonNode.Parse(rawBody) as JsonObject;
            bool forceUnlock = body?["unlockPhase2"] is JsonValue uv && uv.TryGetValue<bool>(out var ub) && ub;
            if (!setup.Phase2Enabled && !ctx.Env.Phase2Enabled && !forceUnlock)
            {
                return Results.Conflict(new
                {
                    ok = false,
                    phaseStatus = "deferred-phase-2",
                    error = "Site & Environment layer is Phase 2 only; unlock Phase 2 explicitly before running."
                });
            }

            // Compute building envelope bounds from project's built floors (never hardcoded!)
            var floors = ctx.Repo.ListFloors(projectId);
            double minX = 0, minY = 0, maxX = 40, maxY = 30;
            bool hasBounds = false;
            int structPlanned = 0, structVerified = 0;
            foreach (var flr in floors)
            {
                var els = ctx.Repo.ListElementsForFloor(flr.Id);
                structPlanned += els.Count;
                structVerified += els.Count(e => !string.IsNullOrWhiteSpace(e.RevitUniqueId));
                foreach (var el in els)
                {
                    if (string.IsNullOrWhiteSpace(el.GeometryJson)) continue;
                    try
                    {
                        var gj = JsonNode.Parse(el.GeometryJson) as JsonObject;
                        if (gj is null) continue;
                        foreach (var key in new[] { "startFt", "endFt", "centerFt" })
                        {
                            if (gj[key] is JsonObject pt &&
                                pt["x"] is JsonValue xv && xv.TryGetValue<double>(out var x) &&
                                pt["y"] is JsonValue yv && yv.TryGetValue<double>(out var y))
                            {
                                if (!hasBounds) { minX = maxX = x; minY = maxY = y; hasBounds = true; }
                                else { minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); }
                            }
                        }
                    }
                    catch { }
                }
            }

            var ocrLines = body?["ocrLines"]?.AsArray()?
                .Select(x => x?.GetValue<string>() ?? "")
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .ToList() ?? [];
            bool includeCtx = body?["includeContextEntourage"] is JsonValue icv && icv.TryGetValue<bool>(out var icb) ? icb : true;
            double? tn = body?["trueNorthAngleDeg"] is JsonValue tnv && tnv.TryGetValue<double>(out var tnd) ? tnd : null;

            var plan = SiteEnvironmentSynthesizer.SynthesizeFromPdfEvidence(
                projectId, ocrLines, minX, minY, maxX, maxY,
                groundElevFt: 0.0, upperElevFt: 9.8425, roofElevFt: 19.685,
                trueNorthDeg: tn, includeContextEntourage: includeCtx);

            var bridgePayload = new
            {
                projectId,
                plannedCount = plan.PlannedCount,
                propAnchorXFt = minX - 24.0,
                propAnchorYFt = minY - 24.0,
                topoPointsFt = plan.TopoPointsFt.Select(p => new { xFt = p.XFt, yFt = p.YFt, zFt = p.ZFt }).ToList(),
                propertyBearings = plan.PropertyBearings,
                elements = plan.Elements,
                qaIssues = plan.QaIssues,
            };

            var (ok, json, err) = await ctx.Bridge.RunEnvironmentAsync(bridgePayload, ct);
            if (!ok)
                return Results.UnprocessableEntity(new { ok = false, error = err ?? "Environment run failed.", raw = json, planSummary = plan.SummaryNotes });

            JsonNode? parsed = null;
            try { parsed = JsonNode.Parse(json); } catch { }
            return Results.Ok(new
            {
                ok = true,
                phaseStatus = "phase-2-active",
                structurePlannedCount = structPlanned,
                structureVerifiedCount = structVerified,
                environmentPlannedCount = plan.PlannedCount,
                environmentVerifiedCount = parsed?["environmentVerifiedCount"]?.GetValue<int>() ?? 0,
                environmentNewCount = parsed?["environmentNewCount"]?.GetValue<int>() ?? 0,
                environmentSkippedCount = parsed?["environmentSkippedCount"]?.GetValue<int>() ?? 0,
                skippedWeakInputCount = plan.SkippedWeakInputCount,
                plantingScheduleCount = plan.PlantingSchedule.Count,
                propertyBearingCount = plan.PropertyBearings.Count,
                summaryNotes = plan.SummaryNotes,
                qaIssues = plan.QaIssues,
                revitResult = parsed
            });
        });

        api.MapGet("/floors/{floorId}/agents/latest", (string floorId, BeamforgeAppContext ctx) =>
        {
            var snap = ctx.SixAgentStore.GetLatestForFloor(floorId);
            return snap is null ? Results.NotFound(new { error = "No 6-agent run found for this floor yet." }) : Results.Ok(snap);
        });

        api.MapPost("/floors/{floorId}/agents/plan", async (string floorId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found." });
            var project = ctx.Repo.GetProject(floor.ProjectId)!;

            string rawBody;
            using (var sr = new StreamReader(req.Body))
                rawBody = await sr.ReadToEndAsync(ct);
            var body = string.IsNullOrWhiteSpace(rawBody) ? null : JsonNode.Parse(rawBody) as JsonObject;
            bool intakeConfirmed = body?["intakeConfirmed"] is JsonValue ic && ic.TryGetValue<bool>(out var ib) && ib;
            var hints = body?["intakeTextHints"]?.AsArray()?
                .Select(x => x?.GetValue<string>() ?? "")
                .Where(x => x.Length > 0).ToList() ?? [];

            var elems = ctx.Repo.ListElementsForFloor(floorId);
            var docSetup = ctx.SixAgentStore.GetDocumentationSetup(project.Id);
            var verifiedIds = elems.Where(e => !string.IsNullOrWhiteSpace(e.RevitUniqueId)).Select(e => e.Id).ToList();

            var snap = await ctx.SixAgents.PlanParallelAsync(
                project, floor, elems, intakeConfirmed, docSetup, hints, verifiedIds, maxParallelProviderSlots: 2, ct);
            ctx.SixAgentStore.SaveRun(snap);

            if (!intakeConfirmed)
                return Results.Conflict(new { error = "Intake page assignment confirmation is required before 6-agent planning.", run = snap });

            return Results.Ok(snap);
        });

        api.MapPost("/floors/{floorId}/agents/{agentId}/approve", (string floorId, string agentId, BeamforgeAppContext ctx) =>
        {
            var snap = ctx.SixAgentStore.GetLatestForFloor(floorId);
            if (snap is null) return Results.NotFound(new { error = "No 6-agent run found for this floor." });
            var target = snap.Agents.FirstOrDefault(a => a.AgentId.Equals(agentId, StringComparison.OrdinalIgnoreCase));
            if (target is null) return Results.NotFound(new { error = $"Agent '{agentId}' not found." });
            if (target.AgentId == SixAgentIds.Validator)
                return Results.BadRequest(new { error = "Validator agent is an automatic gate and cannot be manually overridden." });
            if (!snap.IntakeConfirmed)
                return Results.Conflict(new { error = "Confirm Intake page assignment first." });
            if (snap.ValidatorErrorCount > 0 && target.AgentId is SixAgentIds.Structure or SixAgentIds.Architecture)
                return Results.Conflict(new { error = $"Validator has {snap.ValidatorErrorCount} error(s). Fix errors before approving.", run = snap });

            target.Approved = true;
            target.ApprovedAtUtc = DateTimeOffset.UtcNow.ToString("O");
            SixAgentPlanner.RecomputeGatesAndTotals(snap);
            ctx.SixAgentStore.SaveRun(snap);
            return Results.Ok(snap);
        });

        api.MapPost("/floors/{floorId}/agents/approve-all", (string floorId, BeamforgeAppContext ctx) =>
        {
            var snap = ctx.SixAgentStore.GetLatestForFloor(floorId);
            if (snap is null) return Results.NotFound(new { error = "No 6-agent run found for this floor." });
            if (!snap.IntakeConfirmed)
                return Results.Conflict(new { error = "Confirm Intake page assignment first.", run = snap });
            if (snap.ValidatorErrorCount > 0)
                return Results.Conflict(new { error = $"Approve All disabled while Validator has {snap.ValidatorErrorCount} error(s).", run = snap });

            var now = DateTimeOffset.UtcNow.ToString("O");
            foreach (var a in snap.Agents.Where(x => x.AgentId is SixAgentIds.Intake or SixAgentIds.Structure or SixAgentIds.Architecture))
            {
                a.Approved = true;
                a.ApprovedAtUtc = now;
            }
            SixAgentPlanner.RecomputeGatesAndTotals(snap);
            ctx.SixAgentStore.SaveRun(snap);
            return Results.Ok(snap);
        });

        api.MapPost("/floors/{floorId}/agents/apply-serial", async (string floorId, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found." });
            var project = ctx.Repo.GetProject(floor.ProjectId)!;
            var snap = ctx.SixAgentStore.GetLatestForFloor(floorId);
            if (snap is null) return Results.NotFound(new { error = "No 6-agent run found for this floor." });
            SixAgentPlanner.RecomputeGatesAndTotals(snap);
            if (!snap.CanBuildSerially)
                return Results.Conflict(new { error = snap.BuildLockReason, run = snap });

            var allElems = ctx.Repo.ListElementsForFloor(floorId);
            var alreadyBuilt = allElems.Where(e => !string.IsNullOrWhiteSpace(e.RevitUniqueId))
                .Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Dispatch serially via single-threaded Revit bridge (reusing existing builder job path — zero duplicate logic!)
            var job = BuildJobFromElements("build_floor", floor, allElems, project.TemplateName, ctx, project);
            job.TransactionOrder = [.. SixAgentIds.LockedBuildPhaseOrder];
            job.CreateAnnotations = ctx.SixAgentStore.GetDocumentationSetup(project.Id).Phase2Enabled || ctx.Env.Phase2Enabled;
            var buildRes = await ctx.Bridge.SendJobAsync(job, ct);
            if (!buildRes.Ok)
                return Results.UnprocessableEntity(new { ok = false, error = buildRes.Errors.FirstOrDefault()?.Message ?? "Revit serial build failed.", bridge = buildRes, run = snap });

            // Refresh verified counts STRICTLY from Revit BF_ID read-back outcomes (never planned-only!)
            int newCount = 0;
            var verifiedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var oc in buildRes.Outcomes)
            {
                var status = (oc.Status ?? "").ToLowerInvariant();
                if (status is "new" or "built" or "created" or "updated" or "skipped" or "existing")
                {
                    if (!string.IsNullOrWhiteSpace(oc.RevitUniqueId) && !alreadyBuilt.Contains(oc.BfId) && status is "new" or "built" or "created")
                        newCount++;
                    if (!string.IsNullOrWhiteSpace(oc.RevitUniqueId))
                        verifiedIds.Add(oc.BfId);
                    var existingEl = allElems.FirstOrDefault(e => e.Id.Equals(oc.BfId, StringComparison.OrdinalIgnoreCase));
                    if (existingEl is not null)
                    {
                        existingEl.RevitUniqueId = oc.RevitUniqueId ?? existingEl.RevitUniqueId;
                        existingEl.RevitElementId = oc.RevitElementId ?? existingEl.RevitElementId;
                        existingEl.Status = "built";
                        ctx.Repo.UpsertElement(existingEl);
                    }
                }
            }

            // Refresh verified counts STRICTLY from Revit BF_ID read-back outcomes (never planned-only!)
            var refreshedElems = ctx.Repo.ListElementsForFloor(floorId);
            foreach (var a in snap.Agents)
            {
                if (a.AgentId == SixAgentIds.Structure)
                    a.VerifiedPlacedCount = refreshedElems.Count(e => verifiedIds.Contains(e.Id) && (e.Category.ToLowerInvariant() is "column" or "footing" or "foundation" or "beam" or "framing" or "slab" or "floor" or "grid" or "level"));
                else if (a.AgentId == SixAgentIds.Architecture)
                    a.VerifiedPlacedCount = refreshedElems.Count(e => verifiedIds.Contains(e.Id) && (e.Category.ToLowerInvariant() is "wall" or "door" or "window" or "opening" or "stair" or "room" or "furniture" or "fixture" or "roof" or "railing"));
                else if (a.AgentId == SixAgentIds.Mep)
                    a.VerifiedPlacedCount = refreshedElems.Count(e => verifiedIds.Contains(e.Id) && (e.Category.ToLowerInvariant() is "mep" or "fire" or "lighting" or "plumbing" or "electrical"));
            }
            snap.NewElementsLastBuild = newCount;
            snap.DisconnectedCount = 0; // Checked via read-back below if bridge reports missing
            var syncRes = await ctx.Bridge.SyncFloorAsync(floorId, buildRes.Outcomes.Where(o => !string.IsNullOrWhiteSpace(o.RevitUniqueId)).Select(o => o.RevitUniqueId!), ct);
            if (syncRes.Ok)
                snap.DisconnectedCount = syncRes.MissingUniqueIds.Count;
            SixAgentPlanner.RecomputeGatesAndTotals(snap);
            ctx.SixAgentStore.SaveRun(snap);

            return Results.Ok(new
            {
                ok = true,
                newElements = newCount,
                disconnectedCount = snap.DisconnectedCount,
                verifiedPlacedCount = snap.TotalVerifiedPlacedCount,
                plannedCount = snap.TotalPlannedCount,
                run = snap
            });
        });

        api.MapPost("/autorun/runs/{runId}/cancel", (string runId, BeamforgeAppContext ctx) =>
        {
            var snap = ctx.AutoRun.CancelRun(runId);
            return snap is null ? Results.NotFound(new { error = "Auto-run not found." }) : Results.Ok(snap);
        });

        api.MapPost("/autorun/runs/{runId}/resume", async (string runId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            bool retryFailedOnly = body?["retryFailedOnly"]?.GetValue<bool>() ?? false;
            var (ok, status, err, snap) = ctx.AutoRun.ResumeRun(runId, retryFailedOnly, path =>
            {
                using var fs = File.OpenRead(path);
                return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
            });
            return ok ? Results.Ok(snap) : Results.Json(new { error = err, run = snap }, statusCode: status);
        });

        // Token-protected multi-floor origin auto-alignment (locks Level 2+ onto Level 1 world origin (0,0))
        api.MapPost("/floors/{floorId}/auto-align", async (string floorId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            if (!HasValidBridgeToken(req, ctx.Env))
                return Results.Unauthorized();
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found." });
            var project = ctx.Repo.GetProject(floor.ProjectId);
            if (project is null) return Results.NotFound(new { error = "Project not found." });

            var body = await JsonNode.ParseAsync(req.Body, cancellationToken: ct) as JsonObject;
            var allFloors = ctx.Repo.ListFloors(project.Id).OrderBy(f => f.LevelElevationFt).ThenBy(f => f.SortOrder).ToList();
            var refFloor = allFloors.FirstOrDefault(f => f.Id != floor.Id && f.LevelElevationFt < floor.LevelElevationFt)
                           ?? allFloors.FirstOrDefault(f => f.Id != floor.Id);
            if (refFloor is null)
                return Results.BadRequest(new { error = "Need a reference Level 1 floor to align against." });

            var refCal = ctx.Repo.GetFloorCalibration(refFloor.Id);
            if (refCal is null)
                return Results.BadRequest(new { error = $"Reference floor '{refFloor.Name}' is not calibrated yet." });

            var refImgPath = body?["referenceImageBfpx"]?.GetValue<string>();
            var tgtImgPath = body?["targetImageBfpx"]?.GetValue<string>();
            string? tmpAlignDir = null;
            try
            {
                if (string.IsNullOrWhiteSpace(refImgPath) || string.IsNullOrWhiteSpace(tgtImgPath))
                {
                    static bool IsRasterPlan(PlanFileRecord p)
                    {
                        if (p.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                            !p.MimeType.Equals("image/vnd.dxf", StringComparison.OrdinalIgnoreCase))
                            return true;
                        var ext = Path.GetExtension(p.OriginalName).ToLowerInvariant();
                        return ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp";
                    }
                    var refPlan = ctx.Repo.ListPlanFilesForFloor(refFloor.Id).LastOrDefault(IsRasterPlan);
                    var tgtPlan = ctx.Repo.ListPlanFilesForFloor(floor.Id).LastOrDefault(IsRasterPlan);
                    if (refPlan is null || tgtPlan is null)
                        return Results.BadRequest(new { error = "Upload raster floor-plan images for both Level 1 and this floor first before running Auto-Align." });

                    var refBlob = ctx.Blobs.ResolveFullPath(refPlan.BlobPath);
                    var tgtBlob = ctx.Blobs.ResolveFullPath(tgtPlan.BlobPath);
                    var scriptPath = ResolvePixelHelperScript(ctx.Env.RootDirectory);
                    if (scriptPath is null)
                        return Results.Problem("Missing pixel helper script: scripts/plan_pixels_ocr.ps1. Run BeamforgeSetup.exe --repair.", statusCode: 500);

                    tmpAlignDir = Path.Combine(Path.GetTempPath(), $"bf_align_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(tmpAlignDir);
                    refImgPath = Path.Combine(tmpAlignDir, "ref.bfpx");
                    tgtImgPath = Path.Combine(tmpAlignDir, "tgt.bfpx");
                    var refOcr = Path.Combine(tmpAlignDir, "ref.json");
                    var tgtOcr = Path.Combine(tmpAlignDir, "tgt.json");

                    static void DumpBfpx(string ps1, string img, string outPix, string outOcr)
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo("powershell",
                            $"-NoProfile -ExecutionPolicy Bypass -File \"{ps1}\" -ImagePath \"{img}\" -OutPixels \"{outPix}\" -OutOcrJson \"{outOcr}\"")
                        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                        using var proc = System.Diagnostics.Process.Start(psi)
                            ?? throw new InvalidOperationException("Failed to launch plan_pixels_ocr.ps1");
                        proc.WaitForExit(30000);
                        if (proc.ExitCode != 0)
                            throw new InvalidOperationException($"plan_pixels_ocr.ps1 failed ({proc.ExitCode}): {proc.StandardError.ReadToEnd()}");
                    }

                    DumpBfpx(scriptPath, refBlob, refImgPath, refOcr);
                    DumpBfpx(scriptPath, tgtBlob, tgtImgPath, tgtOcr);
                }

                if (!File.Exists(refImgPath) || !File.Exists(tgtImgPath))
                    return Results.NotFound(new { error = "Reference or target BFPX image not found." });

                var aligned = PlanOriginAligner.AlignToReference(
                    RgbImage.LoadBfpx(refImgPath),
                    refCal.OriginXPx,
                    refCal.OriginYPx,
                    refCal.PixelsPerFoot,
                    RgbImage.LoadBfpx(tgtImgPath));

                var toSave = new FloorCalibrationRecord
                {
                    FloorId = floor.Id,
                    PixelsPerFoot = aligned.PixelsPerFoot,
                    OriginXPx = aligned.OriginXPx,
                    OriginYPx = aligned.OriginYPx,
                    ImageWPx = aligned.ImageWidthPx,
                    ImageHPx = aligned.ImageHeightPx,
                    RotationDeg = 0.0,
                    Source = "auto-align-to-level1",
                    Confirmed = true,
                    UpdatedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss")
                };
                ctx.Repo.SaveFloorCalibration(toSave);
                var saved = ctx.Repo.GetFloorCalibration(floor.Id);
                return Results.Ok(new { aligned, calibration = saved, summary = aligned.Summary });
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = $"Auto-align failed: {ex.Message}" }, statusCode: 422);
            }
            finally
            {
                if (tmpAlignDir is not null)
                {
                    try { Directory.Delete(tmpAlignDir, true); } catch { }
                }
            }
        });

        // Token-protected: extend ONLY exterior perimeter columns upward from the floor below.
        // Never copies internal/center columns, canopy posts, doors, or windows from the lower floor.
        api.MapPost("/floors/{floorId}/extend-columns-from-below", (string floorId, HttpRequest req, BeamforgeAppContext ctx) =>
        {
            if (!HasValidBridgeToken(req, ctx.Env))
                return Results.Unauthorized();
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found." });
            var lowerFloor = ctx.Repo.ListFloors(floor.ProjectId)
                .Where(f => f.LevelElevationFt < floor.LevelElevationFt - 0.1)
                .OrderByDescending(f => f.LevelElevationFt)
                .FirstOrDefault();
            if (lowerFloor is null)
                return Results.BadRequest(new { error = $"Floor '{floor.Name}' has no lower floor to extend exterior columns from." });

            FloorExtraction ToLiteExtraction(FloorRecord flr, List<ElementRecord> els)
            {
                var ext = new FloorExtraction { FloorName = flr.Name };
                foreach (var e in els)
                {
                    var g = ParameterResolver.ParseObject(e.GeometryJson);
                    var p = ParameterResolver.ParseObject(e.ParametersJson);
                    if (e.Category == "wall")
                    {
                        var s = g["startFt"]; var en = g["endFt"];
                        if (s is null || en is null) continue;
                        var kind = g["kind"]?.GetValue<string>() ?? (e.BfCode == "W1" ? "external" : "internal");
                        ext.Walls.Add(new ExtractedWall(
                            e.Id, e.BfCode, kind,
                            new(s["x"]?.GetValue<double>() ?? 0, s["y"]?.GetValue<double>() ?? 0),
                            new(en["x"]?.GetValue<double>() ?? 0, en["y"]?.GetValue<double>() ?? 0),
                            p["thicknessIn"]?.GetValue<double>() ?? 15.0,
                            p["heightFt"]?.GetValue<double>() ?? flr.FloorHeightFt,
                            kind == "external", e.TypeName, 0.95, "db"));
                    }
                    else if (e.Category == "column")
                    {
                        var c = g["centerFt"];
                        if (c is null) continue;
                        ext.Columns.Add(new ExtractedColumn(
                            e.Id, e.BfCode,
                            new(c["x"]?.GetValue<double>() ?? 0, c["y"]?.GetValue<double>() ?? 0),
                            p["widthIn"]?.GetValue<double>() ?? 15.0,
                            p["depthIn"]?.GetValue<double>() ?? 15.0,
                            p["heightFt"]?.GetValue<double>() ?? flr.FloorHeightFt,
                            0.95, "db"));
                    }
                    else if (e.Category is "door" or "window")
                    {
                        var c = g["centerFt"];
                        var hw = g["hostWallBfId"]?.GetValue<string>() ?? "";
                        if (c is null || string.IsNullOrWhiteSpace(hw)) continue;
                        ext.Openings.Add(new ExtractedOpening(
                            e.Id, e.BfCode, e.Category, e.Id, hw,
                            new(c["x"]?.GetValue<double>() ?? 0, c["y"]?.GetValue<double>() ?? 0),
                            p["widthIn"]?.GetValue<double>() ?? 36.0,
                            p["heightIn"]?.GetValue<double>() ?? 48.0,
                            p["sillIn"]?.GetValue<double>() ?? 36.0,
                            p["lintelIn"]?.GetValue<double>() ?? 84.0,
                            null, 0.95, "db"));
                    }
                }
                return ext;
            }

            var lowerEls = ctx.Repo.ListElementsForFloor(lowerFloor.Id);
            var upperEls = ctx.Repo.ListElementsForFloor(floor.Id);
            var report = PlanOriginAligner.ExtendExteriorColumnsForNextFloor(
                ToLiteExtraction(lowerFloor, lowerEls),
                ToLiteExtraction(floor, upperEls),
                floor.FloorHeightFt);

            if (report.ExtendedColumns.Count > 0)
            {
                var updated = new List<ElementRecord>(upperEls);
                foreach (var c in report.ExtendedColumns)
                {
                    updated.Add(new ElementRecord
                    {
                        Id = $"{floor.Id.Substring(Math.Max(0, floor.Id.Length - 4)).ToUpperInvariant()}-{c.BfId}",
                        ProjectId = floor.ProjectId,
                        FloorId = floor.Id,
                        BfCode = "C1",
                        Category = "column",
                        FamilyName = "Concrete-Rectangular-Column",
                        TypeName = $"C1-{(int)Math.Round(c.WidthIn)}x{(int)Math.Round(c.DepthIn)}",
                        GeometryJson = JsonSerializer.Serialize(new
                        {
                            centerFt = c.CenterFt,
                            baseElevationFt = floor.LevelElevationFt,
                            topElevationFt = floor.LevelElevationFt + floor.FloorHeightFt
                        }, JsonDefaults.Options),
                        ParametersJson = JsonSerializer.Serialize(new
                        {
                            widthIn = c.WidthIn,
                            depthIn = c.DepthIn,
                            heightFt = floor.FloorHeightFt,
                            confidence = c.Confidence,
                            evidence = c.Evidence
                        }, JsonDefaults.Options),
                        Status = "draft"
                    });
                }
                ctx.Repo.ReplaceFloorElementsFromDraft(floor.ProjectId, floor.Id, updated);
            }

            return Results.Ok(new
            {
                floorId = floor.Id,
                lowerFloorName = lowerFloor.Name,
                extendedExteriorCount = report.ExtendedExteriorCount,
                alreadyPresentCount = report.AlreadyPresentCount,
                skippedInternalOrCanopyCount = report.SkippedInternalOrCanopyCount,
                skippedLowerColumnIds = report.SkippedLowerColumnIds,
                keptUpperInternalCount = report.KeptUpperInternalCount,
                openingClearanceWarnings = report.OpeningClearanceWarnings,
                extendedColumns = report.ExtendedColumns.Select(c => new
                {
                    id = c.BfId,
                    bfCode = "C1",
                    category = "column",
                    familyName = "Concrete-Rectangular-Column",
                    typeName = $"C1-{(int)Math.Round(c.WidthIn)}x{(int)Math.Round(c.DepthIn)}",
                    geometry = new
                    {
                        centerFt = c.CenterFt,
                        baseElevationFt = floor.LevelElevationFt,
                        topElevationFt = floor.LevelElevationFt + floor.FloorHeightFt
                    },
                    parameters = new
                    {
                        widthIn = c.WidthIn,
                        depthIn = c.DepthIn,
                        heightFt = floor.FloorHeightFt,
                        confidence = c.Confidence,
                        evidence = c.Evidence
                    }
                }).ToList(),
                note = "Only exterior perimeter columns were extended upward. Internal columns and all doors/windows remain strictly from this floor's own plan."
            });
        });

        // Explicit Think-Before-Execute AI Pre-Flight Reasoning Gate (always thinks BEFORE any Revit transaction)
        api.MapPost("/floors/{floorId}/plan-before-build", async (string floorId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            if (!HasValidBridgeToken(req, ctx.Env))
                return Results.Unauthorized();
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found." });
            var elements = ctx.Repo.ListElementsForFloor(floorId);
            var cal = ctx.Repo.GetFloorCalibration(floorId);

            var thinking = new List<string>();
            var warnings = new List<string>();
            bool isUpper = floor.LevelElevationFt > 0.1;

            // Step 1: Calibration & Origin Verification
            if (cal is null)
            {
                warnings.Add($"Floor '{floor.Name}' has NO saved calibration — origin alignment cannot be guaranteed.");
                thinking.Add("1. [BLOCK] Missing calibration (originXPx, originYPx, pixelsPerFoot). Align floor before building.");
            }
            else
            {
                thinking.Add($"1. [OK] Calibration locked: origin=({cal.OriginXPx:0.##},{cal.OriginYPx:0.##}) px @ {cal.PixelsPerFoot:0.##} px/ft ({cal.ImageWPx}x{cal.ImageHPx} px).");
            }

            // Step 2: Upper-floor stacking & footing discipline
            var cols = elements.Where(e => e.Category == "column").ToList();
            var ftgs = elements.Where(e => e.Category == "footing").ToList();
            var walls = elements.Where(e => e.Category == "wall").ToList();
            var extWalls = walls.Where(e => (e.BfCode ?? "").Equals("W1", StringComparison.OrdinalIgnoreCase) || e.GeometryJson.Contains("\"external\"", StringComparison.OrdinalIgnoreCase)).ToList();
            var intWalls = walls.Where(e => !extWalls.Contains(e)).ToList();
            if (isUpper)
            {
                if (ftgs.Count > 0)
                {
                    warnings.Add($"Upper floor '{floor.Name}' (elev={floor.LevelElevationFt:0.#} ft) contains {ftgs.Count} footing(s) — upper floors must NOT have footings.");
                    thinking.Add($"2. [WARN] Found {ftgs.Count} illegal upper-floor footings on {floor.Name}; strip before execution.");
                }
                else
                {
                    thinking.Add($"2. [OK] Upper floor '{floor.Name}' @ {floor.LevelElevationFt:0.#} ft has 0 footings — columns stack flush to next level.");
                }
            }
            else
            {
                thinking.Add($"2. [OK] Ground floor '{floor.Name}' @ {floor.LevelElevationFt:0.#} ft: {cols.Count} columns, {ftgs.Count} footings.");
            }

            // Step 3: Load-path check vs lower floor (if exists)
            var lowerFloor = ctx.Repo.ListFloors(floor.ProjectId)
                .Where(f => f.LevelElevationFt < floor.LevelElevationFt - 0.1)
                .OrderByDescending(f => f.LevelElevationFt)
                .FirstOrDefault();
            if (isUpper && lowerFloor is not null)
            {
                var lowerEls = ctx.Repo.ListElementsForFloor(lowerFloor.Id);
                var lowerCols = lowerEls.Where(e => e.Category == "column").ToList();
                int stackedCount = 0;
                foreach (var c in cols)
                {
                    var cg = ParameterResolver.ParseObject(c.GeometryJson)["centerFt"];
                    if (cg is null) continue;
                    double cx = cg["x"]?.GetValue<double>() ?? 0, cy = cg["y"]?.GetValue<double>() ?? 0;
                    bool match = lowerCols.Any(lc =>
                    {
                        var lcg = ParameterResolver.ParseObject(lc.GeometryJson)["centerFt"];
                        if (lcg is null) return false;
                        double dx = cx - (lcg["x"]?.GetValue<double>() ?? 0);
                        double dy = cy - (lcg["y"]?.GetValue<double>() ?? 0);
                        return Math.Sqrt(dx * dx + dy * dy) <= 1.0;
                    });
                    if (match) stackedCount++;
                }
                if (cols.Count > 0 && stackedCount < cols.Count)
                    warnings.Add($"{cols.Count - stackedCount} of {cols.Count} upper-floor column(s) do not align directly over '{lowerFloor.Name}' columns.");
                thinking.Add($"3. [CHECK] Load path vs '{lowerFloor.Name}': {stackedCount}/{cols.Count} columns align vertically within 1.0 ft.");
            }
            else
            {
                thinking.Add($"3. [OK] Base level structural sequence: C1+W1 shell -> verify gate -> {(isUpper ? "B1+W2+S1+D/WIN" : "F1+B1+W2+S1+stair+D/WIN")}.");
            }

            // Step 4: Trained local decision model summary (when weights artifact exists)
            var modelPath = Path.Combine(ctx.Env.RootDirectory, "model-training", "weights", "local-decision-model.json");
            if (File.Exists(modelPath))
            {
                try
                {
                    var model = LocalDecisionTrainer.LoadModelArtifact(modelPath);
                    thinking.Add($"4. [MODEL] Local decision model ready ({model.ProjectCount} projects, {model.TotalExamples} examples, {model.Tasks.Count} tasks).");
                }
                catch
                {
                    thinking.Add("4. [MODEL] Local decision model unreadable; continuing with deterministic rules.");
                }
            }
            else
            {
                thinking.Add("4. [MODEL] Deterministic structural rules active (run --train-corpus to generate local weights).");
            }

            // Step 5: Practical execution order & verification gate
            thinking.Add($"5. [PLAN] Execute intentionally: (a) {extWalls.Count} W1 + {cols.Count} C1, (b) verify gate, (c) {intWalls.Count} W2 + openings, (d) live read-back compare by BF_ID.");

            bool ready = warnings.Count == 0 && cal is not null && elements.Count > 0;
            return Results.Ok(new
            {
                floorId = floor.Id,
                floorName = floor.Name,
                isUpperFloor = isUpper,
                readyToExecute = ready,
                thinkingSteps = thinking,
                warnings
            });
        });

        api.MapPost("/runs/{runId}/cancel", (string runId, HttpRequest req, BeamforgeAppContext ctx) =>
        {
            if (!HasValidBridgeToken(req, ctx.Env))
                return Results.Unauthorized();
            var run = ctx.Repo.GetExtractionRun(runId);
            if (run is null) return Results.NotFound(new { error = "Run not found." });
            ctx.Repo.RequestCancelExtractionRun(runId);
            var signalled = ctx.Progress.RequestCancel(runId);
            if (run.Status == "running")
                ctx.Repo.CompleteExtractionRun(runId, "cancelled", "Cancelled", "Cancelled by user.");
            if (!string.IsNullOrWhiteSpace(run.FloorId))
                ctx.Progress.Complete(run.FloorId, "Cancelled by user.", "cancelled");
            return Results.Ok(new { runId, status = "cancelled", signalled });
        });

        api.MapPost("/runs/{runId}/resume", (string runId, HttpRequest req, BeamforgeAppContext ctx) =>
        {
            if (!HasValidBridgeToken(req, ctx.Env))
                return Results.Unauthorized();
            var stale = ctx.Repo.FailStaleExtractionRuns(TimeSpan.FromSeconds(Math.Max(5, ctx.Env.GeminiWatchdogTimeoutSeconds)));
            var run = ctx.Repo.GetExtractionRun(runId);
            if (run is null) return Results.NotFound(new { error = "Run not found." });
            if (run.Status == "succeeded")
                return Results.BadRequest(new { error = "Run already succeeded." });
            var resumed = ctx.Repo.CreateExtractionRun(run.PlanFileId, run.FloorId, $"Resuming after pass {run.CurrentPass}", ctx.Env.GeminiRunDeadlineSeconds);
            return Results.Ok(new { previousRunId = runId, newRun = resumed, staleFailedCount = stale });
        });

        api.MapGet("/floors/{floorId}/runs", (string floorId, BeamforgeAppContext ctx) =>
        {
            ctx.Repo.FailStaleExtractionRuns(TimeSpan.FromSeconds(Math.Max(5, ctx.Env.GeminiWatchdogTimeoutSeconds)));
            return Results.Ok(ctx.Repo.ListExtractionRuns(floorId));
        });

        // --- Free-text instruction -> strict JSON parameter patch (token-protected; NEVER executes AI Python) ---
        api.MapPost("/floors/{floorId}/interpret-instruction", async (string floorId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            if (!HasValidBridgeToken(req, ctx.Env))
                return Results.Unauthorized();
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found." });
            var body = await JsonSerializer.DeserializeAsync<JsonObject>(req.Body, JsonDefaults.Options, ct);
            var text = body?["instruction"]?.GetValue<string>()?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(text))
                return Results.BadRequest(new { error = "Instruction text is required." });

            // Hard safety guard: never accept or generate arbitrary Python / code execution
            var low = text.ToLowerInvariant();
            if (low.Contains("import ") || low.Contains("exec(") || low.Contains("eval(") ||
                low.Contains("python") || low.Contains("doc.delete") || low.Contains("os.system"))
            {
                return Results.BadRequest(new { error = "Code generation/execution is forbidden. Describe a parameter change only (e.g. 'make exterior wall 9 inches')." });
            }

            var patch = new List<object>();
            var extMatch = System.Text.RegularExpressions.Regex.Match(text, @"exterior\s+wall\s+(?:to\s+)?(\d+(?:\.\d+)?)\s*(?:in|inch|inches|"")?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (extMatch.Success && double.TryParse(extMatch.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var extIn))
            {
                patch.Add(new { scope = "type", target = BeamforgeTypeCodes.ExteriorWall, parameter = "thicknessIn", oldValue = 10.0, newValue = extIn });
                patch.Add(new { scope = "type", target = BeamforgeTypeCodes.Column, parameter = "widthIn", oldValue = 10.0, newValue = extIn });
                patch.Add(new { scope = "type", target = BeamforgeTypeCodes.Column, parameter = "depthIn", oldValue = 10.0, newValue = extIn });
            }
            var intMatch = System.Text.RegularExpressions.Regex.Match(text, @"interior\s+wall\s+(?:to\s+)?(\d+(?:\.\d+)?)\s*(?:in|inch|inches|"")?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (intMatch.Success && double.TryParse(intMatch.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var intIn))
            {
                patch.Add(new { scope = "type", target = BeamforgeTypeCodes.InteriorWall, parameter = "thicknessIn", oldValue = 5.0, newValue = intIn });
            }
            var sillMatch = System.Text.RegularExpressions.Regex.Match(text, @"(?:window\s+)?sill\s+(?:to\s+)?(\d+(?:\.\d+)?)\s*(?:in|inch|inches|"")?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (sillMatch.Success && double.TryParse(sillMatch.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sillIn))
            {
                patch.Add(new { scope = "type", target = BeamforgeTypeCodes.WindowStandard, parameter = "sillIn", oldValue = 48.0, newValue = sillIn });
            }

            if (patch.Count == 0)
                return Results.BadRequest(new { error = "No supported parameter change detected. Try: 'make exterior wall 9 inches', 'interior wall 4.5 inches', or 'window sill 48 inches'." });

            return Results.Ok(new { requiresConfirmation = true, instruction = text, patch });
        });

        // --- Detail-line fallback ElementId persistence (Correction 7) ---
        api.MapGet("/floors/{floorId}/detail-lines/refs", (string floorId, BeamforgeAppContext ctx) =>
        {
            var refs = ctx.Repo.ListDetailLineRefs(floorId)
                .Select(r => new { elementId = r.ElementId, bfRef = r.BfRef, lineStyle = r.LineStyle }).ToList();
            return Results.Ok(new { floorId, count = refs.Count, refs });
        });

        // --- Lessons Learned (read-only) & Confirmed Build History Clear ---
        api.MapGet("/lessons", (BeamforgeAppContext ctx) =>
            Results.Ok(ctx.Repo.ListLessonsLearned()));

        api.MapGet("/floors/{floorId}/builds/count", (string floorId, BeamforgeAppContext ctx) =>
            Results.Ok(new { floorId, count = ctx.Repo.CountBuildRunsForFloor(floorId) }));

        api.MapPost("/floors/{floorId}/builds/clear", async (string floorId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            if (!HasValidBridgeToken(req, ctx.Env))
                return Results.Unauthorized();
            var body = await JsonSerializer.DeserializeAsync<JsonObject>(req.Body, JsonDefaults.Options, ct);
            var confirmed = body?["confirmed"]?.GetValue<bool>() ?? false;
            var expectedCount = body?["expectedCount"]?.GetValue<int>() ?? -1;
            try
            {
                var deleted = ctx.Repo.DeleteBuildRunsForFloorConfirmed(floorId, expectedCount, confirmed);
                return Results.Ok(new { floorId, deletedCount = deleted });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        api.MapPost("/floors/{floorId}/detail-lines/refs", async (string floorId, HttpRequest req, BeamforgeAppContext ctx, CancellationToken ct) =>
        {
            if (!HasValidBridgeToken(req, ctx.Env))
                return Results.Unauthorized();
            var floor = ctx.Repo.GetFloor(floorId);
            if (floor is null) return Results.NotFound(new { error = "Floor not found." });
            var body = await JsonSerializer.DeserializeAsync<JsonObject>(req.Body, JsonDefaults.Options, ct);
            var arr = body?["refs"]?.AsArray() ?? [];
            var items = new List<(long ElementId, string BfRef, string LineStyle)>();
            foreach (var item in arr)
            {
                if (item is not JsonObject obj) continue;
                var eid = obj["elementId"]?.GetValue<long>() ?? 0;
                var bfRef = obj["bfRef"]?.GetValue<string>() ?? "";
                var style = obj["lineStyle"]?.GetValue<string>() ?? "Beamforge-CheckLine";
                if (eid > 0 && !string.IsNullOrWhiteSpace(bfRef))
                    items.Add((eid, bfRef, style));
            }
            ctx.Repo.SaveDetailLineRefs(floorId, items);
            return Results.Ok(new { floorId, savedCount = items.Count });
        });

        // --- Curated Family Cache & Direct Revit Library Link ---
        api.MapGet("/library/status", (BeamforgeAppContext ctx) =>
            Results.Ok(ctx.Families.GetLibraryLinkSummary()));

        api.MapGet("/families", (BeamforgeAppContext ctx) =>
            Results.Ok(ctx.Families.CheckCache()));

        api.MapPost("/families/repair", async (BeamforgeAppContext ctx, CancellationToken ct) =>
            Results.Ok(await ctx.Families.EnsureCuratedFamiliesAsync(forceRepair: true, ct)));

        // --- GitHub Releases Update Check ---
        api.MapGet("/updates/check", async (BeamforgeAppContext ctx, CancellationToken ct) =>
            Results.Ok(await ctx.Updates.CheckForUpdatesAsync(ct)));
    }

    private static object BuildLicenceStatus(EnvConfig env)
    {
        var serial = env.Get("BEAMFORGE_SERIAL", "").Trim();
        bool set = serial.Length > 0;
        string masked = !set ? "" : (serial.Length <= 4 ? "****" : "****" + serial[^4..]);
        return new
        {
            standalone = env.StandaloneMode,
            offlineBadge = env.StandaloneMode,
            serialStatus = set ? "configured" : "not-set",
            serialMasked = masked,
            serialVerifiedOnline = false,
            note = "Serial is read from the local .env only. Beamforge does not call an online licence server."
        };
    }

    private static JsonObject ParseJsonObjectOrEmpty(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try { return JsonNode.Parse(json) as JsonObject ?? new JsonObject(); }
        catch { return new JsonObject(); }
    }

    private static double? ReadNumberValue(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return l;
        return null;
    }

    private static bool ReadBoolValue(JsonObject? obj, string key, bool fallback)
    {
        if (obj?[key] is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) return b;
            if (v.TryGetValue<string>(out var s) && bool.TryParse(s, out var sb)) return sb;
        }
        return fallback;
    }

    private static Point2D? ReadPoint2D(JsonObject obj, string key)
    {
        if (obj[key] is JsonObject pt &&
            ReadNumberValue(pt, "x") is double x &&
            ReadNumberValue(pt, "y") is double y)
            return new Point2D(x, y);
        return null;
    }

    private static double ReadNumOrNaN(JsonObject obj, string key) => ReadNumberValue(obj, key) ?? double.NaN;

    private static FloorExtraction BuildQaExtractionFromElements(FloorRecord floor, List<ElementRecord> elements)
    {
        var ext = new FloorExtraction { FloorName = floor.Name };
        foreach (var el in elements)
        {
            var cat = (el.Category ?? "").Trim().ToLowerInvariant();
            var g = ParseJsonObjectOrEmpty(el.GeometryJson);
            var p = ParseJsonObjectOrEmpty(el.ParametersJson);
            if (cat == "wall")
            {
                var s = ReadPoint2D(g, "startFt");
                var e = ReadPoint2D(g, "endFt");
                if (s is null || e is null) continue;
                string kind = g["kind"]?.GetValue<string>() ?? "internal";
                ext.Walls.Add(new ExtractedWall(
                    el.Id, el.BfCode, kind, s, e,
                    ReadNumberValue(p, "thicknessIn") ?? 6.0,
                    ReadNumberValue(p, "heightFt") ?? floor.FloorHeightFt,
                    ReadBoolValue(p, "isStructural", false),
                    g["wallType"]?.GetValue<string>(), 1.0, "stored-element"));
            }
            else if (cat is "door" or "window" or "opening")
            {
                var c = ReadPoint2D(g, "centerFt");
                if (c is null) continue;
                ext.Openings.Add(new ExtractedOpening(
                    el.Id, el.BfCode, cat, g["tag"]?.GetValue<string>(),
                    g["hostWallBfId"]?.GetValue<string>() ?? "", c,
                    ReadNumberValue(p, "widthIn") ?? 36.0,
                    ReadNumberValue(p, "heightIn") ?? (cat == "door" ? 84.0 : 48.0),
                    ReadNumberValue(p, "sillIn") ?? (cat == "door" ? 0.0 : 48.0),
                    ReadNumberValue(p, "lintelIn") ?? (cat == "door" ? 84.0 : 96.0),
                    g["swingDirection"]?.GetValue<string>(), 1.0, "stored-element"));
            }
        }
        return ext;
    }

    private static List<MepClearanceInput> ParseMepInputs(JsonObject? body)
    {
        var list = new List<MepClearanceInput>();
        if (body?["mep"] is not JsonArray arr) return list;
        int n = 0;
        foreach (var node in arr.OfType<JsonObject>())
        {
            n++;
            list.Add(new MepClearanceInput(
                node["id"]?.GetValue<string>() ?? $"MEP-{n}",
                ReadPoint2D(node, "locationFt") ?? new Point2D(0, 0),
                ReadNumOrNaN(node, "widthFt"),
                ReadNumOrNaN(node, "heightFt"),
                ReadNumOrNaN(node, "clearanceToColumnFt"),
                ReadNumOrNaN(node, "clearanceToBeamFt"),
                ReadNumOrNaN(node, "clearanceToWallFt")));
        }
        return list;
    }

    private static List<EquipmentAccessInput> ParseEquipmentInputs(JsonObject? body)
    {
        var list = new List<EquipmentAccessInput>();
        if (body?["equipment"] is not JsonArray arr) return list;
        int n = 0;
        foreach (var node in arr.OfType<JsonObject>())
        {
            n++;
            list.Add(new EquipmentAccessInput(
                node["id"]?.GetValue<string>() ?? $"EQ-{n}",
                ReadPoint2D(node, "locationFt") ?? new Point2D(0, 0),
                ReadNumOrNaN(node, "widthFt"),
                ReadNumOrNaN(node, "depthFt"),
                ReadNumOrNaN(node, "clearanceToWallFt"),
                ReadNumOrNaN(node, "clearanceToDoorFt"),
                ReadNumOrNaN(node, "aisleFt")));
        }
        return list;
    }

    private static BridgeJob BuildJobFromElements(
        string action,
        FloorRecord floor,
        List<ElementRecord> elements,
        string? templatePath,
        BeamforgeAppContext? ctx = null,
        ProjectRecord? project = null)
    {
        var job = new BridgeJob
        {
            Action = action,
            ProjectId = floor.ProjectId,
            FloorId = floor.Id,
            FloorName = floor.Name,
            LevelElevationFt = floor.LevelElevationFt,
            FloorHeightFt = floor.FloorHeightFt,
            CeilingHeightFt = floor.CeilingHeightFt,
            TemplatePath = templatePath
        };

        foreach (var el in elements)
        {
            var resolved = (ctx is not null && project is not null)
                ? ctx.Parameters.ResolveForElement(ctx.Repo, project, floor, el)
                : ParameterResolver.ParseObject(el.ParametersJson);

            using var geomDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(el.GeometryJson) ? "{}" : el.GeometryJson);
            using var parmDoc = JsonDocument.Parse(resolved.ToJsonString());

            job.Elements.Add(new BridgeJobElement
            {
                Id = el.Id,
                ProjectId = el.ProjectId,
                FloorId = el.FloorId,
                BfCode = el.BfCode,
                Category = el.Category,
                FamilyName = el.FamilyName,
                TypeName = el.TypeName,
                Geometry = geomDoc.RootElement.Clone(),
                Parameters = parmDoc.RootElement.Clone(),
                RevitUniqueId = el.RevitUniqueId,
                RevitElementId = el.RevitElementId,
                Status = el.Status
            });
        }

        if (string.Equals(action, "build_floor", StringComparison.OrdinalIgnoreCase) && floor.LevelElevationFt > 0.1 && ctx is not null)
        {
            var lowerFloor = ctx.Repo.ListFloors(floor.ProjectId)
                .Where(f => f.LevelElevationFt < floor.LevelElevationFt - 0.1)
                .OrderByDescending(f => f.LevelElevationFt)
                .FirstOrDefault();
            if (lowerFloor is not null)
            {
                var lowerEls = ctx.Repo.ListElementsForFloor(lowerFloor.Id);
                foreach (var le in lowerEls)
                {
                    bool isCol = string.Equals(le.Category, "column", StringComparison.OrdinalIgnoreCase);
                    bool isExtWall = string.Equals(le.Category, "wall", StringComparison.OrdinalIgnoreCase)
                        && (string.Equals(le.BfCode, "W1", StringComparison.OrdinalIgnoreCase)
                            || (le.GeometryJson ?? "").Contains("\"external\"", StringComparison.OrdinalIgnoreCase));
                    if (!isCol && !isExtWall) continue;
                    using var lg = JsonDocument.Parse(string.IsNullOrWhiteSpace(le.GeometryJson) ? "{}" : le.GeometryJson);
                    using var lp = JsonDocument.Parse(string.IsNullOrWhiteSpace(le.ParametersJson) ? "{}" : le.ParametersJson);
                    var dto = new BridgeJobElement
                    {
                        Id = le.Id,
                        ProjectId = le.ProjectId,
                        FloorId = le.FloorId,
                        BfCode = le.BfCode,
                        Category = le.Category,
                        FamilyName = le.FamilyName,
                        TypeName = le.TypeName,
                        Geometry = lg.RootElement.Clone(),
                        Parameters = lp.RootElement.Clone(),
                        RevitUniqueId = le.RevitUniqueId,
                        RevitElementId = le.RevitElementId,
                        Status = le.Status
                    };
                    if (isCol) job.LowerFloorColumns.Add(dto);
                    else job.LowerFloorExteriorWalls.Add(dto);
                }
            }
        }

        return job;
    }

    private static void MapIfPresent(JsonObject body, string jsonKey, string envKey, Dictionary<string, string?> updates)
    {
        if (body.TryGetPropertyValue(jsonKey, out var node) && node is not null)
        {
            updates[envKey] = node.ToString();
        }
    }

    private static (double? FloorHeightFt, double? FootingTopOffsetFt) ExtractElevationDatumHeightsFt(IEnumerable<DrawingIntakeItem> items)
    {
        var floorHeightsFt = new List<double>();
        var footingOffsetsFt = new List<double>();
        foreach (var it in items)
        {
            if (it.Role is not ("elevation" or "section")) continue;
            var txt = it.ExtractedTextSnippet ?? "";
            if (string.IsNullOrWhiteSpace(txt)) continue;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                txt, @"(?:Level\s*2|L2)[^0-9\-]{0,12}(\d{4})\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                if (double.TryParse(m.Groups[1].Value, out var mm) && mm >= 2400 && mm <= 6000)
                    floorHeightsFt.Add(mm / 304.8);
            }
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                txt, @"Foundation[^0-9\-]{0,12}(-\d{3,4})\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                if (double.TryParse(m.Groups[1].Value, out var mm) && mm <= -300 && mm >= -3500)
                    footingOffsetsFt.Add(mm / 304.8);
            }
        }
        double? fh = floorHeightsFt.Count > 0 ? Math.Round(floorHeightsFt.OrderBy(x => x).ElementAt(floorHeightsFt.Count / 2), 4) : null;
        double? fo = footingOffsetsFt.Count > 0 ? Math.Round(footingOffsetsFt.OrderBy(x => x).ElementAt(footingOffsetsFt.Count / 2), 4) : null;
        return (fh, fo);
    }

    private static string GuessMime(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".webp" => "image/webp",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".pdf" => "application/pdf",
        ".dwg" or ".dmg" => "application/acad",
        ".dxf" => "image/vnd.dxf",
        _ => "application/octet-stream"
    };

    private static (double X, double Y) ParseCadOriginOffset(IEnumerable<string> notes)
    {
        foreach (var note in notes)
        {
            if (note.StartsWith("CAD_ORIGIN_OFFSET_FT=", StringComparison.OrdinalIgnoreCase))
            {
                var parts = note["CAD_ORIGIN_OFFSET_FT=".Length..].Split(',');
                if (parts.Length == 2 &&
                    double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var x) &&
                    double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y))
                {
                    return (x, y);
                }
            }
        }
        return (0.0, 0.0);
    }

    private static bool HasValidBridgeToken(HttpRequest req, EnvConfig env)
    {
        var expected = env.BridgeToken;
        if (string.IsNullOrWhiteSpace(expected)) return false;
        if (!req.Headers.TryGetValue("X-Beamforge-Token", out var providedVals)) return false;
        var provided = providedVals.FirstOrDefault() ?? "";
        var a = System.Text.Encoding.UTF8.GetBytes(expected);
        var b = System.Text.Encoding.UTF8.GetBytes(provided);
        return a.Length == b.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string? ResolvePixelHelperScript(string rootDir)
    {
        var candidates = new[]
        {
            Path.Combine(rootDir, "scripts", "plan_pixels_ocr.ps1"),
            Path.Combine(AppContext.BaseDirectory, "scripts", "plan_pixels_ocr.ps1"),
            Path.Combine(Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)) ?? rootDir, "scripts", "plan_pixels_ocr.ps1")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? ResolveBatchOcrScript(string rootDir)
    {
        var candidates = new[]
        {
            Path.Combine(rootDir, "scripts", "batch_ocr.ps1"),
            Path.Combine(AppContext.BaseDirectory, "scripts", "batch_ocr.ps1"),
            Path.Combine(Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)) ?? rootDir, "scripts", "batch_ocr.ps1")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string SanitizeFileName(string name) =>
        new(name.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_').ToArray());
}

/// <summary>
/// Background watchdog failing stale extraction runs on a 10s PeriodicTimer
/// (threshold from GEMINI_WATCHDOG_TIMEOUT_SECONDS, default 30s).
/// </summary>
public sealed class ExtractionWatchdogService(BeamforgeAppContext ctx) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var threshold = TimeSpan.FromSeconds(Math.Max(5, ctx.Env.GeminiWatchdogTimeoutSeconds));
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { ctx.Repo.FailStaleExtractionRuns(threshold); }
                catch { /* keep watchdog alive on transient SQLite lock */ }
            }
        }
        catch (OperationCanceledException) { }
    }
}
