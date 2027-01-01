param([ValidateSet('admin-cert','erp-cert','admin-review','erp-review','company-cert','confirmation-cert','v2-training','v2-training-review')][string]$StackId = 'admin-cert', [switch]$ValidateOnly, [switch]$UseExistingImages, [switch]$V2TutorialMode)
$ErrorActionPreference = 'Stop'
$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
if ($V2TutorialMode -and $StackId -notin @('v2-training','v2-training-review')) { throw 'V2TutorialMode is restricted to isolated V2 training stacks.' }
$project = "lensee-$StackId"
$env:LENSEE_QA_STACK_ID = $StackId
$portMap = @{ 'admin-cert'=@('59181','56000','54001'); 'erp-cert'=@('59182','56001','54002'); 'admin-review'=@('59185','56004','54005'); 'erp-review'=@('59186','56005','54006'); 'company-cert'=@('59183','56002','54003'); 'confirmation-cert'=@('59184','56003','54004'); 'v2-training'=@('59193','57013','54013'); 'v2-training-review'=@('59194','57014','54014') }
if (-not $env:LENSEE_QA_DB_PORT) { $env:LENSEE_QA_DB_PORT=$portMap[$StackId][0] }
if (-not $env:LENSEE_QA_API_PORT) { $env:LENSEE_QA_API_PORT=$portMap[$StackId][1] }
if (-not $env:LENSEE_QA_FRONTEND_PORT) { $env:LENSEE_QA_FRONTEND_PORT=$portMap[$StackId][2] }
$files = @('-p', $project, '-f', 'docker-compose.yml', '-f', 'docker-compose.e2e.yml', '-f', 'docker-compose.qa-certification.yml')

function Invoke-Compose([string[]]$ComposeArguments) {
    & docker compose @files @ComposeArguments
    if ($LASTEXITCODE -ne 0) { throw "Compose failed: $($ComposeArguments -join ' ')" }
}

function New-Secret { $b=New-Object byte[] 32; $rng=[Security.Cryptography.RandomNumberGenerator]::Create();$rng.GetBytes($b);$rng.Dispose();([Convert]::ToBase64String($b).Replace('+','A').Replace('/','B').TrimEnd('=')) }

Push-Location $repoRoot
try {
    if ($env:ASPNETCORE_ENVIRONMENT -eq 'Production') { throw 'Refusing QA setup under Production environment.' }
    if ([string]::IsNullOrWhiteSpace($env:LENSEE_QA_DB_PASSWORD)) { $env:LENSEE_QA_DB_PASSWORD = New-Secret }
    if ([string]::IsNullOrWhiteSpace($env:LENSEE_QA_JWT_SECRET)) { $env:LENSEE_QA_JWT_SECRET = New-Secret }
    $env:LENSEE_E2E_PASSWORD = if ([string]::IsNullOrWhiteSpace($env:LENSEE_E2E_PASSWORD)) { New-Secret } else { $env:LENSEE_E2E_PASSWORD }

    if ($UseExistingImages) {
        $env:LENSEE_HOST_IMAGE = 'lensee-training-v2-api:20261231'
        $env:LENSEE_FRONTEND_IMAGE = 'lenseeproduction-frontend:latest'
        foreach ($image in @($env:LENSEE_HOST_IMAGE, $env:LENSEE_FRONTEND_IMAGE)) {
            & docker image inspect $image *> $null
            if ($LASTEXITCODE -ne 0) { throw "Required existing image is missing: $image" }
        }
    }

    $resolved = (& docker compose --profile migrate @files config --format json | ConvertFrom-Json)
    if ($LASTEXITCODE -ne 0) { throw 'Compose config resolution failed.' }
    $names = @($resolved.services.PSObject.Properties | ForEach-Object { $_.Value.container_name })
    if (($names | Where-Object { $_ -notlike "lensee_${StackId}_*" }).Count -gt 0 -or $names.Count -ne 4) { throw 'Resolved container names escaped the QA prefix.' }
    $volumeNames = @($resolved.volumes.PSObject.Properties | ForEach-Object { $_.Value.name })
    if ($volumeNames.Count -ne 2 -or @($volumeNames | Where-Object { $_ -notlike "lensee-$StackId-*" }).Count -gt 0) { throw 'Resolved volumes escaped the QA prefix.' }
    if ($resolved.networks.default.name -ne "lensee-$StackId-network") { throw 'Unexpected QA network name.' }

    Invoke-Compose @('config', '--quiet')
    if ($ValidateOnly) { Write-Host "Compose configuration valid for $StackId."; return }
    # Refuse to replace any pre-existing resources; preserve old E2E and production state.
    $existing = @(& docker ps -a --format '{{.Names}}' | Where-Object { $_ -in $names })
    if ($existing.Count) { throw "QA containers already exist; inspect manually before use: $($existing -join ', ')" }
    $existingVolumes = @(& docker volume ls --format '{{.Name}}' | Where-Object { $_ -in $volumeNames })
    if ($existingVolumes.Count) { throw "QA volumes already exist; refusing reset: $($existingVolumes -join ', ')" }

    if (-not $UseExistingImages) { Invoke-Compose @('build', 'lensee.host', 'migrator', 'frontend') }
    Invoke-Compose @('up', '-d', 'db')
    $databaseReady = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        & docker compose @files exec -T db pg_isready -U lensee_e2e_user -d lensee_e2e | Out-Null
        if ($LASTEXITCODE -eq 0) { $databaseReady = $true; break }
        Start-Sleep -Seconds 1
    }
    if (-not $databaseReady) { throw 'Isolated QA PostgreSQL did not become ready; migration was not started.' }
    Invoke-Compose @('--profile', 'migrate', 'run', '--rm', '--no-deps', 'migrator')
    Invoke-Compose @('up', '-d', 'lensee.host', 'frontend')
    $apiPort = if ($env:LENSEE_QA_API_PORT) { $env:LENSEE_QA_API_PORT } else { '56000' }
    for ($i = 0; $i -lt 90; $i++) {
        try { if ((Invoke-RestMethod "http://127.0.0.1:$apiPort/ready" -TimeoutSec 2).status -eq 'Healthy') { break } } catch { }
        Start-Sleep -Seconds 1
    }
    $frontendPort = if ($env:LENSEE_QA_FRONTEND_PORT) { $env:LENSEE_QA_FRONTEND_PORT } else { '54001' }
    if ((Invoke-WebRequest "http://127.0.0.1:$frontendPort" -UseBasicParsing -TimeoutSec 10).StatusCode -ne 200) { throw 'QA frontend health check failed.' }

    function Invoke-Sql([string]$Sql) {
        $Sql | docker compose @files exec -T db psql -v ON_ERROR_STOP=1 -U lensee_e2e_user -d lensee_e2e
        if ($LASTEXITCODE -ne 0) { throw 'QA seed failed.' }
    }
    Invoke-Sql (Get-Content -Raw database/seed-locations.sql)
    $seed = Get-Content -Raw database/seed-dev.sql
    if ($V2TutorialMode) {
        $userInsertPattern = '(?is)insert\s+into\s+identity\.users\s*\(.*?;\s*'
        $userInsertMatches = [regex]::Matches($seed, $userInsertPattern)
        if ($userInsertMatches.Count -ne 1) { throw 'Could not isolate the development-user seed block for the V2-only QA stack.' }
        $seed = ([regex]::new($userInsertPattern)).Replace($seed, "-- V2 tutorial identities are seeded separately.`n", 1)
    }
    $seed = [regex]::Replace($seed, '<hash:(?<p>[^>]+)>', { param($m) $p=$m.Groups['p'].Value; if ($p -eq 'ENV:LENSEE_E2E_PASSWORD') {$p=$env:LENSEE_E2E_PASSWORD}; $salt=New-Object byte[] 16; $rng=[Security.Cryptography.RandomNumberGenerator]::Create(); $rng.GetBytes($salt); $rng.Dispose(); $k=[Security.Cryptography.Rfc2898DeriveBytes]::new($p,$salt,100000,[Security.Cryptography.HashAlgorithmName]::SHA256).GetBytes(32); 'pbkdf2-sha256.100000.{0}.{1}' -f [Convert]::ToBase64String($salt),[Convert]::ToBase64String($k) })
    Invoke-Sql $seed
    if ($V2TutorialMode) {
        $seed = Get-Content -Raw scripts/seed-v2-tutorial-roles.sql
        $seed = [regex]::Replace($seed, '<hash:ENV:LENSEE_E2E_PASSWORD>', { $salt=New-Object byte[] 16; $rng=[Security.Cryptography.RandomNumberGenerator]::Create(); $rng.GetBytes($salt); $rng.Dispose(); $k=[Security.Cryptography.Rfc2898DeriveBytes]::new($env:LENSEE_E2E_PASSWORD,$salt,100000,[Security.Cryptography.HashAlgorithmName]::SHA256).GetBytes(32); 'pbkdf2-sha256.100000.{0}.{1}' -f [Convert]::ToBase64String($salt),[Convert]::ToBase64String($k) })
        Invoke-Sql $seed
    } else {
        $seed = Get-Content -Raw database/seed-e2e.sql
        $seed = [regex]::Replace($seed, '<hash:ENV:LENSEE_E2E_PASSWORD>', { $salt=New-Object byte[] 16; $rng=[Security.Cryptography.RandomNumberGenerator]::Create(); $rng.GetBytes($salt); $rng.Dispose(); $k=[Security.Cryptography.Rfc2898DeriveBytes]::new($env:LENSEE_E2E_PASSWORD,$salt,100000,[Security.Cryptography.HashAlgorithmName]::SHA256).GetBytes(32); 'pbkdf2-sha256.100000.{0}.{1}' -f [Convert]::ToBase64String($salt),[Convert]::ToBase64String($k) })
        Invoke-Sql $seed
    }
    Invoke-Sql (Get-Content -Raw database/seed-e2e-financial-workflows.sql)
    Write-Host "QA stack $StackId ready: http://127.0.0.1:$frontendPort (credentials kept in this process only)."
} finally { Pop-Location }
