#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SourceDll,
    [Parameter(Mandatory)][string]$PluginsDirectory,
    [switch]$TrustPlugin
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Cleanup.ps1"
if (!$TrustPlugin) { throw 'Inspection runs plugin code. Supply -TrustPlugin only for a trusted DLL and its dependencies.' }
$source = Get-Item -LiteralPath $SourceDll
if ($source.PSIsContainer -or $source.Name -notlike '*.Source.dll' -or $source.LinkType) { throw 'Expected a regular *.Source.dll file.' }
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PluginsDirectory)
$work = [IO.Directory]::CreateTempSubdirectory('pl-wrap-').FullName
$stage = $null
try {
    $build = Join-Path $work 'publish'
    dotnet publish "$PSScriptRoot/SourceAdapter.csproj" -c Release --no-self-contained --artifacts-path "$work/build" -o $build
    if ($LASTEXITCODE) { throw 'Adapter build failed.' }
    $legacy = [IO.Directory]::CreateDirectory("$build/legacy").FullName
    foreach ($file in (Get-ChildItem -LiteralPath $source.DirectoryName -File)) {
        if ($file.Name -like '*.Source.dll' -and $file.FullName -ne $source.FullName) { continue }
        if ($file.Name -eq 'PAPERLEAP.Online.dll') { continue }
        if ($file.Name -like '*.dll' -or $file.Name -eq ($source.BaseName + '.deps.json')) {
            if ($file.LinkType) { throw "Unexpected dependency link $file" }
            [IO.File]::Copy($file.FullName, (Join-Path $legacy $file.Name))
        }
    }
    $metadata = & "$build/SourceAdapter.exe" --inspect
    if ($LASTEXITCODE) { throw 'No loadable v1 sources, missing dependencies or duplicate IDs.' }
    $sources = @($metadata | ConvertFrom-Json)
    $reserved = 'komiic-cn komiic copymanga zaimanhua baozimh godamh mkzhan dongmanmanhua manhuagui mangabz manhuaren dm5 creativecomic mangadex weebcentral rawkuma'.Split(' ')
    foreach ($entry in $sources) {
        $id = $entry.id
        $site = [uri]$entry.website
        if ($id -cnotmatch '^[a-z][a-z0-9_-]{0,63}\z' -or $reserved -contains $id -or
            $id -match '^(con|prn|aux|nul|com\d|lpt\d)$' -or !$site.IsAbsoluteUri -or
            $site.Scheme -ne 'https' -or !$site.Host -or $site.Query -or $site.Fragment -or $site.UserInfo -or
            [string]::IsNullOrWhiteSpace($entry.name) -or $entry.name -match '\p{Cc}' -or
            [Text.Encoding]::UTF8.GetByteCount($entry.name) -gt 128) { throw "Unsupported manifest for '$id'." }
        if (Test-Path -LiteralPath (Join-Path $target $id)) { throw "Refusing to overwrite '$id'." }
    }
    [void][IO.Directory]::CreateDirectory($target)
    $stage = (New-Item -ItemType Directory -Path (Join-Path $target ('.staging-' + [guid]::NewGuid().ToString('N')))).FullName
    foreach ($entry in $sources) {
        $id = $entry.id
        $dir = Join-Path $stage $id
        Copy-Item -LiteralPath $build -Destination $dir -Recurse
        [IO.File]::Move("$dir/SourceAdapter.exe", "$dir/$id.Source.exe")
        $manifest = $entry | ConvertTo-Json -Compress
        if ([Text.Encoding]::UTF8.GetByteCount($manifest) -gt 16384) { throw 'Manifest too large.' }
        [IO.File]::WriteAllText("$dir/$id.Source.json", $manifest)
    }
    foreach ($entry in $sources) {
        $path = Join-Path $target $entry.id
        [IO.Directory]::Move((Join-Path $stage $entry.id), $path)
        Write-Output $path
    }
} finally {
    Remove-AdapterTemporaryDirectory $stage $target '.staging-'
    Remove-AdapterTemporaryDirectory $work ([IO.Path]::GetTempPath()) 'pl-wrap-'
}
