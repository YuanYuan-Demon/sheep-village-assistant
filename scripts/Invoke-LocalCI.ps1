#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidatePattern('^(HEAD|[a-fA-F0-9]{40}|[a-fA-F0-9]{64})$')]
    [string] $Revision
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'The Avalonia Windows smoke test requires Windows.' }
$root = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $root
$snapshot = $null
$oldPath = $env:PATH
$oldDotnet = $env:DOTNET_ROOT
try {
    $act = git rev-parse --path-format=absolute --git-path local-ci/act/act.exe
    if ($LASTEXITCODE -ne 0) { throw 'Cannot locate the Git directory.' }
    if (-not (Test-Path -LiteralPath $act -PathType Leaf)) {
        $act = (Get-Command act.exe -CommandType Application -ErrorAction SilentlyContinue).Source
        if (-not $act) { throw 'Install act with winget install --id nektos.act --exact.' }
    }

    # A machine-wide .NET runtime may precede the per-user SDK on PATH.
    $userSdk = Join-Path $HOME '.dotnet'
    if (Test-Path "$userSdk/sdk/10.0.*") {
        $env:DOTNET_ROOT = $userSdk
        $env:PATH = "$userSdk;$oldPath"
    }
    if (-not (dotnet --list-sdks | Where-Object { $_ -match '^10\.' })) {
        throw 'Install the .NET 10 SDK before running local CI.'
    }

    $source = $root
    if ($Revision) {
        # A local clone gives act the exact Git revision, without bringing in unstaged changes.
        $snapshot = Join-Path ([IO.Path]::GetTempPath()) ("sheep-ci-" + [guid]::NewGuid().ToString('N'))
        [IO.Directory]::CreateDirectory($snapshot) | Out-Null
        $source = Join-Path $snapshot 'source'
        git clone --quiet --no-checkout --no-hardlinks -- $root $source
        if ($LASTEXITCODE -ne 0) { throw 'Cannot create local CI checkout.' }
        git -C $source checkout --quiet --detach $Revision
        if ($LASTEXITCODE -ne 0) { throw "Cannot check out $Revision." }
    }

    $options = @(
        'workflow_dispatch', '-C', $source, '-W', '.github/workflows/dotnet.yml', '-j', 'verify',
        '-P', 'windows-latest=-self-hosted', '--no-cache-server', '--container-daemon-socket=-',
        '--action-offline-mode', '--env', 'DOTNET_CLI_TELEMETRY_OPTOUT=1'
    )
    if ($env:DOTNET_ROOT) { $options += @('--env', "DOTNET_ROOT=$env:DOTNET_ROOT") }
    & $act @options
    if ($LASTEXITCODE -ne 0) { throw "Local workflow failed (act exit $LASTEXITCODE)." }
}
finally {
    $env:PATH = $oldPath
    $env:DOTNET_ROOT = $oldDotnet
    Pop-Location
    if ($snapshot -and (Test-Path -LiteralPath $snapshot)) {
        $dir = Get-Item -LiteralPath $snapshot
        if ($dir.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
            $dir.Name -match '^sheep-ci-[a-f0-9]{32}$' -and -not $dir.LinkType) {
            Remove-Item -LiteralPath $dir.FullName -Recurse -Force
        }
    }
}
