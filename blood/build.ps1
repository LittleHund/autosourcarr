# Builds the Blood core library for Windows into blood\out\ (see blood\README.md).
# Needs Blood 0.0.26 on PATH, Clang 16+, lld-link and the MSVC build tools with a Windows SDK.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$want = '0.0.26'
$have = ((& blood --version) -split ' ')[1]
if ($have -ne $want) { throw "Blood $want is needed (blood\workspace.blood pins it); found $have." }
New-Item -ItemType Directory -Force out | Out-Null
if (-not $env:BLOOD_CPU) { $env:BLOOD_CPU = 'generic' }
& blood check; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& blood test; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& blood lint; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& blood build autosourcarr_core --emit cdylib --emit-header out\autosourcarr_core.h -o out\autosourcarr_core.dll
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Get-Item out\autosourcarr_core.dll | Select-Object Name, Length
