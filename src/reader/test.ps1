[CmdletBinding()]
param(
    [string] $Go = 'go',
    [string] $NativeDirectory,
    [switch] $Race
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Tests load the same Windows DLLs as the application. A native run must
# fail loudly if a requested backend or model is absent.
$previousPdfium = $env:PAPERLEAP_PDFIUM
$previousOnnx = $env:PAPERLEAP_ONNX
$previousCgo = $env:CGO_ENABLED
$goExe = (Get-Command $Go -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
if ($NativeDirectory) {
    $NativeDirectory = (Resolve-Path -LiteralPath $NativeDirectory).Path
}
Push-Location -LiteralPath $PSScriptRoot
try {
    if ($NativeDirectory) {
        foreach ($file in @('pdfium.dll', 'onnxruntime.dll', 'DirectML.dll', 'onnxruntime_providers_shared.dll')) {
            if (!(Test-Path -LiteralPath (Join-Path $NativeDirectory $file) -PathType Leaf)) {
                throw "Missing native dependency $file"
            }
        }
        $env:PAPERLEAP_PDFIUM = Join-Path $NativeDirectory 'pdfium.dll'
        $env:PAPERLEAP_ONNX = Join-Path $NativeDirectory 'onnxruntime.dll'
    }
    $env:CGO_ENABLED = '0'
    & $goExe version
    if ($LASTEXITCODE) { throw 'Go SDK unavailable' }
    & $goExe mod verify
    if ($LASTEXITCODE) { throw 'Module verification failed' }
    & $goExe vet -mod=readonly ./...
    if ($LASTEXITCODE) { throw 'go vet failed' }
    $testOptions = @('-mod=readonly', '-count=1', '-shuffle=on', '-timeout=180s', '-v')
    if ($Race) {
        $env:CGO_ENABLED = '1'
        $testOptions += '-race'
    }
    & $goExe test @testOptions ./...
    if ($LASTEXITCODE) { throw 'Reader tests failed' }
} finally {
    $env:PAPERLEAP_PDFIUM = $previousPdfium
    $env:PAPERLEAP_ONNX = $previousOnnx
    $env:CGO_ENABLED = $previousCgo
    Pop-Location
}
