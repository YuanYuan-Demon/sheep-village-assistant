#Requires -Version 7.0
[CmdletBinding()]
param(
    [string]$AndroidSdk = $env:ANDROID_HOME,
    [string]$JavaSdk = $env:JAVA_HOME,
    [string]$DotNet = 'dotnet',
    [string]$OutputDirectory = 'publish'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$IsWindows) { throw 'The Windows UI regressions and smoke test require Windows x64.' }
if (!$AndroidSdk -or !$JavaSdk) { throw 'Specify -AndroidSdk and -JavaSdk or set ANDROID_HOME and JAVA_HOME.' }
$AndroidSdk = (Resolve-Path $AndroidSdk).Path
$JavaSdk = (Resolve-Path $JavaSdk).Path
$tools = Join-Path $AndroidSdk 'build-tools/36.0.0'
foreach ($file in @("$tools/lib/apksigner.jar", "$tools/aapt2.exe", "$tools/zipalign.exe", "$JavaSdk/bin/java.exe", "$JavaSdk/bin/javac.exe")) {
    if (!(Test-Path $file -PathType Leaf)) { throw "Missing build dependency: $file" }
}
function Run([string]$Program, [string[]]$Parameters) {
    & $Program @Parameters
    if ($LASTEXITCODE -ne 0) { throw "$Program failed: $LASTEXITCODE" }
}
function Close-ProjectAssistant {
    $root = $PWD.Path.TrimEnd('\') + '\'
    $target = Join-Path ([IO.Path]::GetFullPath($OutputDirectory, $PWD.Path)) 'Windows/SheepAssistant.exe'
    foreach ($app in Get-Process -Name SheepAssistant -ErrorAction SilentlyContinue) {
        $path = $app.Path
        if (!$path -or ($path -ne $target -and !$path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase))) { continue }
        Write-Host "Closing $path (PID $($app.Id))..."
        # Allow the normal exit handler to flush pending edits; never discard a save prompt.
        if (!$app.HasExited) { [void]$app.CloseMainWindow() }
        if (!$app.WaitForExit(30000)) { throw "Please resolve any save prompt and close $path before publishing." }
    }
}
# Publish into an isolated staging directory, never into a previous build.
$stage = Join-Path ($env:PI_SCRATCH_DIR ?? [IO.Path]::GetTempPath()) ("sheep-dual-" + [Guid]::NewGuid().ToString('N'))
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    Close-ProjectAssistant
    $windows = Join-Path $stage 'Windows'
    $android = Join-Path $stage 'Android'
    $zip = Join-Path $stage 'SheepAssistant-Avalonia-win-x64.zip'
    foreach ($suite in 'SheepAssistant.Tests', 'SheepAssistant.Client.Tests') {
        Run $DotNet @('run', '--project', "tests/$suite", '-c', 'Release')
    }
    # Build sequentially: both entrypoints write the same Client intermediate files.
    Run $DotNet @('publish', 'src/SheepAssistant.Windows', '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-o', $windows)
    $smoke = Start-Process -FilePath (Join-Path $windows 'SheepAssistant.exe') -ArgumentList '--offline-smoke' -PassThru
    if (!$smoke.WaitForExit(45000) -or $smoke.ExitCode -ne 0) { throw 'EXE offline smoke failed.' }
    Write-Host 'Windows offline smoke passed.'
    # The archive has no outer folder. Omit native debug symbols (over 100 MB).
    $archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ChildItem -LiteralPath $windows -Recurse -File) {
            if ($file.Extension -in '.pdb', '.xml') { continue }
            $entry = [IO.Path]::GetRelativePath($windows, $file.FullName).Replace('\', '/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $entry)
        }
    } finally { $archive.Dispose() }
    Run $DotNet @('run', '--no-build', '--project', 'tests/SheepAssistant.Client.Tests', '-c', 'Release', '--', '--verify-zip', $zip)
    Run $DotNet @('publish', 'src/SheepAssistant.Android', '-c', 'Release', "-p:AndroidSdkDirectory=$AndroidSdk", "-p:JavaSdkDirectory=$JavaSdk", '-o', $android)
    $signed = Join-Path $android 'com.sheepassistant.mobile-Signed.apk'
    Run "$JavaSdk/bin/java.exe" @('-jar', "$tools/lib/apksigner.jar", 'verify', '--verbose', '--print-certs', $signed)
    Run "$tools/zipalign.exe" @('-c', '-P', '16', '4', $signed)
    $manifest = (Run "$tools/aapt2.exe" @('dump', 'badging', $signed)) -join "`n"
    foreach ($marker in @("package: name='com.sheepassistant.mobile'", "targetSdkVersion:'36'", 'launchable-activity:', "'arm64-v8a'", "'x86_64'")) {
        if (!$manifest.Contains($marker)) { throw "APK missing $marker" }
    }
    Write-Host 'APK package checks passed. Local test certificate only; not for public distribution.'
    # The user may have reopened the app while the tests and builds ran.
    Close-ProjectAssistant
    $out = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, (Join-Path $out 'Windows'), $true)
    Copy-Item -LiteralPath $zip -Destination $out -Force
    Copy-Item -LiteralPath $signed -Destination (Join-Path $out 'SheepAssistant-Android-test.apk') -Force
    Write-Host "Windows/SheepAssistant.exe, Windows ZIP and Android test APK saved to $out"
} finally {
    Pop-Location
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
