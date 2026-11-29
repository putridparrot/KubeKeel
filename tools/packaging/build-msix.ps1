<#
.SYNOPSIS
    Builds KubeKeel's Microsoft Store package (.msix) from a win-x64 publish.

.DESCRIPTION
    Publishes src/KubeKeel.Desktop (win-x64, self-contained) unless -PublishDir gives one, lays it out with
    msix/AppxManifest.xml (version filled in) and msix/Assets, and packs it with makeappx from the Windows SDK.
    The package isn't signed: the Store signs it. To try it on this machine first, use -Register (developer mode):
    it installs the layout folder as the app, with no package or certificate.

.EXAMPLE
    ./tools/packaging/build-msix.ps1 -Version 1.2.0
    ./tools/packaging/build-msix.ps1 -Version 1.2.0 -Register     # also install it here (developer mode)
#>
param(
    [Parameter(Mandatory)] [string] $Version,
    [string] $PublishDir,
    [string] $OutDir = "dist",
    [switch] $Register
)

$ErrorActionPreference = "Stop"
$root = Resolve-Path "$PSScriptRoot/../.."

# the Store wants a.b.c.0 (numbers only; the fourth part is the Store's): 1.2.3-beta.1 → 1.2.3.0
if ($Version -notmatch '^v?(\d+)\.(\d+)\.(\d+)') { throw "Version '$Version' isn't major.minor.patch" }
$msixVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3]).0"

if (-not $PublishDir) {
    $PublishDir = Join-Path $root "publish/msix-win-x64"
    dotnet publish (Join-Path $root "src/KubeKeel.Desktop") -c Release -r win-x64 --self-contained -p:Version=$Version -o $PublishDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
}

# the package's contents: the app, the manifest, the logos
$layout = Join-Path $root "publish/msix-layout"
Remove-Item -Recurse -Force $layout -ErrorAction SilentlyContinue
Copy-Item -Recurse $PublishDir $layout
Copy-Item -Recurse (Join-Path $PSScriptRoot "msix/Assets") (Join-Path $layout "Assets")
$manifest = (Get-Content -Raw (Join-Path $PSScriptRoot "msix/AppxManifest.xml")).Replace('$VERSION$', $msixVersion)
Set-Content -Encoding utf8 (Join-Path $layout "AppxManifest.xml") $manifest

# makeappx and makepri: the newest Windows SDK's x64 build
$makeappx = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\makeappx.exe" -ErrorAction SilentlyContinue |
    Sort-Object { [version]($_.Directory.Parent.Name) } | Select-Object -Last 1
if (-not $makeappx) { throw "makeappx.exe not found: install the Windows SDK (it's on GitHub's windows runners)." }
$makepri = Join-Path $makeappx.DirectoryName "makepri.exe"

# resources.pri indexes the logo variants (targetsize-NN, altform-unplated). Without it Windows only sees the plain
# Square44x44Logo.png and draws it on a plate in the accent colour on the taskbar and Start menu.
$priConfig = Join-Path $root "publish/priconfig.xml"
& $makepri createconfig /cf $priConfig /dq en-gb /pv 10.0.0 /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw "makepri createconfig failed" }
& $makepri new /pr $layout /cf $priConfig /mn (Join-Path $layout "AppxManifest.xml") /of (Join-Path $layout "resources.pri") /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw "makepri new failed" }

if ($Register) {
    # developer mode: install straight from the folder (Settings → System → For developers → Developer Mode)
    Get-AppxPackage -Name "mtbsoftware.KubeKeel" | Remove-AppxPackage -ErrorAction SilentlyContinue
    Add-AppxPackage -Register (Join-Path $layout "AppxManifest.xml")
    Write-Host "Installed from ${layout}: start KubeKeel from the Start menu."
}

New-Item -ItemType Directory -Force $OutDir | Out-Null
$package = Join-Path (Resolve-Path $OutDir) "KubeKeel-$Version-win-x64.msix"
& $makeappx.FullName pack /d $layout /p $package /o /h SHA256 | Out-Null
if ($LASTEXITCODE -ne 0) { throw "makeappx failed" }
Write-Host "Built $package (version $msixVersion): upload it in Partner Center → the submission's Packages."
