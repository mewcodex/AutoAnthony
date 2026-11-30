param(
    [string]$Sts2GameDir = $env:STS2_GAME_DIR,
    [string]$UploaderRoot = "",
    [string]$Configuration = "Release",
    [string]$PackagePath = ""
)

$ErrorActionPreference = "Stop"
$repoDir = $PSScriptRoot
. (Join-Path $repoDir "scripts\Resolve-Sts2GameDir.ps1")
. (Join-Path $repoDir "scripts\Publish-AutoAnthonyPackage.ps1")

$Sts2GameDir = Resolve-Sts2GameDir -ExplicitPath $Sts2GameDir
if ([string]::IsNullOrWhiteSpace($Sts2GameDir)) {
    throw "STS2 install not found. Pass -Sts2GameDir or set STS2_GAME_DIR."
}
$Sts2GameDir = (Get-AutoAnthonyDirectory $Sts2GameDir).FullName
$gameDll = Join-Path $Sts2GameDir "data_sts2_windows_x86_64\sts2.dll"
if (!(Test-Path -LiteralPath $gameDll -PathType Leaf)) {
    throw "STS2 game DLL not found: $gameDll"
}

function Confirm-AutoAnthonyGameVersion([string]$ManifestPath) {
    $manifest = Get-Content -LiteralPath $ManifestPath -Raw | ConvertFrom-Json
    if ($manifest.id -cne 'AutoAnthony') {
        throw "Expected the AutoAnthony package manifest at $ManifestPath."
    }
    $releaseInfo = Join-Path $Sts2GameDir 'release_info.json'
    if ($manifest.min_game_version -and (Test-Path -LiteralPath $releaseInfo -PathType Leaf)) {
        $gameRelease = Get-Content -LiteralPath $releaseInfo -Raw | ConvertFrom-Json
        if ($gameRelease.version -and
            ([version]($gameRelease.version -replace '^[vV]', '')) -lt ([version]$manifest.min_game_version)) {
            throw "AutoAnthony requires STS2 $($manifest.min_game_version) or later. Found $($gameRelease.version) at $Sts2GameDir."
        }
    }
}

$defaultPackage = Join-Path $repoDir "ChaosMode\build\AutoAnthony"
if ([string]::IsNullOrWhiteSpace($PackagePath)) {
    Confirm-AutoAnthonyGameVersion (Join-Path $repoDir 'ChaosMode\mod_manifest.json')
    & (Join-Path $repoDir "build.ps1") -Sts2GameDir $Sts2GameDir -Configuration $Configuration
    $PackagePath = $defaultPackage
}
$package = (Get-AutoAnthonyDirectory $PackagePath).FullName

$destinations = @(@{ Root = $Sts2GameDir; RelativePath = 'mods\AutoAnthony' })
if (-not [string]::IsNullOrWhiteSpace($UploaderRoot)) {
    $uploaderWorkspace = New-Item -ItemType Directory -Force -Path (Join-Path $UploaderRoot 'AutoAnthony')
    $destinations += @{ Root = $uploaderWorkspace.FullName; RelativePath = 'content' }
}

$sourceLock = $null
try {
    if ($package -eq $defaultPackage) {
        # Use the same lock as build.ps1 so all destinations see the same package revision.
        $sourceLock = [IO.File]::Open((Join-Path (Split-Path -Parent $package) '.AutoAnthony-publish.lock'),
            [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    }
    Confirm-AutoAnthonyGameVersion (Join-Path $package 'AutoAnthony.json')
    Publish-AutoAnthonyPackage -Package $package -Destinations $destinations
} finally {
    if ($null -ne $sourceLock) { $sourceLock.Dispose() }
}

Write-Output "Deployed game mod: $(Join-Path $Sts2GameDir 'mods\AutoAnthony')"
if ($destinations.Count -gt 1) {
    Write-Output "Updated uploader content: $(Join-Path $uploaderWorkspace.FullName 'content')"
}
