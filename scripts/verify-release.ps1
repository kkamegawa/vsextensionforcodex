[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release', 'Both')][string]$Configuration = 'Both',
    [string]$OutputDirectory = (Join-Path ([IO.Path]::GetTempPath()) 'codex-release-validation'),
    [string]$CodexDirectory
)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'ContractManifest.psm1') -Force -ErrorAction Stop
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$outputRoot = [IO.Path]::GetFullPath($OutputDirectory)
$schemaRoot = Join-Path $outputRoot 'schemas'
$cliRoot = if ([string]::IsNullOrWhiteSpace($CodexDirectory)) { Join-Path $outputRoot 'codex-cli' } else { [IO.Path]::GetFullPath($CodexDirectory) }
New-Item -ItemType Directory -Force -Path $outputRoot, $schemaRoot, $cliRoot | Out-Null
$manifestPath = Join-Path $outputRoot 'release-validation.json'
$manifestDefinition = Get-Content -LiteralPath (Join-Path $root 'app-server-contract.json') -Raw | ConvertFrom-Json
$minimumBoundaryVersion = [string]$manifestDefinition.minimumBoundary.version
$compatibilityVersions = @($manifestDefinition.compatibilityVersions | ForEach-Object { [string]$_ })
$schemaVersions = @(Get-CodexSchemaVersions -Manifest $manifestDefinition)
$configurations = if ($Configuration -eq 'Both') { @('Debug', 'Release') } else { @($Configuration) }
$manifest = [ordered]@{
    schemaVersion = 1
    commit = (git -C $root rev-parse HEAD 2>$null | Out-String).Trim()
    host = [ordered]@{ os = [Environment]::OSVersion.VersionString; pwsh = $PSVersionTable.PSVersion.ToString(); dotnet = ''; visualStudio = '' }
    codex = [ordered]@{
        minimumBoundaryVersion = $minimumBoundaryVersion
        targetVersion = $manifestDefinition.targetVersion
        assets = [System.Collections.Generic.List[object]]::new()
    }
    scenarioClass = 'Local-required'
    scenarios = [System.Collections.Generic.List[object]]::new()
    status = 'failed'
}

function Write-Manifest {
    $temporary = "$manifestPath.$([guid]::NewGuid().ToString('N')).tmp"
    [IO.File]::WriteAllText($temporary, (ConvertTo-Json $manifest -Depth 30) + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
    [IO.File]::Move($temporary, $manifestPath, $true)
}

function Add-Scenario([string]$Id, [string]$Command, [scriptblock]$Action, [string]$LogFile) {
    $started = [DateTime]::UtcNow
    $status = 'passed'
    $exitCode = 0
    $detail = ''
    try {
        Push-Location $root
        try {
            $text = & $Action 2>&1 | Out-String
            $exitCode = if ($null -ne $LASTEXITCODE) { $LASTEXITCODE } else { 0 }
            $detail = $text.Trim()
            if ($exitCode -ne 0) { $status = 'failed' }
        }
        finally { Pop-Location }
    }
    catch {
        $status = 'failed'
        $exitCode = if ($null -ne $LASTEXITCODE -and $LASTEXITCODE -ne 0) { $LASTEXITCODE } else { 1 }
        $detail = $_.Exception.Message
    }
    foreach ($item in Get-ChildItem Env:) {
        if ($item.Name -match '(?i)(secret|token|password|credential|api[_-]?key)' -and -not [string]::IsNullOrEmpty($item.Value)) {
            $detail = $detail.Replace([string]$item.Value, '[REDACTED]')
        }
    }
    $detail = $detail.Replace($root, '[WORKSPACE]').Replace($outputRoot, '[EVIDENCE]')
    $detail = $detail.Replace([IO.Path]::GetTempPath().TrimEnd([IO.Path]::DirectorySeparatorChar), '[TEMP]')
    if (-not [string]::IsNullOrWhiteSpace($LogFile)) {
        $logPath = Join-Path $outputRoot $LogFile
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $logPath) | Out-Null
        [IO.File]::WriteAllText($logPath, $detail + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
    }
    $logHash = if (-not [string]::IsNullOrWhiteSpace($LogFile)) { (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $outputRoot $LogFile)).Hash.ToLowerInvariant() } else { $null }
    $manifest.scenarios.Add([ordered]@{
        id = $Id
        class = 'Local-required'
        status = $status
        command = $Command
        startedUtc = $started.ToString('o')
        endedUtc = [DateTime]::UtcNow.ToString('o')
        exitCode = $exitCode
        log = $LogFile
        logSha256 = $logHash
        detail = if ($detail.Length -gt 2000) { $detail.Substring(0, 2000) + '[TRUNCATED]' } else { $detail }
    })
    Write-Manifest
    return $status -eq 'passed'
}

$completed = $false
try {
    $dotnetText =(& dotnet --version 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) { throw "Unable to query dotnet SDK: $dotnetText" }
    $manifest.host.dotnet = $dotnetText
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (Test-Path -LiteralPath $vswhere) { $manifest.host.visualStudio = (& $vswhere -latest -property installationVersion 2>$null | Out-String).Trim() }

    [void](Add-Scenario 'contract.manifest' 'validate-contract-manifest.ps1' {
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'validate-contract-manifest.ps1') -ManifestPath (Join-Path $root 'app-server-contract.json')
    } 'contract-manifest.log')

    $cliPaths = @{}
    $allCliInstalled = $true
    foreach ($version in $schemaVersions) {
        $versionCopy = $version
        $versionCliRoot = Join-Path $cliRoot $versionCopy
        $versionAsset = Get-CodexReleaseDefinition -Manifest $manifestDefinition -Version $versionCopy
        $downloadScenarioId = if ($versionCopy -eq $minimumBoundaryVersion) { "cli.minimum-boundary-download-hash.$version" } else { "cli.pinned-download-hash.$version" }
        $installed = Add-Scenario $downloadScenarioId "pwsh scripts/install-codex.ps1 -Version $version" {
            & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'install-codex.ps1') -Version $versionCopy -OutputDirectory $versionCliRoot
        } "cli-install-$version.log"
        if ($installed) {
            $packageMetadata = Get-Content -Raw -LiteralPath (Join-Path $versionCliRoot 'codex-package.json') | ConvertFrom-Json
            $versionCliPath = [IO.Path]::GetFullPath((Join-Path $versionCliRoot ([string]$packageMetadata.entrypoint).Replace('/', [IO.Path]::DirectorySeparatorChar)))
            if (-not $versionCliPath.StartsWith([IO.Path]::GetFullPath($versionCliRoot).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
                -not (Test-Path -LiteralPath $versionCliPath -PathType Leaf)) {
                throw "The complete package metadata for $versionCopy has an invalid entrypoint."
            }
            $cliPaths[$versionCopy] = $versionCliPath
            $manifest.codex.assets.Add([ordered]@{
                version = $versionCopy
                role = if ($versionCopy -eq $minimumBoundaryVersion) { 'minimum-boundary' } elseif ($versionCopy -in $compatibilityVersions) { 'compatibility-exception' } elseif ($versionCopy -eq [string]$manifestDefinition.targetVersion) { 'target' } else { 'regression' }
                executableSha256 = $versionAsset.sha256
                packageAsset = $versionAsset.packageAsset
                packageSha256 = $versionAsset.packageSha256
                status = 'passed'
            })
        }
        else {
            $allCliInstalled = $false
            $manifest.codex.assets.Add([ordered]@{
                version = $versionCopy
                role = if ($versionCopy -eq $minimumBoundaryVersion) { 'minimum-boundary' } elseif ($versionCopy -in $compatibilityVersions) { 'compatibility-exception' } elseif ($versionCopy -eq [string]$manifestDefinition.targetVersion) { 'target' } else { 'regression' }
                executableSha256 = $versionAsset.sha256
                packageAsset = $versionAsset.packageAsset
                packageSha256 = $versionAsset.packageSha256
                status = 'failed'
            })
        }
    }
    $codexPath = if ($cliPaths.ContainsKey([string]$manifestDefinition.targetVersion)) { $cliPaths[[string]$manifestDefinition.targetVersion] } else { '' }

    if ($allCliInstalled) {
        foreach ($version in $schemaVersions) {
            $versionCopy = [string]$version
            $versionCodexPath = $cliPaths[$versionCopy]
            $isSupportedVersion = $versionCopy -eq $minimumBoundaryVersion -or
                $versionCopy -in $compatibilityVersions -or
                $versionCopy -eq [string]$manifestDefinition.targetVersion
            $sandboxBackends = if ($isSupportedVersion) { @('none', 'prefer-mxc', 'require-mxc', 'disable-mxc') } else { @('none') }
            foreach ($backend in $sandboxBackends) {
                $backendCopy = $backend
                $verifyIdleUnload = $versionCopy -eq [string]$manifestDefinition.targetVersion -and $backendCopy -eq 'none'
                $idleArgument = if ($verifyIdleUnload) { ' -VerifyIdleUnload' } else { '' }
                $scenarioId = if ($backendCopy -eq 'none') { "app-server.initialize.$versionCopy" } else { "app-server.initialize.$versionCopy.$backendCopy" }
                $null = Add-Scenario $scenarioId "smoke-app-server.ps1 -CodexPath <installed $versionCopy package entrypoint> -SandboxBackend $backendCopy$idleArgument" {
                    $arguments = @(
                        '-NoProfile', '-File', (Join-Path $PSScriptRoot 'smoke-app-server.ps1'),
                        '-CodexPath', $versionCodexPath,
                        '-SandboxBackend', $backendCopy
                    )
                    if ($verifyIdleUnload) { $arguments += '-VerifyIdleUnload' }
                    & pwsh @arguments
                } "app-server-initialize-$versionCopy-$backendCopy.log"
            }
        }
    }
    else {
        foreach ($version in $schemaVersions) {
            $versionCopy = [string]$version
            $isSupportedVersion = $versionCopy -eq $minimumBoundaryVersion -or
                $versionCopy -in $compatibilityVersions -or
                $versionCopy -eq [string]$manifestDefinition.targetVersion
            $sandboxBackends = if ($isSupportedVersion) { @('none', 'prefer-mxc', 'require-mxc', 'disable-mxc') } else { @('none') }
            foreach ($backend in $sandboxBackends) {
                $scenarioId = if ($backend -eq 'none') { "app-server.initialize.$versionCopy" } else { "app-server.initialize.$versionCopy.$backend" }
                $manifest.scenarios.Add([ordered]@{
                    id = $scenarioId
                    class = 'Local-required'
                    status = 'not-run'
                    command = 'blocked by CLI complete-package installation failure'
                    exitCode = $null
                    log = $null
                })
            }
        }
    }

    $schemaGenerationOk = $allCliInstalled
    if ($allCliInstalled) {
        foreach ($version in $schemaVersions) {
            foreach ($surface in @('stable', 'experimental')) {
                $id = "schema.generate.$version.$surface"
                $versionCopy = $version
                $versionCodexPath = $cliPaths[$versionCopy]
                $surfaceCopy = $surface
                $ok = Add-Scenario $id "generate-schemas.ps1 -Version $version -Surface $surface" {
                    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'generate-schemas.ps1') -OutputDirectory $schemaRoot -Version $versionCopy -Surface $surfaceCopy -CodexPath $versionCodexPath
                } "schema/$version-$surface.log"
                if (-not $ok) { $schemaGenerationOk = $false }
            }
        }
        foreach ($version in $schemaVersions) {
            $versionCopy = $version
            $versionCodexPath = $cliPaths[$versionCopy]
            $cacheOk = Add-Scenario "schema.cache.contract.$version" "test-schema-cache.ps1 -Version $version" {
                & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'test-schema-cache.ps1') -CodexPath $versionCodexPath -Version $versionCopy
            } "schema/cache-contract-$version.log"
            if (-not $cacheOk) { $schemaGenerationOk = $false }
        }
    }
    else {
        foreach ($version in $schemaVersions) {
            foreach ($surface in @('stable', 'experimental')) {
                $manifest.scenarios.Add([ordered]@{ id = "schema.generate.$version.$surface"; class = 'Local-required'; status = 'not-run'; command = 'blocked by pinned CLI download failure'; exitCode = $null; log = $null })
            }
        }
    }

    if ($schemaGenerationOk) {
        foreach ($baselineVersion in @($manifestDefinition.regressionVersions)) {
            foreach ($surface in @('stable', 'experimental')) {
                $baselineCopy = $baselineVersion
                $surfaceCopy = $surface
                $targetVersion = $manifestDefinition.targetVersion
                $scenarioId = "schema.compare.$baselineCopy-to-$targetVersion.$surfaceCopy"
                [void](Add-Scenario $scenarioId "compare-schemas.ps1 -BaselineVersion $baselineCopy -TargetVersion $targetVersion -Surface $surfaceCopy" {
                    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'compare-schemas.ps1') `
                        -BaselineDirectory (Join-Path $schemaRoot "$baselineCopy/$surfaceCopy") `
                        -TargetDirectory (Join-Path $schemaRoot "$targetVersion/$surfaceCopy") `
                        -BaselineVersion $baselineCopy -TargetVersion $targetVersion -Surface $surfaceCopy
                } "schema/compare-$baselineCopy-to-$targetVersion-$surfaceCopy.log")
            }
        }
        foreach ($version in $schemaVersions) {
            foreach ($surface in @('stable', 'experimental')) {
                $versionCopy = $version
                $surfaceCopy = $surface
                [void](Add-Scenario "schema.method-surface.$versionCopy.$surfaceCopy" "verify-contract-surface.ps1 -Version $versionCopy -Surface $surfaceCopy" {
                    & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'verify-contract-surface.ps1') `
                        -SchemaDirectory (Join-Path $schemaRoot "$versionCopy/$surfaceCopy") -Version $versionCopy -Surface $surfaceCopy
                } "schema/method-surface-$versionCopy-$surfaceCopy.log")
            }
        }
    }

    [void](Add-Scenario 'tests.evidence-policy' 'Test-TestSuiteEvidence.ps1' {
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Test-TestSuiteEvidence.ps1')
    } 'test-evidence-policy.log')

    $linkPath = Join-Path $outputRoot 'link-capabilities.json'
    $linkCapabilityPassed = Add-Scenario 'environment.link-capability' 'Test-LinkCapabilities.ps1' {
        & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Test-LinkCapabilities.ps1') -OutputPath $linkPath
    } 'link-capability.log'
    if (-not $linkCapabilityPassed) {
        $manifest.scenarios[-1].status = 'blocked'
        if (Test-Path -LiteralPath $linkPath) { $manifest.scenarios[-1].detail = (Get-Content -LiteralPath $linkPath -Raw | ConvertFrom-Json).symlink.file.detail }
    }

    foreach ($config in $configurations) {
        $configurationCopy = $config
        [void](Add-Scenario "build.$config" "dotnet build CodexForVisualStudio.slnx -c $config" {
            $oldCodexPath = $env:CODEX_PATH
            try {
                $env:CODEX_PATH = $codexPath
                & dotnet build CodexForVisualStudio.slnx -c $configurationCopy -v minimal
            }
            finally { if ($null -eq $oldCodexPath) { Remove-Item Env:CODEX_PATH -ErrorAction SilentlyContinue } else { $env:CODEX_PATH = $oldCodexPath } }
        } "build/$config.log")
    }

    foreach ($config in $configurations) {
        $configurationCopy = $config
        $testsDirectory = Join-Path $outputRoot "tests/$config"
        $testSuitesPassed = Add-Scenario "test.suites.$config" "Invoke-TestSuitesWithEvidence.ps1 -Configuration $config" {
            & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Invoke-TestSuitesWithEvidence.ps1') -Configuration $configurationCopy -OutputDirectory $testsDirectory -NoBuild
        } "tests/$config-runner.log"
        if (-not $testSuitesPassed) {
            $testManifestPath = Join-Path $testsDirectory 'test-results.json'
            if (Test-Path -LiteralPath $testManifestPath) {
                $testManifest = Get-Content -LiteralPath $testManifestPath -Raw | ConvertFrom-Json
                if ($testManifest.status -eq 'blocked') { $manifest.scenarios[-1].status = 'blocked' }
                $manifest.scenarios[-1].detail = ($testManifest.suites | ForEach-Object { "$($_.project): $($_.status); skipped=$($_.initial.counts.skipped); retry=$($_.retryStatus)" }) -join '; '
            }
        }
    }

    if ($configurations -contains 'Release') {
        [void](Add-Scenario 'package.vsix.release' 'Test-VsixContents.ps1 -Configuration Release' {
            & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Test-VsixContents.ps1') -Configuration Release -OutputPath (Join-Path $outputRoot 'vsix-inspection.json')
        } 'vsix-inspection.log')
    }
    $completed = $true
}
finally {
    # An exception that escapes before every scenario is recorded must never read as a pass.
    if (-not $completed -or @($manifest.scenarios | Where-Object status -in @('failed', 'flaky')).Count -gt 0) {
        $manifest.status = 'failed'
    }
    elseif (@($manifest.scenarios | Where-Object status -in @('blocked', 'not-run')).Count -gt 0) {
        $manifest.status = 'blocked'
    }
    else { $manifest.status = 'passed' }
    $manifest.completedUtc = [DateTime]::UtcNow.ToString('o')
    Write-Manifest
}

if ($manifest.status -ne 'passed') { throw "Release validation did not pass. Review evidence in $outputRoot" }
Write-Host "Release validation passed. Evidence: $manifestPath"
