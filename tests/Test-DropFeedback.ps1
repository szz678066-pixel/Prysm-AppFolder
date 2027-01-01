param([string]$CurrentExe = '', [switch]$KeepWork, [switch]$WatcherOnly, [switch]$SkipColdStart)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Split-Path $PSScriptRoot -Parent)).Path
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc = Join-Path $fw 'csc.exe'
$md = Join-Path $env:WINDIR 'System32\WinMetadata'
$work = Join-Path $env:TEMP ('PrysmDropPerf-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $work | Out-Null
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class DropWindowProbe {
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
  public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, System.Text.StringBuilder text, int count);
  public static IntPtr FirstVisibleForProcess(uint wanted) {
    IntPtr found = IntPtr.Zero;
    EnumWindows((h, l) => {
      uint pid; GetWindowThreadProcessId(h, out pid);
      var title = new System.Text.StringBuilder(64); GetWindowText(h, title, title.Capacity);
      if (pid == wanted && title.ToString() == "absorb" && IsWindowVisible(h)) { found = h; return false; }
      return true;
    }, IntPtr.Zero);
    return found;
  }
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr GetProp(IntPtr h, string name);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
  public static IntPtr FirstPresented(uint wanted) {
    IntPtr found = IntPtr.Zero;
    EnumWindows((h, l) => {
      uint pid; GetWindowThreadProcessId(h, out pid);
      var title = new System.Text.StringBuilder(64); GetWindowText(h, title, title.Capacity);
      if (pid == wanted && title.ToString() == "absorb" && GetProp(h, "PrysmFolder.FeedbackPresented") != IntPtr.Zero && IsWindowVisible(h)) { found = h; return false; }
      return true;
    }, IntPtr.Zero);
    return found;
  }
  public static IntPtr Receiver(string title) { return FindWindow(null, title); }
}
'@
function Build-App([string]$Source, [string]$Out) {
  & $csc /nologo /target:exe /optimize+ /define:MOVETEST /nowarn:1690,162,649 /codepage:65001 "/out:$Out" /r:"$md\Windows.Foundation.winmd" /r:"$md\Windows.UI.winmd" /r:System.Runtime.dll /r:System.Runtime.WindowsRuntime.dll /r:System.Numerics.dll /r:System.Numerics.Vectors.dll /r:System.Runtime.InteropServices.WindowsRuntime.dll /r:System.Management.dll $Source 2>&1 | Where-Object { $_ -match 'error CS' }
  if ($LASTEXITCODE -ne 0) { throw "compile failed: $Source" }
}
function Measure-Drop([string]$Exe, [string]$Name, [string]$CaseRoot, [string]$Target) {
  $desktop = Join-Path $CaseRoot 'desktop'
  $storage = Join-Path $CaseRoot 'storage'
  $common = Join-Path $CaseRoot 'public'
  New-Item -ItemType Directory -Path $desktop, $common -Force | Out-Null
  $basket = Join-Path $desktop 'drop.appfolder'
  [IO.File]::WriteAllText($basket, "`r`n#APPFOLDER-CONFIG`r`ntitle=Perf`r`n", [Text.UTF8Encoding]::new($false))
  $source = Join-Path $desktop 'source.lnk'
  $script:shortcutType::Create($source, $Target, '', '')
  $clock = [Diagnostics.Stopwatch]::StartNew()
  $psi = New-Object Diagnostics.ProcessStartInfo
  $psi.FileName = $Exe; $psi.UseShellExecute = $false
  if ($Name -eq 'after') {
    $psi.Arguments = '--drop-fixture-roots "' + $desktop + '" "' + $storage + '" "' + $common + '" "' + $basket + '" "' + $source + '"'
  } else {
    $psi.Arguments = '"' + $basket + '" "' + $source + '"'
  }
  $p = [Diagnostics.Process]::Start($psi)
  $first = -1L
  while (-not $p.HasExited -and $clock.ElapsedMilliseconds -lt 5000) {
    $h = [DropWindowProbe]::FirstVisibleForProcess([uint32]$p.Id)
    if ($h -ne [IntPtr]::Zero) { $first = $clock.ElapsedMilliseconds; break }
    [Threading.Thread]::Sleep(1)
    $p.Refresh()
  }
  if (-not $p.HasExited) { $p.WaitForExit(5000) | Out-Null }
  $elapsed = $clock.ElapsedMilliseconds
  if (-not $p.HasExited) { $p.Kill(); $p.WaitForExit(); $first = -2L }
  $exitCode = $p.ExitCode
  $p.Dispose()
  [pscustomobject]@{Build=$Name;FirstVisibleMs=$first;TotalMs=$elapsed;Exit=$exitCode}
}
try {
  $currentSource = Join-Path $root 'PrysmFolder.cs'
  if (-not $CurrentExe) { $CurrentExe = Join-Path $work 'current.exe'; Build-App $currentSource $CurrentExe }
  $oldSource = Join-Path $work 'baseline.cs'
  $psiGit = New-Object Diagnostics.ProcessStartInfo
  $psiGit.FileName = 'git.exe'; $psiGit.UseShellExecute = $false
  $psiGit.WorkingDirectory = $root; $psiGit.Arguments = 'show HEAD:PrysmFolder.cs'
  $psiGit.RedirectStandardOutput = $true
  $procGit = [Diagnostics.Process]::Start($psiGit)
  $fsGit = [IO.File]::Create($oldSource)
  $procGit.StandardOutput.BaseStream.CopyTo($fsGit)
  $fsGit.Dispose(); $procGit.WaitForExit()
  $gitExit = $procGit.ExitCode; $procGit.Dispose()
  if ($gitExit -ne 0) { throw 'could not extract baseline source' }
  $oldExe = Join-Path $work 'baseline.exe'; Build-App $oldSource $oldExe
  $shortcutDll = Join-Path $work 'ShortcutFixture.dll'
  & $csc /nologo /target:library "/out:$shortcutDll" (Join-Path $PSScriptRoot 'ShortcutFixture.cs')
  $type = [Reflection.Assembly]::LoadFrom($shortcutDll).GetType('ShortcutFixture', $true)
  $script:shortcutType = $type
  $target = Join-Path $work 'target.exe'; Copy-Item -LiteralPath $oldExe $target
  $dropDll = Join-Path $work 'PrysmDrop.dll'
  & $csc /nologo /target:library /optimize+ /codepage:65001 "/out:$dropDll" (Join-Path $root 'PrysmDrop.cs')
  if ($LASTEXITCODE -ne 0) { throw 'drop handler compile failed' }
  $rows = @()
  if (-not $WatcherOnly -and -not $SkipColdStart) {
  foreach ($i in 1..5) {
    $rows += Measure-Drop $oldExe 'before' (Join-Path $work ('case' + $i + '-before')) $target
    $rows += Measure-Drop $CurrentExe 'after' (Join-Path $work ('case' + $i + '-after')) $target
  }
  }
  $rows | Format-Table -AutoSize
  $report = Join-Path $work 'DropFeedback.txt'
  $rows | ConvertTo-Json | Set-Content -LiteralPath $report -Encoding UTF8
  "report=$report"
  if ($rows.Count -gt 0) {
  $bad = @($rows | Where-Object { $_.Exit -ne 0 })
  if ($bad.Count -ne 0) { throw 'drop transaction failed or timed out; no valid timing comparison' }
  $before = $rows | Where-Object Build -eq 'before' | Measure-Object FirstVisibleMs -Average
  $after = $rows | Where-Object Build -eq 'after' | Measure-Object FirstVisibleMs -Average
  "before_avg_ms=$([math]::Round($before.Average,1)) after_avg_ms=$([math]::Round($after.Average,1))"
  }
function Measure-Watcher([string]$Exe, [string]$DropDll, [string]$Work, [int]$Iteration) {
  $watcher = $null
  $iterationRoot = Join-Path $Work ('watcher-' + $Iteration)
  New-Item -ItemType Directory $iterationRoot -Force | Out-Null
  $prevWindowName = $env:PRYSM_FEEDBACK_WINDOW
  $windowTitle = 'PrysmFolder.DropFeedback.' + [Guid]::NewGuid().ToString('N')
  $env:PRYSM_FEEDBACK_WINDOW = $windowTitle
  try {
    $watcher = Start-Process -FilePath $CurrentExe -ArgumentList '--feedbackwatch' -PassThru -WindowStyle Hidden
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while ([DropWindowProbe]::Receiver($windowTitle) -eq [IntPtr]::Zero -and [DateTime]::UtcNow -lt $deadline) { [Threading.Thread]::Sleep(5) }
    if ([DropWindowProbe]::Receiver($windowTitle) -eq [IntPtr]::Zero) { throw 'isolated watcher receiver did not start' }
    $readyName = 'PrysmReady-' + [Guid]::NewGuid().ToString('N')
    $startName = 'PrysmStart-' + [Guid]::NewGuid().ToString('N')
    $ready = New-Object Threading.EventWaitHandle($false, [Threading.EventResetMode]::ManualReset, $readyName)
    $start = New-Object Threading.EventWaitHandle($false, [Threading.EventResetMode]::ManualReset, $startName)
    try {
    $notifyPsi = New-Object Diagnostics.ProcessStartInfo
    $notifyPsi.FileName = $CurrentExe
    $notifyPsi.Arguments = '--notifyfixture "' + $dropDll + '" 1200 ' + $readyName + ' ' + $startName + ' "' + (Join-Path $iterationRoot 'notify-report.txt') + '"'
    $notifyPsi.UseShellExecute = $false; $notifyPsi.CreateNoWindow = $true
    $notify = [Diagnostics.Process]::Start($notifyPsi)
    if (-not $ready.WaitOne(5000)) { throw 'notification probe did not become ready' }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $start.Set() | Out-Null
    while (-not $notify.HasExited -and $clock.ElapsedMilliseconds -lt 5000) {
      if ([DropWindowProbe]::FirstPresented([uint32]$watcher.Id) -ne [IntPtr]::Zero) { break }
      [Threading.Thread]::Sleep(1)
      $notify.Refresh()
    }
    $presentedMs = $clock.ElapsedMilliseconds
    $notify.WaitForExit(5000) | Out-Null
    if (-not $notify.HasExited -or $notify.ExitCode -ne 0) { throw 'cross-process feedback handshake failed' }
    $notifyReport = Join-Path $iterationRoot 'notify-report.txt'
    if (-not (Test-Path -LiteralPath $notifyReport)) { throw 'notification fixture produced no report' }
    $notifyResult = Get-Content -LiteralPath $notifyReport -Raw
    $closed = $false
    for ($i = 0; $i -lt 100; $i++) { if ([DropWindowProbe]::FirstPresented([uint32]$watcher.Id) -eq [IntPtr]::Zero) { $closed = $true; break }; [Threading.Thread]::Sleep(10) }
    return ,([pscustomobject]@{ Iteration=$Iteration; PresentedMs=$presentedMs; ReleaseClosed=$closed })
    } finally { $ready.Dispose(); $start.Dispose() }
  } finally {
    if ($watcher -ne $null) { if (-not $watcher.HasExited) { $watcher.Kill(); $watcher.WaitForExit() }; $watcher.Dispose() }
    if ($null -eq $prevWindowName) { Remove-Item Env:PRYSM_FEEDBACK_WINDOW -ErrorAction SilentlyContinue } else { $env:PRYSM_FEEDBACK_WINDOW = $prevWindowName }
  }
}
  $watcherRows = @(foreach ($i in 1..5) { Measure-Watcher $CurrentExe $dropDll $work $i })
  $watcherRows | Format-Table -AutoSize
  Add-Content -LiteralPath $report -Value ($watcherRows | ConvertTo-Json)
  "watcher_avg_ms=$([math]::Round(($watcherRows | Measure-Object PresentedMs -Average).Average,1)) watcher_max_ms=$(($watcherRows | Measure-Object PresentedMs -Maximum).Maximum)"
  $watcherBad = @($watcherRows | Where-Object { $_.PresentedMs -ge 100 -or -not $_.ReleaseClosed })
  "watcher_bad_count=$($watcherBad.Count)"
  if ($watcherBad.Length -ne 0) { throw 'watcher feedback did not meet first-frame/cancellation requirements' }
} finally {
  if (-not $KeepWork) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}
