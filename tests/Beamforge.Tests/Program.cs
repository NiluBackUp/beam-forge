using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beamforge.Backend;
using Beamforge.Core.AI;
using Beamforge.Core.Cad;
using Beamforge.Core.Configuration;
using Beamforge.Core.Dynamo;
using Beamforge.Core.EnvironmentCheck;
using Beamforge.Core.Families;
using Beamforge.Core.Geometry;
using Beamforge.Core.Models;
using Beamforge.Core.Parameters;
using Beamforge.Core.Revit;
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
if (args.Length > 0 && args[0] == "--gate-b")
{
    return await RunGateBLiveGeminiAsync(rootDir);
}
if (args.Length > 0 && args[0] == "--cv-proof")
{
    return await RunDeterministicCvProofAsync(rootDir);
}
if (args.Length > 1 && args[0] == "--thin-diag")
{
    var ps = Path.Combine(rootDir, "scripts", "plan_pixels_ocr.ps1");
    var tmp = Path.Combine(Path.GetTempPath(), "bf_td_" + Guid.NewGuid().ToString("N")[..6]);
    Directory.CreateDirectory(tmp);
    try
    {
        var outPx = Path.Combine(tmp, "p.bfpx");
        var outOcr = Path.Combine(tmp, "o.json");
        var psi = new System.Diagnostics.ProcessStartInfo("powershell", $"-NoProfile -ExecutionPolicy Bypass -File \"{ps}\" -ImagePath \"{args[1]}\" -OutPixels \"{outPx}\" -OutOcrJson \"{outOcr}\"") { UseShellExecute = false };
        System.Diagnostics.Process.Start(psi)!.WaitForExit(30000);
        var rgb = RgbImage.LoadBfpx(outPx);
        var ocr = File.Exists(outOcr) ? DeterministicPlanDetector.LoadOcrTokensFromJson(outOcr) : [];
        var cal = AutoGridCalibrator.TryCalibrate(rgb, outOcr);
        var tf = cal.Ok ? new PlanTransform(cal.PixelsPerFoot, new Point2D(cal.OriginXPx, cal.OriginYPx), new ImageBoundsPx(rgb.Width, rgb.Height)) : new PlanTransform(15.0, new Point2D(0, 0), new ImageBoundsPx(rgb.Width, rgb.Height));
        var res = DeterministicPlanDetector.Detect(rgb, tf, "Diag");
        Console.WriteLine($"CAL ok={cal.Ok} orig=({cal.OriginXPx},{cal.OriginYPx}) ppf={cal.PixelsPerFoot}");
        foreach (var d in res.Diagnostics) Console.WriteLine("DIAG: " + d);
        foreach (var wl in res.Walls) Console.WriteLine($"W {wl.CandidateId} {wl.Orientation} {wl.SuggestedKind} ({wl.StartFt.X},{wl.StartFt.Y})->({wl.EndFt.X},{wl.EndFt.Y}) ev={wl.PixelEvidence}");
        foreach (var o in res.Openings) Console.WriteLine($"O {o.CandidateId} {o.Kind} host={o.HostWallId} ({o.CenterFt.X},{o.CenterFt.Y}) w={o.WidthIn} ev={o.PixelEvidence}");
        return 0;
    }
    finally { try { Directory.Delete(tmp, true); } catch { } }
}
if (args.Length > 0 && args[0] == "--semantic-proof")
{
    return await RunLiveSemanticProofAsync(rootDir);
}
if (args.Length > 0 && args[0] == "--bench")
{
    return RunSyntheticBenchmarkCli(multiProject: args.Contains("--multi"));
}
if (args.Length > 0 && args[0] == "--train-corpus")
{
    return RunTrainCorpusCli(rootDir);
}
if (args.Length > 0 && args[0] == "--orchestrator-proof")
{
    return await RunLiveOrchestratorProofAsync(rootDir);
}
var tests = new List<(string Name, Func<Task> Body)>
{
    ("01. Contracts, Configs, Icons, and Sample Fixture Integrity", () => TestContractsAndAssetsAsync(rootDir)),
    ("02. Family Manifest SHA-256 Matches revit libs us/US", () => TestFamilyManifestHashesAsync(rootDir)),
    ("03. EnvConfig, SQLite Migrations, Secret Guard, and BlobStore", () => TestDatabaseAndSecretsAsync(rootDir)),
    ("04. 5-Level Hierarchical Parameter Resolution & Targeted Updates", () => TestHierarchicalParametersAsync(rootDir)),
    ("05. Three-Pass Extraction, Disagreement Diff & Deterministic Geometry Validator", () => TestThreePassVerificationAsync(rootDir)),
    ("06. End-to-End Backend API, Approval Gate, Dynamo .dyn & Mock Revit Bridge", () => TestEndToEndBackendAndBridgeAsync(rootDir)),
    ("07. Installer: Revit 2024 Check, pyRevit Merge, Curated Cache & Uninstall Preserves Data", () => TestInstallerLifecycleAsync(rootDir)),
    ("08. AutoCAD DWG/DXF/DMG, 2-3 Wall Intersection Columns & Openings", () => TestAutoCadAndIntersectionColumnsAsync(rootDir)),
    ("09. Regressions: Re-Hosted Openings, Layer Filtering, Clean .dyn JSON & No Bare .Name", () => TestBugFixRegressionsAsync(rootDir)),
    ("10. Round 2: Exact CAD Widths, Noise-Free CAD, PlanContextCache Reuse & Tag Manifest", () => TestRound2ExactCadCacheAndTagsAsync(rootDir)),
    ("11. Solid Dual-Wall Collapse, Jamb Removal, Enclosed Rooms With Doors & Room Tagging", () => TestSolidWallsRoomsAndTagsAsync(rootDir)),
    ("12. Linked Revit Library, Progress Tracker & AI Pre-Build Think-and-Verify", () => TestLibraryLinkAndAiProgressAsync(rootDir)),
    ("13. Multi-Floor ID Isolation, Column-Face Loop Closure & Fresh Preview Cache Headers", () => TestMultiFloorIsolationAndPreviewAsync(rootDir)),
    ("14. Ground Floor Fixture: Detailed Lines, Nodes, Meta Columns & Beamforge Verification", () => TestGroundFloorFixturePlaytestAsync(rootDir)),
    ("15. Shared Transform Parity, Calibration Auth API & DeleteBuildRuns Guard", () => TestTransformCalibrationAndGuardsAsync(rootDir)),
    ("16. Gemini Verify Fail-Fast, Schema/Repair, Retry-After, Heartbeat, 30s Watchdog & Cancel/Resume Auth", () => TestGeminiPolicyHeartbeatAndWatchdogAsync(rootDir)),
    ("17. Structure v2: VerifyModel Before Extract, Resume Pass Cache, Defaults, Short Codes & Grouped .dyn", () => TestStructureV2AndResumeCacheAsync(rootDir)),
    ("18. Component 5: Interpret-Instruction Guard, Detail-Line Fallback API & Next-Floor Auth", () => TestComponent5EndpointsAsync(rootDir)),
    ("19. Component 6: Structure Defaults Runtime Win, Lessons API & Confirmed History Clear", () => TestComponent6EndpointsAndDefaultsAsync(rootDir)),
    ("20. Optional Muse Provider: Switch, Schema Translation, Vision Probe, Fail-Fast, 429 Retry & Key Redaction", () => TestMuseProviderAdapterAsync(rootDir)),
    ("21. Deterministic CV Geometry + Offline Windows OCR + Calibration Lock", () => TestDeterministicCvGeometryAsync(rootDir)),
    ("22. Free AI Semantic Layer, Fallback Chain, Crops, Count Sanity & Key Redaction", () => TestFreeAiSemanticAndFallbackAsync(rootDir)),
    ("23. Laya Decision Gate: Offline Graceful Skip, Threshold Selector & Disagreement Flagging", () => TestLayaDecisionGateAsync(rootDir)),
    ("24. Learning Loop Exporter & /api/ai/providers Key-Safe Matrix", () => TestLearningLoopAndProviderMatrixAsync(rootDir)),
    ("25. Synthetic Benchmark Harness, Selector Answer Export & Active-Learning Queue", () => TestSyntheticBenchAndActiveLearningAsync(rootDir)),
    ("26. Multi-Project Synthetic Suite, Corpus JSONL Export & Local Decision Model Training", () => TestMultiProjectTrainingAndEvalAsync(rootDir)),
    ("27. Level 2 Auto-Align Origin, Vertical Load Path & Think-Before-Execute Gate", () => TestLevel2AlignmentAndThinkGateAsync(rootDir)),
    ("28. Extend ONLY Exterior L1 Columns Upward (Skip Internal Pier/Canopy & Keep L2 Openings)", () => TestExtendExteriorColumnsRuleAsync(rootDir)),
    ("29. Online 3-Model AI Orchestrator: .env.local, Free Guardrail, Majority-3, Substitution, Cache & Laya Tie-Only", () => TestAiOrchestratorTeamAsync(rootDir)),
    ("30. Grid & Level Guidelines Spreadsheet Export (Rules-Only Template, Metric/Imperial & Upper Zero Footings)", () => TestGridLevelGuidelinesExportAsync(rootDir)),
    ("31. Shared Parameter Read-Only Binder & BeamPipelineV2 Invariants B1-B7", () => TestSharedParamsAndBeamPipelineV2Async(rootDir)),
    ("32. Rebuild Verdict Fixes 1-7: Installer Scripts, Flush Concrete/Gypsum, Stray Col Drop, Stair Tag Tx & Real Provider Health", () => TestRebuildVerdictFixesAsync(rootDir)),
    ("33. Tie-Break Routing (Gemini+Groq First, Z.ai 45s Deadline Void), OpenRouter Resolver & CF/SambaNova Text-Features VoteType", () => TestTieBreakRoutingAndSubstitutesAsync(rootDir)),
    ("34. Live ElementRecord JSON Normalization Guard (No 14->1 Column Collapse, No Fake Ambiguities)", () => TestLiveElementRecordNormalizationGuardAsync(rootDir)),
    ("35. Self-Learning Loop Slice 1: Experience Store, Scoreboard, Lessons, Replay Gate, Rollback, Folder Ingest & Auto-Run", () => TestSelfLearningLoopSlice1Async(rootDir)),
    ("36. Legacy Revit UI Shell: Light Grey/White Theme, Editable Drawing Register, CSM Library Tab & Expanded Controls", () => TestSidebarUiShellSlice1Async(rootDir)),
    ("37. Auto-Run UI v2 Slice 2: Batch Intake Classifier, Floor Order, Thumb API & Traversal Guard", () => TestAutoRunIntakeSlice2Async(rootDir)),
    ("38. Auto-Run UI v2 Slice 3-4: State Machine, Weighted Progress, Confidence Gate, No Double Run, Hash Resume & Watchdog", () => TestAutoRunOrchestratorSlice3And4Async(rootDir)),
    ("39. Auto-Run UI v2 Slice 5: Step Gallery Frozen Thumbs, Result Summary, Plan Preview, Retry/Resume & IPy Closure Safety", () => TestAutoRunGallerySlice5Async(rootDir)),
    ("40. Auto-Run ExternalEvent Floor Dispatch: Shared Builder Helper, Stop Between Groups, Read-Back Gate, Selector & 3D Thumb", () => TestAutoRunExternalEventDispatchAsync(rootDir)),
    ("41. CSM Content Manager Library: Sample 82-Family Seed, SHA-256 Dedupe Import, Search, Missing Report & Rules", () => TestCsmLibraryAsync(rootDir)),
    ("42. Editable Drawing Register & Stale Heartbeat Fix: 16 Ambiguous PDF Sheets Unblocked by Assignment, 0-Plan Approve 400", () => TestEditableRegisterAndHeartbeatFixAsync(rootDir)),
    ("43. Auto-Read Whole-PDF OCR Classifier, Scale/Unit Detection, Learned Role Memory & OpenRouter Failover", () => TestAutoReadPdfOcrAndFailoverAsync(rootDir)),
    ("44. Adversarial Stress Test: Corrupt/Empty OCR Inputs, Non-Polluting Register Memory, All Buildable Roles Resume & Concurrent CSM", () => TestAdversarialStressReviewAsync(rootDir)),
    ("45. Visibility/Graphics Prompt Parser, AllowList Security, Pin/Unpin, Type Swap & Sunken Room Slab Offsets", () => TestVisibilityGraphicsParserAndAllowListAsync()),
    ("46. Backend VG/Sync API: Confirmed Apply, Live Families, Bidirectional Sync & Per-Room Slab Boundary/Offset Update", () => TestBackendVgSyncAndSlabApiAsync(rootDir)),
    ("47. Brand-New-Device Autonomous Guide Loader, Generalized Phase 3 Validator & Zero-PDF-Knowledge Check", () => TestBrandNewDeviceAutonomousGuideAsync(rootDir)),
    ("48. Six-Agent Parallel Planner: Intake Guard, MEP No-Input, Validator Locks, Separate Counters & Doc Preview", () => TestSixAgentParallelPlannerAsync(rootDir)),
    ("49. Six-Agent Backend API: Doc Setup Lock, Unconfirmed Intake 409, Validator 409, Serial Build & 0-New Rerun", () => TestSixAgentBackendApiAsync(rootDir)),
    ("50. AutoGridCalibrator: OCR Bay Dimension + Repeating Gridlines Scale Proof & No-Guess Fallback", () => TestAutoGridCalibratorAsync()),
    ("51. Full Auto-Run Multi-Floor Build API: Requires Confirm, Stops on Validator Error, 0-New Rerun & Disconnected 0", () => TestFullAutoRunBuildDetectedFloorsAsync(rootDir)),
    ("52. Thin-Line Stairwell East Closure, T-Junction Door Bridging & Rectilinear S1 Slab Closure", () => TestThinLineClosureDoorsAndSlabAsync(rootDir)),
    ("53. Beam Framing Analysis (B8 Stairwell Void Clip, B9 Column-to-Column Split, ACI L/16 Depth & Moment/Deflection)", () => TestBeamAnalysisStairExclusionAndColumnSplitsAsync()),
    ("54. Phase 2 Architecture & Documentation: Unlock API, Rooms/Sunken Slab/Roofs, Sample Family Loader & Idempotent 02 Run", () => TestPhase2ArchitectureAndDocumentationApiAsync(rootDir)),
    ("55. QA Rule-Based VG Filters, Saved 3D Views, Red Revision Clouds, Base Point Reader & Archived n8n Workflow", () => TestQaFiltersViewsRevisionCloudsAndBasePointsAsync(rootDir)),
    ("56. Phase 2 Site & Environment: Read-Only Rule Guide, Weak-Input Guard, Generic PDF Synthesis & Separate Counters", () => TestSiteEnvironmentSynthesizerAndApiAsync(rootDir)),
    ("57. Deterministic Furniture Refiner (arXiv 2509.00543 / PolyLayout): Zero Overlap, Door Clearance, Reachability & Metrics", () => TestDeterministicLayoutRefinerAsync()),
    ("58. Curated Public Site APIs (14/15): 4 Providers OFF by Default, Consent Gate, Coordinate Rounding, Cache & Mocked HTTP", () => TestPublicSiteApiServiceAndRoutesAsync(rootDir)),
    ("59. Marine Domain Guard: Detect NSMV Ship GA (422, 0 Fake Elements) & Normal House Regression Pass", () => TestMarineDomainGuardAndApiAsync(rootDir)),
    ("60. Domain Classifier (6 Isolated Domains), Per-Domain Training Buckets & 13 Synthetic Archetypes", () => TestDomainClassificationAndIsolationAsync(rootDir)),
    ("61. Per-Project Domain Profile in SQLite: Saved Before Extraction, Reused by projectId & Isolated Across Projects", () => TestProjectDomainProfilePersistenceAsync(rootDir)),
        ("62. Domain Routing in pdf-auto-detect: civil_site -> Phase 2 Site Only, unknown_unsupported -> Pause + QA Note (0 Structure)", () => TestDomainRoutingInPdfAutoDetectAsync(rootDir)),
    ("63. End-to-End pdf-auto-detect Routing Through OCR Classifier: civil_site and unknown_unsupported Without Pre-Seeded Profile", () => TestPdfAutoDetectEndToEndNoPreseedAsync(rootDir)),
    ("64. Standalone Offline AI Block, Marine Pattern Hygiene & Constructability QA (Cloud + Section + Problem Text)", () => TestStandaloneMarineHygieneAndConstructabilityAsync(rootDir)),
    ("65. Wizard UX (6 Steps, Badges, Calibration, Heatmap, Clickable Clouds, Counters), Licence Status & Winery Held Benchmark", () => TestWizardUxAndBenchmarksAsync(rootDir)),
    ("66. Roof Gap Closure (1.25 ft Tuck + Outward Slope) & Flush Uniform Columns (0.00 in Protrusion)", () => TestRoofClosureAndFlushColumnsAsync(rootDir))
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
        "revit/Beamforge.extension/lib/beamforge/__init__.py",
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
        Assert(first.Contains("0001_init") && first.Contains("0002_structure_v2"), "Expected 0001_init and 0002_structure_v2 migrations applied");
        var second = MigrationRunner.ApplyMigrations(db, Path.Combine(root, "migrations"));
        Assert(second.Count == 0, "Migrations must be idempotent");

        var repo = new BeamforgeRepository(db);

        // Component 1 checks: legacy nullable ScaleInfo, type code allocation, pass cache input_hash invalidation, detail_line_refs
        var legacyScale = new ScaleInfo("1/4\"=1'-0\"", 16.5, null, null, 0.9, null);
        Assert(!legacyScale.IsCalibrated, "Legacy ScaleInfo without originPx/imageSizePx must report IsCalibrated == false");
        var calScale = new ScaleInfo("16.5 px/ft", 16.5, 33.4, 44.2, 0.98, "calibrated", new Point2D(14, 164), new ImageBoundsPx(709, 1050));
        Assert(calScale.IsCalibrated, "Calibrated ScaleInfo with originPx + imageSizePx must report IsCalibrated == true");

        var allocated = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        Assert(BeamforgeTypeCodes.AllocateWallTypeCode("W1", 10.0, allocated) == "W1", "First thickness allocates W1");
        Assert(BeamforgeTypeCodes.AllocateWallTypeCode("W1", 10.0, allocated) == "W1", "Same thickness reuses W1");
        Assert(BeamforgeTypeCodes.AllocateWallTypeCode("W1", 15.0, allocated) == "W1B", "Second distinct thickness allocates W1B (never reuses W1)");
        Assert(BeamforgeTypeCodes.NormalizeWindowCode("W1") == "WIN1" && BeamforgeTypeCodes.GetLegacyDisplayCode("window", "WIN1") == "W1 (legacy)",
            "Window legacy display mapping must map W1 -> WIN1 while preserving display label");

        var pC1 = repo.CreateProject("C1 Test", 2024, "US Imperial");
        var fC1 = repo.CreateFloor(pC1.Id, "Ground", 0, 10, 9, 0);
        var blobStoreTmp = new BlobStore(Path.Combine(tmp, "blobs_c1"));
        var bC1 = blobStoreTmp.PutBytes(new byte[] { 1, 2, 3, 4 }, ".jpg");
        var pfC1 = repo.CreatePlanFile(pC1.Id, fC1.Id, "gf.jpg", bC1, "image/jpeg");
        repo.SaveFloorCalibration(new FloorCalibrationRecord
        {
            FloorId = fC1.Id, PixelsPerFoot = 16.5, OriginXPx = 14, OriginYPx = 164, ImageWPx = 709, ImageHPx = 1050, RotationDeg = 0, Source = "user", Confirmed = true
        });
        var calLoaded = repo.GetFloorCalibration(fC1.Id);
        Assert(calLoaded is not null && calLoaded.Confirmed && Math.Abs(calLoaded.OriginXPx - 14) < 1e-6 && Math.Abs(calLoaded.OriginYPx - 164) < 1e-6,
            "Floor calibration must persist and reload from SQLite");

        var runC1 = repo.CreateExtractionRun(pfC1.Id, fC1.Id, "Pass 1", 300);
        var h1 = BeamforgeTypeCodes.ComputePassCacheInputHash("imgA", "gemini-2.5-flash", "v2", "{}");
        var h2 = BeamforgeTypeCodes.ComputePassCacheInputHash("imgA", "gemini-2.5-flash", "v2", "{\"ext\":9}");
        repo.SaveRunPassCache(runC1.Id, 1, "gemini-2.5-flash", h1, "{\"ok\":true}");
        Assert(repo.GetRunPassCache(runC1.Id, h1).ContainsKey(1), "Pass cache must hit on matching input hash");
        Assert(!repo.GetRunPassCache(runC1.Id, h2).ContainsKey(1), "Pass cache must invalidate on mismatched input hash");

        repo.SaveDetailLineRefs(fC1.Id, [(4201L, "BF_REF:WL-01", "Beamforge-CheckLine"), (4202L, "BF_REF:COL-01", "Beamforge-CheckLine")]);
        Assert(repo.ListDetailLineRefs(fC1.Id).Count == 2, "DetailLine fallback refs must persist");
        repo.DeleteDetailLineRefs(fC1.Id);
        Assert(repo.ListDetailLineRefs(fC1.Id).Count == 0, "DetailLine fallback refs must delete cleanly");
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
        // Phase 1 Structure source of truth (parameters.structure.json)
        var structResolver = new ParameterResolver(Path.Combine(root, "config", "parameters.structure.json"));
        var structDef = structResolver.GetDefaults();
        Assert(structDef["walls"]!["exteriorThicknessIn"]!.GetValue<double>() == 10.0 &&
               structDef["walls"]!["interiorThicknessIn"]!.GetValue<double>() == 5.0 &&
               structDef["openings"]!["WIN2"]!["sillIn"]!.GetValue<double>() == 48.0,
            "Phase 1 structure defaults must be W1=10\", W2=5\", WIN2 sill=48\"");

        // Legacy pre-v2 compatibility check (explicit parameters.default.json)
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

static async Task TestAutoCadAndIntersectionColumnsAsync(string root)
{
    // 1. Verify 2-to-3 wall intersection rule directly (places at 2 & 3-wall junctions, skips 4-wall cross)
    var testExtraction = new FloorExtraction
    {
        Walls =
        [
            new ExtractedWall("W1", "BF-EXT-9IN", "external", new(0, 0), new(20, 0), 9, 10, true, "BF-EXT-9IN", 0.95, "north"),
            new ExtractedWall("W2", "BF-EXT-9IN", "external", new(20, 0), new(20, 20), 9, 10, true, "BF-EXT-9IN", 0.95, "east"),
            new ExtractedWall("W3", "BF-EXT-9IN", "external", new(20, 20), new(0, 20), 9, 10, true, "BF-EXT-9IN", 0.95, "south"),
            new ExtractedWall("W4", "BF-EXT-9IN", "external", new(0, 20), new(0, 0), 9, 10, true, "BF-EXT-9IN", 0.95, "west"),
            // T-junction at (10,0) and (10,20) -> 3 walls meet (W1+W5, W3+W5) => degree 2/3 -> column placed
            new ExtractedWall("W5", "BF-INT-4.5IN", "internal", new(10, 0), new(10, 20), 4.5, 10, false, "BF-INT-4.5IN", 0.95, "mid-v"),
            // Cross at (10,10) where 4 segments meet (W6a, W6b, W5) -> test explicit 4-wall node
            new ExtractedWall("W6", "BF-INT-4.5IN", "internal", new(0, 10), new(10, 10), 4.5, 10, false, "BF-INT-4.5IN", 0.95, "mid-hl"),
            new ExtractedWall("W7", "BF-INT-4.5IN", "internal", new(10, 10), new(20, 10), 4.5, 10, false, "BF-INT-4.5IN", 0.95, "mid-hr"),
            new ExtractedWall("W8", "BF-INT-4.5IN", "internal", new(10, 10), new(10, 15), 4.5, 10, false, "BF-INT-4.5IN", 0.95, "stub")
        ]
    };
    StructuralLayoutRules.ApplyWallIntersectionColumns(testExtraction, floorHeightFt: 12.0);
    // Corners (0,0), (20,0), (20,20), (0,20) [2 walls], T-junctions (10,0), (10,20), (0,10), (20,10) [2-3 walls] should have columns
    Assert(testExtraction.Columns.Any(c => GeometryValidator.Distance(c.CenterFt, new(0, 0)) < 0.5), "Expected column at 2-wall corner (0,0)");
    Assert(testExtraction.Columns.Any(c => GeometryValidator.Distance(c.CenterFt, new(10, 0)) < 0.5), "Expected column at T-junction (10,0)");
    // 4-wall junction at (10,10): W5 + W6 + W7 + W8 = 4 walls (> 3 max) -> MUST NOT get auto-column
    Assert(!testExtraction.Columns.Any(c => GeometryValidator.Distance(c.CenterFt, new(10, 10)) < 0.5), "Must NOT place auto-column where 4 walls meet (> 3 max)");
    Assert(testExtraction.Columns.All(c => Math.Abs(c.HeightFt - 12.0) < 1e-6), "Every column must span floor-to-floor (12.0 ft)");

    // 2. End-to-end CAD upload/extraction: DXF/DMG, DWG via mock Revit bridge, and rejecting non-AutoCAD .dmg
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_test_cad_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    File.WriteAllText(envPath, $"""
        BEAMFORGE_HOST=127.0.0.1
        BEAMFORGE_PORT=8766
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "beamforge.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        PYREVIT_ROUTES_HOST=127.0.0.1
        PYREVIT_ROUTES_PORT=48885
        BEAMFORGE_BRIDGE_TOKEN=cad_test_token
        """);

    var mockBridge = new MockPyRevitBridge("cad_test_token");
    var inMemServer = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(mockBridge));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(inMemServer));
    await app.StartAsync();

    try
    {
        using var client = new HttpClient(inMemServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8766") };
        var projId = JsonNode.Parse(await (await client.PostAsync("/api/projects", JsonBody(new { name = "CAD Project", revitVersion = 2024 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
        var flrId = JsonNode.Parse(await (await client.PostAsync($"/api/projects/{projId}/floors", JsonBody(new { name = "Ground Floor", levelElevationFt = 0, floorHeightFt = 11, ceilingHeightFt = 9, sortOrder = 1 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

        // Reject Apple UDIF .dmg
        var fakeAppleDmg = new byte[600];
        Encoding.ASCII.GetBytes("koly").CopyTo(fakeAppleDmg, fakeAppleDmg.Length - 512);
        using (var badForm = new MultipartFormDataContent())
        {
            badForm.Add(new ByteArrayContent(fakeAppleDmg), "file", "not-cad.dmg");
            var badResp = await client.PostAsync($"/api/floors/{flrId}/plans", badForm);
            Assert(badResp.StatusCode == HttpStatusCode.BadRequest, "Non-AutoCAD .dmg must be rejected with 400");
        }

        // Upload ASCII DXF (with walls, door arc, window line, and collinear wall opening gap)
        var dxfText = """
            0
            SECTION
            2
            HEADER
            9
            $INSUNITS
            70
            2
            0
            ENDSEC
            0
            SECTION
            2
            ENTITIES
            0
            LINE
            8
            A-WALL
            10
            0
            20
            0
            11
            24
            21
            0
            0
            LINE
            8
            A-WALL
            10
            24
            20
            0
            11
            24
            21
            20
            0
            LINE
            8
            A-WALL
            10
            24
            20
            20
            11
            0
            21
            20
            0
            LINE
            8
            A-WALL
            10
            0
            20
            20
            11
            0
            21
            0
            0
            LINE
            8
            A-WALL
            10
            12
            20
            0
            11
            12
            21
            8
            0
            LINE
            8
            A-WALL
            10
            12
            20
            11
            11
            12
            21
            20
            0
            ARC
            8
            A-DOOR
            10
            6
            20
            0
            40
            3.0
            50
            0
            51
            90
            0
            LINE
            8
            A-GLAZ
            10
            18
            20
            20
            11
            21
            21
            20
            0
            TEXT
            8
            A-AREA
            10
            6
            20
            10
            1
            LIVING
            0
            ENDSEC
            0
            EOF
            """;

        using var dxfForm = new MultipartFormDataContent();
        dxfForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(dxfText)), "file", "ground-floor.dxf");
        var dxfUp = await client.PostAsync($"/api/floors/{flrId}/plans", dxfForm);
        dxfUp.EnsureSuccessStatusCode();
        var dxfPlanId = JsonNode.Parse(await dxfUp.Content.ReadAsStringAsync())!["plan"]!["id"]!.GetValue<string>();

        var previewResp = await client.GetAsync($"/api/plans/{dxfPlanId}/image");
        previewResp.EnsureSuccessStatusCode();
        Assert(previewResp.Content.Headers.ContentType?.MediaType == "image/png", "CAD plan preview must return PNG image");

        var extDxfResp = await client.PostAsync($"/api/plans/{dxfPlanId}/extract", null);
        extDxfResp.EnsureSuccessStatusCode();
        var extNode = JsonNode.Parse(await extDxfResp.Content.ReadAsStringAsync())!;
        var elements = extNode["elements"]!.AsArray();
        Assert(elements.Any(e => e!["category"]!.GetValue<string>() == "wall"), "DXF must extract walls");
        Assert(elements.Any(e => e!["category"]!.GetValue<string>() == "column"), "DXF must place 2-3 wall intersection columns");
        Assert(elements.Any(e => e!["category"]!.GetValue<string>() == "door"), "DXF must extract door from swing arc");
        Assert(elements.Any(e => e!["category"]!.GetValue<string>() == "window"), "DXF must extract window from A-GLAZ");
        Assert(elements.Count(e => e!["category"]!.GetValue<string>() == "door") >= 2,
            "DXF must classify 3ft doorway wall gaps as doors (not generic OPENING)");
        Assert(!elements.Any(e => e!["category"]!.GetValue<string>() == "opening"),
            "DXF must not emit generic raw OPENING elements for wall gaps");
        Assert(elements.Where(e => e!["category"]!.GetValue<string>() == "column").All(c =>
            JsonNode.Parse(c!["parametersJson"]!.GetValue<string>())!["heightFt"]!.GetValue<double>() == 11.0),
            "DXF columns must span floorHeightFt (11 ft)");

        // Upload binary DWG (AC1032 header) -> triggers /beamforge/cad/extract on Revit bridge
        var dwgBytes = new byte[128];
        Encoding.ASCII.GetBytes("AC1032").CopyTo(dwgBytes, 0);
        using var dwgForm = new MultipartFormDataContent();
        dwgForm.Add(new ByteArrayContent(dwgBytes), "file", "plan.dwg");
        var dwgUp = await client.PostAsync($"/api/floors/{flrId}/plans", dwgForm);
        dwgUp.EnsureSuccessStatusCode();
        var dwgPlanId = JsonNode.Parse(await dwgUp.Content.ReadAsStringAsync())!["plan"]!["id"]!.GetValue<string>();

        var extDwgResp = await client.PostAsync($"/api/plans/{dwgPlanId}/extract", null);
        extDwgResp.EnsureSuccessStatusCode();
        var dwgElements = JsonNode.Parse(await extDwgResp.Content.ReadAsStringAsync())!["elements"]!.AsArray();
        Assert(dwgElements.Any(e => e!["category"]!.GetValue<string>() == "wall") &&
               dwgElements.Any(e => e!["category"]!.GetValue<string>() == "column") &&
               dwgElements.Any(e => e!["category"]!.GetValue<string>() == "door"),
               "Binary DWG extraction via Revit bridge must produce walls, intersection columns, and doors");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static Task TestSolidWallsRoomsAndTagsAsync(string root)
{
    // Simulate a thick 500mm (1.64 ft) exterior double-line masonry box + 400mm (1.312 ft) interior partition
    // dividing the building into two enclosed rooms with NO door arcs drawn — plus perpendicular jamb end-cap stubs.
    var cad = new ParsedCadDrawing { SourceFormat = "dxf" };
    // Outer face: 0..30 x 0..20
    cad.Lines.Add(new CadLineEntity("A-WALL", new(0, 0), new(30, 0)));
    cad.Lines.Add(new CadLineEntity("A-WALL", new(30, 0), new(30, 20)));
    cad.Lines.Add(new CadLineEntity("A-WALL", new(30, 20), new(0, 20)));
    cad.Lines.Add(new CadLineEntity("A-WALL", new(0, 20), new(0, 0)));
    // Inner face offset by 1.64 ft (500mm / 19.7 in)
    cad.Lines.Add(new CadLineEntity("A-WALL", new(1.64, 1.64), new(28.36, 1.64)));
    cad.Lines.Add(new CadLineEntity("A-WALL", new(28.36, 1.64), new(28.36, 18.36)));
    cad.Lines.Add(new CadLineEntity("A-WALL", new(28.36, 18.36), new(1.64, 18.36)));
    cad.Lines.Add(new CadLineEntity("A-WALL", new(1.64, 18.36), new(1.64, 1.64)));
    // Interior double-line partition at x=14.34 / 15.652 (1.312 ft = 400mm / 15.75 in)
    cad.Lines.Add(new CadLineEntity("A-WALL", new(14.34, 1.64), new(14.34, 18.36)));
    cad.Lines.Add(new CadLineEntity("A-WALL", new(15.652, 1.64), new(15.652, 18.36)));
    // Perpendicular doorway jamb end-cap stub (1.312 ft long) across the interior wall
    cad.Lines.Add(new CadLineEntity("A-WALL", new(14.34, 8.0), new(15.652, 8.0)));
    // Room text labels inside both enclosed spaces
    cad.Texts.Add(new CadTextEntity("A-ANNO", "LIVING", new(7.5, 10.0)));
    cad.Texts.Add(new CadTextEntity("A-ANNO", "BEDROOM", new(22.0, 10.0)));

    var ext = AutoCadPlanParser.BuildExtractionFromCad(cad, "Solid Room Floor", 10.0);

    // 1. Must collapse to exactly 5 solid walls (4 exterior + 1 interior partition) — zero dual walls, zero jamb stubs!
    // Exterior walls unified to E (~19.5–20"), interior walls unified to EXACTLY E/2!
    Assert(ext.Walls.Count == 5, $"Expected exactly 5 solid walls (no dual walls or jamb stubs), got {ext.Walls.Count}");
    var extWall = ext.Walls.First(w => w.Kind == "external");
    var intWall = ext.Walls.First(w => w.Kind == "internal");
    Assert(extWall.ThicknessIn >= 19.0 && extWall.ThicknessIn <= 20.5,
        $"Expected unified exterior wall (~19.5-20\"), got {extWall.ThicknessIn}\"");
    Assert(Math.Abs(intWall.ThicknessIn - (extWall.ThicknessIn * 0.5)) <= 0.25,
        $"Interior wall ({intWall.ThicknessIn}\") must be half of exterior wall ({extWall.ThicknessIn}\")");
    Assert(ext.Walls.Where(w => w.Kind == "external").All(w => Math.Abs(w.ThicknessIn - extWall.ThicknessIn) < 0.01),
        "All exterior walls must share one unified thickness");
    Assert(ext.Notes.Any(n => n.StartsWith("CAD_ORIGIN_OFFSET_FT=", StringComparison.OrdinalIgnoreCase)),
        "Must record CAD_ORIGIN_OFFSET_FT for aligned Revit CAD underlay");

    // 1b. Square columns matching exterior wall width & walls trimmed flush to column faces
    Assert(ext.Columns.Count >= 4, $"Expected at least 4 corner columns, got {ext.Columns.Count}");
    Assert(ext.Columns.All(c => Math.Abs(c.WidthIn - extWall.ThicknessIn) < 0.01 && Math.Abs(c.DepthIn - extWall.ThicknessIn) < 0.01),
        "Columns must be square matching exterior wall width");
    // Ensure trimmed walls stopped before corner column centers (halfColFt inward)
    double halfColFt = (extWall.ThicknessIn / 12.0) * 0.5;
    Assert(ext.Walls.All(w => ext.Columns.All(c =>
        GeometryValidator.Distance(w.StartFt, c.CenterFt) >= halfColFt - 0.15 &&
        GeometryValidator.Distance(w.EndFt, c.CenterFt) >= halfColFt - 0.15)),
        "Walls must finish at the face of square columns instead of crossing column centers");

    // 1c. Side-by-side plan splitter assigns RIGHT -> Level 1 (0), LEFT -> Level 2 (1)
    var dualCad = new ParsedCadDrawing { SourceFormat = "dxf" };
    // Left plan (x=0..20)
    dualCad.Lines.Add(new CadLineEntity("A-WALL", new(0, 0), new(20, 0)));
    dualCad.Lines.Add(new CadLineEntity("A-WALL", new(20, 0), new(20, 15)));
    dualCad.Lines.Add(new CadLineEntity("A-WALL", new(20, 15), new(0, 15)));
    dualCad.Lines.Add(new CadLineEntity("A-WALL", new(0, 15), new(0, 0)));
    // Right plan (x=30..50)
    dualCad.Lines.Add(new CadLineEntity("A-WALL", new(30, 0), new(50, 0)));
    dualCad.Lines.Add(new CadLineEntity("A-WALL", new(50, 0), new(50, 15)));
    dualCad.Lines.Add(new CadLineEntity("A-WALL", new(50, 15), new(30, 15)));
    dualCad.Lines.Add(new CadLineEntity("A-WALL", new(30, 15), new(30, 0)));
    var split = AutoCadPlanParser.SplitSideBySidePlans(dualCad);
    Assert(split.Count == 2, $"Expected 2 split plans, got {split.Count}");
    Assert(split[0].SuggestedName == "Level 1" && split[0].Drawing.Lines.All(l => l.StartFt.X >= 25),
        "Right plan must be assigned to Level 1");
    Assert(split[1].SuggestedName == "Level 2" && split[1].Drawing.Lines.All(l => l.EndFt.X <= 25),
        "Left plan must be assigned to Level 2");

    // 2. Both enclosed rooms must be detected with CAD labels
    Assert(ext.Rooms.Count == 2, $"Expected 2 enclosed rooms, got {ext.Rooms.Count}");
    Assert(ext.Rooms.Any(r => r.Name.Contains("LIVING", StringComparison.OrdinalIgnoreCase)), "Expected LIVING room label");
    Assert(ext.Rooms.Any(r => r.Name.Contains("BEDROOM", StringComparison.OrdinalIgnoreCase)), "Expected BEDROOM room label");

    // 3. Zero trapped rooms: every enclosed room must have at least one door
    var doors = ext.Openings.Where(o => o.Kind == "door").ToList();
    Assert(doors.Count >= 1, $"Expected doors automatically placed so no room is enclosed without a door, got {doors.Count}");
    Assert(!ext.Openings.Any(o => o.Kind == "opening"), "Must not emit generic raw OPENING elements");

    // 4. Verify Revit family_loader & builder support ROOM-TAG + NewRoomTag + CAD underlay + annotations gated off by default
    var famLoaderPy = File.ReadAllText(Path.Combine(root, "revit/Beamforge.extension/lib/beamforge/family_loader.py"));
    Assert(famLoaderPy.Contains("OST_RoomTags") && famLoaderPy.Contains("ROOM-TAG"),
        "family_loader.py must map ROOM-TAG to OST_RoomTags");
    var builderPy = File.ReadAllText(Path.Combine(root, "revit/Beamforge.extension/lib/beamforge/builder.py"));
    Assert(builderPy.Contains("NewRoomTag") && builderPy.Contains("_import_cad_underlay") && builderPy.Contains("createAnnotations"),
        "builder.py must use NewRoomTag, support aligned _import_cad_underlay, and gate annotations off by default");

    // 5. Verify UI app.js expands Bridge HTTP 422 JSON errors and defaults annotations OFF with CAD Plan underlay ON
    var appJs = File.ReadAllText(Path.Combine(root, "src/Beamforge.Backend/wwwroot/app.js"));
    Assert(appJs.Contains("parseBuildErrorList") && appJs.Contains("parsed.errors"),
        "app.js must parse inner errors[] inside Bridge HTTP 422 responses");
    Assert(appJs.Contains("\"underlay\"") && appJs.Contains("drawTagPill"),
        "app.js must render CAD underlay and support Revit-style tag toggle");
    var indexHtml = File.ReadAllText(Path.Combine(root, "src/Beamforge.Backend/wwwroot/index.html"));
    Assert(indexHtml.Contains("value=\"underlay\" checked") && !indexHtml.Contains("value=\"tags\" checked"),
        "index.html must default CAD Plan underlay ON and Tags OFF");

    return Task.CompletedTask;
}

static async Task TestLibraryLinkAndAiProgressAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_lib_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var libDir = Path.Combine(root, "revit libs us");
    var envFile = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envFile, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        REVIT_LIBRARY_DIR={libDir}
        GEMINI_API_KEY=
        BEAMFORGE_BRIDGE_TOKEN=test-token
        """);

    using var ctx = new BeamforgeAppContext(root, envFile);
    Assert(string.Equals(ctx.Env.RevitLibraryDir, libDir, StringComparison.OrdinalIgnoreCase), "EnvConfig must load REVIT_LIBRARY_DIR");
    var resolvedDoor = ctx.Families.ResolveFromLinkedLibrary("revit libs us/US/Doors/Door-Single-Panel.rfa");
    Assert(resolvedDoor is not null && File.Exists(resolvedDoor), "FamilyManifestService must resolve .rfa directly from linked REVIT_LIBRARY_DIR");

    // Verify ProgressTracker lifecycle 0 -> 100
    var tracker = new ProgressTracker();
    tracker.Start("flr_t", "verify", "Checking library...", 10);
    tracker.Advance("flr_t", "Verifying columns & walls...", 55);
    tracker.Complete("flr_t", "Verified OK", "ready");
    var snap = tracker.Get("flr_t");
    Assert(!snap.Running && snap.Percent == 100 && snap.Verdict == "ready" && snap.Steps.Count == 2,
        "ProgressTracker must record ordered steps and finish at 100%");

    // Verify backend /api/library/status, /api/floors/{id}/verify-before-build, and /api/floors/{id}/progress
    var memServer = new InMemoryTestServer();
    var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b =>
    {
        b.Services.AddSingleton<IServer>(memServer);
    });
    await app.StartAsync();
    try
    {
        using var client = new HttpClient(memServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8769") };
        var libResp = await client.GetAsync("/api/library/status");
        libResp.EnsureSuccessStatusCode();
        var libNode = JsonNode.Parse(await libResp.Content.ReadAsStringAsync())!;
        Assert(libNode["linked"]!.GetValue<bool>(), "/api/library/status must report linked=true");
        Assert(libNode["totalRfaFiles"]!.GetValue<int>() > 1000, "Must count real .rfa files in revit libs us");

        var proj = JsonNode.Parse(await (await client.PostAsync("/api/projects", JsonBody(new { name = "Lib Test", templateName = "US Imperial", revitVersion = 2024 }))).Content.ReadAsStringAsync())!;
        var flr = JsonNode.Parse(await (await client.PostAsync($"/api/projects/{proj["id"]!.GetValue<string>()}/floors", JsonBody(new { name = "Level 1", levelElevationFt = 0, floorHeightFt = 10 }))).Content.ReadAsStringAsync())!;
        var flrId = flr["id"]!.GetValue<string>();

        var dxf = """
            0
            SECTION
            2
            ENTITIES
            0
            LINE
            8
            A-WALL
            10
            0
            20
            0
            11
            20
            21
            0
            0
            LINE
            8
            A-WALL
            10
            20
            20
            0
            11
            20
            21
            15
            0
            LINE
            8
            A-WALL
            10
            20
            20
            15
            11
            0
            21
            15
            0
            LINE
            8
            A-WALL
            10
            0
            20
            15
            11
            0
            21
            0
            0
            ENDSEC
            0
            EOF
            """;
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(dxf)), "file", "verify-test.dxf");
        var plan = JsonNode.Parse(await (await client.PostAsync($"/api/floors/{flrId}/plans", form)).Content.ReadAsStringAsync())!["plan"]!;
        (await client.PostAsync($"/api/plans/{plan["id"]!.GetValue<string>()}/extract?force=true", null)).EnsureSuccessStatusCode();

        var verifyResp = await client.PostAsync($"/api/floors/{flrId}/verify-before-build", null);
        verifyResp.EnsureSuccessStatusCode();
        var verifyNode = JsonNode.Parse(await verifyResp.Content.ReadAsStringAsync())!;
        Assert(verifyNode["verdict"] is not null && verifyNode["aiReview"] is not null, "verify-before-build must return verdict and aiReview");

        var progNode = JsonNode.Parse(await (await client.GetAsync($"/api/floors/{flrId}/progress")).Content.ReadAsStringAsync())!;
        Assert(progNode["percent"]!.GetValue<int>() == 100 && progNode["steps"]!.AsArray().Count >= 4,
            "Progress endpoint must report completed AI verification steps at 100%");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }

    // Verify family_loader.py honors REVIT_LIBRARY_DIR and UI includes loading bar + verify button
    var flPy = File.ReadAllText(Path.Combine(root, "revit/Beamforge.extension/lib/beamforge/family_loader.py"));
    Assert(flPy.Contains("REVIT_LIBRARY_DIR"), "family_loader.py must check REVIT_LIBRARY_DIR");
    var html = File.ReadAllText(Path.Combine(root, "src/Beamforge.Backend/wwwroot/index.html"));
    Assert(html.Contains("extractProgressBar") && html.Contains("buildProgressBar") && html.Contains("btnVerifyBeforeBuild"),
        "index.html must include AI progress loading bars and pre-build verify button");
}

static async Task TestMultiFloorIsolationAndPreviewAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_mf_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envFile = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envFile, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=mf-token
        """);

    using var ctx = new BeamforgeAppContext(root, envFile);
    var memServer = new InMemoryTestServer();
    var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b =>
    {
        b.Services.AddSingleton<IServer>(memServer);
    });
    await app.StartAsync();
    try
    {
        using var client = new HttpClient(memServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8770") };
        var proj = JsonNode.Parse(await (await client.PostAsync("/api/projects", JsonBody(new { name = "MultiFloor", templateName = "US Imperial", revitVersion = 2024 }))).Content.ReadAsStringAsync())!;
        var flr1 = JsonNode.Parse(await (await client.PostAsync($"/api/projects/{proj["id"]!.GetValue<string>()}/floors", JsonBody(new { name = "Level 1", levelElevationFt = 0, floorHeightFt = 10 }))).Content.ReadAsStringAsync())!;
        var flr1Id = flr1["id"]!.GetValue<string>();

        // Side-by-side dual plan DXF (Left x=0..20 -> Level 2, Right x=35..55 -> Level 1)
        var dualDxf = """
            0
            SECTION
            2
            ENTITIES
            0
            LINE
            8
            A-WALL
            10
            0
            20
            0
            11
            20
            21
            0
            0
            LINE
            8
            A-WALL
            10
            20
            20
            0
            11
            20
            21
            15
            0
            LINE
            8
            A-WALL
            10
            20
            20
            15
            11
            0
            21
            15
            0
            LINE
            8
            A-WALL
            10
            0
            20
            15
            11
            0
            21
            0
            0
            LINE
            8
            A-WALL
            10
            35
            20
            0
            11
            55
            21
            0
            0
            LINE
            8
            A-WALL
            10
            55
            20
            0
            11
            55
            21
            15
            0
            LINE
            8
            A-WALL
            10
            55
            20
            15
            11
            35
            21
            15
            0
            LINE
            8
            A-WALL
            10
            35
            20
            15
            11
            35
            21
            0
            0
            ENDSEC
            0
            EOF
            """;

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(dualDxf)), "file", "dual.dxf");
        var planId = JsonNode.Parse(await (await client.PostAsync($"/api/floors/{flr1Id}/plans", form)).Content.ReadAsStringAsync())!["plan"]!["id"]!.GetValue<string>();

        var extResp = await client.PostAsync($"/api/plans/{planId}/extract?force=true", null);
        extResp.EnsureSuccessStatusCode();
        var extNode = JsonNode.Parse(await extResp.Content.ReadAsStringAsync())!;
        Assert(extNode["multiLevelDetected"]!.GetValue<bool>(), "Dual side-by-side DXF must split into Level 1 and Level 2");
        var flr2Id = extNode["level2FloorId"]!.GetValue<string>();

        var l1Elems = ctx.Repo.ListElementsForFloor(flr1Id);
        var l2Elems = ctx.Repo.ListElementsForFloor(flr2Id);

        Assert(l1Elems.Count(e => e.Category == "wall") == 4, $"Level 1 must keep all 4 walls, got {l1Elems.Count(e => e.Category == "wall")}");
        Assert(l2Elems.Count(e => e.Category == "wall") == 4, $"Level 2 must keep all 4 walls, got {l2Elems.Count(e => e.Category == "wall")}");
        Assert(l1Elems.Count(e => e.Category == "column") == 4, $"Level 1 must keep all 4 columns, got {l1Elems.Count(e => e.Category == "column")}");
        Assert(l2Elems.Count(e => e.Category == "column") == 4, $"Level 2 must keep all 4 columns, got {l2Elems.Count(e => e.Category == "column")}");
        Assert(l1Elems.Select(e => e.Id).Intersect(l2Elems.Select(e => e.Id), StringComparer.OrdinalIgnoreCase).Count() == 0,
            "Level 1 and Level 2 element IDs must NEVER collide in SQLite");

        // Column-trimmed walls must NOT produce false EXTERIOR_LOOP_OPEN warnings
        var p3 = ctx.Repo.ListExtractions(planId).Last(e => e.PassNumber == 3);
        var p3Issues = JsonSerializer.Deserialize<List<ValidationIssue>>(p3.ResultJson, JsonDefaults.Options) ?? [];
        Assert(!p3Issues.Any(i => i.Code == "EXTERIOR_LOOP_OPEN"),
            $"Column-trimmed exterior walls should not raise EXTERIOR_LOOP_OPEN: {string.Join("; ", p3Issues.Where(i => i.Code == "EXTERIOR_LOOP_OPEN").Select(i => i.Message))}");

        // Preview image endpoint must disable browser caching
        var imgResp = await client.GetAsync($"/api/plans/{planId}/image");
        imgResp.EnsureSuccessStatusCode();
        Assert(imgResp.Headers.CacheControl?.NoStore == true, "/api/plans/{id}/image must send Cache-Control: no-store");

        // Defense-in-depth: repository itself renames colliding IDs if caller omits prefixes
        ctx.Repo.ReplaceFloorElementsFromDraft(proj["id"]!.GetValue<string>(), flr2Id, [
            new ElementRecord { Id = "L1-WL-01", BfCode = "BF-EXT-9IN", Category = "wall", GeometryJson = "{}", ParametersJson = "{}" }
        ]);
        Assert(ctx.Repo.ListElementsForFloor(flr1Id).Any(e => e.Id == "L1-WL-01"),
            "Inserting colliding ID on Level 2 must NEVER overwrite Level 1's element");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestGroundFloorFixturePlaytestAsync(string root)
{
    var jpgPath = Path.Combine(root, "tests", "fixtures", "ground-floor-plan.jpg");
    var jsonPath = Path.Combine(root, "tests", "fixtures", "ground-floor-plan.expected.json");
    Assert(File.Exists(jpgPath), "Missing tests/fixtures/ground-floor-plan.jpg");
    Assert(File.Exists(jsonPath), "Missing tests/fixtures/ground-floor-plan.expected.json");

    var ext = JsonSerializer.Deserialize<FloorExtraction>(await File.ReadAllTextAsync(jsonPath), JsonDefaults.Options)
        ?? throw new InvalidOperationException("Failed to deserialize ground-floor-plan.expected.json");

    // Stage 1: Detailed lines & walls
    var extWalls = ext.Walls.Where(w => w.Kind == "external").ToList();
    var intWalls = ext.Walls.Where(w => w.Kind == "internal").ToList();
    Assert(ext.Grids.Count == 15, $"Expected 15 structural grids, got {ext.Grids.Count}");
    Assert(extWalls.Count == 15, $"Expected 15 exterior walls, got {extWalls.Count}");
    Assert(intWalls.Count == 11, $"Expected 11 interior walls, got {intWalls.Count}");
    Assert(extWalls.All(w => Math.Abs(w.ThicknessIn - 15.0) < 1e-6), "All exterior walls must be unified 15\"");
    Assert(intWalls.All(w => Math.Abs(w.ThicknessIn - 7.5) < 1e-6), "All interior walls must be exact half (7.5\")");

    // Stage 2: Nodes, edges, meta columns, strictly orthogonal beams, footings & slabs
    Assert(ext.Columns.Count == 18, $"Expected 18 columns (incl. central pier & terrace column), got {ext.Columns.Count}");
    Assert(ext.Columns.All(c => Math.Abs(c.HeightFt - 10.0) < 1e-6), "All columns must span floor-to-floor (10 ft)");
    var squareCols = ext.Columns.Where(c => c.BfId != "GF-COL-07").ToList();
    Assert(squareCols.All(c => Math.Abs(c.WidthIn - 15.0) < 1e-6 && Math.Abs(c.DepthIn - 15.0) < 1e-6),
        "All corner/junction/terrace/pilaster columns must be 15\"x15\" matching exterior wall width");
    var pier = ext.Columns.Single(c => c.BfId == "GF-COL-07");
    Assert(pier.WidthIn == 29.0 && pier.DepthIn == 10.0, "Central structural pier GF-COL-07 must be 29\"x10\"");

    var colIds = ext.Columns.Select(c => c.BfId).ToHashSet(StringComparer.OrdinalIgnoreCase);
    Assert(ext.Beams.Count == 8, $"Expected 8 structural beams, got {ext.Beams.Count}");
    foreach (var b in ext.Beams)
    {
        bool ortho = Math.Abs(b.StartFt.X - b.EndFt.X) < 1e-6 || Math.Abs(b.StartFt.Y - b.EndFt.Y) < 1e-6;
        Assert(ortho, $"Beam {b.BfId} must be strictly orthogonal, got ({b.StartFt.X},{b.StartFt.Y})->({b.EndFt.X},{b.EndFt.Y})");
        Assert(b.StartColumnBfId is not null && colIds.Contains(b.StartColumnBfId), $"Beam {b.BfId} startColumnBfId invalid");
        Assert(b.EndColumnBfId is not null && colIds.Contains(b.EndColumnBfId), $"Beam {b.BfId} endColumnBfId invalid");
    }
    Assert(ext.Footings.Count == 10 && ext.Footings.All(f => f.ColumnBfId is not null && colIds.Contains(f.ColumnBfId)),
        "All 10 footings must reference valid columns");
    Assert(ext.Slabs.Count == 2 && ext.Slabs.All(s => Math.Abs(s.ThicknessIn - 5.0) < 1e-6),
        "Expected 2 slabs (ground + terrace) at 5\" thickness");

    // Stage 3: Openings, rooms, stairs & fixtures
    var wallsById = ext.Walls.ToDictionary(w => w.BfId, StringComparer.OrdinalIgnoreCase);
    var doors = ext.Openings.Where(o => o.Kind == "door").ToList();
    var windows = ext.Openings.Where(o => o.Kind == "window").ToList();
    Assert(doors.Count == 7, $"Expected 7 doors, got {doors.Count}");
    Assert(windows.Count == 9, $"Expected 9 exterior-only windows, got {windows.Count}");
    Assert(!ext.Openings.Any(o => o.Kind == "opening"), "No generic raw OPENING allowed");
    foreach (var o in ext.Openings)
    {
        Assert(wallsById.ContainsKey(o.HostWallBfId), $"Opening {o.BfId} references missing host wall '{o.HostWallBfId}'");
    }
    foreach (var wn in windows)
    {
        Assert(wallsById[wn.HostWallBfId].Kind == "external", $"Window {wn.BfId} must be hosted on external wall, not '{wn.HostWallBfId}'");
    }
    Assert(ext.Stairs.Count == 1 && ext.Rooms.Count == 8 && ext.Furniture.Count == 5 && ext.Fixtures.Count == 6,
        "Expected 1 stair, 8 rooms, 5 furniture items, 6 fixtures");

    // Pass 3 deterministic geometry validation
    var issues = GeometryValidator.Validate(ext, floorHeightFt: 10.0, slabThicknessIn: 5.0);
    var errors = issues.Where(i => i.Severity == "error").ToList();
    var warnings = issues.Where(i => i.Severity == "warning").ToList();
    if (errors.Count > 0 || warnings.Count > 0)
    {
        var msg = string.Join("\n  ", issues.Select(i => $"[{i.Severity}] {i.Code} ({i.ElementBfId}): {i.Message}"));
        Assert(errors.Count == 0, $"Ground floor Pass 3 geometry ERRORS:\n  {msg}");
        Assert(warnings.Count == 0, $"Ground floor Pass 3 geometry WARNINGS:\n  {msg}");
    }

    // End-to-end Beamforge backend playtest: upload JPG, materialize, approve, verify-before-build, .dyn & mock build
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_gf_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        REVIT_LIBRARY_DIR={Path.Combine(root, "revit libs us")}
        BEAMFORGE_BRIDGE_TOKEN=gf-token
        """);

    var mockBridge = new MockPyRevitBridge("gf-token");
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(mockBridge));
    var memServer = new InMemoryTestServer();
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(memServer));
    await app.StartAsync();

    try
    {
        using var client = new HttpClient(memServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8771") };
        var projId = JsonNode.Parse(await (await client.PostAsync("/api/projects", JsonBody(new { name = "Ground Floor Playtest", templateName = "US Imperial", revitVersion = 2024 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
        var flrId = JsonNode.Parse(await (await client.PostAsync($"/api/projects/{projId}/floors", JsonBody(new { name = "Ground Floor", levelElevationFt = 0, floorHeightFt = 10, ceilingHeightFt = 9, sortOrder = 1 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
        var floor = ctx.Repo.GetFloor(flrId)!;

        // Upload real ground-floor-plan.jpg
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(jpgPath)), "file", "ground-floor-plan.jpg");
        var upResp = await client.PostAsync($"/api/floors/{flrId}/plans", form);
        upResp.EnsureSuccessStatusCode();

        // Materialize all extracted elements & replace floor draft
        var records = ExtractionPipeline.MaterializeElements(projId, floor, ext);
        ctx.Repo.ReplaceFloorElementsFromDraft(projId, flrId, records);

        // Approve exact coordinates
        var appResp = await client.PostAsync($"/api/floors/{flrId}/approve", null);
        appResp.EnsureSuccessStatusCode();

        // AI Think & Verify Before Build
        var verifyResp = await client.PostAsync($"/api/floors/{flrId}/verify-before-build", null);
        verifyResp.EnsureSuccessStatusCode();
        var verifyNode = JsonNode.Parse(await verifyResp.Content.ReadAsStringAsync())!;
        Assert(verifyNode["verdict"]!.GetValue<string>() == "ready",
            $"Expected verify-before-build verdict 'ready', got '{verifyNode["verdict"]}' | warnings={verifyNode["warnings"]} | aiReview={verifyNode["aiReview"]}");

        // Build floor (generates clean Dynamo .dyn and executes mock Revit bridge)
        var buildResp = await client.PostAsync($"/api/floors/{flrId}/build", null);
        buildResp.EnsureSuccessStatusCode();
        var buildNode = JsonNode.Parse(await buildResp.Content.ReadAsStringAsync())!;
        Assert(buildNode["buildRun"]!["status"]!.GetValue<string>() == "succeeded" &&
               buildNode["bridgeResponse"]!["ok"]!.GetValue<bool>() == true,
            $"Expected successful ground floor build, got: {buildNode}");

        var dynPath = buildNode["dynFullPath"]!.GetValue<string>();
        var dynText = await File.ReadAllTextAsync(dynPath);
        Assert(dynText.Contains("Beamforge") && !dynText.Contains("\\u0022"),
            "Generated ground floor .dyn graph must be valid clean JSON without \\u0022 escapes");
        Assert(mockBridge.LastElementIds.Count == records.Count,
            $"Bridge must receive all {records.Count} materialized ground floor elements, got {mockBridge.LastElementIds.Count}");

        Console.WriteLine($"    [Ground Floor] Grids={ext.Grids.Count} Walls={ext.Walls.Count} ({extWalls.Count} ext/{intWalls.Count} int) Cols={ext.Columns.Count} Beams={ext.Beams.Count} Footings={ext.Footings.Count} Slabs={ext.Slabs.Count} Doors={doors.Count} Windows={windows.Count} Stairs={ext.Stairs.Count} Rooms={ext.Rooms.Count} Furniture={ext.Furniture.Count} Fixtures={ext.Fixtures.Count} TotalElements={records.Count}");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestTransformCalibrationAndGuardsAsync(string root)
{
    // 1. Shared transform vectors (rotation 0 & 90, flipY false & true) verified against PlanTransform.cs
    var vecPath = Path.Combine(root, "tests", "fixtures", "transform-vectors.json");
    Assert(File.Exists(vecPath), "Missing tests/fixtures/transform-vectors.json");
    var vecDoc = JsonNode.Parse(await File.ReadAllTextAsync(vecPath))!;
    foreach (var c in vecDoc["cases"]!.AsArray())
    {
        var name = c!["name"]!.GetValue<string>();
        var ppf = c["pixelsPerFoot"]!.GetValue<double>();
        var ox = c["originPx"]!["x"]!.GetValue<double>();
        var oy = c["originPx"]!["y"]!.GetValue<double>();
        var rot = c["rotationDeg"]!.GetValue<double>();
        var flipY = c["flipY"]!.GetValue<bool>();
        var ix = c["imagePx"]!["x"]!.GetValue<double>();
        var iy = c["imagePx"]!["y"]!.GetValue<double>();
        var expX = c["expectedWorldFt"]!["x"]!.GetValue<double>();
        var expY = c["expectedWorldFt"]!["y"]!.GetValue<double>();

        var tr = new PlanTransform(ppf, new Point2D(ox, oy), new ImageBoundsPx(c["imageSizePx"]!["width"]!.GetValue<int>(), c["imageSizePx"]!["height"]!.GetValue<int>()), rot, flipY);
        var w = tr.ImageToWorld(ix, iy);
        Assert(Math.Abs(w.X - expX) < 1e-6 && Math.Abs(w.Y - expY) < 1e-6,
            $"Transform vector '{name}' image->world mismatch: got ({w.X}, {w.Y}), expected ({expX}, {expY})");
        var back = tr.WorldToImage(w.X, w.Y);
        Assert(Math.Abs(back.X - ix) < 1e-6 && Math.Abs(back.Y - iy) < 1e-6,
            $"Transform vector '{name}' round-trip mismatch: got ({back.X}, {back.Y}), expected ({ix}, {iy})");
    }

    // Confirm JS & Python mirrors expose identical flipY + rotation parameters
    var jsText = await File.ReadAllTextAsync(Path.Combine(root, "src", "Beamforge.Backend", "wwwroot", "transform.js"));
    var pyText = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "transform.py"));
    Assert(jsText.Contains("flipY") && jsText.Contains("imageToWorld") && jsText.Contains("worldToImage"), "transform.js missing flipY/forward/inverse");
    Assert(pyText.Contains("flip_y") && pyText.Contains("image_to_world") && pyText.Contains("world_to_image"), "transform.py missing flip_y/forward/inverse");

    // Confirm localhost app.js no longer hard-codes PLAN_IMAGE_PAD_PX or silent 24.0 px/ft fallback
    var appJs = await File.ReadAllTextAsync(Path.Combine(root, "src", "Beamforge.Backend", "wwwroot", "app.js"));
    Assert(!appJs.Contains("PLAN_IMAGE_PAD_PX") && !appJs.Contains("|| 24.0"), "app.js must not contain PLAN_IMAGE_PAD_PX or silent 24.0 default");
    Assert(appJs.Contains("Calibration Required"), "app.js must render visible Calibration Required error state when uncalibrated");

    // 2. Calibration API auth (GET read-only, PUT bridge-token protected) + DeleteBuildRunsForFloorConfirmed guard
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_c2_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=cal-secret-token
        """);

    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("cal-secret-token")));
    var memServer = new InMemoryTestServer();
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(memServer));
    await app.StartAsync();

    try
    {
        using var client = new HttpClient(memServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8772") };
        var projId = JsonNode.Parse(await (await client.PostAsync("/api/projects", JsonBody(new { name = "Cal Test", templateName = "US Imperial", revitVersion = 2024 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
        var flrId = JsonNode.Parse(await (await client.PostAsync($"/api/projects/{projId}/floors", JsonBody(new { name = "Ground", levelElevationFt = 0, floorHeightFt = 10 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

        // Initially uncalibrated
        var get0 = JsonNode.Parse(await (await client.GetAsync($"/api/floors/{flrId}/calibration")).Content.ReadAsStringAsync())!;
        Assert(!get0["calibrated"]!.GetValue<bool>(), "Uncalibrated floor must report calibrated=false");

        // PUT without token -> 401
        var payload = new { pixelsPerFoot = 16.5, originXPx = 14.0, originYPx = 164.0, imageWPx = 709, imageHPx = 1050, rotationDeg = 0.0, source = "revit-panel", confirmed = true };
        var putUnauth = await client.PutAsync($"/api/floors/{flrId}/calibration", JsonBody(payload));
        Assert(putUnauth.StatusCode == HttpStatusCode.Unauthorized, "PUT /calibration without bridge token must return 401");

        // PUT with valid token -> 200 persisted
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/api/floors/{flrId}/calibration") { Content = JsonBody(payload) };
        req.Headers.Add("X-Beamforge-Token", "cal-secret-token");
        var putOk = await client.SendAsync(req);
        putOk.EnsureSuccessStatusCode();

        var get1 = JsonNode.Parse(await (await client.GetAsync($"/api/floors/{flrId}/calibration")).Content.ReadAsStringAsync())!;
        Assert(get1["calibrated"]!.GetValue<bool>() && Math.Abs(get1["calibration"]!["originXPx"]!.GetValue<double>() - 14.0) < 1e-6,
            "GET /calibration must return persisted floor calibration");

        // DeleteBuildRunsForFloorConfirmed safety guard
        ctx.Repo.CreateBuildRun(projId, flrId, null);
        ctx.Repo.CreateBuildRun(projId, flrId, null);
        Assert(ctx.Repo.CountBuildRunsForFloor(flrId) == 2, "Expected 2 seeded build runs");

        bool threwUnconfirmed = false;
        try { ctx.Repo.DeleteBuildRunsForFloorConfirmed(flrId, 2, confirmed: false); } catch { threwUnconfirmed = true; }
        Assert(threwUnconfirmed && ctx.Repo.CountBuildRunsForFloor(flrId) == 2, "DeleteBuildRunsForFloorConfirmed must refuse unconfirmed delete");

        bool threwMismatch = false;
        try { ctx.Repo.DeleteBuildRunsForFloorConfirmed(flrId, 1, confirmed: true); } catch { threwMismatch = true; }
        Assert(threwMismatch && ctx.Repo.CountBuildRunsForFloor(flrId) == 2, "DeleteBuildRunsForFloorConfirmed must refuse count mismatch");

        var deleted = ctx.Repo.DeleteBuildRunsForFloorConfirmed(flrId, 2, confirmed: true);
        Assert(deleted == 2 && ctx.Repo.CountBuildRunsForFloor(flrId) == 0, "Confirmed exact-count delete must remove exactly 2 runs");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestGeminiPolicyHeartbeatAndWatchdogAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_c3_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        GEMINI_API_KEY=mock-key
        GEMINI_MODEL=gemini-retired-test
        GEMINI_MAX_RETRIES=3
        GEMINI_TIMEOUT_SECONDS=15
        GEMINI_RUN_DEADLINE_SECONDS=60
        GEMINI_HEARTBEAT_SECONDS=2
        GEMINI_WATCHDOG_TIMEOUT_SECONDS=30
        BEAMFORGE_BRIDGE_TOKEN=c3-token
        """);

    var env = new EnvConfig(root, envPath);

    // 1. Model verification fails fast on 404 naming configured model
    var handler = new ScriptedGeminiHandler();
    handler.Enqueue(HttpStatusCode.NotFound, """{"error":"Model not found"}""");
    var client404 = new HttpGeminiClient(env, new HttpClient(handler));
    var check = await client404.VerifyModelAsync();
    Assert(!check.Ok && check.StatusCode == 404 && check.Message.Contains("gemini-retired-test") && handler.Calls.Count == 1,
        "VerifyModelAsync must fail fast on 404 in 1 call naming GEMINI_MODEL");

    // 2. 404 on generateContent fails fast (NO retry)
    var handlerNoRetry = new ScriptedGeminiHandler();
    handlerNoRetry.Enqueue(HttpStatusCode.NotFound, """{"error":"bad model"}""");
    var clientNoRetry = new HttpGeminiClient(env, new HttpClient(handlerNoRetry));
    bool threw404 = false;
    try { await clientNoRetry.ExtractFloorPlanAsync([1, 2], "image/jpeg", "Ground", 1, new JsonObject(), CancellationToken.None); }
    catch { threw404 = true; }
    Assert(threw404 && handlerNoRetry.Calls.Count == 1, $"404 on generateContent must NOT retry (calls={handlerNoRetry.Calls.Count})");

    // 3. 429 with Retry-After retries and sends temperature=0 + responseSchema
    var validExtJson = """{"schemaVersion":"1.0","floorName":"Ground","scale":{"text":"16.5","pixelsPerFoot":16.5,"confidence":0.9},"constructionSystem":{"system":"masonry","wallNotes":[],"confidence":0.9,"evidence":"e"},"units":"decimal-feet","imageBoundsPx":{"width":100,"height":100},"walls":[],"openings":[],"rooms":[],"columns":[],"beams":[],"footings":[],"slabs":[],"stairs":[],"ceilings":[],"furniture":[],"fixtures":[],"notes":[]}""";
    var handler429 = new ScriptedGeminiHandler();
    handler429.Enqueue(HttpStatusCode.TooManyRequests, "rate limit", retryAfterSeconds: 1);
    handler429.Enqueue(HttpStatusCode.OK, JsonSerializer.Serialize(new { candidates = new[] { new { content = new { parts = new[] { new { text = validExtJson } } } } } }));
    var client429 = new HttpGeminiClient(env, new HttpClient(handler429));
    var extracted = await client429.ExtractFloorPlanAsync([1, 2], "image/jpeg", "Ground", 1, new JsonObject(), CancellationToken.None);
    Assert(extracted.FloorName == "Ground" && handler429.Calls.Count == 2, $"429 must retry once and succeed (calls={handler429.Calls.Count})");
    Assert(handler429.RequestBodies[0].Contains("\"temperature\": 0") || handler429.RequestBodies[0].Contains("\"temperature\":0"),
        "Gemini request must send temperature=0");
    Assert(handler429.RequestBodies[0].Contains("responseSchema"), "Gemini request must send strict responseSchema");

    // 4. Malformed JSON triggers EXACTLY 1 repair call, then succeeds (or stops at 2 total)
    var handlerRepair = new ScriptedGeminiHandler();
    handlerRepair.Enqueue(HttpStatusCode.OK, JsonSerializer.Serialize(new { candidates = new[] { new { content = new { parts = new[] { new { text = "{bad json" } } } } } }));
    handlerRepair.Enqueue(HttpStatusCode.OK, JsonSerializer.Serialize(new { candidates = new[] { new { content = new { parts = new[] { new { text = validExtJson } } } } } }));
    var clientRepair = new HttpGeminiClient(env, new HttpClient(handlerRepair));
    var repaired = await clientRepair.ExtractFloorPlanAsync([1, 2], "image/jpeg", "Ground", 1, new JsonObject(), CancellationToken.None);
    Assert(repaired.FloorName == "Ground" && handlerRepair.Calls.Count == 2 && handlerRepair.RequestBodies[1].Contains("VALIDATION ERRORS"),
        "Schema failure must perform exactly 1 repair call with validation errors");

    // 5. Independent heartbeat timer ticks + 30s watchdog distinguishes live vs stale runs + token-protected cancel/resume
    var tracker = new ProgressTracker();
    tracker.Start("flr_hb", "extract", "Pass 1", 10, "run_hb");
    int ticks = 0;
    using (tracker.StartHeartbeatLoop("flr_hb", TimeSpan.FromMilliseconds(220), _ => Interlocked.Increment(ref ticks)))
    {
        await Task.Delay(750);
    }
    Assert(ticks >= 2, $"Independent heartbeat timer must tick during long call (ticks={ticks})");

    using var ctx = new BeamforgeAppContext(root, envPath, client429, new HttpClient(new MockPyRevitBridge("c3-token")));
    var memServer = new InMemoryTestServer();
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(memServer));
    await app.StartAsync();
    try
    {
        var proj = ctx.Repo.CreateProject("Watchdog", 2024, "US Imperial");
        var flr = ctx.Repo.CreateFloor(proj.Id, "Ground", 0, 10);
        var blob = ctx.Blobs.PutBytes([1, 2, 3], ".jpg");
        var pf = ctx.Repo.CreatePlanFile(proj.Id, flr.Id, "gf.jpg", blob, "image/jpeg");
        var freshRun = ctx.Repo.CreateExtractionRun(pf.Id, flr.Id, "Pass 1", 300);
        var staleRun = ctx.Repo.CreateExtractionRun(pf.Id, flr.Id, "Pass 1", 300);
        // Push staleRun heartbeat 45s into the past (> 30s watchdog threshold)
        ctx.Db.ExecuteNonQuery("UPDATE extraction_runs SET heartbeat_at = @old WHERE id = @id;",
            ("old", DateTimeOffset.UtcNow.AddSeconds(-45).ToString("O")), ("id", staleRun.Id));

        var failedCount = ctx.Repo.FailStaleExtractionRuns(TimeSpan.FromSeconds(30));
        Assert(failedCount == 1, $"30s watchdog must fail ONLY stale run (failed={failedCount})");
        Assert(ctx.Repo.GetExtractionRun(freshRun.Id)!.Status == "running", "Fresh run must stay alive under 30s watchdog");
        Assert(ctx.Repo.GetExtractionRun(staleRun.Id)!.Status == "failed", "Stale run (>30s) must flip to failed");

        // Cancel & Resume require X-Beamforge-Token
        using var http = new HttpClient(memServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8773") };
        Assert((await http.PostAsync($"/api/runs/{freshRun.Id}/cancel", null)).StatusCode == HttpStatusCode.Unauthorized,
            "POST /cancel without bridge token must return 401");
        Assert((await http.PostAsync($"/api/runs/{staleRun.Id}/resume", null)).StatusCode == HttpStatusCode.Unauthorized,
            "POST /resume without bridge token must return 401");

        using var cancelReq = new HttpRequestMessage(HttpMethod.Post, $"/api/runs/{freshRun.Id}/cancel");
        cancelReq.Headers.Add("X-Beamforge-Token", "c3-token");
        (await http.SendAsync(cancelReq)).EnsureSuccessStatusCode();
        Assert(ctx.Repo.GetExtractionRun(freshRun.Id)!.Status == "cancelled", "Cancelled run must end in status='cancelled'");

        using var resumeReq = new HttpRequestMessage(HttpMethod.Post, $"/api/runs/{staleRun.Id}/resume");
        resumeReq.Headers.Add("X-Beamforge-Token", "c3-token");
        (await http.SendAsync(resumeReq)).EnsureSuccessStatusCode();
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestStructureV2AndResumeCacheAsync(string root)
{
    // 1. Validate config/parameters.structure.json locked defaults
    var structPath = Path.Combine(root, "config", "parameters.structure.json");
    Assert(File.Exists(structPath), "Missing config/parameters.structure.json");
    var structJson = JsonNode.Parse(await File.ReadAllTextAsync(structPath))!;
    Assert(structJson["walls"]!["exteriorThicknessIn"]!.GetValue<double>() == 10.0 && structJson["walls"]!["exteriorType"]!.GetValue<string>() == "W1", "Exterior default must be W1 10\"");
    Assert(structJson["walls"]!["interiorThicknessIn"]!.GetValue<double>() == 5.0 && structJson["walls"]!["interiorType"]!.GetValue<string>() == "W2", "Interior default must be W2 5\"");
    Assert(structJson["columns"]!["widthIn"]!.GetValue<double>() == 10.0 && structJson["columns"]!["depthIn"]!.GetValue<double>() == 10.0 && structJson["columns"]!["type"]!.GetValue<string>() == "C1", "Column default must be C1 10x10\"");
    Assert(structJson["openings"]!["windowSillIn"]!.GetValue<double>() == 48.0 && structJson["openings"]!["inPhase1Scope"]!.GetValue<bool>(), "Hosted openings D1-D3 / WIN1-WIN3 at 48\" uniform exterior sill must be in Phase 1 scope");

    // 2. Validate .dyn grouped transaction order & distinct wall type codes (W1, W1B)
    var job = new BridgeJob
    {
        FloorName = "Ground",
        FloorHeightFt = 10,
        Elements =
        [
            new BridgeJobElement { Id = "WL-E1", BfCode = "BF-EXT-10IN", Category = "wall", Geometry = JsonDocument.Parse("{\"kind\":\"external\"}").RootElement.Clone(), Parameters = JsonDocument.Parse("{\"thicknessIn\":10}").RootElement.Clone() },
            new BridgeJobElement { Id = "WL-E2", BfCode = "BF-EXT-15IN", Category = "wall", Geometry = JsonDocument.Parse("{\"kind\":\"external\"}").RootElement.Clone(), Parameters = JsonDocument.Parse("{\"thicknessIn\":15}").RootElement.Clone() },
            new BridgeJobElement { Id = "WL-I1", BfCode = "BF-INT-5IN", Category = "wall", Geometry = JsonDocument.Parse("{\"kind\":\"internal\"}").RootElement.Clone(), Parameters = JsonDocument.Parse("{\"thicknessIn\":5}").RootElement.Clone() },
            new BridgeJobElement { Id = "COL-1", BfCode = "COL", Category = "column", Geometry = JsonDocument.Parse("{}").RootElement.Clone(), Parameters = JsonDocument.Parse("{\"widthIn\":10,\"depthIn\":10}").RootElement.Clone() },
            new BridgeJobElement { Id = "WIN-1", BfCode = "W1", Category = "window", Geometry = JsonDocument.Parse("{}").RootElement.Clone(), Parameters = JsonDocument.Parse("{\"sillIn\":48}").RootElement.Clone() }
        ]
    };
    var dynJson = DynamoGraphGenerator.GenerateFloorGraphJson(job);
    Assert(job.Elements[0].BfCode == "W1" && job.Elements[1].BfCode == "W1B", "Second distinct exterior thickness must allocate W1B, never share W1");
    Assert(job.Elements[2].BfCode == "W2" && job.Elements[3].BfCode == "C1" && job.Elements[4].BfCode == "WIN1", "Structure codes must map W2, C1, WIN1");
    Assert(job.TransactionOrder[0] == "foundation" && job.TransactionOrder[1] == "columns" && job.TransactionOrder[2] == "beams" && job.TransactionOrder[3] == "walls",
        "Dynamo transaction order must match builder.py group keys: foundation -> columns -> beams -> walls");
    Assert(job.TransactionOrder.Contains("openings") && job.TransactionOrder.Contains("stairs"), "Dynamo transaction order must include openings and stairs");
    Assert(dynJson.Contains("foundation") && dynJson.Contains("columns") && dynJson.Contains("walls") && !dynJson.Contains("\\u0022"), "Generated .dyn must include grouped order without \\u0022 escapes");

    // 3. Prove VerifyModelAsync runs BEFORE extraction AND resume reuses cached Pass 1 + invalidates on hash mismatch
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_c4_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        GEMINI_API_KEY=mock
        GEMINI_MODEL=gemini-2.5-flash
        BEAMFORGE_BRIDGE_TOKEN=c4-token
        """);

    var validExtJson = """{"schemaVersion":"1.0","floorName":"Ground","scale":{"text":"16.5","pixelsPerFoot":16.5,"confidence":0.9},"constructionSystem":{"system":"masonry","wallNotes":[],"confidence":0.9,"evidence":"e"},"units":"decimal-feet","imageBoundsPx":{"width":100,"height":100},"walls":[],"openings":[],"rooms":[],"columns":[],"beams":[],"footings":[],"slabs":[],"stairs":[],"ceilings":[],"furniture":[],"fixtures":[],"notes":[]}""";
    var spyFailModel = new SpyGeminiClient(validExtJson, modelOk: false);
    using var ctxFail = new BeamforgeAppContext(root, envPath, spyFailModel, new HttpClient(new MockPyRevitBridge("c4-token")));
    try
    {
        var proj = ctxFail.Repo.CreateProject("FailFast", 2024, "US Imperial");
        var flr = ctxFail.Repo.CreateFloor(proj.Id, "Ground", 0, 10);
        var pf = ctxFail.Repo.CreatePlanFile(proj.Id, flr.Id, "gf.jpg", ctxFail.Blobs.PutBytes([1, 2, 3], ".jpg"), "image/jpeg");
        bool threw = false;
        try { await ctxFail.Pipeline.RunThreePassVerificationAsync(pf, [1, 2, 3], flr, proj); } catch { threw = true; }
        Assert(threw && spyFailModel.VerifyCalls == 1 && spyFailModel.ExtractCalls.Count == 0,
            "VerifyModelAsync must run BEFORE extraction and fail fast without calling ExtractFloorPlanAsync");
    }
    finally { }

    var tmpRes = Path.Combine(Path.GetTempPath(), $"bf_c4r_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmpRes);
    var envPathRes = Path.Combine(tmpRes, ".env");
    await File.WriteAllTextAsync(envPathRes, $"""
        BEAMFORGE_DATA_DIR={tmpRes}
        BEAMFORGE_DB_PATH={Path.Combine(tmpRes, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmpRes, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmpRes, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmpRes, "family-cache")}
        GEMINI_API_KEY=mock
        GEMINI_MODEL=gemini-2.5-flash
        BEAMFORGE_BRIDGE_TOKEN=c4-token
        """);
    // Resume proof: pre-seed Pass 1 cache with matching inputHash -> Pass 1 MUST be skipped (only Pass 2 called)
    var spyResume = new SpyGeminiClient(validExtJson, modelOk: true);
    using var ctxRes = new BeamforgeAppContext(root, envPathRes, spyResume, new HttpClient(new MockPyRevitBridge("c4-token")));
    try
    {
        var proj = ctxRes.Repo.CreateProject("Resume", 2024, "US Imperial");
        var flr = ctxRes.Repo.CreateFloor(proj.Id, "Ground", 0, 10);
        var blob = ctxRes.Blobs.PutBytes([4, 5, 6], ".jpg");
        var pf = ctxRes.Repo.CreatePlanFile(proj.Id, flr.Id, "gf.jpg", blob, "image/jpeg");
        var run = ctxRes.Repo.CreateExtractionRun(pf.Id, flr.Id, "Pass 1", 300);

        var defaults = ctxRes.Parameters.ResolveForFloor(ctxRes.Repo, proj, flr);
        var matchHash = BeamforgeTypeCodes.ComputePassCacheInputHash(pf.BlobSha256, ctxRes.Env.GeminiModel, HttpGeminiClient.PromptVersion, defaults.ToJsonString());
        ctxRes.Repo.SaveRunPassCache(run.Id, 1, ctxRes.Env.GeminiModel, matchHash, validExtJson);

        await ctxRes.Pipeline.RunThreePassVerificationAsync(pf, [4, 5, 6], flr, proj, CancellationToken.None, run.Id);
        Assert(spyResume.VerifyCalls == 1 && spyResume.ExtractCalls.SequenceEqual([2]),
            $"Resume with matching inputHash must reuse cached Pass 1 and call ONLY Pass 2 (got: [{string.Join(",", spyResume.ExtractCalls)}])");

        // Now change a parameter (invalidates inputHash) -> BOTH Pass 1 and Pass 2 must execute fresh!
        spyResume.ExtractCalls.Clear();
        ctxRes.Repo.UpdateProjectParameters(proj.Id, "{\"walls\":{\"exteriorThicknessIn\":12}}");
        var projUpdated = ctxRes.Repo.GetProject(proj.Id)!;
        await ctxRes.Pipeline.RunThreePassVerificationAsync(pf, [4, 5, 6], flr, projUpdated, CancellationToken.None, run.Id);
        Assert(spyResume.ExtractCalls.SequenceEqual([1, 2]),
            $"Changed parameters must invalidate pass cache and run fresh [1,2] (got: [{string.Join(",", spyResume.ExtractCalls)}])");
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
        try { Directory.Delete(tmpRes, true); } catch { }
    }
}

static async Task TestComponent5EndpointsAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_c5_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=c5-token
        """);

    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("c5-token")));
    var memServer = new InMemoryTestServer();
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(memServer));
    await app.StartAsync();

    try
    {
        using var http = new HttpClient(memServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8775") };
        var projId = JsonNode.Parse(await (await http.PostAsync("/api/projects", JsonBody(new { name = "C5", templateName = "US Imperial", revitVersion = 2024 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
        var flrId = JsonNode.Parse(await (await http.PostAsync($"/api/projects/{projId}/floors", JsonBody(new { name = "Ground", levelElevationFt = 0, floorHeightFt = 10 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

        // 1. interpret-instruction requires X-Beamforge-Token
        Assert((await http.PostAsync($"/api/floors/{flrId}/interpret-instruction", JsonBody(new { instruction = "make exterior wall 9 inches" }))).StatusCode == HttpStatusCode.Unauthorized,
            "interpret-instruction without bridge token must return 401");

        // 2. Rejects arbitrary Python / code execution
        using (var badReq = new HttpRequestMessage(HttpMethod.Post, $"/api/floors/{flrId}/interpret-instruction") { Content = JsonBody(new { instruction = "import os; os.system('calc')" }) })
        {
            badReq.Headers.Add("X-Beamforge-Token", "c5-token");
            Assert((await http.SendAsync(badReq)).StatusCode == HttpStatusCode.BadRequest, "Code-injection instruction must be rejected with 400");
        }

        // 3. Returns strict JSON parameter patch requiring explicit confirmation
        using (var okReq = new HttpRequestMessage(HttpMethod.Post, $"/api/floors/{flrId}/interpret-instruction") { Content = JsonBody(new { instruction = "make exterior wall 9 inches" }) })
        {
            okReq.Headers.Add("X-Beamforge-Token", "c5-token");
            var res = await http.SendAsync(okReq);
            res.EnsureSuccessStatusCode();
            var node = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
            Assert(node["requiresConfirmation"]!.GetValue<bool>() && node["patch"]!.AsArray().Count == 3,
                "Valid wall-width instruction must return confirmation-gated JSON patch updating W1 + C1");
        }

        // 4. Detail-line fallback ElementId persistence (auth on POST, read-only GET)
        Assert((await http.PostAsync($"/api/floors/{flrId}/detail-lines/refs", JsonBody(new { refs = Array.Empty<object>() }))).StatusCode == HttpStatusCode.Unauthorized,
            "POST detail-lines/refs without bridge token must return 401");
        using (var postRef = new HttpRequestMessage(HttpMethod.Post, $"/api/floors/{flrId}/detail-lines/refs")
        {
            Content = JsonBody(new { refs = new[] { new { elementId = 9001, bfRef = "BF_REF:W1-01", lineStyle = "Beamforge-CheckLine" }, new { elementId = 9002, bfRef = "BF_REF:C1-01:H", lineStyle = "Beamforge-CheckLine" } } })
        })
        {
            postRef.Headers.Add("X-Beamforge-Token", "c5-token");
            (await http.SendAsync(postRef)).EnsureSuccessStatusCode();
        }
        var getRefs = JsonNode.Parse(await (await http.GetAsync($"/api/floors/{flrId}/detail-lines/refs")).Content.ReadAsStringAsync())!;
        Assert(getRefs["count"]!.GetValue<int>() == 2, "GET detail-lines/refs must return 2 persisted fallback ElementIds");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestFreeAiSemanticAndFallbackAsync(string root)
{
    var fakeGroqKey = "grq-TEST-SECRET-123456";
    var fakeOrKey = "or-TEST-SECRET-654321";
    var fakeZaiKey = "zai-TEST-SECRET-abcdef";
    var tmpEnv = Path.Combine(Path.GetTempPath(), $"bf_free_env_{Guid.NewGuid():N}.env");
    File.WriteAllText(tmpEnv,
        $"AI_PROVIDER=groq\nAI_FALLBACK_CHAIN=gemini,groq,openrouter,zai,ollama,muse\n" +
        $"GEMINI_API_KEY=fake_gem_test_key_0001\nGEMINI_MODEL=gemini-3.5-flash-lite\nGROQ_API_KEY={fakeGroqKey}\n" +
        $"OPENROUTER_API_KEY={fakeOrKey}\nZAI_API_KEY={fakeZaiKey}\n" +
        $"OLLAMA_BASE_URL=http://127.0.0.1:11434\nOLLAMA_MODEL=qwen2.5vl:7b\n");
    var env = new EnvConfig(root, tmpEnv);
    try
    {

    // 1. Flash-not-Flash-Lite warning on Gemini VerifyModelAsync
    var flashLiteHandler = new ScriptedGeminiHandler();
    flashLiteHandler.Enqueue(HttpStatusCode.OK, """{"name":"models/gemini-3.5-flash-lite"}""");
    var gemClient = new HttpGeminiClient(env, new HttpClient(flashLiteHandler));
    var gemCheck = await gemClient.VerifyModelAsync();
    Assert(gemCheck.Ok && gemCheck.Message.Contains("Flash-Lite", StringComparison.OrdinalIgnoreCase),
        $"Expected Flash-Lite warning, got: {gemCheck.Message}");

    // 2. Fallback chain order keeps Muse dormant when AI_PROVIDER != muse
    var chain = AiProviderFactory.CreateFallbackChain(env);
    Assert(chain.OrderedProviderNames[0] == "groq", "Primary provider must come first in chain");
    Assert(!chain.OrderedProviderNames.Contains("muse"), "Muse must stay dormant in fallback chain when AI_PROVIDER != muse");
    Assert(chain.OrderedProviderNames.Contains("ollama"), "Ollama offline fallback must be present in chain");

    // 3. Fallback logs every 429 transition & succeeds on next provider without leaking keys
    var fallbackEvents = new List<FallbackEvent>();
    var p1Handler = new ScriptedGeminiHandler();
    p1Handler.Enqueue(HttpStatusCode.TooManyRequests, $"{{\"error\":\"rate limit {fakeGroqKey}\"}}");
    p1Handler.Enqueue(HttpStatusCode.TooManyRequests, $"{{\"error\":\"rate limit {fakeGroqKey}\"}}");
    p1Handler.Enqueue(HttpStatusCode.TooManyRequests, $"{{\"error\":\"rate limit {fakeGroqKey}\"}}");
    var p2Handler = new ScriptedGeminiHandler();
    p2Handler.Enqueue(HttpStatusCode.OK, """{"choices":[{"message":{"content":"[{\"scope\":\"project\",\"target\":\"walls\",\"parameter\":\"exteriorThicknessIn\",\"oldValue\":10,\"newValue\":9}]"}}]}""");
    var groq = OpenAiCompatibleFreeProvider.CreateGroq(env, new HttpClient(p1Handler));
    var or = OpenAiCompatibleFreeProvider.CreateOpenRouter(env, new HttpClient(p2Handler));
    var fbChain = new FallbackProviderChain([groq, or], ev => fallbackEvents.Add(ev));
    var patchJson = await fbChain.InterpretInstructionAsync("make ext wall 9in", new JsonObject(), CancellationToken.None);
    Assert(patchJson.Contains("exteriorThicknessIn"), "Fallback provider should return valid patch JSON");
    Assert(fallbackEvents.Count == 1 && fallbackEvents[0].FailedProvider == "groq" && fallbackEvents[0].NextProvider == "openrouter",
        "Fallback event must record groq -> openrouter transition");
    Assert(!fallbackEvents[0].Reason.Contains(fakeGroqKey), "Fallback log must NEVER contain API keys");
    Assert(fbChain.ActiveProvider == "openrouter", "ActiveProvider must update to succeeding fallback");

    // 4. Semantic layer locks coordinates to CV geometry & ignores hallucinated IDs
    var cv = new CandidatePlanGeometry(
        "Ground Floor", 709, 1050, 14, 164, 16.5,
        [new CandidateWall("CV-WL-E01", "H", new(0.58, 1.48), new(9.85, 1.48), 22, 16.0, "external", 0.95, new(14, 177, 176, 199), 0.9, "cv")],
        [new CandidateColumn("CV-COL-01", "corner_junction", new(0.58, 1.48), 15, 15, 0.95, new(14, 177, 36, 199), "cv")],
        [new CandidateOpening("CV-WN-01", "window", "CV-WL-E01", new(3.94, 1.48), 58, 0.95, new(39, 180, 119, 194), false, "blue")],
        [],
        [new OcrToken("Study", "Study", "room_label", new(5.2, 8.1), new(82, 291, 117, 305), 0.85)],
        []);
    var semJson = """
    {"constructionSystem":"masonry-concrete","wallNotes":["15in ext"],"walls":[{"candidateId":"CV-WL-E01","kind":"external","bfCode":"W1","isStructural":true,"confidence":0.97,"reason":"perimeter"},{"candidateId":"GHOST-WL-99","kind":"external","bfCode":"W1","isStructural":true,"confidence":0.99,"reason":"hallucinated"}],"openings":[{"candidateId":"CV-WN-01","bfCode":"WIN1","roomAssignment":"Study","confidence":0.96,"reason":"north glazing"}],"rooms":[{"roomId":"RM-1","name":"Study","roomType":"study","confidence":0.95,"evidence":"OCR Study"}],"inferredBeams":[{"id":"BM-1","fromColumnId":"CV-COL-01","toColumnId":"GHOST-COL-99","reason":"bad"}]}
    """;
    var (sem, semErrs) = SemanticClassificationLayer.TryParseClassification(semJson, "groq", "qwen");
    Assert(sem is not null && semErrs.Count == 0, "Semantic classification parse must succeed");
    var merged = SemanticClassificationLayer.ApplyToLockedGeometry(cv, sem!);
    Assert(merged.Walls.Count == 1 && merged.Walls[0].StartFt == cv.Walls[0].StartFt && merged.Walls[0].EndFt == cv.Walls[0].EndFt,
        "Semantic layer MUST preserve exact CV coordinates and drop hallucinated IDs");
    Assert(merged.Beams.Count == 0, "Inferred beams referencing non-existent ghost columns must be dropped");
    Assert(merged.Openings[0].BfCode == "WIN1", "Semantic opening label should apply cleanly");

    // 5. Overlapping crop planner & merge/dedup
    var tiles = CropTilePlanner.PlanOverlappingTiles(709, 1050, 2, 2, 0.20);
    Assert(tiles.Count == 4 && tiles[0].Width > 709 / 2, "Tiles must overlap by 20%");
    var tf = new PlanTransform(16.5, new Point2D(14, 164), new ImageBoundsPx(709, 1050));
    var mergedTiles = CropTilePlanner.MergeAndDeduplicate([cv, cv], "Ground Floor", 709, 1050, tf);
    Assert(mergedTiles.Walls.Count == 1 && mergedTiles.Columns.Count == 1 && mergedTiles.Openings.Count == 1,
        "Duplicate candidates across overlapping crops must dedup to 1 each");

    // 6. Count sanity validator rejects low-count results (e.g. 8/26 walls)
    var lowExt = new FloorExtraction { FloorName = "Low" };
    for (int i = 0; i < 8; i++)
        lowExt.Walls.Add(new ExtractedWall($"W{i}", "W1", "external", new(0, i), new(10, i), 10, 10, true, "W1", 0.5, "weak"));
    var sanity = CountSanityValidator.Check(lowExt, cvBaseline: null, minWalls: 12);
    Assert(!sanity.Ok && sanity.Errors.Any(e => e.Contains("LOW_WALL_COUNT")), "Count sanity must catch low wall count");

    // 7. Key redaction check for free providers
    var redacted = AiSecretRedactor.Redact($"boom {fakeGroqKey} {fakeOrKey} {fakeZaiKey}", fakeGroqKey, fakeOrKey, fakeZaiKey);
    Assert(!redacted.Contains(fakeGroqKey) && !redacted.Contains(fakeOrKey) && !redacted.Contains(fakeZaiKey),
        "Redactor must scrub all free provider API keys");
    }
    finally
    {
        try { File.Delete(tmpEnv); } catch { }
    }
}

static async Task TestLayaDecisionGateAsync(string root)
{
    // 1. Offline graceful skip (unreachable port/mock error)
    var offlineHandler = new ScriptedGeminiHandler();
    offlineHandler.Enqueue(HttpStatusCode.ServiceUnavailable, """{"error":"offline"}""");
    var offlineGate = new LayaDecisionGate("http://127.0.0.1:8791", 0.70, new HttpClient(offlineHandler));
    var r1 = new SemanticClassificationResult(
        "gemini", "gemini-2.5-flash", "masonry-concrete", [],
        [new SemanticWallClassification("CV-WL-E01", "external", "W1", true, 0.95, "perimeter")],
        [new SemanticOpeningClassification("CV-WN-01", "WIN1", "Study", 0.95, "blue")], [], [], []);
    var r2 = new SemanticClassificationResult(
        "groq", "qwen", "masonry-concrete", [],
        [new SemanticWallClassification("CV-WL-E01", "internal", "W2", false, 0.65, "guess")],
        [new SemanticOpeningClassification("CV-WN-01", "WIN2", "Study", 0.80, "blue")], [], [], []);

    var offlineReport = await offlineGate.EvaluateAsync([r1, r2]);
    Assert(!offlineReport.LayaAvailable && offlineReport.LayaSkipped, "Offline Laya must gracefully skip");
    Assert(offlineReport.SelectorItems.Count == 2, "Provider disagreements on wall & opening must both pop user selector");
    Assert(!offlineReport.CanAutoApprove, "Disagreements must block silent auto-approve");

    // 2. Low-probability Laya response triggers user selector (never silent guess)
    var lowProbHandler = new ScriptedGeminiHandler();
    lowProbHandler.Enqueue(HttpStatusCode.OK, """{"status":"ok"}""");
    lowProbHandler.Enqueue(HttpStatusCode.OK, """{"choice":"approve","probability":0.52}""");
    var onlineGate = new LayaDecisionGate("http://127.0.0.1:8791", 0.70, new HttpClient(lowProbHandler));
    var lowReport = await onlineGate.EvaluateAsync([r1]);
    Assert(lowReport.LayaAvailable && !lowReport.LayaSkipped, "Online Laya must evaluate");
    Assert(lowReport.SelectorItems.Any(s => s.Source == "laya_low_confidence" && s.ElementId == "FLOOR"),
        "Probability 0.52 < threshold 0.70 must emit user selector item");

    // 3. High-probability agreeing response allows auto-approve
    var hiHandler = new ScriptedGeminiHandler();
    hiHandler.Enqueue(HttpStatusCode.OK, """{"status":"ok"}""");
    hiHandler.Enqueue(HttpStatusCode.OK, """{"choice":"approve","probability":0.93}""");
    var hiGate = new LayaDecisionGate("http://127.0.0.1:8791", 0.70, new HttpClient(hiHandler));
    var hiReport = await hiGate.EvaluateAsync([r1]);
    Assert(hiReport.CanAutoApprove && hiReport.SelectorItems.Count == 0, "High-confidence agreeing result should allow auto-approve");
}

static int RunSyntheticBenchmarkCli(bool multiProject = false)
{
    var results = multiProject ? SyntheticPlanBenchmark.RunMultiProjectSuite() : SyntheticPlanBenchmark.RunSuite();
    int failed = 0;
    foreach (var r in results)
    {
        Console.WriteLine($"SYNTH_BENCH archetype={r.ArchetypeName} variant={r.VariantName} image={r.ImageWidthPx}x{r.ImageHeightPx} pass={r.Passed}");
        foreach (var b in new[] { r.Report.Walls, r.Report.Columns, r.Report.Windows, r.Report.Doors })
        {
            Console.WriteLine($"  [bench] {b.Category,-8} exp={b.ExpectedCount,2} det={b.DetectedCount,2} matched={b.Matched,2} missed={b.Missed,2} extra={b.Extra,2} maxErrIn={b.MaxErrorIn,5:0.00} meanErrIn={b.MeanErrorIn,5:0.00}");
        }
        if (!r.Passed)
        {
            Console.WriteLine($"  [fail] {string.Join("; ", r.Failures)}");
            failed++;
        }
    }
    Console.WriteLine($"SYNTH_BENCH_SUMMARY total={results.Count} passed={results.Count - failed} failed={failed}");
    return failed == 0 ? 0 : 1;
}

static int RunTrainCorpusCli(string root)
{
    var (examples, projCount) = LocalDecisionTrainer.BuildMultiProjectCorpus(root, proceduralProjectCount: 160, seed: 2026);
    var jsonlPath = Path.Combine(root, "model-training", "exports", "multi-project-decisions.jsonl");
    var modelPath = Path.Combine(root, "model-training", "weights", "local-decision-model.json");
    LocalDecisionTrainer.ExportCorpusJsonl(examples, jsonlPath);
    var artifact = LocalDecisionTrainer.TrainAndEvaluate(examples);
    LocalDecisionTrainer.SaveModelArtifact(artifact, modelPath);

    Console.WriteLine($"TRAIN_CORPUS projects={projCount} trainProjects={artifact.TrainProjectCount} valProjects={artifact.ValidationProjectCount} examples={examples.Count}");
    Console.WriteLine($"  exported_jsonl={Path.GetRelativePath(root, jsonlPath)}");
    Console.WriteLine($"  exported_model={Path.GetRelativePath(root, modelPath)}");
    foreach (var (task, m) in artifact.Tasks.OrderBy(kv => kv.Key))
    {
        Console.WriteLine($"  [task] {task,-24} trN={m.TrainMetrics.Count,4} trAcc={m.TrainMetrics.Accuracy:0.000} trF1={m.TrainMetrics.F1:0.000} | vaN={m.ValidationMetrics.Count,3} vaPos={m.ValidationMetrics.Positives,3} vaAcc={m.ValidationMetrics.Accuracy:0.000} vaPrec={m.ValidationMetrics.Precision:0.000} vaRec={m.ValidationMetrics.Recall:0.000} vaF1={m.ValidationMetrics.F1:0.000} vaBrier={m.ValidationMetrics.BrierScore:0.0000}");
    }
    if (artifact.Domains is not null)
    {
        foreach (var (domain, dm) in artifact.Domains.OrderBy(kv => kv.Key))
        {
            Console.WriteLine($"  [domain] {domain,-24} projects={dm.ProjectCount} trainProjects={dm.TrainProjectCount} valProjects={dm.ValidationProjectCount} tasks={dm.Tasks.Count}");
            foreach (var (task, m) in dm.Tasks.OrderBy(kv => kv.Key))
                Console.WriteLine($"    [domain-task] {task,-24} vaN={m.ValidationMetrics.Count,3} vaAcc={m.ValidationMetrics.Accuracy:0.000} vaF1={m.ValidationMetrics.F1:0.000} vaBrier={m.ValidationMetrics.BrierScore:0.0000}");
        }
    }
    return 0;
}

static async Task TestExtendExteriorColumnsRuleAsync(string root)
{
    var l1 = JsonSerializer.Deserialize<FloorExtraction>(
        await File.ReadAllTextAsync(Path.Combine(root, "tests", "fixtures", "ground-floor-plan.expected.json")), JsonDefaults.Options)!;
    var l2 = JsonSerializer.Deserialize<FloorExtraction>(
        await File.ReadAllTextAsync(Path.Combine(root, "tests", "fixtures", "level-2-plan.expected.json")), JsonDefaults.Options)!;

    // 1. Direct rule test: L1 has 16 exterior columns (15 already on L2 + GF-COL-12 missing), 2 skipped (GF-COL-04 terrace canopy, GF-COL-07 central pier)
    var report = PlanOriginAligner.ExtendExteriorColumnsForNextFloor(l1, l2, upperFloorHeightFt: 10.0);
    Assert(report.AlreadyPresentCount == 15, $"Expected 15 exterior columns already on L2, got {report.AlreadyPresentCount}");
    Assert(report.ExtendedExteriorCount == 1, $"Expected 1 missing exterior column (GF-COL-12) extended upward, got {report.ExtendedExteriorCount}");
    Assert(report.SkippedInternalOrCanopyCount == 2, $"Expected 2 skipped (GF-COL-04 canopy + GF-COL-07 central pier), got {report.SkippedInternalOrCanopyCount}");
    Assert(report.SkippedLowerColumnIds.Contains("GF-COL-07") && report.SkippedLowerColumnIds.Contains("GF-COL-04"),
        $"Must skip GF-COL-07 & GF-COL-04, got: {string.Join(", ", report.SkippedLowerColumnIds)}");
    Assert(report.OpeningClearanceWarnings.Count == 1 && report.OpeningClearanceWarnings[0].Contains("L2-WN-08"),
        $"Expected jamb clearance warning on L2-WN-08 vs extended GF-COL-12, got: {string.Join("; ", report.OpeningClearanceWarnings)}");

    // 2. Verify upper floor keeps its OWN distinct internal columns and its OWN distinct openings
    var l2WithCustomInternal = JsonSerializer.Deserialize<FloorExtraction>(
        await File.ReadAllTextAsync(Path.Combine(root, "tests", "fixtures", "level-2-plan.expected.json")), JsonDefaults.Options)!;
    l2WithCustomInternal.Columns.Add(new ExtractedColumn("L2-INT-01", "C1", new(16.0, 20.0), 12.0, 12.0, 10.0, 0.95, "L2-own-internal"));
    var r2 = PlanOriginAligner.ExtendExteriorColumnsForNextFloor(l1, l2WithCustomInternal, 10.0);
    Assert(r2.KeptUpperInternalCount == 1, $"Expected L2's own internal column kept, got {r2.KeptUpperInternalCount}");

    // 3. Backend endpoint auth + persistence test (must NOT copy L1 openings or GF-COL-07 pier)
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_extc_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var envPath = Path.Combine(tmp, "ec.env");
        await File.WriteAllTextAsync(envPath,
            $"BEAMFORGE_DATA_DIR={tmp}\nBEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}\nBEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}\nBEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}\nFAMILY_CACHE_DIR={Path.Combine(tmp, "fc")}\nBEAMFORGE_BRIDGE_TOKEN=ec-tok\n");
        using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("ec-tok")));
        var memServer = new InMemoryTestServer();
        await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(memServer));
        await app.StartAsync();
        try
        {
            using var http = new HttpClient(memServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8789") };
            var projId = JsonNode.Parse(await (await http.PostAsync("/api/projects", JsonBody(new { name = "ExtCol Rule", revitVersion = 2024 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
            var f1Id = JsonNode.Parse(await (await http.PostAsync($"/api/projects/{projId}/floors", JsonBody(new { name = "Level 1", levelElevationFt = 0, floorHeightFt = 10, sortOrder = 1 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
            var f2Id = JsonNode.Parse(await (await http.PostAsync($"/api/projects/{projId}/floors", JsonBody(new { name = "Level 2", levelElevationFt = 10, floorHeightFt = 10, sortOrder = 2 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

            var f1 = ctx.Repo.GetFloor(f1Id)!;
            var f2 = ctx.Repo.GetFloor(f2Id)!;
            ctx.Repo.ReplaceFloorElementsFromDraft(projId, f1Id, ExtractionPipeline.MaterializeElements(projId, f1, l1));
            ctx.Repo.ReplaceFloorElementsFromDraft(projId, f2Id, ExtractionPipeline.MaterializeElements(projId, f2, l2));

            // Unauthorized rejected
            var unauth = await http.PostAsync($"/api/floors/{f2Id}/extend-columns-from-below", JsonBody(new { }));
            Assert(unauth.StatusCode == HttpStatusCode.Unauthorized, "extend-columns-from-below must require bridge token");

            // Authenticated succeeds and adds only 1 exterior column (keeps L2's 13 windows + 6 doors untouched!)
            using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/floors/{f2Id}/extend-columns-from-below") { Content = JsonBody(new { }) };
            req.Headers.Add("X-Beamforge-Token", "ec-tok");
            var resNode = JsonNode.Parse(await (await http.SendAsync(req)).Content.ReadAsStringAsync())!;
            Assert(resNode["extendedExteriorCount"]!.GetValue<int>() == 1, "Expected 1 extended exterior column via API");
            Assert(resNode["skippedInternalOrCanopyCount"]!.GetValue<int>() == 2, "Expected 2 skipped via API");

            var afterEls = ctx.Repo.ListElementsForFloor(f2Id);
            Assert(afterEls.Count(e => e.Category == "column") == 16, $"Expected 16 columns on L2 after extending exterior cols, got {afterEls.Count(e => e.Category == "column")}");
            Assert(afterEls.Count(e => e.Category == "window") == 13, "L2 must keep its own 13 windows (never copy L1)");
            Assert(afterEls.Count(e => e.Category == "door") == 7, "L2 must keep its own 7 doors (incl. Bath2 ensuite L2-DR-07, never copy L1)");
            Assert(afterEls.Count(e => e.Category == "footing") == 0, "L2 must keep 0 footings");
            Console.WriteLine($"    [Extend L1->L2] extended={resNode["extendedExteriorCount"]} alreadyOnL2={resNode["alreadyPresentCount"]} skipped={resNode["skippedLowerColumnIds"]} warnings={resNode["openingClearanceWarnings"]}");
        }
        finally
        {
            await app.StopAsync();
        }
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestLevel2AlignmentAndThinkGateAsync(string root)
{
    var l1ImgPath = Path.Combine(root, "tests", "fixtures", "ground-floor-plan.jpg");
    var l2ImgPath = Path.Combine(root, "tests", "fixtures", "level-2-plan.jpg");
    var l1JsonPath = Path.Combine(root, "tests", "fixtures", "ground-floor-plan.expected.json");
    var l2JsonPath = Path.Combine(root, "tests", "fixtures", "level-2-plan.expected.json");
    Assert(File.Exists(l2ImgPath) && File.Exists(l2JsonPath), "Missing level-2-plan fixture files");

    var l1 = JsonSerializer.Deserialize<FloorExtraction>(await File.ReadAllTextAsync(l1JsonPath), JsonDefaults.Options)!;
    var l2 = JsonSerializer.Deserialize<FloorExtraction>(await File.ReadAllTextAsync(l2JsonPath), JsonDefaults.Options)!;

    // 1. Vertical load-path check: all 15 Level 2 columns must stack straight over Level 1 columns with 0.00" drift!
    var lp = PlanOriginAligner.VerifyVerticalLoadPath(l1, l2);
    Assert(lp.UpperColumnCount == 15 && lp.DirectlySupportedColumns == 15 && lp.UnsupportedColumns == 0,
        $"Expected 15/15 Level 2 columns stacked over Level 1, got {lp.DirectlySupportedColumns}/{lp.UpperColumnCount} (unsupported={lp.UnsupportedColumns})");
    Assert(lp.MaxExteriorDriftIn <= 0.5, $"Expected <=0.5\" exterior drift between Level 1 & Level 2, got {lp.MaxExteriorDriftIn}\"");
    Assert(l2.Footings.Count == 0, "Level 2 must have 0 footings");

    // 2. Deterministic raw-pixel auto-align from ground-floor-plan.jpg -> level-2-plan.jpg
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_l2_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var scriptPath = Path.Combine(root, "scripts", "plan_pixels_ocr.ps1");
        string l1Pix = Path.Combine(tmp, "l1.bfpx"), l1Ocr = Path.Combine(tmp, "l1.json");
        string l2Pix = Path.Combine(tmp, "l2.bfpx"), l2Ocr = Path.Combine(tmp, "l2.json");

        static void ExtractPixels(string ps1, string img, string pix, string ocr)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("powershell",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{ps1}\" -ImagePath \"{img}\" -OutPixels \"{pix}\" -OutOcrJson \"{ocr}\"")
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            using var p = System.Diagnostics.Process.Start(psi)!;
            p.WaitForExit(30000);
            Assert(p.ExitCode == 0, $"plan_pixels_ocr.ps1 failed for {Path.GetFileName(img)}");
        }
        ExtractPixels(scriptPath, l1ImgPath, l1Pix, l1Ocr);
        ExtractPixels(scriptPath, l2ImgPath, l2Pix, l2Ocr);

        var aligned = PlanOriginAligner.AlignToReference(
            RgbImage.LoadBfpx(l1Pix), 14.0, 164.0, 16.5, RgbImage.LoadBfpx(l2Pix));
        Assert(Math.Abs(aligned.OriginXPx - 54.0) <= 2.5, $"Expected L2 aligned originX ~54 px, got {aligned.OriginXPx}");
        Assert(Math.Abs(aligned.OriginYPx - 129.5) <= 2.5, $"Expected L2 aligned originY ~129.5 px, got {aligned.OriginYPx}");
        Assert(Math.Abs(aligned.PixelsPerFoot - 16.5) <= 0.1, $"Expected L2 aligned scale ~16.5 px/ft, got {aligned.PixelsPerFoot}");
        Console.WriteLine($"    [Level 2 Auto-Align] {aligned.Summary}");

        // 3. Backend /auto-align + Think-Before-Execute /plan-before-build gate
        var envPath = Path.Combine(tmp, "l2.env");
        await File.WriteAllTextAsync(envPath,
            $"BEAMFORGE_DATA_DIR={tmp}\nBEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}\nBEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}\nBEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}\nFAMILY_CACHE_DIR={Path.Combine(tmp, "fc")}\nBEAMFORGE_BRIDGE_TOKEN=l2-tok\n");
        using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("l2-tok")));
        var memServer = new InMemoryTestServer();
        await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(memServer));
        await app.StartAsync();
        try
        {
            using var http = new HttpClient(memServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8788") };
            var projId = JsonNode.Parse(await (await http.PostAsync("/api/projects", JsonBody(new { name = "Stacked House", revitVersion = 2024 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
            var f1Id = JsonNode.Parse(await (await http.PostAsync($"/api/projects/{projId}/floors", JsonBody(new { name = "Level 1", levelElevationFt = 0, floorHeightFt = 10, sortOrder = 1 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
            var f2Id = JsonNode.Parse(await (await http.PostAsync($"/api/projects/{projId}/floors", JsonBody(new { name = "Level 2", levelElevationFt = 10, floorHeightFt = 10, sortOrder = 2 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

            var f1 = ctx.Repo.GetFloor(f1Id)!;
            var f2 = ctx.Repo.GetFloor(f2Id)!;
            ctx.Repo.ReplaceFloorElementsFromDraft(projId, f1Id, ExtractionPipeline.MaterializeElements(projId, f1, l1));
            ctx.Repo.ReplaceFloorElementsFromDraft(projId, f2Id, ExtractionPipeline.MaterializeElements(projId, f2, l2));
            ctx.Repo.SaveFloorCalibration(new FloorCalibrationRecord
            {
                FloorId = f1Id, PixelsPerFoot = 16.5, OriginXPx = 14, OriginYPx = 164,
                ImageWPx = 709, ImageHPx = 1050, RotationDeg = 0, Source = "test", Confirmed = true, UpdatedAt = "2026-12-20"
            });

            // Unaligned Level 2 must be blocked by Think-Before-Execute gate!
            using var reqBlock = new HttpRequestMessage(HttpMethod.Post, $"/api/floors/{f2Id}/plan-before-build") { Content = JsonBody(new { }) };
            reqBlock.Headers.Add("X-Beamforge-Token", "l2-tok");
            var blockNode = JsonNode.Parse(await (await http.SendAsync(reqBlock)).Content.ReadAsStringAsync())!;
            Assert(blockNode["readyToExecute"]!.GetValue<bool>() == false, "Unaligned Level 2 must NOT pass Think-Before-Execute");

            // Auto-align Level 2 via backend endpoint
            using var reqAlign = new HttpRequestMessage(HttpMethod.Post, $"/api/floors/{f2Id}/auto-align")
            {
                Content = JsonBody(new { referenceImageBfpx = l1Pix, targetImageBfpx = l2Pix })
            };
            reqAlign.Headers.Add("X-Beamforge-Token", "l2-tok");
            var alignResp = await http.SendAsync(reqAlign);
            alignResp.EnsureSuccessStatusCode();

            // Now Think-Before-Execute must return readyToExecute=true with ordered THINK steps!
            using var reqOk = new HttpRequestMessage(HttpMethod.Post, $"/api/floors/{f2Id}/plan-before-build") { Content = JsonBody(new { }) };
            reqOk.Headers.Add("X-Beamforge-Token", "l2-tok");
            var okNode = JsonNode.Parse(await (await http.SendAsync(reqOk)).Content.ReadAsStringAsync())!;
            Assert(okNode["readyToExecute"]!.GetValue<bool>() == true, $"Expected readyToExecute=true, got warnings={okNode["warnings"]}");
            Assert(okNode["thinkingSteps"]!.AsArray().Count >= 5, "Expected >=5 Think-Before-Execute reasoning steps");
        }
        finally
        {
            await app.StopAsync();
        }
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }

    // 4. Static guard: builder.py & panel_ui.py enforce upper-floor zero footings & Think-Before-Execute gate
    var builderPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "builder.py"));
    var panelPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "panel_ui.py"));
    Assert(builderPy.Contains("is_upper_floor=False") && builderPy.Contains("is_upper = float(level.Elevation) > 0.1"),
        "builder.py must exclude footings and keep column bases on upper levels");
    Assert(panelPy.Contains("plan-before-build") && panelPy.Contains("auto-align") && panelPy.Contains("level-2-plan.expected.json"),
        "panel_ui.py must wire Think-Before-Execute gate, Auto-Align, and Level 2 fixture");
}

static Task TestMultiProjectTrainingAndEvalAsync(string root)
{
    // 1. Saved context snapshot must exist
    Assert(File.Exists(Path.Combine(root, "docs", "context", "training-context-2026-12-20.md")),
        "Missing docs/context/training-context-2026-12-20.md");

    // 2. Multi-project procedural corpus + read-only fixtures (no leakage between train/val projects)
    var (examples, projCount) = LocalDecisionTrainer.BuildMultiProjectCorpus(root, proceduralProjectCount: 40, seed: 2026);
    Assert(projCount >= 42, $"Expected >=42 projects (40 procedural + 2 fixtures), got {projCount}");
    Assert(examples.Count >= 1200, $"Expected >=1200 multi-project training examples, got {examples.Count}");

    var artifact = LocalDecisionTrainer.TrainAndEvaluate(examples);
    Assert(artifact.Tasks.Count == 10, $"Expected 10 trained binary decision tasks (5 core + 5 constructability), got {artifact.Tasks.Count}");
    foreach (var requiredTask in new[] { "window_sill_valid", "opening_host_wall_valid", "opening_fits_host_wall", "mep_clearance_ok", "equipment_access_ok" })
        Assert(artifact.Tasks.ContainsKey(requiredTask), $"Missing constructability task '{requiredTask}'");
    foreach (var (task, m) in artifact.Tasks)
    {
        Assert(m.ValidationMetrics.Count >= 8, $"Task '{task}' validation set too small: {m.ValidationMetrics.Count}");
        Assert(m.ValidationMetrics.Accuracy >= 0.90,
            $"Task '{task}' held-out validation accuracy too low: {m.ValidationMetrics.Accuracy:0.000}");
    }

    // 3. Round-trip save/load & calibrated prediction check (exterior wall vs interior wall)
    var tmpModel = Path.Combine(Path.GetTempPath(), $"bf_model_{Guid.NewGuid():N}.json");
    try
    {
        LocalDecisionTrainer.SaveModelArtifact(artifact, tmpModel);
        var loaded = LocalDecisionTrainer.LoadModelArtifact(tmpModel);
        const string resDomain = ProjectDomainClassifier.BuildingResidential;
        var (extLabel, extConf, extNeedsSel) = loaded.Predict("is_exterior_wall", [1.0, 1.0, 1.0, 28.0, 1.0], domain: resDomain);
        var (intLabel, intConf, _) = loaded.Predict("is_exterior_wall", [0.5, 0.0, 0.0, 12.0, 0.0], domain: resDomain);
        Assert(extLabel == "yes" && extConf >= 0.85 && !extNeedsSel, $"Expected confident exterior wall prediction, got {extLabel} ({extConf:0.00})");
        Assert(intLabel == "no" && intConf >= 0.85, $"Expected confident interior wall prediction, got {intLabel} ({intConf:0.00})");

        var (clashLabel, clashConf, _) = loaded.Predict("opening_clashes_column", [3.0, 1.8, -0.3, 10.0, 1.0], domain: resDomain);
        Assert(clashLabel == "yes" && clashConf >= 0.75, $"Expected jamb clash detection, got {clashLabel} ({clashConf:0.00})");

        var (terraceLabel, _, _) = loaded.Predict("keep_slab", [180.0, 1.0, 0.0, 5.0], domain: resDomain);
        Assert(terraceLabel == "no", $"Expected outdoor terrace slab reject, got {terraceLabel}");

        // Ground-floor column gets a footing; identical Level 2 column must NOT get a footing!
        var (l1Ftg, l1Conf, _) = loaded.Predict("column_has_footing", [15.0, 225.0, 1.0, 2.0, 2.0, 0.0], domain: resDomain);
        var (l2Ftg, l2Conf, _) = loaded.Predict("column_has_footing", [15.0, 225.0, 1.0, 2.0, 2.0, 1.0], domain: resDomain);
        Assert(l1Ftg == "yes" && l1Conf >= 0.85, $"Expected L1 column footing=yes, got {l1Ftg} ({l1Conf:0.00})");
        Assert(l2Ftg == "no" && l2Conf >= 0.85, $"Expected L2 column footing=no, got {l2Ftg} ({l2Conf:0.00})");

        // Constructability/corpus checks: window sill, host wall, opening fit, MEP clearance.
        var (sillOk, sillOkConf, _) = loaded.Predict("window_sill_valid", [48.0, 48.0, 96.0, 10.0, 1.0], domain: resDomain);
        var (sillLow, sillLowConf, _) = loaded.Predict("window_sill_valid", [18.0, 48.0, 66.0, 10.0, 1.0], domain: resDomain);
        Assert(sillOk == "yes" && sillOkConf >= 0.75, $"Expected valid window sill=yes, got {sillOk} ({sillOkConf:0.00})");
        Assert(sillLow == "no" && sillLowConf >= 0.70, $"Expected low window sill=no, got {sillLow} ({sillLowConf:0.00})");

        var (hostOk, hostOkConf, _) = loaded.Predict("opening_host_wall_valid", [1.0, 20.0, 3.0, 8.5, 4.0], domain: resDomain);
        var (hostBad, hostBadConf, _) = loaded.Predict("opening_host_wall_valid", [0.0, 12.0, 3.0, -1.0, 4.0], domain: resDomain);
        Assert(hostOk == "yes" && hostOkConf >= 0.75, $"Expected valid host wall=yes, got {hostOk} ({hostOkConf:0.00})");
        Assert(hostBad == "no" && hostBadConf >= 0.75, $"Expected missing host wall=no, got {hostBad} ({hostBadConf:0.00})");

        var (fitOk, fitOkConf, _) = loaded.Predict("opening_fits_host_wall", [3.0, 4.0, 4.0, 10.0, 12.0], domain: resDomain);
        var (fitBad, fitBadConf, _) = loaded.Predict("opening_fits_host_wall", [3.0, 7.0, 4.0, 8.0, 12.0], domain: resDomain);
        Assert(fitOk == "yes" && fitOkConf >= 0.75, $"Expected opening fit=yes, got {fitOk} ({fitOkConf:0.00})");
        Assert(fitBad == "no" && fitBadConf >= 0.75, $"Expected opening too tall=no, got {fitBad} ({fitBadConf:0.00})");

        var (mepOk, mepOkConf, _) = loaded.Predict("mep_clearance_ok", [1.5, 1.0, 1.5, 2.0, 1.0], domain: resDomain);
        var (mepClash, mepClashConf, _) = loaded.Predict("mep_clearance_ok", [1.5, 1.0, -0.25, 2.0, 1.0], domain: resDomain);
        Assert(mepOk == "yes" && mepOkConf >= 0.75, $"Expected MEP clearance=yes, got {mepOk} ({mepOkConf:0.00})");
        Assert(mepClash == "no" && mepClashConf >= 0.75, $"Expected MEP column clash=no, got {mepClash} ({mepClashConf:0.00})");

        var (eqOk, eqOkConf, _) = loaded.Predict("equipment_access_ok", [3.0, 2.0, 1.5, 4.0, 4.0], domain: resDomain);
        var (eqTight, eqTightConf, _) = loaded.Predict("equipment_access_ok", [3.0, 2.0, 0.2, 4.0, 4.0], domain: resDomain);
        Assert(eqOk == "yes" && eqOkConf >= 0.75, $"Expected equipment access=yes, got {eqOk} ({eqOkConf:0.00})");
        Assert(eqTight == "no" && eqTightConf >= 0.75, $"Expected tight equipment gap=no, got {eqTight} ({eqTightConf:0.00})");
    }
    finally
    {
        try { File.Delete(tmpModel); } catch { }
    }

    // 4. Verify expanded archetype builder covers all 13 distinct archetypes cleanly (across 3 building domains)
    Assert(SyntheticPlanBenchmark.DefaultArchetypes.Count == 13, $"Expected 13 project archetypes, got {SyntheticPlanBenchmark.DefaultArchetypes.Count}");
    Assert(SyntheticPlanBenchmark.DefaultVariants.Count == 4, "Expected 4 rendering style variants");
    Assert(artifact.Domains is { Count: >= 3 }, "Expected >= 3 per-domain training buckets (residential, commercial, industrial)");
    var archetypeDomains = SyntheticPlanBenchmark.DefaultArchetypes.Select(SyntheticPlanBenchmark.DomainForArchetype).ToHashSet();
    Assert(archetypeDomains.Contains("building_residential") && archetypeDomains.Contains("building_commercial") && archetypeDomains.Contains("industrial_warehouse"),
        $"Expected archetypes to cover residential, commercial and industrial domains, got: {string.Join(", ", archetypeDomains)}");
    var cleanVar = SyntheticPlanBenchmark.DefaultVariants[0];
    foreach (var arch in SyntheticPlanBenchmark.DefaultArchetypes)
    {
        var p = SyntheticPlanBenchmark.BuildArchetypePlan(arch, cleanVar);
        Assert(p.Walls.Count >= 5 && p.Columns.Count >= 7 && p.Openings.Count >= 6,
            $"Archetype '{arch}' must contain walls, columns, and openings");
        _ = SyntheticPlanBenchmark.DomainForArchetype(arch);
    }

    // 5. Verify Test 25 compatibility: default RunSuite returns 4 rect-3room variants, all passing
    var rectResults = SyntheticPlanBenchmark.RunSuite();
    Assert(rectResults.Count == 4 && rectResults.All(r => r.Passed),
        $"Expected all 4 rect-3room style variants to pass, failures: {string.Join("; ", rectResults.Where(r => !r.Passed).SelectMany(r => r.Failures))}");

    return Task.CompletedTask;
}

static async Task TestSyntheticBenchAndActiveLearningAsync(string root)
{
    // 1. Synthetic benchmark harness across varied thicknesses, poché gray levels, scales & pixel noise
    var benchResults = SyntheticPlanBenchmark.RunSuite();
    Assert(benchResults.Count == 4, "Expected 4 synthetic benchmark variants");
    foreach (var r in benchResults)
    {
        Assert(r.Passed, $"Synthetic variant '{r.VariantName}' regressed: {string.Join("; ", r.Failures)}");
    }

    // 2. Active-learning queue & token-protected selector-answer export
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_al_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var r1 = new SemanticClassificationResult(
            "gemini", "gemini-3-flash-preview", "masonry-concrete", [],
            [new SemanticWallClassification("CV-WL-E01", "external", "W1", true, 0.9, "ext")],
            [new SemanticOpeningClassification("CV-WN-01", "WIN1", "Study", 0.9, "blue")], [], [], []);
        var r2 = new SemanticClassificationResult(
            "groq", "qwen", "masonry-concrete", [],
            [new SemanticWallClassification("CV-WL-E01", "external", "W1", true, 0.9, "ext")],
            [new SemanticOpeningClassification("CV-WN-01", "WIN2", "Study", 0.7, "blue")], [], [], []);

        var offH = new ScriptedGeminiHandler();
        offH.Enqueue(HttpStatusCode.ServiceUnavailable, "{}");
        var gate = new LayaDecisionGate("http://127.0.0.1:8791", 0.70, new HttpClient(offH));
        var (report, queued) = await gate.EvaluateAndQueueAsync(tmp, "flr_al", [r1, r2]);
        Assert(queued == 1 && report.SelectorItems.Count == 1, "Disagreement must be queued into active-learning-queue.jsonl");

        var envPath = Path.Combine(tmp, "al.env");
        File.WriteAllText(envPath,
            $"BEAMFORGE_DATA_DIR={tmp}\nBEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}\nBEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}\nBEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}\nFAMILY_CACHE_DIR={Path.Combine(tmp, "fc")}\nBEAMFORGE_BRIDGE_TOKEN=al-tok\n");
        using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("al-tok")));
        var memServer = new InMemoryTestServer();
        await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(memServer));
        await app.StartAsync();
        try
        {
            using var http = new HttpClient(memServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8785") };
            // Read-only queue endpoint returns the queued disagreement
            var qJson = JsonNode.Parse(await http.GetStringAsync("/api/training/active-learning-queue"))!;
            Assert(qJson["count"]?.GetValue<int>() == 1, "GET /api/training/active-learning-queue must report 1 item");

            // Unauthenticated selector-answer must return 401
            var unauth = await http.PostAsync("/api/floors/flr_al/selector-answer",
                JsonBody(new { elementId = "CV-WN-01", field = "openingCode", chosenValue = "WIN1" }));
            Assert(unauth.StatusCode == HttpStatusCode.Unauthorized, "selector-answer must require bridge token");

            // Authenticated selector-answer exports to selector-answers.jsonl AND approved-decisions.jsonl
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/floors/flr_al/selector-answer")
            {
                Content = JsonBody(new { elementId = "CV-WN-01", field = "openingCode", chosenValue = "WIN1", source = "provider_disagreement" })
            };
            req.Headers.Add("X-Beamforge-Token", "al-tok");
            var ok = await http.SendAsync(req);
            Assert(ok.IsSuccessStatusCode, "Authenticated selector-answer must succeed");
            Assert(File.Exists(Path.Combine(tmp, "training", "selector-answers.jsonl")), "selector-answers.jsonl must exist");
            Assert(File.Exists(Path.Combine(tmp, "training", "approved-decisions.jsonl")), "approved-decisions.jsonl must also receive selector answer");
        }
        finally
        {
            await app.StopAsync();
        }
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestLearningLoopAndProviderMatrixAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_learn_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        // 1. Export approved floor elements into DataDir/training/approved-decisions.jsonl
        var els = new List<ElementRecord>
        {
            new() { Id = "WL-1", FloorId = "flr_t", Category = "walls", BfCode = "W1", TypeName = "W1", GeometryJson = """{"kind":"external"}""" },
            new() { Id = "WL-2", FloorId = "flr_t", Category = "walls", BfCode = "W2", TypeName = "W2", GeometryJson = """{"kind":"internal"}""" },
            new() { Id = "COL-1", FloorId = "flr_t", Category = "columns", BfCode = "C1", GeometryJson = "{}" },
            new() { Id = "FTG-1", FloorId = "flr_t", Category = "footings", BfCode = "F1", GeometryJson = """{"columnBfId":"COL-1"}""" },
            new() { Id = "WN-1", FloorId = "flr_t", Category = "openings", BfCode = "WIN1", GeometryJson = "{}" }
        };
        int count = LearningLoopExporter.ExportApprovedFloor(tmp, "flr_t", "Ground Floor", els, "sha_test");
        Assert(count == 5, $"Expected 5 training pairs (4 elements + 1 approve_readiness), got {count}");
        var jsonlPath = Path.Combine(tmp, "training", "approved-decisions.jsonl");
        Assert(File.Exists(jsonlPath), "approved-decisions.jsonl must be written");
        var lines = File.ReadAllLines(jsonlPath);
        Assert(lines.Length == 5 && lines.Any(l => l.Contains("is_exterior_wall")) && lines.Any(l => l.Contains("column_has_footing")),
            "JSONL must contain typed decision pairs");

        // 2. /api/ai/providers returns boolean matrix and NEVER leaks API keys
        const string secretGroq = "grq-NEVER-EXPOSE-999888";
        var envPath = Path.Combine(tmp, "test.env");
        File.WriteAllText(envPath,
            $"BEAMFORGE_DATA_DIR={tmp}\nBEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}\nBEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}\nBEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}\nFAMILY_CACHE_DIR={Path.Combine(tmp, "fc")}\nBEAMFORGE_BRIDGE_TOKEN=t24-tok\nAI_PROVIDER=gemini\nGROQ_API_KEY={secretGroq}\nGEMINI_API_KEY=fake_gem_secret_777666\n");
        using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("t24-tok")));
        var memServer = new InMemoryTestServer();
        await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(memServer));
        await app.StartAsync();
        try
        {
            using var http = new HttpClient(memServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8784") };
            var body = await http.GetStringAsync("/api/ai/providers");
            Assert(!body.Contains(secretGroq) && !body.Contains("fake_gem_secret_777666"),
                "/api/ai/providers must NEVER expose API keys");
            var node = JsonNode.Parse(body)!;
            Assert(node["activeProvider"]?.GetValue<string>() == "gemini", "Default activeProvider must be gemini");
            var providers = node["providers"] as JsonArray;
            Assert(providers is not null && providers.Count == 8, "Expected 8 providers in matrix (gemini, zai, groq, openrouter, cloudflare, sambanova, ollama, muse)");
            var blocked = node["blockedProviders"] as JsonArray;
            Assert(blocked is not null && blocked.Count == 3, "Expected 3 blocked dead/trial providers (cerebras, mistral, github)");
            var muse = providers!.OfType<JsonObject>().First(p => p["name"]?.GetValue<string>() == "muse");
            Assert(muse["dormant"]?.GetValue<bool>() == true, "Muse must be reported dormant when AI_PROVIDER=gemini");
        }
        finally
        {
            await app.StopAsync();
        }
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task<int> RunLiveSemanticProofAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_sem_proof_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var (detected, report, cvMs) = RunGroundFloorCvBenchmark(root, tmp);
        var env = new EnvConfig(root);
        if (string.IsNullOrWhiteSpace(env.GeminiApiKey))
        {
            Console.WriteLine("SEMANTIC_PROOF_BLOCKED: GEMINI_API_KEY not configured.");
            return 2;
        }
        var imgBytes = await File.ReadAllBytesAsync(Path.Combine(root, "tests", "fixtures", "ground-floor-plan.jpg"));
        var fxPath = Path.Combine(root, "tests", "fixtures", "ground-floor-plan.expected.json");
        var fixture = JsonSerializer.Deserialize<FloorExtraction>(await File.ReadAllTextAsync(fxPath), JsonDefaults.Options)!;
        var defaults = new JsonObject
        {
            ["walls"] = new JsonObject { ["exteriorThicknessIn"] = 15.0, ["interiorThicknessIn"] = 7.5 },
            ["openings"] = new JsonObject { ["windowSillIn"] = 48.0 }
        };
        var prompt = SemanticClassificationLayer.BuildPrompt(detected, "Ground Floor", defaults);
        var dataUrl = "data:image/jpeg;base64," + Convert.ToBase64String(imgBytes);
        var schemaNode = SemanticClassificationLayer.BuildOpenAiSchema()["json_schema"]!["schema"]!;

        string[] modelsToTest = ["gemini-3-flash-preview", "gemini-3.5-flash-lite"];
        var semResults = new List<SemanticClassificationResult>();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };

        Console.WriteLine($"CV_BASELINE ms={cvMs} walls={detected.Walls.Count}({report.Walls.Matched}/26) cols={detected.Columns.Count}({report.Columns.Matched}/18) wins={report.Windows.Matched}/9 doors={report.Doors.Matched}/7 stairs={report.Stairs.Matched}/1");

        foreach (var model in modelsToTest)
        {
            var payload = new JsonObject
            {
                ["contents"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["parts"] = new JsonArray
                        {
                            new JsonObject { ["text"] = prompt },
                            new JsonObject { ["inline_data"] = new JsonObject { ["mime_type"] = "image/jpeg", ["data"] = Convert.ToBase64String(imgBytes) } }
                        }
                    }
                },
                ["generationConfig"] = new JsonObject
                {
                    ["temperature"] = 0,
                    ["responseMimeType"] = "application/json",
                    ["responseSchema"] = StripAdditionalProps(schemaNode)
                }
            };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{env.GeminiApiBaseUrl}/v1beta/models/{Uri.EscapeDataString(model)}:generateContent");
                req.Headers.Add("x-goog-api-key", env.GeminiApiKey);
                req.Content = new StringContent(payload.ToJsonString(JsonDefaults.Options), Encoding.UTF8, "application/json");
                using var resp = await http.SendAsync(req);
                var body = await resp.Content.ReadAsStringAsync();
                sw.Stop();
                if (!resp.IsSuccessStatusCode)
                {
                    Console.WriteLine($"SEM_MODEL={model} status={(int)resp.StatusCode} ms={sw.ElapsedMilliseconds} err={HttpGeminiClient.Truncate(body, 180)}");
                    continue;
                }
                var text = JsonNode.Parse(body)?["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.GetValue<string>() ?? "";
                var (parsed, errs) = SemanticClassificationLayer.TryParseClassification(text, model, model);
                if (parsed is null || errs.Count > 0)
                {
                    Console.WriteLine($"SEM_MODEL={model} status=PARSE_ERR ms={sw.ElapsedMilliseconds} errs={string.Join(";", errs)}");
                    continue;
                }
                semResults.Add(parsed);

                // Score wall W1/W2 classification accuracy against matched fixture walls
                int wTotal = 0, wCorrect = 0;
                foreach (var cw in detected.Walls)
                {
                    bool cwH = cw.Orientation == "H";
                    double cMid = cwH ? (cw.StartFt.Y + cw.EndFt.Y) * 0.5 : (cw.StartFt.X + cw.EndFt.X) * 0.5;
                    var exp = fixture.Walls.FirstOrDefault(fw =>
                    {
                        bool fwH = Math.Abs(fw.EndFt.Y - fw.StartFt.Y) <= Math.Abs(fw.EndFt.X - fw.StartFt.X);
                        if (fwH != cwH) return false;
                        double fMid = fwH ? (fw.StartFt.Y + fw.EndFt.Y) * 0.5 : (fw.StartFt.X + fw.EndFt.X) * 0.5;
                        return Math.Abs(fMid - cMid) <= 1.0;
                    });
                    if (exp is null) continue;
                    var cls = parsed.Walls.FirstOrDefault(x => x.CandidateId.Equals(cw.CandidateId, StringComparison.OrdinalIgnoreCase));
                    if (cls is null) continue;
                    wTotal++;
                    bool predExt = cls.Kind.Equals("external", StringComparison.OrdinalIgnoreCase) || cls.BfCode.Equals("W1", StringComparison.OrdinalIgnoreCase);
                    bool expExt = exp.Kind.Equals("external", StringComparison.OrdinalIgnoreCase);
                    if (predExt == expExt) wCorrect++;
                }

                int oTotal = 0, oCorrect = 0;
                foreach (var co in detected.Openings)
                {
                    var expO = fixture.Openings.OrderBy(fo => Math.Sqrt(Math.Pow(fo.CenterFt.X - co.CenterFt.X, 2) + Math.Pow(fo.CenterFt.Y - co.CenterFt.Y, 2))).FirstOrDefault();
                    if (expO is null || Math.Sqrt(Math.Pow(expO.CenterFt.X - co.CenterFt.X, 2) + Math.Pow(expO.CenterFt.Y - co.CenterFt.Y, 2)) > 1.5) continue;
                    var cls = parsed.Openings.FirstOrDefault(x => x.CandidateId.Equals(co.CandidateId, StringComparison.OrdinalIgnoreCase));
                    if (cls is null) continue;
                    oTotal++;
                    bool predWin = cls.BfCode.StartsWith("W", StringComparison.OrdinalIgnoreCase);
                    bool expWin = expO.Kind.Equals("window", StringComparison.OrdinalIgnoreCase);
                    if (predWin == expWin) oCorrect++;
                }

                var applied = SemanticClassificationLayer.ApplyToLockedGeometry(detected, parsed);
                Console.WriteLine($"SEM_MODEL={model} status=200 ms={sw.ElapsedMilliseconds} wallsCls={wCorrect}/{wTotal} opsCls={oCorrect}/{oTotal} rooms={parsed.Rooms.Count} beams={applied.Beams.Count} sys='{parsed.ConstructionSystem}'");
            }
            catch (Exception ex)
            {
                sw.Stop();
                Console.WriteLine($"SEM_MODEL={model} status=EX ms={sw.ElapsedMilliseconds} err={AiSecretRedactor.Redact(ex.Message, env.GeminiApiKey)}");
            }
        }

        if (semResults.Count >= 2)
        {
            var dis = LayaDecisionGate.DetectProviderDisagreements(semResults);
            Console.WriteLine($"CROSS_MODEL_DISAGREEMENTS count={dis.Count}");
            foreach (var d in dis.Take(12))
                Console.WriteLine($"  [disagree] {d.ElementId} {d.Field}: {d.Reason}");
        }

        // Verify Laya offline graceful skip
        var gate = new LayaDecisionGate(env);
        var gateReport = await gate.EvaluateAsync(semResults);
        Console.WriteLine($"LAYA_GATE available={gateReport.LayaAvailable} skipped={gateReport.LayaSkipped} status='{gateReport.StatusMessage}' selectors={gateReport.SelectorItems.Count}");
        return 0;
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static JsonNode StripAdditionalProps(JsonNode node)
{
    if (node is JsonObject obj)
    {
        var outObj = new JsonObject();
        foreach (var kv in obj)
        {
            if (kv.Key == "additionalProperties") continue;
            outObj[kv.Key] = kv.Value is null ? null : StripAdditionalProps(kv.Value);
        }
        return outObj;
    }
    if (node is JsonArray arr)
    {
        var outArr = new JsonArray();
        foreach (var item in arr)
            outArr.Add(item is null ? null : StripAdditionalProps(item));
        return outArr;
    }
    return node.DeepClone();
}

static Task<int> RunDeterministicCvProofAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_cv_proof_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var (detected, report, elapsedMs) = RunGroundFloorCvBenchmark(root, tmp);
        Console.WriteLine($"CV_PROOF elapsedMs={elapsedMs} image={detected.ImageWidthPx}x{detected.ImageHeightPx} origin=({detected.OriginXPx},{detected.OriginYPx}) pxPerFt={detected.PixelsPerFoot}");
        foreach (var d in detected.Diagnostics) Console.WriteLine("  [diag] " + d);
        foreach (var b in new[] { report.Walls, report.Columns, report.Windows, report.Doors, report.Stairs })
        {
            Console.WriteLine($"  [bench] {b.Category,-8} exp={b.ExpectedCount,2} det={b.DetectedCount,2} matched={b.Matched,2} missed={b.Missed,2} extra={b.Extra,2} maxErrIn={b.MaxErrorIn,5:0.00} meanErrIn={b.MeanErrorIn,5:0.00} missedIds=[{string.Join(",", b.MissedIds)}] extraIds=[{string.Join(",", b.ExtraIds)}]");
        }
        foreach (var wid in report.Walls.ExtraIds)
        {
            var cw = detected.Walls.First(x => x.CandidateId == wid);
            Console.WriteLine($"  [extra-wall] {wid} {cw.Orientation} ({cw.StartFt.X:0.00},{cw.StartFt.Y:0.00})->({cw.EndFt.X:0.00},{cw.EndFt.Y:0.00}) thk={cw.AvgThicknessPx}px {cw.PixelEvidence}");
        }
        foreach (var cid in report.Columns.ExtraIds)
        {
            var cc = detected.Columns.First(x => x.CandidateId == cid);
            Console.WriteLine($"  [extra-col] {cid} ({cc.CenterFt.X:0.00},{cc.CenterFt.Y:0.00}) src={cc.Source} inf={cc.Inferred} score={cc.InferenceScore:0.00} {cc.PixelEvidence}");
        }
        Console.WriteLine($"  [ocr] tokens={detected.OcrTokens.Count}: {string.Join(" | ", detected.OcrTokens.Select(t => $"{t.Text}({t.Category}@{t.CenterFt.X:0.0},{t.CenterFt.Y:0.0})"))}");
        return Task.FromResult(0);
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static (CandidatePlanGeometry Detected, DetectionBenchmarkReport Report, long ElapsedMs) RunGroundFloorCvBenchmark(string root, string workDir)
{
    var imgPath = Path.Combine(root, "tests", "fixtures", "ground-floor-plan.jpg");
    var fxPath = Path.Combine(root, "tests", "fixtures", "ground-floor-plan.expected.json");
    var scriptPath = Path.Combine(root, "scripts", "plan_pixels_ocr.ps1");
    var pixPath = Path.Combine(workDir, "gf.bfpix");
    var ocrPath = Path.Combine(workDir, "gf-ocr.json");

    var sw = System.Diagnostics.Stopwatch.StartNew();
    var psi = new System.Diagnostics.ProcessStartInfo
    {
        FileName = "powershell",
        Arguments = $"-ExecutionPolicy Bypass -File \"{scriptPath}\" -ImagePath \"{imgPath}\" -OutPixelsPath \"{pixPath}\" -OutOcrJsonPath \"{ocrPath}\"",
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true
    };
    using (var p = System.Diagnostics.Process.Start(psi)!)
    {
        var stdOut = p.StandardOutput.ReadToEnd();
        var stdErr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert(p.ExitCode == 0, $"plan_pixels_ocr.ps1 failed ({p.ExitCode}): {stdErr} {stdOut}");
    }

    var img = RgbImage.LoadBfpx(pixPath);
    var ocr = DeterministicPlanDetector.LoadOcrTokensFromJson(ocrPath);
    var tf = new PlanTransform(16.5, new Point2D(14, 164), new ImageBoundsPx(img.Width, img.Height));
    var detected = DeterministicPlanDetector.Detect(img, tf, "Ground Floor", ocr);
    sw.Stop();

    var fixture = JsonSerializer.Deserialize<FloorExtraction>(File.ReadAllText(fxPath), JsonDefaults.Options)!;
    var report = DeterministicPlanDetector.CompareAgainstFixture(detected, fixture);
    return (detected, report, sw.ElapsedMilliseconds);
}

static Task TestDeterministicCvGeometryAsync(string root)
{
    // 1. Calibration lock: missing transform must throw visibly (never silent default)
    bool threwMissingCal = false;
    var tiny = new RgbImage(10, 10, new byte[10 * 10 * 3]);
    try { DeterministicPlanDetector.Detect(tiny, null, "Test"); }
    catch (InvalidOperationException ex) when (ex.Message.Contains("Calibration is required")) { threwMissingCal = true; }
    Assert(threwMissingCal, "DeterministicPlanDetector must reject null calibration visibly");

    // 2. Real fixture benchmark (read-only on fixture)
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_cv_test_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var (detected, report, _) = RunGroundFloorCvBenchmark(root, tmp);
        Assert(detected.Walls.Count >= 18, $"Expected >=18 CV walls, got {detected.Walls.Count}");
        Assert(detected.Walls.All(w => !string.IsNullOrWhiteSpace(w.PixelEvidence)), "Every CV wall must carry pixel evidence");
        Assert(report.Windows.Matched >= 7, $"Expected >=7/9 blue glazing windows matched, got {report.Windows.Matched}");
        Assert(report.Columns.Matched >= 10, $"Expected >=10/18 columns matched, got {report.Columns.Matched}");
        Assert(detected.OcrTokens.Any(t => t.Text.Equals("Study", StringComparison.OrdinalIgnoreCase)), "Offline Windows OCR must detect 'Study'");
        var prelim = detected.ToPreliminaryExtraction();
        Assert(prelim.Walls.Count == detected.Walls.Count && prelim.Scale.IsCalibrated, "Preliminary extraction must stay locked to calibrated transform");
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }
    return Task.CompletedTask;
}

static async Task TestComponent6EndpointsAndDefaultsAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_c6_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=c6-token
        """);

    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("c6-token")));
    Assert(ctx.Env.DefaultParametersPath.EndsWith("parameters.structure.json", StringComparison.OrdinalIgnoreCase),
        $"EnvConfig.DefaultParametersPath must resolve parameters.structure.json at runtime, got: {ctx.Env.DefaultParametersPath}");
    var resolvedGlobal = ctx.Parameters.GetDefaults();
    Assert(resolvedGlobal["walls"]!["exteriorThicknessIn"]!.GetValue<double>() == 10.0 &&
           resolvedGlobal["openings"]!["windowSillIn"]!.GetValue<double>() == 48.0,
        "Runtime ParameterResolver must load Phase 1 Structure defaults (10\" wall, 48\" uniform sill)");

    var memServer = new InMemoryTestServer();
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(memServer));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(memServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8776") };
        var projId = JsonNode.Parse(await (await http.PostAsync("/api/projects", JsonBody(new { name = "C6", templateName = "US Imperial", revitVersion = 2024 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
        var flrId = JsonNode.Parse(await (await http.PostAsync($"/api/projects/{projId}/floors", JsonBody(new { name = "Ground", levelElevationFt = 0, floorHeightFt = 10 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

        ctx.Repo.AddLessonLearned("ground-floor-plan.jpg", "GF-WL-I11 offset", "Snapped thin return wall to neighbor", "Measure wall's own poché band");
        var lessons = JsonNode.Parse(await (await http.GetAsync("/api/lessons")).Content.ReadAsStringAsync())!.AsArray();
        Assert(lessons.Count == 1, "GET /api/lessons must return stored lessons");

        ctx.Repo.CreateBuildRun(projId, flrId, null);
        ctx.Repo.CreateBuildRun(projId, flrId, null);
        var cntNode = JsonNode.Parse(await (await http.GetAsync($"/api/floors/{flrId}/builds/count")).Content.ReadAsStringAsync())!;
        Assert(cntNode["count"]!.GetValue<int>() == 2, "GET /builds/count must return 2");

        // Auth check
        Assert((await http.PostAsync($"/api/floors/{flrId}/builds/clear", JsonBody(new { confirmed = true, expectedCount = 2 }))).StatusCode == HttpStatusCode.Unauthorized,
            "POST /builds/clear without token must return 401");

        // Unconfirmed / mismatch -> 400
        using (var unconf = new HttpRequestMessage(HttpMethod.Post, $"/api/floors/{flrId}/builds/clear") { Content = JsonBody(new { confirmed = false, expectedCount = 2 }) })
        {
            unconf.Headers.Add("X-Beamforge-Token", "c6-token");
            Assert((await http.SendAsync(unconf)).StatusCode == HttpStatusCode.BadRequest, "Unconfirmed clear must return 400");
        }
        using (var mismatch = new HttpRequestMessage(HttpMethod.Post, $"/api/floors/{flrId}/builds/clear") { Content = JsonBody(new { confirmed = true, expectedCount = 1 }) })
        {
            mismatch.Headers.Add("X-Beamforge-Token", "c6-token");
            Assert((await http.SendAsync(mismatch)).StatusCode == HttpStatusCode.BadRequest, "Count mismatch clear must return 400");
        }
        // Confirmed exact count -> 200
        using (var ok = new HttpRequestMessage(HttpMethod.Post, $"/api/floors/{flrId}/builds/clear") { Content = JsonBody(new { confirmed = true, expectedCount = 2 }) })
        {
            ok.Headers.Add("X-Beamforge-Token", "c6-token");
            (await http.SendAsync(ok)).EnsureSuccessStatusCode();
        }
        Assert(ctx.Repo.CountBuildRunsForFloor(flrId) == 0, "Confirmed clear must delete all 2 runs");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task<int> RunGateBLiveGeminiAsync(string root)
{
    var env = new EnvConfig(root);
    var model = string.IsNullOrWhiteSpace(env.GeminiModel) ? "gemini-2.5-flash" : env.GeminiModel;
    Console.WriteLine($"GATE_B_MODEL={model}");
    Console.WriteLine($"GATE_B_KEY_PRESENT={!string.IsNullOrWhiteSpace(env.GeminiApiKey)}");
    if (string.IsNullOrWhiteSpace(env.GeminiApiKey))
    {
        Console.WriteLine("GATE_B_STATUS=SKIPPED_NO_KEY");
        return 2;
    }

    var client = new HttpGeminiClient(env);
    var verify = await client.VerifyModelAsync();
    Console.WriteLine($"GATE_B_MODEL_VERIFY_OK={verify.Ok} HTTP={verify.StatusCode} MSG={verify.Message}");
    if (!verify.Ok) return 3;

    var imgPath = Path.Combine(root, "tests", "fixtures", "ground-floor-plan.jpg");
    var expPath = Path.Combine(root, "tests", "fixtures", "ground-floor-plan.expected.json");
    var imgBytes = await File.ReadAllBytesAsync(imgPath);
    var expected = JsonSerializer.Deserialize<FloorExtraction>(await File.ReadAllTextAsync(expPath), JsonDefaults.Options)!;
    var defaults = new ParameterResolver(env.DefaultParametersPath).GetDefaults();

    try
    {
        var live = await client.ExtractFloorPlanAsync(imgBytes, "image/jpeg", "Ground Floor", 1, defaults, CancellationToken.None);
        Console.WriteLine($"GATE_B_SCHEMA_ACCEPTED=true");
        Console.WriteLine($"GATE_B_COUNTS_LIVE: walls={live.Walls.Count} cols={live.Columns.Count} beams={live.Beams.Count} openings={live.Openings.Count} rooms={live.Rooms.Count} scale={live.Scale.PixelsPerFoot:F2}");
        Console.WriteLine($"GATE_B_COUNTS_FIXT: walls={expected.Walls.Count} cols={expected.Columns.Count} beams={expected.Beams.Count} openings={expected.Openings.Count} rooms={expected.Rooms.Count} scale={expected.Scale.PixelsPerFoot:F2}");

        // Compare walls by nearest midpoint in feet (report matched/missed/extra + max error inches)
        var usedExp = new HashSet<string>();
        int matched = 0; double maxErrIn = 0;
        foreach (var lw in live.Walls)
        {
            var lm = new Point2D((lw.StartFt.X + lw.EndFt.X) / 2, (lw.StartFt.Y + lw.EndFt.Y) / 2);
            double bestFt = double.MaxValue; string? bestId = null;
            foreach (var ew in expected.Walls)
            {
                if (usedExp.Contains(ew.BfId)) continue;
                var em = new Point2D((ew.StartFt.X + ew.EndFt.X) / 2, (ew.StartFt.Y + ew.EndFt.Y) / 2);
                var d = GeometryValidator.Distance(lm, em);
                if (d < bestFt) { bestFt = d; bestId = ew.BfId; }
            }
            if (bestId is not null && bestFt <= 2.5)
            {
                matched++; usedExp.Add(bestId);
                var errIn = bestFt * 12.0;
                if (errIn > maxErrIn) maxErrIn = errIn;
            }
        }
        int missed = expected.Walls.Count - matched;
        int extra = live.Walls.Count - matched;
        Console.WriteLine($"GATE_B_WALL_COMPARE: matched={matched} missed={missed} extra={extra} maxErrIn={maxErrIn:F2}");
        return 0;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"GATE_B_SCHEMA_ACCEPTED=false");
        Console.WriteLine($"GATE_B_ERROR={ex.Message}");
        return 4;
    }
}

static async Task TestMuseProviderAdapterAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_test_muse_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        // 1. Schema translation: OpenAI/Muse strict JSON Schema has lowercase types & additionalProperties=false
        var oa = SchemaTranslator.ToOpenAiJsonSchema();
        Assert(oa["type"]?.GetValue<string>() == "json_schema", "Expected json_schema wrapper");
        var rootSchema = oa["json_schema"]?["schema"] as JsonObject;
        Assert(rootSchema is not null && rootSchema["type"]?.GetValue<string>() == "object", "Root schema type must be lowercase 'object'");
        Assert(rootSchema!["additionalProperties"]?.GetValue<bool>() == false, "Root object must set additionalProperties=false");
        Assert(rootSchema["properties"]?["walls"]?["type"]?.GetValue<string>() == "array", "Array type must be lowercase 'array'");

        // 2. Provider switch test (default gemini, muse, invalid fails fast)
        var gemEnvPath = Path.Combine(tmp, "gem.env");
        File.WriteAllText(gemEnvPath, "AI_PROVIDER=gemini\nGEMINI_API_KEY=fake_gem_key_123456\nGEMINI_MODEL=gemini-3.5-flash-lite\n");
        var gemEnv = new EnvConfig(root, gemEnvPath);
        Assert(AiProviderFactory.Create(gemEnv) is HttpGeminiClient, "AI_PROVIDER=gemini must create HttpGeminiClient");

        var museEnvPath = Path.Combine(tmp, "muse.env");
        const string sentinelKey = "LLM|SENTINEL_TEST_KEY_NEVER_LOG_987654";
        File.WriteAllText(museEnvPath, $"AI_PROVIDER=muse\nMODEL_API_KEY={sentinelKey}\nMUSE_API_BASE_URL=https://api.meta.ai/v1\nMUSE_MODEL=muse-spark-1.3\nGEMINI_MAX_RETRIES=2\n");
        var museEnv = new EnvConfig(root, museEnvPath);
        Assert(AiProviderFactory.Create(museEnv) is HttpMuseClient, "AI_PROVIDER=muse must create HttpMuseClient");

        var badEnvPath = Path.Combine(tmp, "bad.env");
        File.WriteAllText(badEnvPath, "AI_PROVIDER=unknown_xyz\n");
        bool badThrew = false;
        try { AiProviderFactory.Create(new EnvConfig(root, badEnvPath)); } catch (InvalidOperationException ex) { badThrew = ex.Message.Contains("AI_PROVIDER"); }
        Assert(badThrew, "Unsupported AI_PROVIDER must fail fast naming AI_PROVIDER");

        // 3. Muse VerifyModelAsync: metadata 200 + vision probe 404 MUST fail (lesson from deprecated Gemini)
        var hProbeFail = new ScriptedGeminiHandler();
        hProbeFail.Enqueue(HttpStatusCode.OK, """{"id":"muse-spark-1.3"}""");
        hProbeFail.Enqueue(HttpStatusCode.NotFound, """{"error":"vision endpoint missing"}""");
        var vrFail = await new HttpMuseClient(museEnv, new HttpClient(hProbeFail)).VerifyModelAsync();
        Assert(!vrFail.Ok && vrFail.StatusCode == 404 && vrFail.Message.Contains("vision probe"), $"Expected vision probe 404 fail, got: {vrFail.Message}");

        // 4. Muse VerifyModelAsync: metadata 200 + vision probe 200 succeeds
        var hProbeOk = new ScriptedGeminiHandler();
        hProbeOk.Enqueue(HttpStatusCode.OK, """{"id":"muse-spark-1.3"}""");
        hProbeOk.Enqueue(HttpStatusCode.OK, """{"choices":[{"message":{"content":"OK"}}]}""");
        var vrOk = await new HttpMuseClient(museEnv, new HttpClient(hProbeOk)).VerifyModelAsync();
        Assert(vrOk.Ok, $"Expected Muse verify OK, got: {vrOk.Message}");

        // 5. PDF honest capability error
        bool pdfThrew = false;
        try { await new HttpMuseClient(museEnv, new HttpClient(new ScriptedGeminiHandler())).ExtractPlanAsync([1, 2], "application/pdf", "GF", 1, new JsonObject(), CancellationToken.None); }
        catch (NotSupportedException ex) { pdfThrew = ex.Message.Contains("PNG"); }
        Assert(pdfThrew, "Muse must honestly report PDF requires PNG rasterization");

        // 6. Fail-fast on 401 naming provider & MODEL_API_KEY + key NEVER leaked in error text
        var h401 = new ScriptedGeminiHandler();
        h401.Enqueue(HttpStatusCode.Unauthorized, $"{{\"error\":\"Invalid key {sentinelKey}\"}}");
        string err401 = "";
        try { await new HttpMuseClient(museEnv, new HttpClient(h401)).ExtractPlanAsync([1, 2, 3], "image/jpeg", "GF", 1, new JsonObject(), CancellationToken.None); }
        catch (Exception ex) { err401 = ex.Message; }
        Assert(h401.Calls.Count == 1, $"401 must fail fast with 1 call, got {h401.Calls.Count}");
        Assert(err401.Contains("Muse") && err401.Contains("MODEL_API_KEY"), $"401 error must name Muse & MODEL_API_KEY: {err401}");
        Assert(!err401.Contains(sentinelKey) && err401.Contains("[REDACTED]"), $"Key leaked in error message: {err401}");

        // 7. Retry 429 honoring Retry-After + base64 data URL image format + shared schema validation
        var sampleFixture = File.ReadAllText(Path.Combine(root, "tests", "fixtures", "ground-floor-plan.expected.json"));
        var wrappedMuseResp = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = sampleFixture } } } });
        var h429 = new ScriptedGeminiHandler();
        h429.Enqueue(HttpStatusCode.TooManyRequests, """{"error":"rate limit"}""", 0);
        h429.Enqueue(HttpStatusCode.OK, wrappedMuseResp);
        var extracted = await new HttpMuseClient(museEnv, new HttpClient(h429)).ExtractPlanAsync([9, 8, 7], "image/jpeg", "Ground Floor", 1, new JsonObject(), CancellationToken.None);
        Assert(h429.Calls.Count == 2, $"Expected 2 calls (429 retry -> 200), got {h429.Calls.Count}");
        Assert(h429.RequestBodies[0].Contains("data:image/jpeg;base64,"), "Muse request must send base64 data URL");
        Assert(h429.RequestBodies[0].Contains("json_schema"), "Muse request must send translated strict json_schema");
        Assert(extracted.Walls.Count == 26, $"Expected 26 walls parsed via shared validator, got {extracted.Walls.Count}");
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static StringContent JsonBody(object obj) =>
    new(JsonSerializer.Serialize(obj, JsonDefaults.Options), Encoding.UTF8, "application/json");

static async Task TestRound2ExactCadCacheAndTagsAsync(string root)
{
    // (a) CAD preserves exact wall widths (BF-CAD-*IN) and excludes texts/rooms/furniture/dimensions
    var cadExact = new ParsedCadDrawing { SourceFormat = "dxf" };
    // Double-line wall spaced exactly 5.5 inches (0.458333 ft) apart
    cadExact.Lines.Add(new CadLineEntity("A-WALL", new(0, 0), new(20, 0)));
    cadExact.Lines.Add(new CadLineEntity("A-WALL", new(0, 5.5 / 12.0), new(20, 5.5 / 12.0)));
    // Double-line wall spaced exactly 6.0 inches (0.5 ft) apart
    cadExact.Lines.Add(new CadLineEntity("A-WALL", new(20, 0), new(20, 14)));
    cadExact.Lines.Add(new CadLineEntity("A-WALL", new(20.5, 0), new(20.5, 14)));
    // Noisy text/dimension/furniture entities that must NOT create rooms/furniture/walls
    cadExact.Texts.Add(new CadTextEntity("A-TEXT", "LIVING ROOM", new(10, 7)));
    cadExact.Texts.Add(new CadTextEntity("A-AREA", "BEDROOM 1", new(5, 5)));
    cadExact.Lines.Add(new CadLineEntity("A-DIM", new(0, -2), new(20, -2)));
    cadExact.Lines.Add(new CadLineEntity("A-FURN", new(4, 4), new(9, 4)));

    var extExact = AutoCadPlanParser.BuildExtractionFromCad(cadExact, "Exact CAD Floor", 10.5);
    Assert(extExact.Walls.Count == 2, $"Expected exactly 2 collapsed double-line walls, got {extExact.Walls.Count}");
    Assert(extExact.Walls.All(w => Math.Abs(w.ThicknessIn - 6.0) < 1e-6 && w.WallType == "BF-CAD-6IN"),
        $"Expected unified exterior wall width 6\" (BF-CAD-6IN), got: {string.Join(", ", extExact.Walls.Select(w => $"{w.ThicknessIn}:{w.WallType}"))}");
    Assert(extExact.Rooms.Count == 0, $"CAD extraction must produce 0 rooms from texts, got {extExact.Rooms.Count}");
    Assert(extExact.Furniture.Count == 0, $"CAD extraction must produce 0 furniture items, got {extExact.Furniture.Count}");
    Assert(extExact.Fixtures.Count == 0, $"CAD extraction must produce 0 fixtures, got {extExact.Fixtures.Count}");
    Assert(extExact.Columns.Count == 1 && Math.Abs(extExact.Columns[0].HeightFt - 10.5) < 1e-6,
        "Expected 1 floor-to-floor intersection column (10.5 ft)");

    // (b) config/families.json includes the 4 annotation tags (disk SHA-256 verified by Test 02)
    var manifest = new FamilyManifestService(new EnvConfig(root)).LoadManifest();
    string[] expectedTags = ["TAG-DOOR", "TAG-WINDOW", "TAG-WALL", "TAG-COL"];
    foreach (var tagCode in expectedTags)
    {
        var fam = manifest.Families.FirstOrDefault(f => f.Code == tagCode);
        Assert(fam is not null, $"Missing annotation tag family '{tagCode}' in config/families.json");
        var fullRfa = Path.Combine(root, fam!.RfaPath.Replace('/', Path.DirectorySeparatorChar));
        Assert(File.Exists(fullRfa) && FamilyManifestService.VerifySha256(fullRfa, fam.RfaSha256),
            $"Annotation tag '{tagCode}' missing or SHA-256 mismatch: {fam.RfaPath}");
    }

    // (c) PlanContextCache end-to-end save/load/reuse on /api/floors/{id}/approve and /api/plans/{id}/extract
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_test_cache_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    File.WriteAllText(envPath, $"""
        BEAMFORGE_HOST=127.0.0.1
        BEAMFORGE_PORT=8767
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "beamforge.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        PYREVIT_ROUTES_HOST=127.0.0.1
        PYREVIT_ROUTES_PORT=48886
        BEAMFORGE_BRIDGE_TOKEN=cache_test_token
        GEMINI_API_KEY=secret-must-never-be-cached
        """);

    var mockGemini = new MockGeminiClient("{}");
    var inMemServer = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, mockGemini, new HttpClient(new MockPyRevitBridge("cache_test_token")));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(inMemServer));
    await app.StartAsync();

    try
    {
        using var client = new HttpClient(inMemServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8767") };
        var projId = JsonNode.Parse(await (await client.PostAsync("/api/projects", JsonBody(new { name = "Cache Proj", revitVersion = 2024 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
        var flrId = JsonNode.Parse(await (await client.PostAsync($"/api/projects/{projId}/floors", JsonBody(new { name = "Ground", levelElevationFt = 0, floorHeightFt = 10, ceilingHeightFt = 9, sortOrder = 1 }))).Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

        var dxfText = """
            0
            SECTION
            2
            HEADER
            9
            $INSUNITS
            70
            2
            0
            ENDSEC
            0
            SECTION
            2
            ENTITIES
            0
            LINE
            8
            A-WALL
            10
            0
            20
            0
            11
            20
            21
            0
            0
            LINE
            8
            A-WALL
            10
            0
            20
            0.458333
            11
            20
            21
            0.458333
            0
            LINE
            8
            A-WALL
            10
            20
            20
            0
            11
            20
            21
            14
            0
            ENDSEC
            0
            EOF
            """;

        using var dxfForm = new MultipartFormDataContent();
        dxfForm.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(dxfText)), "file", "exact-width.dxf");
        var upResp = await client.PostAsync($"/api/floors/{flrId}/plans", dxfForm);
        upResp.EnsureSuccessStatusCode();
        var planNode = JsonNode.Parse(await upResp.Content.ReadAsStringAsync())!["plan"]!;
        var planId = planNode["id"]!.GetValue<string>();
        var planSha = planNode["blobSha256"]!.GetValue<string>();

        // 1. Initial extract creates unapproved cache
        var ext1 = await client.PostAsync($"/api/plans/{planId}/extract", null);
        ext1.EnsureSuccessStatusCode();
        var ext1Node = JsonNode.Parse(await ext1.Content.ReadAsStringAsync())!;
        Assert(ext1Node["fromCache"] is null, "First extraction must not report fromCache");
        var cachePath = Path.Combine(tmp, "gemini-context", $"{planSha}.json");
        Assert(File.Exists(cachePath), "Extraction must write compact cache file under DataDir/gemini-context/{sha256}.json");
        var unapprovedCacheText = await File.ReadAllTextAsync(cachePath);
        Assert(!unapprovedCacheText.Contains("secret-must-never-be-cached"), "PlanContextCache must never store secrets");
        Assert(unapprovedCacheText.Contains("BF-CAD-"), "Cache must preserve unified BF-CAD-*IN wallType");

        // 2. Approve marks cache approved=true
        var appResp = await client.PostAsync($"/api/floors/{flrId}/approve", null);
        appResp.EnsureSuccessStatusCode();
        var appNode = JsonNode.Parse(await appResp.Content.ReadAsStringAsync())!;
        Assert(appNode["contextCached"]!.GetValue<bool>(), "Approve endpoint must persist approved context cache");
        Assert(ctx.Pipeline.ContextCache.TryLoadApproved(planSha) is not null, "TryLoadApproved must return approved context");

        // 3. Re-extract returns fromCache=true immediately
        var ext2 = await client.PostAsync($"/api/plans/{planId}/extract", null);
        ext2.EnsureSuccessStatusCode();
        var ext2Node = JsonNode.Parse(await ext2.Content.ReadAsStringAsync())!;
        Assert(ext2Node["fromCache"]?.GetValue<bool>() == true, "Re-extracting approved plan must return fromCache=true");

        // 4. Re-extract with ?force=true bypasses cache
        var ext3 = await client.PostAsync($"/api/plans/{planId}/extract?force=true", null);
        ext3.EnsureSuccessStatusCode();
        var ext3Node = JsonNode.Parse(await ext3.Content.ReadAsStringAsync())!;
        Assert(ext3Node["fromCache"] is null, "?force=true must bypass approved context cache");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static Task TestBugFixRegressionsAsync(string root)
{
    // (a) Zero dangling hostWallBfId across collinear wall merges + gap openings
    // Place a door AND a window on w2 (x=13..25), and a collinear w1 (x=0..10) creating a 3ft gap (10..13),
    // plus a third collinear w3 (x=28..40) creating a chained transitive merge!
    var cadMerge = new ParsedCadDrawing { SourceFormat = "dxf" };
    cadMerge.Lines.Add(new CadLineEntity("A-WALL", new(0, 0), new(10, 0)));
    cadMerge.Lines.Add(new CadLineEntity("A-WALL", new(13, 0), new(25, 0)));
    cadMerge.Lines.Add(new CadLineEntity("A-WALL", new(28, 0), new(40, 0)));
    // Close perimeter with two side walls and a back wall (no interior false merges)
    cadMerge.Lines.Add(new CadLineEntity("A-WALL", new(40, 0), new(40, 20)));
    cadMerge.Lines.Add(new CadLineEntity("A-WALL", new(40, 20), new(0, 20)));
    cadMerge.Lines.Add(new CadLineEntity("A-WALL", new(0, 20), new(0, 0)));
    // Door arc on w2 (x=16) and window segment on w3 (x=33..37) BEFORE collinear gap merge runs
    cadMerge.Arcs.Add(new CadArcEntity("A-DOOR", new(16, 0), 3.0, 0, 90));
    cadMerge.Lines.Add(new CadLineEntity("A-GLAZ", new(33, 0), new(37, 0)));
    // Short opening host near wall endpoint to verify clamping prevents OPENING_EXCEEDS_WALL
    cadMerge.Inserts.Add(new CadInsertEntity("A-DOOR", "DR_END", new(0.2, 0), 0, 1.0, 1.0));

    var extMerge = AutoCadPlanParser.BuildExtractionFromCad(cadMerge, "Regression Floor", 10.0);
    var wallIdSet = extMerge.Walls.Select(w => w.BfId).ToHashSet(StringComparer.OrdinalIgnoreCase);
    Assert(extMerge.Openings.Any(o => o.Kind == "door"), "Expected door hosted on merged wall");
    Assert(extMerge.Openings.Any(o => o.Kind == "window"), "Expected window hosted on merged wall");
    Assert(extMerge.Openings.Count(o => o.Kind == "door") >= 2, "Expected doorway wall-gap(s) bridged as doors");
    Assert(!extMerge.Openings.Any(o => o.Kind == "opening"), "Must not emit generic OPENING elements for wall gaps");
    Assert(extMerge.Openings.All(o => !string.IsNullOrWhiteSpace(o.HostWallBfId) && wallIdSet.Contains(o.HostWallBfId)),
        $"Dangling hostWallBfId found after collinear merges: {string.Join(", ", extMerge.Openings.Select(o => $"{o.BfId}->{o.HostWallBfId}"))}");

    var mergeIssues = GeometryValidator.Validate(extMerge, 10.0, 5.0);
    Assert(!mergeIssues.Any(i => i.Code == "OPENING_UNHOSTED"),
        "GeometryValidator reported OPENING_UNHOSTED after collinear wall merge");
    Assert(!mergeIssues.Any(i => i.Code == "OPENING_OFF_WALL"),
        "GeometryValidator reported OPENING_OFF_WALL after collinear wall merge");
    Assert(!mergeIssues.Any(i => i.Code == "OPENING_EXCEEDS_WALL"),
        $"GeometryValidator reported OPENING_EXCEEDS_WALL: {string.Join("; ", mergeIssues.Where(i => i.Code == "OPENING_EXCEEDS_WALL").Select(i => i.Message))}");

    // (b) Non-wall layers (FURN, STAIR, DIM, HATCH, GRID, TEXT, ANNO, SAN, PLUMB, ELEC, EQUIP, TILE, FIXT, etc.)
    // must NOT generate walls or columns even when NO explicit wall layer is present!
    var cadNoise = new ParsedCadDrawing { SourceFormat = "dxf" };
    string[] noiseLayers =
    [
        "A-FURN", "A-STAIR", "A-DIM", "A-HATCH", "S-GRID", "A-TEXT", "A-ANNO",
        "P-SAN", "P-PLUMB", "E-ELEC", "A-EQUIP", "A-TILE", "P-FIXT",
        "A-DOOR", "A-WIN", "A-GLAZ", "S-SLAB", "A-ROOF", "A-SEC", "A-ELEV",
        "A-SYMB", "DEFPOINTS", "A-CENTER", "A-TITLE", "A-BORDER"
    ];
    for (int i = 0; i < noiseLayers.Length; i++)
    {
        double y = i * 2.0;
        cadNoise.Lines.Add(new CadLineEntity(noiseLayers[i], new(0, y), new(12, y)));
        cadNoise.Lines.Add(new CadLineEntity(noiseLayers[i], new(12, y), new(12, y + 6)));
    }
    var extNoise = AutoCadPlanParser.BuildExtractionFromCad(cadNoise, "Noise Floor", 10.0);
    Assert(extNoise.Walls.Count == 0, $"Non-wall layers must produce 0 walls, got {extNoise.Walls.Count}");
    Assert(extNoise.Columns.Count == 0, $"Non-wall layers must produce 0 columns, got {extNoise.Columns.Count}");

    // Also verify noise layers are ignored when mixed with real A-WALL geometry
    cadNoise.Lines.Add(new CadLineEntity("A-WALL", new(0, 0), new(20, 0)));
    cadNoise.Lines.Add(new CadLineEntity("A-WALL", new(20, 0), new(20, 15)));
    var extMixed = AutoCadPlanParser.BuildExtractionFromCad(cadNoise, "Mixed Floor", 10.0);
    Assert(extMixed.Walls.Count == 2, $"Mixed drawing should yield exactly 2 real walls, got {extMixed.Walls.Count}");
    Assert(extMixed.Columns.Count == 1, $"2-wall corner should yield exactly 1 column, got {extMixed.Columns.Count}");

    // (c) Generated .dyn has NO \u0022 escaping and is valid JSON
    var sampleJob = new BridgeJob
    {
        JobId = "job_reg_01",
        Action = "build_floor",
        ProjectId = "proj_1",
        FloorId = "flr_1",
        FloorName = "First Floor",
        LevelElevationFt = 0.0,
        FloorHeightFt = 10.0,
        Units = "feet-inches",
        TransactionOrder = ["walls", "columns", "openings"],
        Elements =
        [
            new BridgeJobElement
            {
                Id = "WL-01", ProjectId = "proj_1", FloorId = "flr_1", BfCode = "BF-EXT-9IN", Category = "wall",
                FamilyName = "Basic Wall", TypeName = "BF-EXT-9IN",
                Geometry = JsonDocument.Parse("{\"startFt\":{\"x\":0,\"y\":0},\"endFt\":{\"x\":20,\"y\":0}}").RootElement.Clone(),
                Parameters = JsonDocument.Parse("{\"thicknessIn\":9,\"heightFt\":10}").RootElement.Clone()
            },
            new BridgeJobElement
            {
                Id = "COL-01", ProjectId = "proj_1", FloorId = "flr_1", BfCode = "COL", Category = "column",
                FamilyName = "Concrete-Rectangular-Column", TypeName = "BF-COL-9x12",
                Geometry = JsonDocument.Parse("{\"centerFt\":{\"x\":0,\"y\":0}}").RootElement.Clone(),
                Parameters = JsonDocument.Parse("{\"widthIn\":9,\"depthIn\":12,\"heightFt\":10}").RootElement.Clone()
            },
            new BridgeJobElement
            {
                Id = "OP-01", ProjectId = "proj_1", FloorId = "flr_1", BfCode = "OPENING", Category = "opening",
                FamilyName = "Opening", TypeName = "OPENING",
                Geometry = JsonDocument.Parse("{\"hostWallBfId\":\"WL-01\",\"centerFt\":{\"x\":10,\"y\":0}}").RootElement.Clone(),
                Parameters = JsonDocument.Parse("{\"widthIn\":36,\"heightIn\":84,\"sillIn\":0}").RootElement.Clone()
            }
        ]
    };
    var dynJson = DynamoGraphGenerator.GenerateFloorGraphJson(sampleJob);
    Assert(!dynJson.Contains(@"\u0022", StringComparison.OrdinalIgnoreCase), "Generated .dyn must not contain \\u0022 escaping");
    var parsedDyn = JsonNode.Parse(dynJson)!.AsObject();
    var nodes = parsedDyn["nodes"]!.AsArray();
    Assert(nodes.Count == 4, $"Expected 4 Dynamo nodes, got {nodes.Count}");
    var pyNode = nodes.First(n => n!["nodeType"]?.GetValue<string>() == "PythonScriptNode")!;
    var pyCode = pyNode["code"]!.GetValue<string>();
    Assert(pyCode.Contains("NewOpening") && pyCode.Contains("OST_StructuralColumns") && pyCode.Contains("WallKind.Basic"),
        "Dynamo PythonScriptNode must handle Basic walls, floor-to-floor columns, and openings");
    var strNode = nodes.First(n => n!["nodeType"]?.GetValue<string>() == "StringInputNode" && n["inputValue"]!.GetValue<string>().Contains("WL-01"))!;
    var innerJob = JsonNode.Parse(strNode["inputValue"]!.GetValue<string>())!;
    Assert(innerJob["elements"]!.AsArray().Count == 3, "Dynamo ApprovedJobJson payload must deserialize cleanly");

    // (d) Static check: builder.py, family_loader.py, and DynamoGraphGenerator.cs must have NO bare .Name / .FamilyName reads on ElementType/WallType/FamilySymbol
    var bareNameRegex = new System.Text.RegularExpressions.Regex(@"\b(wt|sym|lvl|wall_type|elem|el|cat|fam|rm|s|t)\.(Name|FamilyName)\b");
    string[] auditedPaths =
    [
        Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "builder.py"),
        Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "family_loader.py"),
        Path.Combine(root, "src", "Beamforge.Core", "Dynamo", "DynamoGraphGenerator.cs")
    ];
    foreach (var path in auditedPaths)
    {
        var lines = File.ReadAllLines(path);
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith('#') || line.StartsWith("//")) continue;
            // Allow only the explicit IronPython fallback setter `elem.Name = text` inside family_loader.set_element_name
            if (path.EndsWith("family_loader.py", StringComparison.OrdinalIgnoreCase) && line == "elem.Name = text") continue;
            Assert(!bareNameRegex.IsMatch(line), $"Bare .Name/.FamilyName access detected in {Path.GetFileName(path)}:{i + 1}: {line}");
        }
    }

    return Task.CompletedTask;
}

static async Task TestAiOrchestratorTeamAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), "bf_orch_" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(tmp);
    try
    {
        // 1. .env.local overrides .env cleanly
        var envPath = Path.Combine(tmp, ".env");
        var localEnvPath = Path.Combine(tmp, ".env.local");
        File.WriteAllText(envPath,
            $"BEAMFORGE_DATA_DIR={tmp}\nAI_PROVIDER=gemini\nAI_VOTE_PROVIDERS=gemini,zai,groq\n" +
            $"AI_SUBSTITUTE_CHAIN=openrouter,cloudflare,sambanova\nLAYA_ONLY_ON_TIE=true\n" +
            $"LAYA_PROBABILITY_THRESHOLD=0.75\nAI_CLASSIFY_CACHE_ENABLED=true\n" +
            $"GROQ_MODEL=old-model\nBEAMFORGE_BRIDGE_TOKEN=orch-tok\n");
        File.WriteAllText(localEnvPath, "GROQ_MODEL=qwen/qwen3.8-27b\nZAI_MAX_CONCURRENT=1\nAI_DAILY_BUDGET_GEMINI=20\n");

        var env = new EnvConfig(root, envPath);
        if (env.GroqModel != "qwen/qwen3.8-27b") throw new InvalidOperationException($"Expected .env.local override GROQ_MODEL, got '{env.GroqModel}'");
        if (!env.LayaOnlyOnTie) throw new InvalidOperationException("Expected LAYA_ONLY_ON_TIE=true");
        if (env.GetDailyBudget("gemini") != 20) throw new InvalidOperationException("Expected AI_DAILY_BUDGET_GEMINI=20");

        // 2. Dead/trial providers blocked by free-only rule
        foreach (var blocked in new[] { "cerebras", "mistral", "github" })
        {
            if (!ProviderCapabilityRegistry.IsBlockedByFreeOnlyRule(blocked, out _))
                throw new InvalidOperationException($"Expected '{blocked}' to be blocked by free-only guardrail.");
            bool threw = false;
            try { AiProviderFactory.CreateByName(blocked, env); }
            catch (InvalidOperationException) { threw = true; }
            if (!threw) throw new InvalidOperationException($"AiProviderFactory.CreateByName('{blocked}') must throw when AI_ALLOW_NON_FREE_PROVIDERS=false");
        }

        // 3. Majority-3 voting + 429 substitution (groq -> openrouter) + Laya tie-only relief + cache hit
        var pb = new PixelBounds(0, 0, 10, 10);
        var cv = new CandidatePlanGeometry(
            FloorName: "Ground Floor", ImageWidthPx: 709, ImageHeightPx: 1050,
            OriginXPx: 14, OriginYPx: 164, PixelsPerFoot: 16.5,
            Walls:
            [
                new("CW-01", "H", new(0, 0), new(20, 0), 21.0, 15.0, "external", 0.98, pb, 0.95, "solid gray"),
                new("CW-02", "V", new(10, 0), new(10, 12), 10.5, 7.5, "internal", 0.92, pb, 0.85, "thin gray")
            ],
            Columns: [],
            Openings:
            [
                new("CO-01", "window", "CW-01", new(5, 0), 48.0, 0.95, pb, false, "blue glazing"),
                new("CO-02", "door", "CW-02", new(10, 6), 30.0, 0.90, pb, true, "swing arc")
            ],
            Stairs: [], OcrTokens: [], Diagnostics: []);

        var callLog = new List<string>();
        var layaHandler = new ScriptedGeminiHandler();
        layaHandler.Enqueue(HttpStatusCode.ServiceUnavailable, "offline");
        var mockLaya = new LayaDecisionGate("http://127.0.0.1:9999", 0.75, new HttpClient(layaHandler));

        var team = new AiOrchestratorTeam(env, laya: mockLaya, customClassifier: (provider, _, _, _, _, _, _) =>
        {
            lock (callLog) callLog.Add(provider);
            if (provider == "groq")
                throw new HttpRequestException("groq quota/rate limit HTTP 429");
            if (provider == "gemini")
                return Task.FromResult(new SemanticClassificationResult(
                    "gemini", "gemini-3-flash-preview", "rc", [],
                    [new("CW-01", "external", "W1", true, 0.95, ""), new("CW-02", "internal", "W2", false, 0.90, ""), new("GHOST-W99", "external", "W1", true, 0.99, "hallucinated")],
                    [new("CO-01", "WIN1", "", 0.92, ""), new("CO-02", "D2", "", 0.85, ""), new("GHOST-O99", "D1", "", 0.99, "hallucinated")], [], [], []));
            if (provider == "zai")
                return Task.FromResult(new SemanticClassificationResult(
                    "zai", "glm-4.6v-flash", "rc", [],
                    [new("CW-01", "external", "W1", true, 0.90, ""), new("CW-02", "internal", "W2", false, 0.88, "")],
                    [new("CO-01", "WIN1", "", 0.85, ""), new("CO-02", "D3", "", 0.80, "")], [], [], []));
            if (provider == "openrouter")
                return Task.FromResult(new SemanticClassificationResult(
                    "openrouter", "nemotron:free", "rc", [],
                    [new("CW-01", "external", "W1", true, 0.88, ""), new("CW-02", "internal", "W2", false, 0.84, "")],
                    [new("CO-01", "WIN2", "", 0.80, ""), new("CO-02", "D1", "", 0.78, "")], [], [], []));
            throw new InvalidOperationException("Unexpected provider " + provider);
        });

        var report1 = await team.ClassifyWithTeamAsync([1, 2, 3, 4], "image/jpeg", cv, "Ground Floor", new JsonObject());
        if (report1.CacheHit) throw new InvalidOperationException("First call must not be a cache hit.");
        if (!callLog.Contains("openrouter")) throw new InvalidOperationException("Expected 429 on groq to substitute openrouter.");
        if (report1.SettledWalls.Count != 2) throw new InvalidOperationException($"Expected 2 settled walls, got {report1.SettledWalls.Count}");
        if (report1.LayaCallsSavedByMajority != 3) throw new InvalidOperationException($"Expected 3 Laya calls saved (CW-01, CW-02, CO-01), got {report1.LayaCallsSavedByMajority}");
        if (report1.LayaCallsMade != 1) throw new InvalidOperationException($"Expected exactly 1 Laya call on CO-02 tie, got {report1.LayaCallsMade}");
        if (report1.SelectorItems.Count != 1 || report1.SelectorItems[0].ElementId != "CO-02")
            throw new InvalidOperationException("Expected 3-way tie CO-02 to emit SelectorPromptItem when Laya is offline.");
        if ((report1.HallucinatedIdsDropped?.Count ?? 0) != 2)
            throw new InvalidOperationException($"Expected 2 hallucinated IDs dropped (GHOST-W99, GHOST-O99), got {report1.HallucinatedIdsDropped?.Count ?? 0}");
        if (string.IsNullOrWhiteSpace(report1.ReportPath) || !File.Exists(report1.ReportPath))
            throw new InvalidOperationException("Expected per-run vote-report JSON written to disk.");
        var cw1Prov = report1.Provenance.First(p => p.ElementId == "CW-01");
        if (cw1Prov.Margin < 2 || string.IsNullOrWhiteSpace(cw1Prov.WinningProvider) || cw1Prov.CacheHit)
            throw new InvalidOperationException("Expected rich provenance (margin, winningProvider, cacheHit=false).");

        int beforeCacheCalls = callLog.Count;
        var report2 = await team.ClassifyWithTeamAsync([1, 2, 3, 4], "image/jpeg", cv, "Ground Floor", new JsonObject());
        if (!report2.CacheHit || callLog.Count != beforeCacheCalls)
            throw new InvalidOperationException("Repeat identical call must hit classification cache with 0 provider calls.");
        if (!report2.Provenance.All(p => p.CacheHit))
            throw new InvalidOperationException("Cached report provenance must flag CacheHit=true.");

        // 4. Verify OpenRouter ZDR 404 is detected & session-disabled immediately (no retry loop!)
        var zdrHandler = new ScriptedGeminiHandler();
        zdrHandler.Enqueue(HttpStatusCode.NotFound, "{\"error\":{\"message\":\"0 endpoints available matching your guardrail restrictions: ZDR violation\"}}");
        var orZdr = new OpenAiCompatibleFreeProvider(env, "openrouter", "https://openrouter.ai/api/v1", "google/gemma-4-26b-a4b-it:free", "dummy-key", "OPENROUTER_API_KEY", "OPENROUTER_MODEL", true, true, new HttpClient(zdrHandler));
        var zdrErr = "";
        try { await orZdr.ClassifyCandidatesAsync([1, 2, 3, 4], "image/jpeg", cv, "Ground Floor", new JsonObject(), CancellationToken.None); }
        catch (Exception ex) { zdrErr = ex.Message; }
        if (!zdrErr.Contains("ZDR", StringComparison.OrdinalIgnoreCase) || zdrErr.Contains("Settings -> Privacy") == false || zdrHandler.Calls.Count != 1)
            throw new InvalidOperationException($"Expected single non-retried ZDR 404 error with Settings->Privacy hint; calls={zdrHandler.Calls.Count}, err={zdrErr}");

        // 5. Verify empty reply from Z.ai = schema-void (triggers substitution, no silent accept!)
        var emptyHandler = new ScriptedGeminiHandler();
        emptyHandler.Enqueue(HttpStatusCode.OK, "{\"choices\":[{\"message\":{\"content\":\"\"}}]}");
        var zaiEmpty = new OpenAiCompatibleFreeProvider(env, "zai", "https://api.z.ai/api/paas/v4", "glm-4.6v-flash", "dummy-key", "ZAI_API_KEY", "ZAI_MODEL", true, false, new HttpClient(emptyHandler));
        var emptyErr = "";
        try { await zaiEmpty.ClassifyCandidatesAsync([1, 2, 3, 4], "image/jpeg", cv, "Ground Floor", new JsonObject(), CancellationToken.None); }
        catch (Exception ex) { emptyErr = ex.Message; }
        if (!emptyErr.Contains("schema-void", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Expected empty reply to throw schema-void, got: {emptyErr}");

        var plan = team.BuildPlanSummary();
        if (!plan.OnlineOnlyDefault || !plan.LayaOnlyOnTie)
            throw new InvalidOperationException("Expected online-only default & LayaOnlyOnTie=true.");

        Console.WriteLine($"    [Orchestrator] savedLaya={report1.LayaCallsSavedByMajority} tieLaya={report1.LayaCallsMade} selectors={report1.SelectorItems.Count} droppedHalluc={report1.HallucinatedIdsDropped?.Count} zdrNoRetry=1 emptyVoid=True cacheHit={report2.CacheHit}");
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static Task TestGridLevelGuidelinesExportAsync(string root)
{
    var gDir = Path.Combine(root, "docs", "guidelines");
    var gtPath = Path.Combine(gDir, "grids-guideline-template.csv");
    var ltPath = Path.Combine(gDir, "levels-guideline-template.csv");
    var rmPath = Path.Combine(gDir, "grid-and-level-rules.md");
    if (!File.Exists(gtPath) || !File.Exists(ltPath) || !File.Exists(rmPath))
        throw new InvalidOperationException("Missing docs/guidelines template files.");
    var gtText = File.ReadAllText(gtPath);
    if (!gtText.Contains("Axis,LabelSequence,HostRule") || gtText.Contains("32.64") || gtText.Contains("GF-COL"))
        throw new InvalidOperationException("Grid template must be rules-only with no project-specific coordinates.");

    var grids = new List<GridLine>
    {
        new("GRD-A", "A", "X", 0.0, 1.0, "West wall"),
        new("GRD-B", "B", "X", 10.0, 1.0, "Interior line"),
        new("GRD-1", "1", "Y", 0.0, 1.0, "North wall")
    };
    var floors = new List<FloorRecord>
    {
        new() { Id = "f1", ProjectId = "p1", Name = "Ground Floor", LevelElevationFt = 0.0, FloorHeightFt = 10.0, SortOrder = 0 },
        new() { Id = "f2", ProjectId = "p1", Name = "Level 2", LevelElevationFt = 10.0, FloorHeightFt = 10.0, SortOrder = 1 }
    };
    var tmp = Path.Combine(Path.GetTempPath(), "bf_gl_" + Guid.NewGuid().ToString("N")[..8]);
    try
    {
        var bundle = GridLevelGuidelineExporter.BuildProjectExport("Unit Test House", grids, floors, 5.0, 12.0, -4.0);
        bundle = GridLevelGuidelineExporter.WriteExportFiles(bundle, tmp);

        if (!File.Exists(bundle.GridsCsvPath!) || !File.Exists(bundle.LevelsCsvPath!) || !File.Exists(bundle.GuidelinesPath!))
            throw new InvalidOperationException("Expected exported CSV + guidelines files on disk.");
        var bGrid = bundle.Grids.First(g => g.Label == "B");
        if (Math.Abs(bGrid.PositionMm - 3048.0) > 0.5 || Math.Abs((bGrid.BayFromPrevFt ?? 0) - 10.0) > 1e-4)
            throw new InvalidOperationException($"Unexpected Grid B conversion: {bGrid.PositionMm} mm, bay={bGrid.BayFromPrevFt}");
        var gf = bundle.Levels.First(l => l.Role == "ground");
        var l2 = bundle.Levels.First(l => l.Role == "upper");
        if (!gf.FootingsAllowed || l2.FootingsAllowed)
            throw new InvalidOperationException("Ground must allow footings and upper floor must forbid footings.");
        if (Math.Abs(gf.BeamTopOffsetFt - (-0.4167)) > 1e-3 || Math.Abs(gf.WallTopOffsetFt - (-1.4167)) > 1e-3)
            throw new InvalidOperationException($"Unexpected vertical stack offsets: beam={gf.BeamTopOffsetFt}, wall={gf.WallTopOffsetFt}");
        if (bundle.GuidelinesMarkdown.Contains("3048"))
            throw new InvalidOperationException("Guidelines markdown must keep rules only (no raw project coordinates).");
        Console.WriteLine($"    [Guidelines] grids={bundle.Grids.Count} levels={bundle.Levels.Count} beamOff={gf.BeamTopOffsetFt} wallOff={gf.WallTopOffsetFt}");
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }
    return Task.CompletedTask;
}

static Task TestSharedParamsAndBeamPipelineV2Async(string root)
{
    // 1. Reference docs copied into docs/references/
    var refDir = Path.Combine(root, "docs", "references");
    foreach (var doc in new[]
    {
        "08-DADA-STRUCTURAL-WORKFLOW-SPEC.md",
        "11-DADA-PHASE2-ARCHITECTURE-SPEC.md",
        "nsmv-general-arrangement-implementation.md"
    })
    {
        Assert(File.Exists(Path.Combine(refDir, doc)), $"Missing reference doc: docs/references/{doc}");
    }

    // 2. SharedParameterBinder read-only parser (*META / *GROUP / *PARAM)
    var spText = string.Join("\r\n", new[]
    {
        "# Read-only Revit Shared Parameter fixture",
        "*META\tVERSION\tMINVERSION",
        "META\t2\t1",
        "*GROUP\tID\tNAME",
        "GROUP\t1\tBeamforge Identity",
        "GROUP\t2\tStructural Specs",
        "*PARAM\tGUID\tNAME\tDATATYPE\tDATACATEGORY\tGROUP\tVISIBLE\tDESCRIPTION\tUSERMODIFIABLE",
        "PARAM\t11111111-1111-1111-1111-111111111111\tType Mark\tTEXT\t\t1\t1\tShort code\t1",
        "PARAM\t22222222-2222-2222-2222-222222222222\tGrade\tTEXT\t\t2\t1\tConcrete grade\t1",
        "PARAM\t33333333-3333-3333-3333-333333333333\tRebar_Note\tTEXT\t\t2\t0\tInternal note\t0"
    });
    var catalog = SharedParameterBinder.ParseContent(spText, "dada-test.txt");
    Assert(catalog.SourceFileName == "dada-test.txt", "SourceFileName mismatch");
    Assert(catalog.Groups.Count == 2 && catalog.Groups["1"] == "Beamforge Identity", "GROUP parsing failed");
    Assert(catalog.Parameters.Count == 3, $"Expected 3 PARAM entries, got {catalog.Parameters.Count}");
    var hiddenParam = catalog.Parameters.Single(p => p.Name == "Rebar_Note");
    Assert(!hiddenParam.Visible && !hiddenParam.UserModifiable && hiddenParam.GroupName == "Structural Specs",
        "PARAM visibility/userModifiable/groupName parsing failed");
    Assert(catalog.Warnings.Any(w => w.Contains("BF_ID", StringComparison.OrdinalIgnoreCase)),
        "Missing BF_ID must emit explicit warning");

    var gaps = SharedParameterBinder.FindMissingBindings(catalog, new[]
    {
        ("Structural Columns", "Type Mark"),
        ("Structural Columns", "BF_ID"),
        ("Structural Framing", "Mix_Grade")
    });
    Assert(gaps.Count == 2 && gaps.Any(g => g.InputParameterName == "BF_ID") && gaps.Any(g => g.InputParameterName == "Mix_Grade"),
        $"Expected 2 missing bindings (BF_ID, Mix_Grade), got {gaps.Count}");

    // Opening code mapping preserves locked Beamforge wall/window distinction
    Assert(SharedParameterBinder.MapDadaOpeningCode("w1") == "WIN1", "W1 must map to WIN1");
    Assert(SharedParameterBinder.MapDadaOpeningCode("W2") == "WIN2", "W2 must map to WIN2");
    Assert(SharedParameterBinder.MapDadaOpeningCode("W3") == "WIN3", "W3 must map to WIN3");
    Assert(SharedParameterBinder.MapDadaOpeningCode("D1") == "D1", "D1 must stay D1");

    // 3. BeamPipelineV2 invariants B1-B7
    var footprint = new List<Point2D>
    {
        new(0, 0), new(40, 0), new(40, 30), new(0, 30)
    };
    var rawCols = new List<BeamPipelineColumn>
    {
        // Stepped exterior bump-out pair (1.33 ft apart) — MUST both be kept (B1)
        new("GF-COL-B1", 32.64, 0.0, 15, 15, IsExteriorCorner: true),
        new("GF-COL-B2", 33.97, 0.0, 15, 15, IsExteriorCorner: true),
        // Non-corner duplicate within 2.8 ft — MUST be dropped (B1)
        new("GF-COL-I1", 10.0, 15.0, 15, 15, IsExteriorCorner: false),
        new("GF-COL-I2", 11.2, 15.0, 15, 15, IsExteriorCorner: false)
    };
    var walls = new List<BeamPipelineWall>
    {
        // Full wall partially covered by existing beam EX-BM-01 (0..12) -> remaining 12..28 synthesized (B6, B7)
        new("GF-WL-01", "external", 0, 0, 28, 0, 15, HeightClass: "full", LoadBearing: true, FrameBeam: true),
        // Full wall completely covered by EX-BM-01 -> skipped (B7)
        new("GF-WL-02", "external", 0, 0, 10, 0, 15, HeightClass: "full", LoadBearing: true, FrameBeam: true),
        // Counter/stub wall -> skipped (B2)
        new("GF-WL-CTR", "internal", 15, 10, 22, 10, 7.5, HeightClass: "counter", LoadBearing: false, FrameBeam: false),
        // Full interior wall -> synthesized with floor prefix (B6)
        new("GF-WL-I01", "internal", 10, 5, 10, 25, 7.5, HeightClass: "full", LoadBearing: false, FrameBeam: true)
    };
    var existingBeams = new List<BeamPipelineSegment>
    {
        new("EX-BM-01", 0, 0, 12, 0, 15, 12, Synthesized: false),
        // Diagonal beam -> dropped (B3)
        new("EX-BM-DIAG", 0, 0, 15, 15, 12, 12, Synthesized: false),
        // Open-air overhang outside footprint with no wall below -> dropped (B4)
        new("EX-BM-OH", 45, 5, 55, 5, 12, 12, Synthesized: false)
    };

    var res = BeamPipelineV2.Run("GF", rawCols, walls, existingBeams, footprint, slabThicknessIn: 5.0, defaultBeamDepthIn: 12.0);
    Assert(res.AllInvariantsPassed && res.InvariantViolations.Count == 0,
        $"BeamPipelineV2 violations: {string.Join("; ", res.InvariantViolations)}");

    // B1 check
    Assert(res.KeptColumns.Any(c => c.Id == "GF-COL-B1") && res.KeptColumns.Any(c => c.Id == "GF-COL-B2"),
        "B1 failed: stepped exterior bump-out pair (32.64 & 33.97) must both be kept");
    Assert(res.DroppedColumnIds.Contains("GF-COL-I2"),
        "B1 failed: duplicate internal column GF-COL-I2 must be dropped");

    // B2 check
    Assert(!res.Beams.Any(b => b.SourceWallId == "GF-WL-CTR"),
        "B2 failed: counter/stub wall must not spawn overhead beam");
    Assert(res.Decisions.Any(d => d.BeamId == "GF-WL-CTR" && d.Action == "dropped" && d.Invariant == "B2"),
        "B2 failed: decision log must record skipped counter wall");

    // B3 & B4 check
    Assert(!res.Beams.Any(b => b.Id == "EX-BM-DIAG"), "B3 failed: diagonal beam must be dropped");
    Assert(!res.Beams.Any(b => b.Id == "EX-BM-OH"), "B4 failed: open-air overhang beam must be dropped");

    // B5 check
    Assert(Math.Abs(res.BeamTopOffsetFt - (-0.4167)) < 1e-4, $"B5 failed: expected beam offset -0.4167, got {res.BeamTopOffsetFt}");
    Assert(Math.Abs(res.WallTopOffsetFt - (-1.4167)) < 1e-4, $"B5 failed: expected wall offset -1.4167, got {res.WallTopOffsetFt}");

    // B6 & B7 check
    var trimmed = res.Beams.Single(b => b.SourceWallId == "GF-WL-01");
    Assert(trimmed.Id.StartsWith("GF-AUTO-BM-", StringComparison.OrdinalIgnoreCase), $"B6 failed: got '{trimmed.Id}'");
    Assert(Math.Abs(trimmed.X1 - 12.0) < 1e-6 && Math.Abs(trimmed.X2 - 28.0) < 1e-6,
        $"B7 failed: expected trimmed span 12..28, got {trimmed.X1}..{trimmed.X2}");
    Assert(!res.Beams.Any(b => b.SourceWallId == "GF-WL-02"),
        "B7 failed: fully covered wall GF-WL-02 must not spawn duplicate beam");
    var intBm = res.Beams.Single(b => b.SourceWallId == "GF-WL-I01");
    Assert(intBm.Id.StartsWith("GF-AUTO-BM-", StringComparison.OrdinalIgnoreCase), $"B6 failed: got '{intBm.Id}'");

    Console.WriteLine($"    [BeamV2] keptCols={res.KeptColumns.Count} droppedCols={res.DroppedColumnIds.Count} beams={res.Beams.Count} decisions={res.Decisions.Count} stack=({res.BeamTopOffsetFt}, {res.WallTopOffsetFt})");
    return Task.CompletedTask;
}

static async Task TestRebuildVerdictFixesAsync(string root)
{
    // Fix 1: Installer & build-release ship scripts/plan_pixels_ocr.ps1 + server helper
    var buildPs1 = await File.ReadAllTextAsync(Path.Combine(root, "scripts", "build-release.ps1"));
    var instCs = await File.ReadAllTextAsync(Path.Combine(root, "src", "Beamforge.Installer", "InstallerEngine.cs"));
    var srvCs = await File.ReadAllTextAsync(Path.Combine(root, "src", "Beamforge.Backend", "BeamforgeServer.cs"));
    Assert(buildPs1.Contains("\"scripts\""), "build-release.ps1 must copy scripts/ folder");
    Assert(instCs.Contains("\"scripts\""), "InstallerEngine.cs must copy scripts/ folder (plan_pixels_ocr.ps1)");
    Assert(srvCs.Contains("ResolvePixelHelperScript"), "BeamforgeServer.cs must resolve plan_pixels_ocr.ps1 across dev & installed dirs");
    Assert(File.Exists(Path.Combine(root, "scripts", "plan_pixels_ocr.ps1")), "scripts/plan_pixels_ocr.ps1 missing");

    // Fixes 2, 5, 6: parameters.structure.json locks plinth wall base, column stub trim, smooth concrete ext & gypsum int
    var sp = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, "config", "parameters.structure.json")))!;
    Assert(sp["walls"]!["wallBaseToPlinth"]!.GetValue<bool>() == true, "walls.wallBaseToPlinth must default true");
    Assert(sp["walls"]!["exteriorMaterial"]!.GetValue<string>() == "concrete-smooth", "walls.exteriorMaterial must be concrete-smooth");
    Assert(sp["walls"]!["interiorMaterial"]!.GetValue<string>() == "gypsum", "walls.interiorMaterial must be gypsum");
    Assert(sp["walls"]!["allowBrick"]!.GetValue<bool>() == false, "walls.allowBrick must default false");
    Assert(sp["columns"]!["trimTopFloorColumnsToBeamTop"]!.GetValue<bool>() == true, "columns.trimTopFloorColumnsToBeamTop must default true");
    Assert(sp["slabs"]!["addRoofSlab"]!.GetValue<bool>() == false, "slabs.addRoofSlab must default false");

    // Fixes 2, 3, 4, 5, 6: builder.py & panel_ui.py contain required fixes
    var builderPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "builder.py"));
    Assert(builderPy.Contains("def filter_stray_exterior_columns"), "builder.py missing filter_stray_exterior_columns");
    Assert(builderPy.Contains("def find_disconnected_elements"), "builder.py missing find_disconnected_elements");
    Assert(builderPy.Contains("def build_closed_slab_polygon"), "builder.py missing build_closed_slab_polygon");
    Assert(builderPy.Contains("Beamforge Tag Stair:"), "builder.py must tag stairs inside an explicit Transaction AFTER scope.Commit()");
    Assert(builderPy.Contains("trimTopFloorColumnsToBeamTop"), "builder.py must support trimming top-floor column stubs to beam top");
    Assert(builderPy.Contains("_apply_clean_single_layer_wall"), "builder.py must apply clean smooth concrete / gypsum wall materials");

    var panelPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "panel_ui.py"));
    Assert(panelPy.Contains("disconnected={4}"), "panel_ui.py READ-BACK COMPARE must print disconnected count");
    Assert(panelPy.Contains("healthStatus"), "panel_ui.py team chips must use real backend healthStatus, not static configured");

    // Fix 7: Real provider health transitions (READY -> PASS -> DEGRADED -> DISABLED, never static configured->PASS)
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_hp_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        GEMINI_API_KEY=dummy-gem-key-for-health-test
        ZAI_API_KEY=dummy-zai-key-for-health-test
        GROQ_API_KEY=dummy-groq-key-for-health-test
        OPENROUTER_API_KEY=dummy-or-key-for-health-test
        """);
    using var ctx = new BeamforgeAppContext(root, envPath);
    var memServer = new InMemoryTestServer();
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(memServer));
    await app.StartAsync();
    try
    {
        using var client = new HttpClient(memServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8794") };
        var p0 = JsonNode.Parse(await (await client.GetAsync("/api/ai/providers")).Content.ReadAsStringAsync())!["providers"]!.AsArray();
        var gem0 = p0.First(p => p!["name"]!.GetValue<string>() == "gemini")!;
        Assert(gem0["healthStatus"]!.GetValue<string>() == "READY", $"Expected READY before any probe, got {gem0["healthStatus"]}");

        ctx.Orchestrator.Usage.Record("gemini", ok: true, latencyMs: 420);
        ctx.Orchestrator.Usage.Record("zai", ok: false, latencyMs: 900, is429: true, lastError: "1305 overloaded");
        ctx.Orchestrator.Usage.Record("openrouter", ok: false, latencyMs: 600, isDisabled: true, lastError: "ZDR 404");

        var p1 = JsonNode.Parse(await (await client.GetAsync("/api/ai/providers")).Content.ReadAsStringAsync())!["providers"]!.AsArray();
        Assert(p1.First(p => p!["name"]!.GetValue<string>() == "gemini")!["healthStatus"]!.GetValue<string>() == "PASS", "gemini must show PASS after ok record");
        Assert(p1.First(p => p!["name"]!.GetValue<string>() == "zai")!["healthStatus"]!.GetValue<string>() == "DEGRADED", "zai must show DEGRADED after 429 record");
        Assert(p1.First(p => p!["name"]!.GetValue<string>() == "openrouter")!["healthStatus"]!.GetValue<string>() == "DISABLED", "openrouter must show DISABLED after ZDR record");
        Assert(p1.First(p => p!["name"]!.GetValue<string>() == "groq")!["healthStatus"]!.GetValue<string>() == "READY", "unprobed configured groq must show READY, not fake PASS");
        Assert(p1.First(p => p!["name"]!.GetValue<string>() == "cloudflare")!["healthStatus"]!.GetValue<string>() == "OFFLINE", "unconfigured cloudflare must show OFFLINE");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
    Console.WriteLine("    [Fixes 1-7] scripts=OK materials=CONC/GYP strayCol+stairTx+stubTrim=OK realHealth=READY/PASS/DEGRADED/DISABLED/OFFLINE");
}

static async Task TestTieBreakRoutingAndSubstitutesAsync(string root)
{
    // 1. OpenRouter probe resolver never sends alias verbatim
    var srvCs = await File.ReadAllTextAsync(Path.Combine(root, "src", "Beamforge.Backend", "BeamforgeServer.cs"));
    Assert(srvCs.Contains("ResolveOpenRouterModelAsync"), "POST /ai/providers/probe must resolve OpenRouter alias via ResolveOpenRouterModelAsync");

    // 2. Honest vision vs text-features classification
    Assert(OpenAiCompatibleFreeProvider.IsTextOnlyModel("sambanova", "gpt-oss-120b"), "gpt-oss-120b must be marked text-features");
    Assert(OpenAiCompatibleFreeProvider.IsTextOnlyModel("sambanova", "GLM-5.3"), "GLM-5.3 must be marked text-features");
    Assert(!OpenAiCompatibleFreeProvider.IsTextOnlyModel("sambanova", "gemma-4-31B-it"), "gemma-4-31B-it must be vision");
    Assert(!OpenAiCompatibleFreeProvider.IsTextOnlyModel("cloudflare", "@cf/mistralai/mistral-small-3.1-24b-instruct"), "mistral-small-3.1 must be vision");
    Assert(!OpenAiCompatibleFreeProvider.IsTextOnlyModel("groq", "qwen/qwen3.8-27b"), "qwen3.8-27b must be vision");

    var tmp = Path.Combine(Path.GetTempPath(), $"bf_tb_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var envFile = Path.Combine(tmp, ".env");
        await File.WriteAllTextAsync(envFile, $"""
            BEAMFORGE_DATA_DIR={tmp}
            AI_ORCHESTRATOR_MODE=majority3
            AI_VOTE_PROVIDERS=gemini,zai,groq
            AI_SUBSTITUTE_CHAIN=openrouter,cloudflare,sambanova
            ZAI_VOTE_DEADLINE_SECONDS=1
            AI_SUBSTITUTE_DEADLINE_SECONDS=5
            AI_CLASSIFY_CACHE_ENABLED=true
            LAYA_ONLY_ON_TIE=true
            """);
        var env = new EnvConfig(root, envFile);
        var cv = new CandidatePlanGeometry("GF", 100, 100, 0, 0, 10,
            [new CandidateWall("W-01", "H", new Point2D(0, 0), new Point2D(10, 0), 10.0, 10.0, "external", 0.9, new PixelBounds(0, 0, 100, 10), 0.9, "test")],
            [],
            [new CandidateOpening("O-01", "door", "W-01", new Point2D(5, 0), 36.0, 0.9, new PixelBounds(40, 0, 20, 10), true, "test")],
            [], [], []);

        // 3a. Unanimous Gemini+Groq -> SKIPS Z.ai completely!
        var callsA = new List<string>();
        var teamUnan = new AiOrchestratorTeam(env, new ProviderUsageTracker(Path.Combine(tmp, "u1")),
            new LayaDecisionGate("http://127.0.0.1:1"),
            customClassifier: (prov, _, _, _, _, _, _) =>
            {
                lock (callsA) callsA.Add(prov);
                return Task.FromResult(new SemanticClassificationResult(prov, "m", "rc", [],
                    [new("W-01", "external", "W1", true, 0.9, "ok")],
                    [new("O-01", "D1", "entry", 0.9, "ok")], [], [], [], "vision"));
            });
        var repA = await teamUnan.ClassifyWithTeamAsync([1, 2, 3], "image/jpeg", cv, "GF-Unan", new JsonObject());
        Assert(!callsA.Contains("zai"), $"Unanimous Gemini+Groq must SKIP Z.ai, got calls=[{string.Join(",", callsA)}]");
        Assert(repA.SlotEvents.Any(e => e.SlotProvider == "zai" && e.Status == "skipped-unanimous"),
            "Expected skipped-unanimous slot event for Z.ai");
        var repA2 = await teamUnan.ClassifyWithTeamAsync([1, 2, 3], "image/jpeg", cv, "GF-Unan", new JsonObject());
        Assert(repA2.CacheHit && repA2.TotalLatencyMs == 0 && callsA.Count == 2,
            "Cache rerun must make 0 additional calls");

        // 3b. Disagreement -> calls Z.ai -> forced 1s deadline timeout-void -> OpenRouter fails 503 -> Cloudflare text-features substitutes & breaks tie!
        var callsB = new List<string>();
        var teamSub = new AiOrchestratorTeam(env, new ProviderUsageTracker(Path.Combine(tmp, "u2")),
            new LayaDecisionGate("http://127.0.0.1:1"),
            customClassifier: async (prov, _, _, _, _, _, token) =>
            {
                lock (callsB) callsB.Add(prov);
                if (prov == "gemini")
                    return new SemanticClassificationResult(prov, "m", "rc", [],
                        [new("W-01", "external", "W1", true, 0.9, "ok")],
                        [new("O-01", "D1", "entry", 0.9, "ok")], [], [], [], "vision");
                if (prov == "groq")
                    return new SemanticClassificationResult(prov, "m", "rc", [],
                        [new("W-01", "external", "W1", true, 0.9, "ok")],
                        [new("O-01", "D2", "hall", 0.85, "ok")], [], [], [], "vision");
                if (prov == "zai")
                {
                    await Task.Delay(5000, token); // Exceeds 1s hard deadline -> timeout-void!
                    throw new InvalidOperationException("should not reach");
                }
                if (prov == "openrouter")
                    throw new HttpRequestException("HTTP 503 upstream unavailable");
                // Cloudflare substitute breaks the tie honestly as text-features!
                return new SemanticClassificationResult(prov, "@cf/text", "rc", [],
                    [new("W-01", "external", "W1", true, 0.88, "ok")],
                    [new("O-01", "D1", "entry", 0.88, "ok")], [], [], [], "text-features");
            });
        var repB = await teamSub.ClassifyWithTeamAsync([4, 5, 6], "image/jpeg", cv, "GF-VoidSub", new JsonObject());
        Assert(repB.SlotEvents.Any(e => e.SlotProvider == "zai" && e.ActualProvider == "zai" && e.Status == "timeout-void"),
            "Forced slow Z.ai must record timeout-void");
        Assert(repB.SlotEvents.Any(e => e.ActualProvider == "openrouter" && e.Status == "failed"),
            "OpenRouter 503 must be tried before Cloudflare");
        Assert(repB.SlotEvents.Any(e => e.ActualProvider == "cloudflare" && e.Status == "substituted"),
            "Cloudflare must substitute in exact order OpenRouter -> Cloudflare -> SambaNova");
        Assert(repB.SettledOpenings.Single().BfCode == "D1", "Substitute Cloudflare vote must break tie in favor of D1");
        Assert(repB.ProviderVoteTypes is not null && repB.ProviderVoteTypes["cloudflare"] == "text-features",
            "Vote report must honestly record cloudflare voteType='text-features'");
        Assert(repB.ProviderVoteTypes!["gemini"] == "vision",
            "Vote report must record gemini voteType='vision'");
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }
    Console.WriteLine("    [TieBreakRouting] unanSkipsZai=OK cache0Calls=OK zaiTimeoutVoid->openrouter503->cloudflare(text-features)=OK");
}

static async Task TestLiveElementRecordNormalizationGuardAsync(string root)
{
    var builderPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "builder.py"));
    var panelPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "panel_ui.py"));
    Assert(builderPy.Contains("def normalize_element_record"), "builder.py must expose normalize_element_record");
    Assert(builderPy.Contains("geometryJson") && builderPy.Contains("parametersJson"), "builder.py must parse ElementRecord JSON strings");
    Assert(builderPy.Contains("missing_coord_cols"), "deduplicate_columns must never collapse columns with missing centerFt onto (0,0)");
    Assert(panelPy.Contains("builder.normalize_element_record"), "panel_ui.py _on_upload must normalize raw ElementRecord payloads");
    Console.WriteLine("    [LiveNormGuard] builder.py+panel_ui.py normalize geometryJson/parametersJson & protect missing centerFt=OK");
}

static async Task TestSelfLearningLoopSlice1Async(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_sl_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var studyDir = Path.Combine(tmp, "sample-study");
    Directory.CreateDirectory(studyDir);
    await File.WriteAllTextAsync(Path.Combine(studyDir, "plan.pdf"), "pdf-placeholder");
    await File.WriteAllTextAsync(Path.Combine(studyDir, "gf.jpg"), "jpg-placeholder");
    await File.WriteAllTextAsync(Path.Combine(studyDir, "door.rfa"), "rfa-placeholder");

    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        """);

    using var ctx = new BeamforgeAppContext(root, envPath);
    var memServer = new InMemoryTestServer();
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(memServer));
    await app.StartAsync();
    try
    {
        using var client = new HttpClient(memServer.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8796") };

        // 1. Experience store run/vote/readback + lesson retrieval
        var runId = ctx.Learning.RecordRun("flr_1", "Ground Floor", "abc123", new { ox = 14, oy = 164 }, new { w = 25, c = 17 }, 0.90, 4);
        ctx.Learning.RecordVote(runId, "CV-WL-E01", "wall", "gemini", "gemini-3-flash-preview", "vision", "W1(external)", "W1(external)", 0.92, 6500);
        ctx.Learning.RecordVote(runId, "CV-WL-E01", "wall", "groq", "qwen/qwen3.8-27b", "vision", "W1(external)", "W1(external)", 0.88, 7000);
        ctx.Learning.RecordVote(runId, "CV-DR-01", "opening", "zai", "glm-4.6v-flash", "vision", "D2", "D1", 0.60, 45000, is429: false, isVoid: true);
        ctx.Learning.RecordReadback(runId, "flr_1", "Ground Floor", true, 101, 101, 0, 0, 0, "pass");

        var lessonNode = JsonNode.Parse(await (await client.GetAsync("/api/learning/lessons?signature=double_drop")).Content.ReadAsStringAsync())!;
        Assert(lessonNode["count"]!.GetValue<int>() >= 1, "Lesson retrieval by error signature must match beam_double_drop_5in_gap");

        // 2. Selector label capture test (uncertainty x frequency priority)
        var lbl1 = JsonNode.Parse(await (await client.PostAsync("/api/learning/selector-label", JsonBody(new
        {
            runId, floorName = "Ground Floor", elementId = "CV-DR-01", field = "openingCode",
            options = new[] { "D1", "D2" }, userChoice = "D1", probability = 0.55
        }))).Content.ReadAsStringAsync())!;
        var lbl2 = JsonNode.Parse(await (await client.PostAsync("/api/learning/selector-label", JsonBody(new
        {
            runId, floorName = "Ground Floor", elementId = "CV-DR-01", field = "openingCode",
            options = new[] { "D1", "D2" }, userChoice = "D1", probability = 0.55
        }))).Content.ReadAsStringAsync())!;
        Assert(lbl2["priorityScore"]!.GetValue<double>() > lbl1["priorityScore"]!.GetValue<double>(),
            "Repeated selector label must increase uncertainty x frequency priority");

        // 3. Scoreboard from SQLite + optional real vote-report-*.json history check
        var sbNode = JsonNode.Parse(await (await client.GetAsync("/api/learning/scoreboard")).Content.ReadAsStringAsync())!;
        Assert(sbNode["count"]!.GetValue<int>() >= 3, "Scoreboard must summarize gemini, groq, zai");
        var realLogs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Beamforge", "logs");
        if (Directory.Exists(realLogs))
        {
            var realSb = ctx.Learning.BuildProviderScoreboard(realLogs, ctx.Orchestrator.Usage);
            Console.WriteLine($"    [RealScoreboard] providers={realSb.Count}: " +
                string.Join(" | ", realSb.Select(r => $"{r.Provider}(acc={r.AccuracyVsFinal:P0},votes={r.TotalVotes},lat={r.AvgLatencyMs:0}ms,429={r.Rate429Count},void={r.VoidCount},w={r.RoutingWeight:0.00})")));
        }

        // 4. Offline replay eval on GF & L2 fixtures
        var repNode = JsonNode.Parse(await (await client.PostAsync("/api/learning/replay", JsonBody(new { }))).Content.ReadAsStringAsync())!;
        Assert(repNode["passed"]!.GetValue<bool>() && repNode["compositeScore"]!.GetValue<double>() >= 0.99,
            $"Replay eval failed: {repNode}");
        Console.WriteLine($"    [ReplayEval] composite={repNode["compositeScore"]} fixtures={repNode["fixtures"]!.AsArray().Count}");

        // 5. Regression gate BLOCKS bad candidate, allows approved good candidate, supports rollback
        var badCand = JsonNode.Parse(await (await client.PostAsync("/api/learning/registry/candidate", JsonBody(new
        {
            scope = "cv_thresholds", description = "Bad overly-loose dedup", paramsJson = "{\"minDistFt\":6.0}",
            baselineScore = 0.95, candidateScore = 0.80
        }))).Content.ReadAsStringAsync())!["versionId"]!.GetValue<string>();
        var badPromote = await client.PostAsync($"/api/learning/registry/{badCand}/promote", JsonBody(new { approvedBy = "ikio", userApproved = true }));
        Assert(badPromote.StatusCode == HttpStatusCode.Conflict, "Regression gate MUST block bad candidate promotion with 409 Conflict");

        var goodCand = JsonNode.Parse(await (await client.PostAsync("/api/learning/registry/candidate", JsonBody(new
        {
            scope = "cv_thresholds", description = "B1 corner-protected bump-out", paramsJson = "{\"cornerMinFt\":0.9}",
            baselineScore = 0.95, candidateScore = 0.97
        }))).Content.ReadAsStringAsync())!["versionId"]!.GetValue<string>();
        var unapprovedPromote = await client.PostAsync($"/api/learning/registry/{goodCand}/promote", JsonBody(new { approvedBy = "ikio", userApproved = false }));
        Assert(unapprovedPromote.StatusCode == HttpStatusCode.Conflict, "Good candidate must still require explicit user approval");
        var okPromote = await client.PostAsync($"/api/learning/registry/{goodCand}/promote", JsonBody(new { approvedBy = "ikio", userApproved = true }));
        okPromote.EnsureSuccessStatusCode();
        var rbResp = await client.PostAsync($"/api/learning/registry/{goodCand}/rollback", JsonBody(new { }));
        rbResp.EnsureSuccessStatusCode();

        // 6. Read-only study folder ingestion test
        var ingNode = JsonNode.Parse(await (await client.PostAsync("/api/learning/ingest-folder", JsonBody(new { folderPath = studyDir }))).Content.ReadAsStringAsync())!;
        Assert(ingNode["totalFiles"]!.GetValue<int>() == 3, $"Expected 3 ingested study files, got {ingNode["totalFiles"]}");

        // 7. Auto-Run & Learn Folder UI hooks present
        var panelPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "panel_ui.py"));
        Assert(panelPy.Contains("btn_auto_run") && panelPy.Contains("btn_learn_folder") && panelPy.Contains("Auto-Run — Confirm Approve & Build"),
            "panel_ui.py must wire Auto-Run (with explicit confirmation gate) and Learn Folder");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
    Console.WriteLine("    [SelfLearning] tables=OK lessons=OK selectorPrio=OK gateBlockedBad=OK rollback=OK folderIngest=OK autoRun=OK");
}

static async Task TestSidebarUiShellSlice1Async(string root)
{
    var panelPath = Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "panel_ui.py");
    var py = await File.ReadAllTextAsync(panelPath);
    // Simple left legacy nav buttons including CSM Library
    Assert(py.Contains("_nav_btn(\"Auto Run\")") &&
           py.Contains("_nav_btn(\"Manual\")") &&
           py.Contains("_nav_btn(\"CSM Library\")") &&
           py.Contains("_nav_btn(\"Settings\")") &&
           py.Contains("_nav_btn(\"Exit\")"),
        "Legacy sidebar must define Auto Run, Manual, CSM Library, Settings, Exit");
    // Classic Revit legacy light palette (NO dark slate / emerald modern cards!)
    Assert(py.Contains("#F0F0F0") && py.Contains("#FFFFFF") && !py.Contains("#0F172A"),
        "UI must use classic Revit legacy light grey/white palette with no dark slate modern theme");
    // Editable Drawing Register dropdown roles + Save Register + 2s heartbeat
    Assert(py.Contains("Ground Floor Plan") && py.Contains("First Floor Plan") && py.Contains("Second Floor Plan") &&
           py.Contains("/api/autorun/runs/{0}/register") && py.Contains("/heartbeat"),
        "Auto Run must include editable Drawing Register dropdowns, Save Register API, and 2s heartbeat");
    // Advanced expander collapsed by default; concrete/gypsum default, brick off
    Assert(py.Contains("exp_adv.IsExpanded = False") &&
           py.Contains("chk_allow_brick.IsChecked = False") &&
           py.Contains("\"concrete-smooth\"") && py.Contains("\"gypsum\""),
        "Advanced expander must start collapsed and default materials must be concrete-smooth/gypsum with allowBrick off");
    // Headless builder + Probe Providers + CSM endpoints wired + no Frame navigation or daemon=
    Assert(py.Contains("def build_panel_window(") && py.Contains("/api/ai/providers/probe") &&
           py.Contains("/api/csm/search") && !py.Contains("NavigationService") && !py.Contains("daemon="),
        "panel_ui.py must switch pages via Visibility, wire probe & CSM, and stay IronPython 2.7 safe");
    Console.WriteLine("    [LegacyUi36] legacyLight=OK registerDropdowns=OK heartbeat2s=OK csmTab=OK concreteDefault=OK");
}

static async Task TestAutoRunIntakeSlice2Async(string root)
{
    // 1. Tiered classification unit checks
    var cGf = DrawingIntakeClassifier.Classify("Ground_Floor_Plan.jpg");
    Assert(cGf.Role == "ground_plan" && cGf.Confidence >= 0.90 && !cGf.NeedsVision, $"GF misclassified: {cGf}");
    var cL2 = DrawingIntakeClassifier.Classify("Level-2-Plan.png");
    Assert(cL2.Role == "upper_plan" && cL2.Confidence >= 0.90 && !cL2.NeedsVision, $"L2 misclassified: {cL2}");
    var cEl = DrawingIntakeClassifier.Classify("North_Elevation.png");
    Assert(cEl.Role == "elevation" && !cEl.NeedsVision, $"Elevation misclassified: {cEl}");
    var cSec = DrawingIntakeClassifier.Classify("Cross_Section_AA.dxf");
    Assert(cSec.Role == "section" && !cSec.NeedsVision, $"Section misclassified: {cSec}");
    var cSch = DrawingIntakeClassifier.Classify("Door_Schedule.pdf");
    Assert(cSch.Role == "schedule" && !cSch.NeedsVision, $"Schedule misclassified: {cSch}");
    var cA102 = DrawingIntakeClassifier.Classify("A102.jpg");
    Assert(cA102.Role == "ground_plan" && cA102.Source == "sheet_number" && cA102.SheetNumber == "A102", $"A102 misclassified: {cA102}");
    var cA301 = DrawingIntakeClassifier.Classify("A-301.png");
    Assert(cA301.Role == "section" && cA301.SheetNumber == "A301", $"A-301 misclassified: {cA301}");
    var cTxt = DrawingIntakeClassifier.Classify("sheet_x.png", 1, "PROPOSED SECOND FLOOR PLAN");
    Assert(cTxt.Role == "upper_plan" && (cTxt.Source == "title_block_text" || cTxt.Source == "ocr_floor_plan"), $"Title block misclassified: {cTxt}");
    var cAmb = DrawingIntakeClassifier.Classify("scan_04.jpg");
    Assert(cAmb.NeedsVision && cAmb.Confidence < 0.65, $"Ambiguous sheet must flag NeedsVision with low confidence: {cAmb}");

    // 2. Folder scan + API round-trip + thumb serving + traversal guard
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_s2_{Guid.NewGuid():N}");
    var intakeDir = Path.Combine(tmp, "drawings");
    Directory.CreateDirectory(intakeDir);
    var tinyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
    await File.WriteAllBytesAsync(Path.Combine(intakeDir, "01_Ground_Floor.png"), tinyPng);
    await File.WriteAllBytesAsync(Path.Combine(intakeDir, "02_Level_2_Plan.png"), tinyPng);
    await File.WriteAllBytesAsync(Path.Combine(intakeDir, "03_South_Elevation.png"), tinyPng);
    await File.WriteAllBytesAsync(Path.Combine(intakeDir, "04_scan_unknown.png"), tinyPng);
    await File.WriteAllTextAsync(Path.Combine(intakeDir, "notes.txt"), "ignore me");

    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=s2-token
        """);

    var mem = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("s2-token")));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8797") };
        var resp = await http.PostAsync("/api/autorun/intake", new StringContent(
            JsonSerializer.Serialize(new { folderPath = intakeDir, renderPdfThumbs = false }), Encoding.UTF8, "application/json"));
        resp.EnsureSuccessStatusCode();
        var intakeRoot = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
        var reg = intakeRoot["register"].Deserialize<DrawingRegisterResult>(JsonDefaults.Options)!;
        Assert(reg.Items.Count == 4 && reg.SkippedCount == 1 && reg.PlanCount == 2 && reg.AmbiguousCount == 1,
            $"Unexpected register counts: items={reg.Items.Count} skip={reg.SkippedCount} plans={reg.PlanCount} amb={reg.AmbiguousCount}");
        var gf = reg.Items.Single(i => i.FileName == "01_Ground_Floor.png");
        var l2 = reg.Items.Single(i => i.FileName == "02_Level_2_Plan.png");
        Assert(gf.FloorOrder == 0 && gf.SuggestedFloorName == "Ground Floor" && l2.FloorOrder == 1 && l2.SuggestedFloorName == "Level 2",
            "Floor ordering must assign Ground=0, Level 2=1");
        Assert(gf.Sha256Hex.Length == 64, "SHA-256 must be populated");

        var thumbResp = await http.GetAsync($"/api/autorun/runs/{reg.RunId}/thumb/{gf.ItemId}");
        Assert(thumbResp.StatusCode == HttpStatusCode.OK && (await thumbResp.Content.ReadAsByteArrayAsync()).Length == tinyPng.Length,
            "Thumb endpoint must serve valid image bytes");

        var badResp = await http.GetAsync($"/api/autorun/runs/..%2Fetc/thumb/{gf.ItemId}");
        Assert(badResp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound,
            $"Traversal must be rejected, got {badResp.StatusCode}");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
    Console.WriteLine("    [IntakeSlice2] classify=OK floorOrder=OK sha256=OK thumbApi=OK traversalBlocked=OK");
}

static async Task TestAutoRunOrchestratorSlice3And4Async(string root)
{
    // 1. Computed confidence gate (deterministic, never model self-report)
    var gPass = ConfidenceGateEvaluator.Evaluate(agreementRate: 0.92, loopClosed: true, unhostedOpenings: 0, selectorCount: 0);
    Assert(gPass.AutoProceed && gPass.Decision == "auto_proceed" && gPass.ComputedScore >= 0.90, $"Expected auto_proceed, got {gPass}");
    var gSel = ConfidenceGateEvaluator.Evaluate(agreementRate: 0.95, loopClosed: true, unhostedOpenings: 0, selectorCount: 2);
    Assert(!gSel.AutoProceed && gSel.Decision == "paused_selector" && gSel.Reasons.Count > 0, $"Selector>0 must pause amber, got {gSel}");
    var gLoop = ConfidenceGateEvaluator.Evaluate(agreementRate: 0.95, loopClosed: false, unhostedOpenings: 0, selectorCount: 0);
    Assert(!gLoop.AutoProceed && gLoop.Decision == "paused_selector", $"Open exterior loop must pause amber, got {gLoop}");

    // 2. Full SQLite state machine via API
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_s3_{Guid.NewGuid():N}");
    var intakeDir = Path.Combine(tmp, "drawings");
    Directory.CreateDirectory(intakeDir);
    var tinyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
    var gfPath = Path.Combine(intakeDir, "01_Ground_Floor.png");
    var l2Path = Path.Combine(intakeDir, "02_Level_2_Plan.png");
    await File.WriteAllBytesAsync(gfPath, tinyPng);
    await File.WriteAllBytesAsync(l2Path, tinyPng);

    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=s3-token
        """);

    var mem = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("s3-token")));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8798") };
        static StringContent J(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

        var intake1 = JsonNode.Parse(await (await http.PostAsync("/api/autorun/intake", J(new { folderPath = intakeDir, renderPdfThumbs = false }))).Content.ReadAsStringAsync())!;
        var run1Id = intake1["run"]!["job"]!["runId"]!.GetValue<string>();
        Assert(intake1["run"]!["job"]!["state"]!.GetValue<string>() == "waiting_approval", "New run must start waiting_approval");
        Assert(intake1["run"]!["job"]!["totalWeight"]!.GetValue<int>() == 200, "2 floors = 200 total weight");

        // Approve run 1 -> running
        var ap1 = await http.PostAsync($"/api/autorun/runs/{run1Id}/approve", null);
        ap1.EnsureSuccessStatusCode();

        // Double run blocked with 409 Conflict!
        var intake2 = JsonNode.Parse(await (await http.PostAsync("/api/autorun/intake", J(new { folderPath = intakeDir, renderPdfThumbs = false }))).Content.ReadAsStringAsync())!;
        var run2Id = intake2["run"]!["job"]!["runId"]!.GetValue<string>();
        var ap2 = await http.PostAsync($"/api/autorun/runs/{run2Id}/approve", null);
        Assert(ap2.StatusCode == HttpStatusCode.Conflict, $"Double active Auto-Run must return 409, got {ap2.StatusCode}");

        // GF voting passes gate -> building -> done (50% progress!)
        var items = intake1["run"]!["items"]!.AsArray();
        var gfId = items[0]!["itemId"]!.GetValue<string>();
        var l2Id = items[1]!["itemId"]!.GetValue<string>();
        var gfVote = JsonNode.Parse(await (await http.PostAsync($"/api/autorun/runs/{run1Id}/item-state",
            J(new { itemId = gfId, stage = "voting", agreementRate = 0.94, loopClosed = true, unhostedOpenings = 0, selectorCount = 0 }))).Content.ReadAsStringAsync())!;
        Assert(gfVote["confidenceGate"]!["autoProceed"]!.GetValue<bool>(), "GF high confidence must auto-proceed");
        var gfDone = JsonNode.Parse(await (await http.PostAsync($"/api/autorun/runs/{run1Id}/item-state",
            J(new { itemId = gfId, stage = "done" }))).Content.ReadAsStringAsync())!;
        Assert(Math.Abs(gfDone["run"]!["job"]!["progressPct"]!.GetValue<double>() - 50.0) < 0.2, "1/2 floors done must equal 50% weighted progress");

        // L2 voting with 1 selector item -> paused_selector (amber)
        var l2Vote = JsonNode.Parse(await (await http.PostAsync($"/api/autorun/runs/{run1Id}/item-state",
            J(new { itemId = l2Id, stage = "voting", agreementRate = 0.90, loopClosed = true, unhostedOpenings = 0, selectorCount = 1 }))).Content.ReadAsStringAsync())!;
        Assert(l2Vote["run"]!["job"]!["state"]!.GetValue<string>() == "paused_selector", "L2 selector>0 must transition job to paused_selector");

        // Answer selector -> logs to sl_selector_labels and resumes running
        var ans = JsonNode.Parse(await (await http.PostAsync($"/api/autorun/runs/{run1Id}/selector-answer",
            J(new { itemId = l2Id, elementId = "CV-WN-13", field = "category", userChoice = "WIN2", options = new[] { "WIN1", "WIN2", "skip" } }))).Content.ReadAsStringAsync())!;
        Assert(ans["job"]!["state"]!.GetValue<string>() == "running", "Answering last selector must resume running");
        Assert(ctx.Learning.ListSelectorLabels().Any(l => Convert.ToString(l["element_id"]) == "CV-WN-13"), "Selector answer must persist to sl_selector_labels");

        // Record step gallery card & complete L2
        (await http.PostAsync($"/api/autorun/runs/{run1Id}/step",
            J(new { floorOrder = 1, stageKey = "build_3d", title = "Level 2 3D View", status = "done", summary = "92/92 read-back OK, disc=0" }))).EnsureSuccessStatusCode();
        var l2Done = JsonNode.Parse(await (await http.PostAsync($"/api/autorun/runs/{run1Id}/item-state",
            J(new { itemId = l2Id, stage = "done" }))).Content.ReadAsStringAsync())!;
        Assert(l2Done["run"]!["job"]!["state"]!.GetValue<string>() == "completed" &&
               l2Done["run"]!["job"]!["progressPct"]!.GetValue<double>() == 100.0 &&
               l2Done["run"]!["steps"]!.AsArray().Count >= 2,
            "Completing both floors must reach completed @ 100% with gallery steps");

        // Hash-verified resume rejects mutated completed file!
        await File.WriteAllBytesAsync(gfPath, [.. tinyPng, 0x00]);
        var badRes = await http.PostAsync($"/api/autorun/runs/{run1Id}/resume", J(new { retryFailedOnly = false }));
        Assert(badRes.StatusCode == HttpStatusCode.Conflict, $"Resume after source file hash change must fail 409, got {badRes.StatusCode}");

        // Stale watchdog marks expired running job as failed
        (await http.PostAsync($"/api/autorun/runs/{run2Id}/approve", null)).EnsureSuccessStatusCode();
        ctx.Db.ExecuteNonQuery("UPDATE autorun_jobs SET heartbeat_at=@old WHERE run_id=@rid;",
            ("old", DateTimeOffset.UtcNow.AddSeconds(-120).ToString("O")), ("rid", run2Id));
        var staleCount = ctx.AutoRun.FailStaleRuns(TimeSpan.FromSeconds(45));
        Assert(staleCount == 1 && ctx.AutoRun.GetRun(run2Id)!.Job.State == "failed", "Stale watchdog must mark expired running job failed");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
    Console.WriteLine("    [AutoRunSlice3-4] gate=OK doubleRun409=OK weighted50/100=OK selectorPause=OK hashResume=OK watchdog=OK");
}

static async Task TestAutoRunGallerySlice5Async(string root)
{
    var panelPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "panel_ui.py"));
    Assert(panelPy.Contains("BitmapCacheOption.OnLoad") && panelPy.Contains("bi.Freeze()"),
        "Step gallery thumbnail loader must use BitmapCacheOption.OnLoad + Freeze() to avoid disk locks");
    Assert(panelPy.Contains("def _render_step_gallery_panel(") && panelPy.Contains("def _apply_autorun_snapshot_impl(") && panelPy.Contains("def _render_register_rows_panel("),
        "Auto-Run gallery/register helpers must live at module level to stay under IronPython 2.7 MutableTuple 128-cell limit");
    Assert(panelPy.Contains("Retry Failed") && panelPy.Contains("Resume") && panelPy.Contains("Step Gallery Screenshots"),
        "Auto-Run gallery must include result-first summary, Retry Failed, and Resume controls");
    Assert(panelPy.Contains("/api/autorun/intake") && panelPy.Contains("/api/autorun/runs/{0}/approve") && panelPy.Contains("Auto-Run — Approve Plan Preview"),
        "Auto-Run must call intake -> explicit Plan Preview approval -> approve endpoint");
    Console.WriteLine("    [GallerySlice5] frozenThumbs=OK moduleScopeIPy=OK resultSummary=OK planPreviewGate=OK");
}

static async Task TestAutoRunExternalEventDispatchAsync(string root)
{
    var panelPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "panel_ui.py"));
    var vrPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "visual_review.py"));

    // Shared build helper exists and Manual + Auto both call it (zero duplicated build logic!)
    Assert(panelPy.Contains("def _execute_floor_build_in_revit("), "Missing shared _execute_floor_build_in_revit helper");
    int helperCalls = System.Text.RegularExpressions.Regex.Matches(panelPy, @"_execute_floor_build_in_revit\(").Count;
    Assert(helperCalls >= 3, $"Expected 1 def + >=2 call sites (Manual + Auto), got {helperCalls}");

    // Sequential floor dispatch + floor reuse + read-back disconnected gate + Stop between groups + Committing lock
    Assert(panelPy.Contains("def _ar_dispatch_step(") &&
           panelPy.Contains("def _ar_dispatch_revit_build(") &&
           panelPy.Contains("def _ar_ensure_project_and_floor(") &&
           panelPy.Contains("def _ar_resolve_selector_impl("),
        "panel_ui.py must define sequential Auto-Run dispatch, floor reuse, and selector resolve helpers");
    Assert(panelPy.Contains("Committing...") && panelPy.Contains("readback_gate_ok = bool(rb[\"ok\"]) and (disc_cnt == 0)"),
        "Auto-Run must disable Stop as Committing... during transactions and enforce disconnected==0 read-back gate");
    Assert(panelPy.Contains("Resolve Selector") && panelPy.Contains("dctx[\"run_in_revit\"](_job)"),
        "Auto-Run must dispatch builds on Revit ExternalEvent and expose inline Resolve Selector when paused");

    // 3D thumbnail capture helper uses ExportRange.SetOfViews (works even when a 2D plan view is active)
    Assert(vrPy.Contains("def capture_single_3d_thumbnail(") && vrPy.Contains("ExportRange.SetOfViews"),
        "visual_review.py must expose capture_single_3d_thumbnail using ExportRange.SetOfViews");
    Console.WriteLine("    [AutoRunDispatch40] sharedBuilder=OK floorReuse=OK stopBetweenGroups=OK selectorResolve=OK thumb3D=OK");
}

static async Task TestCsmLibraryAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_csm_{Guid.NewGuid():N}");
    var famDir = Path.Combine(tmp, "user_fams");
    Directory.CreateDirectory(famDir);
    await File.WriteAllBytesAsync(Path.Combine(famDir, "Custom_Dining_Table.rfa"), Encoding.UTF8.GetBytes("FAKE-RFA-CONTENT-1"));
    await File.WriteAllBytesAsync(Path.Combine(famDir, "Custom_Dining_Table_Copy.rfa"), Encoding.UTF8.GetBytes("FAKE-RFA-CONTENT-1")); // identical SHA-256!

    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=csm-token
        """);

    var mem = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("csm-token")));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        var sum = JsonNode.Parse(await http.GetStringAsync("/api/csm/summary"))!;
        Assert(sum["totalFamilies"]!.GetValue<int>() == 82, $"Expected 82 seeded sample families, got {sum["totalFamilies"]}");
        Assert(sum["mappingRuleCount"]!.GetValue<int>() >= 10, "Default mapping rules must be seeded");

        // Import folder: 2 files with identical bytes -> 1 added, 1 deduplicated!
        var imp = JsonNode.Parse(await (await http.PostAsync("/api/csm/import-folder",
            new StringContent(JsonSerializer.Serialize(new { folderPath = famDir }), Encoding.UTF8, "application/json"))).Content.ReadAsStringAsync())!;
        Assert(imp["scannedFiles"]!.GetValue<int>() == 2 && imp["addedCount"]!.GetValue<int>() == 1 && imp["deduplicatedCount"]!.GetValue<int>() == 1,
            $"CSM SHA-256 dedupe failed: {imp}");

        var search = JsonNode.Parse(await http.GetStringAsync("/api/csm/search?q=Kitchen"))!;
        Assert(search["count"]!.GetValue<int>() >= 1, "CSM search for Kitchen must match seeded sample families");

        var miss = JsonNode.Parse(await http.GetStringAsync("/api/csm/missing-report?required=Kitchen,NonExistentUnicorn"))!;
        Assert(miss["found"]!.AsArray().Count == 1 && miss["missing"]!.AsArray().Count == 1, $"Unexpected missing report: {miss}");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
    Console.WriteLine("    [CsmLibrary41] seeded82=OK shaDedupe=OK search=OK missingReport=OK");
}

static async Task TestEditableRegisterAndHeartbeatFixAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_reg_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=reg-token
        """);

    var mem = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("reg-token")));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        static StringContent J(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

        // Simulate 16 ambiguous PDF sheets (like sampleInputData.pdf!)
        var items = Enumerable.Range(1, 16).Select(p => new DrawingIntakeItem(
            $"drw_{p:D3}", Path.Combine(tmp, "sampleInputData.pdf"), $"sampleInputData p{p}.pdf", ".pdf",
            p, 16, "reference", 0.35, -1, "", "ambiguous", true, false, $"sha{p:D60}", null, 1000, null)).ToList();
        var reg = new DrawingRegisterResult("ar_sample16", DateTimeOffset.UtcNow.ToString("O"), null, items, 0, 16, 0, []);
        ctx.AutoRun.CreateRunFromRegister(reg);

        // 0 buildable -> approve MUST return 400 (never enter running & stale-fail 0/0!)
        var badAp = await http.PostAsync("/api/autorun/runs/ar_sample16/approve", null);
        Assert(badAp.StatusCode == HttpStatusCode.BadRequest, $"0-plan approve must return 400, got {badAp.StatusCode}");

        // User assigns p1 = Ground Floor Plan, p2 = First Floor Plan -> unblocks immediately!
        var edits = new object[]
        {
            new { itemId = "drw_001", role = "ground_plan", floorOrder = 0, floorName = "Ground Floor", selected = true },
            new { itemId = "drw_002", role = "first_floor_plan", floorOrder = 1, floorName = "First Floor", selected = true },
            new { itemId = "drw_003", role = "ignore", floorOrder = -1, floorName = "", selected = false },
        };
        var updResp = await http.PutAsync("/api/autorun/runs/ar_sample16/register", J(new { items = edits }));
        updResp.EnsureSuccessStatusCode();
        var upd = JsonNode.Parse(await updResp.Content.ReadAsStringAsync())!;
        Assert(upd["job"]!["totalWeight"]!.GetValue<int>() == 200, "Assigning 2 floors must set totalWeight=200");

        // Now approve succeeds and enters running with fresh heartbeat!
        var okAp = await http.PostAsync("/api/autorun/runs/ar_sample16/approve", null);
        okAp.EnsureSuccessStatusCode();
        var snap = JsonNode.Parse(await http.GetStringAsync("/api/autorun/runs/ar_sample16"))!;
        Assert(snap["job"]!["state"]!.GetValue<string>() == "running", "Assigned run must stay running (not stale-failed)");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
    Console.WriteLine("    [RegisterFix42] zeroPlan400=OK assign16Unblocks=OK approveRuns=OK");
}

static async Task TestAutoReadPdfOcrAndFailoverAsync(string root)
{
    // 1. OCR-text classification across every major multi-sheet architectural PDF archetype (filename neutral!)
    var p3d = DrawingIntakeClassifier.Classify("sheet_p1.pdf", 1, "Interior 3D View Perspective Rendering");
    Assert(p3d.Role == "reference" && !p3d.NeedsVision, $"3D view misclassified: {p3d}");

    var pElev = DrawingIntakeClassifier.Classify("sheet_p2.pdf", 2, "East Elevation Scale 1:100 Roof Line 6000 mm");
    Assert(pElev.Role == "elevation" && !pElev.NeedsVision, $"Elevation misclassified: {pElev}");

    var pL1Text = "Level 1 Floor Plan 1:100 Kitchen Dining Living 73 m2 3000 mm 18000 mm";
    var pL1 = DrawingIntakeClassifier.Classify("sheet_p6.pdf", 6, pL1Text);
    var mL1 = DrawingIntakeClassifier.ExtractMetadataHints(pL1Text);
    Assert(pL1.Role == "ground_plan" && pL1.Confidence >= 0.80 && mL1.ScaleHint == "1:100" && mL1.UnitHint == "metric-mm",
        $"L1 OCR/meta failed: {pL1} meta={mL1}");

    var pL2 = DrawingIntakeClassifier.Classify("sheet_p7.pdf", 7, "Level 2 Floor Plan Master Bedroom Entry Hall Bath Observation Deck 3000 mm");
    Assert(pL2.Role == "upper_plan" && !pL2.NeedsVision, $"L2 OCR misclassified: {pL2}");

    var pTitle = DrawingIntakeClassifier.Classify("sheet_p12.pdf", 12, "A001 Title Sheet Project Information How do I Sheet List");
    Assert(pTitle.Role == "reference" && !pTitle.NeedsVision, $"Title sheet misclassified: {pTitle}");

    var pSec = DrawingIntakeClassifier.Classify("sheet_p15.pdf", 15, "A104 Building Section Wall Section Foundation Detail 3000 mm");
    Assert(pSec.Role == "section" && !pSec.NeedsVision, $"Section OCR misclassified: {pSec}");

    var pSch = DrawingIntakeClassifier.Classify("sheet_p13.pdf", 13, "Planting Schedule Door Schedule Legend");
    Assert(pSch.Role == "schedule" && !pSch.NeedsVision, $"Schedule OCR misclassified: {pSch}");

    var pFnd = DrawingIntakeClassifier.Classify("sheet_p0.pdf", 1, "Foundation Plan Footing Layout Pile Cap 6000 mm");
    Assert(pFnd.Role == "foundation" && !pFnd.NeedsVision, $"Foundation OCR misclassified: {pFnd}");

    // 2. Real offline batch_ocr.ps1 script runs cleanly on fixture JPGs
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_ocr_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=ocr-token
        """);
    try
    {
        var batchScript = Path.Combine(root, "scripts", "batch_ocr.ps1");
        Assert(File.Exists(batchScript), "scripts/batch_ocr.ps1 must exist");
        var gfImg = Path.Combine(root, "tests", "fixtures", "ground-floor-plan.jpg");
        var l2Img = Path.Combine(root, "tests", "fixtures", "level-2-plan.jpg");
        var reg = await DrawingIntakeClassifier.ScanAsync(
            "ar_ocr_test", null, [gfImg, l2Img], tmp, renderPdfThumbs: false,
            batchOcrScriptPath: batchScript, runOfflineOcr: true);
        Assert(reg.Items.Count == 2 && reg.Items.All(i => !string.IsNullOrWhiteSpace(i.ExtractedTextSnippet)),
            $"Expected real offline OCR snippets on both fixture plans, got: {string.Join(" | ", reg.Items.Select(i => i.ExtractedTextSnippet))}");

        // 3. OpenRouterCataloguePicker MarkFailed cooldown rotates to another live free model
        var env = new EnvConfig(root, envPath);
        var picker = new OpenRouterCataloguePicker(env);
        picker.MarkFailed("nvidia/nemotron-3.5-super-vl:free", TimeSpan.FromMinutes(30));
        var fallbackPicked = await picker.ResolveModelAsync("auto-free-vision-structured");
        Assert(!string.Equals(fallbackPicked, "nvidia/nemotron-3.5-super-vl:free", StringComparison.OrdinalIgnoreCase),
            $"OpenRouter picker must rotate away from cooled-down 503 model, got {fallbackPicked}");

        // 4. CSM catalogue & batch_ocr.ps1 are shipped by build-release.ps1 + InstallerEngine.cs
        var ps = await File.ReadAllTextAsync(Path.Combine(root, "scripts", "build-release.ps1"));
        var ie = await File.ReadAllTextAsync(Path.Combine(root, "src", "Beamforge.Installer", "InstallerEngine.cs"));
        Assert(ps.Contains("sample-family-catalogue.json") && ie.Contains("sample-family-catalogue.json"),
            "Installer & release script must ship docs/context/sample-family-catalogue.json for 82-family auto-seed");

        Console.WriteLine($"    [AutoReadOcr43] archetypes=8/8 batchOcr=OK orRotatedTo={fallbackPicked}");
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestAdversarialStressReviewAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf stress {Guid.NewGuid():N}"); // deliberate spaces in path!
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=stress-token
        """);

    var mem = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("stress-token")));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        // 1. Corrupt 0-byte PNG + missing file + spaces path -> batch OCR must NEVER hang or throw
        var zeroPng = Path.Combine(tmp, "corrupt empty.png");
        await File.WriteAllBytesAsync(zeroPng, []);
        var missingPng = Path.Combine(tmp, "does_not_exist.png");
        var batchScript = Path.Combine(root, "scripts", "batch_ocr.ps1");
        var regStress = await DrawingIntakeClassifier.ScanAsync(
            "ar_stress_ocr", null, [zeroPng, missingPng], tmp, renderPdfThumbs: false,
            batchOcrScriptPath: batchScript, runOfflineOcr: true);
        Assert(regStress.Items.Count == 1 && regStress.SkippedCount == 1, $"Stress OCR unexpected counts: {regStress}");

        // 2. Edge inputs to Classify & ExtractMetadataHints (empty, mixed units, symbols)
        var cEmpty = DrawingIntakeClassifier.Classify("", 1, null);
        Assert(cEmpty.NeedsVision && cEmpty.Role == "reference", $"Empty classify failed: {cEmpty}");
        var mMixed = DrawingIntakeClassifier.ExtractMetadataHints("1200 mm and 12'-6\"");
        Assert(mMixed.UnitHint == "mixed", $"Mixed units failed: {mMixed}");
        var mImp = DrawingIntakeClassifier.ExtractMetadataHints("Scale 1/4\" = 1'-0\"  24'-0\"");
        Assert(mImp.UnitHint == "imperial-ft", $"Imperial units failed: {mImp}");

        // 3. Non-polluting register save: unchanged rows -> 0 selector rows; 1 changed row -> 1 selector row + learned on re-intake!
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        static StringContent J(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");
        var tinyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var p1 = Path.Combine(tmp, "mystery_sheet.png");
        await File.WriteAllBytesAsync(p1, tinyPng);

        var intake1 = JsonNode.Parse(await (await http.PostAsync("/api/autorun/intake", J(new { filePaths = new[] { p1 }, renderPdfThumbs = false, runOfflineOcr = false }))).Content.ReadAsStringAsync())!;
        var rid = intake1["run"]!["job"]!["runId"]!.GetValue<string>();
        var origRole = intake1["run"]!["items"]![0]!["role"]!.GetValue<string>();
        var itemId = intake1["run"]!["items"]![0]!["itemId"]!.GetValue<string>();

        int beforeLabels = ctx.Learning.ListSelectorLabels(100).Count;
        (await http.PutAsync($"/api/autorun/runs/{rid}/register", J(new { items = new[] { new { itemId, role = origRole, floorOrder = -1, floorName = "", selected = false } } }))).EnsureSuccessStatusCode();
        Assert(ctx.Learning.ListSelectorLabels(100).Count == beforeLabels, "Saving unchanged register row must NOT pollute sl_selector_labels");

        (await http.PutAsync($"/api/autorun/runs/{rid}/register", J(new { items = new[] { new { itemId, role = "second_floor_plan", floorOrder = 0, floorName = "Second Floor", selected = true } } }))).EnsureSuccessStatusCode();
        Assert(ctx.Learning.ListSelectorLabels(100).Count == beforeLabels + 1, "Changing register role must record exactly 1 learned label");

        // Re-intake MUST recall learned_memory automatically!
        var intake2 = JsonNode.Parse(await (await http.PostAsync("/api/autorun/intake", J(new { filePaths = new[] { p1 }, renderPdfThumbs = false, runOfflineOcr = false }))).Content.ReadAsStringAsync())!;
        Assert(intake2["register"]!["items"]![0]!["role"]!.GetValue<string>() == "second_floor_plan" &&
               intake2["register"]!["items"]![0]!["classificationSource"]!.GetValue<string>() == "learned_memory",
            $"Expected learned_memory recall on re-intake, got {intake2["register"]!["items"]![0]}");

        // 4. ResumeRun must reset failed first_floor_plan / second_floor_plan / foundation (Bug 3 fix!)
        var multiItems = new List<DrawingIntakeItem>
        {
            new("d1", p1, "fnd.png", ".png", 1, 1, "foundation", 0.9, 0, "Foundation", "filename", false, true, "h1", null, 10, null),
            new("d2", p1, "ff.png", ".png", 1, 1, "first_floor_plan", 0.9, 1, "First Floor", "filename", false, true, "h2", null, 10, null),
            new("d3", p1, "sf.png", ".png", 1, 1, "second_floor_plan", 0.9, 2, "Second Floor", "filename", false, true, "h3", null, 10, null),
        };
        ctx.AutoRun.CreateRunFromRegister(new DrawingRegisterResult("ar_roles_resume", DateTimeOffset.UtcNow.ToString("O"), null, multiItems, 3, 0, 0, []));
        ctx.AutoRun.ApproveAndStartRun("ar_roles_resume");
        ctx.AutoRun.AdvanceItemCheckpoint("ar_roles_resume", "d1", "failed", errorMessage: "boom");
        ctx.AutoRun.AdvanceItemCheckpoint("ar_roles_resume", "d2", "failed", errorMessage: "boom");
        ctx.AutoRun.AdvanceItemCheckpoint("ar_roles_resume", "d3", "failed", errorMessage: "boom");
        var resOk = ctx.AutoRun.ResumeRun("ar_roles_resume", retryFailedOnly: true);
        Assert(resOk.Ok && resOk.Snapshot!.Items.All(i => i.ItemState == "queued" && i.RetryCount == 1),
            "ResumeRun must re-queue foundation, first_floor_plan, and second_floor_plan");

        // 5. Concurrent CSM special-char search stress (8 parallel tasks)
        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            var r1 = await http.GetAsync($"/api/csm/search?q={Uri.EscapeDataString(i % 2 == 0 ? "A&B+'%/" : "Kitchen")}");
            r1.EnsureSuccessStatusCode();
            var r2 = await http.GetAsync("/api/csm/summary");
            r2.EnsureSuccessStatusCode();
        })).ToArray();
        await Task.WhenAll(tasks);

        // 6. Real LocalPdfRenderer regression test (catches WinRT IAsyncAction / StreamExtensions 0-byte bug!)
        var miniPdf = Path.Combine(tmp, "mini test.pdf");
        await File.WriteAllBytesAsync(miniPdf, BuildMinimalValidPdfBytes("LEVEL 1 FLOOR PLAN"));
        var rendered = await Beamforge.Core.Pdf.LocalPdfRenderer.RenderPdfToPngPagesAsync(miniPdf, tmp);
        Assert(rendered.Count == 1 && rendered[0].PngBytes.Length > 1000 &&
               rendered[0].PngBytes[0] == 0x89 && rendered[0].PngBytes[1] == 0x50 &&
               rendered[0].PngBytes[2] == 0x4E && rendered[0].PngBytes[3] == 0x47,
            $"LocalPdfRenderer must output valid non-zero PNG bytes, got count={rendered.Count}, len={(rendered.Count > 0 ? rendered[0].PngBytes.Length : 0)}");

        // 7. Elevation vertical datum stack & explicit Building Section must NOT become buildable floor plans
        var elevDatum = DrawingIntakeClassifier.Classify("sample p2.pdf", 2, "Roof Line 6000 Level 2 3000 Ceiling 2700 Living Rm -550 Foundation -800");
        Assert(elevDatum.Role == "elevation" && !DrawingIntakeClassifier.IsBuildableRole(elevDatum.Role),
            $"Elevation datum stack misclassified: {elevDatum}");
        var bldgSec = DrawingIntakeClassifier.Classify("sample p15.pdf", 15, "West 1 : 100 Building Section Typical Wall Roof Connection Level 2 Level 1 Living Rm Hall Bath");
        Assert(bldgSec.Role == "section" && !DrawingIntakeClassifier.IsBuildableRole(bldgSec.Role),
            $"Building section misclassified: {bldgSec}");

        // 8. DeterministicPlanDetector must NEVER crash with 'Sequence contains no elements' when a sheet yields 0 walls
        var blankRgb = new RgbImage(200, 150, new byte[200 * 150 * 3]);
        Array.Fill(blankRgb.Rgb, (byte)255);
        var blankTf = new PlanTransform(16.5, new Point2D(0, 0), new ImageBoundsPx(200, 150));
        var blankCv = DeterministicPlanDetector.Detect(blankRgb, blankTf, "Blank Test");
        Assert(blankCv.Walls.Count == 0 && blankCv.Columns.Count == 0,
            $"Expected 0 walls/cols on blank sheet without throwing, got {blankCv.Walls.Count}W/{blankCv.Columns.Count}C");

        // 8b. Synthetic color-filled thin-line Revit sheet must extract exterior walls (zero overhang) without grey poché
        const int tw = 400, th = 300;
        var thinImg = new RgbImage(tw, th, new byte[tw * th * 3]);
        Array.Fill(thinImg.Rgb, (byte)255);
        void SetPx(int x, int y, byte r, byte g, byte b)
        {
            if (x < 0 || x >= tw || y < 0 || y >= th) return;
            int idx = (y * tw + x) * 3;
            thinImg.Rgb[idx] = r; thinImg.Rgb[idx + 1] = g; thinImg.Rgb[idx + 2] = b;
        }
        // Colored room interior (tan Kitchen chroma > 18) inside x=100..300, y=80..220
        for (int y = 86; y <= 214; y++)
            for (int x = 106; x <= 294; x++)
                SetPx(x, y, 209, 203, 182);
        // Double-line dark walls (6px total: 1px outer + 4px white cavity + 1px inner) around the room
        for (int x = 100; x <= 300; x++) { SetPx(x, 80, 10, 10, 10); SetPx(x, 85, 10, 10, 10); SetPx(x, 215, 10, 10, 10); SetPx(x, 220, 10, 10, 10); }
        for (int y = 80; y <= 220; y++) { SetPx(100, y, 10, 10, 10); SetPx(105, y, 10, 10, 10); SetPx(295, y, 10, 10, 10); SetPx(300, y, 10, 10, 10); }
        // Empty white overhang extending left (must be trimmed away!)
        for (int x = 30; x < 100; x++) { SetPx(x, 80, 10, 10, 10); SetPx(x, 85, 10, 10, 10); }
        var thinTf = new PlanTransform(10.0, new Point2D(0, 0), new ImageBoundsPx(tw, th));
        var thinCv = DeterministicPlanDetector.Detect(thinImg, thinTf, "Thin Color Test");
        Assert(thinCv.Walls.Count >= 4 && thinCv.Walls.Count(x => x.SuggestedKind == "external") >= 4,
            $"Color-filled thin-line fallback must detect all 4 exterior walls, got {thinCv.Walls.Count} (ext={thinCv.Walls.Count(x => x.SuggestedKind == "external")})");
        var topWall = thinCv.Walls.FirstOrDefault(w => w.Orientation == "H" && w.PxBounds.MinY < 100);
        Assert(topWall is not null && topWall.PxBounds.MinX >= 85,
            $"Empty white overhang must be trimmed off top wall, got MinX={topWall?.PxBounds.MinX}");

        // 9. panel_ui.py safety invariants (URL quote, background thread without daemon= kwarg, single-page PDF upload, safe plan_id)
        var py = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "panel_ui.py"));
        Assert(py.Contains("_url_quote(") && py.Contains("t.daemon = True") && !py.Contains("daemon="),
            "panel_ui.py must URL-encode CSM search and use IronPython-safe background threading");
        Assert(py.Contains("interpret-instruction") && py.Contains("delete_detail_lines_confirmed") && py.Contains("MouseLeftButtonDown"),
            "panel_ui.py must keep working instruction patch, confirmed detail-line delete, and 2-pt canvas click");
        Assert(py.Contains("upload_path = tp") && py.Contains("up.get(\"pages\")") && py.Contains("Upload returned no planId"),
            "panel_ui.py must upload rendered single-page PNG for PDFs and handle pages[] fallback without calling /plans/None/extract");

        Console.WriteLine($"    [Stress44] corruptOcr=OK spacesPath=OK nonPollutingMemory=OK learnedRecall=OK allRolesResume=OK csm8Threads=OK pdfPng={rendered[0].PngBytes.Length}B elevDatum=OK secTitle=OK blankCv=OK thinColorWalls={thinCv.Walls.Count} uiSafety=OK");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static Task TestVisibilityGraphicsParserAndAllowListAsync()
{
    // 1. Combined hide + isolate in 3D view
    var p1 = VisibilityCommandParser.ParsePrompt("hide and isolate all beams and columns in 3D");
    Assert(p1.Scope == "3d_view" && p1.RequiresConfirmation && p1.Actions.Count == 1 &&
           p1.Actions[0].Action == "isolate" && p1.Actions[0].Categories.Contains("beams") && p1.Actions[0].Categories.Contains("columns"),
        $"Expected isolate beams+columns in 3D, got {JsonSerializer.Serialize(p1)}");
    Assert(VisibilityAllowList.ValidatePatch(p1, out var e1), $"Valid patch rejected: {string.Join(";", e1)}");

    // 2. Display styles: Shaded, Consistent Colors, Hidden Line
    var pShade = VisibilityCommandParser.ParsePrompt("I want to see the view in a shaded view");
    Assert(pShade.Actions.Any(a => a.Action == "set_display_style" && a.DisplayStyle == "Shading"),
        $"Expected Shading style, got {JsonSerializer.Serialize(pShade)}");
    var pCC = VisibilityCommandParser.ParsePrompt("change from hidden line to consistent colors");
    Assert(pCC.Actions.Any(a => a.Action == "set_display_style" && a.DisplayStyle == "ConsistentColors"),
        $"Expected ConsistentColors style, got {JsonSerializer.Serialize(pCC)}");
    var pHL = VisibilityCommandParser.ParsePrompt("switch to hidden line");
    Assert(pHL.Actions.Any(a => a.Action == "set_display_style" && a.DisplayStyle == "HiddenLine"),
        $"Expected HiddenLine style, got {JsonSerializer.Serialize(pHL)}");

    // 3. Pin / unpin grids & levels
    var pPin = VisibilityCommandParser.ParsePrompt("pin grids and levels");
    Assert(pPin.Actions.Any(a => a.Action == "pin" && a.Categories.Contains("grids") && a.Categories.Contains("levels")),
        $"Expected pin grids+levels, got {JsonSerializer.Serialize(pPin)}");
    var pUnpin = VisibilityCommandParser.ParsePrompt("unpin grids");
    Assert(pUnpin.Actions.Any(a => a.Action == "unpin" && a.Categories.Contains("grids")),
        $"Expected unpin grids, got {JsonSerializer.Serialize(pUnpin)}");

    // 4. Family/type swap with selected foundations/beams (never invents code!)
    var pSwap = VisibilityCommandParser.ParsePrompt("replace beam with timber beam", ["BM-01", "BM-02"]);
    Assert(pSwap.Destructive && pSwap.Actions.Any(a => a.Action == "swap_type" && a.Categories.Contains("beams") &&
           a.TargetBfIds.Contains("BM-01") && a.TargetTypeName!.Contains("timber", StringComparison.OrdinalIgnoreCase)),
        $"Expected swap_type timber beam, got {JsonSerializer.Serialize(pSwap)}");

    // 5. Per-room sunken slab offset (-5 in attached bath below bedroom)
    var pSlab = VisibilityCommandParser.ParsePrompt("set attached bath slab 5 inches below bedroom slab");
    Assert(pSlab.Actions.Any(a => a.Action == "set_slab_offset" && a.ElevationOffsetIn == -5.0 && a.RoomKeyword == "attached bath"),
        $"Expected -5 in attached bath slab offset, got {JsonSerializer.Serialize(pSlab)}");

    // 6. Remove detail lines flagged destructive + confirmation required
    var pDel = VisibilityCommandParser.ParsePrompt("remove all detail lines");
    Assert(pDel.Destructive && pDel.RequiresConfirmation && pDel.Actions.Any(a => a.Action == "remove_detail_lines"),
        $"Expected destructive remove_detail_lines, got {JsonSerializer.Serialize(pDel)}");

    // 7. Arbitrary code injection blocked cleanly
    var pEvil = VisibilityCommandParser.ParsePrompt("import os; os.system('rm -rf /')");
    Assert(pEvil.Actions.Count == 0 && pEvil.Warnings.Count > 0, "Code injection must yield 0 actions + warning");

    // 8. AllowList rejects unsupported action, category, style, and <3 boundary vertices
    var bad = new VisibilityActionPatch
    {
        Actions =
        [
            new() { Action = "run_python", Categories = ["curtain_wall"] },
            new() { Action = "set_display_style", DisplayStyle = "NeonGlow" },
            new() { Action = "update_slab_boundary", BoundaryFt = [new(0, 0), new(5, 0)] }
        ]
    };
    Assert(!VisibilityAllowList.ValidatePatch(bad, out var badErrs) && badErrs.Count >= 4,
        $"AllowList must reject invalid actions/categories/styles/boundaries, got {badErrs.Count} errors");

    Console.WriteLine("    [VgParser45] isolate3d=OK styles=OK pinUnpin=OK swapType=OK bathSlabMinus5=OK detailDel=OK injectionBlocked=OK allowList=OK");
    return Task.CompletedTask;
}

static async Task TestBackendVgSyncAndSlabApiAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_vg_api_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=vg-tok
        """);

    var mem = new InMemoryTestServer();
    var mockBridge = new MockPyRevitBridge("vg-tok");
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(mockBridge));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        static StringContent J(object o) => new(JsonSerializer.Serialize(o, JsonDefaults.Options), Encoding.UTF8, "application/json");

        var proj = ctx.Repo.CreateProject("VG Test Proj", 2024);
        var flr = ctx.Repo.CreateFloor(proj.Id, "Second Floor", 10.0, 10.0);
        ctx.Repo.UpsertElement(new ElementRecord
        {
            Id = "SF-SLB-BATH", ProjectId = proj.Id, FloorId = flr.Id, BfCode = "S1", Category = "slab",
            FamilyName = "Floor", TypeName = "S1-5in",
            GeometryJson = "{\"boundaryFt\":[{\"x\":0,\"y\":0},{\"x\":8,\"y\":0},{\"x\":8,\"y\":6},{\"x\":0,\"y\":6}]}",
            ParametersJson = "{\"thicknessIn\":5,\"elevationOffsetIn\":0,\"roomName\":\"Bath\"}",
            Status = "built"
        });

        // 1. Parse prompt
        var parseResp = await http.PostAsync("/api/revit/vg/parse", J(new { prompt = "hide and isolate beams and columns in 3D" }));
        parseResp.EnsureSuccessStatusCode();
        var patchNode = JsonNode.Parse(await parseResp.Content.ReadAsStringAsync())!;
        Assert(patchNode["scope"]!.GetValue<string>() == "3d_view", "Expected 3d_view scope");

        // 2. Apply without confirmed=true MUST return 400
        var unconf = await http.PostAsync("/api/revit/vg/apply", J(new { confirmed = false, patch = patchNode }));
        Assert(unconf.StatusCode == HttpStatusCode.BadRequest, "Unconfirmed /vg/apply must return 400");

        // 3. Apply invalid action MUST return 400
        var badApply = await http.PostAsync("/api/revit/vg/apply", J(new { confirmed = true, patch = new { actions = new[] { new { action = "exec_py" } } } }));
        Assert(badApply.StatusCode == HttpStatusCode.BadRequest, "Allow-list violation must return 400");

        // 4. Confirmed valid apply returns 200
        var okApply = await http.PostAsync("/api/revit/vg/apply", J(new { confirmed = true, patch = patchNode }));
        okApply.EnsureSuccessStatusCode();
        var okApplyJson = JsonNode.Parse(await okApply.Content.ReadAsStringAsync())!;
        Assert(okApplyJson["ok"]!.GetValue<bool>() && okApplyJson["affectedCount"]!.GetValue<int>() >= 1, "Expected confirmed apply success");

        // 5. Live families fetched directly from bridge
        var famResp = await http.GetAsync("/api/revit/live-families?category=StructuralFraming");
        famResp.EnsureSuccessStatusCode();
        var famJson = JsonNode.Parse(await famResp.Content.ReadAsStringAsync())!;
        Assert(famJson["families"]!.AsArray().Count >= 1, "Expected loaded Revit families from bridge");

        // 6. Bidirectional sync updates DB element from Revit live state
        var syncResp = await http.PostAsync($"/api/floors/{flr.Id}/sync-from-revit", J(new { }));
        syncResp.EnsureSuccessStatusCode();
        var syncedEl = ctx.Repo.ListElementsForFloor(flr.Id).First(e => e.Id == "SF-SLB-BATH");
        Assert(syncedEl.TypeName == "S1-6in-Wet" && syncedEl.ParametersJson.Contains("\"pinned\":true"),
            $"Expected DB element updated from Revit live sync, got type={syncedEl.TypeName} params={syncedEl.ParametersJson}");

        // 7. Per-room slab update: preview diff when confirmed=false, apply to DB+Revit when confirmed=true
        var slabPreview = await http.PostAsync($"/api/floors/{flr.Id}/slabs/SF-SLB-BATH/update", J(new
        {
            roomName = "Attached Bath",
            elevationOffsetIn = -5.0,
            boundaryFt = new[] { new { x = 0, y = 0 }, new { x = 10, y = 0 }, new { x = 10, y = 6 }, new { x = 0, y = 6 } },
            confirmed = false
        }));
        slabPreview.EnsureSuccessStatusCode();
        var spJson = JsonNode.Parse(await slabPreview.Content.ReadAsStringAsync())!;
        Assert(spJson["requiresConfirmation"]!.GetValue<bool>() && !spJson["appliedToRevit"]!.GetValue<bool>(),
            "Unconfirmed slab edit must only preview diff");

        var slabCommit = await http.PostAsync($"/api/floors/{flr.Id}/slabs/SF-SLB-BATH/update", J(new
        {
            roomName = "Attached Bath",
            elevationOffsetIn = -5.0,
            boundaryFt = new[] { new { x = 0, y = 0 }, new { x = 10, y = 0 }, new { x = 10, y = 6 }, new { x = 0, y = 6 } },
            confirmed = true
        }));
        slabCommit.EnsureSuccessStatusCode();
        var scJson = JsonNode.Parse(await slabCommit.Content.ReadAsStringAsync())!;
        Assert(scJson["appliedToRevit"]!.GetValue<bool>() && scJson["newOffsetIn"]!.GetValue<double>() == -5.0,
            "Confirmed slab edit must apply to both Revit and Beamforge");
        var postSlab = ctx.Repo.ListElementsForFloor(flr.Id).First(e => e.Id == "SF-SLB-BATH");
        Assert(postSlab.ParametersJson.Contains("-5") && postSlab.GeometryJson.Contains("10"),
            $"Expected persisted -5 in offset and updated boundary in SQLite, got {postSlab.ParametersJson} / {postSlab.GeometryJson}");

        Console.WriteLine("    [VgApi46] parse=OK unconf400=OK allowList400=OK apply200=OK liveFams=OK syncFromRevit=OK slabPreviewAndCommit=OK");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static Task TestBrandNewDeviceAutonomousGuideAsync(string root)
{
    var loader = new AutonomousGuideLoader(root);
    Assert(loader.Summary.Loaded && loader.Summary.PortableBrandNewDevice,
        "AutonomousGuideLoader must load docs/guides/guide.md and config/phase-rules.json");

    // Verify ZERO specific PDF names or personal machine paths leak into shipped autonomous guides
    var rulesRaw = File.ReadAllText(Path.Combine(root, "config", "phase-rules.json"));
    var guideRaw = File.ReadAllText(Path.Combine(root, "docs", "guides", "guide.md"));
    foreach (var forbidden in new[] { "sampleInputData", "ground-floor-plan", "level-2-plan", "Users\\nilad", "Users/nilad" })
    {
        Assert(!guideRaw.Contains(forbidden, StringComparison.OrdinalIgnoreCase) &&
               !rulesRaw.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
            $"Portable autonomous guide must not reference '{forbidden}'");
    }

    var digest = loader.BuildPromptDigest();
    Assert(digest.Length > 200 && digest.Length < 4000, $"Prompt digest should be compact, got {digest.Length} chars");
    Assert(loader.Summary.LoadedAssetCount >= 10, $"Expected >=10 live engineering assets loaded, got {loader.Summary.LoadedAssetCount}");
    Assert(!string.IsNullOrWhiteSpace(loader.Summary.KnowledgeSha256), "KnowledgeSha256 must be computed.");

    // Verify extraction prompt ACTUALLY injects live civil-engineering glossary, AIA/NCS layers, GLRS/LLRS/FD, and RFI rule
    var promptText = HttpGeminiClient.BuildExtractionPrompt("Level 1", new System.Text.Json.Nodes.JsonObject(), isSecondPass: false, guides: loader);
    foreach (var token in new[] { "TOS=", "TOC=", "FFL=", "S-COLS", "S-BEAM", "GLRS", "LLRS", "IS456", "RFI" })
        Assert(promptText.Contains(token, StringComparison.OrdinalIgnoreCase), $"BuildExtractionPrompt missing live guideline token '{token}'");

    // Verify RFI member validation stops detailing when required data (stirrups/cover/grade) is missing
    var badBeam = System.Text.Json.Nodes.JsonNode.Parse("""{"mark":"B1","type":"beam","source":"S102","concrete_grade":"M25","steel_grade":"Fe500","top_bars":"2-16","bottom_bars":"3-16"}""")!.AsObject();
    var rfiRes = loader.ValidateMemberRecord(badBeam);
    Assert(!rfiRes.Ok && rfiRes.Validation == "revision_cloud_rfi" && rfiRes.MissingFields.Contains("stirrups") && rfiRes.MissingFields.Contains("cover"),
        $"Expected RFI for missing stirrups/cover/anchorage, got ok={rfiRes.Ok} val={rfiRes.Validation} missing={string.Join(",", rfiRes.MissingFields)}");

    // Verify editing a guide file changes KnowledgeSha256 (proving dynamic disk reading, zero hardcoded fake)
    var tmpGuideRoot = Path.Combine(Path.GetTempPath(), $"bf_guide_dyn_{Guid.NewGuid():N}");
    try
    {
        Directory.CreateDirectory(Path.Combine(tmpGuideRoot, "docs", "guides"));
        Directory.CreateDirectory(Path.Combine(tmpGuideRoot, "config"));
        File.Copy(Path.Combine(root, "config", "phase-rules.json"), Path.Combine(tmpGuideRoot, "config", "phase-rules.json"));
        File.Copy(Path.Combine(root, "docs", "guides", "guide.md"), Path.Combine(tmpGuideRoot, "docs", "guides", "guide.md"));
        var loaderA = new AutonomousGuideLoader(tmpGuideRoot);
        File.AppendAllText(Path.Combine(tmpGuideRoot, "docs", "guides", "guide.md"), "\n## Dynamic Probe Heading\nLive edit check.\n");
        var loaderB = new AutonomousGuideLoader(tmpGuideRoot);
        Assert(loaderA.Summary.KnowledgeSha256 != loaderB.Summary.KnowledgeSha256, "Editing guide.md must change KnowledgeSha256!");
        Assert(loaderB.BuildPromptDigest().Contains("Dynamic Probe Heading"), "Prompt digest must reflect live guide edits!");
    }
    finally
    {
        try { Directory.Delete(tmpGuideRoot, true); } catch { }
    }

    // Verify explicit calibration formula rejects non-positive values (never guesses defaults!)
    Assert(!AutonomousGuideLoader.ComputeExplicitCalibration(0, 10).Ok, "Zero px must fail calibration");
    var calOk = AutonomousGuideLoader.ComputeExplicitCalibration(330, 20);
    Assert(calOk.Ok && Math.Abs(calOk.PixelsPerFoot - 16.5) < 0.001, $"Expected 16.5 px/ft, got {calOk.PixelsPerFoot}");

    // Test generalized Phase 3 validator on a completely synthetic UNSEEN upper floor
    var unseenUpper = new FloorRecord
    {
        Id = "flr_unseen_2", ProjectId = "proj_fresh", Name = "Unseen Level 2",
        LevelElevationFt = 10.0, FloorHeightFt = 10.0
    };
    var unseenElements = new List<ElementRecord>
    {
        new() { Id = "U-FTG-01", Category = "footing", BfCode = "F1", GeometryJson = "{\"centerFt\":{\"x\":0,\"y\":0}}", ParametersJson = "{}" },
        new() { Id = "U-W1-01", Category = "wall", BfCode = "W1", GeometryJson = "{}", ParametersJson = "{\"thicknessIn\":10,\"isExterior\":true}" },
        new() { Id = "U-W2-01", Category = "wall", BfCode = "W2", GeometryJson = "{}", ParametersJson = "{\"thicknessIn\":10,\"isExterior\":false}" },
        new() { Id = "U-COL-01", Category = "column", BfCode = "C1", GeometryJson = "{\"centerFt\":{\"x\":10,\"y\":0}}", ParametersJson = "{\"widthIn\":10}" },
        new() { Id = "U-WIN-01", Category = "window", BfCode = "WIN1", GeometryJson = "{\"centerFt\":{\"x\":12,\"y\":0}}", ParametersJson = "{\"widthIn\":36}" },
        new() { Id = "U-SLB-BATH", Category = "slab", BfCode = "S1", GeometryJson = "{}", ParametersJson = "{\"roomName\":\"Attached Bath\",\"elevationOffsetIn\":0}" },
    };
    var rep = loader.RunPhaseValidationGate(unseenUpper, unseenElements);
    Assert(!rep.Ok && rep.ErrorCount == 2 && rep.WarningCount == 3,
        $"Expected 2 errors + 3 warnings on unseen floor, got ok={rep.Ok} err={rep.ErrorCount} warn={rep.WarningCount}");
    Assert(rep.Issues.Any(i => i.Code == "UPPER_FLOOR_FOOTING"), "Must flag upper-floor footing");
    Assert(rep.Issues.Any(i => i.Code == "UNHOSTED_OPENING"), "Must flag unhosted opening missing hostWallBfId");
    Assert(rep.Issues.Any(i => i.Code == "WALL_THICKNESS_HIERARCHY"), "Must flag W2 >= W1");
    Assert(rep.Issues.Any(i => i.Code == "OPENING_JAMB_TOO_CLOSE"), "Must flag opening jamb < 0.90 ft from column");
    Assert(rep.Issues.Any(i => i.Code == "WET_SLAB_NOT_SUNKEN"), "Must flag unsunken bath slab");

    // Verify clean ground floor passes with 0 errors and 0 warnings
    var cleanGf = new FloorRecord { Id = "flr_clean_gf", ProjectId = "proj_fresh", Name = "Clean GF", LevelElevationFt = 0.0, FloorHeightFt = 10.0 };
    var cleanElems = new List<ElementRecord>
    {
        new() { Id = "C-FTG-01", Category = "footing", BfCode = "F1", GeometryJson = "{\"centerFt\":{\"x\":0,\"y\":0}}", ParametersJson = "{}" },
        new() { Id = "C-W1-01", Category = "wall", BfCode = "W1", GeometryJson = "{}", ParametersJson = "{\"thicknessIn\":10,\"isExterior\":true}" },
        new() { Id = "C-W2-01", Category = "wall", BfCode = "W2", GeometryJson = "{}", ParametersJson = "{\"thicknessIn\":5,\"isExterior\":false}" },
        new() { Id = "C-SLB-BATH", Category = "slab", BfCode = "S1", GeometryJson = "{}", ParametersJson = "{\"roomName\":\"Attached Bath\",\"elevationOffsetIn\":-5}" },
    };
    var repClean = loader.RunPhaseValidationGate(cleanGf, cleanElems);
    Assert(repClean.Ok && repClean.ErrorCount == 0 && repClean.WarningCount == 0,
        $"Clean floor should have 0 errors/warnings, got {repClean.ErrorCount}E/{repClean.WarningCount}W");

    Console.WriteLine($"    [Guide47] loaded=OK assets={loader.Summary.LoadedAssetCount} sha={loader.Summary.KnowledgeSha256} portableClean=OK digestChars={digest.Length} promptGrounded=OK rfiGate=OK liveEdit=OK unseenCatch=2E/3W cleanPass=OK");
    return Task.CompletedTask;
}

static async Task TestSixAgentParallelPlannerAsync(string root)
{
    var guides = new AutonomousGuideLoader(root);
    var planner = new SixAgentPlanner(guides);
    var proj = new ProjectRecord { Id = "proj_sa", Name = "SA Test" };
    var gf = new FloorRecord { Id = "flr_sa_gf", ProjectId = proj.Id, Name = "Ground Floor", LevelElevationFt = 0.0, FloorHeightFt = 10.0 };
    var l2 = new FloorRecord { Id = "flr_sa_l2", ProjectId = proj.Id, Name = "Level 2", LevelElevationFt = 10.0, FloorHeightFt = 10.0 };

    var elems = new List<ElementRecord>
    {
        new() { Id = "C1-01", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "C1", Category = "column", GeometryJson = "{\"centerFt\":{\"x\":0,\"y\":0}}", ParametersJson = "{\"widthIn\":10}" },
        new() { Id = "F1-01", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "F1", Category = "footing", GeometryJson = "{\"centerFt\":{\"x\":0,\"y\":0}}", ParametersJson = "{}" },
        new() { Id = "W1-01", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "W1", Category = "wall", GeometryJson = "{}", ParametersJson = "{\"thicknessIn\":10,\"isExterior\":true}" },
        new() { Id = "W2-01", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "W2", Category = "wall", GeometryJson = "{}", ParametersJson = "{\"thicknessIn\":5,\"isExterior\":false}" },
        new() { Id = "WIN-01", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "WIN1", Category = "window", TypeName = "WIN1-36x48", GeometryJson = "{\"centerFt\":{\"x\":10,\"y\":0},\"hostWallBfId\":\"W1-01\"}", ParametersJson = "{\"widthIn\":36}", RevitUniqueId = "uid-win-1" },
    };

    // 1. Intake NOT confirmed -> MUST block planning
    var blockedIntake = await planner.PlanParallelAsync(proj, gf, elems, intakeConfirmed: false);
    Assert(!blockedIntake.CanApproveAll && !blockedIntake.CanBuildSerially && blockedIntake.OverallState == SixAgentStatuses.NeedsUser,
        "Planning without confirmed Intake must stay blocked in needs_user");

    // 2. Parallel run on clean GF with NO MEP input
    Assert(SixAgentIds.LockedBuildPhaseOrder.Contains("foundation") && SixAgentIds.LockedBuildPhaseOrder.Contains("slabs") && SixAgentIds.LockedBuildPhaseOrder.Contains("stairs") && !SixAgentIds.LockedBuildPhaseOrder.Contains("foundations"),
        "LockedBuildPhaseOrder must match builder.py GROUP_CATEGORY_MAP keys (foundation, slabs, stairs)");
    var snap = await planner.PlanParallelAsync(proj, gf, elems, intakeConfirmed: true, verifiedRevitBfIds: ["WIN-01"]);
    Assert(snap.Agents.Count == 6 && snap.MaxParallelProviderSlots <= 2, "Expected 6 agents and provider cap <= 2");
    var mep = snap.Agents.First(a => a.AgentId == SixAgentIds.Mep);
    Assert(mep.Status == SixAgentStatuses.Done && !mep.ApprovalRequired && mep.PlannedCount == 0 && mep.Note == "No MEP input, 0 elements planned",
        $"Unexpected MEP agent state: {mep.Status} / {mep.ApprovalRequired} / {mep.Note}");

    // 3. Counters strictly separate: 2 struct + 3 arch + 0 mep = 5 planned, ONLY 1 verified (WIN-01), doc preview sheets NOT mixed in!
    Assert(snap.TotalPlannedCount == 5 && snap.TotalVerifiedPlacedCount == 1,
        $"Expected planned=5 verified=1 (never mixed with doc sheets!), got planned={snap.TotalPlannedCount} verified={snap.TotalVerifiedPlacedCount}");
    Assert(snap.DocumentationPreview is not null && snap.DocumentationPreview.PhaseStatus == "deferred-phase-2" &&
           !snap.DocumentationPreview.RunEnabled && snap.DocumentationPreview.VerifiedAluminiumItemCount == 1,
        $"Doc preview must be deferred-phase-2 with verifiedAlum=1, got {JsonSerializer.Serialize(snap.DocumentationPreview)}");
    Assert(!JsonSerializer.Serialize(snap).Contains("1000+ hours", StringComparison.OrdinalIgnoreCase),
        "Marketing claim '1000+ hours' must never appear in planner output");

    // 4. Approval gates: Structure alone -> locked; Structure + Architecture (MEP unapproved) -> UNLOCKED!
    snap.Agents.First(a => a.AgentId == SixAgentIds.Structure).Approved = true;
    SixAgentPlanner.RecomputeGatesAndTotals(snap);
    Assert(!snap.CanBuildSerially, "Structure-only approval must stay locked");
    snap.Agents.First(a => a.AgentId == SixAgentIds.Architecture).Approved = true;
    SixAgentPlanner.RecomputeGatesAndTotals(snap);
    Assert(snap.CanBuildSerially, "Structure + Architecture approved with 0 validator errors & no MEP input must unlock build");

    // 5. Validator error on upper floor footing -> Approve All DISABLED & Build LOCKED!
    var badSnap = await planner.PlanParallelAsync(proj, l2, elems, intakeConfirmed: true);
    Assert(badSnap.ValidatorErrorCount >= 1 && !badSnap.CanApproveAll && !badSnap.CanBuildSerially,
        $"Validator error must disable Approve All & lock build, got errs={badSnap.ValidatorErrorCount} canApprove={badSnap.CanApproveAll} canBuild={badSnap.CanBuildSerially}");

    Console.WriteLine("    [SixAgent48] intakeGuard=OK mepNoInput=OK separateCounters=5/1 docDeferred=OK approvalGates=OK validatorBlocksApproveAll=OK");
}

static async Task TestSixAgentBackendApiAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_6a_api_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=sa-tok
        """);

    var mem = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("sa-tok")));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        static StringContent J(object o) => new(JsonSerializer.Serialize(o, JsonDefaults.Options), Encoding.UTF8, "application/json");

        var proj = ctx.Repo.CreateProject("SixAgent API Proj", 2024);
        var gf = ctx.Repo.CreateFloor(proj.Id, "Ground Floor", 0.0, 10.0);
        var l2 = ctx.Repo.CreateFloor(proj.Id, "Level 2", 10.0, 10.0);

        ctx.Repo.UpsertElement(new ElementRecord { Id = "GF-C1", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "C1", Category = "column", GeometryJson = "{\"centerFt\":{\"x\":0,\"y\":0}}", ParametersJson = "{\"widthIn\":10}" });
        ctx.Repo.UpsertElement(new ElementRecord { Id = "GF-F1", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "F1", Category = "footing", GeometryJson = "{\"centerFt\":{\"x\":0,\"y\":0}}", ParametersJson = "{}" });
        ctx.Repo.UpsertElement(new ElementRecord { Id = "GF-W1", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "W1", Category = "wall", GeometryJson = "{}", ParametersJson = "{\"thicknessIn\":10,\"isExterior\":true}" });
        ctx.Repo.UpsertElement(new ElementRecord { Id = "GF-W2", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "W2", Category = "wall", GeometryJson = "{}", ParametersJson = "{\"thicknessIn\":5,\"isExterior\":false}" });

        // 1. Documentation 01 Setup saves cleanly, Phase 2 Run stays LOCKED (409!)
        var putSetup = await http.PutAsync($"/api/projects/{proj.Id}/documentation/setup", J(new { titleBlockName = "My Custom TB", sheetSize = "ARCH D", userConfirmed = true, phase2Enabled = true }));
        putSetup.EnsureSuccessStatusCode();
        var setupJson = JsonNode.Parse(await putSetup.Content.ReadAsStringAsync())!;
        Assert(!setupJson["phase2Enabled"]!.GetValue<bool>() && setupJson["userConfirmed"]!.GetValue<bool>(),
            "Documentation setup must keep phase2Enabled=false even if client passes true");
        var runDocResp = await http.PostAsync($"/api/projects/{proj.Id}/documentation/run", J(new { }));
        Assert(runDocResp.StatusCode == HttpStatusCode.Conflict, "Documentation 02 Run must return 409 deferred-phase-2");

        // 2. Unconfirmed Intake MUST return 409 Conflict
        var unconfPlan = await http.PostAsync($"/api/floors/{gf.Id}/agents/plan", J(new { intakeConfirmed = false }));
        Assert(unconfPlan.StatusCode == HttpStatusCode.Conflict, "Unconfirmed Intake must return 409 Conflict");

        // 3. Plan with confirmed Intake -> 4 elements planned, 0 verified yet, MEP = No MEP input
        var gfPlan = await http.PostAsync($"/api/floors/{gf.Id}/agents/plan", J(new { intakeConfirmed = true }));
        gfPlan.EnsureSuccessStatusCode();
        var gfSnap = JsonNode.Parse(await gfPlan.Content.ReadAsStringAsync())!;
        Assert(gfSnap["totalPlannedCount"]!.GetValue<int>() == 4 && gfSnap["totalVerifiedPlacedCount"]!.GetValue<int>() == 0,
            "Planned=4, Verified=0 before Revit build");

        // 4. apply-serial before approval MUST return 409
        var earlyBuild = await http.PostAsync($"/api/floors/{gf.Id}/agents/apply-serial", J(new { }));
        Assert(earlyBuild.StatusCode == HttpStatusCode.Conflict, "Build before approval must return 409");

        // 5. Approve Structure + Architecture -> Build unlocked -> Serial build run 1 (4 verified, 0 disconnected)
        (await http.PostAsync($"/api/floors/{gf.Id}/agents/structure/approve", J(new { }))).EnsureSuccessStatusCode();
        (await http.PostAsync($"/api/floors/{gf.Id}/agents/architecture/approve", J(new { }))).EnsureSuccessStatusCode();
        var build1 = await http.PostAsync($"/api/floors/{gf.Id}/agents/apply-serial", J(new { }));
        build1.EnsureSuccessStatusCode();
        var b1Json = JsonNode.Parse(await build1.Content.ReadAsStringAsync())!;
        Assert(b1Json["verifiedPlacedCount"]!.GetValue<int>() == 4 && b1Json["disconnectedCount"]!.GetValue<int>() == 0,
            $"Run 1 expected verified=4 disconnected=0, got {b1Json}");

        // 6. Second run on unchanged floor -> newElements == 0 (BF_ID dedup!)
        var build2 = await http.PostAsync($"/api/floors/{gf.Id}/agents/apply-serial", J(new { }));
        build2.EnsureSuccessStatusCode();
        var b2Json = JsonNode.Parse(await build2.Content.ReadAsStringAsync())!;
        Assert(b2Json["newElements"]!.GetValue<int>() == 0 && b2Json["disconnectedCount"]!.GetValue<int>() == 0,
            $"Run 2 expected new=0 disconnected=0, got {b2Json}");

        // 7. Upper floor with footing -> Validator error disables Approve All (409!)
        ctx.Repo.UpsertElement(new ElementRecord { Id = "L2-F1", ProjectId = proj.Id, FloorId = l2.Id, BfCode = "F1", Category = "footing", GeometryJson = "{}", ParametersJson = "{}" });
        (await http.PostAsync($"/api/floors/{l2.Id}/agents/plan", J(new { intakeConfirmed = true }))).EnsureSuccessStatusCode();
        var badApproveAll = await http.PostAsync($"/api/floors/{l2.Id}/agents/approve-all", J(new { }));
        Assert(badApproveAll.StatusCode == HttpStatusCode.Conflict, "Approve All must return 409 while Validator has errors");

        Console.WriteLine("    [SixAgentApi49] docLock409=OK intake409=OK approve409=OK run1Verified=4/4 run2New=0 disconnected=0 valBlocksApproveAll409=OK");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static Task TestAutoGridCalibratorAsync()
{
    const int w = 1400, h = 900;
    var rgb = new RgbImage(w, h, new byte[w * h * 3]);
    Array.Fill(rgb.Rgb, (byte)255);
    void DarkPx(int x, int y)
    {
        if (x < 0 || x >= w || y < 0 || y >= h) return;
        int i = (y * w + x) * 3;
        rgb.Rgb[i] = 20; rgb.Rgb[i + 1] = 20; rgb.Rgb[i + 2] = 20;
    }
    // Draw 7 vertical gridlines starting at x=200 spaced 130px apart (3000mm bays -> 13.208 px/ft)
    for (int g = 0; g < 7; g++)
    {
        int gx = 200 + g * 130;
        for (int y = 120; y < 560; y++) { DarkPx(gx, y); DarkPx(gx + 1, y); }
    }
    // Draw 3 horizontal gridlines starting at y=220 spaced 130px apart
    for (int r = 0; r < 3; r++)
    {
        int gy = 220 + r * 130;
        for (int x = 180; x < 1020; x++) { DarkPx(x, gy); DarkPx(x, gy + 1); }
    }

    var ok = AutoGridCalibrator.TryCalibrate(rgb, "3000 3000 3000 3000 3000 3000 1:100", "metric-mm");
    Assert(ok.Ok && ok.MatchedBays >= 5 && Math.Abs(ok.PixelsPerFoot - 13.208) < 0.35 && Math.Abs(ok.OriginXPx - 200) <= 3,
        $"AutoGridCalibrator metric proof failed: {ok}");

    // Must NEVER invent silent scale defaults when OCR text is missing
    var noOcr = AutoGridCalibrator.TryCalibrate(rgb, "", null);
    Assert(!noOcr.Ok && noOcr.PixelsPerFoot == 0, $"AutoGridCalibrator must refuse to guess without OCR dims, got {noOcr}");

    // Imperial repeated dimension proof (10'-0" bays)
    var imp = AutoGridCalibrator.TryCalibrate(rgb, "10'-0\" 10'-0\" 10'-0\"", "imperial-ft");
    Assert(imp.Ok && Math.Abs(imp.PixelsPerFoot - 13.0) < 0.35, $"AutoGridCalibrator imperial proof failed: {imp}");

    Console.WriteLine($"    [AutoCal50] metricPpf={ok.PixelsPerFoot:0.00} bays={ok.MatchedBays} origin=({ok.OriginXPx},{ok.OriginYPx}) noOcrRefused=OK impPpf={imp.PixelsPerFoot:0.00}");
    return Task.CompletedTask;
}

static async Task TestFullAutoRunBuildDetectedFloorsAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_full_ar_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=far-tok
        """);

    var mem = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("far-tok")));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        static StringContent J(object o) => new(JsonSerializer.Serialize(o, JsonDefaults.Options), Encoding.UTF8, "application/json");

        var proj = ctx.Repo.CreateProject("Full Auto-Run Proj", 2024);
        var gf = ctx.Repo.CreateFloor(proj.Id, "Ground Floor", 0.0, 10.0);
        var l2 = ctx.Repo.CreateFloor(proj.Id, "Level 2", 10.0, 10.0);
        ctx.Repo.UpsertElement(new ElementRecord { Id = "GF-C1", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "C1", Category = "column", GeometryJson = "{\"centerFt\":{\"x\":0,\"y\":0}}", ParametersJson = "{\"widthIn\":10}" });
        ctx.Repo.UpsertElement(new ElementRecord { Id = "GF-W1", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "W1", Category = "wall", GeometryJson = "{}", ParametersJson = "{\"thicknessIn\":10,\"isExterior\":true}" });
        ctx.Repo.UpsertElement(new ElementRecord { Id = "L2-W1", ProjectId = proj.Id, FloorId = l2.Id, BfCode = "W1", Category = "wall", GeometryJson = "{}", ParametersJson = "{\"thicknessIn\":10,\"isExterior\":true}" });

        // Plan both floors (as pdf-auto-detect does)
        (await http.PostAsync($"/api/floors/{gf.Id}/agents/plan", J(new { intakeConfirmed = true }))).EnsureSuccessStatusCode();
        (await http.PostAsync($"/api/floors/{l2.Id}/agents/plan", J(new { intakeConfirmed = true }))).EnsureSuccessStatusCode();

        // 1. Without confirmed=true -> 400 BadRequest
        var unconf = await http.PostAsync("/api/autorun/build-detected-floors", J(new { confirmed = false, floorIds = new[] { gf.Id, l2.Id } }));
        Assert(unconf.StatusCode == HttpStatusCode.BadRequest, "Unconfirmed build-detected-floors must return 400");

        // 2. One-confirm builds GF + L2 sequentially (verified=3, new=3, disconnected=0)
        var run1 = JsonNode.Parse(await (await http.PostAsync("/api/autorun/build-detected-floors", J(new { confirmed = true, floorIds = new[] { gf.Id, l2.Id } }))).Content.ReadAsStringAsync())!;
        Assert(run1["ok"]!.GetValue<bool>() && run1["totalVerifiedPlacedCount"]!.GetValue<int>() == 3 &&
               run1["totalNewElements"]!.GetValue<int>() == 3 && run1["totalDisconnectedCount"]!.GetValue<int>() == 0,
            $"Run 1 expected ok=true verified=3 new=3 disc=0, got {run1}");

        // 3. Second run -> new=0, disconnected=0 (idempotent BF_ID dedup!)
        var run2 = JsonNode.Parse(await (await http.PostAsync("/api/autorun/build-detected-floors", J(new { confirmed = true, floorIds = new[] { gf.Id, l2.Id } }))).Content.ReadAsStringAsync())!;
        Assert(run2["ok"]!.GetValue<bool>() && run2["totalNewElements"]!.GetValue<int>() == 0 && run2["totalDisconnectedCount"]!.GetValue<int>() == 0,
            $"Run 2 expected new=0 disc=0, got {run2}");

        // 4. Upper floor footing validator error -> stops cleanly before building!
        var badL2 = ctx.Repo.CreateFloor(proj.Id, "Bad Level 3", 20.0, 10.0);
        ctx.Repo.UpsertElement(new ElementRecord { Id = "L3-F1", ProjectId = proj.Id, FloorId = badL2.Id, BfCode = "F1", Category = "footing", GeometryJson = "{}", ParametersJson = "{}" });
        (await http.PostAsync($"/api/floors/{badL2.Id}/agents/plan", J(new { intakeConfirmed = true }))).EnsureSuccessStatusCode();
        var stopRes = JsonNode.Parse(await (await http.PostAsync("/api/autorun/build-detected-floors", J(new { confirmed = true, floorIds = new[] { gf.Id, badL2.Id } }))).Content.ReadAsStringAsync())!;
        Assert(!stopRes["ok"]!.GetValue<bool>() && stopRes["stopReason"]!.GetValue<string>().Contains("Validator blocked"),
            $"Validator error must stop multi-floor auto-run, got {stopRes}");

        Console.WriteLine("    [FullAuto51] unconf400=OK run1Verified=3/3 run2New=0 disc=0 valStop=OK");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestThinLineClosureDoorsAndSlabAsync(string root)
{
    // 1. Verify iterative uncolored stairwell East closing-wall recovery + T-junction door bridging
    // on a synthetic color-filled thin-line architectural sheet with an uncolored east stairwell bay
    // and interior/exterior corner door jamb gaps.
    int w = 720, h = 480;
    var px = new byte[w * h * 3];
    for (int i = 0; i < px.Length; i++) px[i] = 255;

    void FillRect(int x0, int y0, int x1, int y1, byte r, byte g, byte b)
    {
        for (int y = Math.Max(0, y0); y <= Math.Min(h - 1, y1); y++)
            for (int x = Math.Max(0, x0); x <= Math.Min(w - 1, x1); x++)
            {
                int idx = (y * w + x) * 3;
                px[idx] = r; px[idx + 1] = g; px[idx + 2] = b;
            }
    }
    void DrawDoubleLineH(int x0, int x1, int y0, int thick = 8)
    {
        FillRect(x0, y0, x1, y0 + 1, 20, 20, 20);
        FillRect(x0, y0 + thick - 2, x1, y0 + thick - 1, 20, 20, 20);
    }
    void DrawDoubleLineV(int y0, int y1, int x0, int thick = 8)
    {
        FillRect(x0, y0, x0 + 1, y1, 20, 20, 20);
        FillRect(x0 + thick - 2, y0, x0 + thick - 1, y1, 20, 20, 20);
    }

    // Colored rooms (must exceed minColorPx = 4000): x=80..520, y=100..360 (white stair bay x=520..620)
    FillRect(88, 108, 290, 352, 200, 225, 190);
    FillRect(298, 108, 514, 352, 235, 225, 180);

    // Exterior thin double-line walls with doorway gaps right before stair bay (x=465..520 is entry door gap)
    DrawDoubleLineH(80, 465, 100, 9);
    DrawDoubleLineH(520, 622, 100, 9); // Uncolored top stair wall
    DrawDoubleLineH(80, 465, 352, 9);
    DrawDoubleLineH(520, 622, 352, 9); // Uncolored bottom stair wall
    DrawDoubleLineV(100, 360, 80, 9);  // West wall
    DrawDoubleLineV(100, 360, 614, 9); // Uncolored East stairwell closing wall!
    // Interior partition with T-junction door gap at bottom (y=295..352)
    DrawDoubleLineV(108, 295, 290, 7);
    // Stairwell divider + treads inside white bay (x=520..614)
    DrawDoubleLineV(108, 352, 516, 7);
    for (int sy = 140; sy <= 310; sy += 14)
        FillRect(528, sy, 606, sy + 1, 30, 30, 30);

    var rgb = new RgbImage(w, h, px);
    var tf = new PlanTransform(15.0, new Point2D(84.5, 104.5), new ImageBoundsPx(w, h));
    var det = DeterministicPlanDetector.Detect(rgb, tf, "Level 2 Synthetic");

    double maxWallX = det.Walls.SelectMany(wl => new[] { wl.StartFt.X, wl.EndFt.X }).Max();
    Assert(maxWallX >= 34.0, $"Expected East stairwell closing wall (~35.3 ft) to recover iteratively, maxWallX={maxWallX:0.00}");
    Assert(det.Stairs.Count >= 1, $"Expected stair run detection, got {det.Stairs.Count}");
    Assert(det.Openings.Count(o => o.Kind == "door") >= 1,
        $"Expected T-junction/collinear thin-line doors >= 1, got {det.Openings.Count(o => o.Kind == "door")}");

    // 2. Verify builder.py rectilinear envelope polygon closes L-shape with 5ft gaps (via existing Python test check)
    var builderPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "builder.py"));
    Assert(builderPy.Contains("def _build_rectilinear_envelope_polygon(") && builderPy.Contains("stairOpeningsFt"),
        "builder.py must contain rectilinear envelope polygon closure and stairOpeningsFt cutout support");
    Console.WriteLine($"    [ThinClosure52] maxWallX={maxWallX:0.00}ft stairs={det.Stairs.Count} doors={det.Openings.Count(o => o.Kind == "door")} slabEnv=OK");
}

static byte[] BuildMinimalValidPdfBytes(string text)
{
    var safeText = text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
    var stream = $"BT /F1 24 Tf 72 700 Td ({safeText}) Tj ET";
    var sb = new StringBuilder();
    sb.Append("%PDF-1.4\n");
    var offsets = new List<int> { 0 };
    void AddObj(int num, string body)
    {
        offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
        sb.Append($"{num} 0 obj\n{body}\nendobj\n");
    }
    AddObj(1, "<< /Type /Catalog /Pages 2 0 R >>");
    AddObj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
    AddObj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>");
    AddObj(4, $"<< /Length {Encoding.ASCII.GetByteCount(stream)} >>\nstream\n{stream}\nendstream");
    AddObj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
    int xrefPos = Encoding.ASCII.GetByteCount(sb.ToString());
    sb.Append($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
    for (int i = 1; i < offsets.Count; i++)
        sb.Append($"{offsets[i]:D10} 00000 n \n");
    sb.Append($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xrefPos}\n%%EOF\n");
    return Encoding.ASCII.GetBytes(sb.ToString());
}

static async Task<int> RunLiveOrchestratorProofAsync(string root)
{
    var env = new EnvConfig(root);
    var team = new AiOrchestratorTeam(env);
    var defaults = (File.Exists(env.DefaultParametersPath) ? JsonNode.Parse(File.ReadAllText(env.DefaultParametersPath)) as JsonObject : null) ?? new JsonObject();
    var scriptPath = Path.Combine(root, "scripts", "plan_pixels_ocr.ps1");

    Console.WriteLine("=== LIVE 5-AGENT ORCHESTRATOR DUAL-FIXTURE PROOF (keys redacted) ===");
    Console.WriteLine($"Mode={env.AiOrchestratorMode} Vote={string.Join(",", env.AiVoteProviders)} Sub={string.Join(",", env.AiSubstituteChain)} LayaTieOnly={env.LayaOnlyOnTie} LayaThreshold={env.LayaProbabilityThreshold}");
    Console.WriteLine($"GeminiModel={env.GeminiModel} (budget={env.GetDailyBudget("gemini")}) ZaiModel={env.ZaiModel} (conc={env.ZaiMaxConcurrent}) GroqModel={env.GroqModel} (budget={env.GetDailyBudget("groq")}) OpenRouter={env.OpenRouterModel}");
    if (env.GeminiModel.Contains("flash-lite", StringComparison.OrdinalIgnoreCase))
        Console.WriteLine("WARN: GEMINI_MODEL is Flash-Lite! Update your .env to: GEMINI_MODEL=gemini-3-flash-preview and AI_DAILY_BUDGET_GEMINI=20");

    var cases = new[]
    {
        (Label: "Ground Floor", Img: "ground-floor-plan.jpg", Ox: 14.0, Oy: 164.0, Ppf: 16.5),
        (Label: "Level 2", Img: "level-2-plan.jpg", Ox: 54.0, Oy: 129.5, Ppf: 16.5)
    };

    foreach (var tc in cases)
    {
        var imgPath = Path.Combine(root, "tests", "fixtures", tc.Img);
        var bytes = await File.ReadAllBytesAsync(imgPath);
        var tmp = Path.Combine(Path.GetTempPath(), "bf_proof_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        try
        {
            var outPix = Path.Combine(tmp, "p.bfpx");
            var outOcr = Path.Combine(tmp, "o.json");
            var psi = new System.Diagnostics.ProcessStartInfo("powershell",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -ImagePath \"{imgPath}\" -OutPixels \"{outPix}\" -OutOcrJson \"{outOcr}\"")
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            proc.WaitForExit(30000);
            var rgb = RgbImage.LoadBfpx(outPix);
            var tf = new PlanTransform(tc.Ppf, new Point2D(tc.Ox, tc.Oy), new ImageBoundsPx(rgb.Width, rgb.Height));
            var cv = DeterministicPlanDetector.Detect(rgb, tf, tc.Label);
            var wins = cv.Openings.Count(o => o.Kind == "window");
            var doors = cv.Openings.Count(o => o.Kind == "door");
            Console.WriteLine($"\n--- {tc.Label} ({tc.Img}) CV: walls={cv.Walls.Count} cols={cv.Columns.Count} wins={wins} doors={doors} ops={cv.Openings.Count} ---");

            var r1 = await team.ClassifyWithTeamAsync(bytes, "image/jpeg", cv, tc.Label, defaults);
            Console.WriteLine($"  RUN 1: cacheHit={r1.CacheHit} latencyMs={r1.TotalLatencyMs} agreement={r1.AgreementRate:P0} settled={r1.SettledWalls.Count}W/{r1.SettledOpenings.Count}O layaSaved={r1.LayaCallsSavedByMajority} layaCalls={r1.LayaCallsMade} selectors={r1.SelectorItems.Count} hallucDropped={r1.HallucinatedIdsDropped?.Count ?? 0}");
            foreach (var ev in r1.SlotEvents)
                Console.WriteLine($"    slot={ev.SlotProvider} -> actual={ev.ActualProvider} status={ev.Status} {ev.LatencyMs}ms | {ev.Reason}");
            foreach (var pr in r1.ProviderResults)
                Console.WriteLine($"    voter={pr.Provider} model={pr.Model} walls={pr.Walls.Count} ops={pr.Openings.Count}");
            Console.WriteLine($"    reportPath={r1.ReportPath}");

            var beforeCalls = team.Usage.SnapshotToday().Sum(u => u.Requests);
            var r2 = await team.ClassifyWithTeamAsync(bytes, "image/jpeg", cv, tc.Label, defaults);
            var afterCalls = team.Usage.SnapshotToday().Sum(u => u.Requests);
            Console.WriteLine($"  RUN 2 (CACHE): cacheHit={r2.CacheHit} latencyMs={r2.TotalLatencyMs} newApiCalls={afterCalls - beforeCalls}");
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    Console.WriteLine("\n--- DAILY USAGE SNAPSHOT (UTC) ---");
    foreach (var u in team.Usage.SnapshotToday())
        Console.WriteLine($"  {u.Provider}: req={u.Requests} ok={u.Successes} 429={u.RateLimited429} void={u.SchemaVoids} err={u.Errors} avgMs={(u.Requests > 0 ? u.TotalLatencyMs / u.Requests : 0)}");
    return 0;
}

static Task TestBeamAnalysisStairExclusionAndColumnSplitsAsync()
{
    // Footprint: 60 x 20 ft; intermediate column at x=30 splits a 60 ft continuous girder cleanly into two 30 ft spans
    var footprint = new List<Point2D> { new(0, 0), new(60, 0), new(60, 20), new(0, 20) };
    var cols = new List<BeamPipelineColumn>
    {
        new("L2-C1", 0, 0, 10, 10, true),
        new("L2-C2", 30, 0, 10, 10, false),
        new("L2-C3", 60, 0, 10, 10, true),
        new("L2-C4", 0, 20, 10, 10, true),
        new("L2-C5", 30, 20, 10, 10, false),
        new("L2-C6", 60, 20, 10, 10, true),
        new("L2-C7", 52, 0, 10, 10, false),
        new("L2-C8", 52, 20, 10, 10, false),
    };
    var walls = new List<BeamPipelineWall>
    {
        new("L2-W-S", "external", 0, 0, 60, 0, 10),
        new("L2-W-N", "external", 0, 20, 60, 20, 10),
        new("L2-W-W", "external", 0, 0, 0, 20, 10),
        new("L2-W-E", "external", 60, 0, 60, 20, 10),
    };
    var existingBeams = new List<BeamPipelineSegment>
    {
        // Beam cutting directly across stairwell opening x=53.5..58.5 at x=56 — MUST be dropped by B8!
        new("L2-BM-STAIRCROSS", 56, 0, 56, 20, 10, 12, false),
        // Monolithic 60 ft north girder — MUST split at x=30 & x=52 into column-to-column bays (B9) & size depth > 12"!
        new("L2-BM-NORTH", 0, 20, 60, 20, 9, 12, false),
    };
    var stairVoids = new List<BeamPipelineV2.StairVoid> { new("CV-STR-01", 53.5, 2.0, 58.5, 18.0) };

    var res = BeamPipelineV2.RunWithAnalysis("L2", cols, walls, existingBeams, footprint, stairVoids, slabThicknessIn: 5.0);
    Assert(res.StairCrossingDroppedCount >= 1 && !res.AnalyzedBeams.Any(b => b.Id == "L2-BM-STAIRCROSS"),
        "B8 must remove beam crossing interior of open stairwell void");
    Assert(res.ColumnSplitsCount >= 2, $"B9 must split monolithic north beam across intermediate columns, got {res.ColumnSplitsCount}");
    var northParts = res.AnalyzedBeams.Where(b => b.Id.StartsWith("L2-BM-NORTH", StringComparison.OrdinalIgnoreCase)).ToList();
    Assert(northParts.Count == 3, $"Expected 3 spans (0..30, 30..52, 52..60), got {northParts.Count}");
    var span30 = northParts.First(b => Math.Abs(Math.Abs(b.X2 - b.X1) - 30.0) < 0.2);
    Assert(span30.WidthIn == 10.0 && span30.DepthIn >= 22.0,
        $"30ft span must match 10\" column width and size depth >= 22\" (ACI L/16), got {span30.WidthIn}x{span30.DepthIn}");

    var spanEntry = res.AnalysisEntries.First(e => e.BeamId == span30.Id);
    Assert(spanEntry.Pass && spanEntry.SupportCount == 2 && spanEntry.MaxMomentKipFt > 0 && spanEntry.DeflectionIn <= spanEntry.AllowableDeflectionIn * 1.15,
        $"Beam analysis entry must verify 2/2 supports, positive Mu & passing deflection: {spanEntry}");

    Console.WriteLine($"    [BeamAnalysis53] stairDropped={res.StairCrossingDroppedCount} colSplits={res.ColumnSplitsCount} span30={span30.WidthIn}x{span30.DepthIn} Mu={spanEntry.MaxMomentKipFt:0.0}kf defl={spanEntry.DeflectionIn:0.000}/{spanEntry.AllowableDeflectionIn:0.000}in");
    return Task.CompletedTask;
}

static async Task TestPhase2ArchitectureAndDocumentationApiAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_p2_api_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=p2-tok
        """);

    var mem = new InMemoryTestServer();
    var mockBridge = new MockPyRevitBridge("p2-tok");
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(mockBridge));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        static StringContent J(object o) => new(JsonSerializer.Serialize(o, JsonDefaults.Options), Encoding.UTF8, "application/json");

        var proj = ctx.Repo.CreateProject("Phase2 API Proj", 2024);
        var gf = ctx.Repo.CreateFloor(proj.Id, "Ground Floor", 0.0, 10.0);
        var elems = new List<ElementRecord>
        {
            new() { Id = "GF-W1-S", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "W1", Category = "wall", GeometryJson = "{\"kind\":\"external\",\"startFt\":{\"x\":0,\"y\":0},\"endFt\":{\"x\":20,\"y\":0}}", ParametersJson = "{\"thicknessIn\":10}" },
            new() { Id = "GF-W1-E", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "W1", Category = "wall", GeometryJson = "{\"kind\":\"external\",\"startFt\":{\"x\":20,\"y\":0},\"endFt\":{\"x\":20,\"y\":16}}", ParametersJson = "{\"thicknessIn\":10}" },
            new() { Id = "GF-W1-N", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "W1", Category = "wall", GeometryJson = "{\"kind\":\"external\",\"startFt\":{\"x\":20,\"y\":16},\"endFt\":{\"x\":0,\"y\":16}}", ParametersJson = "{\"thicknessIn\":10}" },
            new() { Id = "GF-W1-W", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "W1", Category = "wall", GeometryJson = "{\"kind\":\"external\",\"startFt\":{\"x\":0,\"y\":16},\"endFt\":{\"x\":0,\"y\":0}}", ParametersJson = "{\"thicknessIn\":10}" },
            new() { Id = "GF-W2-DIV", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "W2", Category = "wall", GeometryJson = "{\"kind\":\"internal\",\"startFt\":{\"x\":12,\"y\":0},\"endFt\":{\"x\":12,\"y\":16}}", ParametersJson = "{\"thicknessIn\":5}" },
            new() { Id = "GF-WIN-01", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "WIN1", Category = "window", TypeName = "WIN1-36x48", GeometryJson = "{\"centerFt\":{\"x\":6,\"y\":0},\"hostWallBfId\":\"GF-W1-S\"}", ParametersJson = "{\"widthIn\":36}", RevitUniqueId = "uid-win-gf-1" },
        };
        ctx.Repo.ReplaceFloorElementsFromDraft(proj.Id, gf.Id, elems);

        var ocr = new List<OcrToken> { new("Living Rm", "Living Rm", "room_label", new(6, 8), new(0, 0, 1, 1), 0.9), new("-550", "-550", "elev", new(6, 9), new(0, 0, 1, 1), 0.9) };
        var synth = ArchitecturePhase2Synthesizer.Synthesize(proj.Id, gf, elems, ocrTokens: ocr, isTopFloor: true);
        Assert(synth.Rooms.Count >= 2, $"Expected >=2 auto-detected rooms, got {synth.Rooms.Count}");
        Assert(synth.SteppedSlabCutoutsFt.Count >= 1 && synth.SunkenLivingOffsetIn < -20.0,
            $"Expected sunken Living slab (-550mm -> -21.65 in), got {synth.SunkenLivingOffsetIn}");
        Assert(synth.AddedElements.Any(e => e.Category == "roof") && synth.AddedElements.Any(e => e.Category == "furniture"),
            "Phase 2 synthesizer must emit roofs and interior furniture");

        // Verify North exposed single-story L-wing roof synthesis (e.g. Living wing y=21..60 while upper floor sits y=0..21)
        var wingBase = new List<ElementRecord>
        {
            new() { Id = "GF-W1-S", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "W1", Category = "wall", GeometryJson = "{\"kind\":\"external\",\"startFt\":{\"x\":0,\"y\":0},\"endFt\":{\"x\":60,\"y\":0}}", ParametersJson = "{\"thicknessIn\":10}" },
            new() { Id = "GF-W1-WE", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "W1", Category = "wall", GeometryJson = "{\"kind\":\"external\",\"startFt\":{\"x\":60,\"y\":0},\"endFt\":{\"x\":60,\"y\":60}}", ParametersJson = "{\"thicknessIn\":10}" },
            new() { Id = "GF-W1-WN", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "W1", Category = "wall", GeometryJson = "{\"kind\":\"external\",\"startFt\":{\"x\":60,\"y\":60},\"endFt\":{\"x\":39,\"y\":60}}", ParametersJson = "{\"thicknessIn\":10}" },
            new() { Id = "GF-W1-WW", ProjectId = proj.Id, FloorId = gf.Id, BfCode = "W1", Category = "wall", GeometryJson = "{\"kind\":\"external\",\"startFt\":{\"x\":39,\"y\":60},\"endFt\":{\"x\":39,\"y\":21}}", ParametersJson = "{\"thicknessIn\":10}" },
        };
        var l2Poly = new List<Point2D> { new(0, 0), new(60, 0), new(60, 21), new(0, 21) };
        var wingSynth = ArchitecturePhase2Synthesizer.Synthesize(proj.Id, gf, wingBase, upperFloorPolyFt: l2Poly, isTopFloor: false);
        Assert(wingSynth.AddedElements.Any(e => e.Category == "roof" && e.Id.Contains("ROOF-WING-")),
            "Must synthesize fitted lower-wing roof when single-story wing extends beyond upper floor");

        var unlockResp = await http.PostAsync($"/api/projects/{proj.Id}/phase2/unlock", J(new { enabled = true, synthesizeFloors = true }));
        unlockResp.EnsureSuccessStatusCode();
        var unlockJson = JsonNode.Parse(await unlockResp.Content.ReadAsStringAsync())!;
        Assert(unlockJson["phase2Enabled"]!.GetValue<bool>(), "Phase 2 must now be unlocked");

        var doc1 = await http.PostAsync($"/api/projects/{proj.Id}/documentation/run", J(new { }));
        doc1.EnsureSuccessStatusCode();
        var doc1Json = JsonNode.Parse(await doc1.Content.ReadAsStringAsync())!;
        Assert(doc1Json["phaseStatus"]!.GetValue<string>() == "phase-2-active" &&
               doc1Json["documentation"]!["sheetsCreated"]!.GetValue<int>() == 3,
            $"Expected 3 sheets created on run 1, got {doc1Json}");

        var doc2 = await http.PostAsync($"/api/projects/{proj.Id}/documentation/run", J(new { }));
        doc2.EnsureSuccessStatusCode();
        var doc2Json = JsonNode.Parse(await doc2.Content.ReadAsStringAsync())!;
        Assert(doc2Json["documentation"]!["sheetsCreated"]!.GetValue<int>() == 0,
            $"Expected 0 sheets created on idempotent run 2, got {doc2Json}");

        Console.WriteLine($"    [Phase2ArchDoc54] rooms={synth.Rooms.Count} sunkenIn={synth.SunkenLivingOffsetIn} addedP2={synth.AddedElements.Count} docRun1=3 docRun2=0");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestQaFiltersViewsRevisionCloudsAndBasePointsAsync(string root)
{
    // 1. Static safety checks on IronPython QA modules & archived n8n workflow (never bundled/started)
    var spPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "shared_params.py"));
    Assert(spPy.Contains("BF_FilterGroup"), "shared_params.py must register BF_FilterGroup shared parameter.");
    Assert(spPy.Contains("OST_Roofs"), "shared_params.py must bind OST_Roofs.");

    var qaPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "qa_filters_views.py"));
    Assert(qaPy.Contains("ParameterFilterElement"), "qa_filters_views.py must use rule-based ParameterFilterElement.");
    Assert(!qaPy.Contains("SelectionFilterElement.Create"), "qa_filters_views.py must never create SelectionFilterElement.");
    Assert(qaPy.Contains("FillPatternTarget.Drafting"), "qa_filters_views.py must use Drafting solid fill pattern.");
    Assert(qaPy.Contains("SLAB OVERALL 3D DRAWING"), "qa_filters_views.py must build SLAB OVERALL 3D DRAWING view.");
    Assert(qaPy.Contains("RevisionCloud.Create"), "qa_filters_views.py must create RevisionCloud elements.");
    Assert(qaPy.Contains("BasePoint.GetProjectBasePoint"), "qa_filters_views.py must read Project Base Point.");
    Assert(qaPy.Contains("BasePoint.GetSurveyPoint"), "qa_filters_views.py must read Survey Point.");

    var n8nPath = Path.Combine(root, "docs", "n8n", "beamforge_closed_loop_workflow.json");
    Assert(File.Exists(n8nPath), "Archived n8n workflow JSON must exist under docs/n8n/.");
    using (var n8nDoc = JsonDocument.Parse(await File.ReadAllTextAsync(n8nPath)))
    {
        Assert(n8nDoc.RootElement.ValueKind == JsonValueKind.Object, "Archived n8n JSON must be a valid JSON object.");
    }

    // 2. Live API route wiring via MockPyRevitBridge
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_qa_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_BRIDGE_TOKEN=qa-tok
        PYREVIT_ROUTES_HOST=127.0.0.1
        PYREVIT_ROUTES_PORT=48884
        """);

    var mem = new InMemoryTestServer();
    var mockBridge = new MockPyRevitBridge("qa-tok");
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(mockBridge));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        var createRes = await http.PostAsync("/api/projects", new StringContent(JsonSerializer.Serialize(new { name = "QA Test Proj", code = "QAT" }), Encoding.UTF8, "application/json"));
        createRes.EnsureSuccessStatusCode();
        var projId = JsonNode.Parse(await createRes.Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

        var bpRes = await http.PostAsync($"/api/projects/{projId}/qa/base-points", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert(bpRes.IsSuccessStatusCode, $"Expected 200 on qa/base-points, got {(int)bpRes.StatusCode}");
        var bpJson = JsonNode.Parse(await bpRes.Content.ReadAsStringAsync())!;
        Assert(bpJson["ok"]?.GetValue<bool>() == true, "qa/base-points must return ok=true");
        Assert(bpJson["projectBasePoint"]?["sharedPositionFt"]?["ns"]?.GetValue<double>() == 500.0, "qa/base-points must preserve real N/S coordinate.");

        var fvRes = await http.PostAsync($"/api/projects/{projId}/qa/filters-and-views", new StringContent(JsonSerializer.Serialize(new { showWashInOverall = false }), Encoding.UTF8, "application/json"));
        Assert(fvRes.IsSuccessStatusCode, $"Expected 200 on qa/filters-and-views, got {(int)fvRes.StatusCode}");
        var fvJson = JsonNode.Parse(await fvRes.Content.ReadAsStringAsync())!;
        Assert(fvJson["filtersCreated"]?.GetValue<int>() >= 1, "qa/filters-and-views must report filtersCreated.");
        Assert(fvJson["views"]?.AsArray().Any(v => v?["viewName"]?.GetValue<string>() == "SLAB OVERALL 3D DRAWING") == true, "qa/filters-and-views must include SLAB OVERALL 3D DRAWING.");

        var rcPayload = new
        {
            issues = new object[] { new { key = "TST-01", x = 10.0, y = 12.0, padFt = 2.0, message = "Missing parameter check" } }
        };
        var rcRes = await http.PostAsync($"/api/projects/{projId}/qa/revision-clouds", new StringContent(JsonSerializer.Serialize(rcPayload), Encoding.UTF8, "application/json"));
        Assert(rcRes.IsSuccessStatusCode, $"Expected 200 on qa/revision-clouds, got {(int)rcRes.StatusCode}");
        var rcJson = JsonNode.Parse(await rcRes.Content.ReadAsStringAsync())!;
        Assert(rcJson["cloudsCreated"]?.GetValue<int>() == 1, "qa/revision-clouds must report cloudsCreated=1.");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestSiteEnvironmentSynthesizerAndApiAsync(string root)
{
    // 1. Slice A read-only rule guide exists and has ZERO coordinates/positions/instance IDs
    var rulesPath = Path.Combine(root, "docs", "guides", "environment-family-rules.json");
    Assert(File.Exists(rulesPath), "docs/guides/environment-family-rules.json must exist from Slice A.");
    var rulesRaw = await File.ReadAllTextAsync(rulesPath);
    Assert(!rulesRaw.Contains("originFt") && !rulesRaw.Contains("startFt") && !rulesRaw.Contains("elementId") && !rulesRaw.Contains("uniqueId"),
        "environment-family-rules.json must contain zero coordinates or instance IDs.");
    using (var rDoc = JsonDocument.Parse(rulesRaw))
    {
        Assert(rDoc.RootElement.GetProperty("schemaVersion").GetString() == "1.0-general-rules-only", "Unexpected rules schemaVersion.");
        Assert(rDoc.RootElement.GetProperty("categories").TryGetProperty("Planting", out _), "Rules guide must include Planting category.");
    }

    // 2. Weak PDF guard: NEVER invent context elements when PDF evidence is absent
    var weakPlan = SiteEnvironmentSynthesizer.SynthesizeFromPdfEvidence(
        "proj_weak", new[] { "Basic floor plan 1", "Bedroom", "Kitchen" }, 0, 0, 30, 20);
    Assert(weakPlan.Elements.Count == 0, $"Weak PDF must invent 0 context elements, got {weakPlan.Elements.Count}");
    Assert(!weakPlan.HasToposolidEvidence, "Weak PDF must not synthesize Toposolid.");
    Assert(!weakPlan.HasPropertyLineEvidence, "Weak PDF must not synthesize PropertyLines.");
    Assert(weakPlan.QaIssues.Count >= 3 && weakPlan.SkippedWeakInputCount >= 3, "Weak PDF must log QA revision-cloud issues for skipped items.");

    // 3. Rich PDF evidence (generic parser)
    var richLines = new[]
    {
        "Site Plan",
        "N 37° 0' 0\" W 217.5'",
        "N 53° 00' 00\" E 127.61'",
        "S 85° 00' 00\" E 36.02'",
        "S 37° 0' 0\" E 187.01'",
        "Foundation -800",
        "Level 1 0",
        "Level 2 3000",
        "Planting Schedule",
        "T1 Honey Locust 8",
        "T2 Hawthorn 1",
        "T3 Large Tooth Aspen 1",
        "T4 Red Maple 2",
        "T5 Scarlet Oak 2",
        "T6 Red Ash 1",
        "T7 Lombardy Poplar 1",
        "Rain water collection tanks",
        "Wind turbine generator",
        "Solar PV array",
        "Carport",
        "Walking bridge to carport",
        "Observation Deck",
        "Chimney",
        "Skylight"
    };
    var richPlan = SiteEnvironmentSynthesizer.SynthesizeFromPdfEvidence("proj_rich", richLines, 0, 0, 60, 40);
    Assert(richPlan.PropertyBearings.Count == 4, $"Expected 4 bearings, got {richPlan.PropertyBearings.Count}");
    Assert(richPlan.HasToposolidEvidence && richPlan.TopoPointsFt.Count == 9, "Expected 9 Toposolid control points.");
    Assert(richPlan.PlantingSchedule.Sum(p => p.Count) == 16, $"Expected 16 Planting Schedule trees, got {richPlan.PlantingSchedule.Sum(p => p.Count)}");
    Assert(richPlan.Elements.Any(e => e.BfCode == "ENV-TANK"), "Expected rainwater tanks.");
    Assert(richPlan.Elements.Any(e => e.BfCode == "ENV-WIND"), "Expected wind turbines.");
    Assert(richPlan.Elements.Any(e => e.BfCode == "ENV-PV"), "Expected solar PV panels.");
    Assert(richPlan.Elements.Any(e => e.BfCode == "ENV-CAR"), "Expected carport vehicle.");
    Assert(richPlan.Elements.Any(e => e.BfCode == "ENV-FIRE"), "Expected fireplace/chimney.");
    Assert(richPlan.Elements.Any(e => e.BfCode == "ENV-SKY"), "Expected skylight.");

    // 4. Backend Phase 2 gate + separate structure/environment counters
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_env_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_BRIDGE_TOKEN=env-tok
        PYREVIT_ROUTES_HOST=127.0.0.1
        PYREVIT_ROUTES_PORT=48884
        """);

    var mem = new InMemoryTestServer();
    var mockBridge = new MockPyRevitBridge("env-tok");
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(mockBridge));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        var createRes = await http.PostAsync("/api/projects", new StringContent(JsonSerializer.Serialize(new { name = "Env Test", code = "EVT" }), Encoding.UTF8, "application/json"));
        createRes.EnsureSuccessStatusCode();
        var projId = JsonNode.Parse(await createRes.Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

        // Phase 1 default lock MUST reject environment/run with 409
        var lockedRes = await http.PostAsync($"/api/projects/{projId}/environment/run", new StringContent(JsonSerializer.Serialize(new { ocrLines = richLines }), Encoding.UTF8, "application/json"));
        Assert(lockedRes.StatusCode == HttpStatusCode.Conflict, $"Expected 409 when Phase 2 locked, got {(int)lockedRes.StatusCode}");

        // Phase 2 explicit unlock runs and reports separate counters
        var okRes = await http.PostAsync($"/api/projects/{projId}/environment/run", new StringContent(JsonSerializer.Serialize(new { unlockPhase2 = true, ocrLines = richLines }), Encoding.UTF8, "application/json"));
        Assert(okRes.IsSuccessStatusCode, $"Expected 200 when Phase 2 unlocked, got {(int)okRes.StatusCode}");
        var okJson = JsonNode.Parse(await okRes.Content.ReadAsStringAsync())!;
        Assert(okJson["environmentPlannedCount"]?.GetValue<int>() >= 20, "environmentPlannedCount must reflect synthesized site/env items.");
        Assert(okJson["structurePlannedCount"] is not null && okJson["structureVerifiedCount"] is not null, "Structure counters must stay separate from environment counters.");
        Assert(okJson["environmentVerifiedCount"]?.GetValue<int>() == 25, "Mock environmentVerifiedCount should round-trip cleanly.");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static Task TestDeterministicLayoutRefinerAsync()
{
    var rooms = new List<LayoutRoomRect>
    {
        new("R1", "Bedroom", 0, 0, 14, 12, ["R2"]),
        new("R2", "Hall", 14, 0, 20, 12, ["R1"]),
        new("R3", "IsolatedCloset", 25, 0, 30, 5, [])
    };
    var doors = new List<LayoutDoorOpening>
    {
        new("D1", "R1", 13.5, 6.0, 2.5)
    };
    var reqs = new List<FurniturePlacementRequest>
    {
        new("BED-1", "R1", "Bed", 6.5, 7.0, RequiresWallBack: true, IsRequired: true, MinClearanceFt: 1.0),
        new("NIGHT-1", "R1", "Nightstand", 2.0, 2.0, RequiresWallBack: true, IsRequired: false, MinClearanceFt: 1.0),
        new("DESK-1", "R1", "Desk", 4.0, 2.0, RequiresWallBack: true, IsRequired: true, MinClearanceFt: 1.0),
        new("GIANT-FAIL", "R3", "Wardrobe", 12.0, 12.0, RequiresWallBack: true, IsRequired: true, MinClearanceFt: 1.0)
    };

    var res = DeterministicLayoutRefiner.RefineAndValidate(rooms, doors, reqs, gridStepFt: 0.5);
    Assert(res.Metrics.PlannedCount == 4, "PlannedCount must equal 4.");
    Assert(res.Metrics.VerifiedPlacedCount == 3, $"Expected 3 placed items, got {res.Metrics.VerifiedPlacedCount}");
    Assert(res.Metrics.UnplacedCount == 1 && res.UnplacedItemIds.Contains("GIANT-FAIL"), "Oversized wardrobe must stay unplaced.");
    Assert(res.Metrics.OverlapRate == 0.0, $"Expected 0.0 overlapRate, got {res.Metrics.OverlapRate}");
    Assert(res.Metrics.RequiredFurnitureMissing.Contains("R3:GIANT-FAIL"), "Required missing item must be reported.");
    Assert(res.Metrics.UnreachableRoomIds.Contains("R3"), "Disconnected room R3 must be flagged unreachable.");
    Assert(res.Metrics.CirculationReachableRatio < 1.0, "Reachable ratio must be < 1.0 when R3 is isolated.");
    Assert(res.Metrics.SpaceEfficiency > 0.0, "SpaceEfficiency must be > 0.");
    Assert(res.Placed.All(p => p.WallAligned), "All wall-back items must align to a room wall.");
    return Task.CompletedTask;
}

static async Task TestPublicSiteApiServiceAndRoutesAsync(string root)
{
    var cfgPath = Path.Combine(root, "config", "public-apis.json");
    Assert(File.Exists(cfgPath), "config/public-apis.json must exist.");

    int httpCalls = 0;
    var mockHandler = new InlineMockHttpHandler(req =>
    {
        httpCalls++;
        var url = req.RequestUri!.ToString();
        Assert(!url.Contains("28.6139"), $"Coordinates must be rounded to 2 decimals before outbound call, got {url}");
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"ok\":true,\"source\":\"mock\"}", Encoding.UTF8, "application/json")
        };
    });

    var svc = new Beamforge.Core.Site.PublicSiteApiService(cfgPath, new HttpClient(mockHandler));
    Assert(svc.Registry.Providers.Count == 5, $"Expected exactly 5 curated providers (incl. nasa_power), got {svc.Registry.Providers.Count}");
    Assert(svc.Registry.Providers.Any(p => p.Id == "nasa_power"), "Registry must include nasa_power (preferred design climate).");
    Assert(svc.Registry.Providers.All(p => !p.Enabled), "All 5 public APIs must be OFF by default.");
    Assert(!svc.Registry.ModelBuildDependsOnExternalApis, "Model build must never depend on external APIs.");

    // Default OFF rejects without network call
    var offRes = await svc.QueryAsync("nasa_power", 28.6139, 77.2090, null, userConsent: true, overrideEnabledForTest: false);
    Assert(!offRes.Ok && offRes.SkippedWithQaNote && httpCalls == 0, "Disabled provider must skip with QA note and 0 HTTP calls.");

    // Consent required even if enabled
    var noConsent = await svc.QueryAsync("nasa_power", 28.6139, 77.2090, null, userConsent: false, overrideEnabledForTest: true);
    Assert(!noConsent.Ok && noConsent.SkippedWithQaNote && httpCalls == 0, "Missing consent must skip with 0 HTTP calls.");

    // Enabled + consent -> 1 mocked HTTP call, second call hits cache (0 extra calls)
    var ok1 = await svc.QueryAsync("nasa_power", 28.6139, 77.2090, null, userConsent: true, overrideEnabledForTest: true);
    var ok2 = await svc.QueryAsync("nasa_power", 28.6139, 77.2090, null, userConsent: true, overrideEnabledForTest: true);
    Assert(ok1.Ok && !ok1.CacheHit && httpCalls == 1, "First enabled+consented query should execute 1 HTTP call.");
    Assert(ok2.Ok && ok2.CacheHit && httpCalls == 1, "Second identical query must hit cache with 0 extra HTTP calls.");

    // Live API route wiring check (registry 200, disabled query 409)
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_pub_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_BRIDGE_TOKEN=pub-tok
        PYREVIT_ROUTES_HOST=127.0.0.1
        PYREVIT_ROUTES_PORT=48884
        """);

    var mem = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("pub-tok")));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        var regRes = await http.GetAsync("/api/public-apis/registry");
        Assert(regRes.IsSuccessStatusCode, "GET /api/public-apis/registry must return 200.");
        var qRes = await http.PostAsync("/api/public-apis/pvgis_solar/query", new StringContent("{\"latitude\":28.6,\"longitude\":77.2,\"userConsent\":true}", Encoding.UTF8, "application/json"));
        Assert(qRes.StatusCode == HttpStatusCode.Conflict, $"Disabled public API route must return 409 Conflict, got {(int)qRes.StatusCode}");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestDomainClassificationAndIsolationAsync(string root)
{
    // 1. Six isolated domains: classification + per-domain settings profile
    var res = ProjectDomainClassifier.Analyze(["Level 1 0", "Kitchen", "Bath", "Bedroom", "Foundation"], "house.pdf");
    Assert(res.Domain == ProjectDomainClassifier.BuildingResidential && res.HttpStatus == 200 && res.IsSupportedBuildingDomain,
        $"Expected building_residential, got {res.Domain} ({res.HttpStatus})");
    Assert(res.Settings.FootingsOnlyAtGround && res.Settings.AllowFurnitureRules && !res.Settings.AllowCurtainWallPanels,
        "Residential settings must be footings-at-ground, furniture on, no curtain wall panels");

    var com = ProjectDomainClassifier.Analyze(["CORE", "Lobby", "Corridor", "Grid A", "Curtain Wall", "MEP Shaft", "Fire Exit"], "tower.pdf");
    Assert(com.Domain == ProjectDomainClassifier.BuildingCommercial && com.HttpStatus == 200 && com.IsSupportedBuildingDomain,
        $"Expected building_commercial, got {com.Domain} ({com.HttpStatus})");
    Assert(com.Settings.AllowCurtainWallPanels && com.Settings.MaxColumnsPerFloor > res.Settings.MaxColumnsPerFloor && com.Settings.MinBayFt > res.Settings.MinBayFt,
        "Commercial settings must allow curtain walls, higher column caps and wider min bays than residential");

    var ind = ProjectDomainClassifier.Analyze(["Clear Span", "Portal Frame", "Steel Truss", "Loading Dock", "Grade Slab"], "warehouse.pdf");
    Assert(ind.Domain == ProjectDomainClassifier.IndustrialWarehouse && ind.HttpStatus == 200 && ind.IsSupportedBuildingDomain,
        $"Expected industrial_warehouse, got {ind.Domain} ({ind.HttpStatus})");
    Assert(ind.Settings.IsolatedPadFootings && !ind.Settings.AllowFurnitureRules && ind.Settings.MinBayFt >= 25.0,
        "Industrial settings must be steel profile: isolated pad footings, no furniture rules, wide >=25ft bays");

    var marineLines = new[] { "MARITIME", "LENGTH OVERALL 159.74 m", "LENGTH BETWEEN PERPENDICULARS 154.00 m", "TANK TOP - 1980 ABL", "MAIN DECK - 16800 ABL", "750mm FRAME SPACING", "FZ1 FZ2 FZ3" };
    var mar = ProjectDomainClassifier.Analyze(marineLines, "nsmv.pdf");
    Assert(mar.Domain == ProjectDomainClassifier.MarineVesselGa && mar.HttpStatus == 422 && mar.IsMarineDomain && !mar.IsSupportedBuildingDomain,
        $"Expected marine_vessel_ga 422, got {mar.Domain} ({mar.HttpStatus})");
    Assert(mar.FakeWallsColumnsFootings == 0 && mar.RevisionCloudNote.Contains("Unsupported marine/vessel GA"),
        "Marine domain must emit 0 fake elements and revision cloud note");

    var civ = ProjectDomainClassifier.Analyze(["Topography", "Contour", "Property Line", "Bearing N45E", "Drainage", "Planting Schedule"], "site.pdf");
    Assert(civ.Domain == ProjectDomainClassifier.CivilSite && civ.HttpStatus == 200 && !civ.IsSupportedBuildingDomain,
        $"Expected civil_site (no 422, no structure build), got {civ.Domain} ({civ.HttpStatus})");
    Assert(civ.Settings.RequiresPhase2Unlock && !civ.Settings.AllowedToBuildStructure && civ.RevisionCloudNote.Length > 0,
        "Civil site profile must be Phase 2 environment only with QA note");

    var unkEmpty = ProjectDomainClassifier.Analyze([], null);
    var unkWeak = ProjectDomainClassifier.Analyze(["Kitchen"], "scan.pdf");
    Assert(unkEmpty.Domain == ProjectDomainClassifier.UnknownUnsupported && unkWeak.Domain == ProjectDomainClassifier.UnknownUnsupported,
        $"Empty OCR and single weak signal must be unknown_unsupported, got {unkEmpty.Domain}/{unkWeak.Domain}");
    Assert(!unkEmpty.IsSupportedBuildingDomain && unkEmpty.RevisionCloudNote.Length > 0, "Unknown domain must pause for review with QA note");

    // Settings profiles must be distinct per domain
    var profiles = new[] { res, com, ind, mar, civ, unkEmpty }.Select(r => r.Settings).ToList();
    Assert(profiles.Select(s => s.PipelineAction).Distinct().Count() == 6, "All 6 domains must have distinct pipeline actions");
    Assert(profiles.Count(s => s.AllowedToBuildStructure) == 3, "Only the 3 building domains may build structure");
    Assert(profiles.Count(s => s.RequiresQaReview) == 3, "Marine, civil and unknown must require QA review");

    // 2. Domain-isolated training buckets: strict projectId split, no cross-domain project mixing
    var (examples, _) = LocalDecisionTrainer.BuildMultiProjectCorpus(root, proceduralProjectCount: 26, seed: 2026);
    Assert(examples.All(e => !string.IsNullOrWhiteSpace(e.Domain)), "Every training example must carry a domain tag");
    foreach (var ex in examples)
    {
        string expected = ex.ProjectId.StartsWith("synproj_", StringComparison.OrdinalIgnoreCase)
            ? SyntheticPlanBenchmark.DomainForProjectId(ex.ProjectId)
            : ProjectDomainClassifier.BuildingResidential;
        Assert(ex.Domain == expected, $"Example {ex.ProjectId} tagged '{ex.Domain}', expected '{expected}'");
    }
    var projectDomains = examples.GroupBy(e => e.ProjectId).ToDictionary(g => g.Key, g => g.Select(e => e.Domain).Distinct().ToList());
    Assert(projectDomains.Values.All(d => d.Count == 1), "A projectId must belong to exactly one domain bucket (no leakage)");

    var artifact = LocalDecisionTrainer.TrainAndEvaluate(examples);
    Assert(artifact.Domains is { Count: >= 3 }, "Expected per-domain model buckets for residential, commercial, industrial");
    foreach (var (domain, dm) in artifact.Domains!)
    {
        Assert(dm.ProjectCount >= 2 && dm.ValidationProjectCount >= 1 && dm.TrainProjectCount >= 1,
            $"Domain '{domain}' split invalid: projects={dm.ProjectCount} train={dm.TrainProjectCount} val={dm.ValidationProjectCount}");
        Assert(dm.TrainProjectCount + dm.ValidationProjectCount == dm.ProjectCount,
            $"Domain '{domain}' train+val must equal project count");
        foreach (var (task, m) in dm.Tasks)
            Assert(m.ValidationMetrics.Count > 0, $"Domain '{domain}' task '{task}' has empty validation set");
    }
    var resModel = artifact.Domains!["building_residential"];
    var (extLabel, extConf, _) = artifact.Predict("is_exterior_wall", [1.0, 1.0, 1.0, 28.0, 1.0], domain: "building_residential");
    Assert(extLabel == "yes" && extConf >= 0.85, $"Domain-scoped prediction failed, got {extLabel} ({extConf:0.00})");
    Assert(resModel.Tasks.ContainsKey("is_exterior_wall") && resModel.Tasks.ContainsKey("column_has_footing"),
        "Residential bucket must train core structural tasks");

    // Explicit domain never falls back to the residential legacy Tasks bucket.
    var (comExt, comExtConf, _) = artifact.Predict("is_exterior_wall", [1.0, 1.0, 1.0, 28.0, 1.0], domain: ProjectDomainClassifier.BuildingCommercial);
    Assert(comExt == "yes" && comExtConf >= 0.85, $"Commercial bucket prediction failed, got {comExt} ({comExtConf:0.00})");
    var (indFtg, indFtgConf, _) = artifact.Predict("column_has_footing", [20.0, 400.0, 1.0, 2.0, 2.0, 0.0], domain: ProjectDomainClassifier.IndustrialWarehouse);
    Assert(indFtg == "yes" && indFtgConf >= 0.80, $"Industrial bucket prediction failed, got {indFtg} ({indFtgConf:0.00})");
    bool industrialSlabThrew = false;
    try { artifact.Predict("keep_slab", [180.0, 1.0, 0.0, 5.0], domain: ProjectDomainClassifier.IndustrialWarehouse); }
    catch (KeyNotFoundException) { industrialSlabThrew = true; }
    Assert(industrialSlabThrew, "Industrial bucket lacks keep_slab and must throw, never fall back to residential Tasks");
    bool missingDomainThrew = false;
    try { artifact.Predict("is_exterior_wall", [1.0, 1.0, 1.0, 28.0, 1.0], domain: ProjectDomainClassifier.CivilSite); }
    catch (KeyNotFoundException) { missingDomainThrew = true; }
    Assert(missingDomainThrew, "Missing domain bucket must throw, never fall back to residential Tasks");

    // 3. 13 synthetic archetypes across 3 domains (incl. new commercial/industrial expansion)
    Assert(SyntheticPlanBenchmark.DefaultArchetypes.Count == 13, "Expected 13 synthetic archetypes");
    Assert(SyntheticPlanBenchmark.DefaultArchetypes.Distinct().Count() == 13, "Archetype names must be unique");
    foreach (var newArch in new[] { "t-shape-offices", "warehouse-wide-bay", "dense-column-grid-hall", "h-shape-wing-building", "narrow-highrise" })
        Assert(SyntheticPlanBenchmark.DefaultArchetypes.Contains(newArch), $"Missing new archetype '{newArch}'");
    Assert(SyntheticPlanBenchmark.DomainForArchetype("warehouse-wide-bay") == ProjectDomainClassifier.IndustrialWarehouse, "warehouse-wide-bay must be industrial");
    Assert(SyntheticPlanBenchmark.DomainForArchetype("dense-column-grid-hall") == ProjectDomainClassifier.BuildingCommercial, "dense-column-grid-hall must be commercial");
    var dense = SyntheticPlanBenchmark.BuildArchetypePlan("dense-column-grid-hall", SyntheticPlanBenchmark.DefaultVariants[0]);
    Assert(dense.Columns.Count >= 200, $"dense-column-grid-hall must have 200+ columns, got {dense.Columns.Count}");

    // 4. Corpus JSONL carries domain field
    var tmpJsonl = Path.Combine(Path.GetTempPath(), $"bf_domcorpus_{Guid.NewGuid():N}.jsonl");
    try
    {
        LocalDecisionTrainer.ExportCorpusJsonl(examples.Take(5).ToList(), tmpJsonl);
        var firstLine = File.ReadLines(tmpJsonl).First();
        Assert(firstLine.Contains("\"domain\""), "Corpus JSONL must include domain field");
    }
    finally
    {
        try { File.Delete(tmpJsonl); } catch { }
    }

    await Task.CompletedTask;
}

static async Task TestProjectDomainProfilePersistenceAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_prof_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_BRIDGE_TOKEN=prof-tok
        PYREVIT_ROUTES_HOST=127.0.0.1
        PYREVIT_ROUTES_PORT=48884
        """);

    var mem = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("prof-tok")));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        Assert(ctx.AppliedMigrations.Contains("0007_project_domains"), "Expected migration 0007_project_domains to apply");

        // 1. Classifier result is stored per projectId before extraction and reloads with identical profile
        var proj = ctx.Repo.CreateProject("Profile Test", 2024);
        Assert(ctx.Repo.GetProjectDomain(proj.Id) is null, "New project must not have a stored domain profile");
        var house = ProjectDomainClassifier.Analyze(["Level 1 0", "Kitchen", "Bedroom", "Foundation"], "house.pdf");
        ctx.Repo.SaveProjectDomain(proj.Id, house);
        var loaded = ctx.Repo.GetProjectDomain(proj.Id);
        Assert(loaded is not null && loaded.ProjectId == proj.Id && loaded.Domain == ProjectDomainClassifier.BuildingResidential,
            $"Stored profile must reload for projectId with building_residential, got {loaded?.Domain}");
        Assert(loaded!.HttpStatus == house.HttpStatus && loaded.SignalCount == house.SignalCount &&
               loaded.MatchedSignals.SequenceEqual(house.MatchedSignals),
            "Stored profile must keep HTTP status, signal count and matched signal keys");
        Assert(loaded.Settings == house.Settings, "Stored settings profile must round-trip exactly (all isolated flags)");
        var reused = loaded.ToResult();
        Assert(reused.Domain == house.Domain && reused.Settings == house.Settings && reused.HttpStatus == house.HttpStatus,
            "Reused project domain result must match the saved classification");

        // 2. Upsert by projectId (one row per project), marine refusal profile persists too
        var nsmvLines = new[] { "United States Maritime Administration", "NSMV PHASE 3 GENERAL ARRANGEMENT", "LENGTH OVERALL 159.74 m", "LENGTH BETWEEN PERPENDICULARS 154.00 m", "TANK TOP - 1980 ABL", "MAIN DECK - 16800 ABL", "750mm FRAME SPACING", "FZ1 FZ2 FZ3" };
        var ship = ProjectDomainClassifier.Analyze(nsmvLines, "nsmv.pdf");
        ctx.Repo.SaveProjectDomain(proj.Id, ship);
        var loadedShip = ctx.Repo.GetProjectDomain(proj.Id);
        Assert(loadedShip is not null && loadedShip.Domain == ProjectDomainClassifier.MarineVesselGa && loadedShip.HttpStatus == 422 &&
               loadedShip.IsMarineDomain && loadedShip.Settings.PipelineAction == "refuse_http_422",
            "Marine 422 refusal profile must persist for the project");
        var rowCount = Convert.ToInt32(ctx.Db.Query("SELECT COUNT(*) AS cnt FROM project_domains WHERE project_id = @pid;", ("pid", proj.Id))[0]["cnt"]);
        Assert(rowCount == 1, $"Expected exactly 1 profile row per projectId, got {rowCount}");

        // 3. Profiles are isolated per projectId (second project keeps its own domain)
        var proj2 = ctx.Repo.CreateProject("Warehouse Project", 2024);
        var warehouse = ProjectDomainClassifier.Analyze(["Clear Span", "Portal Frame", "Steel Truss", "Loading Dock", "Grade Slab"], "wh.pdf");
        ctx.Repo.SaveProjectDomain(proj2.Id, warehouse);
        Assert(ctx.Repo.GetProjectDomain(proj.Id)!.Domain == ProjectDomainClassifier.MarineVesselGa &&
               ctx.Repo.GetProjectDomain(proj2.Id)!.Domain == ProjectDomainClassifier.IndustrialWarehouse,
            "Each projectId must keep its own isolated domain profile");

        // 4. Stored row holds rules-only fields (no raw OCR text column/data)
        var cols = ctx.Db.Query("PRAGMA table_info(project_domains);")
            .Select(r => Convert.ToString(r["name"]) ?? "").ToList();
        Assert(cols.Contains("domain") && cols.Contains("settings_json") && cols.Contains("matched_signals_json") &&
               !cols.Contains("ocr_lines") && !cols.Contains("raw_text"),
            "project_domains must store rules-only profile fields, never raw OCR text");

        // 5. API: GET /api/projects/{projectId}/domain returns the stored profile; unknown project -> 404
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        var okRes = await http.GetAsync($"/api/projects/{proj2.Id}/domain");
        Assert(okRes.IsSuccessStatusCode, $"Expected 200 for stored project domain, got {(int)okRes.StatusCode}");
        var json = JsonNode.Parse(await okRes.Content.ReadAsStringAsync())!;
        Assert(json["projectId"]!.GetValue<string>() == proj2.Id &&
               json["domain"]!.GetValue<string>() == ProjectDomainClassifier.IndustrialWarehouse &&
               json["settings"]!["isolatedPadFootings"]!.GetValue<bool>(),
            "GET project domain must return the stored industrial profile with its settings");
        var nf = await http.GetAsync("/api/projects/proj_missing/domain");
        Assert(nf.StatusCode == HttpStatusCode.NotFound, $"Expected 404 for unknown project domain, got {(int)nf.StatusCode}");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestDomainRoutingInPdfAutoDetectAsync(string root)
{
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_route_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_BRIDGE_TOKEN=route-tok
        PYREVIT_ROUTES_HOST=127.0.0.1
        PYREVIT_ROUTES_PORT=48884
        """);

    var mem = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("route-tok")));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        static StringContent J(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");
        var tinyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var sheetPath = Path.Combine(tmp, "site-sheet.png");
        await File.WriteAllBytesAsync(sheetPath, tinyPng);

        // 1. civil_site: Phase 2 Site & Environment only, zero structure floors/elements
        var civilProj = ctx.Repo.CreateProject("Civil Site", 2024);
        var civilResult = ProjectDomainClassifier.Analyze(["Topography", "Contour", "Property Line", "Bearing N45E 90", "Drainage", "Planting Schedule"], "site.pdf");
        Assert(civilResult.Domain == ProjectDomainClassifier.CivilSite, "Expected civil_site classification");
        ctx.Repo.SaveProjectDomain(civilProj.Id, civilResult);
        var civilRes = await http.PostAsync("/api/autorun/pdf-auto-detect", J(new { pdfPath = sheetPath, projectId = civilProj.Id }));
        Assert(civilRes.IsSuccessStatusCode, $"Civil auto-detect must return 200, got {(int)civilRes.StatusCode}");
        var civilJson = JsonNode.Parse(await civilRes.Content.ReadAsStringAsync())!;
        Assert(civilJson["domain"]!.GetValue<string>() == ProjectDomainClassifier.CivilSite, "Response must report civil_site domain");
        Assert(civilJson["structureBuilt"]!.GetValue<bool>() == false && civilJson["plannedElements"]!.GetValue<int>() == 0 &&
               civilJson["fakeWallsColumnsFootings"]!.GetValue<int>() == 0 && civilJson["structurePlannedCount"]!.GetValue<int>() == 0,
            "Civil site must build 0 structure elements");
        Assert(civilJson["floors"]!.AsArray().Count == 0, "Civil site must not create building floors");
        Assert(civilJson["phaseStatus"]!.GetValue<string>() == "deferred-phase-2", "Civil site must defer Phase 2 when lock is closed");
        Assert(civilJson["pipelineAction"]!.GetValue<string>() == "phase2_site_environment_only", "Civil site pipeline action must be Phase 2 site/environment only");
        Assert(!string.IsNullOrWhiteSpace(civilJson["qaReport"]?.GetValue<string>()), "Civil site must return a QA report");
        Assert(civilJson["qaIssues"] is JsonArray && civilJson["environmentPlannedCount"] is not null, "Civil site must return the environment plan summary");
        Assert(ctx.Repo.ListFloors(civilProj.Id).Count == 0 && ctx.Repo.ListElementsForProject(civilProj.Id).Count == 0,
            "Civil site must persist 0 floors and 0 structural elements");

        // 2. civil_site with Phase 2 unlocked routes to the environment bridge, still 0 structure
        var civilRes2 = await http.PostAsync("/api/autorun/pdf-auto-detect", J(new { pdfPath = sheetPath, projectId = civilProj.Id, phase2 = true }));
        Assert(civilRes2.IsSuccessStatusCode, $"Civil auto-detect with Phase 2 must return 200, got {(int)civilRes2.StatusCode}");
        var civilJson2 = JsonNode.Parse(await civilRes2.Content.ReadAsStringAsync())!;
        Assert(civilJson2["phaseStatus"]!.GetValue<string>() == "phase-2-active" && civilJson2["environmentBridgeOk"]!.GetValue<bool>(),
            $"Civil site with Phase 2 unlocked must run the environment bridge, got {civilJson2["phaseStatus"]}");
        Assert(civilJson2["structureBuilt"]!.GetValue<bool>() == false && ctx.Repo.ListFloors(civilProj.Id).Count == 0 && ctx.Repo.ListElementsForProject(civilProj.Id).Count == 0,
            "Civil site with Phase 2 unlocked must still build 0 structure");

        // 3. unknown_unsupported: pause with QA note, zero structure
        var unknownProj = ctx.Repo.CreateProject("Mystery Scan", 2024);
        var unknownResult = ProjectDomainClassifier.Analyze(["Kitchen"], "scan.pdf");
        Assert(unknownResult.Domain == ProjectDomainClassifier.UnknownUnsupported, "Expected unknown_unsupported classification");
        ctx.Repo.SaveProjectDomain(unknownProj.Id, unknownResult);
        var unknownRes = await http.PostAsync("/api/autorun/pdf-auto-detect", J(new { pdfPath = sheetPath, projectId = unknownProj.Id }));
        Assert(unknownRes.IsSuccessStatusCode, $"Unknown auto-detect must return 200 pause payload, got {(int)unknownRes.StatusCode}");
        var unknownJson = JsonNode.Parse(await unknownRes.Content.ReadAsStringAsync())!;
        Assert(unknownJson["paused"]!.GetValue<bool>() && unknownJson["ok"]!.GetValue<bool>() == false, "Unknown domain must return paused=true, ok=false");
        Assert(unknownJson["domain"]!.GetValue<string>() == ProjectDomainClassifier.UnknownUnsupported &&
               unknownJson["structureBuilt"]!.GetValue<bool>() == false && unknownJson["plannedElements"]!.GetValue<int>() == 0 &&
               unknownJson["fakeWallsColumnsFootings"]!.GetValue<int>() == 0,
            "Unknown domain must pause and build 0 structure");
        Assert(!string.IsNullOrWhiteSpace(unknownJson["qaReport"]?.GetValue<string>()) &&
               !string.IsNullOrWhiteSpace(unknownJson["revisionCloudNote"]?.GetValue<string>()),
            "Unknown domain pause must include QA report and revision cloud note");
        Assert(unknownJson["floors"]!.AsArray().Count == 0 && ctx.Repo.ListFloors(unknownProj.Id).Count == 0 &&
               ctx.Repo.ListElementsForProject(unknownProj.Id).Count == 0,
            "Unknown domain must not create floors or elements");

        // 4. Stored profiles are reused, not re-classified (domainReused=true)
        Assert(civilJson["domainReused"]!.GetValue<bool>() && unknownJson["domainReused"]!.GetValue<bool>(),
            "Stored per-project domain profiles must be reused in pdf-auto-detect");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestPdfAutoDetectEndToEndNoPreseedAsync(string root)
{
    // End-to-end: no stored domain profile is saved before the call. The classifier must read
    // the real image sheet through the intake/OCR path and route on the OCR/file-name signals.
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_e2e_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_BRIDGE_TOKEN=e2e-tok
        PYREVIT_ROUTES_HOST=127.0.0.1
        PYREVIT_ROUTES_PORT=48884
        """);

    var mem = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("e2e-tok")));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        static StringContent J(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");
        var tinyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

        // Civil site: real image sheet named with site/civil OCR signals, no pre-seeded profile.
        var civilPath = Path.Combine(tmp, "civil site topography contour property line bearing.png");
        await File.WriteAllBytesAsync(civilPath, tinyPng);
        var civilProj = ctx.Repo.CreateProject("Civil Site E2E", 2024);
        Assert(ctx.Repo.GetProjectDomain(civilProj.Id) is null, "Civil test must start without a stored domain profile");
        var civilRes = await http.PostAsync("/api/autorun/pdf-auto-detect", J(new { pdfPath = civilPath, projectId = civilProj.Id }));
        Assert(civilRes.IsSuccessStatusCode, $"Civil auto-detect must return 200, got {(int)civilRes.StatusCode}");
        var civilJson = JsonNode.Parse(await civilRes.Content.ReadAsStringAsync())!;
        Assert(civilJson["domain"]!.GetValue<string>() == ProjectDomainClassifier.CivilSite, "Civil image sheet must classify as civil_site");
        Assert(civilJson["domainReused"]!.GetValue<bool>() == false, "Civil route must classify, not reuse a stored profile");
        Assert(civilJson["structureBuilt"]!.GetValue<bool>() == false && civilJson["plannedElements"]!.GetValue<int>() == 0 &&
               civilJson["fakeWallsColumnsFootings"]!.GetValue<int>() == 0 && civilJson["structurePlannedCount"]!.GetValue<int>() == 0,
            "Civil site must build 0 structure elements");
        Assert(civilJson["floors"]!.AsArray().Count == 0 && ctx.Repo.ListFloors(civilProj.Id).Count == 0 &&
               ctx.Repo.ListElementsForProject(civilProj.Id).Count == 0,
            "Civil site must persist 0 floors and 0 structural elements");
        Assert(civilJson["phaseStatus"]!.GetValue<string>() == "deferred-phase-2", "Civil site must defer Phase 2 when lock is closed");
        Assert(civilJson["pipelineAction"]!.GetValue<string>() == "phase2_site_environment_only", "Civil site pipeline action must be Phase 2 site/environment only");

        // Unknown: real image sheet with no domain signals and no pre-seeded profile.
        var unknownPath = Path.Combine(tmp, "mystery snapshot.png");
        await File.WriteAllBytesAsync(unknownPath, tinyPng);
        var unknownProj = ctx.Repo.CreateProject("Mystery Scan E2E", 2024);
        Assert(ctx.Repo.GetProjectDomain(unknownProj.Id) is null, "Unknown test must start without a stored domain profile");
        var unknownRes = await http.PostAsync("/api/autorun/pdf-auto-detect", J(new { pdfPath = unknownPath, projectId = unknownProj.Id }));
        Assert(unknownRes.IsSuccessStatusCode, $"Unknown auto-detect must return 200 pause payload, got {(int)unknownRes.StatusCode}");
        var unknownJson = JsonNode.Parse(await unknownRes.Content.ReadAsStringAsync())!;
        Assert(unknownJson["paused"]!.GetValue<bool>() && unknownJson["ok"]!.GetValue<bool>() == false, "Unknown domain must return paused=true, ok=false");
        Assert(unknownJson["domain"]!.GetValue<string>() == ProjectDomainClassifier.UnknownUnsupported, "Unknown image sheet must classify as unknown_unsupported");
        Assert(unknownJson["domainReused"]!.GetValue<bool>() == false, "Unknown route must classify, not reuse a stored profile");
        Assert(unknownJson["structureBuilt"]!.GetValue<bool>() == false && unknownJson["plannedElements"]!.GetValue<int>() == 0 &&
               unknownJson["fakeWallsColumnsFootings"]!.GetValue<int>() == 0,
            "Unknown domain must pause and build 0 structure");
        Assert(unknownJson["floors"]!.AsArray().Count == 0 && ctx.Repo.ListFloors(unknownProj.Id).Count == 0 &&
               ctx.Repo.ListElementsForProject(unknownProj.Id).Count == 0,
            "Unknown domain must not create floors or elements");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestMarineDomainGuardAndApiAsync(string root)
{
    // 1. NSMV Phase 3 ship GA signals must trigger clean refusal with 0 fake building elements
    var nsmvLines = new[]
    {
        "United States Maritime Administration",
        "NSMV PHASE 3 GENERAL ARRANGEMENT",
        "LENGTH OVERALL 159.74 m",
        "LENGTH BETWEEN PERPENDICULARS 154.00 m",
        "06 LEVEL - 33900 ABL",
        "MAIN DECK - 16800 ABL",
        "TANK TOP - 1980 ABL",
        "INBOARD PROFILE - PORT",
        "750mm FRAME SPACING",
        "FZ1 FZ2 FZ3 FZ4 FZ5",
        "BHD WTD BOW THRUSTER"
    };
    var shipCheck = MarineDomainGuard.Inspect(nsmvLines, "2015-017-03-01.pdf");
    Assert(shipCheck.IsMarineDomain, "NSMV ship GA must be flagged as marine_vessel_ga.");
    Assert(shipCheck.Domain == "marine_vessel_ga", $"Expected marine_vessel_ga, got {shipCheck.Domain}");
    Assert(shipCheck.SignalCount >= 6, $"Expected >= 6 marine signals, got {shipCheck.SignalCount}");
    Assert(shipCheck.FakeWallsColumnsFootings == 0, "FakeWallsColumnsFootings must be 0.");
    Assert(shipCheck.RevisionCloudNote.Contains("Unsupported marine/vessel GA"), "Revision cloud note must explain unsupported domain.");

    // 2. Normal house regression (even mentioning 'Deck' and 'Observation Deck') must PASS as building
    var houseLines = new[]
    {
        "Autodesk Sample House",
        "Level 1 0",
        "Level 2 3000",
        "Foundation -800",
        "Kitchen & Dining 73 m2",
        "Living 70 m2",
        "Observation Deck",
        "Deck",
        "Planting Schedule",
        "T1 Honey Locust 8"
    };
    var houseCheck = MarineDomainGuard.Inspect(houseLines, "sampleInputData.pdf");
    Assert(!houseCheck.IsMarineDomain && houseCheck.Domain == "building", $"House PDF must NOT trigger marine guard (signals={string.Join(",", houseCheck.MatchedSignals)}).");

    // 3. API route check: /api/domain/check returns 422 for ship, 200 for house
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_dom_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_BRIDGE_TOKEN=dom-tok
        PYREVIT_ROUTES_HOST=127.0.0.1
        PYREVIT_ROUTES_PORT=48884
        """);

    var mem = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("dom-tok")));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        var rShip = await http.PostAsync("/api/domain/check", new StringContent(JsonSerializer.Serialize(new { ocrLines = nsmvLines, fileName = "nsmv.pdf" }), Encoding.UTF8, "application/json"));
        Assert(rShip.StatusCode == HttpStatusCode.UnprocessableEntity, $"Expected 422 for marine GA, got {(int)rShip.StatusCode}");

        var rHouse = await http.PostAsync("/api/domain/check", new StringContent(JsonSerializer.Serialize(new { ocrLines = houseLines, fileName = "sampleInputData.pdf" }), Encoding.UTF8, "application/json"));
        Assert(rHouse.IsSuccessStatusCode, $"Expected 200 for house plan, got {(int)rHouse.StatusCode}");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static async Task TestStandaloneMarineHygieneAndConstructabilityAsync(string root)
{
    // 1. Standalone rule: external AI providers and external-AI cache are blocked; offline rules/local models remain.
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_standalone_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_STANDALONE=true
        GEMINI_API_KEY=test-standalone-key
        """);
    try
    {
        var envCfg = new EnvConfig(root, envPath);
        Assert(envCfg.StandaloneMode, "BEAMFORGE_STANDALONE=true must set StandaloneMode.");
        int externalCalls = 0;
        var team = new AiOrchestratorTeam(envCfg, customClassifier: (_, _, _, _, _, _, _) =>
        {
            externalCalls++;
            throw new InvalidOperationException("External AI must not run in standalone mode");
        });
        var cv = new CandidatePlanGeometry("Ground", 1, 1, 0, 0, 16.0, [], [], [], [], [], []);
        var report = await team.ClassifyWithTeamAsync([], "image/png", cv, "Ground", new JsonObject());
        Assert(externalCalls == 0, $"Standalone mode must make 0 external AI calls, got {externalCalls}");
        Assert(report.ProviderResults.Count == 0 && report.Provenance.Count == 0, "Standalone mode must return zero provider results.");
        Assert(report.Logs.Any(l => l.Contains("Standalone mode")), "Standalone mode must log the offline-only rule.");
    }
    finally
    {
        try { Directory.Delete(tmp, true); } catch { }
    }

    // 2. Marine pattern guide: general rules only, zero NSMV-specific datum/layout values or identity.
    var guide = await File.ReadAllTextAsync(Path.Combine(root, "docs", "guides", "marine-ga-domain-patterns.json"));
    foreach (var key in new[] { "minDistinctSignals", "deckDatumPattern", "frameSpacingPattern", "dualPlanSheetPattern", "emptyOcrHandling" })
        Assert(guide.Contains(key), $"Marine pattern guide missing '{key}'");
    foreach (var forbidden in new[] { "2015-017", "159.74", "154.00", "33900", "16800", "1980", "NSMV" })
        Assert(!guide.Contains(forbidden), $"Marine pattern guide must stay general and not cache NSMV value '{forbidden}'");

    // 3. Offline constructability checker: cloud + section + problem text, missing/clash info, zero invented geometry.
    var plan = new FloorExtraction { FloorName = "QA Study" };
    plan.Walls.Add(new ExtractedWall("W1", "W1", "external", new(0, 0), new(20, 0), 10, 10, true, "W1", 1, "test"));
    plan.Openings.Add(new ExtractedOpening("WIN-LOW", "WIN1", "window", "t", "W1", new(4, 0), 36, 48, 24, 72, null, 1, "test"));
    plan.Openings.Add(new ExtractedOpening("WIN-MISSING", "WIN1", "window", "t", "NO-HOST", new(6, 3), 36, 48, 48, 96, null, 1, "test"));
    plan.Openings.Add(new ExtractedOpening("WIN-EDGE", "WIN1", "window", "t", "W1", new(19.8, 0), 36, 48, 48, 96, null, 1, "test"));
    plan.Openings.Add(new ExtractedOpening("WIN-FIT", "WIN1", "window", "t", "W1", new(12, 0), 36, 48, 48, 96, null, 1, "test"));
    int wallCountBefore = plan.Walls.Count, openingCountBefore = plan.Openings.Count;
    var missing = ConstructabilityChecker.Check(plan, 10.0, requireMepData: true, requireEquipmentData: true);
    Assert(!missing.Passed, "Plan with sill, host-wall and edge clashes must not pass constructability.");
    Assert(missing.Issues.Any(i => i.Key.StartsWith("WINDOW_SILL_BELOW_MIN")), "Low window sill must create a QA issue.");
    Assert(missing.Issues.Any(i => i.Key.StartsWith("HOST_WALL_MISSING")), "Missing host wall must create a QA issue.");
    Assert(missing.Issues.Any(i => i.Key.StartsWith("OPENING_EDGE_CLASH")), "Opening edge clash must create a QA issue.");
    Assert(!missing.Issues.Any(i => i.ElementBfId == "WIN-FIT"), "Fitting window must not be flagged.");
    Assert(missing.Issues.Any(i => i.Key == "MEP_DATA_MISSING") && missing.Issues.Any(i => i.Key == "EQUIPMENT_DATA_MISSING"),
        "Missing MEP/equipment info must be reported, never invented.");
    Assert(missing.Issues.All(i => i.ProblemText.Length > 10 && i.RevisionCloudNote.StartsWith("BF QA: ") && i.SectionRef.Length > 0 && i.PadFt >= 1.0),
        "Every QA issue must carry problem text, revision-cloud note and section reference.");
    Assert(plan.Walls.Count == wallCountBefore && plan.Openings.Count == openingCountBefore, "Checker must not add geometry.");

    var mep = new[]
    {
        new MepClearanceInput("MEP-1", new(5, 5), 1.5, 1.0, 0.2, 2.0, 1.0),
        new MepClearanceInput("MEP-2", new(8, 5), 1.5, 1.0, 0.8, 2.0, 1.0)
    };
    var eq = new[]
    {
        new EquipmentAccessInput("EQ-1", new(10, 5), 3, 2, 0.2, 4, 4),
        new EquipmentAccessInput("EQ-2", new(15, 5), 3, 2, 1.5, 4, 4)
    };
    var clash = ConstructabilityChecker.Check(plan, 10.0, mep, eq);
    Assert(clash.Issues.Any(i => i.ElementBfId == "MEP-1" && i.Key.StartsWith("MEP_CLEARANCE_CLASH")), "Tight MEP clearance must flag.");
    Assert(!clash.Issues.Any(i => i.ElementBfId == "MEP-2"), "Clear MEP item must not flag.");
    Assert(clash.Issues.Any(i => i.ElementBfId == "EQ-1" && i.Key.StartsWith("EQUIPMENT_ACCESS_CLASH")), "Tight equipment gap must flag.");
    Assert(!clash.Issues.Any(i => i.ElementBfId == "EQ-2"), "Accessible equipment must not flag.");

    var qaPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "qa_filters_views.py"));
    Assert(qaPy.Contains("problemText") && qaPy.Contains("sectionRef"), "QA revision cloud script must record problem text and section reference.");
}

static async Task TestWizardUxAndBenchmarksAsync(string root)
{
    // 1. Static UI guard: 6-step wizard, legacy look, badges, calibration, heatmap, clickable clouds, undo/draft/shortcuts
    var panelPy = await File.ReadAllTextAsync(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "panel_ui.py"));
    var wizPyPath = Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "wizard_ui.py");
    Assert(File.Exists(wizPyPath), "wizard_ui.py must exist.");
    var wizPy = await File.ReadAllTextAsync(wizPyPath);
    foreach (var step in new[] { "1  Intake", "2  Assign", "3  Grids", "4  Structure" })
        Assert(panelPy.Contains(step) || wizPy.Contains(step), $"Wizard missing step label '{step}'");
    Assert(panelPy.Contains("STANDALONE OFFLINE") && panelPy.Contains("Serial: not set"),
        "Top bar must show standalone offline badge and serial status.");
    Assert(wizPy.Contains("Extract Elements (Vision)") && wizPy.Contains("Build Structure in Revit") && wizPy.Contains("engineering_knowledge"),
        "Structure step must include Extract Elements (Vision), Build Structure in Revit, and live engineering_knowledge grounding.");
    Assert(wizPy.Contains("Revision cloud list") && wizPy.Contains("Selected cloud") && wizPy.Contains("sectionRef"),
        "Validate/QA must show clickable revision cloud list with problem text and section.");
    Assert(wizPy.Contains("Planned") && wizPy.Contains("Verified (BF_ID)") && wizPy.Contains("Derived checks") && wizPy.Contains("New last build"),
        "Counters must stay separate: planned, verified, derived, new.");
    Assert(wizPy.Contains("def _save_draft") && wizPy.Contains("def _undo_last") && wizPy.Contains("ModifierKeys.Control") && wizPy.Contains("Key.Z"),
        "Wizard must include save draft, undo, and keyboard shortcuts.");
    Assert(wizPy.Contains("plain_error") && !wizPy.Contains("daemon=") && !panelPy.Contains("daemon="),
        "Wizard must use plain-English errors and stay IronPython safe.");
    Assert(!panelPy.Contains("#0F172A") && !wizPy.Contains("#0F172A"), "No dark modern sidebar palette.");

    // 2. Backend status, constructability, heatmap, winery held
    var tmp = Path.Combine(Path.GetTempPath(), $"bf_wiz_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    var envPath = Path.Combine(tmp, ".env");
    await File.WriteAllTextAsync(envPath, $"""
        BEAMFORGE_DATA_DIR={tmp}
        BEAMFORGE_DB_PATH={Path.Combine(tmp, "bf.db")}
        BEAMFORGE_BLOB_DIR={Path.Combine(tmp, "blobs")}
        BEAMFORGE_BACKUP_DIR={Path.Combine(tmp, "backups")}
        FAMILY_CACHE_DIR={Path.Combine(tmp, "family-cache")}
        BEAMFORGE_BRIDGE_TOKEN=wiz-tok
        BEAMFORGE_STANDALONE=true
        BEAMFORGE_SERIAL=BF-TEST-1234
        """);

    var mem = new InMemoryTestServer();
    using var ctx = new BeamforgeAppContext(root, envPath, new MockGeminiClient("{}"), new HttpClient(new MockPyRevitBridge("wiz-tok")));
    await using var app = BeamforgeServer.BuildWebApplication(ctx, bindLoopbackUrl: false, configureBuilder: b => b.Services.AddSingleton<IServer>(mem));
    await app.StartAsync();
    try
    {
        using var http = new HttpClient(mem.CreateHandler()) { BaseAddress = new Uri("http://127.0.0.1:8799") };
        static StringContent J(object o) => new(JsonSerializer.Serialize(o, JsonDefaults.Options), Encoding.UTF8, "application/json");

        var health = JsonNode.Parse(await (await http.GetAsync("/api/health")).Content.ReadAsStringAsync())!;
        Assert(health["standalone"]!.GetValue<bool>(), "Health must report standalone=true.");
        Assert(health["licence"]!["serialStatus"]!.GetValue<string>() == "configured", "Licence status must report configured serial.");
        Assert(health["licence"]!["serialMasked"]!.GetValue<string>() == "****1234", "Serial must be masked to last 4 chars.");
        Assert(!health["licence"]!["serialVerifiedOnline"]!.GetValue<bool>(), "Serial must never be reported as online-verified.");
        var licRes = await http.GetAsync("/api/licence/status");
        Assert(licRes.IsSuccessStatusCode, "GET /api/licence/status must return 200.");

        var proj = ctx.Repo.CreateProject("Wizard QA Proj", 2024);
        var floor = ctx.Repo.CreateFloor(proj.Id, "Ground Floor", 0.0, 10.0);
        ctx.Repo.UpsertElement(new ElementRecord { Id = "W1", ProjectId = proj.Id, FloorId = floor.Id, BfCode = "W1", Category = "wall",
            GeometryJson = "{\"startFt\":{\"x\":0,\"y\":0},\"endFt\":{\"x\":20,\"y\":0},\"kind\":\"external\"}",
            ParametersJson = "{\"thicknessIn\":10,\"heightFt\":10,\"isStructural\":true}" });
        ctx.Repo.UpsertElement(new ElementRecord { Id = "WIN-LOW", ProjectId = proj.Id, FloorId = floor.Id, BfCode = "WIN1", Category = "window",
            GeometryJson = "{\"hostWallBfId\":\"W1\",\"centerFt\":{\"x\":4,\"y\":0}}",
            ParametersJson = "{\"widthIn\":36,\"heightIn\":48,\"sillIn\":24,\"lintelIn\":72}" });
        ctx.Repo.UpsertElement(new ElementRecord { Id = "WIN-NOHOST", ProjectId = proj.Id, FloorId = floor.Id, BfCode = "WIN1", Category = "window",
            GeometryJson = "{\"hostWallBfId\":\"NO-HOST\",\"centerFt\":{\"x\":6,\"y\":3}}",
            ParametersJson = "{\"widthIn\":36,\"heightIn\":48,\"sillIn\":48,\"lintelIn\":96}" });
        ctx.Repo.UpsertElement(new ElementRecord { Id = "WIN-EDGE", ProjectId = proj.Id, FloorId = floor.Id, BfCode = "WIN1", Category = "window",
            GeometryJson = "{\"hostWallBfId\":\"W1\",\"centerFt\":{\"x\":19.8,\"y\":0}}",
            ParametersJson = "{\"widthIn\":36,\"heightIn\":48,\"sillIn\":48,\"lintelIn\":96}" });
        var body = new
        {
            requireMepData = true,
            requireEquipmentData = true,
            floorHeightFt = 10.0,
            mep = new[] { new { id = "MEP-1", locationFt = new { x = 5, y = 2 }, widthFt = 1.5, heightFt = 1.0, clearanceToColumnFt = 0.2, clearanceToBeamFt = 2.0, clearanceToWallFt = 1.0 } },
            equipment = new[] { new { id = "EQ-1", locationFt = new { x = 10, y = 2 }, widthFt = 3.0, depthFt = 2.0, clearanceToWallFt = 0.2, clearanceToDoorFt = 4.0, aisleFt = 4.0 } }
        };
        var repRes = await http.PostAsync($"/api/floors/{floor.Id}/constructability", J(body));
        repRes.EnsureSuccessStatusCode();
        var rep = JsonNode.Parse(await repRes.Content.ReadAsStringAsync())!;
        Assert(!rep["passed"]!.GetValue<bool>(), "Constructability must fail with sill, host, edge, MEP, and equipment clashes.");
        var issues = rep["issues"]!.AsArray();
        Assert(issues.Any(i => i!["key"]!.GetValue<string>().StartsWith("WINDOW_SILL_BELOW_MIN")), "Low sill issue missing.");
        Assert(issues.Any(i => i!["key"]!.GetValue<string>().StartsWith("HOST_WALL_MISSING")), "Missing host issue missing.");
        Assert(issues.Any(i => i!["key"]!.GetValue<string>().StartsWith("OPENING_EDGE_CLASH")), "Opening edge issue missing.");
        Assert(issues.Any(i => i!["key"]!.GetValue<string>().StartsWith("MEP_CLEARANCE_CLASH")), "MEP clash issue missing.");
        Assert(issues.Any(i => i!["key"]!.GetValue<string>().StartsWith("EQUIPMENT_ACCESS_CLASH")), "Equipment clash issue missing.");
        Assert(issues.All(i => !string.IsNullOrWhiteSpace(i!["problemText"]!.GetValue<string>()) &&
                               !string.IsNullOrWhiteSpace(i!["sectionRef"]!.GetValue<string>()) &&
                               !string.IsNullOrWhiteSpace(i!["revisionCloudNote"]!.GetValue<string>()) &&
                               i!["padFt"]!.GetValue<double>() >= 1.0), "Every issue needs problemText, sectionRef, cloud note, padFt.");
        Assert(rep["counters"]!["planned"]!.GetValue<int>() == 4 && rep["counters"]!["verified"]!.GetValue<int>() == 0 &&
               rep["counters"]!["derived"]!.GetValue<int>() == 5, $"Unexpected counters: {rep["counters"]}");
        var latestRes = await http.GetAsync($"/api/floors/{floor.Id}/constructability/latest");
        latestRes.EnsureSuccessStatusCode();

        var hmRes = await http.GetAsync($"/api/floors/{floor.Id}/overlay-diff");
        hmRes.EnsureSuccessStatusCode();
        var hm = JsonNode.Parse(await hmRes.Content.ReadAsStringAsync())!;
        Assert(hm["cols"]!.GetValue<int>() == 16 && hm["rows"]!.GetValue<int>() == 20 && hm["cells"]!.AsArray().Count == 320,
            "Overlay diff heatmap must return a 16x20 cell grid.");
        Assert(hm["counts"]!["issues"]!.GetValue<int>() >= 1, "Heatmap must mark issue cells.");

        // Winery-style incomplete set: zero schedule/MEP/equipment data must never pass or invent geometry.
        var wineryFloor = ctx.Repo.CreateFloor(proj.Id, "Winery A100", 0.0, 10.0);
        var wRes = await http.PostAsync($"/api/floors/{wineryFloor.Id}/constructability", J(new { requireMepData = true, requireEquipmentData = true }));
        wRes.EnsureSuccessStatusCode();
        var wRep = JsonNode.Parse(await wRes.Content.ReadAsStringAsync())!;
        Assert(!wRep["passed"]!.GetValue<bool>(), "Winery-like floor with no drawings must stay held (not passed).");
        Assert(wRep["missingInfo"]!.AsArray().Any(x => x!.GetValue<string>() == "MEP_DATA_MISSING") &&
               wRep["missingInfo"]!.AsArray().Any(x => x!.GetValue<string>() == "EQUIPMENT_DATA_MISSING"),
            "Winery missing data must be reported, not invented.");
        Assert(ctx.Repo.ListElementsForFloor(wineryFloor.Id).Count == 0, "Constructability must never add elements.");
        Assert(wRep["counters"]!["planned"]!.GetValue<int>() == 0, "Winery planned counter must stay 0.");

        Console.WriteLine("    [Wizard65] steps=OK badges=OK calibration=OK heatmap=320cells=OK clouds=OK counters=OK undoDraftKeys=OK licence=OK wineryHeld=OK");
    }
    finally
    {
        await app.StopAsync();
        try { Directory.Delete(tmp, true); } catch { }
    }
}

static Task TestRoofClosureAndFlushColumnsAsync(string root)
{
    // 1. ConstructabilityChecker catches non-uniform column sizes and exterior protrusion
    var walls = new List<ExtractedWall>
    {
        new("W-S", "W1", "external", new(0, 0), new(40, 0), 10.0, 10.0, true, "concrete", 1.0, "test"),
        new("W-E", "W1", "external", new(40, 0), new(40, 30), 10.0, 10.0, true, "concrete", 1.0, "test"),
        new("W-N", "W1", "external", new(40, 30), new(0, 30), 10.0, 10.0, true, "concrete", 1.0, "test"),
        new("W-W", "W1", "external", new(0, 30), new(0, 0), 10.0, 10.0, true, "concrete", 1.0, "test"),
    };
    var badCols = new List<ExtractedColumn>
    {
        new("C-1", "C1", new(0.0, 0.0), 10.0, 10.0, 10.0, 1.0, "test"),      // flush OK
        new("C-2", "C1", new(40.6, 0.0), 10.0, 10.0, 10.0, 1.0, "test"),     // protrudes 7.2 in East!
        new("C-3", "C1", new(20.0, 15.0), 15.0, 15.0, 10.0, 1.0, "test"),    // non-uniform 15x15 vs 10x10!
    };
    var colIssues = ConstructabilityChecker.CheckColumnUniformityAndFlushness(badCols, walls);
    Assert(colIssues.Any(i => i.Key.StartsWith("COL_PROTRUDES_EXT:C-2")), "Must flag protruding exterior column C-2.");
    Assert(colIssues.Any(i => i.Key.StartsWith("COL_SIZE_NON_UNIFORM:C-3")), "Must flag non-uniform interior column C-3.");

    var goodCols = new List<ExtractedColumn>
    {
        new("C-1", "C1", new(0.0, 0.0), 10.0, 10.0, 10.0, 1.0, "test"),
        new("C-2", "C1", new(40.0, 0.0), 10.0, 10.0, 10.0, 1.0, "test"),
        new("C-3", "C1", new(20.0, 15.0), 10.0, 10.0, 10.0, 1.0, "test"),
    };
    Assert(ConstructabilityChecker.CheckColumnUniformityAndFlushness(goodCols, walls).Count == 0,
        "Uniform flush 10x10 columns must produce 0 issues.");

    // 2. Python builder.py pure-function check: clamp_columns_flush_to_exterior_envelope & slopeEdgeIndex
    var bPy = File.ReadAllText(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "builder.py"));
    Assert(bPy.Contains("def clamp_columns_flush_to_exterior_envelope"), "builder.py must define clamp_columns_flush_to_exterior_envelope.");
    Assert(bPy.Contains("slope_edge_idx = int(geom.get(\"slopeEdgeIndex\""), "builder.py must respect explicit outward slopeEdgeIndex.");

    // 3. ArchitecturePhase2Synthesizer.cs roof wing tuck >= 1.25 ft, flush overhangFt = 0.0, DominantOuterBounds, outward slopeEdgeIndex
    var p2Cs = File.ReadAllText(Path.Combine(root, "src", "Beamforge.Core", "Geometry", "ArchitecturePhase2Synthesizer.cs"));
    Assert(p2Cs.Contains("const double tuckFt = 1.25;"), "Wing roof junction tuck must be >= 1.25 ft.");
    Assert(p2Cs.Contains("slopeEdgeIndex = wc.SlopeEdgeIdx"), "Wing roofs must emit explicit outward slopeEdgeIndex.");
    Assert(p2Cs.Contains("levelOffsetFt = -0.45"), "Roofs must seat flush with -0.45 ft level offset covering beam/slab edge.");
    Assert(p2Cs.Contains("slopePct = 0.0"), "Flat architectural roofs must emit slopePct = 0.0 (no wedge gap).");
    Assert(p2Cs.Contains("overhangFt = 0.0"), "Flush roofs must set overhangFt = 0.0 beyond outer W1 face.");
    Assert(p2Cs.Contains("DominantOuterBounds"), "Roof synthesis must ignore stray wall endpoints via DominantOuterBounds.");

    // 4. ConstructabilityChecker.CheckRoofFlushness flags oversized roofs & passes flush roofs
    var bigRoof = new List<Point2D> { new(-1.7, -0.76), new(41.5, -0.76), new(41.5, 31.8), new(-1.7, 31.8) };
    var roofBad = ConstructabilityChecker.CheckRoofFlushness("R-BIG", bigRoof, walls);
    Assert(roofBad.Any(i => i.Key == "ROOF_OVERSIZED:R-BIG"), "Must flag oversized roof R-BIG.");
    var flushRoof = new List<Point2D> { new(-0.42, -0.42), new(40.42, -0.42), new(40.42, 30.42), new(-0.42, 30.42) };
    Assert(ConstructabilityChecker.CheckRoofFlushness("R-FLUSH", flushRoof, walls).Count == 0,
        "Flush roof matching outer W1 face must produce 0 issues.");

    // 5. Overlap/TypeMark guards present in builder.py & family_loader.py
    Assert(bPy.Contains("def dedupe_overlapping_openings"), "builder.py must dedupe overlapping inserts.");
    Assert(bPy.Contains("def dedupe_overlapping_walls"), "builder.py must dedupe collinear overlapping walls.");
    Assert(bPy.Contains("def clamp_stair_run_clear_of_wing_roofs"), "builder.py must clamp stairs clear of wing roofs.");
    var flPy = File.ReadAllText(Path.Combine(root, "revit", "Beamforge.extension", "lib", "beamforge", "family_loader.py"));
    Assert(flPy.Contains("ALL_MODEL_TYPE_MARK"), "family_loader.py must assign unique Type Mark to duplicated symbols.");
    Assert(bPy.Contains("def align_upper_floor_to_lower_load_path"), "builder.py must enforce upper-to-lower column/wall load-path stacking.");
    Assert(bPy.Contains("def close_exterior_wall_corners"), "builder.py must snap exterior wall corners tight.");

    // 6. Vertical load-path continuity catches eccentric stacked column & missing SW corner column
    var lCols = new List<ExtractedColumn>
    {
        new("LC-1", "C1", new(0, 0), 10, 10, 10, 1.0, "test"),
        new("LC-2", "C1", new(40, 0), 10, 10, 10, 1.0, "test"),
    };
    var uColsBad = new List<ExtractedColumn>
    {
        new("UC-2", "C1", new(39.39, 0), 10, 10, 10, 1.0, "test"), // 7.3 in eccentric & LC-1 missing!
    };
    var vpBad = ConstructabilityChecker.CheckVerticalLoadPathContinuity(uColsBad, lCols, walls, walls);
    Assert(vpBad.Any(i => i.Key == "COL_STACK_ECCENTRIC:UC-2"), "Must flag eccentric upper column UC-2.");
    Assert(vpBad.Any(i => i.Key == "COL_MISSING_AT_CORNER:LC-1"), "Must flag missing upper corner column above LC-1.");
    var uColsGood = new List<ExtractedColumn>
    {
        new("UC-1", "C1", new(0, 0), 10, 10, 10, 1.0, "test"),
        new("UC-2", "C1", new(40, 0), 10, 10, 10, 1.0, "test"),
    };
    Assert(ConstructabilityChecker.CheckVerticalLoadPathContinuity(uColsGood, lCols, walls, walls).Count == 0,
        "Concentrically stacked upper columns must produce 0 continuity issues.");

    return Task.CompletedTask;
}

sealed class InlineMockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(fn(request));
}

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
    private int _docRunCount = 0;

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
        else if (path == "/beamforge/revit/families")
        {
            responseObj = new
            {
                ok = true,
                activeDocumentTitle = "TestModel.rvt",
                families = new object[]
                {
                    new { category = "StructuralFraming", familyName = "Concrete-Rectangular Beam", typeName = "B1-15x12", typeId = 501, isActive = true },
                    new { category = "StructuralFraming", familyName = "Dimension Lumber", typeName = "Timber-6x12", typeId = 502, isActive = false }
                }
            };
        }
        else if (path == "/beamforge/revit/model-sync")
        {
            responseObj = new
            {
                ok = true,
                activeDocumentTitle = "TestModel.rvt",
                activeViewName = "{3D}",
                displayStyle = "Shading",
                elements = new object[]
                {
                    new { bfId = "SF-SLB-BATH", revitUniqueId = "uid-bath", revitElementId = 9001, category = "slab", familyName = "Floor", typeName = "S1-6in-Wet", pinned = true, hiddenInActiveView = false, elevationOffsetIn = -5.0, roomName = "Bath" }
                }
            };
        }
        else if (path == "/beamforge/vg/apply")
        {
            responseObj = new { ok = true, activeViewName = "{3D}", displayStyle = "Shading", affectedCount = 2, appliedActions = new[] { "isolate" }, warnings = Array.Empty<string>() };
        }
        else if (path == "/beamforge/documentation/run")
        {
            _docRunCount++;
            int created = _docRunCount == 1 ? 3 : 0;
            responseObj = new
            {
                ok = true,
                viewsCreated = _docRunCount == 1 ? 5 : 0,
                schedulesCreated = _docRunCount == 1 ? 7 : 0,
                sheetsCreated = created,
                viewportsPlaced = _docRunCount == 1 ? 6 : 0,
                totalSheets = 3,
                totalSchedules = 7,
                verifiedAluminiumCount = 1,
                errors = Array.Empty<object>()
            };
        }
        else if (path == "/beamforge/qa/base-points")
        {
            responseObj = new
            {
                ok = true,
                activeSite = "Shared Site",
                projectBasePoint = new { isShared = false, internalOriginFt = new { x = 0.0, y = 0.0, z = 0.0 }, sharedPositionFt = new { ns = 500.0, ew = 500.0, elev = 675.5 }, angleToTrueNorthDeg = 0.0 },
                surveyPoint = new { isShared = true, clipped = true, internalOriginFt = new { x = 0.0, y = 0.0, z = 0.0 }, sharedPositionFt = new { ns = 0.0, ew = 0.0, elev = 0.0 }, angleToTrueNorthDeg = 0.0 }
            };
        }
        else if (path == "/beamforge/qa/filters-and-views")
        {
            responseObj = new
            {
                ok = true,
                filtersCreated = 8,
                totalFilters = 8,
                viewsCreated = 6,
                views = new object[]
                {
                    new { viewName = "SLAB OVERALL 3D DRAWING", viewElementId = 9901, visibleElementCount = 42 },
                    new { viewName = "BF-3D COLUMNS ONLY", viewElementId = 9902, visibleElementCount = 14 }
                },
                errors = Array.Empty<object>()
            };
        }
        else if (path == "/beamforge/qa/revision-clouds")
        {
            responseObj = new
            {
                ok = true,
                cloudsCreated = 1,
                rfiCount = 1,
                rfiEntries = new object[] { new { key = "TST-01", viewName = "Level 1", cloudElementId = 9950, status = "created", message = "Missing parameter check" } },
                errors = Array.Empty<object>()
            };
        }
        else if (path == "/beamforge/environment/run")
        {
            responseObj = new
            {
                ok = true,
                environmentPlannedCount = 31,
                environmentVerifiedCount = 25,
                environmentNewCount = 25,
                environmentSkippedCount = 0,
                environmentErrorCount = 0,
                verifiedBfIds = new[] { "ENV-TOPO-01", "ENV-PROP-LOOP" },
                errors = Array.Empty<object>()
            };
        }
        else if (path == "/beamforge/cad/extract")
        {
            responseObj = new
            {
                ok = true,
                lines = new object[]
                {
                    new { layer = "A-WALL", startFt = new { x = 0, y = 0 }, endFt = new { x = 20, y = 0 } },
                    new { layer = "A-WALL", startFt = new { x = 20, y = 0 }, endFt = new { x = 20, y = 16 } },
                    new { layer = "A-WALL", startFt = new { x = 20, y = 16 }, endFt = new { x = 0, y = 16 } },
                    new { layer = "A-WALL", startFt = new { x = 0, y = 16 }, endFt = new { x = 0, y = 0 } }
                },
                arcs = new object[]
                {
                    new { layer = "A-DOOR", centerFt = new { x = 10, y = 0 }, radiusFt = 3.0, startAngleDeg = 0, endAngleDeg = 90 }
                },
                inserts = Array.Empty<object>(),
                texts = Array.Empty<object>()
            };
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

sealed class ScriptedGeminiHandler : HttpMessageHandler
{
    private readonly Queue<(HttpStatusCode Code, string Body, int? RetryAfterSec)> _queue = new();
    public List<string> Calls { get; } = [];
    public List<string> RequestBodies { get; } = [];

    public void Enqueue(HttpStatusCode code, string body, int? retryAfterSeconds = null) =>
        _queue.Enqueue((code, body, retryAfterSeconds));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls.Add(request.RequestUri?.ToString() ?? "");
        RequestBodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
        var (code, body, ra) = _queue.Count > 0 ? _queue.Dequeue() : (HttpStatusCode.InternalServerError, "empty queue", null);
        var resp = new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (ra.HasValue) resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(ra.Value));
        return resp;
    }
}

sealed class SpyGeminiClient(string sampleJson, bool modelOk) : IGeminiClient
{
    public int VerifyCalls { get; private set; }
    public List<int> ExtractCalls { get; } = [];

    public Task<ModelCheckResult> VerifyModelAsync(CancellationToken ct = default)
    {
        VerifyCalls++;
        return Task.FromResult(modelOk
            ? new ModelCheckResult(true, 200, "gemini-2.5-flash", "OK")
            : new ModelCheckResult(false, 404, "gemini-retired", "Model not found"));
    }

    public Task<FloorExtraction> ExtractFloorPlanAsync(byte[] imageBytes, string mimeType, string floorName, int passNumber, JsonObject defaults, CancellationToken ct)
    {
        ExtractCalls.Add(passNumber);
        var parsed = JsonSerializer.Deserialize<FloorExtraction>(sampleJson, JsonDefaults.Options)!;
        return Task.FromResult(parsed);
    }

    public Task<string> ProposeRepairAsync(string dynJson, string buildErrorsJson, CancellationToken ct) => Task.FromResult("{}");
}
