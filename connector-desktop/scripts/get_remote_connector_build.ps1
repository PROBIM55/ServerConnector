#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9@._-]*$')][string]$Remote,
    [Parameter(Mandatory)][ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_./-]*$')][string]$Branch,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$IdentityFile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$commit = & git -C $repo rev-parse HEAD
if ($LASTEXITCODE -or $commit -cnotmatch '^[a-f0-9]{40}$') { throw 'Cannot read the local commit.' }
if (@(& git -C $repo status --porcelain).Count -or $LASTEXITCODE) { throw 'Commit the local changes before building.' }
$origin = 'https://github.com/PROBIM55/ServerConnector.git'
$remoteLine = & git -C $repo ls-remote --exit-code $origin "refs/heads/$Branch"
if ($LASTEXITCODE -or ($remoteLine -split '\s+')[0] -cne $commit) {
    throw "Push $commit to $Branch on GitHub before building."
}
$runId = [Guid]::NewGuid().ToString('N')
$sshOptions = @('-o', 'BatchMode=yes', '-o', 'StrictHostKeyChecking=yes', '-o', 'ConnectTimeout=10')
if ($IdentityFile) { $sshOptions += @('-i', (Resolve-Path -LiteralPath $IdentityFile).Path, '-o', 'IdentitiesOnly=yes') }

# Git and the build are serialized together so the source stays pinned throughout the build.
$remoteScript = @'
$ErrorActionPreference = 'Stop'
$root = 'C:/ConnectorBuild'
$repo = Join-Path $root 'src'
$pwsh = 'C:/PlatformRelease/tools/PowerShell7/pwsh.exe'
$origin = 'https://github.com/PROBIM55/ServerConnector.git'
$mutex = [Threading.Mutex]::new($false, 'Global\Structura.ConnectorDevelopmentCheckout.v1')
try {
    try { $locked = $mutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) { throw 'The Connector development checkout is busy.' }
    try {
        if ((& git -C $repo remote get-url origin) -cne $origin -or $LASTEXITCODE) { throw 'Unexpected build checkout origin.' }
        if (@(& git -C $repo status --porcelain).Count -or $LASTEXITCODE) { throw 'The build checkout is dirty.' }
        & git -C $repo fetch --no-tags origin 'refs/heads/__BRANCH__'
        if ($LASTEXITCODE) { throw 'GitHub fetch failed.' }
        if ((& git -C $repo rev-parse FETCH_HEAD) -cne '__COMMIT__' -or $LASTEXITCODE) {
            throw 'The requested branch moved before the build. Update the local checkout and try again.'
        }
        & git -C $repo checkout --detach '__COMMIT__'
        if ($LASTEXITCODE) { throw 'Could not check out the requested commit.' }
        Set-Location -LiteralPath $repo
        & $pwsh -NoProfile -NonInteractive -File 'connector-desktop/scripts/build_connector_development.ps1' -Commit '__COMMIT__' -RunId '__RUN__'
        if ($LASTEXITCODE) { exit $LASTEXITCODE }
    } finally { $mutex.ReleaseMutex() }
} finally { $mutex.Dispose() }
'@
$remoteScript = $remoteScript.Replace('__BRANCH__', $Branch).Replace('__COMMIT__', $commit).Replace('__RUN__', $runId)
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($remoteScript))
& ssh.exe @sshOptions $Remote powershell.exe -NoProfile -NonInteractive -EncodedCommand $encoded
if ($LASTEXITCODE) { throw "Remote build $runId failed." }

$directory = New-Item -ItemType Directory -Path (Join-Path $OutputDirectory $runId) -Force
$name = 'PlatformConnector-win-x64.zip'
$remoteFile = '{0}:C:/ConnectorBuild/runs/{1}/{2}' -f $Remote, $runId, $name
foreach ($suffix in @('.sha256', '')) {
    & scp.exe @sshOptions "$remoteFile$suffix" (Join-Path $directory.FullName "$name$suffix")
    if ($LASTEXITCODE) { throw "Transfer failed. Run $runId is available on the build server." }
}
$archive = Join-Path $directory.FullName $name
$expected = (Get-Content -LiteralPath "$archive.sha256" -Raw).Trim()
if ($expected -cnotmatch '^[A-F0-9]{64}$' -or (Get-FileHash -LiteralPath $archive).Hash -cne $expected) {
    throw 'The downloaded archive SHA-256 does not match the server.'
}
[pscustomobject]@{ Commit = $commit; RunId = $runId; Archive = $archive; Sha256 = $expected }
