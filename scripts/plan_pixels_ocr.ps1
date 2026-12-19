<#
.SYNOPSIS
  Offline pixel dump + Windows Media OCR helper for Beamforge deterministic CV extraction.
  Zero external dependencies; uses built-in System.Drawing and Windows.Media.Ocr (en-US/en-GB).
#>
param(
    [Parameter(Mandatory = $true)][string]$ImagePath,
    [Parameter(Mandatory = $true)][string]$OutPixelsPath,
    [string]$OutOcrJsonPath = ""
)

$ErrorActionPreference = "Stop"
if (-not (Test-Path -LiteralPath $ImagePath)) {
    throw "Image file not found: $ImagePath"
}

Add-Type -AssemblyName System.Drawing
$resolved = (Resolve-Path -LiteralPath $ImagePath).Path
$bmp = New-Object System.Drawing.Bitmap($resolved)
try {
    $w = $bmp.Width
    $h = $bmp.Height
    $rect = New-Object System.Drawing.Rectangle(0, 0, $w, $h)
    $data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    try {
        $stride = [Math]::Abs($data.Stride)
        $raw = New-Object byte[] ($stride * $h)
        [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $raw, 0, $raw.Length)
    } finally {
        $bmp.UnlockBits($data)
    }

    $outDir = Split-Path -Parent $OutPixelsPath
    if ($outDir -and -not (Test-Path -LiteralPath $outDir)) {
        New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    }

    $fs = [System.IO.File]::Create($OutPixelsPath)
    try {
        $bw = New-Object System.IO.BinaryWriter($fs)
        # Header: magic "BFPX" (4 bytes) + int32 width + int32 height + RGB bytes row-major
        $bw.Write([System.Text.Encoding]::ASCII.GetBytes("BFPX"))
        $bw.Write([int]$w)
        $bw.Write([int]$h)
        $rowBuf = New-Object byte[] ($w * 3)
        for ($y = 0; $y -lt $h; $y++) {
            $srcOff = $y * $stride
            for ($x = 0; $x -lt $w; $x++) {
                $si = $srcOff + ($x * 3)
                $di = $x * 3
                # Format24bppRgb stores BGR in memory
                $rowBuf[$di] = $raw[$si + 2]
                $rowBuf[$di + 1] = $raw[$si + 1]
                $rowBuf[$di + 2] = $raw[$si]
            }
            $bw.Write($rowBuf)
        }
        $bw.Flush()
    } finally {
        $fs.Dispose()
    }
} finally {
    $bmp.Dispose()
}

if ($OutOcrJsonPath) {
    $tokens = @()
    try {
        Add-Type -AssemblyName System.Runtime.WindowsRuntime
        $null = [Windows.Storage.StorageFile, Windows.Storage, ContentType = WindowsRuntime]
        $null = [Windows.Storage.Streams.IRandomAccessStream, Windows.Storage.Streams, ContentType = WindowsRuntime]
        $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType = WindowsRuntime]
        $null = [Windows.Graphics.Imaging.SoftwareBitmap, Windows.Graphics.Imaging, ContentType = WindowsRuntime]
        $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
        $null = [Windows.Media.Ocr.OcrResult, Windows.Foundation, ContentType = WindowsRuntime]

        $asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
            $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
        })[0]
        function Await-WinRT($WinRtTask, $ResultType) {
            $asTask = $asTaskGeneric.MakeGenericMethod($ResultType)
            $netTask = $asTask.Invoke($null, @($WinRtTask))
            $netTask.Wait(-1) | Out-Null
            return $netTask.Result
        }

        $file = Await-WinRT ([Windows.Storage.StorageFile]::GetFileFromPathAsync($resolved)) ([Windows.Storage.StorageFile])
        $stream = Await-WinRT ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
        try {
            $decoder = Await-WinRT ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
            $softBmp = Await-WinRT ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
            $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
            if (-not $engine) {
                $lang = New-Object Windows.Globalization.Language("en-US")
                $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($lang)
            }
            if ($engine) {
                $ocrResult = Await-WinRT ($engine.RecognizeAsync($softBmp)) ([Windows.Media.Ocr.OcrResult])
                foreach ($line in $ocrResult.Lines) {
                    foreach ($word in $line.Words) {
                        $r = $word.BoundingRect
                        $tokens += [ordered]@{
                            text = $word.Text
                            lineText = $line.Text
                            x = [Math]::Round($r.X, 1)
                            y = [Math]::Round($r.Y, 1)
                            width = [Math]::Round($r.Width, 1)
                            height = [Math]::Round($r.Height, 1)
                            confidence = 0.85
                        }
                    }
                }
            }
        } finally {
            $stream.Dispose()
        }
    } catch {
        Write-Warning ("Windows OCR skipped: " + $_.Exception.Message)
    }

    $ocrDir = Split-Path -Parent $OutOcrJsonPath
    if ($ocrDir -and -not (Test-Path -LiteralPath $ocrDir)) {
        New-Item -ItemType Directory -Force -Path $ocrDir | Out-Null
    }
    $json = ConvertTo-Json -InputObject $tokens -Depth 4
    if (-not $json) { $json = "[]" }
    [System.IO.File]::WriteAllText($OutOcrJsonPath, $json, [System.Text.Encoding]::UTF8)
}

Write-Output "BFPX_OK width=$w height=$h pixels=$OutPixelsPath ocr=$OutOcrJsonPath"
