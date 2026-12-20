param(
    [ValidateSet('screenshot', 'critique', 'prompt')]
    [string]$Mode = 'screenshot',
    [string]$TargetProcess = 'Revit',
    [string]$OutPath = '',
    [string]$ImagePath = '',
    [ValidateSet('auto', 'groq', 'zai', 'gemini')]
    [string]$Provider = 'auto',
    [string]$FloorLabel = 'Floor Plan'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$localApp = if ($env:LOCALAPPDATA) { $env:LOCALAPPDATA } else { $HOME }
$captureDir = Join-Path $localApp 'Beamforge\captures'
if (-not (Test-Path $captureDir)) { New-Item -ItemType Directory -Force -Path $captureDir | Out-Null }

function Load-EnvMap {
    $map = @{}
    foreach ($f in @('.env.example', '.env', '.env.local')) {
        $p = Join-Path $repoRoot $f
        if (-not (Test-Path $p)) { continue }
        foreach ($line in (Get-Content $p)) {
            $t = $line.Trim()
            if (-not $t -or $t.StartsWith('#') -or -not $t.Contains('=')) { continue }
            $i = $t.IndexOf('=')
            $k = $t.Substring(0, $i).Trim()
            $v = $t.Substring($i + 1).Trim().Trim('"').Trim("'")
            if ($v) { $map[$k] = $v }
        }
    }
    return $map
}

function Capture-ScreenOrWindow {
    param([string]$ProcName, [string]$DestPath)
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing

    $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $usedWindow = $false
    if ($ProcName) {
        $proc = Get-Process -Name $ProcName -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne [IntPtr]::Zero } | Select-Object -First 1
        if ($proc) {
            try {
                Add-Type -Namespace BfWin32 -Name Native -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
'@ -ErrorAction SilentlyContinue
                [void][BfWin32.Native]::SetForegroundWindow($proc.MainWindowHandle)
                Start-Sleep -Milliseconds 180
                $r = New-Object BfWin32.Native+RECT
                if ([BfWin32.Native]::GetWindowRect($proc.MainWindowHandle, [ref]$r)) {
                    $w = $r.Right - $r.Left
                    $h = $r.Bottom - $r.Top
                    if ($w -gt 100 -and $h -gt 100) {
                        $bounds = New-Object System.Drawing.Rectangle($r.Left, $r.Top, $w, $h)
                        $usedWindow = $true
                    }
                }
            } catch {}
        }
    }

    $bmp = New-Object System.Drawing.Bitmap($bounds.Width, $bounds.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
    $g.Dispose()
    $bmp.Save($DestPath, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Output "SAVED=$DestPath (window=$usedWindow, $($bounds.Width)x$($bounds.Height))"
}

if ($Mode -eq 'screenshot') {
    if (-not $OutPath) {
        $ts = Get-Date -Format 'yyyyMMdd-HHmmss'
        $OutPath = Join-Path $captureDir "beamforge-$ts.png"
    }
    Capture-ScreenOrWindow -ProcName $TargetProcess -DestPath $OutPath
    exit 0
}

if ($Mode -eq 'prompt') {
    # Explicit human-in-the-loop confirmation popup (never bypasses destructive confirmation rules)
    Add-Type -AssemblyName System.Windows.Forms
    $msg = "Beamforge Playtest Confirmation ($FloorLabel)`r`n`r`n" +
           "YES = Approve Overlay & Proceed to Think & Build in Revit`r`n" +
           "NO  = Stop without modifying Revit`r`n`r`n" +
           "Note: Always inspect the aligned overlay and verify zero missing walls or overhanging beams before clicking YES."
    $res = [System.Windows.Forms.MessageBox]::Show($msg, 'Beamforge — Approve & Build Gate', [System.Windows.Forms.MessageBoxButtons]::YesNo, [System.Windows.Forms.MessageBoxIcon]::Question)
    if ($res -eq [System.Windows.Forms.DialogResult]::Yes) {
        Write-Output 'USER_DECISION=APPROVE_AND_BUILD'
        exit 0
    }
    Write-Output 'USER_DECISION=CANCELLED'
    exit 2
}

if ($Mode -eq 'critique') {
    if (-not $ImagePath -or -not (Test-Path $ImagePath)) {
        throw "Provide a valid -ImagePath for critique mode."
    }
    $envMap = Load-EnvMap
    $pick = $Provider
    if ($pick -eq 'auto') {
        if ($envMap['GROQ_API_KEY']) { $pick = 'groq' }
        elseif ($envMap['ZAI_API_KEY']) { $pick = 'zai' }
        elseif ($envMap['GEMINI_API_KEY']) { $pick = 'gemini' }
        else { throw 'No online vision provider key configured in .env / .env.local.' }
    }

    $ext = [System.IO.Path]::GetExtension($ImagePath).TrimStart('.').ToLowerInvariant()
    $mime = if ($ext -eq 'jpg' -or $ext -eq 'jpeg') { 'image/jpeg' } else { 'image/png' }
    $b64 = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($ImagePath))
    $promptText = "You are a Revit 2024 structural BIM QA reviewer inspecting '$FloorLabel'. " +
                  "Check strictly for: (1) beam/slab overlap, (2) overhanging beams with no wall below, " +
                  "(3) disconnected/floating walls or beams, (4) missing interior walls or doors, " +
                  "(5) column alignment vs wall junctions. Respond concisely in JSON: " +
                  "{ok, issues:[{category,severity,location,fix}], summary}."

    if ($pick -eq 'gemini') {
        $gm = $envMap['GEMINI_MODEL']
        $gb = $envMap['GEMINI_API_BASE_URL'].TrimEnd('/')
        $body = @{
            contents = @(@{ parts = @(
                @{ text = $promptText },
                @{ inlineData = @{ mimeType = $mime; data = $b64 } }
            )})
            generationConfig = @{ temperature = 0; responseMimeType = 'application/json' }
        } | ConvertTo-Json -Depth 10
        $resp = Invoke-RestMethod -Uri "$gb/v1beta/models/${gm}:generateContent?key=$($envMap['GEMINI_API_KEY'])" `
            -Method Post -ContentType 'application/json' -Body $body -TimeoutSec 60
        $crit = $resp.candidates[0].content.parts[0].text
    } else {
        $base = if ($pick -eq 'groq') { $envMap['GROQ_API_BASE_URL'] } else { $envMap['ZAI_API_BASE_URL'] }
        $key = if ($pick -eq 'groq') { $envMap['GROQ_API_KEY'] } else { $envMap['ZAI_API_KEY'] }
        $model = if ($pick -eq 'groq') { $envMap['GROQ_MODEL'] } else { $envMap['ZAI_MODEL'] }
        $body = @{
            model = $model
            temperature = 0
            response_format = @{ type = 'json_object' }
            messages = @(@{ role = 'user'; content = @(
                @{ type = 'text'; text = $promptText },
                @{ type = 'image_url'; image_url = @{ url = "data:$mime;base64,$b64" } }
            )})
        } | ConvertTo-Json -Depth 10
        $resp = Invoke-RestMethod -Uri "$($base.TrimEnd('/'))/chat/completions" -Method Post `
            -Headers @{ Authorization = "Bearer $key" } -ContentType 'application/json' -Body $body -TimeoutSec 60
        $crit = $resp.choices[0].message.content
    }

    $logDir = Join-Path $localApp 'Beamforge\training'
    if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Force -Path $logDir | Out-Null }
    $entry = @{
        timestampUtc = (Get-Date).ToUniversalTime().ToString('o')
        provider = $pick
        floor = $FloorLabel
        imageFile = [System.IO.Path]::GetFileName($ImagePath)
        critique = $crit
    } | ConvertTo-Json -Compress
    Add-Content -Path (Join-Path $logDir 'visual-critique.jsonl') -Value $entry
    Write-Output $crit
}
