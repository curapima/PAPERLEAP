[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$projectRoot = [System.IO.Path]::GetFullPath($PSScriptRoot)
$artifactsRoot = [System.IO.Path]::GetFullPath((Join-Path $projectRoot 'artifacts'))
$latestOutput = [System.IO.Path]::GetFullPath((Join-Path $artifactsRoot 'latest'))
$stagingOutput = [System.IO.Path]::GetFullPath((Join-Path $artifactsRoot '.latest-staging'))
$projectFile = Join-Path $projectRoot 'src\PAPERLEAP\PAPERLEAP.csproj'
$solutionFile = Join-Path $projectRoot 'PAPERLEAP.sln'

foreach ($outputPath in @($latestOutput, $stagingOutput)) {
    if (-not $outputPath.StartsWith($artifactsRoot + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to replace output outside the artifacts directory: $outputPath"
    }
}

Write-Host 'Running Release tests...'
dotnet test $solutionFile --configuration Release --nologo
if ($LASTEXITCODE -ne 0) {
    throw "Release tests failed with exit code $LASTEXITCODE. The existing latest package was left untouched."
}

if (Test-Path -LiteralPath $stagingOutput) {
    Remove-Item -LiteralPath $stagingOutput -Recurse -Force
}

New-Item -ItemType Directory -Path $stagingOutput -Force | Out-Null

Write-Host 'Publishing the one canonical package...'
dotnet publish $projectFile `
    --configuration Release `
    --runtime win-x64 `
    --self-contained true `
    --output $stagingOutput `
    --nologo `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:PublishReadyToRun=true `
    -p:DebugType=None `
    -p:DebugSymbols=false

if ($LASTEXITCODE -ne 0) {
    throw "Publish failed with exit code $LASTEXITCODE."
}

$stagedExecutable = Join-Path $stagingOutput 'PAPERLEAP.exe'
if (-not (Test-Path -LiteralPath $stagedExecutable -PathType Leaf)) {
    throw "Publish completed without the expected executable: $stagedExecutable"
}

foreach ($name in @('LICENSE', 'THIRD-PARTY-NOTICES.md', 'README.md')) {
    Copy-Item -LiteralPath (Join-Path $projectRoot $name) -Destination $stagingOutput
}
Copy-Item -LiteralPath (Join-Path $projectRoot 'licenses') -Destination $stagingOutput -Recurse
Copy-Item -LiteralPath (Join-Path $projectRoot 'docs') -Destination $stagingOutput -Recurse
foreach ($name in @('CHANGELOG.md', 'AGENTS.md')) {
    Copy-Item -LiteralPath (Join-Path $projectRoot $name) -Destination $stagingOutput
}

if (Test-Path -LiteralPath $latestOutput) {
    Remove-Item -LiteralPath $latestOutput -Recurse -Force
}
Move-Item -LiteralPath $stagingOutput -Destination $latestOutput

$executable = Join-Path $latestOutput 'PAPERLEAP.exe'
$archive = Join-Path $artifactsRoot 'PAPERLEAP-win-x64.zip'
Compress-Archive -Path (Join-Path $latestOutput '*') -DestinationPath $archive -Force
$checksum = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
[System.IO.File]::WriteAllText((Join-Path $artifactsRoot 'SHA256SUMS.txt'),
    "$checksum  PAPERLEAP-win-x64.zip`n", [System.Text.UTF8Encoding]::new($false))

Write-Host ''
Write-Host 'Latest package is ready:' -ForegroundColor Green
Write-Host $executable -ForegroundColor Green
