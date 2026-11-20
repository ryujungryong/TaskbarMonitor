using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TaskbarMonitor;

/// <summary>
/// Headless verification modes.
///   --self-check [--out path]  threshold boundaries, settings validation, metric visibility,
///                              autostart task definition/path/run-level/trigger, isolated task round trip
///   --diagnose  [--out path]   bounded live sampling of the five metrics, then dispose
/// </summary>
public static class SelfCheck
{
    public static int Run(string[] args)
    {
        ConsoleHost.Attach();
        var report = new StringBuilder();

        int failures;
        if (Flags.Has(args, "--diagnose"))
        {
            failures = Diagnose(report);
        }
        else
        {
            failures = Validate(report);
        }

        var text = report.ToString();
        Console.Write(text);
        Console.Out.Flush();

        var outPath = Flags.ValueOf(args, "--out");
        if (outPath is not null)
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    System.IO.Directory.CreateDirectory(dir);
                }

                System.IO.File.WriteAllText(outPath, text);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"리포트를 저장하지 못했습니다: {ex.Message}");
                return 2;
            }
        }

        return failures == 0 ? 0 : 1;
    }

    private static int Validate(StringBuilder report)
    {
        var failures = 0;

        void Check(bool ok, string what)
        {
            if (ok)
            {
                report.AppendLine($"  ok   {what}");
            }
            else
            {
                failures++;
                report.AppendLine($"  FAIL {what}");
            }
        }

        report.AppendLine("[1] 임계값 경계 (기본값)");
        var cpu = MetricCatalog.Get(MetricId.Cpu);       // 70 / 90
        var cpuTemp = MetricCatalog.Get(MetricId.CpuTemp); // 70 / 85
        Check(Thresholds.Classify(0, cpu.DefaultWarn, cpu.DefaultHigh) == Level.Normal, "0% -> 정상");
        Check(Thresholds.Classify(69.9, cpu.DefaultWarn, cpu.DefaultHigh) == Level.Normal, "69.9% -> 정상");
        Check(Thresholds.Classify(70, cpu.DefaultWarn, cpu.DefaultHigh) == Level.Warning, "70% (주의 경계, 포함) -> 주의");
        Check(Thresholds.Classify(89.9, cpu.DefaultWarn, cpu.DefaultHigh) == Level.Warning, "89.9% -> 주의");
        Check(Thresholds.Classify(90, cpu.DefaultWarn, cpu.DefaultHigh) == Level.High, "90% (높음 경계, 포함) -> 높음");
        Check(Thresholds.Classify(100, cpu.DefaultWarn, cpu.DefaultHigh) == Level.High, "100% -> 높음");
        Check(Thresholds.Classify(84.9, cpuTemp.DefaultWarn, cpuTemp.DefaultHigh) == Level.Warning, "온도 84.9도 -> 주의");
        Check(Thresholds.Classify(85, cpuTemp.DefaultWarn, cpuTemp.DefaultHigh) == Level.High, "온도 85도 (경계) -> 높음");
        Check(Thresholds.Classify(50, 50, 50) == Level.High, "주의==높음일 때 값이 같으면 높음");
        Check(Thresholds.Classify(double.NaN, 70, 90) == Level.Normal, "NaN -> 정상 (비교 불가)");

        report.AppendLine("[2] 설정 검증/보정");
        var defaults = AppSettings.CreateDefault();
        _ = AppSettings.Normalize(defaults, out var cleanNotes);
        Check(cleanNotes.Count == 0, "기본 설정은 보정 없음");
        Check(defaults.Metrics.Count == MetricCatalog.All.Length, "다섯 지표 설정이 모두 존재");
        Check(MetricCatalog.All.All(d => defaults.For(d.Id).High > defaults.For(d.Id).Warn), "모든 지표에서 위험 > 주의");
        Check(defaults.Metrics.Values.All(m => m.Enabled), "기본값: 다섯 지표 모두 켜짐");
        Check(MetricCatalog.Visible(defaults).Count == 5, "기본 표시 지표 5개");
        Check(defaults.Metrics.Values.All(m => m.UseThresholdColors), "기본값: 단계별 색상 사용");

        var preserved = defaults.Copy();
        preserved.For(MetricId.Cpu).Enabled = false;
        preserved.For(MetricId.GpuTemp).Enabled = false;
        _ = AppSettings.Normalize(preserved, out _);
        Check(!preserved.For(MetricId.Cpu).Enabled && !preserved.For(MetricId.GpuTemp).Enabled, "저장된 켜기/끄기 선택은 보정 후에도 유지");
        Check(MetricCatalog.Visible(preserved).Count == 3, "두 개를 끄면 3개 표시");

        var bad = new AppSettings
        {
            FontSize = -5,
            Left = double.NaN,
            Top = 100,
            Background = "not-a-color",
            Metrics = new Dictionary<string, MetricSettings>
            {
                ["Cpu"] = new() { Enabled = true, Warn = 90, High = 50, NormalColor = "#GGGGGG" },
                ["Mem"] = new() { Enabled = true, Warn = double.NaN, High = 200, WarnColor = "Red" },
            },
        };
        _ = AppSettings.Normalize(bad, out var badNotes);
        Check(bad.FontSize == AppSettings.MinFont, $"음수 글꼴 -> 최소 {AppSettings.MinFont}");
        Check(bad.Left is null, "NaN 위치 -> 제거");
        Check(bad.Top == 100, "정상 위치는 유지");
        Check(bad.Background == AppSettings.DefaultBackground, "잘못된 배경색 -> 기본값");
        Check(bad.For(MetricId.Cpu).Warn == cpu.DefaultWarn && bad.For(MetricId.Cpu).High == cpu.DefaultHigh, "높음<=주의 -> 기본 임계값");
        Check(bad.For(MetricId.Cpu).NormalColor == MetricCatalog.DefaultNormal, "잘못된 색상 문자열 -> 기본값");
        Check(bad.For(MetricId.Mem).Warn == MetricCatalog.Get(MetricId.Mem).DefaultWarn, "NaN 주의 -> 지표별 기본값");
        Check(bad.For(MetricId.Mem).High == MetricCatalog.Get(MetricId.Mem).DefaultHigh, "범위 밖 높음 -> 기본값");
        Check(bad.For(MetricId.Mem).WarnColor == "Red", "유효한 색상 이름은 유지");
        Check(bad.For(MetricId.Gpu).Warn == MetricCatalog.Get(MetricId.Gpu).DefaultWarn, "누락된 지표 설정은 기본값으로 채움");
        Check(badNotes.Count >= 6, $"보정 내역 {badNotes.Count}건 보고");

        var huge = AppSettings.CreateDefault();
        huge.FontSize = 999;
        _ = AppSettings.Normalize(huge, out _);
        Check(huge.FontSize == AppSettings.MaxFont, $"과대 글꼴 -> 최대 {AppSettings.MaxFont}");

        var nan = AppSettings.CreateDefault();
        nan.FontSize = double.PositiveInfinity;
        _ = AppSettings.Normalize(nan, out _);
        Check(nan.FontSize == AppSettings.DefaultFont, "무한대 글꼴 -> 기본값");

        var blankFont = AppSettings.CreateDefault();
        blankFont.FontFamily = "   ";
        _ = AppSettings.Normalize(blankFont, out var fontNotes);
        Check(blankFont.FontFamily == AppSettings.DefaultFontFamily, "빈 글꼴 종류 -> 기본값");
        Check(fontNotes.Count == 1, "글꼴 보정 1건 보고");

        var namedFont = AppSettings.CreateDefault();
        namedFont.FontFamily = "Malgun Gothic";
        namedFont.Bold = true;
        namedFont.Italic = true;
        _ = AppSettings.Normalize(namedFont, out var keptNotes);
        Check(namedFont.FontFamily == "Malgun Gothic" && namedFont.Bold && namedFont.Italic, "지정한 글꼴 종류/스타일은 보정 후에도 유지");
        Check(keptNotes.Count == 0, "유효한 글꼴 설정은 보정 없음");

        report.AppendLine("[3] 색상 파싱");
        Check(AppSettings.TryParseColor("#FF6EE7A8", out _), "#RRGGBBAA 허용");
        Check(AppSettings.TryParseColor("Red", out _), "색상 이름 허용");
        Check(!AppSettings.TryParseColor("#GGGGGG", out _), "잘못된 16진수 거부");
        Check(!AppSettings.TryParseColor("", out _), "빈 문자열 거부");
        Check(!AppSettings.TryParseColor(null, out _), "null 거부");

        report.AppendLine("[4] 지표 표시 여부");
        var all = AppSettings.CreateDefault();
        foreach (var def in MetricCatalog.All)
        {
            all.For(def.Id).Enabled = true;
        }

        Check(MetricCatalog.Visible(all).Count == MetricCatalog.All.Length, "모두 켜면 5개 표시");
        var none = all.Copy();
        foreach (var def in MetricCatalog.All)
        {
            none.For(def.Id).Enabled = false;
        }

        Check(MetricCatalog.Visible(none).Count == 0, "모두 끄면 0개 표시 (자리표시자 사용)");

        var single = all.Copy();
        foreach (var def in MetricCatalog.All)
        {
            single.For(def.Id).Enabled = def.Id == MetricId.GpuTemp;
        }

        var visible = MetricCatalog.Visible(single);
        Check(visible.Count == 1 && visible[0] == MetricId.GpuTemp, "GPU 온도만 켜면 그것만 표시");

        var snapshot = new Snapshot
        {
            Readings = [new Reading(MetricId.Cpu, 12.4, null), new Reading(MetricId.CpuTemp, null, "센서 없음")],
        };
        Check(snapshot.Readings.Count == 2, "스냅샷 읽기 값 전달");
        Check(Thresholds.Classify(snapshot.Readings[0].Value!.Value, 70, 90) == Level.Normal, "실측값 분류 연동");

        report.AppendLine("[5] 값 표시 형식");
        Check(MetricCatalog.FormatValue(cpu, 12.4) == "12%", "12.4% -> \"12%\"");
        Check(MetricCatalog.FormatValue(cpuTemp, 45.6) == "46°C", "45.6도 -> \"46°C\"");
        Check(MetricCatalog.FormatValue(cpu, null) == "N/A", "값 없음 -> \"N/A\"");
        Check(MetricCatalog.FormatValue(cpu, 0) == "0%", "0 -> \"0%\"");

        report.AppendLine("[5b] 단계별 색상 끄기");
        var stepped = AppSettings.CreateDefault().For(MetricId.Cpu);
        stepped.Warn = 70;
        stepped.High = 90;
        Check(stepped.ResolveColor(95) == stepped.HighColor, "켜짐: 95% -> 위험 색");
        Check(stepped.ResolveColor(75) == stepped.WarnColor, "켜짐: 75% -> 주의 색");
        Check(stepped.ResolveColor(10) == stepped.NormalColor, "켜짐: 10% -> 정상 색");
        stepped.UseThresholdColors = false;
        Check(stepped.ResolveColor(95) == stepped.NormalColor, "꺼짐: 95% -> 정상 색");
        Check(stepped.ResolveColor(75) == stepped.NormalColor, "꺼짐: 75% -> 정상 색");
        Check(stepped.ResolveColor(0) == stepped.NormalColor, "꺼짐: 0% -> 정상 색");
        stepped.NormalColor = "#FF123456";
        Check(stepped.ResolveColor(99) == "#FF123456", "꺼짐: 사용자 지정 정상 색을 그대로 사용");
        stepped.UseThresholdColors = true;
        Check(stepped.ResolveColor(99) == stepped.HighColor, "다시 켜면 위험 색 복귀");

        report.AppendLine("[6] 설정 저장/불러오기 (원자적)");
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "TaskbarMonitorSelfCheck");
        var path = System.IO.Path.Combine(dir, "settings.json");
        try
        {
            if (System.IO.Directory.Exists(dir))
            {
                System.IO.Directory.Delete(dir, recursive: true);
            }

            var toSave = AppSettings.CreateDefault();
            toSave.FontSize = 21;
            toSave.FontFamily = "Malgun Gothic";
            toSave.Bold = true;
            toSave.Italic = true;
            toSave.For(MetricId.GpuTemp).Enabled = true;
            toSave.For(MetricId.GpuTemp).HighColor = "#FF00AAFF";
            toSave.For(MetricId.Cpu).Enabled = false;
            toSave.For(MetricId.Mem).UseThresholdColors = false;
            Check(AppSettings.Save(toSave, path, out var saveError), $"저장 성공 ({saveError ?? "오류 없음"})");
            Check(!System.IO.File.Exists(path + ".tmp"), "임시 파일이 남지 않음");

            var reloaded = AppSettings.Load(path, out var loadError);
            Check(loadError is null, "불러오기 오류 없음");
            Check(reloaded.FontSize == 21, "글꼴 크기 왕복 유지");
            Check(reloaded.FontFamily == "Malgun Gothic", "글꼴 종류 왕복 유지");
            Check(reloaded.Bold && reloaded.Italic, "글꼴 스타일 왕복 유지");
            Check(reloaded.For(MetricId.GpuTemp).Enabled, "지표 켜기 왕복 유지");
            Check(reloaded.For(MetricId.GpuTemp).HighColor == "#FF00AAFF", "색상 왕복 유지");
            Check(!reloaded.For(MetricId.Cpu).Enabled, "지표 끄기 왕복 유지");
            Check(!reloaded.For(MetricId.Mem).UseThresholdColors, "단계별 색상 끄기 왕복 유지");
            Check(reloaded.For(MetricId.Cpu).UseThresholdColors, "다른 지표의 단계별 색상은 켜진 채 유지");
            Check(MetricCatalog.Visible(reloaded).Count == 4, "끈 지표 1개 반영 -> 4개 표시");

            Check(AppSettings.Save(toSave, path, out _), "두 번째 저장(File.Replace) 성공");
            Check(!System.IO.File.Exists(path + ".tmp"), "두 번째 저장도 임시 파일 없음");

            System.IO.File.WriteAllText(path, "{ this is not json");
            _ = AppSettings.Load(path, out var brokenError);
            Check(brokenError is not null, "깨진 파일에서 오류 보고 후 기본값");
        }
        finally
        {
            try
            {
                if (System.IO.Directory.Exists(dir))
                {
                    System.IO.Directory.Delete(dir, recursive: true);
                }
            }
            catch (System.IO.IOException)
            {
            }
        }

        report.AppendLine("[7] 센서 수명주기");
        Check(MonitorService.RetryDelay(0) == TimeSpan.Zero, "실패 0회 -> 재시도 지연 없음");
        Check(MonitorService.RetryDelay(1) == TimeSpan.FromSeconds(5), "실패 1회 -> 5초 후 재시도");
        Check(MonitorService.RetryDelay(2) == TimeSpan.FromSeconds(15), "실패 2회 -> 15초");
        Check(MonitorService.RetryDelay(3) == TimeSpan.FromSeconds(60), "실패 3회 -> 60초");
        Check(MonitorService.RetryDelay(4) == TimeSpan.FromSeconds(300), "실패 4회 -> 300초");
        Check(MonitorService.RetryDelay(50) == TimeSpan.FromSeconds(300), "반복 실패 -> 상한 300초 유지");
        var backoff = Enumerable.Range(1, 12).Select(MonitorService.RetryDelay).ToArray();
        Check(backoff.Zip(backoff.Skip(1)).All(p => p.Second >= p.First), "재시도 지연은 단조 증가");
        Check(backoff.All(d => d > TimeSpan.FromSeconds(1)), "재시도 지연은 폴링 주기(1초)보다 길다");

        var idle = AppSettings.CreateDefault();
        foreach (var def in MetricCatalog.All)
        {
            idle.For(def.Id).Enabled = false;
        }

        var lifecycle = new MonitorService();
        var disposeThrew = false;
        try
        {
            lifecycle.Dispose();
            lifecycle.Dispose();
        }
        catch (Exception)
        {
            disposeThrew = true;
        }

        Check(!disposeThrew, "Dispose를 두 번 호출해도 예외 없음");

        var afterDispose = lifecycle.Sample(idle);
        Check(afterDispose.Readings.Count == MetricCatalog.All.Length, "Dispose 후 Sample도 5개 읽기를 반환");
        Check(afterDispose.Readings.All(r => r.Value is null), "Dispose 후 Sample은 하드웨어를 읽지 않음");

        // Dispose racing an in-flight Sample must be serialised, not throw.
        var racing = new MonitorService();
        var sampleErrors = new List<Exception>();
        var worker = Task.Run(() =>
        {
            for (var i = 0; i < 300; i++)
            {
                try
                {
                    racing.Sample(idle);
                }
                catch (Exception ex)
                {
                    sampleErrors.Add(ex);
                }
            }
        });
        Thread.Sleep(1);
        racing.Dispose();
        worker.GetAwaiter().GetResult();
        Check(sampleErrors.Count == 0, $"Sample/Dispose 동시 실행 예외 {sampleErrors.Count}건");

        report.AppendLine("[8] 작업 표시줄 배치 계산");
        var bar = new Rect(0, 0, 3840, 48);
        var centreAligned = TaskbarLayout.Compute(bar, [(1611, 2096), (3550, 3840)], 300, 29);
        Check(centreAligned.Fits, "가운데 정렬 작업 표시줄의 빈 왼쪽 영역에 맞음");
        Check(Math.Abs(centreAligned.Bounds.Left - TaskbarLayout.Margin) < 0.01, "가장 왼쪽 빈 간격을 선택");
        Check(Math.Abs(centreAligned.Bounds.Top - (48 - 29) / 2.0) < 0.01, "작업 표시줄 높이에 세로 가운데 정렬");
        Check(Math.Abs(centreAligned.Bounds.Width - 300) < 0.01, "맞을 때는 요청 폭 유지");
        Check(centreAligned.Constraint is null, "맞으면 제약 없음");

        var leftAligned = TaskbarLayout.Compute(bar, [(0, 200), (200, 900), (3550, 3840)], 300, 29);
        Check(leftAligned.Fits, "왼쪽 정렬 작업 표시줄에서도 맞음");
        Check(Math.Abs(leftAligned.Bounds.Left - (900 + TaskbarLayout.Margin)) < 0.01, "시작/작업 목록 뒤 첫 빈 간격 사용");

        var tooWide = TaskbarLayout.Compute(new Rect(0, 0, 500, 48), [(200, 300)], 400, 29);
        Check(!tooWide.FitsWidth, "빈 공간보다 넓으면 맞지 않음으로 보고");
        Check(Math.Abs(tooWide.Bounds.Left - TaskbarLayout.Margin) < 0.01, "같은 폭이면 왼쪽 간격 선택");
        Check(Math.Abs(tooWide.Bounds.Width - (200 - 2 * TaskbarLayout.Margin)) < 0.01, "가장 넓은 간격 폭으로 제한");
        Check(tooWide.Bounds.Left >= 0 && tooWide.Bounds.Right <= 500, "폭이 넘쳐도 작업 표시줄 밖으로 나가지 않음");
        Check(tooWide.Constraint is not null, "맞지 않으면 제약 메시지 제공");

        var tooTall = TaskbarLayout.Compute(bar, [], 300, 120);
        Check(!tooTall.FitsHeight, "글꼴이 작업 표시줄 높이보다 크면 초과로 보고");
        Check(Math.Abs(tooTall.Bounds.Height - (48 - 2 * TaskbarLayout.Margin)) < 0.01, "높이는 작업 표시줄 안으로 제한");
        Check(tooTall.Bounds.Top >= 0 && tooTall.Bounds.Bottom <= 48, "높이가 넘쳐도 데스크톱으로 흘러나가지 않음");
        Check(tooTall.Constraint is not null, "높이 초과 시 제약 메시지 제공");

        var merged = TaskbarLayout.Compute(new Rect(0, 0, 1000, 48), [(200, 400), (350, 600)], 300, 20);
        Check(Math.Abs(merged.Bounds.Left - (600 + TaskbarLayout.Margin)) < 0.01, "겹치는 점유 구간은 병합");

        var kept = TaskbarLayout.Compute(bar, [], 300, 29, keep: new Rect(1000, 9, 300, 29));
        Check(Math.Abs(kept.Bounds.Left - 1000) < 0.01, "지금 자리가 빈 간격이면 그대로 유지");
        Check(Math.Abs(kept.Bounds.Top - 9.5) < 0.01, "유지해도 세로는 작업 표시줄 높이에 맞춤");

        var moved = TaskbarLayout.Compute(bar, [(900, 1400)], 300, 29, keep: new Rect(1000, 9, 300, 29));
        Check(Math.Abs(moved.Bounds.Left - TaskbarLayout.Margin) < 0.01, "새 점유 창이 자리를 침범하면 다시 계산");

        var resized = TaskbarLayout.Compute(bar, [], 400, 29, keep: new Rect(1000, 9, 300, 29));
        Check(Math.Abs(resized.Bounds.Width - 400) < 0.01, "요청 폭이 커지면 유지하지 않고 다시 계산");

        var outside = TaskbarLayout.Compute(bar, [], 300, 29, keep: new Rect(-50, 9, 300, 29));
        Check(Math.Abs(outside.Bounds.Left - TaskbarLayout.Margin) < 0.01, "작업 표시줄 밖이던 자리는 다시 계산");

        var empty = TaskbarLayout.Compute(new Rect(0, 0, 400, 48), [], 200, 20);
        Check(empty.Fits && Math.Abs(empty.Bounds.Left - TaskbarLayout.Margin) < 0.01, "점유 창이 없으면 왼쪽 여백부터");

        report.AppendLine("[9] 단일 인스턴스 보장");
        Check(SingleInstance.MutexName.StartsWith(@"Local\", StringComparison.Ordinal), "뮤텍스 이름이 세션 범위(Local\\)");
        Check(SingleInstance.DuplicateMessage == "이미 앱이 작동중입니다", "중복 실행 안내 문구가 정확함");
        var probeName = @"Local\TaskbarMonitor.SelfCheck." + Guid.NewGuid().ToString("N");
        var firstOwned = SingleInstance.TryAcquire(probeName, out var firstGuard);
        var secondOwned = SingleInstance.TryAcquire(probeName, out var secondGuard);
        Check(firstOwned && !secondOwned, "두 번째 인스턴스는 중복으로 거부됨");
        secondGuard?.Dispose();
        firstGuard?.Dispose();
        var thirdOwned = SingleInstance.TryAcquire(probeName, out var thirdGuard);
        Check(thirdOwned, "소유 인스턴스가 닫히면 다시 획득 가능");
        thirdGuard?.Dispose();

        // A higher-privileged instance can own the name with an ACL we cannot open.
        // That must read as a duplicate, not as an unhandled exception.
        var deniedName = @"Local\TaskbarMonitor.SelfCheck.Deny." + Guid.NewGuid().ToString("N");
        var deniedThrew = false;
        var deniedAcquired = false;
        Mutex? deniedOwner = null;
        try
        {
            deniedOwner = new Mutex(initiallyOwned: false, deniedName, out _);
            var security = new MutexSecurity();
            security.AddAccessRule(new MutexAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                MutexRights.FullControl,
                AccessControlType.Deny));
            deniedOwner.SetAccessControl(security);

            try
            {
                deniedAcquired = SingleInstance.TryAcquire(deniedName, out var deniedGuard);
                deniedGuard?.Dispose();
            }
            catch (UnauthorizedAccessException)
            {
                deniedThrew = true;
            }
        }
        finally
        {
            deniedOwner?.Dispose();
        }

        Check(!deniedThrew && !deniedAcquired, "접근이 거부된 이름도 예외 없이 중복으로 처리");

        report.AppendLine("[10] Windows 로그인 자동 실행 (작업 스케줄러)");
        var spaced = @"C:\Program Files\Taskbar Monitor\TaskbarMonitor.exe";
        var userId = AutoStart.CurrentUserId();

        // Pure definition checks: nothing is registered for these.
        var definition = AutoStart.BuildXml(spaced, userId);
        Check(definition.Contains("<LogonTrigger>"), "로그온 트리거를 정의");
        Check(definition.Contains($"<UserId>{userId}</UserId>"), $"현재 사용자로 실행 ({userId})");
        Check(definition.Contains("<LogonType>InteractiveToken</LogonType>"), "암호 없이 대화형 토큰으로 실행");
        Check(definition.Contains("<RunLevel>HighestAvailable</RunLevel>"), "가장 높은 권한으로 실행");
        Check(definition.Contains($"<Command>{spaced}</Command>"), "작업 동작이 등록 경로를 그대로 사용");
        Check(definition.Contains(@"<WorkingDirectory>C:\Program Files\Taskbar Monitor</WorkingDirectory>"), "작업 디렉터리를 실행 파일 폴더로 지정");
        Check(definition.Contains("<StartWhenAvailable>true</StartWhenAvailable>"), "누락된 시작을 가능한 시점에 보강 실행");
        Check(definition.Contains("<RestartOnFailure>"), "실패 시 재시작 정책 포함");
        Check(definition.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>"), "실행 시간 제한 없음(기본 72시간에 종료되지 않음)");
        Check(AutoStart.BuildXml(@"C:\a&b\TaskbarMonitor.exe", userId)
            .Contains("<Command>C:\\a&amp;b\\TaskbarMonitor.exe</Command>"), "경로의 XML 특수 문자를 이스케이프");

        var exePath = AutoStart.ExecutablePath();
        Check(Path.IsPathRooted(exePath), $"등록 경로는 절대 경로 ({exePath})");
        Check(Path.GetExtension(exePath).Equals(".exe", StringComparison.OrdinalIgnoreCase), "실행 파일(.exe)을 등록");
        Check(File.Exists(exePath), $"등록 경로의 파일이 실제로 존재 ({exePath})");
        Check(!Path.GetFileNameWithoutExtension(exePath).Equals("dotnet", StringComparison.OrdinalIgnoreCase), "dotnet 호스트가 아닌 앱 호스트를 등록");

        // `dotnet TaskbarMonitor.dll` must never be registered: the task would start the host.
        var dotnetPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        var hostFallback = AutoStart.ExecutablePath(dotnetPath, AppContext.BaseDirectory);
        Check(hostFallback == Path.Combine(AppContext.BaseDirectory, "TaskbarMonitor.exe"), "dotnet 호스트 실행 시 앱 호스트로 대체");
        Check(Path.IsPathRooted(hostFallback), "대체 경로도 절대 경로");
        var absentHost = AutoStart.ExecutablePath(dotnetPath, @"C:\no-such-directory");
        Check(!Path.GetFileNameWithoutExtension(absentHost).Equals("dotnet", StringComparison.OrdinalIgnoreCase), "앱 호스트가 없어도 dotnet 호스트로 되돌아가지 않음");

        // The real task name is only read here; the round trip runs under an isolated name.
        var realBefore = AutoStart.IsRegistered(out _);

        const string probeTask = "TaskbarMonitorSelfCheck";
        try
        {
            AutoStart.Apply(probeTask, exePath, enabled: false, out _);
            Check(!AutoStart.TaskExists(probeTask), "검사용 작업은 처음에는 없음");

            // Registering something the task cannot start must fail loudly, not silently.
            Check(!AutoStart.Apply(probeTask, dotnetPath, enabled: true, out var dotnetError), "dotnet 호스트 경로는 등록 거부");
            Check(dotnetError is not null, $"거부 사유를 보고 ({dotnetError ?? "사유 없음"})");
            Check(!AutoStart.Apply(probeTask, absentHost, enabled: true, out var absentError), "없는 실행 파일은 등록 거부");
            Check(absentError is not null, $"없는 파일 거부 사유를 보고 ({absentError ?? "사유 없음"})");
            Check(!AutoStart.TaskExists(probeTask), "거부된 등록은 작업으로 남지 않음");

            if (!AutoStart.Apply(probeTask, exePath, enabled: true, out var onError))
            {
                // A denied write means this check did not run elevated; report it, never bypass it.
                Check(false, $"검사용 작업 등록 실패 ({onError ?? "사유 없음"}) - 관리자 권한으로 다시 실행해야 함");
            }
            else
            {
                Check(AutoStart.TaskExists(probeTask), "켠 뒤 작업이 있음으로 보고");
                Check(AutoStart.IsRegistered(probeTask, out _), "IsRegistered도 켜짐으로 보고");

                var stored = AutoStart.QueryXml(probeTask, out var queryError);
                Check(stored is not null, $"등록된 작업 정의를 읽음 ({queryError ?? "오류 없음"})");
                Check(stored is not null && stored.Contains($"<Command>{exePath}</Command>"), "작업 동작 경로가 실제 exe와 일치");
                Check(stored is not null && stored.Contains("<RunLevel>HighestAvailable</RunLevel>"), "등록된 작업이 가장 높은 권한");
                Check(stored is not null && stored.Contains("<LogonType>InteractiveToken</LogonType>"), "등록된 작업이 대화형 토큰");
                Check(stored is not null && stored.Contains("<LogonTrigger>"), "등록된 작업이 로그온 트리거를 가짐");
                Check(stored is not null && stored.Contains($"<UserId>{userId}</UserId>"), "등록된 작업이 현재 사용자로 실행");

                Check(AutoStart.Apply(probeTask, exePath, enabled: true, out _), "같은 값으로 다시 켜도 성공(멱등)");
                Check(AutoStart.Apply(probeTask, exePath, enabled: false, out var offError), $"끄기 성공 ({offError ?? "오류 없음"})");
                Check(!AutoStart.TaskExists(probeTask), "끈 뒤 작업이 없음으로 보고");
                Check(AutoStart.Apply(probeTask, absentHost, enabled: false, out _), "없는 경로라도 끄기는 성공");
            }
        }
        finally
        {
            // Only the probe name is ever deleted; the user's own task is untouched.
            AutoStart.Apply(probeTask, exePath, enabled: false, out _);
        }

        Check(AutoStart.IsRegistered(out _) == realBefore, "검사가 실제 자동 실행 상태를 바꾸지 않음");
        Check(!AutoStart.TaskExists(AutoStart.TaskName) || realBefore, "실제 작업 존재 여부와 보고가 일치");

        // The definition goes to the Task Scheduler service in-process, so registering never
        // creates a file. A leftover here would mean the swap window between our write and the
        // elevated read came back with it.
        report.AppendLine("[10b] 작업 정의가 디스크에 남지 않음");
        var leftover = Directory.GetFiles(Path.GetTempPath(), "TaskbarMonitor-*.xml");
        Check(leftover.Length == 0, $"정의 임시 파일을 만들지 않음 ({leftover.Length}개)");
        foreach (var remaining in leftover)
        {
            report.AppendLine($"       남은 파일: {remaining}");
        }

        // Bounded UI smoke: build the real settings window and read the new control back.
        // It is never shown, so no window appears and no registry write happens. A running
        // instance holds the single-instance mutex, so this is the only smoke available here.
        try
        {
            // Never the real settings file: the smoke only builds the window, and a
            // Save from it must not touch the user's JSON.
            var smokePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "TaskbarMonitorSelfCheck", "ui-smoke.json");
            var settingsWindow = new SettingsWindow(AppSettings.CreateDefault(), _ => { }, smokePath);
            Check(settingsWindow.StartWithWindowsBox.Content as string == "Windows 로그인 시 자동 실행", "설정 창 체크박스 문구가 계약과 일치");
            Check(settingsWindow.StartWithWindowsBox.IsChecked == realBefore, "체크박스 초기값이 레지스트리 실제 상태를 반영");
            Check(settingsWindow.FontButton.Content as string == AppSettings.DefaultFontFamily, "설정 창 글꼴 버튼이 현재 글꼴을 표시");
            Check(settingsWindow.FontStyleValue.Text == "보통", "설정 창 글꼴 스타일 표시가 기본 스타일(보통)");

            // Reading the size forces the XAML pack URI to decode; a missing icon resource throws.
            var windowIcon = settingsWindow.Icon;
            Check(windowIcon is { Width: > 0, Height: > 0 }, $"설정 창 아이콘 리소스 로드 ({windowIcon?.Width:0}x{windowIcon?.Height:0})");
        }
        catch (Exception ex)
        {
            Check(false, $"설정 창 생성 실패 ({ex.GetType().Name}: {ex.Message})");
        }

        // Bounded overlay-layout smoke: build the real MainWindow, which lays out the
        // metric grid in its constructor. It is never shown, so no window appears and no
        // placement runs; the grid is read straight back.
        report.AppendLine("[11] 오버레이 레이아웃 (3열 x 2행)");
        try
        {
            var overlay = new MainWindow(AppSettings.CreateDefault());
            var panel = overlay.MetricsPanel;

            Check(panel.ColumnDefinitions.Count == 3, $"열 3개 (실제 {panel.ColumnDefinitions.Count})");
            Check(panel.RowDefinitions.Count == 2, $"행 2개 (실제 {panel.RowDefinitions.Count})");

            var cells = new Dictionary<MetricId, (int Column, int Row)>();
            foreach (var child in panel.Children.OfType<FrameworkElement>())
            {
                var id = AutomationProperties.GetAutomationId(child);
                if (id.StartsWith("Metric_", StringComparison.Ordinal)
                    && Enum.TryParse<MetricId>(id["Metric_".Length..], out var metric))
                {
                    cells[metric] = (Grid.GetColumn(child), Grid.GetRow(child));
                }
            }

            Check(cells.TryGetValue(MetricId.Cpu, out var cpuCell) && cpuCell == (0, 0), "CPU 사용률은 (0,0)");
            Check(cells.TryGetValue(MetricId.CpuTemp, out var cpuTempCell) && cpuTempCell == (0, 1),
                "CPU 온도는 사용률과 같은 열, 아래 행 (0,1) - 열 폭 공유");
            Check(cells.TryGetValue(MetricId.Gpu, out var gpuCell) && gpuCell == (1, 0), "GPU 사용률은 (1,0)");
            Check(cells.TryGetValue(MetricId.GpuTemp, out var gpuTempCell) && gpuTempCell == (1, 1),
                "GPU 온도는 사용률과 같은 열, 아래 행 (1,1) - 열 폭 공유");
            Check(cells.TryGetValue(MetricId.Mem, out var memCell) && memCell == (2, 0), "RAM은 (2,0)에 한 행만 차지");
            Check(cells.Count == 5 && !cells.Values.Any(c => c == (2, 1)), "RAM 아래 (2,1)은 비어 있음");

            var labels = panel.Children.OfType<StackPanel>()
                .SelectMany(c => c.Children.OfType<GdiText>())
                .Select(t => t.Text)
                .ToArray();
            Check(!labels.Any(t => t.Contains("온도", StringComparison.Ordinal)), "오버레이 라벨에 '온도' 표기 없음");
            Check(labels.Contains("CPU") && labels.Contains("GPU") && labels.Contains("RAM"),
                "라벨은 CPU/GPU/RAM만 사용");
            Check(MetricCatalog.FormatValue(MetricCatalog.Get(MetricId.CpuTemp), 45.6) == "46°C",
                "온도 값은 °C 단위를 유지");

            // A metric that is off must leave its cell empty, not move the others.
            var sparse = AppSettings.CreateDefault();
            foreach (var def in MetricCatalog.All)
            {
                sparse.For(def.Id).Enabled = def.Id == MetricId.Gpu;
            }

            var sparsePanel = new MainWindow(sparse).MetricsPanel;
            Check(sparsePanel.ColumnDefinitions.Count == 3 && sparsePanel.RowDefinitions.Count == 2,
                "지표를 꺼도 3열 x 2행 유지");
            var sparseCells = sparsePanel.Children.OfType<FrameworkElement>()
                .Select(c => (Id: AutomationProperties.GetAutomationId(c), Column: Grid.GetColumn(c), Row: Grid.GetRow(c)))
                .Where(c => c.Id.StartsWith("Metric_", StringComparison.Ordinal))
                .ToArray();
            Check(sparseCells.Length == 1 && sparseCells[0].Id == "Metric_Gpu"
                && sparseCells[0].Column == 1 && sparseCells[0].Row == 0,
                "GPU만 켜면 GPU 셀 하나만 (1,0)에 남고 나머지는 빈 칸");

            // The font settings must reach the overlay's own GDI-rendered text, not just be stored.
            var defaultText = panel.Children.OfType<StackPanel>()
                .SelectMany(c => c.Children.OfType<GdiText>())
                .FirstOrDefault();
            Check(defaultText is not null
                && defaultText.Family == AppSettings.DefaultFontFamily
                && defaultText.FontStyle == System.Drawing.FontStyle.Regular
                && Math.Abs(defaultText.PointSize - AppSettings.DefaultFontPt) < 0.01,
                $"기본 글꼴 {AppSettings.DefaultFontFamily} / 보통 / {AppSettings.DefaultFontPt}pt가 오버레이 텍스트에 적용");

            var styled = AppSettings.CreateDefault();
            styled.FontFamily = "Malgun Gothic";
            styled.Bold = true;
            styled.Italic = true;
            var styledText = new MainWindow(styled).MetricsPanel.Children.OfType<StackPanel>()
                .SelectMany(c => c.Children.OfType<GdiText>())
                .FirstOrDefault();
            Check(styledText is { Family: "Malgun Gothic" }
                && (styledText.FontStyle & System.Drawing.FontStyle.Bold) != 0
                && (styledText.FontStyle & System.Drawing.FontStyle.Italic) != 0,
                "지정한 글꼴 종류/스타일이 오버레이 텍스트에 적용");
        }
        catch (Exception ex)
        {
            Check(false, $"오버레이 레이아웃 확인 실패 ({ex.GetType().Name}: {ex.Message})");
        }

        report.AppendLine("[12] 글꼴 스타일/우클릭 메뉴 패리티");
        var fontTestDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "TaskbarMonitorFontCheck");
        var fontTestPath = System.IO.Path.Combine(fontTestDir, "settings.json");
        try
        {
            if (System.IO.Directory.Exists(fontTestDir))
            {
                System.IO.Directory.Delete(fontTestDir, recursive: true);
            }

            System.IO.Directory.CreateDirectory(fontTestDir);

            var fontSettings = AppSettings.CreateDefault();
            AppSettings.Save(fontSettings, fontTestPath, out _);

            var overlay = new MainWindow(fontSettings, fontTestPath);

            Check(overlay.appearance is not null && overlay.appearance.Header as string == "글꼴 설정", "우클릭 메뉴에 '글꼴 설정' 서브메뉴 존재");
            Check(overlay.bold is not null && overlay.bold.Header as string == "굵은 글씨" && overlay.bold.IsCheckable, "'굵은 글씨' 토글 메뉴 항목 존재 및 선택 가능");
            Check(overlay.fontSize is not null && overlay.fontSize.Header as string == "글자 크기", "'글자 크기' 서브메뉴 존재");
            Check(overlay.fontFamily is not null && overlay.fontFamily.Header as string == "폰트 선택", "'폰트 선택' 서브메뉴 존재");
            Check(overlay.restoreDefaults is not null && overlay.restoreDefaults.Header as string == "글꼴 기본값 복원", "'글꼴 기본값 복원' 메뉴 항목 존재");

            var sizeItems = overlay.fontSize?.Items.OfType<MenuItem>().ToList() ?? [];
            Check(sizeItems.Count == 7, $"글자 크기 항목 7개 (6~12pt, 실제 {sizeItems.Count}개)");
            Check(sizeItems.All(i => i.Tag is int s && s >= 6 && s <= 12), "글자 크기 항목의 Tag가 정수 6~12pt");
            var default8Item = sizeItems.FirstOrDefault(i => i.Tag is 8);
            Check(default8Item?.Header as string == "8pt (기본)", "8pt 항목은 '8pt (기본)' 표기");

            foreach (var sizeItem in sizeItems)
            {
                var targetSize = (int)sizeItem.Tag;
                overlay.SaveAppearance("FontSize", targetSize);
                Check(Math.Abs(overlay.Font.SizeInPoints - targetSize) < 0.1, $"{targetSize}pt 선택 적용 (Font.SizeInPoints == {targetSize})");
                Check(sizeItem.IsChecked, $"{targetSize}pt 메뉴 항목 체크 상태 활성화");
                Check(sizeItems.Where(i => (int)i.Tag != targetSize).All(i => !i.IsChecked), $"{targetSize}pt 선택 시 다른 글자 크기 항목은 체크 해제");
            }

            var familyItems = overlay.fontFamily?.Items.OfType<MenuItem>().ToList() ?? [];
            Check(familyItems.Count > 0, $"필터링된 설치 글꼴 목록 로드 ({familyItems.Count}개)");
            Check(familyItems.Any(i => string.Equals(i.Header as string, "Segoe UI", StringComparison.OrdinalIgnoreCase)), "기본 글꼴 Segoe UI 포함");
            Check(familyItems.Select(i => (string?)i.Header ?? "").SequenceEqual(familyItems.Select(i => (string?)i.Header ?? "").OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)), "글꼴 목록이 가나다/알파벳 순 정렬");

            var nonSegoe = familyItems.FirstOrDefault(i => !string.Equals(i.Header as string, "Segoe UI", StringComparison.OrdinalIgnoreCase));
            if (nonSegoe is not null)
            {
                var chosenFamily = (string)nonSegoe.Header;
                overlay.SaveAppearance("FontFamily", chosenFamily);
                Check(overlay.Font.Name == chosenFamily, $"글꼴 변경 적용 ({chosenFamily})");
                Check(nonSegoe.IsChecked, "선택한 글꼴 메뉴 항목 체크 상태 활성화");
            }

            overlay.SaveAppearance("Bold", 1);
            Check(overlay.Font.Bold && overlay.bold?.IsChecked == true, "굵은 글씨 켜기 적용");
            overlay.SaveAppearance("Bold", 0);
            Check(!overlay.Font.Bold && overlay.bold?.IsChecked == false, "굵은 글씨 끄기 적용");

            overlay.SaveAppearance("Bold", 1);
            overlay.SaveAppearance("FontSize", 11);
            if (nonSegoe is not null)
            {
                overlay.SaveAppearance("FontFamily", (string)nonSegoe.Header);
            }

            var reloadedSettings = AppSettings.Load(fontTestPath, out var reloadErr);
            Check(reloadErr is null, "저장된 설정 파일 읽기 성공");
            var reloadedOverlay = new MainWindow(reloadedSettings, fontTestPath);
            Check(reloadedOverlay.Font.Bold, "인스턴스 재생성 후 굵은 글씨 설정 복원 유지");
            Check(Math.Abs(reloadedOverlay.Font.SizeInPoints - 11) < 0.1, "인스턴스 재생성 후 11pt 크기 설정 복원 유지");
            if (nonSegoe is not null)
            {
                Check(reloadedOverlay.Font.Name == (string)nonSegoe.Header, "인스턴스 재생성 후 글꼴 종류 설정 복원 유지");
            }

            var cpuMetric = reloadedSettings.For(MetricId.Cpu);
            cpuMetric.NormalColor = "#FF336699";
            AppSettings.Save(reloadedSettings, fontTestPath, out _);

            reloadedOverlay.SaveAppearance(null, 0);
            Check(reloadedOverlay.Font.Name == "Segoe UI", "기본값 복원 후 Segoe UI 복귀");
            Check(Math.Abs(reloadedOverlay.Font.SizeInPoints - 8) < 0.1, "기본값 복원 후 8pt 복귀");
            Check(!reloadedOverlay.Font.Bold, "기본값 복원 후 보통 굵기 복귀");

            var preservedAfterRestore = AppSettings.Load(fontTestPath, out _);
            Check(preservedAfterRestore.For(MetricId.Cpu).NormalColor == "#FF336699", "글꼴 복원 시 색상 설정은 그대로 유지(요청 범위 외 보존)");

            preservedAfterRestore.FontFamily = "Missing test font family";
            preservedAfterRestore.FontSize = 1000;
            AppSettings.Save(preservedAfterRestore, fontTestPath, out _);

            reloadedOverlay.LoadAppearance();
            Check(reloadedOverlay.Font.Name == "Segoe UI", "존재하지 않는 폰트는 Segoe UI로 안전 폴백");
            Check(Math.Abs(reloadedOverlay.Font.SizeInPoints - 8) < 0.1, "유효 범위를 벗어난 글자 크기는 8pt로 안전 폴백");

            var liveForDialog = AppSettings.Load(fontTestPath, out _);
            var testDialog = new SettingsWindow(liveForDialog, _ => { }, fontTestPath);

            reloadedOverlay.SaveAppearance("FontSize", 9);
            reloadedOverlay.SaveAppearance("Bold", 1);
            testDialog.SyncFont(AppSettings.Load(fontTestPath, out _));

            var onSaveMethod = typeof(SettingsWindow).GetMethod("OnSave", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            onSaveMethod?.Invoke(testDialog, new object?[] { null, new RoutedEventArgs() });

            var checkAfterDialogSave = AppSettings.Load(fontTestPath, out _);
            Check(Math.Abs(AppSettings.DipToPoints(checkAfterDialogSave.FontSize) - 9) < 0.1, "설정 창 저장 시 우클릭으로 변경한 폰트 크기(9pt)를 덮어쓰지 않고 유지");
            Check(checkAfterDialogSave.Bold, "설정 창 저장 시 우클릭으로 변경한 굵은 글씨를 덮어쓰지 않고 유지");
        }
        catch (Exception ex)
        {
            Check(false, $"글꼴 패리티 확인 실패 ({ex.GetType().Name}: {ex.Message})");
        }
        finally
        {
            try
            {
                if (System.IO.Directory.Exists(fontTestDir))
                {
                    System.IO.Directory.Delete(fontTestDir, recursive: true);
                }
            }
            catch
            {
            }
        }

        // Parity is about the exact bytes drawn. The overlay renders through the reference's
        // own engine (GDI+ DrawString, AntiAliasGridFit, GenericTypographic); compare the
        // bitmap a real overlay element produces against an independent GDI+ render of the
        // same font/text, byte for byte over the whole Pbgra32 buffer, so RGB and
        // premultiplication errors cannot hide behind an alpha-only ink count.
        report.AppendLine("[13] 렌더링 패리티 (GDI+ 참조 vs 실제 오버레이 GdiText 비트맵, 바이트 동일)");
        try
        {
            const string sample = "CPU 100%";
            foreach (var pt in new[] { 8, 10, 12 })
            {
                var actual = OverlayBitmap(sample, AppSettings.DefaultFontFamily, pt);
                var reference = ReferenceBitmap(
                    sample, AppSettings.DefaultFontFamily, pt, actual.RenderScale, actual.Bitmap.PixelWidth, actual.Bitmap.PixelHeight);
                Check(SameBytes(actual.Bitmap, reference),
                    $"{pt}pt RGBA 버퍼 완전 동일 ({actual.Bitmap.PixelWidth}x{actual.Bitmap.PixelHeight}px, DPI {actual.RenderScale * 96:0})");
            }

            // DPI scale consistency at 96/120/144: the renderer at each scale must be
            // byte-identical to an independent GDI+ render at that same resolution.
            foreach (var scale in new[] { 1.0, 1.25, 1.5 })
            {
                var overlay = GdiTextRenderer.Render(sample, AppSettings.DefaultFontFamily, 10, System.Drawing.FontStyle.Regular, Colors.White, scale);
                var reference = ReferenceBitmap(sample, AppSettings.DefaultFontFamily, 10, scale, overlay.PixelWidth, overlay.PixelHeight);
                Check(SameBytes(overlay, reference),
                    $"DPI {scale * 96:0} 렌더 동일 ({overlay.PixelWidth}x{overlay.PixelHeight}px)");
            }

            Check(Math.Abs(AppSettings.PointsToDip(10) - 13.3333) < 0.001,
                $"10pt -> {AppSettings.PointsToDip(10):0.####} DIP (DIP 값을 pt로 그대로 쓰지 않음)");

            // A constrained arrange must clip, not scale: stretching the bitmap would change
            // the glyph size away from the configured point size.
            var element = OverlayElement(sample, AppSettings.DefaultFontFamily, 10);
            var nativeInk = InkBounds(element.RenderedBitmap!).Width;
            element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var native = element.DesiredSize;
            element.Arrange(new Rect(0, 0, native.Width * 2, native.Height * 2));
            element.UpdateLayout();
            var stretched = new RenderTargetBitmap(
                Math.Max(1, (int)Math.Ceiling(native.Width * 2)),
                Math.Max(1, (int)Math.Ceiling(native.Height * 2)),
                96, 96, PixelFormats.Pbgra32);
            stretched.Render(element);
            Check(InkBounds(stretched).Width == nativeInk,
                $"2배 arrange에서도 글리프가 늘어나지 않음 (잉크 폭 {nativeInk}px 유지)");

            // Replacing a TextBlock must not drop the automation text a screen reader reads.
            Check(AutomationProperties.GetName(element) == sample, "GdiText가 텍스트를 자동화 이름으로 노출");
            var peer = UIElementAutomationPeer.CreatePeerForElement(element);
            Check(peer is not null && peer.GetName() == sample,
                $"GdiText 접근성 피어가 텍스트를 보고 ({(peer?.GetName() ?? "peer 없음")})");

            // A DPI change must drop the cached bitmap so it is re-rendered at the new scale,
            // instead of keeping pixels rasterised at the old one.
            var dpiHook = typeof(GdiText).GetMethod(
                "OnDpiChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (dpiHook is not null)
            {
                var before = element.RenderedBitmap;
                dpiHook.Invoke(element, new object[] { new DpiScale(1, 1), new DpiScale(1.25, 1.25) });
                element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Check(element.RenderedBitmap is { } after && !ReferenceEquals(before, after),
                    "DPI 변경 시 캐시 비트맵을 버리고 다시 그림");
            }

            // The WPF visual tree must actually paint those GDI bitmaps, not just build them.
            var paintSettings = AppSettings.CreateDefault();
            paintSettings.FontSize = AppSettings.PointsToDip(10);
            var panel = new MainWindow(paintSettings).MetricsPanel;
            panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            panel.Arrange(new Rect(panel.DesiredSize));
            panel.UpdateLayout();
            var painted = new RenderTargetBitmap(
                Math.Max(1, (int)Math.Ceiling(panel.ActualWidth)),
                Math.Max(1, (int)Math.Ceiling(panel.ActualHeight)),
                96, 96, PixelFormats.Pbgra32);
            painted.Render(panel);
            var paintedInk = InkBounds(painted).Pixels;
            Check(paintedInk > 0, $"오버레이 비주얼 트리가 GDI 텍스트를 실제로 그림 (잉크 {paintedInk}px)");

            // The reference app's own configuration: D2CodingLigature Nerd Font Mono, 10pt,
            // Regular. A family the engine cannot resolve would fall back and re-break parity.
            const string referenceFamily = "D2CodingLigature Nerd Font Mono";
            if (AppSettings.GetFilteredFontFamilies().Contains(referenceFamily, StringComparer.OrdinalIgnoreCase))
            {
                var actual = OverlayBitmap(sample, referenceFamily, 10);
                var reference = ReferenceBitmap(
                    sample, referenceFamily, 10, actual.RenderScale, actual.Bitmap.PixelWidth, actual.Bitmap.PixelHeight);
                Check(SameBytes(actual.Bitmap, reference),
                    $"참조 설정({referenceFamily} 10pt) RGBA 버퍼 동일 ({actual.Bitmap.PixelWidth}x{actual.Bitmap.PixelHeight}px)");
            }
            else
            {
                report.AppendLine($"  --   참조 글꼴 {referenceFamily} 미설치: 참조 설정 렌더 확인 생략");
            }
        }
        catch (Exception ex)
        {
            Check(false, $"렌더링 패리티 확인 실패 ({ex.GetType().Name}: {ex.Message})");
        }

        report.AppendLine("[14] 우클릭 메뉴 색상이 시스템 테마를 따름");
        try
        {
            var wasDark = SystemTheme.IsDark;

            // The menu is rebuilt per palette because a ContextMenu resolves its style once it
            // is in a tree, which is also how the app gets it: SystemTheme.Initialize runs
            // before the window is created.
            foreach (var dark in new[] { false, true })
            {
                SystemTheme.Apply(dark);
                var expected = dark && !SystemParameters.HighContrast;
                Check(SystemTheme.IsDark == expected, $"{(dark ? "어두운" : "밝은")} 팔레트 적용 (IsDark == {expected})");

                var menu = new MainWindow(AppSettings.CreateDefault(), fontTestPath).OverlayContextMenu;
                var surface = ((SolidColorBrush)SystemTheme.Brush("MenuSurface")).Color;
                var foreground = ((SolidColorBrush)SystemTheme.Brush("MenuForeground")).Color;

                Check(menu.Background is SolidColorBrush applied && applied.Color == surface,
                    $"{(dark ? "어두운" : "밝은")} 팔레트가 ContextMenu 배경에 반영 ({Describe(menu.Background)})");
                Check(menu.Foreground is SolidColorBrush text && text.Color == foreground,
                    $"{(dark ? "어두운" : "밝은")} 팔레트가 ContextMenu 글자색에 반영 ({Describe(menu.Foreground)})");

                var ratio = Contrast(surface, foreground);
                Check(ratio >= 4.5, $"{(dark ? "어두운" : "밝은")} 팔레트 글자 대비 {ratio:0.0}:1 (WCAG AA 4.5:1 이상)");

                var hoverRatio = Contrast(surface, ((SolidColorBrush)SystemTheme.Brush("MenuHighlight")).Color);
                Check(hoverRatio >= 1.1, $"{(dark ? "어두운" : "밝은")} 팔레트 강조 행이 배경과 구분됨 ({hoverRatio:0.00}:1)");

                // Every menu row inherits the palette, not only the popup surface.
                var rowColors = menu.Items.OfType<MenuItem>()
                    .Select(item => item.Foreground)
                    .OfType<SolidColorBrush>()
                    .Select(brush => brush.Color)
                    .Distinct()
                    .ToList();
                Check(rowColors.Count == 1 && rowColors[0] == foreground,
                    $"{(dark ? "어두운" : "밝은")} 모든 메뉴 항목이 같은 글자색 사용 ({rowColors.Count}종)");
            }

            // A theme switch repaints a menu that already exists: the menu is matched to the
            // palette when it opens, so a menu built before the switch cannot keep the old one.
            SystemTheme.Apply(false);
            var live = new MainWindow(AppSettings.CreateDefault(), fontTestPath).OverlayContextMenu;
            SystemTheme.ApplyTo(live);
            var lightSurface = ((SolidColorBrush)SystemTheme.Brush("MenuSurface")).Color;
            Check(live.Background is SolidColorBrush before && before.Color == lightSurface,
                $"테마 전환 전 메뉴가 밝은 팔레트 ({Describe(live.Background)})");

            SystemTheme.Apply(true);
            SystemTheme.ApplyTo(live);
            Check(live.Background is SolidColorBrush afterDark
                    && afterDark.Color == ((SolidColorBrush)SystemTheme.Brush("MenuSurface")).Color
                    && afterDark.Color != lightSurface,
                $"테마를 어둡게 바꾸면 이미 만들어진 메뉴도 다시 칠해짐 ({Describe(live.Background)})");
            Check(live.Foreground is SolidColorBrush liveText
                    && liveText.Color == ((SolidColorBrush)SystemTheme.Brush("MenuForeground")).Color,
                $"테마 전환 시 메뉴 글자색도 함께 갱신 ({Describe(live.Foreground)})");

            SystemTheme.Apply(wasDark);
        }
        catch (Exception ex)
        {
            Check(false, $"메뉴 테마 확인 실패 ({ex.GetType().Name}: {ex.Message})");
        }

        report.AppendLine();
        report.AppendLine(failures == 0
            ? $"결과: PASS ({CountChecks(report)}개 확인)"
            : $"결과: FAIL ({failures}건 실패)");
        return failures;
    }

    /// <summary>Brush colour as text, so a failed colour check reports what it actually saw.</summary>
    private static string Describe(Brush? brush) =>
        brush is SolidColorBrush solid ? solid.Color.ToString() : brush?.ToString() ?? "없음";

    /// <summary>WCAG 2.1 relative-luminance contrast ratio, used to prove the palette is readable.</summary>
    private static double Contrast(Color a, Color b)
    {
        static double Luminance(Color c)
        {
            static double Channel(byte value)
            {
                var v = value / 255.0;
                return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            }

            return (0.2126 * Channel(c.R)) + (0.7152 * Channel(c.G)) + (0.0722 * Channel(c.B));
        }

        var first = Luminance(a);
        var second = Luminance(b);
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
    }

    /// <summary>
    /// A text element built by a real overlay window, for the sample text. It comes from
    /// the shipping draw path, not a stand-in.
    /// </summary>
    private static GdiText OverlayElement(string text, string family, double pt)
    {
        var settings = AppSettings.CreateDefault();
        settings.FontFamily = family;
        settings.FontSize = AppSettings.PointsToDip(pt);
        var element = new MainWindow(settings).MetricsPanel.Children.OfType<StackPanel>()
            .SelectMany(c => c.Children.OfType<GdiText>())
            .First();
        element.Text = text;
        element.Color = Colors.White;
        return element;
    }

    private static (BitmapSource Bitmap, double RenderScale) OverlayBitmap(string text, string family, double pt)
    {
        var element = OverlayElement(text, family, pt);
        element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return (element.RenderedBitmap ?? throw new InvalidOperationException("GdiText가 비트맵을 만들지 않음"), element.RenderScale);
    }

    /// <summary>An independent GDI+ render of the same text into a same-size bitmap at the bitmap origin.</summary>
    private static BitmapSource ReferenceBitmap(string text, string family, double pt, double scale, int width, int height)
    {
        using var font = AppSettings.CreatePointFont(family, (float)pt, System.Drawing.FontStyle.Regular);
        using var bitmap = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        bitmap.SetResolution((float)(96.0 * scale), (float)(96.0 * scale));
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            graphics.Clear(System.Drawing.Color.Transparent);
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.White);
            graphics.DrawString(text, font, brush, System.Drawing.PointF.Empty, System.Drawing.StringFormat.GenericTypographic);
        }

        return GdiTextRenderer.ToBitmapSource(bitmap);
    }

    /// <summary>Whole-buffer Pbgra32 equality (copies both to BGRA byte arrays).</summary>
    private static bool SameBytes(BitmapSource a, BitmapSource b)
    {
        if (a.PixelWidth != b.PixelWidth || a.PixelHeight != b.PixelHeight)
        {
            return false;
        }

        var length = a.PixelWidth * a.PixelHeight * 4;
        var left = new byte[length];
        var right = new byte[length];
        a.CopyPixels(left, a.PixelWidth * 4, 0);
        b.CopyPixels(right, b.PixelWidth * 4, 0);
        return left.AsSpan().SequenceEqual(right);
    }

    /// <summary>Ink bounding box and ink pixel count of a rendered bitmap (any non-zero alpha).</summary>
    private static (int Width, int Height, int Pixels) InkBounds(BitmapSource source)
    {
        var stride = source.PixelWidth * 4;
        var pixels = new byte[stride * source.PixelHeight];
        source.CopyPixels(pixels, stride, 0);
        return InkOf(source.PixelWidth, source.PixelHeight, (x, y) => pixels[(y * stride) + (x * 4) + 3] > 0);
    }

    private static (int Width, int Height, int Pixels) InkOf(int width, int height, Func<int, int, bool> isInk)
    {
        int left = width, top = height, right = -1, bottom = -1, count = 0;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                if (!isInk(x, y))
                {
                    continue;
                }

                count++;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x);
                bottom = Math.Max(bottom, y);
            }
        }

        return count == 0 ? (0, 0, 0) : (right - left + 1, bottom - top + 1, count);
    }

    private static int CountChecks(StringBuilder report) =>
        report.ToString().Split('\n').Count(l => l.StartsWith("  ok", StringComparison.Ordinal));

    private static int Diagnose(StringBuilder report)
    {
        report.AppendLine("TaskbarMonitor 진단 (--diagnose)");
        report.AppendLine($"  관리자 권한: {(IsElevated() ? "예" : "아니오 (드라이버 기반 센서는 제한될 수 있음)")}");
        report.AppendLine($"  지표 기본 설정: CPU/RAM/GPU 켜짐, 온도 켜짐 (진단용)");
        report.AppendLine();

        var settings = AppSettings.CreateDefault();
        foreach (var def in MetricCatalog.All)
        {
            settings.For(def.Id).Enabled = true;
        }

        var exitCode = 0;
        Snapshot? last = null;
        try
        {
            using var monitor = new MonitorService();
            for (var i = 1; i <= 3; i++)
            {
                var started = DateTime.UtcNow;
                var snapshot = monitor.Sample(settings);
                last = snapshot;
                var elapsed = (DateTime.UtcNow - started).TotalMilliseconds;

                report.AppendLine($"  샘플 {i} ({elapsed:0} ms)");
                foreach (var reading in snapshot.Readings)
                {
                    var def = MetricCatalog.Get(reading.Id);
                    var text = MetricCatalog.FormatValue(def, reading.Value);
                    report.AppendLine($"    {def.Label,-9} {(reading.Value is null ? "N/A" : text),-8} {reading.Error ?? "-"}");
                }

                if (i < 3)
                {
                    Thread.Sleep(1000);
                }
            }

            report.AppendLine();
            report.AppendLine($"  GPU: {last?.GpuName ?? "인식되지 않음"}");
            report.AppendLine($"  하드웨어 오류: {last?.HardwareError ?? "없음"}");

            // CPU/RAM come from Win32 and must always be readable; a failure here is a real regression.
            var native = last?.Readings.Where(r => r.Id is MetricId.Cpu or MetricId.Mem).ToArray() ?? [];
            var nativeOk = native.Length == 2 && native.All(r => r.Value is not null);
            report.AppendLine(nativeOk
                ? "  확인: CPU/RAM 값 수집 정상"
                : "  확인: FAIL - CPU/RAM 값 수집 실패");
            if (!nativeOk)
            {
                exitCode = 1;
            }
        }
        catch (Exception ex)
        {
            report.AppendLine($"  예외: {ex.GetType().Name}: {ex.Message}");
            exitCode = 1;
        }

        report.AppendLine();
        report.AppendLine("  오버레이 겹침 확인");
        var overlay = FindWindowW(null, "TaskbarMonitor");
        if (overlay == IntPtr.Zero || !IsWindowVisible(overlay))
        {
            report.AppendLine("    보이는 오버레이 창 없음 (건너뜀)");
        }
        else
        {
            GetWindowRect(overlay, out var rect);
            var buried = Taskbar.IsBuriedByTaskbar(overlay);
            report.AppendLine($"    창 사각형: {rect.Left},{rect.Top} {rect.Right},{rect.Bottom}");
            report.AppendLine(buried
                ? "    확인: FAIL - 작업 표시줄이 오버레이 위에 있어 전혀 보이지 않음"
                : "    확인: 작업 표시줄 위에 표시됨");
            if (buried)
            {
                exitCode = 1;
            }
        }

        report.AppendLine();
        report.AppendLine(exitCode == 0 ? "결과: 진단 완료 (센서 리소스 해제됨)" : "결과: 진단 실패");
        return exitCode;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }
}

/// <summary>A WinExe has no console; attach to the launching shell so --self-check can print.</summary>
internal static class ConsoleHost
{
    private const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    public static void Attach()
    {
        try
        {
            AttachConsole(AttachParentProcess);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }

        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
