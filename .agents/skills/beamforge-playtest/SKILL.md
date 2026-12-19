---
name: beamforge-playtest
description: >-
  Run Beamforge builds, automated tests, ground-floor overlay pixel-projection
  verification, Revit 2024 install checks, and secret-safe GitHub pushes on
  Windows. Use when building, testing, playtesting a floor plan, diagnosing old
  Build Runs errors, or pushing changes (only when explicitly asked).
---

# Beamforge Build, Playtest & Push Runbook

## 1. Build & Test (Sandbox-Safe .NET 8, Scoped Env Overrides)
Windows PowerShell 5.1 (.NET Framework 4.8) cannot load .NET 8 `Beamforge.Core.dll` directly via `Add-Type`. Always run validation inside `Beamforge.Tests.exe`, and scope sandbox environment overrides inside a child process (or save/restore them in `try`/`finally`):

```powershell
$dn = Join-Path $env:TEMP "bf-dotnet"
New-Item -ItemType Directory -Force -Path (Join-Path $dn "appdata"), (Join-Path $dn "local"), (Join-Path $dn "home") | Out-Null
$nugetCfg = Join-Path $dn "NuGet.Config"
if (-not (Test-Path $nugetCfg)) {
  Set-Content -Path $nugetCfg -Value '<?xml version="1.0" encoding="utf-8"?><configuration><packageSources><clear /></packageSources></configuration>'
}

$prev = @{
  APPDATA = $env:APPDATA
  LOCALAPPDATA = $env:LOCALAPPDATA
  USERPROFILE = $env:USERPROFILE
  DOTNET_CLI_HOME = $env:DOTNET_CLI_HOME
  DOTNET_SKIP_FIRST_TIME_EXPERIENCE = $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE
  DOTNET_NOLOGO = $env:DOTNET_NOLOGO
}
try {
  $env:APPDATA = Join-Path $dn "appdata"
  $env:LOCALAPPDATA = Join-Path $dn "local"
  $env:USERPROFILE = Join-Path $dn "home"
  $env:DOTNET_CLI_HOME = Join-Path $dn "home"
  $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"
  $env:DOTNET_NOLOGO = "1"
  dotnet build "Beamforge.sln" --no-restore -m:1 --disable-build-servers -p:RestoreConfigFile="$nugetCfg"
  if ($LASTEXITCODE -eq 0) {
    & ".\tests\Beamforge.Tests\bin\Debug\net8.0-windows\Beamforge.Tests.exe"
  }
} finally {
  foreach ($k in $prev.Keys) {
    if ($null -eq $prev[$k]) { Remove-Item "Env:$k" -ErrorAction SilentlyContinue }
    else { Set-Item "Env:$k" $prev[$k] }
  }
}
```

- Test 07 (`Installer`) checks that Revit 2024 is closed. If `Revit.exe` is running, report Test 07 as **blocked (Revit 2024 running)**, not failed. Never close Revit or run `BeamforgeSetup.exe --repair` unless the user explicitly asks in that session.

## 2. Diagnose Reported Build Runs Errors
Before editing code for a reported screenshot error:
1. Compare the `build_runs` timestamp (UTC) in the screenshot against the `LastWriteTime` of `dist\beamforge-win-x64\BeamforgeSetup.exe` and `%LOCALAPPDATA%\Programs\Beamforge\revit\Beamforge.extension\lib\beamforge\*.py`.
2. Verify SHA-256 parity between repo `revit\Beamforge.extension\lib\beamforge\family_loader.py`, `builder.py`, `config\families.json` and the installed copy under `%LOCALAPPDATA%\Programs\Beamforge`.
3. Verify `REVIT_LIBRARY_DIR` resolves `.rfa` files with matching SHA-256 against `%LOCALAPPDATA%\Beamforge\family-cache`.

## 3. Ground Floor Playtest Loop
1. Run extraction + overlay transform (`worldFt = (imagePx - originPx) / pixelsPerFoot`) against `tests/fixtures/ground-floor-plan.jpg` and `tests/fixtures/ground-floor-plan.expected.json`.
2. Project wall centrelines back to image pixels and render an overlay PNG; inspect visually with `read_file`.
3. Compare output vs fixture: record matched, missed, extra elements, and max coordinate error (inches).
4. Verify the full build sequence: `W1` + `C1` → verify gate → `W2`, `B1`, `S1`, `F1`, stair → read-back re-verification vs approved extraction.
5. Append every mistake, root cause, and rule fix to `lessons-learned.md`. Never alter the fixture to hide bugs.

## 4. Secret-Safe Git Push (Only When Explicitly Asked)
1. Resolve `$git` from `PATH` or GitHub Desktop's bundled copy under `%LOCALAPPDATA%\GitHubDesktop\app-*\resources\app\git\cmd\git.exe`.
2. Check `git status -s` and ensure no `.env`, `*.pfx`, `*.db`, blobs, `gemini-context/`, or `dist/` files are staged.
3. Run a secret scan across staged diffs that **excludes this skill file**, constructs patterns from fragments (so it never flags itself), reports **file and line number only** (never prints the matched value), and **stops the push** on any hit:
   ```powershell
   $gitCmd = Get-Command git -ErrorAction SilentlyContinue
   if ($gitCmd) {
     $git = $gitCmd.Source
   } else {
     $git = Get-ChildItem (Join-Path $env:LOCALAPPDATA "GitHubDesktop") -Recurse -Filter "git.exe" -ErrorAction SilentlyContinue |
       Where-Object { $_.FullName -like "*\cmd\git.exe" } |
       Select-Object -First 1 -ExpandProperty FullName
   }
   if (-not $git) { Write-Error "git.exe not found."; exit 1 }

   $p1 = "AI" + "za"
   $p2 = "AQ\." + "Ab8"
   $p3 = "BEGIN " + "PRIVATE"
   $p4 = "PASS" + "WORD=[^\s]"
   $p5 = "TOK" + "EN=[0-9a-fA-F]{16}"
   $patterns = ($p1, $p2, $p3, $p4, $p5) -join "|"

   $hits = @()
   $curFile = ""
   $lineNo = 0
   $diffLines = & $git diff --cached -U0 -- ":(exclude).agents/skills/beamforge-playtest/SKILL.md"
   foreach ($line in $diffLines) {
     if ($line -match '^\+\+\+ b/(.+)$') { $curFile = $Matches[1]; $lineNo = 0 }
     elseif ($line -match '^@@ .* \+(\d+)') { $lineNo = [int]$Matches[1] - 1 }
     elseif ($line -match '^\+' -and $line -notmatch '^\+\+\+') {
       $lineNo++
       if ($line -match $patterns) { $hits += "${curFile}:${lineNo}" }
     }
   }
   if ($hits.Count -gt 0) {
     Write-Error ("Secret scan stopped push. Matches at: " + ($hits -join ", "))
     exit 1
   }
   ```
4. Only after the scan passes cleanly and the user explicitly requested commit/push in that session, commit logically and push to `origin main`.
