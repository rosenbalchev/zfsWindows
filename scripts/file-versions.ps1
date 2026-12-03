# Dot-sourced by the build scripts (issue #60).  Windows Installer replaces
# an installed versioned file only when the package's copy has a higher
# FileVersion, so every binary we ship must carry the build's version:
# upstream's resource.rc files all said 1.0.0.1, and upgrades kept the first
# install's driver and tools.

# The version the binaries are built with: ZFSWIN_VERSION (set by
# build-release.ps1) or build\ZfsWinVersion.props + build\BUILD_NUMBER.
function Get-ZfsWinBuildVersion {
    if ($env:ZFSWIN_VERSION) { return $env:ZFSWIN_VERSION }
    & (Join-Path $PSScriptRoot "Get-ZfsWinVersion.ps1")
}

# Throws unless every .exe, .dll and .sys under $Path (or each file given)
# has the binary FileVersion <Version>.0, the one Windows Installer
# compares, and a FileVersion string of <Version>.0 or <Version>.
function Assert-ZfsWinFileVersion([string[]]$Path, [string]$Version, [string]$Hint = "") {
    $expected = [version]"$Version.0"
    $files = foreach ($p in $Path) {
        if (Test-Path $p -PathType Container) { Get-ChildItem $p -Recurse -File -Include *.exe, *.dll, *.sys }
        else { Get-Item $p }
    }
    $wrong = foreach ($f in $files) {
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($f.FullName)
        $binary = [version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart)
        $text = "$($info.FileVersion)".Trim()
        if ($binary -ne $expected -or $text -notin "$expected", $Version) {
            "{0} ({1}{2})" -f $f.Name, $binary, $(if ($text -and $text -ne "$binary") { ", string '$text'" } else { "" })
        }
    }
    if ($wrong) {
        throw ("These binaries do not carry FileVersion {0}, so an upgrade would keep the installed copies: {1}.{2}" -f
            $expected, ($wrong -join ', '), $(if ($Hint) { " $Hint" } else { "" }))
    }
}
