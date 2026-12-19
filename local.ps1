param([switch]$Probe)
$ErrorActionPreference='Stop'
. "$PSScriptRoot/dev.ps1"
if (!$env:SigningKey) { throw 'Set SigningKey first' }
$children=@()
try {
    foreach ($service in 'Capacity','Enrolments') {
        $options=if ($service -eq "Capacity") { @{Environment=@{SigningKey=$null}} } else { @{} }
        $children+=Start-Process dotnet @options -ArgumentList "$service/bin/Debug/net10.0/$service.dll" -WindowStyle Hidden -PassThru -RedirectStandardOutput ".local/$service.log" -RedirectStandardError ".local/$service.err"
    }
    for ($i=0;$i -lt 40;$i++) {
        if ($children.HasExited -contains $true) { throw 'Service stopped. Inspect .local logs' }
        try { Invoke-RestMethod http://127.0.0.1:5101/ready -TimeoutSec 4 | Out-Null; break } catch { Start-Sleep -Milliseconds 400 }
    }
    if ($i -eq 40) { throw 'Readiness timeout' }
    if ($Probe) {
        $headers=@{Authorization="Bearer $(./token.ps1)"}
        Invoke-RestMethod http://127.0.0.1:5101/enrolments -Method Post -Headers $headers -ContentType application/json -Body '{"team":"Team-A","resourceId":"4340-R1","seats":3}' | ConvertTo-Json
    } else { Read-Host 'Ready. Press Enter to stop both services' }
} finally { foreach ($child in $children) { if (!$child.HasExited) { $child.Kill($true); $child.WaitForExit() } } }
