[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$ExpectedVersion,
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$extensionOutput = Join-Path $root "src/Codex.VisualStudio.Extension/bin/$Configuration/net10.0-windows10.0.22621.0"
$workerOutput = Join-Path $root "src/Codex.VisualStudio.Worker/bin/$Configuration/net10.0"
$package = Get-ChildItem -LiteralPath (Join-Path $root "src/Codex.VisualStudio.Extension/bin/$Configuration") -Filter '*.vsix' -Recurse |
    Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
if ($null -eq $package) { throw "No VSIX was produced for $Configuration." }

Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($package.FullName)
$checks = [System.Collections.Generic.List[object]]::new()
try {
    $entries = @{}
    foreach ($entry in $archive.Entries) { $entries[$entry.FullName.Replace('\', '/')] = $entry }
    $manifestEntry = $entries['extension.vsixmanifest']
    if ($null -eq $manifestEntry) { throw 'VSIX does not contain extension.vsixmanifest.' }
    $reader = [IO.StreamReader]::new($manifestEntry.Open())
    try { $vsixManifest = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
    $namespaces = [Xml.XmlNamespaceManager]::new($vsixManifest.NameTable)
    $namespaces.AddNamespace('v', 'http://schemas.microsoft.com/developer/vsx-schema/2011')
    $installationTargets = @($vsixManifest.SelectNodes('/v:PackageManifest/v:Installation/v:InstallationTarget', $namespaces))
    if ($installationTargets.Count -eq 0) { throw 'VSIX installation targets are missing.' }
    $invalidInstallationTargets = @($installationTargets | Where-Object { $_.GetAttribute('Version') -cne '[18.12,)' })
    if ($invalidInstallationTargets.Count -gt 0) {
        $versions = @($installationTargets | ForEach-Object { $_.GetAttribute('Version') } | Sort-Object -Unique) -join ', '
        throw "All VSIX installation targets must use '[18.12,)', found: $versions."
    }
    $targetArchitectures = @($installationTargets | ForEach-Object {
        $architecture = $_.SelectSingleNode('v:ProductArchitecture', $namespaces)
        if ($null -ne $architecture) { $architecture.InnerText.Trim() }
    } | Sort-Object -Unique)
    $requiredArchitectures = @('amd64', 'arm64')
    $missingArchitectures = @($requiredArchitectures | Where-Object { $_ -notin $targetArchitectures })
    if ($missingArchitectures.Count -gt 0) {
        throw "VSIX installation targets are missing product architectures: $($missingArchitectures -join ', ')."
    }
    $dotnetTargetVersions = $vsixManifest.SelectSingleNode('/v:PackageManifest/v:Installation/v:DotnetTargetVersions', $namespaces)
    if ($null -eq $dotnetTargetVersions -or $dotnetTargetVersions.InnerText.Trim() -cne 'net10.0') {
        $actualDotnetTarget = if ($null -eq $dotnetTargetVersions) { '<missing>' } else { $dotnetTargetVersions.InnerText.Trim() }
        throw "VSIX .NET target must be 'net10.0', found '$actualDotnetTarget'."
    }
    $coreEditorPrerequisites = @($vsixManifest.SelectNodes('/v:PackageManifest/v:Prerequisites/v:Prerequisite[@Id="Microsoft.VisualStudio.Component.CoreEditor"]', $namespaces))
    $invalidCoreEditorPrerequisites = @($coreEditorPrerequisites | Where-Object { $_.GetAttribute('Version') -cne '[18.0,)' })
    if ($coreEditorPrerequisites.Count -eq 0 -or $invalidCoreEditorPrerequisites.Count -gt 0) {
        throw 'VSIX Core Editor prerequisite must use version range [18.0,).'
    }
    $packageManifestEntry = $entries['manifest.json']
    if ($null -eq $packageManifestEntry) { throw 'VSIX does not contain manifest.json.' }
    $packageManifestReader = [IO.StreamReader]::new($packageManifestEntry.Open())
    try { $packageManifest = ConvertFrom-Json -InputObject $packageManifestReader.ReadToEnd() -ErrorAction Stop }
    finally { $packageManifestReader.Dispose() }
    if ($packageManifest.sdk -cne '18.12') {
        $actualSdk = if ([string]::IsNullOrWhiteSpace([string]$packageManifest.sdk)) { '<missing>' } else { [string]$packageManifest.sdk }
        throw "VSIX manifest SDK must remain '18.12', found '$actualSdk'."
    }
    if ($packageManifest.dependencies.'Microsoft.VisualStudio.Component.CoreEditor' -cne '18.0') {
        $actualCoreEditor = if ([string]::IsNullOrWhiteSpace([string]$packageManifest.dependencies.'Microsoft.VisualStudio.Component.CoreEditor')) {
            '<missing>'
        }
        else {
            [string]$packageManifest.dependencies.'Microsoft.VisualStudio.Component.CoreEditor'
        }
        throw "VSIX Core Editor package dependency must use version '18.0', found '$actualCoreEditor'."
    }
    $checks.Add([ordered]@{ installationTargetVersion = '[18.12,)'; architectures = $targetArchitectures; count = $installationTargets.Count; status = 'passed' })
    $checks.Add([ordered]@{ dotnetTargetVersions = 'net10.0'; status = 'passed' })
    $checks.Add([ordered]@{ prerequisite = 'Microsoft.VisualStudio.Component.CoreEditor'; version = '[18.0,)'; status = 'passed' })
    $checks.Add([ordered]@{ packageManifestSdk = [string]$packageManifest.sdk; coreEditorDependency = [string]$packageManifest.dependencies.'Microsoft.VisualStudio.Component.CoreEditor'; status = 'passed' })
    $previewNodes = @($vsixManifest.SelectNodes('/v:PackageManifest/v:Metadata/v:Preview', $namespaces))
    if ($previewNodes.Count -gt 1) { throw 'VSIX contains multiple Preview elements.' }
    if ($previewNodes.Count -eq 1) {
        try { $isPreview = [Xml.XmlConvert]::ToBoolean($previewNodes[0].InnerText.Trim()) }
        catch [FormatException] { throw 'VSIX Preview must be a valid XML boolean.' }
        if ($isPreview) { throw 'VSIX must not be marked as preview.' }
    }
    $checks.Add([ordered]@{ preview = $false; status = 'passed' })
    $identity = $vsixManifest.SelectSingleNode('//v:PackageManifest/v:Metadata/v:Identity', $namespaces)
    if ($null -eq $identity) { throw 'VSIX identity is missing.' }
    $identitySource = Get-Content -LiteralPath (Join-Path $root 'src/Codex.VisualStudio.Extension/CodexExtension.cs') -Raw
    $expectedId = [regex]::Match($identitySource, 'public const string Id = "(?<value>[^"]+)";').Groups['value'].Value
    $expectedPublisher = [regex]::Match($identitySource, 'public const string PublisherName = "(?<value>[^"]+)";').Groups['value'].Value
    if ([string]::IsNullOrWhiteSpace($expectedId) -or [string]::IsNullOrWhiteSpace($expectedPublisher)) {
        throw 'ExtensionIdentity Id or PublisherName declaration was not found.'
    }
    if ($identity.Id -cne $expectedId) { throw "VSIX identity '$($identity.Id)' does not match ExtensionIdentity.Id '$expectedId'." }
    if ($identity.Publisher -cne $expectedPublisher) {
        throw "VSIX publisher '$($identity.Publisher)' does not match ExtensionIdentity.PublisherName '$expectedPublisher'."
    }
    if (-not [string]::IsNullOrWhiteSpace($ExpectedVersion) -and $identity.Version -ne $ExpectedVersion) {
        throw "VSIX version '$($identity.Version)' does not match expected '$ExpectedVersion'."
    }

    $pairs = @(
        [pscustomobject]@{ Entry = 'Codex.VisualStudio.Extension.dll'; Output = Join-Path $extensionOutput 'Codex.VisualStudio.Extension.dll' }
        [pscustomobject]@{ Entry = 'Codex.VisualStudio.Contracts.dll'; Output = Join-Path $extensionOutput 'Codex.VisualStudio.Contracts.dll' }
    )
    foreach ($pair in $pairs) {
        $entry = $entries[$pair.Entry]
        if ($null -eq $entry -or -not (Test-Path -LiteralPath $pair.Output -PathType Leaf)) {
            throw "Required build or VSIX payload is missing: $($pair.Entry)"
        }
        $stream = $entry.Open()
        try {
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $packagedHash = [Convert]::ToHexString($sha.ComputeHash($stream)).ToLowerInvariant() } finally { $sha.Dispose() }
        }
        finally { $stream.Dispose() }
        $builtHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $pair.Output).Hash.ToLowerInvariant()
        if ($packagedHash -ne $builtHash) { throw "VSIX payload '$($pair.Entry)' differs from build output." }
        $checks.Add([ordered]@{ entry = $pair.Entry; sha256 = $packagedHash; status = 'passed' })
    }

    $allWorkerFiles = @(Get-ChildItem -LiteralPath $workerOutput -File -Recurse | Where-Object Extension -ne '.pdb')
    # Only culture satellite assemblies may be excluded (the VSIX packager flattens Worker/<culture>/
    # so they cannot be paired one-to-one); any other nested runtime file must be packaged and verified.
    $excludedWorkerSatellites = @($allWorkerFiles |
        ForEach-Object { [IO.Path]::GetRelativePath($workerOutput, $_.FullName).Replace('\', '/') } |
        Where-Object { $_ -match '^[^/]+/[^/]+\.resources\.dll$' })
    $workerFiles = @($allWorkerFiles | Where-Object {
        [IO.Path]::GetRelativePath($workerOutput, $_.FullName).Replace('\', '/') -notin $excludedWorkerSatellites
    })
    if ($workerFiles.Count -eq 0) { throw "Worker build output is empty: $workerOutput" }
    foreach ($workerFile in $workerFiles) {
        $relativeWorkerPath = [IO.Path]::GetRelativePath($workerOutput, $workerFile.FullName).Replace('\', '/')
        $entryName = "Worker/$relativeWorkerPath"
        $entry = $entries[$entryName]
        if ($null -eq $entry) { throw "VSIX is missing Worker build output '$relativeWorkerPath'." }
        $stream = $entry.Open()
        try {
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $packagedHash = [Convert]::ToHexString($sha.ComputeHash($stream)).ToLowerInvariant() } finally { $sha.Dispose() }
        }
        finally { $stream.Dispose() }
        $builtHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $workerFile.FullName).Hash.ToLowerInvariant()
        if ($packagedHash -ne $builtHash) { throw "VSIX Worker payload '$entryName' differs from build output." }
        $checks.Add([ordered]@{ entry = $entryName; sha256 = $packagedHash; status = 'passed' })
    }

    $workerRuntimeConfigEntry = $entries['Worker/Codex.VisualStudio.Worker.runtimeconfig.json']
    if ($null -eq $workerRuntimeConfigEntry) { throw 'VSIX is missing the Worker runtimeconfig file.' }
    $runtimeConfigReader = [IO.StreamReader]::new($workerRuntimeConfigEntry.Open())
    try { $workerRuntimeConfig = ConvertFrom-Json -InputObject $runtimeConfigReader.ReadToEnd() -ErrorAction Stop }
    finally { $runtimeConfigReader.Dispose() }
    if ($workerRuntimeConfig.runtimeOptions.rollForward -cne 'Minor') {
        $rollForward = if ($null -eq $workerRuntimeConfig.runtimeOptions.rollForward) { '<missing>' } else { [string]$workerRuntimeConfig.runtimeOptions.rollForward }
        throw "Packaged Worker runtimeconfig must set runtimeOptions.rollForward to 'Minor', found '$rollForward'."
    }
    $checks.Add([ordered]@{ entry = 'Worker/Codex.VisualStudio.Worker.runtimeconfig.json'; rollForward = 'Minor'; status = 'passed' })

    $xamlPath = Join-Path $root 'src/Codex.VisualStudio.Extension/ToolWindows/ChatToolWindowContent.xaml'
    $extensionDll = Join-Path $extensionOutput 'Codex.VisualStudio.Extension.dll'
    if (-not (Test-Path -LiteralPath $xamlPath -PathType Leaf)) { throw 'Remote UI XAML source file is missing.' }
    $extensionAssembly = [Reflection.Assembly]::LoadFrom($extensionDll)
    $resourceName = @($extensionAssembly.GetManifestResourceNames() | Where-Object { $_.EndsWith('ToolWindows.ChatToolWindowContent.xaml', [StringComparison]::Ordinal) }) | Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($resourceName)) { throw 'Built Extension assembly does not contain the embedded Remote UI XAML resource.' }
    $resourceStream = $extensionAssembly.GetManifestResourceStream($resourceName)
    if ($null -eq $resourceStream) { throw "Unable to read embedded XAML resource '$resourceName'." }
    try {
        $resourceBuffer = [IO.MemoryStream]::new()
        try { $resourceStream.CopyTo($resourceBuffer); $embeddedXaml = $resourceBuffer.ToArray() } finally { $resourceBuffer.Dispose() }
    }
    finally { $resourceStream.Dispose() }
    $sourceXaml = [IO.File]::ReadAllBytes($xamlPath)
    if ([Convert]::ToHexString($embeddedXaml) -cne [Convert]::ToHexString($sourceXaml)) { throw 'Embedded Remote UI XAML differs from its source file.' }
    $xamlHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($sourceXaml)).ToLowerInvariant()
    $checks.Add([ordered]@{ assemblyResource = $resourceName; sha256 = $xamlHash; status = 'passed' })

    $contractSource = Get-Content -LiteralPath (Join-Path $root 'src/Codex.VisualStudio.Contracts/WorkerContracts.cs') -Raw
    $contractMatch = [regex]::Match($contractSource, 'public const int Current = (?<version>\d+);')
    if (-not $contractMatch.Success) { throw 'Worker contract version declaration was not found.' }
    $sourceContractVersion = [int]$contractMatch.Groups['version'].Value
    # Update this gate in the same change as ContractVersions.Current.
    $expectedSourceContractVersion = 32
    if ($sourceContractVersion -ne $expectedSourceContractVersion) {
        throw "Source Worker contract v$sourceContractVersion does not match required v$expectedSourceContractVersion."
    }
    $contractsAssemblyPath = Join-Path $extensionOutput 'Codex.VisualStudio.Contracts.dll'
    $contractsAssembly = [Reflection.Assembly]::LoadFrom($contractsAssemblyPath)
    $contractVersionsType = $contractsAssembly.GetType('Codex.VisualStudio.Contracts.ContractVersions', $false, $false)
    if ($null -eq $contractVersionsType) { throw "Built contracts assembly does not contain ContractVersions: $contractsAssemblyPath" }
    $bindingFlags = [Reflection.BindingFlags]::Public -bor [Reflection.BindingFlags]::Static
    $contractVersionField = $contractVersionsType.GetField('Current', $bindingFlags)
    if ($null -eq $contractVersionField -or -not $contractVersionField.IsLiteral -or $contractVersionField.FieldType -ne [int]) {
        throw "Built contracts assembly does not expose ContractVersions.Current as a public integer constant: $contractsAssemblyPath"
    }
    $contractVersion = [int]$contractVersionField.GetRawConstantValue()
    if ($contractVersion -ne $sourceContractVersion) {
        throw "Built Worker contract v$contractVersion does not match source Worker contract v$sourceContractVersion."
    }
    $checks.Add([ordered]@{ source = 'WorkerContracts.cs'; contractVersion = $contractVersion; status = 'passed' })
}
finally { $archive.Dispose() }

$result = [ordered]@{
    schemaVersion = 1
    configuration = $Configuration
    vsix = [IO.Path]::GetFileName($package.FullName)
    sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $package.FullName).Hash.ToLowerInvariant()
    publisher = [string]$identity.Publisher
    version = [string]$identity.Version
    identity = [string]$identity.Id
    excludedWorkerSatellites = $excludedWorkerSatellites
    checks = @($checks)
    status = 'passed'
}
if (-not [string]::IsNullOrWhiteSpace($OutputPath)) {
    $fullOutput = [IO.Path]::GetFullPath($OutputPath)
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $fullOutput) | Out-Null
    [IO.File]::WriteAllText($fullOutput, (ConvertTo-Json $result -Depth 12) + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
}
$result | ConvertTo-Json -Depth 12
