param([string]$Path)
$j = Get-Content -Path $Path -Raw | ConvertFrom-Json
$br = $j.bridgeResponse
Write-Host "status=$($j.buildRun.status) ok=$($br.ok) outcomes=$($br.outcomes.Count) errors=$($br.errors.Count)"
Write-Host "--- outcome bfIds ---"
$br.outcomes | ForEach-Object { Write-Host ("{0} | {1} | {2}" -f $_.bfId, $_.bfCode, $_.status) }
Write-Host "--- all errors ---"
$br.errors | ForEach-Object { Write-Host ("bfId={0} code={1} group={2} msg={3}" -f $_.bfId, $_.bfCode, $_.group, $_.message) }
Write-Host "--- extra response fields ---"
$br.PSObject.Properties | Where-Object { $_.Name -notin @('outcomes','errors') } | ForEach-Object { Write-Host ("{0}={1}" -f $_.Name, ($_.Value | ConvertTo-Json -Compress -Depth 3)) }
