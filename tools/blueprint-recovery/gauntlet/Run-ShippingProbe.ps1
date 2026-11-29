[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $EngineDirectory,
    [Parameter(Mandatory)] [string] $Project,
    [Parameter(Mandatory)] [string] $ShippingBuild,
    [Parameter(Mandatory)] [string] $Ue4ssDirectory,
    [Parameter(Mandatory)] [string] $ActorClass,
    [Parameter(Mandatory)] [string] $LevelObject,
    [string] $RuntimeDirectory = 'Engine/Binaries/Win64'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$engine = (Resolve-Path -LiteralPath $EngineDirectory).Path
$projectFile = Get-Item -LiteralPath $Project
$shipping = (Resolve-Path -LiteralPath $ShippingBuild).Path
$ue4ss = (Resolve-Path -LiteralPath $Ue4ssDirectory).Path
$uat = Join-Path $engine 'Build/BatchFiles/RunUAT.bat'
$proxy = Join-Path $ue4ss 'dwmapi.dll'
$support = Join-Path $ue4ss 'ue4ss'

if ($projectFile.Extension -ne '.uproject' -or -not (Test-Path -LiteralPath $uat -PathType Leaf)) {
    throw 'Choose a .uproject and an Unreal Engine 5.8 Engine folder.'
}
if (-not (Test-Path -LiteralPath $proxy -PathType Leaf) -or -not (Test-Path -LiteralPath $support -PathType Container)) {
    throw 'Choose the extracted UE4SS distribution with dwmapi.dll and its ue4ss folder.'
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('uebulk-gauntlet-' + [Guid]::NewGuid().ToString('N'))
$copy = Join-Path $work 'Windows'
$runtime = [IO.Path]::GetFullPath((Join-Path $copy $RuntimeDirectory))
if (-not $runtime.StartsWith($copy + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Choose a runtime binary directory inside the Shipping build.'
}
$automation = Join-Path $work 'Automation'
$probeProject = Join-Path $work 'Project'
$automationTemp = Join-Path $work 'Temp'
New-Item -ItemType Directory -Path $copy, $automation, $probeProject, $automationTemp | Out-Null
Write-Host "Gauntlet probe output $work"
Get-ChildItem -LiteralPath $shipping -Force | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination $copy -Recurse -Force
}
Copy-Item -LiteralPath $projectFile.FullName -Destination $probeProject
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ShippingRuntimeProbe.cs'),
    (Join-Path $PSScriptRoot 'UEBulkExport.Gauntlet.Automation.csproj') -Destination $automation

if (-not (Test-Path -LiteralPath $runtime -PathType Container)) {
    throw "The copied Shipping build has no runtime directory at $RuntimeDirectory."
}
Copy-Item -LiteralPath $proxy, $support -Destination $runtime -Recurse -Force
$mods = Join-Path $runtime 'ue4ss/Mods'
$scripts = Join-Path $mods 'UEBulkExportRuntimeProbe/Scripts'
New-Item -ItemType Directory -Path $scripts -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'RuntimeProbe.lua') -Destination (Join-Path $scripts 'main.lua')
$modsFile = Join-Path $mods 'mods.txt'
$index = [IO.File]::ReadAllText($modsFile)
$registration = 'UEBulkExportRuntimeProbe : 1' + [Environment]::NewLine
$keybinds = [regex]::new('(?m)^Keybinds\s*:')
$index = if ($keybinds.IsMatch($index)) {
    $keybinds.Replace($index, $registration + '$0', 1)
} else {
    $index + [Environment]::NewLine + $registration
}
[IO.File]::WriteAllText($modsFile, $index)

$variables = @{
    UEBULKEXPORT_GAUNTLET_ENGINE = $engine
    UEBULKEXPORT_GAUNTLET_REPORT = Join-Path $work 'runtime-report.txt'
    UEBULKEXPORT_GAUNTLET_TOKEN = [Guid]::NewGuid().ToString('N')
    UEBULKEXPORT_GAUNTLET_ACTOR_CLASS = $ActorClass
    UEBULKEXPORT_GAUNTLET_LEVEL_OBJECT = $LevelObject
    TEMP = $automationTemp
    TMP = $automationTemp
    uebp_UATMutexNoWait = '1'
    uebp_LogFolder = Join-Path $work 'AutomationToolLogs'
    uebp_FinalLogFolder = Join-Path $work 'AutomationToolLogs'
}
$previous = @{}
try {
    foreach ($name in $variables.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, $variables[$name], 'Process')
    }
    $projectCopy = Join-Path $probeProject $projectFile.Name
    $gauntletOutput = Join-Path $work 'Gauntlet'
    & $uat "-ScriptDir=$automation" RunUnreal '-Test=UEBulkExport.ShippingRuntimeProbe' `
        "-project=$projectCopy" "-build=$copy" '-configuration=Shipping' '-timeout=60' "-tempdir=$gauntletOutput"
    $result = $LASTEXITCODE
} finally {
    foreach ($name in $previous.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process')
    }
}
exit $result
