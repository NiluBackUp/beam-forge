param([string]$Path)
$j = Get-Content -Path $Path -Raw | ConvertFrom-Json
Write-Host "status=$($j.buildRun.status) runId=$($j.buildRun.id)"
$br = $j.bridgeResponse
if ($null -ne $br) {
    Write-Host "bridge ok=$($br.ok) outcomes=$($br.outcomes.Count) errors=$($br.errors.Count)"
    $br.outcomes | Group-Object status | ForEach-Object { Write-Host ("outcome status {0} = {1}" -f $_.Name, $_.Count) }
    if ($br.errors) {
        Write-Host "--- errors (first 25) ---"
        $br.errors | Select-Object -First 25 | ForEach-Object { Write-Host ("bfId={0} code={1} group={2} msg={3}" -f $_.bfId, $_.bfCode, $_.group, $_.message) }
    }
} else {
    Write-Host "no bridgeResponse"
}
