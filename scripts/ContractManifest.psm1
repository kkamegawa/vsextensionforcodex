function Get-CodexSchemaVersions {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Manifest)

    if ($null -eq $Manifest.minimumBoundary -or $null -eq $Manifest.releases) {
        throw 'The Codex contract manifest must define releases and minimumBoundary.'
    }

    $boundaryVersion = [string]$Manifest.minimumBoundary.version
    if ([string]::IsNullOrWhiteSpace($boundaryVersion)) {
        throw 'The Codex contract manifest minimumBoundary must define a version.'
    }

    $versions = @($boundaryVersion) + @($Manifest.compatibilityVersions) + @($Manifest.regressionVersions) + @([string]$Manifest.targetVersion)
    return @($versions | Select-Object -Unique)
}

function Get-CodexCiTestVersions {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$Manifest)

    $minimum = [string]$Manifest.minimumBoundary.version
    $maximum = [string]$Manifest.ciMaximumVersion
    if ([string]::IsNullOrWhiteSpace($maximum)) {
        throw 'The Codex contract manifest must define ciMaximumVersion.'
    }
    return @(($minimum, $maximum) | Select-Object -Unique)
}

function Get-CodexReleaseDefinition {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Manifest,
        [Parameter(Mandatory)][string]$Version
    )

    if ([string]::IsNullOrWhiteSpace($Version)) { return $null }

    $releaseProperty = $Manifest.releases.PSObject.Properties[$Version]
    if ($null -ne $releaseProperty) { return $releaseProperty.Value }

    if ($null -ne $Manifest.minimumBoundary -and $Version -eq [string]$Manifest.minimumBoundary.version) {
        return $Manifest.minimumBoundary
    }

    return $null
}

function Get-CodexMethodVersion {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$Manifest,
        [Parameter(Mandatory)][string]$Version
    )

    if ($Version -eq [string]$Manifest.ciMaximumVersion) {
        return [string]$Manifest.targetVersion
    }
    return $Version
}

Export-ModuleMember -Function Get-CodexSchemaVersions, Get-CodexCiTestVersions, Get-CodexReleaseDefinition, Get-CodexMethodVersion
