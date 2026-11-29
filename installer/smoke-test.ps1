<#
.SYNOPSIS
    Installs a built setup for the current user into a temporary folder, checks the result, runs
    the installed command line program and uninstalls it again.

.DESCRIPTION
    Catches what compiling alone cannot: a script that compiles but fails at install time, files
    missing from the payload, an application that does not start, or an uninstaller that leaves
    things behind. Runs without administrator rights and without any window.

    On a machine where UEBulkExport is really installed, test a build made with
    `build.ps1 -TestIdentity`, so the real installation is left alone.

.EXAMPLE
    ./installer/smoke-test.ps1 -Installer artifacts/installer/UEBulkExport-2.1.0-win-x64-setup.exe
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Installer,
    # Where to install. Defaults to a fresh folder under the temporary directory.
    [string]$Directory = [System.IO.Path]::Combine(
        [System.IO.Path]::GetTempPath(), "uebulkexport-smoke-" + [guid]::NewGuid().ToString('N')),
    # Optional id of a plugin package expected under <install>/plugins after Setup completes.
    [string]$ExpectedPluginId,
    # Optional cooked fixture with at least one recoverable Blueprint.
    [string]$DumpSource,
    [string]$UnrealEditor,
    [string]$DumpGame = '5.8'
)

$ErrorActionPreference = 'Stop'
$Installer = (Resolve-Path $Installer).Path
if ($DumpSource -or $UnrealEditor) {
    if (!$DumpSource -or !$UnrealEditor) { throw 'Supply -DumpSource and -UnrealEditor together.' }
    $DumpSource = (Resolve-Path -LiteralPath $DumpSource).Path
    $UnrealEditor = (Resolve-Path -LiteralPath $UnrealEditor).Path
}
$Directory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Directory)
if (Test-Path -LiteralPath $Directory) {
    throw "The smoke test requires a fresh destination: $Directory"
}
$log = Join-Path ([System.IO.Path]::GetTempPath()) "uebulkexport-smoke-$([guid]::NewGuid().ToString('N')).log"
$failures = [System.Collections.Generic.List[string]]::new()

function Check {
    param([string]$What, [bool]$Ok)
    if ($Ok) { Write-Host "  ok    $What" } else { Write-Host "  FAIL  $What"; $failures.Add($What) }
}

# The version the installer is meant to carry, from its file name.
$expectedVersion = if ((Split-Path $Installer -Leaf) -match 'UEBulkExport-(?<v>\d+\.\d+\.\d+)') { $Matches.v } else { $null }

Write-Host "==> Install $(Split-Path $Installer -Leaf) into $Directory"
$process = Start-Process -FilePath $Installer -Wait -PassThru -WindowStyle Hidden -ArgumentList @(
    '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CURRENTUSER', '/TYPE=full', '/TASKS=""',
    "/DIR=`"$Directory`"", "/LOG=`"$log`"")
Check "installer exits with 0 (got $($process.ExitCode))" ($process.ExitCode -eq 0)

foreach ($file in 'UEBulkExport.exe', 'UEBulkExport.Cli.exe', 'UEBulkExport.Core.dll', 'CUE4Parse-Natives.dll',
    'SixLabors.ImageSharp.dll', 'installer.json', 'unins000.exe', 'docs\mappings.md', 'LICENSE') {
    Check "installed $file" (Test-Path -LiteralPath (Join-Path $Directory $file) -PathType Leaf)
}
$imageSharp = Join-Path $Directory 'SixLabors.ImageSharp.dll'
if (Test-Path -LiteralPath $imageSharp -PathType Leaf) {
    $fileVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($imageSharp).FileVersion
    $imageVersion = $null
    $patched = [version]::TryParse($fileVersion, [ref] $imageVersion) -and $imageVersion -ge [version]'3.2.0'
    Check "installed ImageSharp is 3.2.0 or later (got $fileVersion)" $patched
}
if ($ExpectedPluginId) {
    Check "installed plugin $ExpectedPluginId" (Test-Path (Join-Path $Directory "plugins\$ExpectedPluginId\plugin.json"))
}

$cli = Join-Path $Directory 'UEBulkExport.Cli.exe'
if (Test-Path $cli) {
    $output = (& $cli --version | Out-String).Trim()
    Check "installed CLI runs (--version: '$output')" ($LASTEXITCODE -eq 0)
    if ($expectedVersion) { Check "installed CLI reports $expectedVersion" ($output -match [regex]::Escape($expectedVersion)) }
    if ($DumpSource) {
        $dumpRoot = Join-Path ([System.IO.Path]::GetTempPath()) "uebulkexport-installed-dump-$([guid]::NewGuid().ToString('N'))"
        try {
            & $cli blueprint dump --out $dumpRoot --editor $UnrealEditor --paks $DumpSource --game $DumpGame
            $dumpExit = $LASTEXITCODE
            Check "installed CLI completes the dump (got $dumpExit)" ($dumpExit -in 0, 2)
            $reports = @(Get-ChildItem -LiteralPath $dumpRoot -Filter recovery-result.json -Recurse -File -ErrorAction SilentlyContinue)
            Check "one recovery result under $dumpRoot" ($reports.Count -eq 1)
            if ($reports.Count -eq 1) {
                $result = Get-Content -LiteralPath $reports[0].FullName -Raw | ConvertFrom-Json
                $projectExists = $result.project -and (Test-Path -LiteralPath (Join-Path $reports[0].DirectoryName $result.project) -PathType Leaf)
                Check 'the dump contains a recovered Unreal project' $projectExists
            }
        }
        catch {
            Check "installed CLI dump: $($_.Exception.Message)" $false
        }
    }
}

Write-Host '==> Uninstall'
$uninstaller = Join-Path $Directory 'unins000.exe'
if (Test-Path $uninstaller) {
    Start-Process -FilePath $uninstaller -Wait -WindowStyle Hidden -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' | Out-Null
    # The uninstaller hands over to a copy of itself and returns at once; wait for the real work.
    $deadline = (Get-Date).AddMinutes(2)
    while ((Test-Path (Join-Path $Directory 'UEBulkExport.exe')) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    Start-Sleep -Seconds 2
    Check 'application removed' (-not (Test-Path (Join-Path $Directory 'UEBulkExport.exe')))
    Check 'installer.json removed' (-not (Test-Path (Join-Path $Directory 'installer.json')))
}

if ($failures.Count -gt 0) {
    if (Test-Path $log) {
        Write-Host '==> Setup log (last 40 lines)'
        Get-Content $log -Tail 40 | ForEach-Object { Write-Host "  $_" }
    }
    throw "Smoke test failed: $($failures -join '; ')"
}

if (Test-Path -LiteralPath $Directory) {
    $leftovers = @(Get-ChildItem -LiteralPath $Directory -Force)
    if ($leftovers.Count -gt 0) { throw "Uninstall left files in $Directory" }
    Remove-Item -LiteralPath $Directory
}
Remove-Item $log -Force -ErrorAction SilentlyContinue
Write-Host '==> Smoke test passed'
