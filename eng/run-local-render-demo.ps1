#!/usr/bin/env pwsh
# Copyright (c) marcschier. Licensed under the MIT License.
[CmdletBinding()]
param(
    [ValidateSet(
        'warehouse-hand-object',
        'warehouse-forklift',
        'warehouse-assembly',
        'warehouse-whole',
        'robot-upper-arm',
        'robot-wrist',
        'robot-whole')]
    [string]$Demo = 'warehouse-hand-object',
    [string]$DataRoot = 'D:\simready',
    [string]$RobotAssetPath,
    [string]$NativeRuntimeRoot,
    [ValidateSet('Storm', 'D3D12', 'Vulkan')]
    [string]$Renderer = 'Storm',
    [string]$OutputRoot = 'D:\simready\warehouse-01\outputs\local-render-demo',
    [ValidateRange(0, 86400)]
    [int]$SmokeSeconds = 120,
    [switch]$PrepareOnly,
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$profilePath = Join-Path $PSScriptRoot 'datasets\simready-warehouse-01.json'
$profile = Get-Content -LiteralPath $profilePath -Raw | ConvertFrom-Json
$sourceRoot = Join-Path $DataRoot "$($profile.id)\source\$($profile.revision)"
$localizedRoot = Join-Path $DataRoot "$($profile.id)\cache\localized-v3"
$targetPath = $null
$attribution = $null
$source = $null
$cameraPath = $null

switch ($Demo)
{
    'warehouse-hand-object'
    {
        $relative = 'Props\general\HandManipulation\measurement_clock_alarm_a\' +
            'sm_measurement_clock_alarm_a01_simready_01.usd'
        $source = Join-Path $localizedRoot $relative
    }
    'warehouse-forklift'
    {
        $relative = 'Props\general\SM_Forklift_A01_Orange_01\' +
            'SM_Forklift_A01_Orange_01.usd'
        $source = Join-Path $localizedRoot $relative
        $cameraPath = '/World/DemoCamera'
    }
    'warehouse-assembly'
    {
        $relative = 'Props\assembly\SM_BoxPicking_Table_B1\' +
            'SM_BoxPicking_Table_B1_physics.usd'
        $source = Join-Path $localizedRoot $relative
    }
    'warehouse-whole'
    {
        $source = Join-Path $localizedRoot $profile.rootScene
        $cameraPath = '/World/DemoCamera'
    }
    'robot-upper-arm'
    {
        $source = $RobotAssetPath
        $targetPath = '/Robot/Base/J1/J2'
        $cameraPath = '/World/DemoCamera'
    }
    'robot-wrist'
    {
        $source = $RobotAssetPath
        $targetPath = '/Robot/Base/J1/J2/J3/J4/J5'
        $cameraPath = '/World/DemoCamera'
    }
    'robot-whole'
    {
        $source = $RobotAssetPath
        $cameraPath = '/World/DemoCamera'
    }
}

if ([string]::IsNullOrWhiteSpace($source))
{
    throw "Demo '$Demo' requires -RobotAssetPath."
}
$source = [IO.Path]::GetFullPath($source)
if (-not (Test-Path -LiteralPath $source -PathType Leaf))
{
    throw "Demo source was not found: $source"
}
if ([IO.Path]::GetExtension($source) -notin @('.usd', '.usda', '.usdc'))
{
    throw "Demo source must be .usd, .usda, or .usdc: $source"
}

$warehouseDemo = $Demo.StartsWith('warehouse-', [StringComparison]::Ordinal)
if ($warehouseDemo)
{
    & (Join-Path $PSScriptRoot 'fetch-simready-warehouse.ps1') `
        -Operation Verify -DataRoot $DataRoot -ProfilePath $profilePath | Out-Null
    if ($LASTEXITCODE -ne 0)
    {
        exit $LASTEXITCODE
    }
    $attribution = "$($profile.attribution). Licensed under CC BY 4.0: $($profile.licenseUrl)."
    if (-not $source.StartsWith(
        [IO.Path]::GetFullPath($sourceRoot) + [IO.Path]::DirectorySeparatorChar,
        [StringComparison]::OrdinalIgnoreCase) -and
        -not $source.StartsWith(
            [IO.Path]::GetFullPath($localizedRoot) + [IO.Path]::DirectorySeparatorChar,
            [StringComparison]::OrdinalIgnoreCase))
    {
        throw "Warehouse demo source must come from the verified source or localized cache: $source"
    }
}

$asset = $source.Replace('\', '/')
if ($asset.Contains('@') -or $asset.Contains("`r") -or $asset.Contains("`n") -or $asset.Contains([char]0))
{
    throw "The demo source cannot be represented as a USDA asset identifier: $source"
}
$reference = if ([string]::IsNullOrWhiteSpace($targetPath))
{
    "@$asset@"
}
else
{
    "@$asset@<$targetPath>"
}
$camera = if ([string]::IsNullOrWhiteSpace($cameraPath))
{
    ''
}
else
{
    if ($Demo -eq 'warehouse-whole')
    {
@"

    def Camera "DemoCamera"
    {
        token projection = "perspective"
        float horizontalAperture = 36
        float verticalAperture = 20.25
        float focalLength = 43.45584412271571
        float2 clippingRange = (0.1, 300)
        matrix4d xformOp:transform:demoCamera = (
            (-0.83004959978259318, 0.55768957485392978, 0, 0),
            (-0.27163190595808856, -0.40428934840273645, 0.87336488962727765, 0),
            (0.48706649398858576, 0.72493617709929048, 0.48706649398858576, 0),
            (20, -5, 45, 1))
        uniform token[] xformOpOrder = ["xformOp:transform:demoCamera"]
    }
"@
    }
    elseif ($Demo -eq 'warehouse-forklift')
    {
@"

    def Camera "DemoCamera"
    {
        token projection = "perspective"
        float horizontalAperture = 36
        float verticalAperture = 27
        float focalLength = 24
        float2 clippingRange = (0.05, 20)
        double3 xformOp:translate = (0.9, -7, 1)
        double xformOp:rotateX = 90
        uniform token[] xformOpOrder = ["xformOp:translate", "xformOp:rotateX"]
    }
"@
    }
    else
    {
@"

    def Camera "DemoCamera"
    {
        token projection = "perspective"
        float horizontalAperture = 24
        float verticalAperture = 18
        float focalLength = 21.727922061357855
        float2 clippingRange = (0.05, 30)
        matrix4d xformOp:transform:demoCamera = (
            (0.86047538903890131, 0.50949200666777061, 0, 0),
            (-0.158938182243305, 0.26842893001091506, 0.95009713385442296, 0),
            (0.48406689525678731, -0.81753520087812959, 0.3119542213877074, 0),
            (2.7999999999999998, -3.7999999999999998, 2.2000000000000002, 1))
        uniform token[] xformOpOrder = ["xformOp:transform:demoCamera"]
    }
"@
    }
}

$assetContent = if ($Demo -eq 'warehouse-forklift')
{
@"
        double3 xformOp:translate = (0, 0.59, 0)
        double3 xformOp:scale = (0.01, 0.01, 0.01)
        uniform token[] xformOpOrder = ["xformOp:translate", "xformOp:scale"]
        over "Geometry"
        {
            over "SM_Forklift_Glass_A01_01"
            {
                bool doubleSided = true
                rel material:binding = </World/DiagnosticPreview>
            }
            over "M_Forklift_A1_Plastic"
            {
                bool doubleSided = true
                rel material:binding = </World/DiagnosticPreview>
            }
            over "M_Forklift_A1_Decals"
            {
                bool doubleSided = true
                rel material:binding = </World/DiagnosticPreview>
            }
            over "M_Forklift_A1"
            {
                bool doubleSided = true
                rel material:binding = </World/DiagnosticPreview>
            }
        }
"@
}
else
{
    ''
}

$sceneExtras = if ($Demo -eq 'warehouse-forklift')
{
@"

    def Material "DiagnosticPreview"
    {
        token outputs:surface.connect = </World/DiagnosticPreview/Shader.outputs:surface>
        def Shader "Shader"
        {
            uniform token info:id = "UsdPreviewSurface"
            color3f inputs:diffuseColor = (0.95, 0.35, 0.02)
            float inputs:metallic = 0
            float inputs:roughness = 0.55
            token outputs:surface
        }
    }

    def DistantLight "Key"
    {
        float inputs:intensity = 5000
        color3f inputs:color = (1, 0.95, 0.9)
    }
"@
}
else
{
    ''
}

$output = [IO.Path]::GetFullPath($OutputRoot)
$stagePath = Join-Path $output "stages\$Demo.usda"
$rendererId = $Renderer.ToLowerInvariant()
$manifestPath = Join-Path $output "manifests\$Demo-$rendererId.json"
$viewerOutput = Join-Path $output "viewer\$Demo\$Renderer"
New-Item -ItemType Directory -Force `
    -Path (Split-Path $stagePath -Parent),(Split-Path $manifestPath -Parent) | Out-Null

$doc = "Local OpenUsd Viewer qualification wrapper for '$Demo'."
if ($attribution)
{
    $doc += " $attribution"
}
@"
#usda 1.0
(
    defaultPrim = "World"
    doc = """$doc"""
    metersPerUnit = 1
    upAxis = "Z"
)

def Xform "World"
{
    def Xform "Asset" (
        prepend references = $reference
    )
    {
$assetContent
    }
$sceneExtras
$camera
}
"@ | Set-Content -LiteralPath $stagePath -Encoding utf8NoBOM

$sourceHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
$manifest = [ordered]@{
    schemaVersion = 1
    demo = $Demo
    stagePath = $stagePath
    sourcePath = $source
    sourceSha256 = $sourceHash
    targetPath = $targetPath
    cameraPath = $cameraPath
    sourceKind = if ($warehouseDemo) { 'verified-or-localized-warehouse-asset' } else { 'local-robot-asset' }
    renderer = $Renderer
    attribution = $attribution
    scope = 'Local Viewer frame/render smoke; not full-scene material, physics or renderer-platform acceptance.'
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath -Encoding utf8NoBOM
Write-Output "Prepared $Demo`: $stagePath"
Write-Output "Manifest: $manifestPath"

if ($PrepareOnly)
{
    return
}
if ([string]::IsNullOrWhiteSpace($NativeRuntimeRoot))
{
    throw "Native execution requires -NativeRuntimeRoot; pass -PrepareOnly to generate the stage only."
}

$oldMdlPath = $env:OPENUSD_MDL_MODULE_PATH
$oldSessionOnly = $env:OPENUSD_VIEWER_ACCEPT_SESSION_ONLY_SOURCE_OPENING
$oldRenderer = $env:OPENUSD_RENDERER
try
{
    $env:OPENUSD_VIEWER_ACCEPT_SESSION_ONLY_SOURCE_OPENING = '1'
    $env:OPENUSD_RENDERER = $Renderer
    if ($warehouseDemo)
    {
        $moduleReport = @(& python (Join-Path $PSScriptRoot 'fetch_simready_mdl.py') `
            --operation Verify --data-root $DataRoot `
            --profile (Join-Path $PSScriptRoot 'datasets\simready-mdl-core.json'))
        if ($LASTEXITCODE -ne 0)
        {
            throw 'The pinned SimReady core MDL sources did not pass verification.'
        }
        $moduleRoot = ($moduleReport -join "`n" | ConvertFrom-Json).moduleRoot
        $env:OPENUSD_MDL_MODULE_PATH = $moduleRoot
    }
    $expectedBackend = switch ($Renderer)
    {
        'Storm' { 'Storm / OpenGL' }
        'D3D12' { 'hdSilk / Direct3D 12' }
        'Vulkan' { 'hdSilk / Vulkan' }
    }
    try
    {
        & (Join-Path $PSScriptRoot 'run-viewer.ps1') `
            -Rid win-x64 `
            -StagePath $stagePath `
            -OutputPath $viewerOutput `
            -SmokeSeconds $SmokeSeconds `
            -ExpectedStatusPattern "^Renderer frame rendered: $expectedBackend;" `
            -CameraPath $cameraPath `
            -NativeRuntimeRoot $NativeRuntimeRoot `
            -NoRestore:$NoRestore
        if ($LASTEXITCODE -ne 0)
        {
            throw "Viewer exited with code $LASTEXITCODE."
        }
    }
    catch
    {
        $viewerStatus = Join-Path $viewerOutput 'viewer-status.txt'
        $failureStatus = if (Test-Path -LiteralPath $viewerStatus)
        {
            Get-Content -LiteralPath $viewerStatus |
                Where-Object { $_ -match '^Renderer (failed|unavailable|lost|frame failed)' } |
                Select-Object -Last 1
        }
        $manifest.render = [ordered]@{
            succeeded = $false
            backend = $expectedBackend
            status = $failureStatus
            error = $_.Exception.Message
            viewerStatusPath = $viewerStatus
        }
        $manifest | ConvertTo-Json -Depth 5 |
            Set-Content -LiteralPath $manifestPath -Encoding utf8NoBOM
        throw
    }
    $viewerStatus = Join-Path $viewerOutput 'viewer-status.txt'
    $renderStatus = if (Test-Path -LiteralPath $viewerStatus)
    {
        Get-Content -LiteralPath $viewerStatus |
            Where-Object { $_ -match "^Renderer frame rendered: $expectedBackend;" } |
            Select-Object -Last 1
    }
    $manifest.render = [ordered]@{
        succeeded = $null -ne $renderStatus
        backend = $expectedBackend
        status = $renderStatus
        viewerStatusPath = $viewerStatus
    }
    $manifest | ConvertTo-Json -Depth 5 |
        Set-Content -LiteralPath $manifestPath -Encoding utf8NoBOM
}
finally
{
    $env:OPENUSD_MDL_MODULE_PATH = $oldMdlPath
    $env:OPENUSD_VIEWER_ACCEPT_SESSION_ONLY_SOURCE_OPENING = $oldSessionOnly
    $env:OPENUSD_RENDERER = $oldRenderer
}
