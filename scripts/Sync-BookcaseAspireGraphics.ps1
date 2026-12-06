<#
.SYNOPSIS
    Syncs Vectric Aspire STL exports into SOLIDWORKS as aligned, Bubinga-textured Graphics Bodies,
    and reports exact Graphics Body bounding boxes via IFeature.GetBox.

.PARAMETER InspectOnly
    Read-only mode: prints bounding boxes of all Graphics Bodies in the SOLIDWORKS part and all
    .stl files in ExportDir without modifying the part.

.PARAMETER DryRun
    Computes live B-Rep datums and target aligned bounding boxes without modifying SOLIDWORKS.

.PARAMETER CreateRefSketch
    Only used with -InspectOnly: creates/updates a 3D construction sketch 'Graphics_BoundingBoxes_Ref'
    showing the bounding boxes in the SOLIDWORKS viewport.

.PARAMETER PartPath
    Override target .SLDPRT path from config JSON.

.PARAMETER ExportDir
    Override Aspire STL export folder from config JSON.

.PARAMETER ConfigPath
    Path to JSON configuration (default: scripts\heather_bookcase_graphics.json).

.PARAMETER NoSave
    Skip saving the .SLDPRT after syncing.

.PARAMETER JsonOut
    Optional path to write the full JSON report.

.PARAMETER OnlyZone
    Optional comma-separated container or STL file names to sync/retexture selectively.

.PARAMETER RetextureOnly
    Skip STL re-import and re-apply textures to existing Graphics Bodies in the open part.

.PARAMETER TextureMode
    Override texture.mode from config ("panel_strips" or "legacy_single").

.PARAMETER RandomSeed
    Optional integer seed for reproducible random panel assignment (-1 = unseeded random).
#>
[CmdletBinding()]
param(
    [switch]$InspectOnly,
    [switch]$DryRun,
    [switch]$CreateRefSketch,
    [string]$PartPath = "",
    [string]$ExportDir = "",
    [string]$ConfigPath = "",
    [switch]$NoSave,
    [string]$JsonOut = "",
    [string]$OnlyZone = "",
    [switch]$RetextureOnly,
    [ValidateSet("", "panel_strips", "legacy_single")][string]$TextureMode = "",
    [int]$RandomSeed = -1
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Definition
if ([string]::IsNullOrWhiteSpace($ConfigPath)) {
    $ConfigPath = Join-Path $scriptDir "heather_bookcase_graphics.json"
}
if (-not (Test-Path -LiteralPath $ConfigPath)) {
    throw "Config JSON not found: $ConfigPath"
}
$engineCsPath = Join-Path $scriptDir "AspireGraphicsSyncEngine.cs"
if (-not (Test-Path -LiteralPath $engineCsPath)) {
    throw "C# engine not found: $engineCsPath"
}

function Find-SwInteropDll {
    param([string]$DllName)
    $swType = [Type]::GetTypeFromProgID("SldWorks.Application")
    if ($null -ne $swType) {
        $clsidKey = "Registry::HKEY_CLASSES_ROOT\CLSID\{$($swType.GUID)}\LocalServer32"
        if (Test-Path -LiteralPath $clsidKey) {
            $exePath = (Get-ItemProperty -LiteralPath $clsidKey).'(default)'
            if (-not [string]::IsNullOrWhiteSpace($exePath)) {
                $swDir = Split-Path -Parent ($exePath.Trim('"'))
                $cand = Join-Path $swDir ("api\redist\" + $DllName)
                if (Test-Path -LiteralPath $cand) { return $cand }
            }
        }
    }
    foreach ($root in @("C:\Program Files\Dassault Systemes", "C:\Program Files\SOLIDWORKS Corp")) {
        if (Test-Path -LiteralPath $root) {
            $found = Get-ChildItem -LiteralPath $root -Filter $DllName -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($null -ne $found) { return $found.FullName }
        }
    }
    throw "Could not locate $DllName on this machine."
}

$sldworksDll = Find-SwInteropDll -DllName "SolidWorks.Interop.sldworks.dll"
$swconstDll  = Find-SwInteropDll -DllName "SolidWorks.Interop.swconst.dll"

[void][Reflection.Assembly]::LoadFrom($sldworksDll)
[void][Reflection.Assembly]::LoadFrom($swconstDll)
[void][Reflection.Assembly]::LoadWithPartialName("System.Web.Extensions")
[void][Reflection.Assembly]::LoadWithPartialName("System.Drawing")

$engineSource = Get-Content -LiteralPath $engineCsPath -Raw
$bootstrapSource = @"
namespace SolidWorksMacros.AspireSync
{
    public static class SwSessionBridge
    {
        public static string Run(
            string configJson,
            string partPathOverride,
            string exportDirOverride,
            bool inspectOnly,
            bool dryRun,
            bool createRefSketch,
            bool saveAfter,
            string onlyZone,
            bool retextureOnly,
            string textureModeOverride,
            int randomSeedOverride)
        {
            object raw = System.Runtime.InteropServices.Marshal.GetActiveObject("SldWorks.Application");
            SolidWorks.Interop.sldworks.ISldWorks swApp = (SolidWorks.Interop.sldworks.ISldWorks)raw;
            return AspireGraphicsSyncEngine.RunFromJson(
                swApp, configJson, partPathOverride, exportDirOverride,
                inspectOnly, dryRun, createRefSketch, saveAfter, onlyZone,
                retextureOnly, textureModeOverride, randomSeedOverride);
        }
    }
}
"@

Add-Type -TypeDefinition ($engineSource + "`r`n" + $bootstrapSource) -ReferencedAssemblies @($sldworksDll, $swconstDll, "System.Web.Extensions", "System.Drawing")

$configJson = Get-Content -LiteralPath $ConfigPath -Raw
$saveAfter = -not $NoSave

$resultJson = $null
try {
    $resultJson = [SolidWorksMacros.AspireSync.SwSessionBridge]::Run(
        $configJson,
        $PartPath,
        $ExportDir,
        [bool]$InspectOnly,
        [bool]$DryRun,
        [bool]$CreateRefSketch,
        [bool]$saveAfter,
        $OnlyZone,
        [bool]$RetextureOnly,
        $TextureMode,
        $RandomSeed
    )
} catch {
    throw "Failed to run AspireGraphicsSyncEngine against running SOLIDWORKS ($($_.Exception.Message)). Ensure SOLIDWORKS Connected is open in the same desktop session."
}

if (-not [string]::IsNullOrWhiteSpace($JsonOut)) {
    $outDir = Split-Path -Parent $JsonOut
    if (-not [string]::IsNullOrWhiteSpace($outDir) -and -not (Test-Path -LiteralPath $outDir)) {
        New-Item -ItemType Directory -Path $outDir -Force | Out-Null
    }
    Set-Content -LiteralPath $JsonOut -Value $resultJson -Encoding UTF8
}

$rep = $resultJson | ConvertFrom-Json

Write-Host ""
Write-Host "=== Aspire Graphics Sync Report ===" -ForegroundColor Cyan
Write-Host ("Status : {0}" -f $rep.Status)
Write-Host ("Part   : {0}" -f $rep.PartPath)
Write-Host ("Exports: {0}" -f $rep.ExportDir)
if ($rep.BackupPath) { Write-Host ("Backup : {0}" -f $rep.BackupPath) }
if (-not $InspectOnly -and -not $DryRun) {
    Write-Host ("Cleaned: {0} old MeshFeatureContainer(s), {1} removed/orphaned appearance(s)" -f $rep.DeletedContainersCount, $rep.OrphanedMaterialsDeleted)
    if ($rep.TextureModeUsed) {
        Write-Host ("Texture: mode={0}, panels={1}, materials={2} (mesh_horiz={3}, mesh_vert={4}, solid_single={5}, solid_glueups={6})" -f $rep.TextureModeUsed, $rep.PanelStripsCount, $rep.MaterialsAppliedCount, $rep.HorizBodiesTextured, $rep.VertBodiesTextured, $rep.SolidSingleTextured, $rep.SolidGlueUpsTextured)
    }
    Write-Host ("Saved  : {0}" -f $rep.Saved)
}

if ($rep.ZoneResults -and $rep.ZoneResults.Count -gt 0) {
    Write-Host ""
    Write-Host "--- Zone Alignment Summary ---" -ForegroundColor Yellow
    foreach ($z in $rep.ZoneResults) {
        $expStr = if ($z.ExpectedMinIn) { ("[{0:F4}, {1:F4}, {2:F4}] -> [{3:F4}, {4:F4}, {5:F4}]" -f $z.ExpectedMinIn[0], $z.ExpectedMinIn[1], $z.ExpectedMinIn[2], $z.ExpectedMaxIn[0], $z.ExpectedMaxIn[1], $z.ExpectedMaxIn[2]) } else { "n/a" }
        $actStr = if ($z.ActualMinIn) { ("[{0:F4}, {1:F4}, {2:F4}] -> [{3:F4}, {4:F4}, {5:F4}]" -f $z.ActualMinIn[0], $z.ActualMinIn[1], $z.ActualMinIn[2], $z.ActualMaxIn[0], $z.ActualMaxIn[1], $z.ActualMaxIn[2]) } else { "n/a" }
        Write-Host ("  [{0}] {1} <- {2} ({3}, tris={4}, bodies={5})" -f $z.Status, $z.ContainerName, $z.FileName, $z.AlignmentMode, $z.TriangleCount, $z.SubBodyCount)
        Write-Host ("     Expected (in): {0}" -f $expStr)
        if ($z.ActualMinIn) {
            Write-Host ("     Actual   (in): {0} (maxDev={1:F5} in)" -f $actStr, $z.MaxDeviationIn)
        }
        if ($z.Message) { Write-Host ("     Note: {0}" -f $z.Message) }
    }
}

if ($rep.GraphicsBodies -and $rep.GraphicsBodies.Count -gt 0) {
    Write-Host ""
    Write-Host "--- SOLIDWORKS Graphics Body Bounding Boxes (inches) ---" -ForegroundColor Green
    foreach ($gb in $rep.GraphicsBodies) {
        $bStr = if ($gb.MinIn) {
            ("[{0:F4}, {1:F4}, {2:F4}] -> [{3:F4}, {4:F4}, {5:F4}] | Span: {6:F4} x {7:F4} x {8:F4} in" -f
                $gb.MinIn[0], $gb.MinIn[1], $gb.MinIn[2],
                $gb.MaxIn[0], $gb.MaxIn[1], $gb.MaxIn[2],
                $gb.SpanIn[0], $gb.SpanIn[1], $gb.SpanIn[2])
        } else { "no-box" }
        Write-Host ("  {0} (Sup={1}, Vis={2}/{3}): {4}" -f $gb.ContainerName, $gb.Suppressed, $gb.VisibleCount, $gb.SubBodyCount, $bStr)
    }
}

if ($rep.StlFiles -and $rep.StlFiles.Count -gt 0) {
    Write-Host ""
    Write-Host "--- Export Folder STL Bounding Boxes (raw inches) ---" -ForegroundColor Cyan
    foreach ($sf in $rep.StlFiles) {
        $mapLabel = if ($sf.MappedZone) { $sf.MappedZone } else { "UNMAPPED (NEEDS_AGENT_REVIEW)" }
        Write-Host ("  {0} -> {1} | tris={2}, islands={3} | [{4:F4}, {5:F4}, {6:F4}] -> [{7:F4}, {8:F4}, {9:F4}] | Span: {10:F4} x {11:F4} x {12:F4} in" -f
            $sf.FileName, $mapLabel, $sf.TriangleCount, $sf.IslandCount,
            $sf.MinIn[0], $sf.MinIn[1], $sf.MinIn[2],
            $sf.MaxIn[0], $sf.MaxIn[1], $sf.MaxIn[2],
            $sf.SpanIn[0], $sf.SpanIn[1], $sf.SpanIn[2])
    }
}

if ($rep.Warnings -and $rep.Warnings.Count -gt 0) {
    Write-Host ""
    Write-Host "--- Warnings ---" -ForegroundColor Yellow
    foreach ($w in $rep.Warnings) { Write-Warning $w }
}

if ($rep.Status -eq "ERROR") {
    Write-Error $rep.Error
    exit 1
}
