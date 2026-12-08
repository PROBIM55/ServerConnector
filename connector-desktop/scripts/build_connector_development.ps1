#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{40}$')][string]$Commit,
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{32}$')][string]$RunId,
    [switch]$BuildChild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$buildRoot = Split-Path -Parent $repo
$run = Join-Path $buildRoot "runs/$RunId"
$guard = Join-Path $PSScriptRoot 'resource-guard/platform-build-guard.cs'
$guardHash = '99F6D32467F46042A367FAD6383D088432C54A9E181E72A92D397A314A1A4C09'
if ((Get-FileHash -LiteralPath $guard).Hash -cne $guardHash) { throw 'The shared process-tree guard changed.' }
Add-Type -Path $guard

if ($BuildChild) {
    if (![PlatformBuild.Guard]::IsProtected()) { throw 'Use the guarded build entry point.' }
    $project = Join-Path $repo 'connector-desktop/Connector.Desktop/Connector.Desktop.csproj'
    $testProject = Join-Path $repo 'connector-desktop/Connector.Desktop.Tests/Connector.Desktop.Tests.csproj'
    $smokeProject = Join-Path $PSScriptRoot 'ui-smoke/UiSmoke.csproj'
    $app = Join-Path $run 'app'
    $smoke = Join-Path $run 'smoke'
    $artifacts = Join-Path $run 'obj'
    $sequential = @('-m:1', '-nodeReuse:false', '-p:BuildInParallel=false', '-p:UseSharedCompilation=false')
    $publish = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        '-p:RestoreLockedMode=true', '-p:Version=1.1.16-dev', '-p:RuntimeFrameworkVersion=8.0.32',
        '--artifacts-path', $artifacts)
    $dotnet = Join-Path $buildRoot 'dotnet/dotnet.exe'
    $sdk = & $dotnet --version
    if ($LASTEXITCODE -or $sdk -cne (Get-Content -LiteralPath (Join-Path $repo 'global.json') -Raw | ConvertFrom-Json).sdk.version) {
        throw 'The build root must have the SDK version pinned in global.json.'
    }
    & (Join-Path $PSScriptRoot 'verify_source_boundaries.ps1')
    & $dotnet publish $project @publish @sequential -o $app
    if ($LASTEXITCODE) { throw 'Desktop publish failed.' }
    # The SSH session has no interactive Windows profile for DPAPI CurrentUser protection.
    # PlatformSettingsPersistenceTests still run in the normal Windows CI suite.
    $testClasses = @('AtomicSettingsSaveTests', 'ParallelSettingsTests', 'SettingsUpgradeCompatibilityTests',
        'CommonConnectionRecoveryTests', 'CommonAccessRuntimeTests', 'ConnectorBrowserSignInTests')
    $filter = $testClasses.ForEach({ "FullyQualifiedName~$_" }) -join '|'
    & $dotnet test $testProject -c Release @sequential --artifacts-path $artifacts -p:RestoreLockedMode=true --filter $filter --logger 'trx;LogFileName=settings-and-recovery.trx' --results-directory $run
    if ($LASTEXITCODE) { throw 'Desktop settings and connection regression tests failed.' }

    # Keep the existing isolated WPF/WebView test beside the app image it exercises.
    & $dotnet publish $smokeProject @publish @sequential -o $smoke
    if ($LASTEXITCODE) { throw 'UI smoke publish failed.' }
    foreach ($name in @('Connector.Desktop.dll', 'Connector.Desktop.exe')) {
        if (!(Test-Path -LiteralPath (Join-Path $app $name) -PathType Leaf)) { throw "Incomplete app image: $name." }
    }
    foreach ($file in Get-ChildItem -LiteralPath $smoke -File -Filter 'UiSmoke.*') {
        Copy-Item -LiteralPath $file.FullName -Destination $app
    }
    return
}

if ((& git -C $repo rev-parse HEAD) -cne $Commit -or $LASTEXITCODE) { throw 'The checkout does not match the requested commit.' }
. (Join-Path $PSScriptRoot 'connector_local_build_policy.ps1')
$memory = [PlatformBuild.Guard]::ReadMemory()
$policy = Get-ConnectorLocalBuildPolicy $memory.AvailablePhysical $memory.AvailableCommit
if (!$policy.CanStart) { throw 'The build needs 8.5 GiB of available physical memory and 6 GiB of available commit.' }
if ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($buildRoot)).AvailableFreeSpace -lt 4GB) {
    throw 'Less than 4 GiB is available on the build drive.'
}
if (Test-Path -LiteralPath $run) { throw 'The requested run directory already exists.' }
New-Item -ItemType Directory -Path $run -Force | Out-Null
$env:DOTNET_CLI_HOME = Join-Path $buildRoot 'dotnet-home'
$env:NUGET_PACKAGES = Join-Path $buildRoot 'nuget'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:MSBUILDDISABLENODEREUSE = '1'
try {
    $arguments = @('-NoProfile', '-NonInteractive', '-File', $PSCommandPath, '-Commit', $Commit, '-RunId', $RunId, '-BuildChild')
    $result = [PlatformBuild.Guard]::RunWithPolicy((Get-Process -Id $PID).Path, $arguments, $repo,
        'connector-development-build', 0, $null, $policy.JobMemoryBytes, $policy.ReserveBytes,
        $policy.CpuPercent, [PlatformBuild.Guard]::MutexName,
        [Func[PlatformBuild.Guard+Memory]]{ [PlatformBuild.Guard]::ReadMemory() })
    if ($result) { throw "Development build failed (exit $result)." }

    $app = Join-Path $run 'app'
    @{ commit = $Commit; runId = $RunId; kind = 'desktop-development'; architecture = 'win-x64' } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $app 'build.json')
    Copy-Item -LiteralPath (Join-Path $run 'settings-and-recovery.trx') -Destination $app
    $archive = Join-Path $run 'PlatformConnector-win-x64.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($app, $archive, [IO.Compression.CompressionLevel]::Fastest, $false)
    (Get-FileHash -LiteralPath $archive).Hash | Set-Content -LiteralPath "$archive.sha256"
}
finally {
    foreach ($name in @('app', 'smoke', 'obj')) {
        $directory = Join-Path $run $name
        if (Test-Path -LiteralPath $directory) {
            $item = Get-Item -LiteralPath $directory
            if (!$item.FullName.StartsWith($run + '\', [StringComparison]::OrdinalIgnoreCase) -or
                ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "Refusing to clean up unexpected build path: $directory"
            }
            Remove-Item -LiteralPath $item.FullName -Recurse -Force
        }
    }
}
