# Regression check for the taskbar-click overlay flicker.
#
# Explorer raises Shell_TrayWnd above the overlay on every taskbar click, which
# buries the strip behind the opaque taskbar band. This script reproduces that
# z-order change against a running overlay and asserts the overlay is back on top
# promptly.
#
# Before the TopmostGuard fix the overlay came back only on the next one-second
# metric poll (measured 490-986 ms across three trials); the fix restores it on
# the reorder event, so the threshold below separates the two builds.
#
# It mutates z-order (it raises the taskbar) but changes no focus, launches
# nothing and kills nothing.
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\zorder-recovery.ps1
#   powershell ... -File tools\zorder-recovery.ps1 -ThresholdMs 250 -Trials 3

param(
    [string]$ProcessName = 'TaskbarMonitor',
    [int]$ThresholdMs = 250,
    [int]$Trials = 3,
    [int]$PollMs = 10
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName System.Drawing

Add-Type -Namespace W32 -Name Native -MemberDefinition @'
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowW(string cls, string win);
[DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
public delegate bool EnumProc(IntPtr h, IntPtr p);
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
[DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
[DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
[StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
'@

$failures = New-Object System.Collections.Generic.List[string]
function Check([bool]$ok, [string]$what) {
    if ($ok) { Write-Host "  ok   $what" } else { Write-Host "  FAIL $what"; $script:failures.Add($what) }
}

function Raise-Taskbar {
    # Same z-order effect as a taskbar click; no move, no resize, no activation.
    return [W32.Native]::SetWindowPos($script:taskbar, [IntPtr](-1), 0, 0, 0, 0, 0x0001 -bor 0x0002 -bor 0x0010)
}

$taskbar = [W32.Native]::FindWindowW('Shell_TrayWnd', $null)
if ($taskbar -eq [IntPtr]::Zero) { throw 'Shell_TrayWnd를 찾지 못했습니다.' }
$tb = New-Object W32.Native+RECT
[void][W32.Native]::GetWindowRect($taskbar, [ref]$tb)
Write-Host "작업 표시줄 0x$('{0:X}' -f [int64]$taskbar): $($tb.L),$($tb.T) $($tb.R - $tb.L)x$($tb.B - $tb.T)"

# The overlay is the visible top-level window of the process that sits in the band.
$procIds = @(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue | ForEach-Object { [uint32]$_.Id })
if ($procIds.Count -eq 0) { throw "'$ProcessName' 프로세스가 실행 중이 아닙니다." }

$overlay = [IntPtr]::Zero
$cb = [W32.Native+EnumProc]{
    param($h, $p)
    $winPid = 0
    [void][W32.Native]::GetWindowThreadProcessId($h, [ref]$winPid)
    if ($procIds -contains [uint32]$winPid) {
        $r = New-Object W32.Native+RECT
        $inBand = ([W32.Native]::GetWindowRect($h, [ref]$r)) -and `
                  $r.T -ge $tb.T -and $r.B -le $tb.B -and ($r.R - $r.L) -gt 0
        if ($inBand -and [W32.Native]::IsWindowVisible($h)) { $script:overlay = $h }
    }
    return $true
}
[void][W32.Native]::EnumWindows($cb, [IntPtr]::Zero)
if ($overlay -eq [IntPtr]::Zero) { throw "PID $($procIds -join ',') 에서 작업 표시줄 안의 오버레이 창을 찾지 못했습니다." }

$ov = New-Object W32.Native+RECT
[void][W32.Native]::GetWindowRect($overlay, [ref]$ov)
Write-Host "오버레이 0x$('{0:X}' -f [int64]$overlay): $($ov.L),$($ov.T) $($ov.R - $ov.L)x$($ov.B - $ov.T)"

function Test-Buried([IntPtr]$h) {
    for ($w = [W32.Native]::GetWindow($h, 3); $w -ne [IntPtr]::Zero; $w = [W32.Native]::GetWindow($w, 3)) {
        if ($w -eq $taskbar) { return $true }
    }
    return $false
}

# Distinct colours in the strip's own rectangle: a covered strip is hidden behind
# the flat taskbar band and collapses to very few. Informational only - a fixed
# build can repair the z-order before this sample is taken.
function Get-DistinctColours([int]$x, [int]$y, [int]$w, [int]$h) {
    if ($w -le 0 -or $h -le 0) { return -1 }
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $gfx = [System.Drawing.Graphics]::FromImage($bmp)
    $gfx.CopyFromScreen($x, $y, 0, 0, (New-Object System.Drawing.Size($w, $h)))
    $gfx.Dispose()
    $seen = New-Object 'System.Collections.Generic.HashSet[int]'
    for ($py = 0; $py -lt $h; $py += 2) { for ($px = 0; $px -lt $w; $px += 2) { [void]$seen.Add($bmp.GetPixel($px, $py).ToArgb()) } }
    $bmp.Dispose()
    return $seen.Count
}

Check (-not (Test-Buried $overlay)) '시작 상태에서 오버레이가 작업 표시줄 위에 있음'

$w = $ov.R - $ov.L
$h = $ov.B - $ov.T

# Cover evidence, untimed: raise, sample the strip while the band is over it, then wait for recovery.
[void](Raise-Taskbar)
$coloursCovered = Get-DistinctColours $ov.L $ov.T $w $h
$swCover = [System.Diagnostics.Stopwatch]::StartNew()
while ($swCover.ElapsedMilliseconds -lt 4000 -and (Test-Buried $overlay)) { Start-Sleep -Milliseconds $PollMs }
Write-Host "  정보: 작업 표시줄을 올린 직후 오버레이 사각형 색상 수 = $coloursCovered (가려짐이면 작음)"
Start-Sleep -Milliseconds 500

$coloursAbove = Get-DistinctColours $ov.L $ov.T $w $h
Write-Host "  정보: 최상위로 복구된 상태의 색상 수 = $coloursAbove"

# Timed trials: the stopwatch starts immediately before the raise, so the wait
# below measures the full window in which the strip was buried.
for ($trial = 1; $trial -le $Trials; $trial++) {
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $raised = Raise-Taskbar
    # Informational only: a fixed build can repair the z-order before this read.
    $buriedNow = Test-Buried $overlay

    while ($sw.ElapsedMilliseconds -lt 4000 -and (Test-Buried $overlay)) { Start-Sleep -Milliseconds $PollMs }
    $ms = $sw.ElapsedMilliseconds
    $restored = -not (Test-Buried $overlay)

    Write-Host ("  시도 {0}: raise={1} 올린 직후 가려짐 관측={2} → {3} ms 뒤 복구={4}" -f $trial, $raised, $buriedNow, $ms, $restored)
    Check $raised '작업 표시줄 올리기 호출이 성공'
    Check $restored '오버레이가 다시 최상위로 복구됨'
    Check ($restored -and $ms -le $ThresholdMs) "복구가 ${ThresholdMs}ms 이내 ($ms ms)"
    Start-Sleep -Milliseconds 400
}

Write-Host ""
if ($failures.Count -eq 0) { Write-Host "결과: PASS"; exit 0 }
Write-Host "결과: FAIL ($($failures.Count)건)"
$failures | ForEach-Object { Write-Host "  - $_" }
exit 1
