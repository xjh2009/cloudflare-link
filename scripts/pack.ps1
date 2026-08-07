param(
    [string] $Version = '1.0.0',
    [string] $PclCoreVersion = '2026.07.1',
    [string] $PclHostRoot = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($PclHostRoot)) {
    $PclHostRoot = Join-Path $root '..\PCL2-Nex'
}
$PclHostRoot = [IO.Path]::GetFullPath($PclHostRoot)

if ($Version -notmatch '^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$') {
    throw "Invalid semantic version: $Version"
}
if ($PclCoreVersion -notmatch '^\d{4}\.\d{2}\.\d+$') {
    throw "Invalid PCL Core version: $PclCoreVersion"
}

$project = Join-Path $root 'src\CloudflareLink.Plugin\CloudflareLink.Plugin.csproj'
$testProject = Join-Path $root 'tests\CloudflareLink.Smoke\CloudflareLink.Smoke.csproj'
$stage = Join-Path $root 'artifacts\xjh2009.cloudflare.link'
$artifact = Join-Path $root "artifacts\xjh2009.cloudflare.link-$Version-anycpu.pclx"
$zipPath = [IO.Path]::ChangeExtension($artifact, '.zip')

dotnet build $project `
    -c Release `
    -p:Platform=AnyCPU `
    -p:PclHostRoot=$PclHostRoot `
    -p:PluginVersion=$Version `
    -t:PublishPlugin
if ($LASTEXITCODE -ne 0) { throw 'Cloudflare plugin build failed.' }

dotnet run --project $testProject `
    -c Release `
    -p:PclHostRoot=$PclHostRoot `
    -- $stage
if ($LASTEXITCODE -ne 0) { throw 'Cloudflare plugin smoke test failed.' }

$pluginJsonPath = Join-Path $stage 'plugin.json'
$pluginJson = [IO.File]::ReadAllText($pluginJsonPath, [Text.UTF8Encoding]::new($false)) | ConvertFrom-Json
$pluginJson.version = $Version
$pluginJson.pclCoreVersion = $PclCoreVersion
$pluginJsonContent = ($pluginJson | ConvertTo-Json -Depth 20) + [Environment]::NewLine
[IO.File]::WriteAllText($pluginJsonPath, $pluginJsonContent, [Text.UTF8Encoding]::new($false))

if (Test-Path -LiteralPath $artifact) { Remove-Item -LiteralPath $artifact -Force }
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zipPath
Move-Item -LiteralPath $zipPath -Destination $artifact

Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($artifact)
try {
    $entries = $archive.Entries.FullName | ForEach-Object { $_ -replace '\\', '/' }
    foreach ($required in @(
        'plugin.json',
        'README.md',
        'LICENSE',
        'lib/PCL.CloudflareLinkPlugin.dll',
        'mixins/xjh2009.cloudflare.link.mixins.json'
    )) {
        if ($entries -notcontains $required) { throw "PCLX is missing $required" }
    }
    if ($entries | Where-Object { $_ -match '(^|/)PCL\.Core\.dll$|(^|/)Plain Craft Launcher 2\.dll$|(^|/)PCL\.Plugin\.Abstractions\.dll$|(^|/)cloudflared\.exe$|\.pdb$' }) {
        throw 'PCLX contains a forbidden file.'
    }
} finally {
    $archive.Dispose()
}

$hash = (Get-FileHash -LiteralPath $artifact -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "PCLX: $artifact"
Write-Host "SHA256: $hash"
