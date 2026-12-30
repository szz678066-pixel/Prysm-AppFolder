# Install the current build over the per-user install, keep numbered EXE/DLL rollbacks, restart helper.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dir = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'Programs\Prysm Folder'))
$buildExe = Join-Path $root 'Prysm Folder.exe'
$buildDll = Join-Path $root 'PrysmDrop.dll'
$instExe = Join-Path $dir 'Prysm Folder.exe'
$instDll = Join-Path $dir 'PrysmDrop.dll'
foreach ($file in @($buildExe, $buildDll, $instExe, $instDll)) {
    if (-not [IO.File]::Exists($file)) { throw "required install file missing: $file" }
}
$currentSession = (Get-Process -Id $PID).SessionId
function Get-TargetProcesses {
    Get-Process | Where-Object {
        try {
            $_.SessionId -eq $currentSession -and
            -not [string]::IsNullOrEmpty($_.Path) -and [IO.Path]::GetFullPath($_.Path) -ieq $instExe
        }
        catch { $false }
    }
}
$bak = $null
$bakDll = $null
# G159: monotonic next backup number (max existing + 1) so keeping only the last 3 backups never
# reuses a low free slot and overwrites an intentionally retained rollback.
$maxBakNum = 62
foreach ($f in (Get-ChildItem -LiteralPath $dir -File -Force -ErrorAction SilentlyContinue)) {
    if ($f.Name -match '^Prysm Folder\.exe\.bak(\d+)$') {
        $n = [int]$Matches[1]
        if ($n -gt $maxBakNum) { $maxBakNum = $n }
    }
}
$nextNum = $maxBakNum + 1
$bak = $instExe + '.bak' + $nextNum
$bakDll = $instDll + '.bak' + $nextNum
$running = @(Get-TargetProcesses)
if ($running.Count -gt 0) {
    $running | Stop-Process -Force -ErrorAction SilentlyContinue
    $running | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue
}
for ($i = 0; $i -lt 20 -and @(Get-TargetProcesses).Count -gt 0; $i++) { Start-Sleep -Milliseconds 250 }
$oldExeHash = (Get-FileHash -LiteralPath $instExe -Algorithm SHA256).Hash
$oldDllHash = (Get-FileHash -LiteralPath $instDll -Algorithm SHA256).Hash
Copy-Item -LiteralPath $instExe -Destination $bak -Force
Copy-Item -LiteralPath $instDll -Destination $bakDll -Force
$backupExeMatch = (Get-FileHash -LiteralPath $bak -Algorithm SHA256).Hash -eq $oldExeHash
$backupDllMatch = (Get-FileHash -LiteralPath $bakDll -Algorithm SHA256).Hash -eq $oldDllHash
"backup=$bak"
"backup_dll=$bakDll"
"backup_match=$backupExeMatch"
"backup_dll_match=$backupDllMatch"
if (-not $backupExeMatch -or -not $backupDllMatch) { throw 'EXE/DLL backup hash mismatch' }
# G159: shell/COM can hold a brief read handle right after process exit; retry instead of aborting mid-swap.
for ($try = 1; $try -le 20; $try++) {
    try {
        Copy-Item -LiteralPath $buildExe -Destination $instExe -Force -ErrorAction Stop
        Copy-Item -LiteralPath $buildDll -Destination $instDll -Force -ErrorAction Stop
        break
    } catch {
        if ($try -eq 20) { throw }
        Start-Sleep -Milliseconds 500
    }
}
$h1 = (Get-FileHash -LiteralPath $buildExe -Algorithm SHA256).Hash
$h2 = (Get-FileHash -LiteralPath $instExe -Algorithm SHA256).Hash
$dll1 = (Get-FileHash -LiteralPath $buildDll -Algorithm SHA256).Hash
$dll2 = (Get-FileHash -LiteralPath $instDll -Algorithm SHA256).Hash
"build=$h1"; "install=$h2"; "match=$($h1 -eq $h2)"
"build_dll=$dll1"; "install_dll=$dll2"; "match_dll=$($dll1 -eq $dll2)"
if ($h1 -ne $h2 -or $dll1 -ne $dll2) { throw 'installed EXE/DLL hash mismatch; helper not started' }

# Verify the actual registered managed COM payload, not merely the build output. HKCU is
# authoritative for this user. G151 no longer synchronizes any legacy HKLM payload; the
# legacy state is only reported below and cleaned by the elevated --machine-register run.
$clsid = '{8B6D3F2A-4C71-4E58-9A3D-1F27C5E0B4A6}'
function Get-ComCodeBasePath([string]$registryPath) {
    $key = Get-Item -LiteralPath $registryPath -ErrorAction SilentlyContinue
    if ($null -eq $key) { return $null }
    $code = [string]$key.GetValue('CodeBase')
    if ([string]::IsNullOrWhiteSpace($code)) { return $null }
    $uri = $null
    if (-not [Uri]::TryCreate($code, [UriKind]::Absolute, [ref]$uri) -or -not $uri.IsFile) { return $null }
    return [IO.Path]::GetFullPath($uri.LocalPath)
}
$userCodeBase = Get-ComCodeBasePath "HKCU:\Software\Classes\CLSID\$clsid\InprocServer32"
if ([string]::IsNullOrEmpty($userCodeBase) -or -not [IO.File]::Exists($userCodeBase)) { throw "HKCU COM CodeBase is missing: $userCodeBase" }
$userCodeBaseHash = (Get-FileHash -LiteralPath $userCodeBase -Algorithm SHA256).Hash
"hkcu_codebase=$userCodeBase"
"hkcu_codebase_match=$($userCodeBaseHash -eq $dll2)"
if ($userCodeBaseHash -ne $dll2) { throw 'registered HKCU COM payload differs from installed DLL; helper not started' }
# G151: retire the legacy machine-wide COM class (it referenced a per-user payload).
# Report its state without synchronizing or rewriting HKLM here; the elevated
# --machine-register "<owner dir>" run after install owns that ownership-checked cleanup.
$legacyClsidPath = "HKLM:\Software\Classes\CLSID\$clsid"
$legacyClsid = Test-Path -LiteralPath $legacyClsidPath
$legacySrv = Get-Item -LiteralPath "$legacyClsidPath\InprocServer32" -ErrorAction SilentlyContinue
$legacyCodeBase = if ($null -ne $legacySrv) { [string]$legacySrv.GetValue('CodeBase') } else { '' }
$legacyActive = $legacyClsid -and -not [string]::IsNullOrWhiteSpace($legacyCodeBase)
$legacyInprocDefault = if ($null -ne $legacySrv) { [string]$legacySrv.GetValue('') } else { '' }
$legacyActivatable = $legacyClsid -and ($legacyActive -or ($legacyInprocDefault -match 'mscoree\.dll'))
"hklm_legacy_clsid=$legacyClsid"
"hklm_legacy_codebase_present=$legacyActive"
"hklm_legacy_inproc_mscoree_present=$($legacyInprocDefault -match 'mscoree\.dll')"
"hklm_legacy_absent=$(-not $legacyActivatable)"
"hklm_legacy_cleanup_pending=$legacyActivatable"
# G159: keep only the newest 3 numbered EXE and DLL rollback pairs after a verified install.
foreach ($prefix in @('Prysm Folder.exe.bak', 'PrysmDrop.dll.bak')) {
    $baks = @(Get-ChildItem -LiteralPath $dir -File -Force -ErrorAction SilentlyContinue | Where-Object { $_.Name.StartsWith($prefix) -and $_.Name.Substring($prefix.Length) -match '^\d+$' } | Sort-Object { [int]($_.Name.Substring($prefix.Length)) } -Descending)
    if ($baks.Count -gt 3) { $baks[3..($baks.Count - 1)] | Remove-Item -Force -ErrorAction SilentlyContinue }
}
Start-Process -FilePath $instExe -ArgumentList '--watch'
Start-Sleep -Seconds 3
$hp = @(Get-TargetProcesses)
"helper=$($hp.Id -join ',')"