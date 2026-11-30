param(
  [string]$GameDir = $env:STS2_GAME_DIR,
  [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$projectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoDir = (Resolve-Path (Join-Path $projectDir "..")).Path
. (Join-Path $repoDir "scripts\Resolve-Sts2GameDir.ps1")
$GameDir = Resolve-Sts2GameDir -ExplicitPath $GameDir
if ([string]::IsNullOrWhiteSpace($GameDir)) {
  throw "STS2 install not found. Pass -GameDir or set STS2_GAME_DIR."
}
$gameDll = Join-Path $GameDir "data_sts2_windows_x86_64\sts2.dll"
if (-not (Test-Path -LiteralPath $gameDll)) {
  throw "STS2 game DLL not found: $gameDll"
}

$buildDir = Join-Path $projectDir "build"
$outputDir = Join-Path $buildDir "AutoAnthony"

$generatorProject = Join-Path $repoDir "ChaosCardGenerator\ChaosCardGenerator.csproj"
dotnet build $generatorProject -c $Configuration
if ($LASTEXITCODE -ne 0) { throw "generator build failed with exit code $LASTEXITCODE" }
$structuredCatalogAudit = Join-Path $repoDir "scripts\Verify-StructuredComponentCatalog.ps1"
powershell -NoProfile -ExecutionPolicy Bypass -File $structuredCatalogAudit `
  -SourceRoot $repoDir -Configuration $Configuration
if ($LASTEXITCODE -ne 0) { throw "structured component catalog audit failed with exit code $LASTEXITCODE" }
$runtimeSpecAudit = Join-Path $repoDir "scripts\Verify-CatalogRuntimeSpecs.ps1"
powershell -NoProfile -ExecutionPolicy Bypass -File $runtimeSpecAudit `
  -SourceRoot $repoDir -Configuration $Configuration
if ($LASTEXITCODE -ne 0) { throw "catalog RuntimeSpec audit failed with exit code $LASTEXITCODE" }
$executionAudit = Join-Path $repoDir "scripts\Audit-ExecutionTemplateCoverage.ps1"
powershell -NoProfile -ExecutionPolicy Bypass -File $executionAudit `
  -SourceRoot $repoDir -Configuration $Configuration
if ($LASTEXITCODE -ne 0) { throw "execution-template audit failed with exit code $LASTEXITCODE" }
$apiContractProject = Join-Path $repoDir "ApiContractSmoke\ApiContractSmoke.csproj"
dotnet build $apiContractProject -c $Configuration "/p:Sts2GameDir=$GameDir"
if ($LASTEXITCODE -ne 0) { throw "component API contract build failed with exit code $LASTEXITCODE" }

dotnet build (Join-Path $projectDir "ChaosMode.csproj") -c $Configuration "/p:Sts2GameDir=$GameDir"
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }

$binDir = Join-Path $projectDir "bin\$Configuration\net9.0"
$packer = Join-Path $repoDir "tools\pack_godot_pck.py"
if (-not (Test-Path -LiteralPath $packer -PathType Leaf)) {
  throw "Godot PCK packer not found: $packer"
}

# Stage outside the distributable directory so a failed build leaves the previous package intact.
$resolvedProject = (Resolve-Path -LiteralPath $projectDir).ProviderPath
New-Item -ItemType Directory -Path $buildDir -Force | Out-Null
$buildItem = Get-Item -LiteralPath $buildDir
if (-not $buildItem.PSIsContainer -or ($buildItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    $buildItem.Parent.FullName -ne $resolvedProject) {
  throw "Build output must be a directory inside the project: $buildDir"
}
$stage = Join-Path $buildItem.FullName (".AutoAnthony-stage-" + [Guid]::NewGuid().ToString("N"))
$package = Join-Path $stage "package"
$pckRoot = Join-Path $stage "pck_src"
$previousPackage = Join-Path $stage "previous"
$published = $false

try {
  New-Item -ItemType Directory -Path $package, $pckRoot | Out-Null
  Copy-Item -LiteralPath (Join-Path $binDir "AutoAnthony.dll") -Destination $package
  Copy-Item -LiteralPath (Join-Path $projectDir "mod_manifest.json") -Destination (Join-Path $package "AutoAnthony.json")
  Copy-Item -LiteralPath (Join-Path $projectDir "mod_manifest.json") -Destination (Join-Path $pckRoot "mod_manifest.json")

  $locDestination = Join-Path $pckRoot "AutoAnthony\localization"
  New-Item -ItemType Directory -Path $locDestination -Force | Out-Null
  Copy-Item -Path (Join-Path $projectDir "assets\localization\*") -Destination $locDestination -Recurse -Force
  Copy-Item -LiteralPath (Join-Path $projectDir "assets\mod_image.png") -Destination (Join-Path $pckRoot "AutoAnthony\mod_image.png")

  $pckPath = Join-Path $package "AutoAnthony.pck"
  python $packer $pckRoot -o $pckPath --engine-version 4.5.1 --pack-version 3
  if ($LASTEXITCODE -ne 0) { throw "PCK packing failed with exit code $LASTEXITCODE" }
  if (-not (Test-Path -LiteralPath $pckPath -PathType Leaf) -or (Get-Item -LiteralPath $pckPath).Length -eq 0) {
    throw "PCK packing did not produce a nonempty archive."
  }

  # A directory move on the same volume keeps the package manifest, DLL and PCK together.
  $publishLock = [IO.File]::Open((Join-Path $buildItem.FullName ".AutoAnthony-publish.lock"),
    [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
  try {
    if (Test-Path -LiteralPath $outputDir) {
      $outputItem = Get-Item -LiteralPath $outputDir
      if (-not $outputItem.PSIsContainer -or ($outputItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
          $outputItem.Parent.FullName -ne $buildItem.FullName) {
        throw "Refusing to replace a package outside the verified build directory: $outputDir"
      }
      [IO.Directory]::Move($outputItem.FullName, $previousPackage)
    }
    try {
      [IO.Directory]::Move($package, $outputDir)
      $published = $true
    }
    catch {
      if (Test-Path -LiteralPath $previousPackage) {
        [IO.Directory]::Move($previousPackage, $outputDir)
      }
      throw
    }
  }
  finally {
    $publishLock.Dispose()
  }
}
finally {
  if (-not $published -and (Test-Path -LiteralPath $previousPackage)) {
    Write-Warning "The previous package remains in $previousPackage after a failed restore."
  }
  elseif (Test-Path -LiteralPath $stage) {
    $stageItem = Get-Item -LiteralPath $stage
    if ($stageItem.Parent.FullName -eq $buildItem.FullName -and
        -not ($stageItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
      Remove-Item -LiteralPath $stageItem.FullName -Recurse -Force
    }
  }
}

Write-Host "Built AutoAnthony against the installed STS2 game: $outputDir"
