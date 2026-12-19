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
using Beamforge.Core.Models;
using Beamforge.Core.Parameters;
using Beamforge.Core.Pdf;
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
    public UpdateChecker Updates { get; }
    public RevitBridgeClient Bridge { get; }
    public IGeminiClient Gemini { get; }
    public ExtractionPipeline Pipeline { get; }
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
        Updates = new UpdateChecker(Env);
        Bridge = new RevitBridgeClient(Env, bridgeHttpClient);
        Gemini = geminiClient ?? new HttpGeminiClient(Env);
        Pipeline = new ExtractionPipeline(Env, Repo, Parameters, Gemini);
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
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            o.SerializerOptions.PropertyNameCaseInsensitive = true;
        });

        var app = builder.Build();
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
                revit = envReport,
                bridge = bridgeHealth,
                families = new
                {
                    total = familyCache.Count,
                    valid = familyCache.Count(f => f.HashValid)
                }
            });
        });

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
                mimeType = string.IsNullOrWhiteSpace(file.ContentType) ? GuessMime(fileName) : file.ContentType;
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

                if (AutoCadPlanParser.IsAsciiDxf(bytes))
                {
                    var parsed = AutoCadPlanParser.ParseAsciiDxf(bytes, cadExt.TrimStart('.'));
                    var extPreview = AutoCadPlanParser.BuildExtractionFromCad(parsed, floor.Name, floor.FloorHeightFt);
                    var pngBytes = AutoCadPlanParser.RenderCadPreviewPng(extPreview);
                    var previewBlob = ctx.Blobs.PutBytes(pngBytes, ".png");
                    ctx.Repo.SetSetting($"planPreview.{cadPlan.Id}", previewBlob.RelativePath);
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

        api.MapGet("/plans/{planId}/image", (string planId, BeamforgeAppContext ctx) =>
        {
            var plan = ctx.Repo.GetPlanFile(planId);
            if (plan is null) return Results.NotFound();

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

            if (AutoCadPlanParser.IsAutoCadExtension(plan.OriginalName))
            {
                var defaults = ctx.Parameters.ResolveForFloor(ctx.Repo, project, floor);
                ParsedCadDrawing parsedCad;
                var cadExt = Path.GetExtension(plan.OriginalName).TrimStart('.').ToLowerInvariant();

                if (AutoCadPlanParser.IsAsciiDxf(fileBytes))
                {
                    parsedCad = AutoCadPlanParser.ParseAsciiDxf(fileBytes, cadExt);
                }
                else if (AutoCadPlanParser.IsBinaryDwgHeader(fileBytes))
                {
                    var (cadOk, bridgeJson, bridgeErr) = await ctx.Bridge.ExtractCadEntitiesAsync(fullPath, ct);
                    if (!cadOk || string.IsNullOrWhiteSpace(bridgeJson))
                    {
                        return Results.UnprocessableEntity(new
                        {
                            error = $"Binary DWG extraction failed via Revit 2024 bridge: {bridgeErr ?? "empty response"}"
                        });
                    }
                    parsedCad = AutoCadPlanParser.ParseFromBridgeJson(bridgeJson, cadExt);
                }
                else
                {
                    return Results.BadRequest(new { error = "File is not a recognized AutoCAD DWG or DXF drawing." });
                }

                var cadExtResult = AutoCadPlanParser.BuildExtractionFromCad(parsedCad, floor.Name, floor.FloorHeightFt, defaults);
                var cadBundle = ctx.Pipeline.RunCadExtractionVerification(plan, cadExtResult, floor, project);

                var previewPng = AutoCadPlanParser.RenderCadPreviewPng(cadBundle.Extraction);
                var previewBlob = ctx.Blobs.PutBytes(previewPng, ".png");
                ctx.Repo.SetSetting($"planPreview.{plan.Id}", previewBlob.RelativePath);

                var cadElements = ctx.Repo.ListElementsForFloor(floor.Id);
                return Results.Ok(new { verification = cadBundle, elements = cadElements });
            }

            var bundle = await ctx.Pipeline.RunThreePassVerificationAsync(plan, fileBytes, floor, project, ct);
            var elements = ctx.Repo.ListElementsForFloor(floor.Id);
            return Results.Ok(new { verification = bundle, elements });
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

            return Results.Ok(new { floorId, approvedCount, totalElements = elements.Count, contextCached });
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

            var job = BuildJobFromElements("build_floor", floor, elements, project.TemplateName, ctx, project);
            var dynJson = DynamoGraphGenerator.GenerateFloorGraphJson(job);
            var dynBlob = ctx.Blobs.PutBytes(System.Text.Encoding.UTF8.GetBytes(dynJson), ".dyn");
            job.DynPath = dynBlob.FullPath;

            var run = ctx.Repo.CreateBuildRun(project.Id, floor.Id, dynBlob.RelativePath);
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

        // --- Curated Family Cache ---
        api.MapGet("/families", (BeamforgeAppContext ctx) =>
            Results.Ok(ctx.Families.CheckCache()));

        api.MapPost("/families/repair", async (BeamforgeAppContext ctx, CancellationToken ct) =>
            Results.Ok(await ctx.Families.EnsureCuratedFamiliesAsync(forceRepair: true, ct)));

        // --- GitHub Releases Update Check ---
        api.MapGet("/updates/check", async (BeamforgeAppContext ctx, CancellationToken ct) =>
            Results.Ok(await ctx.Updates.CheckForUpdatesAsync(ct)));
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

        return job;
    }

    private static void MapIfPresent(JsonObject body, string jsonKey, string envKey, Dictionary<string, string?> updates)
    {
        if (body.TryGetPropertyValue(jsonKey, out var node) && node is not null)
        {
            updates[envKey] = node.ToString();
        }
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

    private static string SanitizeFileName(string name) =>
        new(name.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_').ToArray());
}
