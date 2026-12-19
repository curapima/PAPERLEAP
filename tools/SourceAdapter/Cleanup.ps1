function Remove-AdapterTemporaryDirectory {
    param([string]$Path, [string]$Parent, [string]$Prefix)
    if (!$Path -or !(Test-Path -LiteralPath $Path)) { return }
    $item = Get-Item -LiteralPath $Path -Force
    $resolved = (Resolve-Path -LiteralPath $Path).ProviderPath
    $expected = [IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $Parent).ProviderPath)
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        ![IO.Path]::IsPathFullyQualified($resolved) -or
        [IO.Path]::GetDirectoryName($resolved) -ne $expected -or
        !$item.Name.StartsWith($Prefix, [StringComparison]::Ordinal)) {
        throw "Refusing unexpected cleanup path '$Path'."
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
