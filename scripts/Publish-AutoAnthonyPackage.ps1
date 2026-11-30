$AutoAnthonyPackageFiles = @('AutoAnthony.dll', 'AutoAnthony.json', 'AutoAnthony.pck')

function Get-AutoAnthonyDirectory {
    param([Parameter(Mandatory)][string]$Path)

    $item = Get-Item -LiteralPath $Path -Force
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Expected a regular directory: $Path"
    }
    return $item
}

function Copy-AutoAnthonyDirectoryContents {
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination,
        [string[]]$ManagedFiles = @()
    )

    foreach ($item in Get-ChildItem -LiteralPath $Source -Force) {
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Cannot safely preserve a link inside the deployment directory: $($item.FullName)"
        }
        if ($item.Name -in $ManagedFiles) {
            if ($item.PSIsContainer) { throw "Expected a file at $($item.FullName)" }
            continue
        }
        $copy = Join-Path $Destination $item.Name
        if ($item.PSIsContainer) {
            [IO.Directory]::CreateDirectory($copy) | Out-Null
            Copy-AutoAnthonyDirectoryContents -Source $item.FullName -Destination $copy
        } else {
            [IO.File]::Copy($item.FullName, $copy)
        }
    }
}

function Move-AutoAnthonyDirectory {
    param([Parameter(Mandatory)][string]$Source, [Parameter(Mandatory)][string]$Destination)
    [IO.Directory]::Move($Source, $Destination)
}

function Publish-AutoAnthonyPackage {
    param(
        [Parameter(Mandatory)][string]$Package,
        [Parameter(Mandatory)][hashtable[]]$Destinations
    )

    $packageRoot = (Get-AutoAnthonyDirectory $Package).FullName
    foreach ($name in $AutoAnthonyPackageFiles) {
        $artifact = Get-Item -LiteralPath (Join-Path $packageRoot $name) -Force
        if ($artifact.PSIsContainer -or $artifact.Length -eq 0 -or
            ($artifact.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Missing or invalid package file: $($artifact.FullName)"
        }
    }
    $transactions = [Collections.Generic.List[hashtable]]::new()
    $stagedPackage = $packageRoot
    try {
        foreach ($destination in $Destinations) {
            # Keep staging and its lock outside the directories scanned by the game and uploader.
            $root = (Get-AutoAnthonyDirectory $destination.Root).FullName
            $target = [IO.Path]::GetFullPath((Join-Path $root $destination.RelativePath))
            $parent = [IO.Path]::GetDirectoryName($target)
            if ($parent -ne $root) {
                if ([IO.Path]::GetDirectoryName($parent) -ne $root) {
                    throw "Deployment destination is outside its staging root: $target"
                }
                [IO.Directory]::CreateDirectory($parent) | Out-Null
                [void](Get-AutoAnthonyDirectory $parent)
            }
            if ($target -eq $packageRoot -or @($transactions | Where-Object Target -eq $target).Count -ne 0) {
                throw "Deployment destinations must be distinct from one another and from the source package: $target"
            }
            $lock = [IO.File]::Open((Join-Path $root '.AutoAnthony-deploy.lock'),
                [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            $stage = Join-Path $root ('.AutoAnthony-deploy-' + [Guid]::NewGuid().ToString('N'))
            $transaction = @{
                Root = $root; Target = $target; Lock = $lock; Stage = $stage
                Next = (Join-Path $stage 'next'); Previous = (Join-Path $stage 'previous')
                SavedPrevious = $false; Installed = $false; KeepStage = $false
            }
            $transactions.Add($transaction)
            [IO.Directory]::CreateDirectory($transaction.Next) | Out-Null
            if (Test-Path -LiteralPath $target) {
                $existing = Get-AutoAnthonyDirectory $target
                Copy-AutoAnthonyDirectoryContents -Source $existing.FullName -Destination $transaction.Next `
                    -ManagedFiles $AutoAnthonyPackageFiles
            }
            foreach ($name in $AutoAnthonyPackageFiles) {
                [IO.File]::Copy((Join-Path $stagedPackage $name), (Join-Path $transaction.Next $name), $true)
            }
            # Every later destination copies the same three files from the already prepared package.
            $stagedPackage = $transaction.Next
        }

        foreach ($transaction in $transactions) {
            if (Test-Path -LiteralPath $transaction.Target) {
                [void](Get-AutoAnthonyDirectory $transaction.Target)
                Move-AutoAnthonyDirectory -Source $transaction.Target -Destination $transaction.Previous
                $transaction.SavedPrevious = $true
            }
            Move-AutoAnthonyDirectory -Source $transaction.Next -Destination $transaction.Target
            $transaction.Installed = $true
        }
    } catch {
        for ($index = $transactions.Count - 1; $index -ge 0; $index--) {
            $transaction = $transactions[$index]
            try {
                if ($transaction.Installed) {
                    Move-AutoAnthonyDirectory -Source $transaction.Target -Destination $transaction.Next
                }
                if ($transaction.SavedPrevious) {
                    Move-AutoAnthonyDirectory -Source $transaction.Previous -Destination $transaction.Target
                }
            } catch {
                $transaction.KeepStage = $true
                Write-Warning "Could not roll back $($transaction.Target). Recovery files are in $($transaction.Stage). $($_.Exception.Message)"
            }
        }
        throw
    } finally {
        foreach ($transaction in $transactions) {
            try {
                if (!$transaction.KeepStage -and (Test-Path -LiteralPath $transaction.Stage)) {
                    $stageItem = Get-AutoAnthonyDirectory $transaction.Stage
                    if ($stageItem.Parent.FullName -ne $transaction.Root) {
                        throw "Unexpected deployment staging parent: $($stageItem.FullName)"
                    }
                    Remove-Item -LiteralPath $stageItem.FullName -Recurse -Force
                }
            } catch {
                Write-Warning "Could not remove deployment staging directory $($transaction.Stage). $($_.Exception.Message)"
            } finally {
                $transaction.Lock.Dispose()
            }
        }
    }
}
