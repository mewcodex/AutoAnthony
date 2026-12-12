param(
    [Parameter(Mandatory = $true)]
    [string] $SourceRoot,

    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = [System.IO.Path]::GetFullPath($SourceRoot)
$project = [System.IO.Path]::Combine($root, 'ChaosCardGenerator', 'ChaosCardGenerator.csproj')
$registry = [System.IO.Path]::Combine($root, 'ChaosCardGenerator', 'Data', 'catalog_runtime_specs.json')
$temporary = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(),
    'autoanthony_catalog_runtime_specs_' + [System.Guid]::NewGuid().ToString('N') + '.json')

try {
    & dotnet run --project $project -c $Configuration --no-build -- `
        --write-catalog-runtime-specs $temporary
    if ($LASTEXITCODE -ne 0) {
        throw "Catalog RuntimeSpec export failed with exit code $LASTEXITCODE."
    }
    if (-not [System.IO.File]::Exists($registry)) {
        throw "Reviewed catalog RuntimeSpec registry is missing: $registry"
    }
    # Git checks JSON out as LF. The indented .NET exporter uses platform newlines.
    # Decode strictly and compare every other character, including the terminal newline.
    $utf8 = [System.Text.UTF8Encoding]::new($false, $true)
    $expected = $utf8.GetString([System.IO.File]::ReadAllBytes($registry)).Replace("`r`n", "`n")
    $actual = $utf8.GetString([System.IO.File]::ReadAllBytes($temporary)).Replace("`r`n", "`n")
    if (-not [string]::Equals($expected, $actual, [System.StringComparison]::Ordinal)) {
        throw 'Catalog RuntimeSpec registry is stale. Review the catalog/compiler change and deliberately regenerate catalog_runtime_specs.json.'
    }
    $count = [System.Text.RegularExpressions.Regex]::Matches($actual, '(?m)^    "Id":').Count
    Write-Host "Catalog RuntimeSpec registry verified: $count structured operation occurrences."
}
finally {
    if ([System.IO.File]::Exists($temporary)) {
        Remove-Item -LiteralPath $temporary -Force
    }
}
