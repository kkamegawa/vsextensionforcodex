#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$VsixPath,
    [ValidatePattern('^\d+\.\d+$')][string]$ExpectedVisualStudioMinor = '18.12',
    [string]$EvidencePath,
    [switch]$KeepArtifacts
)

$ErrorActionPreference = 'Stop'

function Get-CommandOutput {
    param([Parameter(Mandatory)][string]$FilePath, [string[]]$ArgumentList = @())

    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $FilePath
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $ArgumentList) { [void]$start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::new()
    try {
        $process.StartInfo = $start
        if (-not $process.Start()) { throw 'A required verification process could not be started.' }
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(30000)) { $process.Kill($true); [void]$process.WaitForExit(5000); throw 'A required verification command timed out.' }
        $stdout = $stdoutTask.GetAwaiter().GetResult()
        [void]$stderrTask.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw 'A required verification command failed.' }
        return $stdout.Trim()
    }
    finally { $process.Dispose() }
}

function Get-SafeDiagnosticHead {
    param([Parameter(Mandatory)][string]$Text)

    foreach ($entry in [Environment]::GetEnvironmentVariables().GetEnumerator()) {
        if ($entry.Key -match '(?i)(TOKEN|SECRET|PASSWORD|API_KEY|CREDENTIAL)' -and $entry.Value -is [string] -and $entry.Value.Length -gt 0) {
            $Text = $Text.Replace([string]$entry.Value, '[redacted]')
        }
    }
    $lines = @($Text -split '\r?\n' | Select-Object -First 8)
    $safe = [regex]::Replace(($lines -join ' | '), '(?i)\b[A-Z]:\\[^\r\n,;]+|\\\\[^\r\n,;]+', '[path]')
    if ($safe.Length -gt 1200) { $safe = $safe.Substring(0, 1200) }
    if (-not $safe) { return '<empty>' }
    return $safe
}

function Remove-OwnedRunDirectory {
    param([Parameter(Mandatory)][string]$RepositoryRoot, [Parameter(Mandatory)][string]$RunDirectory)

    $expectedParent = [IO.Path]::GetFullPath((Join-Path $RepositoryRoot 'artifacts/worker-startup')).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $resolvedRun = [IO.Path]::GetFullPath($RunDirectory)
    $actualParent = [IO.Path]::GetDirectoryName($resolvedRun).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $leaf = [IO.Path]::GetFileName($resolvedRun)
    if (-not [string]::Equals($actualParent, $expectedParent, [StringComparison]::OrdinalIgnoreCase) -or $leaf -notmatch '^[0-9a-f]{32}$') {
        throw 'Refusing to remove an unowned Worker smoke folder.'
    }
    if (Test-Path -LiteralPath $resolvedRun -PathType Container) { Remove-Item -LiteralPath $resolvedRun -Recurse -Force }
}

function Get-RequiredVisualStudioInstall {
    param([Parameter(Mandatory)][string]$ExpectedMinor)

    if (-not $IsWindows) { throw 'This packaged Worker check requires Windows.' }
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw 'Visual Studio Installer discovery is unavailable.' }

    $minimum = [version]($ExpectedMinor + '.0')
    $maximum = [version]('{0}.{1}.0' -f $minimum.Major, ($minimum.Minor + 1))
    $range = '[{0},{1})' -f $minimum.ToString(2), $maximum.ToString(2)
    $installations = [Collections.Generic.List[object]]::new()
    foreach ($product in @('Enterprise', 'Professional', 'Community')) {
        $productId = 'Microsoft.VisualStudio.Product.' + $product
        $version = Get-CommandOutput -FilePath $vswhere -ArgumentList @('-latest', '-prerelease', '-products', $productId, '-version', $range, '-property', 'installationVersion')
        if (-not $version) { continue }
        $installPath = Get-CommandOutput -FilePath $vswhere -ArgumentList @('-latest', '-prerelease', '-products', $productId, '-version', $range, '-property', 'installationPath')
        if (-not $installPath) { throw 'Visual Studio discovery returned an installation without a path.' }
        $installations.Add([pscustomobject]@{ Version = $version; InstallPath = $installPath; Product = $productId })
    }
    if ($installations.Count -ne 1) {
        throw "Expected exactly one complete Enterprise, Professional, or Community IDE in version range $ExpectedMinor.x."
    }
    $parsedVersion = [version]$installations[0].Version
    if ($parsedVersion.Major -ne $minimum.Major -or $parsedVersion.Minor -ne $minimum.Minor) {
        throw 'Discovered Visual Studio version does not match the requested minor version.'
    }
    return [pscustomobject]@{ Version = $parsedVersion.ToString(); InstallPath = $installations[0].InstallPath; Product = $installations[0].Product }
}

function Expand-WorkerPayload {
    param([Parameter(Mandatory)][string]$ArchivePath, [Parameter(Mandatory)][string]$Destination)

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    $base = [IO.Path]::GetFullPath($Destination).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $totalBytes = [long]0
    $entryCount = 0
    try {
        foreach ($entry in $archive.Entries) {
            $entryName = $entry.FullName.Replace('\', '/')
            if (-not $entryName.StartsWith('Worker/', [StringComparison]::Ordinal)) { continue }
            if ($entryName.EndsWith('/')) { continue }
            $relative = $entryName.Substring('Worker/'.Length)
            if ([string]::IsNullOrWhiteSpace($relative) -or [IO.Path]::IsPathRooted($relative) -or $relative.Split('/') -contains '..') {
                throw 'Worker payload contains an unsafe archive entry.'
            }
            $target = [IO.Path]::GetFullPath((Join-Path $Destination ($relative.Replace('/', [IO.Path]::DirectorySeparatorChar))))
            if (-not $target.StartsWith($base, [StringComparison]::OrdinalIgnoreCase)) { throw 'Worker payload entry escapes its extraction folder.' }
            if (-not $seen.Add($relative)) { throw 'Worker payload contains duplicate entries.' }
            if (++$entryCount -gt 500 -or $entry.Length -gt 100MB) {
                throw 'Worker payload exceeds the extraction safety limits.'
            }
            $parent = [IO.Path]::GetDirectoryName($target)
            [void][IO.Directory]::CreateDirectory($parent)
            $input = $entry.Open()
            $output = [IO.File]::Open($target, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            $buffer = [byte[]]::new(64KB)
            $entryBytes = [long]0
            try {
                while (($read = $input.Read($buffer, 0, $buffer.Length)) -gt 0) {
                    $entryBytes += $read
                    $totalBytes += $read
                    if ($entryBytes -gt 100MB -or $totalBytes -gt 500MB) {
                        throw 'Worker payload exceeds the extraction safety limits.'
                    }
                    $output.Write($buffer, 0, $read)
                }
            }
            finally { $output.Dispose(); $input.Dispose() }
        }
    }
    finally { $archive.Dispose() }

    foreach ($required in @('Codex.VisualStudio.Worker.dll', 'Codex.VisualStudio.Worker.runtimeconfig.json', 'Codex.VisualStudio.Contracts.dll', 'StreamJsonRpc.dll')) {
        if (-not $seen.Contains($required)) { throw 'VSIX is missing a required packaged Worker file.' }
    }
    $runtimeConfig = Get-Content -LiteralPath (Join-Path $Destination 'Codex.VisualStudio.Worker.runtimeconfig.json') -Raw | ConvertFrom-Json
    if ($runtimeConfig.runtimeOptions.rollForward -cne 'Minor' -or $runtimeConfig.runtimeOptions.framework.name -cne 'Microsoft.NETCore.App' -or $runtimeConfig.runtimeOptions.framework.version -notlike '10.*') {
        throw 'Packaged Worker runtime configuration does not request .NET 10 minor roll-forward.'
    }
}

function Start-OwnedProcess {
    param([Parameter(Mandatory)][Diagnostics.ProcessStartInfo]$StartInfo)
    $process = [Diagnostics.Process]::new()
    try {
        $process.StartInfo = $StartInfo
        if (-not $process.Start()) { throw 'A required verification process could not be started.' }
        return $process
    }
    catch { $process.Dispose(); throw }
}

if (-not (Test-Path -LiteralPath $VsixPath -PathType Leaf)) { throw 'The specified VSIX file does not exist.' }
$resolvedVsix = (Resolve-Path -LiteralPath $VsixPath).Path
$vsixHash = (Get-FileHash -LiteralPath $resolvedVsix -Algorithm SHA256).Hash.ToLowerInvariant()
$install = Get-RequiredVisualStudioInstall -ExpectedMinor $ExpectedVisualStudioMinor
$runtimeHost = Join-Path $install.InstallPath 'dotnet/net10.0/runtime/dotnet.exe'
if (-not (Test-Path -LiteralPath $runtimeHost -PathType Leaf)) { throw 'The expected .NET 10 runtime host is missing from the selected Visual Studio installation.' }
$runtimeList = Get-CommandOutput -FilePath $runtimeHost -ArgumentList @('--list-runtimes')
$runtimeVersions = @([regex]::Matches($runtimeList, '(?m)^Microsoft\.NETCore\.App\s+(10\.\d+\.\d+)\s+') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
if ($runtimeVersions.Count -eq 0) { throw 'The selected Visual Studio runtime host does not provide .NET 10.' }

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$commit = 'unknown'
$gitApplication = Get-Command git -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if ($null -ne $gitApplication) {
    try {
        $candidateCommit = Get-CommandOutput -FilePath $gitApplication.Source -ArgumentList @('-C', $repoRoot, 'rev-parse', 'HEAD')
        if ($candidateCommit -match '^[0-9a-f]{40}$') { $commit = $candidateCommit }
    }
    catch { $commit = 'unknown' }
}
$runRoot = Join-Path $repoRoot ('artifacts/worker-startup/' + [guid]::NewGuid().ToString('N'))
try {
    $workerFolder = Join-Path $runRoot 'Worker'
    [void][IO.Directory]::CreateDirectory($workerFolder)
    Expand-WorkerPayload -ArchivePath $resolvedVsix -Destination $workerFolder
    $workerDllPath = Join-Path $workerFolder 'Codex.VisualStudio.Worker.dll'
    $workerHash = (Get-FileHash -LiteralPath $workerDllPath -Algorithm SHA256).Hash.ToLowerInvariant()

    $probeProject = Join-Path $PSScriptRoot 'helpers/WorkerStartupProbe/WorkerStartupProbe.csproj'
    $probeOutput = Join-Path $runRoot 'probe'
    $buildStart = [Diagnostics.ProcessStartInfo]::new()
    $buildStart.FileName = 'dotnet'
    $buildStart.WorkingDirectory = $repoRoot
    $buildStart.UseShellExecute = $false
    $buildStart.CreateNoWindow = $true
    $buildStart.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $buildStart.RedirectStandardOutput = $true
    $buildStart.RedirectStandardError = $true
    foreach ($argument in @('build', $probeProject, '--configuration', 'Release', '--output', $probeOutput, ('-p:WorkerPayloadDirectory=' + $workerFolder), '-nodeReuse:false', '-p:UseSharedCompilation=false', '--nologo', '-v:q')) { [void]$buildStart.ArgumentList.Add($argument) }
    $buildProcess = Start-OwnedProcess -StartInfo $buildStart
    try {
        $buildOut = $buildProcess.StandardOutput.ReadToEndAsync()
        $buildErr = $buildProcess.StandardError.ReadToEndAsync()
        if (-not $buildProcess.WaitForExit(120000)) { $buildProcess.Kill($true); [void]$buildProcess.WaitForExit(5000); throw 'The packaged Worker RPC probe build timed out.' }
        $buildOutput = $buildOut.GetAwaiter().GetResult()
        $buildError = $buildErr.GetAwaiter().GetResult()
        if ($buildProcess.ExitCode -ne 0) {
            $safeBuildOutput = Get-SafeDiagnosticHead -Text ($buildOutput + "`n" + $buildError)
            throw "The packaged Worker RPC probe build failed (exit $($buildProcess.ExitCode)): $safeBuildOutput"
        }
    }
    finally { $buildProcess.Dispose() }

    $pipeName = 'codex-worker-startup-' + [guid]::NewGuid().ToString('N')
    $probeStart = [Diagnostics.ProcessStartInfo]::new()
    $probeStart.FileName = 'dotnet'
    $probeStart.WorkingDirectory = $repoRoot
    $probeStart.UseShellExecute = $false
    $probeStart.CreateNoWindow = $true
    $probeStart.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $probeStart.RedirectStandardOutput = $true
    $probeStart.RedirectStandardError = $true
    foreach ($argument in @((Join-Path $probeOutput 'WorkerStartupProbe.dll'), $runtimeHost, $workerDllPath, $pipeName, '30')) { [void]$probeStart.ArgumentList.Add($argument) }
    $probeProcess = Start-OwnedProcess -StartInfo $probeStart
    try {
        $stateTask = $probeProcess.StandardOutput.ReadToEndAsync()
        $errorTask = $probeProcess.StandardError.ReadToEndAsync()
        if (-not $probeProcess.WaitForExit(45000)) {
            $probeProcess.Kill($true)
            [void]$probeProcess.WaitForExit(5000)
            throw 'Packaged Worker did not answer the status RPC within the timeout.'
        }
        $state = $stateTask.GetAwaiter().GetResult().Trim()
        $probeError = $errorTask.GetAwaiter().GetResult().Trim()
        $statusParts = $state -split "`t", 2
        $validStates = @('Disconnected', 'Connecting', 'Ready', 'Busy', 'WaitingForApproval', 'Degraded', '0', '1', '2', '3', '4', '5')
        if ($probeProcess.ExitCode -ne 0 -or $statusParts.Count -ne 2 -or $statusParts[0] -notmatch '^\d+$' -or [int]$statusParts[0] -lt 1 -or $statusParts[1] -notin $validStates) {
            $safeProbeError = Get-SafeDiagnosticHead -Text $probeError
            throw "Packaged Worker status RPC failed validation (probe exit $($probeProcess.ExitCode), diagnostics '$safeProbeError', state '$state')."
        }
        $contractVersion = [int]$statusParts[0]
        $state = $statusParts[1]
    }
    finally { $probeProcess.Dispose() }

    $evidence = [ordered]@{
        commit = $commit
        visualStudioVersion = $install.Version
        visualStudioProduct = $install.Product -replace '^Microsoft\.VisualStudio\.Product\.', ''
        dotnetRuntimesAvailable = $runtimeVersions
        vsixSha256 = $vsixHash
        workerSha256 = $workerHash
        statusRpc = 'worker/status'
        contractVersion = $contractVersion
        workerState = $state
        result = 'passed'
    }
    if ($EvidencePath) {
        $evidenceDirectory = Split-Path -Parent $EvidencePath
        if ($evidenceDirectory) { [void][IO.Directory]::CreateDirectory($evidenceDirectory) }
        $evidence | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $EvidencePath -Encoding utf8
    }
    $evidence | ConvertTo-Json -Compress
}
finally {
    if (-not $KeepArtifacts) { Remove-OwnedRunDirectory -RepositoryRoot $repoRoot -RunDirectory $runRoot }
}
