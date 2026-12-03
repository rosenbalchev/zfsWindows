[CmdletBinding()]
<#
.SYNOPSIS
Builds the pinned OpenZFS-on-Windows kernel driver and its tools, and
packages them test-signed for the isolated driver VM (plan step 12).

.DESCRIPTION
The kernel sources must be compiled with MSVC (driver.c refuses clang), so
this uses a separate build tree configured the way upstream CI does: Ninja
with MSVC as the default compiler; upstream's use_clang() still selects
clang-cl for the userland libraries.  The repository patches are applied
first.

The package (out\driver-package) is signed with a self-signed code-signing
certificate created in the current user's store (CN=zfsWindows Test
Signing); its public part is exported as zfswindows-test.cer for the VM to
trust.  Nothing is installed or loaded on this machine.
#>
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    # arm64 cross-compiles with the MSVC/WDK ARM64 tools and the vcpkg
    # arm64-windows-static OpenSSL in out\vcpkg-openssl (plan step 17).
    [ValidateSet("x64", "arm64")]
    [string]$Architecture = "x64",
    # Ninja jobs; build-release.ps1 -Parallel lowers it while several trees
    # compile at once.
    [int]$Jobs = 8,
    # Patches, test-signing certificate and configure (when needed) only:
    # the steps that write outside this tree, which build-release.ps1
    # -Parallel runs one tree at a time before the trees build side by side.
    [switch]$ConfigureOnly
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$openZfs = Join-Path $root "third_party\openzfs-windows"
$suffix = if ($Architecture -eq "x64") { "" } else { "-$Architecture" }
$build = Join-Path $root "out\openzfs-driver-$($Configuration.ToLowerInvariant())$suffix"
# Debug keeps the original folder (the VM tests' default); Release has its own.
$package = Join-Path $root ("out\driver-package" + $(if ($Configuration -eq "Release") { "-release" } else { "" }) + $suffix)
$cmakeArch = '-DOPENSSL_ROOT_DIR="C:/Program Files/OpenSSL-Win64"'
if ($Architecture -eq "arm64") {
    . (Join-Path $PSScriptRoot "arm64-openssl.ps1")
    $sslRoot = Get-Arm64OpenSslRoot -RepositoryRoot $root
    if (-not $sslRoot) { throw "ARM64 OpenSSL is missing or incomplete in out\vcpkg-openssl and ZFSWIN_CI_DATA (see docs/building.md)." }
    $ssl = $sslRoot -replace '\\', '/'
    $sslLib = if ($Configuration -eq "Debug") { "$ssl/debug/lib" } else { "$ssl/lib" }
    $cmakeArch = ('-DCMAKE_SYSTEM_NAME=Windows -DCMAKE_SYSTEM_PROCESSOR=ARM64 -DOPENSSL_ROOT_DIR="{0}" -DOPENSSL_INCLUDE_DIR="{0}/include" ' +
        '-DOPENSSL_CRYPTO_LIBRARY="{1}/libcrypto.lib" -DOPENSSL_SSL_LIBRARY="{1}/libssl.lib" -DCRYPTO_STATIC_TEST="{1}/libcrypto.lib"') -f $ssl, $sslLib
}
$targets = "OpenZFS", "OpenZVOL", "zfsinstaller", "zpool", "zfs", "zdb", "kstat"

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = & $vswhere -latest -products * -property installationPath
$devShell = Join-Path $vs "Common7\Tools\VsDevCmd.bat"
$cmake = Join-Path $vs "Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe"
$ninja = Join-Path $vs "Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja\ninja.exe"
$signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" |
    Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName

# Upstream's warnings off, its generated code unchanged (cmake\OpenZfsQuietUpstream.cmake).
$quiet = (Join-Path $root "cmake\OpenZfsQuietUpstream.cmake") -replace '\\', '/'

& (Join-Path $PSScriptRoot "apply-openzfs-patches.ps1")
# The test-signing certificate (created on first use) signs the package below.
$subject = "CN=zfsWindows Test Signing"
$cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
    Where-Object Subject -eq $subject | Select-Object -First 1
if (-not $cert) {
    $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject $subject `
        -CertStoreLocation Cert:\CurrentUser\My -KeyExportPolicy NonExportable `
        -NotAfter (Get-Date).AddYears(3)
}
New-Item -ItemType Directory -Force -Path (Join-Path $openZfs "out\build") | Out-Null

# The version resources of the driver, zvol and tools (patch 0048, issue
# #60): <prefix>.<build number>.0, as our own binaries.  Rewritten only
# when it changes, so an unchanged version recompiles nothing.
. (Join-Path $PSScriptRoot "file-versions.ps1")
$version = Get-ZfsWinBuildVersion
$v = [version]"$version.0"
$versionHeader = Join-Path $build "zfswin-version\zfswin_version.h"
$versionText = "#define ZFSWIN_VERSION_BINARY {0},{1},{2},{3}`r`n#define ZFSWIN_VERSION_STRING `"{4}`"`r`n" -f $v.Major, $v.Minor, $v.Build, $v.Revision, $v
if (-not (Test-Path $versionHeader) -or [IO.File]::ReadAllText($versionHeader) -ne $versionText) {
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $versionHeader) | Out-Null
    [IO.File]::WriteAllText($versionHeader, $versionText)
}

$configure = '"{0}" -S "{1}" -B "{2}" -G Ninja -Wno-dev -DCMAKE_MAKE_PROGRAM="{3}" -DCMAKE_BUILD_TYPE={4} {5} -DCMAKE_PROJECT_INCLUDE="{6}"' -f $cmake, $openZfs, $build, $ninja, $Configuration, $cmakeArch, $quiet
# zfs_gitrev.h (git describe of the submodule) is written at configure
# time too.
$configureKey = $configure + "`nopenzfs-windows " + (& git -C $openZfs rev-parse HEAD).Trim()
$configureStamp = Join-Path $build "zfswin-configure.txt"
$needsConfigure = -not (Test-Path (Join-Path $build "build.ninja")) -or -not (Test-Path $configureStamp) -or
    (Get-Content $configureStamp -Raw).Trim() -ne $configureKey
$commands = @(
    'set "PATH={0};C:\Program Files\LLVM\bin;%PATH%"' -f (Split-Path -Parent $vswhere)
    'call "{0}" -arch={1} -host_arch=x64' -f $devShell, $Architecture
    # A configure regenerates headers every kernel object includes, so it
    # runs only for a new tree or a changed command line; Ninja re-runs CMake
    # itself when a CMakeLists.txt changes.
    if ($needsConfigure) { $configure }
    if (-not $ConfigureOnly) { '"{0}" --build "{1}" --target {2} --parallel {3}' -f $cmake, $build, ($targets -join ' '), $Jobs }
) -join ' && '
if ($ConfigureOnly -and -not $needsConfigure) { return }
& cmd.exe /d /s /c $commands
if ($LASTEXITCODE -ne 0) { throw "Driver build failed with exit code $LASTEXITCODE." }
Set-Content -Encoding ascii $configureStamp $configureKey
if ($ConfigureOnly) { return }

# --- package --------------------------------------------------------------
if (Test-Path $package) { Remove-Item -Recurse -Force $package }
New-Item -ItemType Directory -Force -Path (Join-Path $package "symbols") | Out-Null
$driver = Join-Path $build "module\os\windows\driver"
$zvol = Join-Path $build "module\os\windows\zvol\driver"
$files = @(
    "$driver\OpenZFS.sys", "$driver\OpenZFS.inf", "$driver\OpenZFS.cat", "$driver\OpenZFS.man",
    # zfsinstaller installs the zvol driver alongside the filesystem driver.
    "$zvol\OpenZVOL.sys", "$zvol\OpenZVOL.inf", "$zvol\OpenZVOL.cat",
    "$build\cmd\os\windows\zfsinstaller\zfsinstaller.exe",
    "$build\cmd\os\windows\kstat\kstat.exe",
    "$build\cmd\zpool\zpool.exe", "$build\cmd\zfs\zfs.exe", "$build\cmd\zdb\zdb.exe")
foreach ($file in $files) {
    if (-not (Test-Path $file)) { throw "Build output missing: $file" }
    Copy-Item $file $package
}
Assert-ZfsWinFileVersion $package $version "Check patches/openzfs-windows/0048 and $versionHeader."
Get-ChildItem $driver, $zvol, "$build\cmd" -Recurse -Filter *.pdb |
    Where-Object { $_.BaseName -in @('OpenZFS', 'OpenZVOL', 'zfsinstaller', 'kstat', 'zpool', 'zfs', 'zdb') } |
    Copy-Item -Destination (Join-Path $package "symbols")

# --- test signing -----------------------------------------------------------
Export-Certificate -Cert $cert -FilePath (Join-Path $package "zfswindows-test.cer") | Out-Null
foreach ($file in "OpenZFS.sys", "OpenZFS.cat", "OpenZVOL.sys", "OpenZVOL.cat", "zfsinstaller.exe") {
    & $signtool sign /q /fd sha256 /sha1 $cert.Thumbprint (Join-Path $package $file)
    if ($LASTEXITCODE -ne 0) { throw "signtool failed for $file" }
}
Get-ChildItem $package -File | Select-Object Name, Length | Format-Table -AutoSize | Out-String | Write-Host
Write-Output $package
