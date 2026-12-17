$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$settings = Get-Content (Join-Path $root 'appsettings.json') -Raw | ConvertFrom-Json
$port = 15098
$log = Join-Path ([System.IO.Path]::GetTempPath()) ("vending-integration-" + [guid]::NewGuid().ToString('N') + '.log')
$env:ASPNETCORE_ENVIRONMENT = 'Production'
$env:LocalApi__ListenUrl = "http://127.0.0.1:$port"
$env:LocalApi__CreditLogPath = $log
$env:Qibixx__SimulationMode = 'true'
$api = $null

try {
    $api = Start-Process -FilePath 'dotnet' -ArgumentList @('run', '--configuration', 'Release', '--no-build', '--project', 'ApiLocalCommand.csproj') `
        -WorkingDirectory $root -PassThru -NoNewWindow `
        -RedirectStandardOutput (Join-Path $env:TEMP 'api-local-command-test.out') `
        -RedirectStandardError (Join-Path $env:TEMP 'api-local-command-test.err')

    $ready = $false
    for ($i = 0; $i -lt 40; $i++) {
        if ($api.HasExited) { throw 'La API terminó antes de iniciar. Revisa la salida del proceso.' }
        try {
            $health = Invoke-RestMethod "http://127.0.0.1:$port/health" -TimeoutSec 2
            if ($health.status -eq 'running') { $ready = $true; break }
        } catch { Start-Sleep -Milliseconds 500 }
    }
    if (-not $ready) { throw 'La API no respondió en /health.' }

    $credential = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("$($settings.LocalApi.Username):$($settings.LocalApi.Password)"))
    $headers = @{ Authorization = "Basic $credential"; 'Idempotency-Key' = 'integration-credit-001' }
    $body = @{ bank = 'ALTOKE'; user = 'INTEGRATION'; amount = 1.00; transactionId = 'integration-credit-001' } | ConvertTo-Json
    $first = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$port/api/credits" -Headers $headers -ContentType 'application/json' -Body $body
    if ($first.status -ne 'OK' -or -not $first.simulated -or $first.duplicate) { throw 'La primera solicitud no tuvo el resultado simulado esperado.' }

    $second = Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$port/api/credits" -Headers $headers -ContentType 'application/json' -Body $body
    if ($second.status -ne 'OK' -or -not $second.duplicate) { throw 'La retransmisión no se reconoció como duplicada.' }

    $badAuth = $false
    try { Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$port/api/credits" -Headers @{ Authorization = 'Basic invalid' } -ContentType 'application/json' -Body $body | Out-Null }
    catch { if ($_.Exception.Response.StatusCode.value__ -eq 401) { $badAuth = $true } else { throw } }
    if (-not $badAuth) { throw 'La API no rechazó la autenticación incorrecta.' }

    $badAmount = $false
    $invalidBody = @{ bank = 'ALTOKE'; user = 'INTEGRATION'; amount = 0; transactionId = 'integration-credit-invalid' } | ConvertTo-Json
    $invalidHeaders = @{ Authorization = "Basic $credential"; 'Idempotency-Key' = 'integration-credit-invalid' }
    try { Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$port/api/credits" -Headers $invalidHeaders -ContentType 'application/json' -Body $invalidBody | Out-Null }
    catch { if ($_.Exception.Response.StatusCode.value__ -eq 400) { $badAmount = $true } else { throw } }
    if (-not $badAmount) { throw 'La API no rechazó un monto cero.' }

    $lines = @(Get-Content -Path $log)
    $fields = if ($lines.Count -gt 0) { $lines[0].TrimStart([char]0xFEFF).Split('|') } else { @() }
    if ($lines.Count -ne 1 -or $fields.Count -ne 8 -or $fields[5] -ne 'OK') {
        throw "El log debe tener una fila en estado OK; filas=$($lines.Count), estado=$($fields[5])."
    }
    Write-Host 'Integración API aprobada: health, auth, validación, modo simulado e idempotencia.'
}
finally {
    if ($api -and -not $api.HasExited) { Stop-Process -Id $api.Id -Force }
    Remove-Item Env:LocalApi__ListenUrl -ErrorAction SilentlyContinue
    Remove-Item Env:LocalApi__CreditLogPath -ErrorAction SilentlyContinue
    Remove-Item Env:Qibixx__SimulationMode -ErrorAction SilentlyContinue
}
