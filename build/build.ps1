param(
    [string]$OutDir = (Join-Path $PSScriptRoot '..\dist'),
    [string]$OutputName = 'HpSync.dll',
    [string]$GameManaged = '',
    [string]$HkmpDll = '',
    [string]$RefsDir = '',
    [string]$UnityLibDir = ''
)

# Builds HpSync.dll with the C# 5 compiler that ships with .NET Framework 4.x.
# No .NET SDK, MSBuild or Visual Studio installation is required.
#
# Typical usage on a machine with Hollow Knight + Modding API + HKMP installed:
#   .\build.ps1 -GameManaged "C:\...\Hollow Knight\hollow_knight_Data\Managed"
# or explicitly:
#   .\build.ps1 -GameManaged <Managed> -HkmpDll <...\Mods\HKMP\HKMP.dll>

$ErrorActionPreference = 'Stop'

function Find-FirstFile {
    param([string[]]$Candidates)
    foreach ($candidate in $Candidates) {
        if (-not [string]::IsNullOrWhiteSpace($candidate) -and (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }
    return $null
}

function Find-InDirectories {
    param([string]$FileName, [string[]]$Directories)
    foreach ($dir in $Directories) {
        if ([string]::IsNullOrWhiteSpace($dir)) { continue }
        $candidate = Join-Path $dir $FileName
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }
    return $null
}

$frameworkDir = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path -LiteralPath (Join-Path $frameworkDir 'csc.exe'))) {
    $frameworkDir = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
}
$csc = Join-Path $frameworkDir 'csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    throw "Could not find csc.exe in $frameworkDir. This project targets .NET Framework 4.x / C# 5."
}

$projectRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$srcDir = Join-Path $projectRoot 'src'
$sources = @(Get-ChildItem -LiteralPath $srcDir -Filter '*.cs' | Sort-Object Name | ForEach-Object { $_.FullName })
if ($sources.Count -eq 0) {
    throw "No source files found in $srcDir"
}

$searchDirs = New-Object System.Collections.Generic.List[string]
if (-not [string]::IsNullOrWhiteSpace($RefsDir)) {
    $resolvedRefs = (Resolve-Path -LiteralPath $RefsDir).Path
    $searchDirs.Add($resolvedRefs)
}
if (-not [string]::IsNullOrWhiteSpace($GameManaged)) {
    $searchDirs.Add((Resolve-Path -LiteralPath $GameManaged).Path)
} else {
    $defaultManaged = @(
        'C:\Program Files (x86)\Steam\steamapps\common\Hollow Knight\hollow_knight_Data\Managed',
        'C:\Program Files\Steam\steamapps\common\Hollow Knight\hollow_knight_Data\Managed',
        'C:\GOG Games\Hollow Knight\hollow_knight_Data\Managed',
        (Join-Path $env:TEMP 'opencode\hkmp\api')
    )
    foreach ($dir in $defaultManaged) {
        if (Test-Path -LiteralPath $dir -PathType Container) {
            $searchDirs.Add((Resolve-Path -LiteralPath $dir).Path)
            break
        }
    }
}

$managedDir = $null
foreach ($dir in $searchDirs) {
    if (Test-Path -LiteralPath (Join-Path $dir 'Assembly-CSharp.dll') -PathType Leaf) {
        $managedDir = $dir
        break
    }
}
if ($null -eq $managedDir) {
    throw 'Assembly-CSharp.dll was not found. Pass -GameManaged <...\hollow_knight_Data\Managed> or -RefsDir <folder with reference DLLs>.'
}

$assemblyCSharp = Find-InDirectories 'Assembly-CSharp.dll' @($managedDir)
$mmhook = Find-InDirectories 'MMHOOK_Assembly-CSharp.dll' @($searchDirs)
if ($null -eq $mmhook) {
    throw 'MMHOOK_Assembly-CSharp.dll was not found. It is installed by the Hollow Knight Modding API into the Managed folder.'
}
$newtonsoft = Find-InDirectories 'Newtonsoft.Json.dll' @($searchDirs)
if ($null -eq $newtonsoft) {
    throw 'Newtonsoft.Json.dll was not found. Pass the game Managed folder or -RefsDir.'
}

# Unity engine modules: explicit folder first, then the game Managed folder.
$unityDirs = New-Object System.Collections.Generic.List[string]
if (-not [string]::IsNullOrWhiteSpace($UnityLibDir)) {
    $unityDirs.Add((Resolve-Path -LiteralPath $UnityLibDir).Path)
}
$unityDirs.Add($managedDir)
if (-not [string]::IsNullOrWhiteSpace($RefsDir)) {
    $unityDirs.Add((Resolve-Path -LiteralPath $RefsDir).Path)
}
$unityCore = Find-InDirectories 'UnityEngine.CoreModule.dll' @($unityDirs)
if ($null -eq $unityCore) {
    $unityCore = Find-InDirectories 'UnityEngine.dll' @($unityDirs)
}
if ($null -eq $unityCore) {
    throw 'UnityEngine.CoreModule.dll (or monolithic UnityEngine.dll) was not found. Pass -UnityLibDir or put the DLLs in -RefsDir.'
}
$unityPhysics2D = Find-InDirectories 'UnityEngine.Physics2DModule.dll' @($unityDirs)

$hkmpCandidates = New-Object System.Collections.Generic.List[string]
if (-not [string]::IsNullOrWhiteSpace($HkmpDll)) {
    $hkmpCandidates.Add($HkmpDll)
}
if (-not [string]::IsNullOrWhiteSpace($RefsDir)) {
    $hkmpCandidates.Add((Join-Path (Resolve-Path -LiteralPath $RefsDir).Path 'HKMP.dll'))
    $hkmpCandidates.Add((Join-Path (Resolve-Path -LiteralPath $RefsDir).Path 'hkmp\HKMP.dll'))
}
$hkmpCandidates.Add((Join-Path $managedDir 'HKMP.dll'))
$hkmpCandidates.Add((Join-Path $managedDir 'Mods\HKMP\HKMP.dll'))
$hkmpCandidates.Add((Join-Path $managedDir 'Mods\HKMP\HKMP\HKMP.dll'))
$hkmpCandidates.Add((Join-Path $env:TEMP 'opencode\hkmp\hkmp\HKMP.dll'))
$hkmpPath = Find-FirstFile -Candidates $hkmpCandidates.ToArray()
if ($null -eq $hkmpPath) {
    throw 'HKMP.dll was not found. Pass -HkmpDll <path to HKMP v2.4.3 HKMP.dll>.'
}

$references = New-Object System.Collections.Generic.List[string]
$fxRefs = @('mscorlib.dll', 'System.dll', 'System.Core.dll', 'netstandard.dll')
foreach ($name in $fxRefs) {
    $p = Join-Path $frameworkDir $name
    if (-not (Test-Path -LiteralPath $p -PathType Leaf)) {
        throw "Required framework reference is missing: $p"
    }
    $references.Add($p)
}
$references.Add($assemblyCSharp)
$references.Add($mmhook)
$playMakerDll = Find-InDirectories 'PlayMaker.dll' @($managedDir)
if ($null -eq $playMakerDll) {
    throw 'PlayMaker.dll was not found in the game Managed folder.'
}
$mmhookPlayMaker = Find-InDirectories 'MMHOOK_PlayMaker.dll' @($managedDir)
if ($null -eq $mmhookPlayMaker) {
    throw 'MMHOOK_PlayMaker.dll was not found in the game Managed folder.'
}
$references.Add($playMakerDll)
$references.Add($mmhookPlayMaker)
$references.Add($newtonsoft)
$references.Add($unityCore)
$unityFacade = Find-InDirectories 'UnityEngine.dll' @($unityDirs)
if ($null -ne $unityFacade) {
    $references.Add($unityFacade)
}
if ($null -ne $unityPhysics2D) {
    $references.Add($unityPhysics2D)
}
$references.Add($hkmpPath)

if (-not (Test-Path -LiteralPath $OutDir -PathType Container)) {
    New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
}
$outPath = Join-Path (Resolve-Path -LiteralPath $OutDir).Path $OutputName
$outItems = @(Get-ChildItem -LiteralPath $srcDir -Filter '*.cs' | Sort-Object Name)
if ($outItems.Count -eq 0) { throw 'No sources.' }

Write-Host ("Compiler : " + $csc)
Write-Host ("Game API : " + $assemblyCSharp)
Write-Host ("MMHOOK   : " + $mmhook)
Write-Host ("Unity    : " + $unityCore)
Write-Host ("HKMP     : " + $hkmpPath)
Write-Host ("Output   : " + $outPath)

$compilerArgs = @(
    '/nologo',
    '/target:library',
    '/langversion:5',
    '/optimize+',
    '/debug-',
    '/warn:4',
    ("/out:" + $outPath)
)
foreach ($reference in $references) {
    $compilerArgs += ("/r:" + $reference)
}
foreach ($source in $sources) {
    $compilerArgs += $source
}

& $csc @compilerArgs
if ($LASTEXITCODE -ne 0) {
    Write-Error ("Compilation failed with exit code " + $LASTEXITCODE)
    exit $LASTEXITCODE
}

$result = Get-Item -LiteralPath $outPath
Write-Host ("Built " + $result.FullName + " (" + $result.Length + " bytes)")
