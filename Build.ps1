[CmdletBinding()]
param([switch]$FrameworkDependent)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$finder = Join-Path (${env:ProgramFiles(x86)}) 'Microsoft Visual Studio\Installer\vswhere.exe'
$msbuild = & $finder -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -find 'MSBuild\Current\Bin\amd64\MSBuild.exe' |
    Select-Object -First 1
if (-not $msbuild) { throw 'Install Visual Studio with the MSVC x64 toolset and Windows SDK.' }

& $msbuild (Join-Path $root 'Native\VmicApo.vcxproj') /p:Configuration=Release /p:Platform=x64 /nologo /v:minimal
if ($LASTEXITCODE -ne 0) { throw 'Native APO build failed.' }

$release = Join-Path $root 'out\VMIC'
$selfContained = if ($FrameworkDependent) { 'false' } else { 'true' }
& dotnet publish (Join-Path $root 'Vmic\Vmic.csproj') -c Release -r win-x64 --self-contained $selfContained -o $release --nologo
if ($LASTEXITCODE -ne 0) { throw 'Desktop application build failed.' }

Copy-Item -LiteralPath (Join-Path $root 'out\native\VmicApo.dll') -Destination $release
Copy-Item -LiteralPath (Join-Path $root 'Deployment\Setup-Vmic.ps1') -Destination $release
Write-Output (Join-Path $release 'Vmic.exe')
