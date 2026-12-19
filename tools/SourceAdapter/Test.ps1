#Requires -Version 7.4
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Cleanup.ps1"
$work = [IO.Directory]::CreateTempSubdirectory('pl-adapter-test-').FullName
try {
    dotnet build "$PSScriptRoot/Fixture/Fixture.Source.csproj" -c Release --artifacts-path "$work/build"
    if ($LASTEXITCODE) { throw 'Fixture build failed.' }
    $dll = "$work/build/bin/Fixture.Source/release/Fixture.Source.dll"
    $plugins = "$work/plugins"
    & "$PSScriptRoot/Wrap.ps1" -SourceDll $dll -PluginsDirectory $plugins -TrustPlugin
    foreach ($id in 'adapter-demo','adapter-second') {
        $prefix = "$plugins/$id/$id.Source"
        $manifest = Get-Content -LiteralPath "$prefix.json" -Raw | ConvertFrom-Json
        if ($manifest.version -ne 1 -or $manifest.id -cne $id -or $manifest.name -ne '测试漫画源') { throw 'Invalid manifest' }
        $search = '{"version":1,"action":"search","keyword":"书","offset":2,"limit":5}' | & "$prefix.exe" | ConvertFrom-Json
        if ($LASTEXITCODE -or !$search.hasMore -or $search.comics[0].title -ne '书-2-5' -or $search.comics[0].id -ne $id) { throw 'Search failed' }
        $list = '{"version":1,"action":"chapters","comicId":"abc"}' | & "$prefix.exe" | ConvertFrom-Json
        if ($LASTEXITCODE -or $list.chapters[0].id -ne 'abc-1') { throw 'Chapters failed' }
        $book = '{"version":1,"action":"pages","comicId":"abc","chapterId":"abc-1"}' | & "$prefix.exe" | ConvertFrom-Json
        $page = $book.pages[0]
        if ($LASTEXITCODE -or $page.url -ne 'https://example.invalid/abc/abc-1.jpg' -or $page.offlineKey -or
            $page.width -ne 600 -or !$page.headers.Referer) { throw 'Pages failed' }
    }
    try {
        & "$PSScriptRoot/Wrap.ps1" -SourceDll $dll -PluginsDirectory $plugins -TrustPlugin
        throw 'Overwrite was allowed'
    } catch {
        if ($_.Exception.Message -notlike 'Refusing to overwrite*') { throw }
    }
    Write-Output 'PASS: two manifests, search, chapters, pages and overwrite protection'
} finally {
    Remove-AdapterTemporaryDirectory $work ([IO.Path]::GetTempPath()) 'pl-adapter-test-'
}
