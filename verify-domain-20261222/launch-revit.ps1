$revit = "D:\revit 2024 product\Revit 2024\Revit.exe"
$template = "D:\revit contents\Templates\English-Imperial\Default-Multi-discipline.rte"
Start-Process -FilePath $revit -ArgumentList @("`"$template`"")
Write-Host "LAUNCHED $revit $template"
