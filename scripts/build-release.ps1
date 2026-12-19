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

# Copy runtime payload
Copy-Item -Recurse -Force (Join-Path $Root "config") (Join-Path $OutputDir "app\config")
Copy-Item -Recurse -Force (Join-Path $Root "migrations") (Join-Path $OutputDir "app\migrations")
Copy-Item -Recurse -Force (Join-Path $Root "contracts") (Join-Path $OutputDir "app\contracts")
Copy-Item -Recurse -Force (Join-Path $Root "assets") (Join-Path $OutputDir "app\assets")
Copy-Item -Recurse -Force (Join-Path $Root "revit") (Join-Path $OutputDir "app\revit")
Copy-Item -Force (Join-Path $Root ".env.example") (Join-Path $OutputDir "app\.env.example")
Copy-Item -Force (Join-Path $Root "LICENSE") (Join-Path $OutputDir "app\LICENSE")

# Optional Authenticode signing from .env / environment
$certPath = $env:CODE_SIGN_CERT_PATH
$certPass = $env:CODE_SIGN_CERT_PASSWORD
$tsUrl = $env:CODE_SIGN_TIMESTAMP_URL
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
        Write-Host "Signed $setupExe"
    }
}

Write-Host "Release output ready at $OutputDir"
