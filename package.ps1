[CmdletBinding()]
param(
    [string] $Go = 'go',
    [switch] $Android
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$projectRoot = [System.IO.Path]::GetFullPath($PSScriptRoot)
$artifactsRoot = [System.IO.Path]::GetFullPath((Join-Path $projectRoot 'artifacts'))
$latestOutput = [System.IO.Path]::GetFullPath((Join-Path $artifactsRoot 'latest'))
$stagingOutput = [System.IO.Path]::GetFullPath((Join-Path $artifactsRoot '.latest-staging'))
$readerRoot = Join-Path $projectRoot 'src\reader'
$version = ([xml](Get-Content -LiteralPath (Join-Path $projectRoot 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
if ($version -cnotmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
    throw 'Expected a stable major.minor.patch version in Directory.Build.props.'
}
$assetRoot = Join-Path $projectRoot 'src\PAPERLEAP\Assets'
$manifest = Join-Path $projectRoot 'src\PAPERLEAP\app.manifest'
$nuget = $env:NUGET_PACKAGES
if (-not $nuget) { $nuget = Join-Path $HOME '.nuget\packages' }

$command = Get-Command $Go -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $command) { throw 'Go 1.27.3 or newer is required. Use -Go to specify go.exe.' }
$goExe = $command.Source

foreach ($outputPath in @($latestOutput, $stagingOutput)) {
    if (-not $outputPath.StartsWith($artifactsRoot + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to replace output outside the artifacts directory: $outputPath"
    }
}
foreach ($path in @($artifactsRoot, $latestOutput, $stagingOutput)) {
    if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Refusing to replace a linked output directory: $path"
    }
}

function Copy-NativeDependency {
    param([string] $Id, [string] $Version, [string] $Directory, [hashtable] $Files)
    $package = "$Id.$Version.nupkg"
    $archive = Join-Path $stagingOutput $package
    foreach ($name in $Files.Keys) {
        $entry = "$Directory/$name"
        $cache = Join-Path $nuget "$Id/$Version/$entry"
        $dest = Join-Path $stagingOutput $name
        if (Test-Path -LiteralPath $cache -PathType Leaf) {
            Copy-Item -LiteralPath $cache -Destination $dest
        } else {
            if (-not (Test-Path -LiteralPath $archive)) {
                Write-Host "Fetching $Id $Version from NuGet..."
                Invoke-WebRequest -UseBasicParsing -Uri "https://api.nuget.org/v3-flatcontainer/$Id/$Version/$package" -OutFile $archive
            }
            $zip = [IO.Compression.ZipFile]::OpenRead($archive)
            try {
                $file = $zip.GetEntry($entry)
                if (-not $file) { throw "Missing $entry in $package" }
                [IO.Compression.ZipFileExtensions]::ExtractToFile($file, $dest)
            } finally {
                $zip.Dispose()
            }
        }
        if ((Get-FileHash -LiteralPath $dest -Algorithm SHA256).Hash -ne $Files[$name]) {
            throw "SHA256 mismatch for $name in $package."
        }
    }
}

if (Test-Path -LiteralPath $stagingOutput) {
    Remove-Item -LiteralPath $stagingOutput -Recurse -Force
}

New-Item -ItemType Directory -Path $stagingOutput -Force | Out-Null

Write-Host 'Preparing pinned Windows x64 dependencies...'
Add-Type -AssemblyName System.IO.Compression.FileSystem
Copy-NativeDependency 'bblanchon.pdfium.win32' '153.0.7999' 'runtimes/win-x64/native' @{
    'pdfium.dll' = 'FB898A1F5ACE57805834F390407500BDB6EF93EFF326A252AD334A8AAE809D8E'
}
Copy-NativeDependency 'microsoft.ai.directml' '1.15.4' 'bin/x64-win' @{
    'DirectML.dll' = '9C9E6D822561C6C41B90E6994B3E8857CF1D66DBFB1E0C4C799C7C89B4E92DA1'
}
Copy-NativeDependency 'microsoft.ml.onnxruntime.directml' '1.24.4' 'runtimes/win-x64/native' @{
    'onnxruntime.dll' = 'E7EEDEC6A6F26DC39DC948276A75EF6D2BEE3FFF944D874CEED0BBD3B97BFF40'
    'onnxruntime_providers_shared.dll' = '265C8DAF29637CB259CAC8BE9F08F2CD45F3883F0F0E4949CBFDDD5B4CBEC3B6'
}
foreach ($name in @('comic-hd.onnx', 'spanv2-denoise.onnx')) {
    Copy-Item -LiteralPath (Join-Path $assetRoot $name) -Destination $stagingOutput
}
$stagedExecutable = Join-Path $stagingOutput 'PAPERLEAP.exe'
$notices = Join-Path $stagingOutput 'NOTICES.txt'
$previousCgo = $env:CGO_ENABLED
$previousArch = $env:GOARCH
$previousOS = $env:GOOS
Push-Location -LiteralPath $readerRoot
try {
    $env:CGO_ENABLED = '0'
    $env:GOARCH = 'amd64'
    $env:GOOS = 'windows'
    Write-Host 'Running the native Go and MyGo test suite...'
    & (Join-Path $readerRoot 'test.ps1') -Go $goExe -NativeDirectory $stagingOutput
    Write-Host 'Publishing the native MyGo reader...'
    & $goExe build -mod=readonly -trimpath -ldflags "-s -w -H=windowsgui -X main.bundled=yes -X main.appVersion=$version" -o $stagedExecutable ./cmd/paperleap
    if ($LASTEXITCODE -ne 0) { throw "PAPERLEAP build failed with exit code $LASTEXITCODE." }
    $goRoot = & $goExe env GOROOT
    if ($LASTEXITCODE -ne 0) { throw 'Cannot locate the Go runtime license.' }
    $modules = & $goExe list -mod=readonly -deps -f '{{with .Module}}{{if not .Main}}{{.Path}}@{{.Version}}|{{.Dir}}{{end}}{{end}}' ./cmd/paperleap
    if ($LASTEXITCODE -ne 0) { throw 'Cannot enumerate Go dependencies.' }
    $licenseRoot = Join-Path $projectRoot 'licenses'
    $texts = @(
        'PAPERLEAP'
        [IO.File]::ReadAllText((Join-Path $projectRoot 'LICENSE'))
        'Go'
        [IO.File]::ReadAllText((Join-Path $goRoot 'LICENSE'))
        foreach ($entry in ($modules | Sort-Object -Unique)) {
            $module, $dir = $entry -split '\|', 2
            $module
            $licenses = Get-ChildItem -LiteralPath $dir -File | Where-Object Name -Match '^(LICENSE|COPYING|NOTICE)([.-].*)?$'
            if (-not $licenses) { throw "Missing license for $module" }
            foreach ($file in $licenses) { [IO.File]::ReadAllText($file.FullName) }
        }
        foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $licenseRoot 'PDFium') -Recurse -File)) {
            $file.FullName.Substring($licenseRoot.Length + 1)
            [IO.File]::ReadAllText($file.FullName)
        }
        foreach ($file in (Get-ChildItem -LiteralPath $licenseRoot -File | Where-Object Name -Match '^(DirectML|ONNXRuntime|NTIRE2026_ESR)')) {
            $file.Name
            [IO.File]::ReadAllText($file.FullName)
        }
    )
    [IO.File]::WriteAllText($notices, ($texts -join "`r`n`r`n"))
    & $goExe run -mod=readonly ./cmd/bundle $stagedExecutable (Join-Path $assetRoot 'app.ico') $manifest
    if ($LASTEXITCODE -ne 0) { throw 'Embedding or verifying native resources failed.' }
} finally {
    $env:CGO_ENABLED = $previousCgo
    $env:GOARCH = $previousArch
    $env:GOOS = $previousOS
    Pop-Location
}

$executable = Join-Path $latestOutput 'PAPERLEAP.exe'
New-Item -ItemType Directory -Path $latestOutput -Force | Out-Null
# Publish atomically. A running reader may still hold the previous binary.
if (Test-Path -LiteralPath $executable) {
    [IO.File]::Replace($stagedExecutable, $executable, [NullString]::Value)
} else {
    [IO.File]::Move($stagedExecutable, $executable)
}
# Only remove the known outputs of the retired verification build.
foreach ($name in @('PAPERLEAP.ReaderCheck.exe', 'ReaderCheck-NOTICES.txt', 'pdfium.dll', 'DirectML.dll',
    'onnxruntime.dll', 'onnxruntime_providers_shared.dll', 'comic-hd.onnx', 'spanv2-denoise.onnx')) {
    $obsolete = Join-Path $latestOutput $name
    if (Test-Path -LiteralPath $obsolete -PathType Leaf) {
        Remove-Item -LiteralPath $obsolete -Force
    }
}
Remove-Item -LiteralPath $stagingOutput -Recurse -Force

Write-Host ''
Write-Host 'Latest package is ready:' -ForegroundColor Green
Write-Host $executable -ForegroundColor Green

if ($Android) {
    & (Join-Path $projectRoot 'package-android.ps1')
}
