param([ValidateSet('admin-cert','erp-cert','admin-review','erp-review','company-cert')][string]$StackId = 'admin-cert')
$ErrorActionPreference = 'Stop'
$env:LENSEE_QA_STACK_ID = $StackId
$portMap = @{ 'admin-cert'=@('59181','56000','54001'); 'erp-cert'=@('59182','56001','54002'); 'admin-review'=@('59185','56004','54005'); 'erp-review'=@('59186','56005','54006'); 'company-cert'=@('59183','56002','54003') }
if (-not $env:LENSEE_QA_DB_PORT) { $env:LENSEE_QA_DB_PORT=$portMap[$StackId][0] }
if (-not $env:LENSEE_QA_API_PORT) { $env:LENSEE_QA_API_PORT=$portMap[$StackId][1] }
if (-not $env:LENSEE_QA_FRONTEND_PORT) { $env:LENSEE_QA_FRONTEND_PORT=$portMap[$StackId][2] }
$project = "lensee-$StackId"
$files = @('-p', $project, '-f', 'docker-compose.yml', '-f', 'docker-compose.e2e.yml', '-f', 'docker-compose.qa-certification.yml')
$resolved = (& docker compose --profile migrate @files config --format json | ConvertFrom-Json)
if ($LASTEXITCODE -ne 0) { throw 'Compose config resolution failed.' }
$containers = @($resolved.services.PSObject.Properties | ForEach-Object { $_.Value.container_name })
$volumes = @($resolved.volumes.PSObject.Properties | ForEach-Object { $_.Value.name })
if ($containers.Count -ne 4 -or ($containers | Where-Object { $_ -notlike "lensee_${StackId}_*" }).Count) { throw 'Refusing teardown: unexpected container names.' }
if ($volumes.Count -ne 2 -or @($volumes | Where-Object { $_ -notlike "lensee-$StackId-*" }).Count -gt 0) { throw 'Refusing teardown: unexpected volume names.' }
if ($resolved.networks.default.name -ne "lensee-$StackId-network") { throw 'Refusing teardown: unexpected network.' }
$actual = @(& docker ps -a --format '{{.Names}}')
if (($actual | Where-Object { $_ -like 'lensee_e2e_*' -or $_ -in @('lensee_db','lensee_api','lensee_web') }).Count) {
    Write-Host 'Existing E2E/production containers detected; teardown remains scoped to the unique QA Compose project.'
}
& docker compose @files down --volumes --remove-orphans
if ($LASTEXITCODE -ne 0) { throw 'QA-only teardown failed.' }
