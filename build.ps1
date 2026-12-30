param(
    [string]$GamePath = $env:PATH_7D2D
)

$ErrorActionPreference = "Stop"
$ModRoot = Split-Path -Parent $MyInvocation.MyCommand.Path

function Find-GamePath {
    param([string]$Candidate)
    if ($Candidate -and (Test-Path (Join-Path $Candidate "7DaysToDie_Data\Managed\Assembly-CSharp.dll"))) {
        return $Candidate
    }

    $candidates = @()
    try {
        $steam = (Get-ItemProperty -Path "HKCU:\Software\Valve\Steam" -Name SteamPath).SteamPath
        if ($steam) { $candidates += (Join-Path $steam "steamapps\common\7 Days To Die") }
    } catch { }

    $candidates += @(
        "D:\Program Files (x86)\Steam\steamapps\common\7 Days To Die",
        "C:\Program Files (x86)\Steam\steamapps\common\7 Days To Die",
        "C:\Program Files\Steam\steamapps\common\7 Days To Die",
        "D:\Steam\steamapps\common\7 Days To Die",
        "D:\SteamLibrary\steamapps\common\7 Days To Die",
        "E:\SteamLibrary\steamapps\common\7 Days To Die"
    )

    foreach ($path in $candidates) {
        if (Test-Path (Join-Path $path "7DaysToDie_Data\Managed\Assembly-CSharp.dll")) {
            return $path
        }
    }
    return $null
}

$GamePath = Find-GamePath $GamePath
if (-not $GamePath) {
    Write-Host "Could not find 7 Days To Die. Run:" -ForegroundColor Yellow
    Write-Host '  .\BUILD.bat "D:\Steam\steamapps\common\7 Days To Die"'
    exit 1
}

$Managed = Join-Path $GamePath "7DaysToDie_Data\Managed"
# Prefer the modern Roslyn compiler from Visual Studio / Build Tools;
# fall back to the in-box .NET Framework csc.
$csc = Get-ChildItem @(
    "$env:ProgramFiles\Microsoft Visual Studio\2022\*\MSBuild\Current\Bin\Roslyn\csc.exe",
    "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\*\MSBuild\Current\Bin\Roslyn\csc.exe",
    "$env:ProgramFiles\Microsoft Visual Studio\2019\*\MSBuild\Current\Bin\Roslyn\csc.exe",
    "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2019\*\MSBuild\Current\Bin\Roslyn\csc.exe"
) -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
if (-not $csc) {
    $cscCandidates = @(
        "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
        "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe"
    )
    $csc = $cscCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $csc) {
    Write-Host "csc.exe (.NET Framework) not found. Install Visual Studio / .NET Framework 4.8 developer tools." -ForegroundColor Yellow
    exit 1
}

$sources = Get-ChildItem (Join-Path $ModRoot "Source\*.cs") | ForEach-Object { $_.FullName }
$output = Join-Path $ModRoot "K9GermanShepherd.dll"

# v0.2.3: reference Managed *.dll EXCEPT the .NET Framework
# duplicates. History: v0.2.0 missed UnityEngine.AnimationModule
# (CS0012), v0.2.1 missed MemoryPack.dll (CS0012), v0.2.2 referenced
# everything and collided with the framework's own assemblies
# (CS1703: Accessibility, System.Configuration, System.Data,
# System.Drawing, System.Xml, ... - csc's default response file
# already references the .NET Framework copies of those identities).
# So: keep game/third-party assemblies (Assembly-CSharp, UnityEngine*,
# MemoryPack, netstandard - game assemblies target it, LogLibrary,
# 0Harmony if present, ...), exclude framework duplicates:
#   exact: mscorlib, System, Accessibility, WindowsBase,
#          PresentationCore/Framework, ReachFramework,
#          UIAutomation*, Microsoft.CSharp, Microsoft.VisualBasic
#   prefix: System.* (all of them; framework copies suffice - the
#          source only uses System / System.Collections.Generic /
#          System.Reflection from that family)
# Only files that exist are referenced, de-duplicated by full path.
$excludeExact = @(
    "mscorlib.dll", "System.dll", "Accessibility.dll",
    "WindowsBase.dll", "PresentationCore.dll",
    "PresentationFramework.dll", "ReachFramework.dll",
    "UIAutomationClient.dll", "UIAutomationProvider.dll",
    "UIAutomationTypes.dll", "Microsoft.CSharp.dll",
    "Microsoft.VisualBasic.dll"
)
$allDlls = Get-ChildItem (Join-Path $Managed "*.dll") -ErrorAction SilentlyContinue
$refFiles = @()
$excludedCount = 0
foreach ($dll in $allDlls) {
    if (($excludeExact -contains $dll.Name) -or ($dll.Name -like "System.*")) {
        $excludedCount++
    } else {
        $refFiles += $dll.FullName
    }
}
# v1.0.2: Harmony (turret guard patch). 0Harmony.dll ships with the
# game in Mods\0_TFP_Harmony (not in Managed), so reference it from
# there; also accept a copy in Managed if present.
$harmonyDll = Join-Path $GamePath "Mods\0_TFP_Harmony\0Harmony.dll"
if (-not (Test-Path $harmonyDll)) {
    $harmonyDll = Join-Path $Managed "0Harmony.dll"
}
if (-not (Test-Path $harmonyDll)) {
    Write-Host "0Harmony.dll not found (expected in Mods\0_TFP_Harmony). Verify game files in Steam, then re-run." -ForegroundColor Yellow
    exit 1
}
$refFiles += $harmonyDll
$refs = $refFiles | Where-Object { Test-Path $_ } | Select-Object -Unique |
    ForEach-Object { "/reference:$_" }
Write-Host "References: $($refs.Count) assemblies from $Managed (excluded $excludedCount framework duplicates)"

Write-Host "Game:   $GamePath"
Write-Host "Output: $output"
# The in-box .NET Framework csc only accepts ISO-1..5/Default for
# /langversion (error CS1617 for 7.3); Roslyn accepts 7.3. The source
# is C# 5 compatible either way. netstandard.dll is referenced above
# because the game's assemblies target netstandard 2.1 (CS0012).
$langVersion = if ($csc -like "*Roslyn*") { "7.3" } else { "5" }
Write-Host "Compiler: $csc (langversion $langVersion)"
# Capture the full compiler output to compile_log.txt next to
# ModInfo.xml so a failure can be pasted whole instead of screenshotted
# in pieces. CS1684/CS1701/CS1702 are harmless reference warnings
# (netstandard type forwards) and are silenced.
$logFile = Join-Path $ModRoot "compile_log.txt"
$prevEap = $ErrorActionPreference
$ErrorActionPreference = "Continue"
& $csc /nologo /target:library /langversion:$langVersion /optimize+ /nowarn:1684,1701,1702 "/out:$output" $refs $sources 2>&1 |
    Tee-Object -FilePath $logFile
$compileExit = $LASTEXITCODE
$ErrorActionPreference = $prevEap
if ($compileExit -ne 0) {
    Write-Host "Compile failed. Full output saved to: $logFile" -ForegroundColor Red
    Write-Host "Please copy the WHOLE text of compile_log.txt (or this window) and send it back -"
    Write-Host "a screenshot of the tail is not enough to see the first error."
    exit $compileExit
}

Write-Host "Done. K9GermanShepherd.dll is in the mod root, next to ModInfo.xml." -ForegroundColor Green
Write-Host "Launch the game with EAC disabled. In game: giveself k9Puppy 1, hold left mouse to summon."
