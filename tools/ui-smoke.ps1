# Bounded UI smoke test for TaskbarMonitor using built-in Windows UI Automation.
# Launches the app with --settings, inspects the overlay + settings controls,
# checks the overlay sits inside the real taskbar band and clear of the tray,
# verifies a duplicate launch is rejected, clicks Cancel, then closes only the
# processes it launched.
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\ui-smoke.ps1
#   powershell ... -File tools\ui-smoke.ps1 -Exe <path to a build>

param(
    [string]$Exe = "$PSScriptRoot\..\bin\current\TaskbarMonitor.exe",
    [string]$ShotDir = $env:TEMP,
    [int]$TimeoutSeconds = 30
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName WindowsBase
Add-Type -AssemblyName System.Drawing

$AE = [System.Windows.Automation.AutomationElement]
$TreeScope = [System.Windows.Automation.TreeScope]
$failures = New-Object System.Collections.Generic.List[string]

function Check([bool]$ok, [string]$what) {
    if ($ok) { Write-Host "  ok   $what" } else { Write-Host "  FAIL $what"; $script:failures.Add($what) }
}

function PropertyCondition([object]$property, [object]$value) {
    return New-Object System.Windows.Automation.PropertyCondition($property, $value)
}

# Top-level window of one process, so a second running copy never confuses a lookup.
function Find-TopWindow([int]$procId, [string]$automationId) {
    $cond = New-Object System.Windows.Automation.AndCondition(
        (PropertyCondition $AE::ProcessIdProperty $procId),
        (PropertyCondition $AE::AutomationIdProperty $automationId))
    return $AE::RootElement.FindFirst($TreeScope::Children, $cond)
}

function Find-TopWindowByClass([string]$className, [int]$procId = 0) {
    $classCond = PropertyCondition $AE::ClassNameProperty $className
    if ($procId -eq 0) { return $AE::RootElement.FindFirst($TreeScope::Children, $classCond) }
    $cond = New-Object System.Windows.Automation.AndCondition(
        (PropertyCondition $AE::ProcessIdProperty $procId),
        $classCond)
    return $AE::RootElement.FindFirst($TreeScope::Children, $cond)
}

function Find-TopWindowByName([int]$procId, [string]$name) {
    $cond = New-Object System.Windows.Automation.AndCondition(
        (PropertyCondition $AE::ProcessIdProperty $procId),
        (PropertyCondition $AE::NameProperty $name))
    return $AE::RootElement.FindFirst($TreeScope::Children, $cond)
}

function Wait-TopWindow([scriptblock]$find, [int]$seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        $found = & $find
        if ($found) { return $found }
        Start-Sleep -Milliseconds 300
    }
    return $null
}

function Find-ById([System.Windows.Automation.AutomationElement]$root, [string]$id) {
    return $root.FindFirst($TreeScope::Descendants, (PropertyCondition $AE::AutomationIdProperty $id))
}

function Find-DescendantByClass([System.Windows.Automation.AutomationElement]$root, [string]$className) {
    return $root.FindFirst($TreeScope::Descendants, (PropertyCondition $AE::ClassNameProperty $className))
}

function Get-Text([System.Windows.Automation.AutomationElement]$root) {
    $texts = @()
    $all = $root.FindAll($TreeScope::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($e in $all) { $texts += [string]$e.GetCurrentPropertyValue($AE::NameProperty) }
    return ($texts -join ' ')
}

# Captures only the window's own rectangle, never the surrounding desktop.
function Save-Shot([System.Windows.Automation.AutomationElement]$element, [string]$path) {
    $rect = $element.Current.BoundingRectangle
    $w = [int]$rect.Width; $h = [int]$rect.Height
    if ($w -le 0 -or $h -le 0) { return $false }
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $gfx = [System.Drawing.Graphics]::FromImage($bmp)
    $gfx.CopyFromScreen([int]$rect.X, [int]$rect.Y, 0, 0, (New-Object System.Drawing.Size($w, $h)))
    $gfx.Dispose()
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return (Test-Path $path)
}

if (-not (Test-Path $Exe)) { throw "빌드된 실행 파일이 없습니다: $Exe" }

Write-Host "UI 스모크 테스트: $Exe"
$process = Start-Process -FilePath $Exe -ArgumentList '--settings' -PassThru

try {
    $settingsName = 'TaskbarMonitor 설정'
    $settings = Wait-TopWindow { Find-TopWindowByName $process.Id $settingsName } $TimeoutSeconds
    Check ($null -ne $settings) "설정 창 열림 ($settingsName)"
    if ($null -eq $settings) { throw "설정 창을 찾지 못했습니다." }

    $overlay = Wait-TopWindow { Find-TopWindow $process.Id 'OverlayWindow' } $TimeoutSeconds
    Check ($null -ne $overlay) "오버레이 창 존재"

    if ($overlay) {
        # The overlay paints its first sample on the first 1 s tick, so poll for it.
        $text = ''
        $deadline = (Get-Date).AddSeconds(10)
        while ((Get-Date) -lt $deadline) {
            $text = Get-Text $overlay
            if ($text -match '\d+%') { break }
            Start-Sleep -Milliseconds 500
        }
        Check ($text -match 'CPU') "오버레이에 CPU 지표 표시"
        Check ($text -match 'RAM') "오버레이에 RAM 지표 표시"
        Check ($text -match 'GPU') "오버레이에 GPU 지표 표시"
        Check ($text -match '\d+%') "오버레이에 실측 퍼센트 값 표시"
        Write-Host "  overlay text: $text"

        # Fixed placement: inside the real taskbar band, in the free left area, clear of the clock tray.
        $tray = Find-TopWindowByClass 'Shell_TrayWnd'
        Check ($null -ne $tray) "작업 표시줄 요소 확인 (Shell_TrayWnd)"
        if ($tray) {
            $tr = $tray.Current.BoundingRectangle
            $or = $overlay.Current.BoundingRectangle
            Check ($or.Top -ge ($tr.Top - 2) -and $or.Bottom -le ($tr.Bottom + 2)) "오버레이 세로가 작업 표시줄 안"
            Check ($or.Left -ge ($tr.Left - 2) -and $or.Right -le ($tr.Right + 2)) "오버레이 가로가 작업 표시줄 안"
            Check ($or.Left -lt ($tr.Left + $tr.Width / 2)) "오버레이가 왼쪽 절반에 위치 (시계 회피)"
            Write-Host "  taskbar rect: $($tr.Left),$($tr.Top) $($tr.Width)x$($tr.Height); overlay: $($or.Left),$($or.Top) $($or.Width)x$($or.Height)"

            $notify = Find-DescendantByClass $tray 'TrayNotifyWnd'
            if ($notify) {
                $nr = $notify.Current.BoundingRectangle
                Check ($or.Right -le ($nr.Left + 2)) "오버레이가 알림 영역(시계)을 침범하지 않음"
            }
            else {
                Write-Host "  skip 알림 영역 요소를 UIA로 못 찾아 시계 회피 확인 생략"
            }
        }

        $overlayShot = Join-Path $ShotDir 'TaskbarMonitor-overlay.png'
        Check (Save-Shot $overlay $overlayShot) "오버레이 스크린샷 저장: $overlayShot"
    }

    $ids = @()
    $all = $settings.FindAll($TreeScope::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($e in $all) { $ids += [string]$e.GetCurrentPropertyValue($AE::AutomationIdProperty) }

    $metricIds = 'Cpu', 'CpuTemp', 'Mem', 'Gpu', 'GpuTemp'
    foreach ($metric in $metricIds) {
        Check ($ids -contains "Toggle_$metric") "토글 존재: Toggle_$metric"
        Check ($ids -contains "UseColors_$metric") "단계별 색상 토글: UseColors_$metric"
        Check ($ids -contains "Warn_$metric") "주의 임계값 입력: Warn_$metric"
        Check ($ids -contains "High_$metric") "높음 임계값 입력: High_$metric"
        foreach ($level in 'Normal', 'Warning', 'High') {
            Check ($ids -contains "Color_${metric}_$level") "색상 버튼: Color_${metric}_$level"
        }
    }

    # The colour swatches must say what each one means.
    $settingsText = Get-Text $settings
    Check ($settingsText -match '정상') "색상 머리글 '정상' 표시"
    Check ($settingsText -match '높음') "색상 머리글 '높음' 표시"
    Check ($settingsText -match '단계별 색상') "단계별 색상 끄기 옵션 표시"

    Check ($ids -contains 'FontSizeSlider') "글꼴 크기 슬라이더 존재"
    Check ($ids -contains 'SaveButton') "저장 버튼 존재"
    Check ($ids -contains 'CancelButton') "취소 버튼 존재"

    $settingsShot = Join-Path $ShotDir 'TaskbarMonitor-settings.png'
    Check (Save-Shot $settings $settingsShot) "설정 창 스크린샷 저장: $settingsShot"

    # Duplicate launch: exact message, then the duplicate exits while the first copy lives on.
    $second = Start-Process -FilePath $Exe -PassThru
    try {
        $dialog = Wait-TopWindow { Find-TopWindowByClass '#32770' $second.Id } $TimeoutSeconds
        Check ($null -ne $dialog) "중복 실행 안내 대화상자 표시"
        if ($dialog) {
            $dialogText = Get-Text $dialog
            Check ($dialogText -match '이미 앱이 작동중입니다') "중복 실행 문구가 정확함"
            $windowPattern = $dialog.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
            $windowPattern.Close()
        }

        Check ($second.WaitForExit(8000)) "중복 실행 프로세스가 스스로 종료"
        Check ($second.HasExited -and $second.ExitCode -eq 3) "중복 실행 종료 코드 3 (계약된 코드)"
        Check (-not $process.HasExited) "기존 인스턴스는 그대로 유지"
    }
    finally {
        if (-not $second.HasExited) { $second.Kill() }
    }

    # Cancel must close settings and leave the app running.
    $cancel = Find-ById $settings 'CancelButton'
    Check ($null -ne $cancel) "취소 버튼을 UIA로 찾음"
    if ($cancel) {
        $invoke = $cancel.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
        $invoke.Invoke()
        Start-Sleep -Milliseconds 800
        Check ($null -eq (Wait-TopWindow { Find-TopWindowByName $process.Id $settingsName } 3)) "취소 후 설정 창 닫힘"
    }

    Check (-not $process.HasExited) "취소 후 앱은 계속 실행"
}
finally {
    if (-not $process.HasExited) {
        $null = $process.CloseMainWindow()
        if (-not $process.WaitForExit(5000)) { $process.Kill() }
    }
}

Check $process.HasExited "실행한 프로세스만 정상 종료됨"

Write-Host ""
if ($failures.Count -eq 0) {
    Write-Host "결과: PASS"
    exit 0
}

Write-Host "결과: FAIL ($($failures.Count)건)"
$failures | ForEach-Object { Write-Host "  - $_" }
exit 1
