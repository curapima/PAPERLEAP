[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'Windows is required to protect the Android signing password with DPAPI.'
}

$artifacts = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'artifacts'))
$latest = Join-Path $artifacts 'latest'
$tooling = Join-Path $artifacts 'tooling'
$project = Join-Path $PSScriptRoot 'src\PAPERLEAP.Android\PAPERLEAP.Android.csproj'

function Find-AndroidToolRoot {
    param([string] $RequiredPath, [string[]] $Roots)
    foreach ($root in $Roots) {
        if ($root -and (Test-Path -LiteralPath (Join-Path $root $RequiredPath))) {
            return (Get-Item -LiteralPath $root).FullName
        }
    }
    throw "Missing $RequiredPath. Install the Android build tools or set ANDROID_HOME and JAVA_HOME."
}

function Assert-PlainDirectory {
    param([string] $Directory)
    if ((Test-Path -LiteralPath $Directory) -and ((Get-Item -LiteralPath $Directory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Refusing to write through a linked directory: $Directory"
    }
}

function Sign-AndroidPackage {
    param([string] $InputApk, [string] $OutputApk)

    # Keep the upgrade identity outside the repository and all build outputs.
    $profileRoot = Join-Path $env:LOCALAPPDATA 'PAPERLEAP'
    $signing = Join-Path $profileRoot 'Signing'
    $identity = Join-Path $signing 'Android'
    foreach ($directory in @($profileRoot, $signing, $identity)) { Assert-PlainDirectory $directory }
    $keystore = Join-Path $identity 'PAPERLEAP.p12'
    $passwordFile = Join-Path $identity 'password.dpapi'
    $create = -not (Test-Path -LiteralPath $identity)
    if ($create) {
        $random = [Security.Cryptography.RandomNumberGenerator]::Create()
        $bytes = [byte[]]::new(32)
        try {
            $random.GetBytes($bytes)
            $password = ConvertTo-SecureString -AsPlainText -Force -String ([Convert]::ToBase64String($bytes))
        } finally {
            [Array]::Clear($bytes, 0, $bytes.Length)
            $random.Dispose()
        }
    } else {
        if (-not (Test-Path -LiteralPath $keystore -PathType Leaf) -or -not (Test-Path -LiteralPath $passwordFile -PathType Leaf)) {
            throw "Incomplete signing identity. Restore the original key and password in $identity."
        }
        $password = ConvertTo-SecureString -String ([IO.File]::ReadAllText($passwordFile))
    }

    $previous = $env:PAPERLEAP_ANDROID_SIGNING_PASSWORD
    try {
        # Only the signing tools need this value. Never pass it as a command argument.
        $env:PAPERLEAP_ANDROID_SIGNING_PASSWORD = [Net.NetworkCredential]::new('', $password).Password
        if ($create) {
            # Install the pair together. Concurrent builds cannot replace an existing identity.
            $pending = Join-Path $signing ([IO.Path]::GetRandomFileName())
            New-Item -ItemType Directory -Path $pending -Force | Out-Null
            try {
                $newKey = Join-Path $pending 'PAPERLEAP.p12'
                $keyArguments = @(
                    '-genkeypair', '-noprompt', '-alias', 'paperleap', '-storetype', 'PKCS12',
                    '-keystore', $newKey, '-keyalg', 'RSA', '-keysize', '3072', '-validity', '10950',
                    '-dname', 'CN=PAPERLEAP Android', '-storepass:env', 'PAPERLEAP_ANDROID_SIGNING_PASSWORD',
                    '-keypass:env', 'PAPERLEAP_ANDROID_SIGNING_PASSWORD'
                )
                & $keytool @keyArguments
                if ($LASTEXITCODE -ne 0) { throw 'Android signing key generation failed.' }
                [IO.File]::WriteAllText((Join-Path $pending 'password.dpapi'), (ConvertFrom-SecureString -SecureString $password))
                [IO.Directory]::Move($pending, $identity)
                Write-Host "Created a local Android release signing identity in $identity."
            } finally {
                if (Test-Path -LiteralPath $pending) {
                    Assert-PlainDirectory $pending
                    foreach ($name in @('PAPERLEAP.p12', 'password.dpapi')) {
                        [IO.File]::Delete((Join-Path $pending $name))
                    }
                    [IO.Directory]::Delete($pending)
                }
            }
        }
        $signArguments = @(
            '-jar', $signer, 'sign', '--ks', $keystore, '--ks-key-alias', 'paperleap',
            '--ks-pass', 'env:PAPERLEAP_ANDROID_SIGNING_PASSWORD', '--key-pass', 'env:PAPERLEAP_ANDROID_SIGNING_PASSWORD',
            '--v4-signing-enabled', 'false', '--out', $OutputApk, $InputApk
        )
        & $java @signArguments
        if ($LASTEXITCODE -ne 0) { throw 'APK signing failed.' }
    } finally {
        $env:PAPERLEAP_ANDROID_SIGNING_PASSWORD = $previous
        $password.Dispose()
    }
}

$dotnet = Join-Path $tooling 'dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) {
    if ($env:DOTNET_ROOT -and (Test-Path -LiteralPath (Join-Path $env:DOTNET_ROOT 'dotnet.exe'))) {
        $dotnet = Join-Path $env:DOTNET_ROOT 'dotnet.exe'
    } else {
        $dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    }
}
$jdk = Find-AndroidToolRoot 'bin\keytool.exe' @((Join-Path $tooling 'jdk'), $env:JAVA_HOME)
$sdk = Find-AndroidToolRoot 'build-tools' @((Join-Path $tooling 'android-sdk'), $env:ANDROID_HOME, $env:ANDROID_SDK_ROOT)
$java = Join-Path $jdk 'bin\java.exe'
$keytool = Join-Path $jdk 'bin\keytool.exe'
$tools = Get-ChildItem -LiteralPath (Join-Path $sdk 'build-tools') -Directory |
    Where-Object { $_.Name -match '^\d+\.\d+\.\d+$' -and [version]$_.Name -ge [version]'35.0.0' } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $tools) { throw 'Install Android SDK Build-Tools 35 or newer for 16 KB alignment.' }
$zipalign = Join-Path $tools.FullName 'zipalign.exe'
$signer = Join-Path $tools.FullName 'lib\apksigner.jar'

Assert-PlainDirectory $artifacts
Assert-PlainDirectory $latest
New-Item -ItemType Directory -Path $latest -Force | Out-Null
$staging = Join-Path $artifacts ('.apk-' + [IO.Path]::GetRandomFileName())
New-Item -ItemType Directory -Path $staging | Out-Null
try {
    Write-Host 'Publishing PAPERLEAP for Android...'
    & $dotnet publish $project -c Release --output $staging "-p:AndroidSdkDirectory=$sdk" "-p:JavaSdkDirectory=$jdk"
    if ($LASTEXITCODE -ne 0) { throw 'Android publish failed.' }

    # The SDK also emits a -Signed.apk using its development key.
    $unsigned = @(Get-ChildItem -LiteralPath $staging -File -Filter '*.apk' | Where-Object Name -NotLike '*-Signed.apk')
    if ($unsigned.Count -ne 1) { throw 'Expected one unsigned universal APK.' }
    $aligned = Join-Path $staging 'aligned.apk'
    $signed = Join-Path $staging 'PAPERLEAP.apk'
    & $zipalign -P 16 4 $unsigned[0].FullName $aligned
    if ($LASTEXITCODE -ne 0) { throw 'APK alignment failed.' }
    Sign-AndroidPackage $aligned $signed
    & $java -jar $signer verify --verbose --print-certs $signed
    if ($LASTEXITCODE -ne 0) { throw 'APK signature verification failed.' }
    & $zipalign -c -P 16 4 $signed
    if ($LASTEXITCODE -ne 0) { throw 'Signed APK alignment verification failed.' }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($signed)
    try {
        foreach ($abi in @('arm64-v8a', 'x86_64')) {
            if (-not ($archive.Entries.FullName -clike "lib/$abi/*.so")) { throw "APK is missing $abi libraries." }
            if (-not $archive.GetEntry("lib/$abi/libonnxruntime.so")) { throw "APK is missing ONNX Runtime for $abi." }
        }
        foreach ($asset in @('models/comic-hd.onnx', 'models/spanv2-denoise.onnx', 'licenses/LibTiff.NET.txt',
                'licenses/ONNXRuntime.txt', 'licenses/ONNXRuntime-Notices.txt', 'licenses/NTIRE2026_ESR.txt')) {
            $entry = $archive.GetEntry("assets/$asset")
            if (-not $entry -or $entry.Length -eq 0) { throw "APK is missing $asset." }
        }
    } finally { $archive.Dispose() }

    $apk = Join-Path $latest 'PAPERLEAP.apk'
    if (Test-Path -LiteralPath $apk) {
        [IO.File]::Replace($signed, $apk, [NullString]::Value)
    } else {
        [IO.File]::Move($signed, $apk)
    }
    Write-Host $apk -ForegroundColor Green
} finally {
    Assert-PlainDirectory $staging
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($staging)) -ne $artifacts) {
        throw "Refusing to clean a directory outside artifacts: $staging"
    }
    Remove-Item -LiteralPath $staging -Recurse -Force
}
