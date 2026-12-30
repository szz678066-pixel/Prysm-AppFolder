# Smoke test for the shell drop handler interfaces.
# Read-only against the registry: never writes keys and never calls IDropTarget.Drop.
$ErrorActionPreference = 'Stop'
$here = Split-Path $PSScriptRoot -Parent
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path (Join-Path $fw 'csc.exe'))) { $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
$csc = Join-Path $fw 'csc.exe'

$work = Join-Path $env:TEMP ('PrysmComTest-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work -Force | Out-Null
try {
    $dropDll = Join-Path $here 'PrysmDrop.dll'
    if (-not (Test-Path -LiteralPath $dropDll)) {
        $dropDll = Join-Path $work 'PrysmDrop.dll'
        & $csc /nologo /target:library /optimize+ /codepage:65001 "/out:$dropDll" (Join-Path $here 'PrysmDrop.cs')
        if ($LASTEXITCODE -ne 0) { throw 'PrysmDrop.dll compile failed' }
    }

    $srcCs = Join-Path $PSScriptRoot 'PrysmComProbe.cs'
    $exe = Join-Path $work 'PrysmComProbe.exe'
    & $csc /nologo /target:exe /optimize+ "/out:$exe" $srcCs
    if ($LASTEXITCODE -ne 0) { throw 'Probe compile failed' }

    # The probe activates via CLSID through HKCU COM registration, then verifies the loaded DLL hash.
    $instDll = Join-Path $env:LOCALAPPDATA 'Programs\Prysm Folder\PrysmDrop.dll'
    if (-not (Test-Path -LiteralPath $instDll)) { $instDll = $dropDll }

    $basket = Join-Path $work 'Probe Basket.appfolder'
    Set-Content -LiteralPath $basket -Value 'probe basket placeholder' -Encoding UTF8
    $hdropFile = Join-Path $work 'sample.txt'
    Set-Content -LiteralPath $hdropFile -Value 'sample' -Encoding UTF8
    & $exe $basket $hdropFile $instDll $instDll
    if ($LASTEXITCODE -ne 0) { throw "COM interface probe failed with exit $LASTEXITCODE" }
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
