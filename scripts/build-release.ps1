param(
    [string]$Configuration = "Release",
    [string]$OutputDir = ""
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $Root "dist\beamforge-win-x64"
}

Write-Host "Building Beamforge ($Configuration)..."
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

# Ensure generated assets exist
dotnet build (Join-Path $Root "tools\AssetGen\AssetGen.csproj") -c $Configuration
& (Join-Path $Root "tools\AssetGen\bin\$Configuration\net8.0-windows\AssetGen.exe") $Root

# Publish Backend, Desktop, and Installer
dotnet publish (Join-Path $Root "src\Beamforge.Backend\Beamforge.Backend.csproj") -c $Configuration -o (Join-Path $OutputDir "app")
dotnet publish (Join-Path $Root "src\Beamforge.Desktop\Beamforge.Desktop.csproj") -c $Configuration -o (Join-Path $OutputDir "app")
dotnet publish (Join-Path $Root "src\Beamforge.Installer\Beamforge.Installer.csproj") -c $Configuration -o $OutputDir

# Copy runtime payload cleanly (avoid PowerShell nesting into existing folders)
foreach ($folder in @("config", "migrations", "contracts", "assets", "revit", "scripts")) {
    $dstFolder = Join-Path $OutputDir "app\$folder"
    if (Test-Path $dstFolder) {
        Remove-Item -Recurse -Force $dstFolder
    }
    Copy-Item -Recurse -Force (Join-Path $Root $folder) $dstFolder
}
# Ship read-only sample-family-catalogue.json so installed CSM Library auto-seeds 82 families
$catSrc = Join-Path $Root "docs\context\sample-family-catalogue.json"
if (Test-Path $catSrc) {
    $catDstDir = Join-Path $OutputDir "app\docs\context"
    New-Item -ItemType Directory -Force -Path $catDstDir | Out-Null
    Copy-Item -Force $catSrc (Join-Path $catDstDir "sample-family-catalogue.json")
}
# Ship portable autonomous guide.md (generalized rules only, zero PDF-specific knowledge)
$guidesSrc = Join-Path $Root "docs\guides"
if (Test-Path $guidesSrc) {
    $guidesDst = Join-Path $OutputDir "app\docs\guides"
    if (Test-Path $guidesDst) { Remove-Item -Recurse -Force $guidesDst }
    Copy-Item -Recurse -Force $guidesSrc $guidesDst
}
Copy-Item -Force (Join-Path $Root ".env.example") (Join-Path $OutputDir "app\.env.example")
Copy-Item -Force (Join-Path $Root "LICENSE") (Join-Path $OutputDir "app\LICENSE")

# Optional Authenticode signing from process environment or local .env
$envFile = Join-Path $Root ".env"
$dotEnv = @{}
if (Test-Path $envFile) {
    foreach ($rawLine in Get-Content $envFile) {
        $line = $rawLine.Trim()
        if ([string]::IsNullOrEmpty($line) -or $line.StartsWith("#")) { continue }
        $eq = $line.IndexOf("=")
        if ($eq -le 0) { continue }
        $k = $line.Substring(0, $eq).Trim()
        $v = $line.Substring($eq + 1).Trim()
        if (($v.StartsWith('"') -and $v.EndsWith('"') -and $v.Length -ge 2) -or
            ($v.StartsWith("'") -and $v.EndsWith("'") -and $v.Length -ge 2)) {
            $v = $v.Substring(1, $v.Length - 2)
        }
        $dotEnv[$k] = $v
    }
}

function Get-BuildSetting([string]$name) {
    $fromEnv = [Environment]::GetEnvironmentVariable($name)
    if (-not [string]::IsNullOrWhiteSpace($fromEnv)) { return $fromEnv }
    if ($dotEnv.ContainsKey($name)) { return $dotEnv[$name] }
    return ""
}

$certPath = Get-BuildSetting "CODE_SIGN_CERT_PATH"
$certPass = Get-BuildSetting "CODE_SIGN_CERT_PASSWORD"
$tsUrl = Get-BuildSetting "CODE_SIGN_TIMESTAMP_URL"
if (-not [string]::IsNullOrWhiteSpace($certPath) -and (Test-Path $certPath)) {
    $signtool = Get-ChildItem "C:\Program Files (x86)\Windows Kits\10\bin" -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match "x64" } | Select-Object -First 1
    if ($signtool) {
        $setupExe = Join-Path $OutputDir "BeamforgeSetup.exe"
        $signArgs = @("sign", "/f", $certPath, "/fd", "SHA256")
        if ($certPass) { $signArgs += @("/p", $certPass) }
        if ($tsUrl) { $signArgs += @("/tr", $tsUrl, "/td", "SHA256") }
        $signArgs += $setupExe
        & $signtool.FullName @signArgs
        if ($LASTEXITCODE -ne 0) { throw "signtool failed with exit code $LASTEXITCODE" }
        Write-Host "Signed $setupExe"
    } else {
        Write-Warning "CODE_SIGN_CERT_PATH is set, but signtool.exe was not found under Windows Kits 10."
    }
}

# Verify packaged Release output contains critical DLLs and pyRevit wizard files
foreach ($req in @(
    "app\Beamforge.Core.dll",
    "app\Beamforge.Backend.dll",
    "app\Beamforge.dll",
    "app\revit\Beamforge.extension\startup.py",
    "app\revit\Beamforge.extension\lib\beamforge\panel_ui.py",
    "app\revit\Beamforge.extension\lib\beamforge\wizard_ui.py"
)) {
    $reqPath = Join-Path $OutputDir $req
    if (-not (Test-Path $reqPath)) {
        throw "Release output missing required file: $reqPath"
    }
}

Write-Host "Release output ready at $OutputDir"
