param([string]$AppExe = '', [switch]$KeepWork)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path (Join-Path $fw 'csc.exe'))) { $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
$csc = Join-Path $fw 'csc.exe'; $md = Join-Path $env:WINDIR 'System32\WinMetadata'
$work = Join-Path $env:TEMP ('PrysmUpdatedApp-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work -Force | Out-Null
$failures = New-Object System.Collections.Generic.List[string]; $evidence = New-Object System.Collections.Generic.List[string]
function Check([bool]$Condition, [string]$Name, [string]$Detail = '') {
    $script:evidence.Add("$Name=$Condition" + $(if ($Detail) { " ($Detail)" } else { '' })) | Out-Null
    if (-not $Condition) { $script:failures.Add($Name) }
}
function Quote-Arg([string]$Value) { '"' + $Value.Replace('"', '\"') + '"' }
function New-Basket([string]$Path, [string[]]$Items = @()) {
    $cfg = "title=Fixture`r`n" + (($Items | ForEach-Object { "item=$_" }) -join "`r`n") + "`r`n"
    [IO.File]::WriteAllText($Path, "`r`n#APPFOLDER-CONFIG`r`n" + $cfg, [Text.UTF8Encoding]::new($false))
}
$script:appNumber = 0
function New-App([int]$Major, [string]$Product, [string]$Company, [string]$Dir, [string]$ExeName) {
    New-Item -ItemType Directory -Path $Dir -Force | Out-Null
    $script:appNumber++
    $src = Join-Path $work ('fixture-app-' + $script:appNumber + '.cs')
    $version = ([string]$Major) + '.' + ([string]0) + '.' + ([string]0)
    $text = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'UpdatedAppFixture.cs'))
    $attrs = '[assembly:System.Reflection.AssemblyProduct("' + $Product + '")]' + "`r`n" +
        '[assembly:System.Reflection.AssemblyCompany("' + $Company + '")]' + "`r`n" +
        '[assembly:System.Reflection.AssemblyFileVersion("' + $version + '")]' + "`r`n"
    $text = $text.Replace('static class UpdatedAppFixture', $attrs + 'static class UpdatedAppFixture')
    [IO.File]::WriteAllText($src, $text, [Text.UTF8Encoding]::new($false))
    $exe = Join-Path $Dir $ExeName
    & $csc /nologo /target:exe /optimize+ "/out:$exe" $src
    if ($LASTEXITCODE -ne 0) { throw "fixture app compile failed: $exe" }
    return $exe
}
function Invoke-Native([string]$Name, [string[]]$Arguments) {
    $out = Join-Path $work ($Name + '.report.txt')
    $call = @($Arguments[0], $Arguments[1], $Arguments[2], $Arguments[3], $out)
    if ($Arguments.Length -gt 4) { $call += $Arguments[4..($Arguments.Length - 1)] }
    & $AppExe @call
    $code = $LASTEXITCODE
    if (-not (Test-Path -LiteralPath $out)) { throw "$Name produced no report (exit $code)" }
    $text = Get-Content -LiteralPath $out -Raw -Encoding UTF8
    $script:evidence.Add("===== $Name exit=$code =====`n$text") | Out-Null
    Check ($code -eq 0) ($Name + '_exit_zero') ([string]$code)
    return $out
}
function Report-Value([string]$Path, [string]$Name) {
    $match = Select-String -LiteralPath $Path -Pattern ('(?m)^' + [regex]::Escape($Name) + '=(.*)$')
    if ($null -eq $match) { return $null }
    return $match.Matches[0].Groups[1].Value.TrimEnd("`r")
}
function New-Case([string]$Name) {
    $dir = Join-Path $work $Name; $desktop = Join-Path $dir 'desktop'; $storage = Join-Path $dir 'storage'
    New-Item -ItemType Directory -Path $desktop -Force | Out-Null
    return [pscustomobject]@{ Root=$dir; Desktop=$desktop; Storage=$storage; Basket=(Join-Path $desktop ($Name + '.appfolder')) }
}
try {
    if (-not $AppExe) {
        $AppExe = Join-Path $work 'PrysmFolder.Tests.exe'
        & $csc /nologo /target:exe /optimize+ /define:MOVETEST /nowarn:1690,162,649 /codepage:65001 "/out:$AppExe" /r:"$md\Windows.Foundation.winmd" /r:"$md\Windows.UI.winmd" /r:System.Runtime.dll /r:System.Runtime.WindowsRuntime.dll /r:System.Numerics.dll /r:System.Numerics.Vectors.dll /r:System.Runtime.InteropServices.WindowsRuntime.dll /r:System.Management.dll (Join-Path $root 'PrysmFolder.cs')
        if ($LASTEXITCODE -ne 0) { throw 'MOVETEST compile failed' }
    }
    if (-not (Test-Path -LiteralPath $AppExe)) { throw "test executable missing: $AppExe" }
    $shortcutDll = Join-Path $work 'ShortcutFixture.dll'
    & $csc /nologo /target:library /optimize+ "/out:$shortcutDll" (Join-Path $PSScriptRoot 'ShortcutFixture.cs')
    if ($LASTEXITCODE -ne 0) { throw 'shortcut fixture compile failed' }
    $shortcutFixtureType = [Reflection.Assembly]::LoadFrom($shortcutDll).GetType('ShortcutFixture', $true)
    $vdir1 = 'v' + ([string]1); $vdir2 = 'v' + ([string]2)

    # Updater changes both the versioned target path and shortcut name.
    $update = New-Case 'update'
    $v1 = New-App 1 'PrysmFixtureApp' 'PrysmFixtureCo' (Join-Path $update.Root ('app\' + $vdir1)) 'App.exe'
    $v2 = New-App 2 'PrysmFixtureApp' 'PrysmFixtureCo' (Join-Path $update.Root ('app\' + $vdir2)) 'App.exe'
    $commonMarker = Join-Path $update.Root 'launched.marker'; $commonArgs = Quote-Arg $commonMarker
    $oldLink = Join-Path $update.Desktop 'Fixture Before.lnk'; $newLink = Join-Path $update.Desktop 'Fixture After.lnk'
    $shortcutFixtureType::Create($oldLink, $v1, $commonArgs, ''); $shortcutFixtureType::Create($newLink, $v2, $commonArgs, '')
    New-Basket $update.Basket
    $updateReport = Invoke-Native 'update-drop' @('--updatededupprobe', $update.Desktop, $update.Storage, $update.Basket, $out, $oldLink, $newLink)
    Check ((Report-Value $updateReport 'saved_count') -eq '1') 'update_single_entry' (Report-Value $updateReport 'saved_count')
    $survivorTarget = Report-Value $updateReport 'survivor_target'
    Check ([string]::Equals($survivorTarget, $v2, [StringComparison]::OrdinalIgnoreCase)) 'update_survivor_is_v2' $survivorTarget
    Check ((Report-Value $updateReport 'launch_completed') -eq 'True') 'update_launch_completed'
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while (-not (Test-Path -LiteralPath $commonMarker) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 50 }
    Check (Test-Path -LiteralPath $commonMarker) 'update_v2_marker_written'
    Check ((Report-Value $updateReport 'saved_failed') -eq 'False') 'update_save_succeeded'
    $loadReport = Invoke-Native 'update-load' @('--deduploadprobe', $update.Desktop, $update.Storage, $update.Basket)
    Check ((Report-Value $loadReport 'count') -eq '1') 'update_load_single_entry'
    $mergeReport = Invoke-Native 'update-merge' @('--dedupmergeprobe', $update.Desktop, $update.Storage, $update.Basket)
    Check ((Report-Value $mergeReport 'count') -eq '1') 'update_merge_single_entry'
    Check ((Report-Value $mergeReport 'save_failed') -eq 'False') 'update_merge_save_succeeded'

    # OBS-shaped update: same executable basename, versioned install directory, renamed shortcut.
    $obs = New-Case 'obs-shaped'
    $obsV1 = New-App 1 'OBS Studio Fixture' 'OBS Fixture' (Join-Path $obs.Root ('apps\obs-' + $vdir1 + '\bin\64bit')) 'obs64.exe'
    $obsV2 = New-App 2 'OBS Studio Fixture' 'OBS Fixture' (Join-Path $obs.Root ('apps\obs-' + $vdir2 + '\bin\64bit')) 'obs64.exe'
    $obsOld = Join-Path $obs.Desktop 'OBS Studio.lnk'; $obsNew = Join-Path $obs.Desktop 'OBS Studio Updated.lnk'
    $obsMarker = Join-Path $obs.Root 'obs-v2.marker'; $obsArgs = Quote-Arg $obsMarker
    $shortcutFixtureType::Create($obsOld, $obsV1, $obsArgs, ''); $shortcutFixtureType::Create($obsNew, $obsV2, $obsArgs, '')
    New-Basket $obs.Basket
    $obsReport = Invoke-Native 'obs-drop' @('--updatededupprobe', $obs.Desktop, $obs.Storage, $obs.Basket, $obsOld, $obsNew)
    Check ((Report-Value $obsReport 'saved_count') -eq '1') 'obs_shaped_single_entry'
    Check ([string]::Equals((Report-Value $obsReport 'survivor_target'), $obsV2, [StringComparison]::OrdinalIgnoreCase)) 'obs_shaped_v2_target'
    Check ((Report-Value $obsReport 'launch_completed') -eq 'True') 'obs_shaped_launch_completed'
    $obsDeadline = [DateTime]::UtcNow.AddSeconds(5)
    while (-not (Test-Path -LiteralPath $obsMarker) -and [DateTime]::UtcNow -lt $obsDeadline) { Start-Sleep -Milliseconds 50 }
    Check (Test-Path -LiteralPath $obsMarker) 'obs_shaped_v2_marker'

    # Independently seed a legacy config containing both versions to exercise initial load.
    $seeded = New-Case 'seeded-load'
    $seedStorage = $seeded.Storage
    New-Item -ItemType Directory -Path $seedStorage -Force | Out-Null
    $seed1 = Join-Path $seedStorage 'Old Name.lnk'; $seed2 = Join-Path $seedStorage 'New Name.lnk'
    $shortcutFixtureType::Create($seed1, $v1, $commonArgs, '')
    $shortcutFixtureType::Create($seed2, $v2, $commonArgs, '')
    New-Basket $seeded.Basket @("$seed1|Custom Label", "$seed2|Updated Label")
    $seededLoad = Invoke-Native 'seeded-load-report' @('--deduploadprobe', $seeded.Desktop, $seeded.Storage, $seeded.Basket)
    Check ((Report-Value $seededLoad 'count') -eq '1') 'seeded_load_single_entry'
    Check ((Report-Value $seededLoad 'paths') -eq $seed2) 'seeded_load_prefers_new_entry'
    Check ((Get-Content -LiteralPath $seededLoad -Raw) -match '\|Custom Label') 'seeded_load_preserves_custom_label'
    $seededMerge = Invoke-Native 'seeded-merge-report' @('--dedupmergeprobe', $seeded.Desktop, $seeded.Storage, $seeded.Basket)
    Check ((Report-Value $seededMerge 'count') -eq '1') 'seeded_merge_does_not_resurrect'
    Check ((Report-Value $seededMerge 'save_failed') -eq 'False') 'seeded_merge_save_succeeded'

    $external = New-Case 'external-merge'
    $external1 = Join-Path $external.Desktop 'External Old.lnk'; $external2 = Join-Path $external.Desktop 'External New.lnk'
    $shortcutFixtureType::Create($external1, $v1, '', ''); $shortcutFixtureType::Create($external2, $v2, '', '')
    New-Basket $external.Basket
    [void](Invoke-Native 'external-initial' @('--updatededupprobe', $external.Desktop, $external.Storage, $external.Basket, $external1))
    $externalStoredNew = Join-Path $external.Storage 'External New.lnk'
    Copy-Item -LiteralPath $external2 -Destination $externalStoredNew
    $externalReport = Invoke-Native 'external-merge-report' @('--dedupmergeprobe', $external.Desktop, $external.Storage, $external.Basket, $externalStoredNew)
    Check ((Report-Value $externalReport 'count') -eq '1') 'external_merge_single_entry'
    Check ((Report-Value $externalReport 'paths') -eq $externalStoredNew) 'external_merge_prefers_new_entry'
    Check ((Report-Value $externalReport 'save_failed') -eq 'False') 'external_merge_save_succeeded'

    # The absorber's physical replace/delete behavior is exercised only inside this isolated fixture.
    $absorb = New-Case 'absorb-fixture'
    $absorbStored = Join-Path $absorb.Storage 'Before.lnk'
    $absorbDesktop = Join-Path $absorb.Desktop 'After.lnk'
    $absorbCommon = Join-Path $absorb.Root 'public'
    $absorbBackup = Join-Path $absorb.Root 'backup'
    New-Item -ItemType Directory -Path $absorb.Storage,$absorbCommon -Force | Out-Null
    $shortcutFixtureType::Create($absorbStored, $v1, '', ''); $shortcutFixtureType::Create($absorbDesktop, $v2, '', '')
    New-Basket (Join-Path $absorbCommon 'absorb.appfolder') @("$absorbStored|Before")
    $absorbOut = Join-Path $work 'absorb-report.txt'
    & $AppExe --absorbfixtureprobe $absorb.Desktop $absorb.Storage $absorbOut $absorbBackup $absorbCommon
    $evidence.Add("===== absorb-report =====`n" + (Get-Content -LiteralPath $absorbOut -Raw)) | Out-Null
    $absorbReport = $absorbOut
    Check ((Report-Value $absorbReport 'desktop_link') -eq $null) 'absorb_fixture_desktop_folded'
    Check ((Report-Value $absorbReport 'stored_link') -eq $absorbStored) 'absorb_fixture_storage_kept'
    Check ((Report-Value $absorbReport 'backup_count') -eq '1') 'absorb_fixture_backup_kept'

    # Real Explorer model: personal+shared Desktop are two physical directories but one view.
    $dual = New-Case 'dual-desktop'
    $public = Join-Path $dual.Root 'public'; $backup = Join-Path $dual.Root 'backup'
    New-Item -ItemType Directory -Path $public,$dual.Storage -Force | Out-Null
    $obsPersonal = Join-Path $dual.Desktop 'OBS Studio.lnk'; $obsPublic = Join-Path $public 'OBS Studio.lnk'
    $shortcutFixtureType::Create($obsPersonal, $obsV1, '', ''); $shortcutFixtureType::Create($obsPublic, $obsV1, '', '')
    $weStored = Join-Path $dual.Storage 'Weixin.lnk'; $wePublic = Join-Path $public 'Weixin.lnk'
    $hrStored = Join-Path $dual.Storage 'HipsMain.lnk'; $hrPublic = Join-Path $public 'HipsMain.lnk'
    $shortcutFixtureType::Create($weStored, $obsV1, '', ''); $shortcutFixtureType::Create($wePublic, $obsV1, '', '')
    $shortcutFixtureType::Create($hrStored, $obsV2, '', ''); $shortcutFixtureType::Create($hrPublic, $obsV2, '', '')
    New-Basket (Join-Path $public 'Apps.appfolder') @("$weStored|Weixin", "$hrStored|Huorong")
    $dualOut = Join-Path $work 'dual-report.txt'
    & $AppExe --absorbfixtureprobe $dual.Desktop $dual.Storage $dualOut $backup $public
    $dualText = Get-Content -LiteralPath $dualOut -Raw
    Check (([regex]::Matches($dualText, 'desktop_link=.*OBS Studio\.lnk').Count) -eq 1) 'dual_obs_exactly_one'
    Check ($dualText -notmatch 'desktop_link=.*Weixin\.lnk') 'dual_weixin_desktop_zero'
    Check ($dualText -notmatch 'desktop_link=.*HipsMain\.lnk') 'dual_huorong_desktop_zero'
    Check (([regex]::Matches($dualText, 'stored_link=').Count) -eq 2) 'dual_stored_twins_preserved'
    Check ((Report-Value $dualOut 'backup_count') -eq '3') 'dual_three_verified_backups'
    $weStoredHashBefore = (Get-FileHash -LiteralPath $weStored -Algorithm SHA256).Hash
    # A second run with a newly written public twin exercises repeat updater convergence.
    $shortcutFixtureType::Create($wePublic, $obsV1, '', '')
    & $AppExe --absorbfixtureprobe $dual.Desktop $dual.Storage $dualOut $backup $public
    Check (-not (Test-Path -LiteralPath $wePublic)) 'dual_next_public_update_converged'
    Check ((Get-FileHash -LiteralPath $weStored -Algorithm SHA256).Hash -eq $weStoredHashBefore) 'dual_existing_stored_unchanged_same_target'

    # Simulated ACL/permission failure: never lose the source and retain the verified backup.
    $fail = New-Case 'fold-permission-failure'
    $failSource = Join-Path $fail.Desktop 'After.lnk'; $failStored = Join-Path $fail.Root 'Stored.lnk'; $failBackup = Join-Path $fail.Root 'backup'
    $shortcutFixtureType::Create($failSource, $v2, '', ''); $shortcutFixtureType::Create($failStored, $v1, '', '')
    $failOut = Join-Path $work 'fold-fail-report.txt'
    & $AppExe --foldfailprobe $failSource $failStored $failBackup $failOut
    Check ((Report-Value $failOut 'ok') -eq 'False') 'permission_failure_not_claimed_success'
    Check ((Report-Value $failOut 'desktop_exists') -eq 'True') 'permission_failure_source_preserved'
    Check ((Report-Value $failOut 'stored_exists') -eq 'True') 'permission_failure_stored_preserved'
    Check ((Report-Value $failOut 'backup_count') -eq '1') 'permission_failure_backup_retained'

    $missing = New-Case 'missing-old'
    $m1 = New-App 1 'PrysmFixtureMissing' 'PrysmFixtureCo' (Join-Path $missing.Root ('app\' + $vdir1)) 'Same.exe'
    $m2 = New-App 2 'PrysmFixtureMissing' 'PrysmFixtureCo' (Join-Path $missing.Root ('app\' + $vdir2)) 'Same.exe'
    $mlink1 = Join-Path $missing.Desktop 'Before.lnk'; $mlink2 = Join-Path $missing.Desktop 'After.lnk'
    $shortcutFixtureType::Create($mlink1, $m1, '', ''); $shortcutFixtureType::Create($mlink2, $m2, '', '')
    New-Basket $missing.Basket
    [void](Invoke-Native 'missing-initial' @('--updatededupprobe', $missing.Desktop, $missing.Storage, $missing.Basket, $mlink1))
    Remove-Item -LiteralPath $m1 -Force
    $missingReport = Invoke-Native 'missing-update' @('--updatededupprobe', $missing.Desktop, $missing.Storage, $missing.Basket, $mlink2)
    Check ((Report-Value $missingReport 'saved_count') -eq '1') 'missing_old_single_entry'
    Check ([string]::Equals((Report-Value $missingReport 'survivor_target'), $m2, [StringComparison]::OrdinalIgnoreCase)) 'missing_old_survivor_is_v2'
    Check ((Report-Value $missingReport 'launch_completed') -eq 'True') 'missing_old_launch_completed'

    $same = New-Case 'same-target'
    $sameExe = New-App 1 'PrysmFixtureSame' 'PrysmFixtureCo' (Join-Path $same.Root 'app') 'SameTarget.exe'
    $same1 = Join-Path $same.Desktop 'Original Name.lnk'; $same2 = Join-Path $same.Desktop 'Renamed.lnk'
    $shortcutFixtureType::Create($same1, $sameExe, '/same', ''); $shortcutFixtureType::Create($same2, $sameExe, '/same', '')
    New-Basket $same.Basket
    $sameReport = Invoke-Native 'same-target-drop' @('--updatededupprobe', $same.Desktop, $same.Storage, $same.Basket, $same1, $same2)
    Check ((Report-Value $sameReport 'saved_count') -eq '1') 'same_target_single_entry'

    $aumid = New-Case 'same-aumid'
    $a1exe = New-App 1 'PrysmFixtureAumidOld' 'PrysmFixtureCo' (Join-Path $aumid.Root 'old') 'Old.exe'
    $a2exe = New-App 2 'PrysmFixtureAumidNew' 'PrysmFixtureCo' (Join-Path $aumid.Root 'new') 'New.exe'
    $a1 = Join-Path $aumid.Desktop 'Aumid Old.lnk'; $a2 = Join-Path $aumid.Desktop 'Aumid New.lnk'
    $shortcutFixtureType::Create($a1, $a1exe, '', 'Prysm.Fixture.App'); $shortcutFixtureType::Create($a2, $a2exe, '', 'Prysm.Fixture.App')
    New-Basket $aumid.Basket
    $aumidReport = Invoke-Native 'aumid-drop' @('--updatededupprobe', $aumid.Desktop, $aumid.Storage, $aumid.Basket, $a1, $a2)
    Check ((Report-Value $aumidReport 'saved_count') -eq '1') 'same_aumid_single_entry'

    $different = New-Case 'different'
    $d1exe = New-App 1 'PrysmFixtureOne' 'CompanyOne' (Join-Path $different.Root ('one\' + $vdir1)) 'App.exe'
    $d2exe = New-App 1 'PrysmFixtureTwo' 'CompanyTwo' (Join-Path $different.Root ('two\' + $vdir1)) 'App.exe'
    $d1 = Join-Path $different.Desktop 'Same Name.lnk'; $d2 = Join-Path $different.Root 'incoming\Same Name.lnk'
    New-Item -ItemType Directory -Path (Split-Path $d2 -Parent) -Force | Out-Null
    $shortcutFixtureType::Create($d1, $d1exe, '', ''); $shortcutFixtureType::Create($d2, $d2exe, '', '')
    New-Basket $different.Basket
    $differentReport = Invoke-Native 'different-drop' @('--updatededupprobe', $different.Desktop, $different.Storage, $different.Basket, $d1, $d2)
    Check ((Report-Value $differentReport 'saved_count') -eq '2') 'different_apps_not_merged'

    $conflict = New-Case 'product-conflict'
    $c1exe = New-App 1 'PrysmFixtureProductOne' 'PrysmFixtureCo' (Join-Path $conflict.Root ('app\' + $vdir1)) 'App.exe'
    $c2exe = New-App 2 'PrysmFixtureProductTwo' 'PrysmFixtureCo' (Join-Path $conflict.Root ('app\' + $vdir2)) 'App.exe'
    $c1 = Join-Path $conflict.Desktop 'Conflict Before.lnk'; $c2 = Join-Path $conflict.Desktop 'Conflict After.lnk'
    $shortcutFixtureType::Create($c1, $c1exe, '', ''); $shortcutFixtureType::Create($c2, $c2exe, '', '')
    New-Basket $conflict.Basket
    $conflictReport = Invoke-Native 'product-conflict-drop' @('--updatededupprobe', $conflict.Desktop, $conflict.Storage, $conflict.Basket, $c1, $c2)
    Check ((Report-Value $conflictReport 'saved_count') -eq '2') 'product_conflict_not_merged'

    $distinct = New-Case 'distinct-launch'
    $x1exe = New-App 1 'PrysmFixtureDistinct' 'PrysmFixtureCo' (Join-Path $distinct.Root 'app') 'Distinct.exe'
    $x1 = Join-Path $distinct.Desktop 'Distinct A.lnk'; $x2 = Join-Path $distinct.Desktop 'Distinct B.lnk'; $x3 = Join-Path $distinct.Desktop 'Distinct C.lnk'
    $shortcutFixtureType::Create($x1, $x1exe, '', 'Prysm.Fixture.A'); $shortcutFixtureType::Create($x2, $x1exe, '', 'Prysm.Fixture.B'); $shortcutFixtureType::Create($x3, $x1exe, '/other', 'Prysm.Fixture.A')
    New-Basket $distinct.Basket
    $distinctReport = Invoke-Native 'distinct-drop' @('--updatededupprobe', $distinct.Desktop, $distinct.Storage, $distinct.Basket, $x1, $x2, $x3)
    Check ((Report-Value $distinctReport 'saved_count') -eq '3') 'different_aumid_and_arguments_not_merged'

    $otherExe = New-Case 'other-exe'
    $o1exe = New-App 1 'PrysmFixtureSuite' 'PrysmFixtureCo' (Join-Path $otherExe.Root ('one\' + $vdir1)) 'Editor.exe'
    $o2exe = New-App 2 'PrysmFixtureSuite' 'PrysmFixtureCo' (Join-Path $otherExe.Root ('two\' + $vdir2)) 'Uninstall.exe'
    $o1 = Join-Path $otherExe.Desktop 'Editor.lnk'; $o2 = Join-Path $otherExe.Desktop 'Uninstall.lnk'
    $shortcutFixtureType::Create($o1, $o1exe, '', ''); $shortcutFixtureType::Create($o2, $o2exe, '', '')
    New-Basket $otherExe.Basket
    $otherReport = Invoke-Native 'other-exe-drop' @('--updatededupprobe', $otherExe.Desktop, $otherExe.Storage, $otherExe.Basket, $o1, $o2)
    Check ((Report-Value $otherReport 'saved_count') -eq '2') 'same_product_different_exe_not_merged'

    $unknown = New-Case 'unknown-targets'
    $u1 = Join-Path $unknown.Desktop 'Unknown Before.lnk'; $u2 = Join-Path $unknown.Desktop 'Unknown After.lnk'
    $shortcutFixtureType::Create($u1, (Join-Path $unknown.Root ('missing\' + $vdir1 + '\App.exe')), '', '')
    $shortcutFixtureType::Create($u2, (Join-Path $unknown.Root ('missing\' + $vdir2 + '\App.exe')), '', '')
    New-Basket $unknown.Basket
    $unknownReport = Invoke-Native 'unknown-drop' @('--updatededupprobe', $unknown.Desktop, $unknown.Storage, $unknown.Basket, $u1, $u2)
    Check ((Report-Value $unknownReport 'saved_count') -eq '2') 'both_targets_missing_not_merged'

    $urls = New-Case 'urls'
    $url1 = Join-Path $urls.Desktop 'Site Old.url'; $url2 = Join-Path $urls.Desktop 'Site New.url'; $url3 = Join-Path $urls.Desktop 'Other Site.url'
    [IO.File]::WriteAllText($url1, "[InternetShortcut]`r`nURL=https://example.test/app`r`n")
    [IO.File]::WriteAllText($url2, "[InternetShortcut]`r`nURL=https://example.test/app`r`n")
    [IO.File]::WriteAllText($url3, "[InternetShortcut]`r`nURL=https://example.test/other`r`n")
    New-Basket $urls.Basket
    $urlReport = Invoke-Native 'url-drop' @('--updatededupprobe', $urls.Desktop, $urls.Storage, $urls.Basket, $url1, $url2, $url3)
    Check ((Report-Value $urlReport 'saved_count') -eq '2') 'url_exact_semantics'

    $reportPath = Join-Path $work 'UpdatedAppTests.txt'; $evidence | Set-Content -LiteralPath $reportPath -Encoding UTF8
    "report=$reportPath"
    if ($failures.Count) {
        "failed_count=$($failures.Count)"; $failures | ForEach-Object { "FAILED=$_" }
        $evidence | Where-Object { $_ -match '=False|^FAILED' } | ForEach-Object { $_ }
        exit 1
    }
    'updated_app_dedup_all_passed=True'
} finally {
    if (-not $KeepWork -and $failures.Count -eq 0) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}
