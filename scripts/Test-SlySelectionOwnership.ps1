param([string]$GameDir = $env:STS2_GAME_DIR)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Resolve-Sts2GameDir.ps1')
$GameDir = Resolve-Sts2GameDir -ExplicitPath $GameDir
if ([string]::IsNullOrWhiteSpace($GameDir)) {
    throw 'STS2 install not found. Pass -GameDir or set STS2_GAME_DIR.'
}

$project = Join-Path $PSScriptRoot '../tests/CombatSelectionLifetimeRegression'
dotnet run --project $project -c Release "-p:Sts2GameDir=$GameDir"
if ($LASTEXITCODE -ne 0) { throw "Combat selection regression failed with exit code $LASTEXITCODE." }
