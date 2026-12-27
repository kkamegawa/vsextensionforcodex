param(
    [string]$ManifestPath = 'app-server-contract.json',
    # Writes contract, regression, compatibility and schema arrays plus target/minimum metadata.
    # to GITHUB_OUTPUT so workflows derive their matrices from the manifest.
    [switch]$GitHubOutput
)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'ContractManifest.psm1') -Force -ErrorAction Stop
$manifest = Get-Content -Raw -LiteralPath $ManifestPath | ConvertFrom-Json

function Assert-Contract([bool]$Condition, [string]$Message) {
    if (-not $Condition) {
        throw "Invalid contract manifest ${ManifestPath}: $Message"
    }
}

function ConvertTo-StableVersion([string]$Value, [string]$Field) {
    Assert-Contract ($Value -match '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') "$Field '$Value' is not a stable MAJOR.MINOR.PATCH version."
    return [version]$Value
}

Assert-Contract ($manifest.schemaVersion -eq 6) "schemaVersion must be 6 (found '$($manifest.schemaVersion)')."
Assert-Contract (-not [string]::IsNullOrWhiteSpace([string]$manifest.minimumVersion)) 'minimumVersion is required.'
Assert-Contract (-not [string]::IsNullOrWhiteSpace([string]$manifest.targetVersion)) 'targetVersion is required.'

$minimum = ConvertTo-StableVersion ([string]$manifest.minimumVersion) 'minimumVersion'
$target = ConvertTo-StableVersion ([string]$manifest.targetVersion) 'targetVersion'
$regressions = @($manifest.regressionVersions | ForEach-Object { [string]$_ })
$compatibilityVersions = @($manifest.compatibilityVersions | ForEach-Object { [string]$_ })
Assert-Contract ($regressions.Count -gt 0) 'regressionVersions must not be empty.'
Assert-Contract (@($regressions | Sort-Object -Unique).Count -eq $regressions.Count) 'regressionVersions must not contain duplicates.'
Assert-Contract ($regressions -notcontains [string]$manifest.targetVersion) 'targetVersion must not be a regression version.'
Assert-Contract ($compatibilityVersions.Count -gt 0) 'compatibilityVersions must declare the stable 0.170 compatibility exception.'
Assert-Contract (@($compatibilityVersions | Sort-Object -Unique).Count -eq $compatibilityVersions.Count) 'compatibilityVersions must not contain duplicates.'

$contractVersions = @($regressions) + @([string]$manifest.targetVersion)
foreach ($version in $contractVersions) {
    $parsed = ConvertTo-StableVersion $version 'Contract version'
    Assert-Contract ($parsed -ge $minimum) "Version $version is below minimumVersion $($manifest.minimumVersion)."
    Assert-Contract ($parsed -le $target) "Version $version is above targetVersion $($manifest.targetVersion)."
}

$pinned = @($manifest.releases.psobject.Properties.Name)
$boundary = $manifest.minimumBoundary
Assert-Contract ($null -ne $boundary) 'minimumBoundary is required.'
Assert-Contract ([string]$manifest.ciMaximumVersion -eq '0.180.0') 'CI maximum validation version must remain 0.180.0.'
Assert-Contract ([string]$manifest.recommendedVersion -eq '0.177.3') 'Recommended version must remain 0.177.3.'
[void](ConvertTo-StableVersion ([string]$manifest.ciMaximumVersion) 'ciMaximumVersion')
Assert-Contract ([string]$manifest.ciMaximumVersion -eq [string]$manifest.targetVersion) 'ciMaximumVersion must equal targetVersion.'
Assert-Contract ([string]$boundary.version -eq [string]$manifest.minimumVersion) 'minimumBoundary.version must equal minimumVersion.'
Assert-Contract ($boundary.version -eq '0.171.0') 'minimumBoundary must remain the independently accepted 0.171.0 release.'
[void](ConvertTo-StableVersion ([string]$boundary.version) 'minimumBoundary.version')
Assert-Contract ($boundary.tag -eq "rust-v$($boundary.version)") 'minimumBoundary tag must match its version.'
Assert-Contract ($boundary.asset -eq 'codex-x86_64-pc-windows-msvc.exe') 'minimumBoundary executable asset is missing or incorrect.'
Assert-Contract ([string]$boundary.sha256 -match '^[0-9a-f]{64}$') 'minimumBoundary executable SHA-256 must be 64 lowercase hex characters.'
Assert-Contract ($boundary.packageAsset -eq 'codex-package-x86_64-pc-windows-msvc.tar.gz') 'minimumBoundary complete package asset is missing or incorrect.'
Assert-Contract ([string]$boundary.packageSha256 -match '^[0-9a-f]{64}$') 'minimumBoundary package SHA-256 must be 64 lowercase hex characters.'
Assert-Contract ($pinned -notcontains [string]$boundary.version) 'minimumBoundary must not also be a pinned release.'
$schemaVersions = @(Get-CodexSchemaVersions -Manifest $manifest)
$expectedPinned = @((@($compatibilityVersions) + @($regressions | Where-Object { $_ -ne [string]$boundary.version }) + @([string]$manifest.targetVersion, [string]$manifest.ciMaximumVersion, [string]$manifest.recommendedVersion)) | Select-Object -Unique)
Assert-Contract ((@($pinned | Sort-Object) -join ',') -eq (@($expectedPinned | Sort-Object) -join ',')) 'releases must contain exactly compatibility pins, regression pins and the target.'
foreach ($version in $compatibilityVersions) {
    $parsed = ConvertTo-StableVersion $version 'Compatibility version'
    Assert-Contract ($parsed.Major -eq $minimum.Major -and $parsed.Minor -eq ($minimum.Minor - 1) -and $parsed.Build -eq 0) "Compatibility version $version must be the stable release immediately below minimum 0.171.0."
}
foreach ($version in $pinned) {
    [void](ConvertTo-StableVersion $version 'Pinned release')
    Assert-Contract ($expectedPinned -contains $version) "Pinned release $version is neither a compatibility pin, target nor regression version."
}

foreach ($version in $pinned) {
    $release = Get-CodexReleaseDefinition -Manifest $manifest -Version $version
    Assert-Contract ($null -ne $release) "Release metadata for $version is missing."
    Assert-Contract ([string]$release.tag -eq "rust-v$version") "Release tag for $version must be rust-v$version."
    Assert-Contract ([string]$release.asset -eq 'codex-x86_64-pc-windows-msvc.exe') "Release asset for $version must be the pinned Windows x64 executable."
    Assert-Contract ([string]$release.sha256 -match '^[0-9a-f]{64}$') "Release SHA-256 for $version must be 64 lowercase hex characters."
    Assert-Contract ([string]$release.packageAsset -eq 'codex-package-x86_64-pc-windows-msvc.tar.gz') "Complete package asset for $version is missing or incorrect."
    Assert-Contract ([string]$release.packageSha256 -match '^[0-9a-f]{64}$') "Complete package SHA-256 for $version must be 64 lowercase hex characters."
}

$targetRelease = Get-CodexReleaseDefinition -Manifest $manifest -Version ([string]$manifest.targetVersion)
$arm64 = $targetRelease.arm64
Assert-Contract ($null -ne $arm64) "Target release $($manifest.targetVersion) must define a Windows Arm64 package."
Assert-Contract ([string]$arm64.asset -eq 'codex-aarch64-pc-windows-msvc.exe') 'Target Arm64 executable asset is missing or incorrect.'
Assert-Contract ([string]$arm64.sha256 -match '^[0-9a-f]{64}$') 'Target Arm64 executable SHA-256 must be 64 lowercase hex characters.'
Assert-Contract ([string]$arm64.packageAsset -eq 'codex-package-aarch64-pc-windows-msvc.tar.gz') 'Target Arm64 complete package asset is missing or incorrect.'
Assert-Contract ([string]$arm64.packageSha256 -match '^[0-9a-f]{64}$') 'Target Arm64 package SHA-256 must be 64 lowercase hex characters.'

foreach ($version in @($manifest.methodsByVersion.psobject.Properties.Name)) {
    Assert-Contract ($schemaVersions -contains $version) "methodsByVersion has an entry for unsupported version $version."
}
foreach ($version in $schemaVersions) {
    foreach ($surface in @('stable', 'experimental')) {
        Assert-Contract ($null -ne $manifest.methodsByVersion.$version.$surface) "methodsByVersion is missing $version/$surface."
    }
}

foreach ($version in $regressions) {
    foreach ($surface in @('stable', 'experimental')) {
        Assert-Contract ($null -ne $manifest.knownDifferences.$version.$surface) "knownDifferences is missing $version/$surface."
    }
}
foreach ($version in @($manifest.knownDifferences.psobject.Properties.Name)) {
    Assert-Contract ($regressions -contains $version) "knownDifferences has an entry for $version, which is not a regression version."
}
foreach ($version in $compatibilityVersions) {
    Assert-Contract (@($manifest.knownDifferences.psobject.Properties.Name) -notcontains $version) "Compatibility version $version must not be treated as a regression baseline."
}

if ($GitHubOutput) {
    if ([string]::IsNullOrWhiteSpace($env:GITHUB_OUTPUT)) {
        throw '-GitHubOutput requires the GITHUB_OUTPUT environment variable.'
    }
    "versions=$(ConvertTo-Json -Compress -InputObject @($contractVersions))" | Out-File -FilePath $env:GITHUB_OUTPUT -Encoding utf8 -Append
    "schemaVersions=$(ConvertTo-Json -Compress -InputObject @($schemaVersions))" | Out-File -FilePath $env:GITHUB_OUTPUT -Encoding utf8 -Append
    "regressions=$(ConvertTo-Json -Compress -InputObject @($regressions))" | Out-File -FilePath $env:GITHUB_OUTPUT -Encoding utf8 -Append
    "compatibilityVersions=$(ConvertTo-Json -Compress -InputObject @($compatibilityVersions))" | Out-File -FilePath $env:GITHUB_OUTPUT -Encoding utf8 -Append
    "target=$($manifest.targetVersion)" | Out-File -FilePath $env:GITHUB_OUTPUT -Encoding utf8 -Append
    "minimum=$($manifest.minimumVersion)" | Out-File -FilePath $env:GITHUB_OUTPUT -Encoding utf8 -Append
    "minimumBoundary=$($boundary.version)" | Out-File -FilePath $env:GITHUB_OUTPUT -Encoding utf8 -Append
    "ciTestVersions=$(ConvertTo-Json -Compress -InputObject @(Get-CodexCiTestVersions -Manifest $manifest))" | Out-File -FilePath $env:GITHUB_OUTPUT -Encoding utf8 -Append
}

Write-Host "Contract manifest is valid: minimum $($manifest.minimumVersion), target $($manifest.targetVersion), regressions $($regressions -join ', ')."
