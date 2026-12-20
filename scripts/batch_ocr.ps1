<#
.SYNOPSIS
  Fast single-process offline Windows Media OCR across multiple rendered PDF page PNGs.
  Zero external dependencies, zero downloads, zero API cost.
  Outputs JSON array: [{ "path": "...", "text": "...", "lineCount": N }]
#>
param(
    [Parameter(Mandatory = $true)][string]$ImagesListJson,
    [Parameter(Mandatory = $true)][string]$OutJsonPath
)

$ErrorActionPreference = "Stop"
if (-not (Test-Path -LiteralPath $ImagesListJson)) {
    throw "Images list JSON not found: $ImagesListJson"
}
$rawJson = Get-Content -LiteralPath $ImagesListJson -Raw -Encoding UTF8
$paths = @()
if (-not [string]::IsNullOrWhiteSpace($rawJson)) {
    $parsed = $rawJson | ConvertFrom-Json
    if ($parsed -is [System.Array]) { $paths = $parsed }
    elseif ($null -ne $parsed) { $paths = @($parsed) }
}
$results = @()

try {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $null = [Windows.Storage.StorageFile, Windows.Storage, ContentType = WindowsRuntime]
    $null = [Windows.Storage.Streams.IRandomAccessStream, Windows.Storage.Streams, ContentType = WindowsRuntime]
    $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType = WindowsRuntime]
    $null = [Windows.Graphics.Imaging.SoftwareBitmap, Windows.Graphics.Imaging, ContentType = WindowsRuntime]
    $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
    $null = [Windows.Media.Ocr.OcrResult, Windows.Foundation, ContentType = WindowsRuntime]
    $null = [Windows.Globalization.Language, Windows.Foundation, ContentType = WindowsRuntime]

    $asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
        $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
    })[0]
    function Await-WinRT($WinRtTask, $ResultType) {
        $asTask = $asTaskGeneric.MakeGenericMethod($ResultType)
        $netTask = $asTask.Invoke($null, @($WinRtTask))
        $netTask.Wait(-1) | Out-Null
        return $netTask.Result
    }

    $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
    if (-not $engine) {
        $lang = New-Object Windows.Globalization.Language("en-US")
        $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($lang)
    }

    foreach ($p in $paths) {
        $text = ""
        $lc = 0
        if ($engine -and $p -and (Test-Path -LiteralPath $p)) {
            try {
                $resolved = (Resolve-Path -LiteralPath $p).Path
                $file = Await-WinRT ([Windows.Storage.StorageFile]::GetFileFromPathAsync($resolved)) ([Windows.Storage.StorageFile])
                $stream = Await-WinRT ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
                try {
                    $decoder = Await-WinRT ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
                    $softBmp = Await-WinRT ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
                    $ocrResult = Await-WinRT ($engine.RecognizeAsync($softBmp)) ([Windows.Media.Ocr.OcrResult])
                    $lines = @()
                    foreach ($line in $ocrResult.Lines) {
                        if ($line.Text) { $lines += $line.Text }
                    }
                    $lc = $lines.Count
                    $text = ($lines -join "`n")
                } finally {
                    $stream.Dispose()
                }
            } catch {
                $text = ""
            }
        }
        $results += [ordered]@{
            path = [string]$p
            text = $text
            lineCount = $lc
        }
    }
} catch {
    Write-Warning ("Batch Windows OCR skipped: " + $_.Exception.Message)
}

$outDir = Split-Path -Parent $OutJsonPath
if ($outDir -and -not (Test-Path -LiteralPath $outDir)) {
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
}
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$json = ConvertTo-Json -InputObject @($results) -Depth 4
if (-not $json) { $json = "[]" }
[System.IO.File]::WriteAllText($OutJsonPath, $json, $utf8NoBom)
Write-Output ("BATCH_OCR_OK count=" + $results.Count)
