param([string]$PackagePath = (Join-Path $PSScriptRoot '../ChaosMode/build/AutoAnthony'))

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Publish-AutoAnthonyPackage.ps1')
$deploy = Join-Path $PSScriptRoot '../deploy.ps1'
$tempRoot = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName
$root = Join-Path $tempRoot ("AutoAnthony Deployment Test " + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($root) | Out-Null

function Assert-Equal($actual, $expected, [string]$message) {
    if ($actual -cne $expected) { throw "Expected $expected, got $actual. $message" }
    Write-Output "PASS $message"
}

function Assert-Rejected([scriptblock]$Action, [string]$Message) {
    try {
        & $Action
    } catch {
        if ($_.Exception.Message -notlike "*$Message*") { throw }
        Write-Output "PASS rejected $Message"
        return
    }
    throw "The deployment should have failed: $Message"
}

function Get-PackageFingerprint([string]$Folder) {
    return ($AutoAnthonyPackageFiles | ForEach-Object {
        (Get-FileHash -LiteralPath (Join-Path $Folder $_)).Hash
    }) -join ':'
}

try {
    $game = Join-Path $root 'game'
    $uploader = Join-Path $root 'uploader'
    $workspace = Join-Path $uploader 'AutoAnthony'
    $gameTarget = Join-Path $game 'mods/AutoAnthony'
    $uploaderTarget = Join-Path $workspace 'content'
    $sdk = Join-Path $game 'data_sts2_windows_x86_64'
    $releaseInfo = Join-Path $game 'release_info.json'
    $source = Join-Path $root 'package'
    New-Item -ItemType Directory -Force -Path $sdk, $workspace, $source | Out-Null
    Set-Content -LiteralPath (Join-Path $sdk 'sts2.dll') -Value 'unused by package deployment'
    $minVersion = (Get-Content -LiteralPath (Join-Path $PackagePath 'AutoAnthony.json') -Raw | ConvertFrom-Json).min_game_version
    $compatibleRelease = @{ version = "v$minVersion" } | ConvertTo-Json -Compress
    Set-Content -LiteralPath $releaseInfo -Value $compatibleRelease
    Set-Content -LiteralPath (Join-Path $workspace 'workshop.json') -Value '{"changeNote":"unsubmitted"}'
    foreach ($name in $AutoAnthonyPackageFiles) {
        Copy-Item -LiteralPath (Join-Path $PackagePath $name) -Destination $source
    }
    Set-Content -LiteralPath (Join-Path $source 'AutoAnthony.pdb') -Value 'excluded'
    $expected = Get-PackageFingerprint $source
    $workshopHash = (Get-FileHash -LiteralPath (Join-Path $workspace 'workshop.json')).Hash

    & $deploy -Sts2GameDir $game -UploaderRoot $uploader -PackagePath $source
    Assert-Equal (Get-PackageFingerprint $gameTarget) $expected 'the game received the complete tested package'
    Assert-Equal (Get-PackageFingerprint $uploaderTarget) $expected 'the uploader received the identical package'
    Assert-Equal (Test-Path -LiteralPath (Join-Path $uploaderTarget 'AutoAnthony.pdb')) $false 'the source PDB was excluded'
    Assert-Equal (Test-Path -LiteralPath (Join-Path $gameTarget 'AutoAnthony.pdb')) $false 'the game also excludes the PDB'

    $extra = Join-Path $gameTarget 'local'
    New-Item -ItemType Directory -Path $extra | Out-Null
    Set-Content -LiteralPath (Join-Path $extra 'keep.txt') -Value 'preserved across updates'
    foreach ($target in $gameTarget, $uploaderTarget) {
        Set-Content -LiteralPath (Join-Path $target 'AutoAnthony.pck') -Value 'previous release'
    }
    $previous = Get-PackageFingerprint $gameTarget
    Rename-Item -LiteralPath (Join-Path $source 'AutoAnthony.pck') -NewName 'AutoAnthony.pck.part'
    Assert-Rejected { & $deploy -Sts2GameDir $game -UploaderRoot $uploader -PackagePath $source } 'AutoAnthony.pck'
    Assert-Equal (Get-PackageFingerprint $gameTarget) $previous 'a missing package file leaves the game unchanged'
    Assert-Equal (Get-PackageFingerprint $uploaderTarget) $previous 'a missing package file leaves the uploader unchanged'
    Rename-Item -LiteralPath (Join-Path $source 'AutoAnthony.pck.part') -NewName 'AutoAnthony.pck'

    Set-Content -LiteralPath $releaseInfo -Value '{"version":"v0.111.0"}'
    Assert-Rejected { & $deploy -Sts2GameDir $game -UploaderRoot $uploader -PackagePath $source } 'requires STS2'
    Assert-Equal (Get-PackageFingerprint $gameTarget) $previous 'an incompatible game is unmodified'
    Assert-Equal (Get-PackageFingerprint $uploaderTarget) $previous 'an incompatible game blocks the uploader update'
    Set-Content -LiteralPath $releaseInfo -Value $compatibleRelease

    $heldLock = [IO.File]::Open((Join-Path $workspace '.AutoAnthony-deploy.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
    try {
        Assert-Rejected { & $deploy -Sts2GameDir $game -UploaderRoot $uploader -PackagePath $source } '.AutoAnthony-deploy.lock'
    } finally {
        $heldLock.Dispose()
    }
    Assert-Equal (Get-PackageFingerprint $gameTarget) $previous 'a busy uploader leaves the game package untouched'

    $realMove = ${function:Move-AutoAnthonyDirectory}
    $injectRestoreFailure = $false
    function Move-AutoAnthonyDirectory {
        param([string]$Source, [string]$Destination)
        if ($Destination -eq $uploaderTarget -and [IO.Path]::GetFileName($Source) -eq 'next') {
            throw 'injected uploader publish failure'
        }
        if ($injectRestoreFailure -and $Destination -eq $gameTarget -and [IO.Path]::GetFileName($Source) -eq 'previous') {
            throw 'injected game rollback failure'
        }
        & $realMove -Source $Source -Destination $Destination
    }
    $targets = @(@{ Root = $game; RelativePath = 'mods/AutoAnthony' },
        @{ Root = $workspace; RelativePath = 'content' })
    Assert-Rejected { Publish-AutoAnthonyPackage -Package $source -Destinations $targets } 'injected uploader publish failure'
    Assert-Equal (Get-PackageFingerprint $gameTarget) $previous 'the game rolled back after the uploader publish failed'
    Assert-Equal (Get-PackageFingerprint $uploaderTarget) $previous 'the uploader restored its previous content'
    Assert-Equal (Get-Content -LiteralPath (Join-Path $extra 'keep.txt')) 'preserved across updates' 'nested local files survived rollback'

    $injectRestoreFailure = $true
    Assert-Rejected { Publish-AutoAnthonyPackage -Package $source -Destinations $targets } 'injected uploader publish failure'
    $recoveryStage = Get-ChildItem -LiteralPath $game -Directory -Force -Filter '.AutoAnthony-deploy-*'
    Assert-Equal @($recoveryStage).Count 1 'a failed rollback retains its staging directory'
    Assert-Equal (Get-PackageFingerprint (Join-Path $recoveryStage.FullName 'previous')) $previous 'the previous package remains recoverable'
    & $realMove -Source (Join-Path $recoveryStage.FullName 'previous') -Destination $gameTarget

    & $deploy -Sts2GameDir $game -UploaderRoot $uploader -PackagePath $source
    Assert-Equal (Get-PackageFingerprint $gameTarget) $expected 'a retry installs the complete package'
    Assert-Equal (Get-PackageFingerprint $uploaderTarget) $expected 'a retry synchronizes uploader content'
    Assert-Equal (Get-Content -LiteralPath (Join-Path $extra 'keep.txt')) 'preserved across updates' 'successful update preserved local files'
    Assert-Equal (Get-FileHash -LiteralPath (Join-Path $workspace 'workshop.json')).Hash $workshopHash 'workshop metadata is untouched'
} finally {
    $testDirectory = Get-AutoAnthonyDirectory $root
    if ($testDirectory.Parent.FullName -eq $tempRoot) {
        Remove-Item -LiteralPath $testDirectory.FullName -Recurse -Force
    }
}
