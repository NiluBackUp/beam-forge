param(
    [switch]$Repair,
    [switch]$SkipFullTests
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
Push-Location $Root
try {
    # 1. Scoped sandbox-safe .NET environment for offline/repeatable builds & tests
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

        Write-Host "[1/5] Building Beamforge.Tests..."
        dotnet build (Join-Path $Root "tests\Beamforge.Tests\Beamforge.Tests.csproj") --no-restore -m:1 --disable-build-servers -p:RestoreConfigFile="$nugetCfg" | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Debug build failed with exit code $LASTEXITCODE" }

        $testExe = Join-Path $Root "tests\Beamforge.Tests\bin\Debug\net8.0-windows\Beamforge.Tests.exe"

        Write-Host "[2/5] Training local decision corpus..."
        & $testExe --train-corpus | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Corpus training failed with exit code $LASTEXITCODE" }

        Write-Host "[3/5] Running multi-project synthetic benchmark..."
        & $testExe --bench --multi | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Synthetic benchmark failed with exit code $LASTEXITCODE" }

        Write-Host "[4/5] Running real Ground Floor CV proof..."
        & $testExe --cv-proof | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "CV proof failed with exit code $LASTEXITCODE" }

        if (-not $SkipFullTests) {
            Write-Host "[5/5] Running full Beamforge test suite..."
            & $testExe | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "Full test suite failed with exit code $LASTEXITCODE" }
        }
    } finally {
        foreach ($k in $prev.Keys) {
            if ($null -eq $prev[$k]) { Remove-Item "Env:$k" -ErrorAction SilentlyContinue }
            else { Set-Item "Env:$k" $prev[$k] }
        }
    }

    if ($Repair) {
        $revit = Get-Process -Name "Revit" -ErrorAction SilentlyContinue
        if ($revit) {
            throw "Revit 2024 is running (PID $($revit.Id -join ',')). Close Revit before running -Repair."
        }

        Write-Host "[Repair 1/4] Running release build..."
        & (Join-Path $Root "scripts\build-release.ps1")
        if ($LASTEXITCODE -ne 0) { throw "build-release.ps1 failed with exit code $LASTEXITCODE" }

        Write-Host "[Repair 2/4] Stopping old Beamforge processes & running silent repair..."
        Get-Process -Name "Beamforge.Backend","Beamforge" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 800

        $setupExe = Join-Path $Root "dist\beamforge-win-x64\BeamforgeSetup.exe"
        $proc = Start-Process -FilePath $setupExe -ArgumentList "--repair","--silent" -Wait -PassThru -NoNewWindow
        if ($proc.ExitCode -ne 0) { throw "BeamforgeSetup.exe --repair --silent failed with exit code $($proc.ExitCode)" }

        Write-Host "[Repair 3/4] Verifying SHA-256 & timestamp parity across DLLs and pyRevit extension..."
        $inst = Join-Path $env:LOCALAPPDATA "Programs\Beamforge"
        $pairs = @(
            @("dist\beamforge-win-x64\app\Beamforge.Core.dll", "Beamforge.Core.dll"),
            @("dist\beamforge-win-x64\app\Beamforge.Backend.dll", "Beamforge.Backend.dll"),
            @("dist\beamforge-win-x64\app\Beamforge.dll", "Beamforge.dll"),
            @("docs\guides\guide.md", "docs\guides\guide.md"),
            @("config\phase-rules.json", "config\phase-rules.json"),
            @("config\public-apis.json", "config\public-apis.json")
        )
        # Include every .py file in revit\Beamforge.extension so no new module (e.g. wizard_ui.py) is ever skipped.
        $extRoot = Join-Path $Root "revit\Beamforge.extension"
        Get-ChildItem -Path $extRoot -Recurse -Filter "*.py" -File | ForEach-Object {
            $rel = $_.FullName.Substring($Root.Length + 1)
            $pairs += ,@($rel, $rel)
        }
        $allOk = $true
        foreach ($pair in $pairs) {
            $src = Join-Path $Root $pair[0]
            $dst = Join-Path $inst $pair[1]
            if ((Test-Path $src) -and (Test-Path $dst)) {
                $h1 = (Get-FileHash $src -Algorithm SHA256).Hash.Substring(0, 12)
                $h2 = (Get-FileHash $dst -Algorithm SHA256).Hash.Substring(0, 12)
                $t1 = (Get-Item $src).LastWriteTimeUtc
                $t2 = (Get-Item $dst).LastWriteTimeUtc
                $hashOk = ($h1 -eq $h2)
                $timeOk = ($t2.AddSeconds(2) -ge $t1)
                $ok = ($hashOk -and $timeOk)
                if (-not $ok) { $allOk = $false }
                Write-Host ("PARITY {0} ok={1} hash={2} srcUtc={3} dstUtc={4}" -f $pair[1], $ok, $h2, $t1.ToString("yyyy-MM-ddTHH:mm:ssZ"), $t2.ToString("yyyy-MM-ddTHH:mm:ssZ"))
            } else {
                $allOk = $false
                Write-Host ("PARITY {0} MISSING (srcExists={1} dstExists={2})" -f $pair[1], (Test-Path $src), (Test-Path $dst))
            }
        }
        if (-not $allOk) { throw "SHA-256 / timestamp parity check failed after repair install." }
        Write-Host "ALL_PARITY_OK=True"

        Write-Host "[Repair 4/4] Starting Beamforge.Backend.exe & checking health..."
        $beExe = Join-Path $inst "Beamforge.Backend.exe"
        $bp = Start-Process -FilePath $beExe -WorkingDirectory $inst -WindowStyle Hidden -PassThru
        $health = $null
        for ($i = 0; $i -lt 20; $i++) {
            try {
                $health = Invoke-RestMethod -Uri "http://127.0.0.1:8765/api/health" -TimeoutSec 3
                break
            } catch {
                Start-Sleep -Milliseconds 750
            }
        }
        if (-not $health) { throw "Beamforge.Backend.exe did not respond on /api/health." }
        Write-Host ("BACKEND_STARTED_PID={0} status={1} families={2}/{3} gemini={4}" -f $bp.Id, $health.status, $health.families.valid, $health.families.total, $health.hasGeminiApiKey)
    }
} finally {
    Pop-Location
}
