# Runs the complete native probe command surface and checks every emitted assertion.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path (Join-Path $fw 'csc.exe'))) { $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
$csc = Join-Path $fw 'csc.exe'
$md = Join-Path $env:WINDIR 'System32\WinMetadata'
$work = Join-Path $env:TEMP ('PrysmAllTests-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work -Force | Out-Null
$reports = New-Object System.Collections.Generic.List[string]
$failed = New-Object System.Collections.Generic.List[string]
try {
    $exe = Join-Path $work 'PrysmFolder.Tests.exe'
    & $csc /nologo /target:exe /optimize+ /define:MOVETEST /nowarn:1690,162,649 /codepage:65001 "/out:$exe" /r:"$md\Windows.Foundation.winmd" /r:"$md\Windows.UI.winmd" /r:System.Runtime.dll /r:System.Runtime.WindowsRuntime.dll /r:System.Numerics.dll /r:System.Numerics.Vectors.dll /r:System.Runtime.InteropServices.WindowsRuntime.dll /r:System.Management.dll (Join-Path $root 'PrysmFolder.cs')
    if ($LASTEXITCODE -ne 0) { throw 'MOVETEST compile failed' }

    & $csc /nologo /target:library /optimize+ /codepage:65001 "/out:$work\PrysmDrop.dll" (Join-Path $root 'PrysmDrop.cs')
    if ($LASTEXITCODE -ne 0) { throw 'PrysmDrop test compile failed' }

    function Invoke-Probe([string]$Name, [string[]]$Arguments, [switch]$AllowFalse) {
        $out = Join-Path $work ($Name + '.txt')
        & $exe @Arguments $out
        $code = $LASTEXITCODE
        if (-not (Test-Path -LiteralPath $out)) { $script:failed.Add("$Name missing report (exit $code)"); return }
        $text = Get-Content -LiteralPath $out -Raw -Encoding UTF8
        $reports.Add("===== $Name (exit $code) =====`n$text") | Out-Null
        if ($code -ne 0) { $script:failed.Add("$Name exit $code") }
        if (-not $AllowFalse -and $Name -notin @('g151','transparency','acrylicfallback','replaceintact','explorerbackoff','config','savecommitted') -and $text -match '(?im)(?:^|[;=\s])[^\r\n;=]*=False(?:\s|$|[;])') { $script:failed.Add("$Name contains =False") }
        if ($Name -eq 'g151' -and ($text -match '(?im)^(?!shared_is_user_item=)[^\r\n;=]*=False')) { $script:failed.Add('g151 contains unexpected =False') }
        if ($Name -eq 'config' -and ($text -notmatch '(?m)^unchanged=True\r?$' -or $text -notmatch '(?m)^saveFailed=False\r?$')) { $script:failed.Add('config changed unexpectedly') }
        if ($Name -eq 'savecommitted' -and ($text -notmatch '(?m)^outcome=Committed\r?$' -or $text -notmatch '(?m)^readable=True\r?$')) { $script:failed.Add('savecommitted did not commit') }
        if ($Name -eq 'replaceintact' -and ($text -notmatch '(?m)^target_exists=True\r?$' -or $text -notmatch '(?m)^config_readable=True\r?$' -or $text -match '(?m)_residue=[1-9]')) { $script:failed.Add('replaceintact left invalid state') }
        if ($Name -eq 'explorerbackoff' -and ($text -notmatch '(?m)immediate_recovery=True' -or $text -notmatch '(?m)no_global_block=True')) { $script:failed.Add('explorer did not recover immediately') }
    }

    $basket = Join-Path $work 'Empty.appfolder'
    [IO.File]::WriteAllText($basket, "`r`n#APPFOLDER-CONFIG`r`ntitle=Tests`r`n", [Text.UTF8Encoding]::new($false))
    foreach ($g in 151..158) { Invoke-Probe "g$g" @("--g${g}probe") }
    Invoke-Probe 'iconcache' @('--iconcacheprobe')
    Invoke-Probe 'transparency' @('--transparencyprobe', $basket)
    Invoke-Probe 'rebuild' @('--rebuildprobe', $basket)
    Invoke-Probe 'iconretry' @('--iconretryprobe', $basket)
    Invoke-Probe 'iconqueue' @('--iconqueueprobe', $basket)
    Invoke-Probe 'virtual' @('--virtualprobe', $basket)
    Invoke-Probe 'iconasync' @('--iconasyncprobe', $basket)
    Invoke-Probe 'trackstale' @('--trackstaleprobe', $basket)
    Invoke-Probe 'trackdelete' @('--trackdeleteprobe', $basket)
    Invoke-Probe 'trackasync' @('--trackasyncprobe', $basket)
    Invoke-Probe 'saveretry' @('--saveretryprobe', $basket)
    Invoke-Probe 'unreadableskip' @('--unreadableskipprobe', $basket)
    Invoke-Probe 'replaceintact' @('--replaceintactprobe', $basket)
    Invoke-Probe 'timerclock' @('--timerclockprobe')
    Invoke-Probe 'timercontext' @('--timercontextprobe')
    Invoke-Probe 'explorerbackoff' @('--explorerrecoveryprobe')
    Invoke-Probe 'explorersnapshot' @('--explorersnapshotprobe')
    Invoke-Probe 'explorerreuse' @('--explorerreuseprobe')
    Invoke-Probe 'explorerqueue' @('--explorerqueueprobe')
    $nameUser = Join-Path $work 'name-user'; $nameCommon = Join-Path $work 'name-common'
    Invoke-Probe 'desktopname' @('--desktopnameprobe', $nameUser, $nameCommon)
    Invoke-Probe 'absorbretry' @('--absorbretryprobe')
    Invoke-Probe 'dpirect' @('--dpirectprobe')
    Invoke-Probe 'dpiindependent' @('--dpiindependentprobe', $basket)
    Invoke-Probe 'layout' @('--layoutprobe', $basket)
    Invoke-Probe 'menufont' @('--menufontprobe', $basket)
    Invoke-Probe 'openat' @('--openatprobe', $basket)
    Invoke-Probe 'renderbudget' @('--renderbudgetprobe')
    Invoke-Probe 'themesync' @('--themesyncprobe', $basket)
    Invoke-Probe 'firstframe' @('--firstframeprobe', $basket)
    Invoke-Probe 'mutex' @('--mutexprobe')
    Invoke-Probe 'config' @('--configprobe', $basket)
    Invoke-Probe 'savecorrupt' @('--savecorruptprobe', $basket)
    Invoke-Probe 'writefail' @('--writefailprobe', $basket)
    Invoke-Probe 'replacefail' @('--replacefailprobe', $basket)
    Invoke-Probe 'savecommitted' @('--savecommittedprobe', $basket)
    Invoke-Probe 'savefailed' @('--savefailedprobe', $basket)
    Invoke-Probe 'closewatchdog' @('--closewatchdogprobe', $basket)
    Invoke-Probe 'appletrepair' @('--appletrepairprobe', $basket)
    Invoke-Probe 'fxfail' @('--fxfailprobe')
    Invoke-Probe 'explorertimeout' @('--explorertimeoutprobe')
    Invoke-Probe 'acrylicfallback' @('--acrylicfallbackprobe')
    $effectSource = Join-Path $work 'effect-source.txt'
    [IO.File]::WriteAllText($effectSource, 'fixture')
    Invoke-Probe 'effectcommit' @('--effectcommitprobe', $basket, $effectSource)

    $reportFile = Join-Path $work 'AllTests.txt'
    $reports | Set-Content -LiteralPath $reportFile -Encoding UTF8
    "report=$reportFile"
    "probes=$($reports.Count)"
    if ($failed.Count) { $failed | ForEach-Object { "FAILED=$_" }; exit 1 }
    'all_native_probes_passed=True'
} finally {
    # Keep only a failing report tree for diagnosis; successful fixtures are removed.
    if ($failed.Count -eq 0) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}
