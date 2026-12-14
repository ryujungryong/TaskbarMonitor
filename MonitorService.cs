using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;

namespace TaskbarMonitor;

public readonly record struct Reading(MetricId Id, double? Value, string? Error);

public sealed class Snapshot
{
    public IReadOnlyList<Reading> Readings { get; init; } = [];
    public string? HardwareError { get; init; }
    public string? GpuName { get; init; }
}

/// <summary>
/// Samples the five metrics. CPU and RAM use the Win32 API directly; temperature and
/// GPU values come from LibreHardwareMonitor. Sample and Dispose are serialised by a
/// gate, so Dispose waits for an in-flight sample instead of closing hardware under it.
/// </summary>
public sealed class MonitorService : IDisposable
{
    private const string NoAdminHint =
        "관리자 권한 또는 센서 드라이버가 필요할 수 있습니다. 관리자로 실행해 보세요.";

    /// <summary>How long <see cref="Dispose"/> gives an in-flight sample before leaving the hardware open.</summary>
    private static readonly TimeSpan DisposeWait = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan[] RetryBackoff =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(300),
    ];

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;

        public readonly ulong Value => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    private readonly object _gate = new();
    private readonly Dictionary<IHardware, string> _updateErrors = new();
    private readonly Dictionary<ISensor, IHardware> _sensorOwner = new();

    private volatile bool _disposed;
    private Computer? _computer;
    private (bool CpuTemp, bool Gpu)? _attemptedKey;
    private int _hardwareFailures;
    private DateTime _retryAfterUtc = DateTime.MinValue;
    private IHardware? _cpu;
    private IHardware? _gpu;
    private ISensor? _cpuTempSensor;
    private ISensor? _gpuTempSensor;
    private ISensor? _gpuLoadSensor;
    private string? _hardwareError;
    private string? _gpuName;

    private bool _cpuPrimed;
    private ulong _previousIdle;
    private ulong _previousKernel;
    private ulong _previousUser;

    public MonitorService()
    {
        _ = SampleCpu(); // prime the delta baseline so the first displayed value is real
    }

    /// <summary>Bounded exponential backoff for hardware init retries; grows, then caps.</summary>
    internal static TimeSpan RetryDelay(int failures) =>
        failures <= 0 ? TimeSpan.Zero : RetryBackoff[Math.Min(failures, RetryBackoff.Length) - 1];

    public Snapshot Sample(AppSettings settings)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return new Snapshot { Readings = MetricCatalog.All.Select(d => new Reading(d.Id, null, null)).ToArray() };
            }

            var needCpuTemp = settings.For(MetricId.CpuTemp).Enabled;
            var needGpu = settings.For(MetricId.Gpu).Enabled || settings.For(MetricId.GpuTemp).Enabled;

            EnsureHardware(needCpuTemp, needGpu);

            var readings = new List<Reading>(MetricCatalog.All.Length);
            foreach (var def in MetricCatalog.All)
            {
                if (!settings.For(def.Id).Enabled)
                {
                    readings.Add(new Reading(def.Id, null, null));
                    continue;
                }

                var (value, error) = def.Id switch
                {
                    MetricId.Cpu => SampleCpu(),
                    MetricId.Mem => SampleMemory(),
                    MetricId.CpuTemp => SampleSensor(_cpuTempSensor, needCpuTemp, "CPU 온도"),
                    MetricId.Gpu => SampleSensor(_gpuLoadSensor, needGpu, "GPU 사용률"),
                    MetricId.GpuTemp => SampleSensor(_gpuTempSensor, needGpu, "GPU 온도"),
                    _ => (null, (string?)null),
                };

                readings.Add(new Reading(def.Id, value, error));
            }

            return new Snapshot { Readings = readings, HardwareError = _hardwareError, GpuName = _gpuName };
        }
    }

    private (double? Value, string? Error) SampleCpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
        {
            return (null, "GetSystemTimes 호출에 실패했습니다.");
        }

        var idleNow = idle.Value;
        var kernelNow = kernel.Value;
        var userNow = user.Value;

        if (!_cpuPrimed)
        {
            _previousIdle = idleNow;
            _previousKernel = kernelNow;
            _previousUser = userNow;
            _cpuPrimed = true;
            return (null, null);
        }

        var idleDelta = idleNow - _previousIdle;
        var kernelDelta = kernelNow - _previousKernel;
        var userDelta = userNow - _previousUser;
        _previousIdle = idleNow;
        _previousKernel = kernelNow;
        _previousUser = userNow;

        // Kernel time includes idle time, so total = kernel + user.
        var total = kernelDelta + userDelta;
        if (total == 0)
        {
            return (null, "CPU 시간 변화가 없어 사용률을 계산할 수 없습니다.");
        }

        var busy = total > idleDelta ? total - idleDelta : 0;
        return (100.0 * busy / total, null);
    }

    private static (double? Value, string? Error) SampleMemory()
    {
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status))
        {
            return (null, "GlobalMemoryStatusEx 호출에 실패했습니다.");
        }

        return (status.MemoryLoad, null);
    }

    private (double? Value, string? Error) SampleSensor(ISensor? sensor, bool hardwareEnabled, string what)
    {
        if (!hardwareEnabled)
        {
            return (null, null);
        }

        if (_hardwareError is not null)
        {
            return (null, _hardwareError);
        }

        if (sensor is null)
        {
            return (null, $"{what} 센서를 찾을 수 없습니다. {NoAdminHint}");
        }

        // Transient per-hardware failure: reported now, cleared on the next successful update.
        if (_sensorOwner.TryGetValue(sensor, out var owner) && _updateErrors.TryGetValue(owner, out var updateError))
        {
            return (null, $"{what} 갱신에 실패했습니다: {updateError}");
        }

        var value = sensor.Value;
        return value is float f
            ? (f, null)
            : (null, $"{what} 값을 읽을 수 없습니다. {NoAdminHint}");
    }

    private void EnsureHardware(bool needCpuTemp, bool needGpu)
    {
        var key = (CpuTemp: needCpuTemp, Gpu: needGpu);

        if (_attemptedKey == key)
        {
            if (_hardwareError is null)
            {
                return; // already open and healthy
            }

            if (DateTime.UtcNow < _retryAfterUtc)
            {
                return; // failed recently: wait out the backoff instead of retrying every tick
            }
        }
        else
        {
            _hardwareFailures = 0; // a relevant settings change resets the backoff
        }

        CloseComputer();
        _attemptedKey = key;
        _hardwareError = null;

        if (!key.CpuTemp && !key.Gpu)
        {
            return;
        }

        var computer = new Computer
        {
            IsCpuEnabled = needCpuTemp,
            IsGpuEnabled = needGpu,
        };

        // Owned before Open so a throw still closes the partially opened instance.
        _computer = computer;
        try
        {
            computer.Open();

            _cpu = computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
            _gpu = computer.Hardware.FirstOrDefault(h => h.HardwareType is HardwareType.GpuAmd or HardwareType.GpuNvidia)
                ?? computer.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.GpuIntel);
            _gpuName = _gpu is null ? null : $"{_gpu.Name} ({_gpu.HardwareType})";

            UpdateHardware();

            _cpuTempSensor = FindSensor(_cpu, SensorType.Temperature, "Package", "Tctl", "CPU Core", "Core Average");
            _gpuTempSensor = FindSensor(_gpu, SensorType.Temperature, "Core", "Edge", "Junction");
            _gpuLoadSensor = FindSensor(_gpu, SensorType.Load, "Core", "D3D", "GPU");
            Remember(_cpuTempSensor, _cpu);
            Remember(_gpuTempSensor, _gpu);
            Remember(_gpuLoadSensor, _gpu);

            _hardwareFailures = 0;
        }
        catch (Exception ex)
        {
            _hardwareFailures++;
            _retryAfterUtc = DateTime.UtcNow + RetryDelay(_hardwareFailures);
            _hardwareError = $"하드웨어 센서를 초기화하지 못했습니다: {ex.Message}";
            CloseComputer();
        }
    }

    private void Remember(ISensor? sensor, IHardware? owner)
    {
        if (sensor is not null && owner is not null)
        {
            _sensorOwner[sensor] = owner;
        }
    }

    private void UpdateHardware()
    {
        if (_computer is null)
        {
            return;
        }

        foreach (var hardware in _computer.Hardware)
        {
            Update(hardware);
            foreach (var sub in hardware.SubHardware)
            {
                Update(sub);
            }
        }
    }

    private void Update(IHardware hardware)
    {
        try
        {
            hardware.Update();
            _updateErrors.Remove(hardware); // a transient failure must not stick forever
        }
        catch (Exception ex)
        {
            _updateErrors[hardware] = ex.Message;
        }
    }

    private static ISensor? FindSensor(IHardware? hardware, SensorType type, params string[] preferredNames)
    {
        if (hardware is null)
        {
            return null;
        }

        var candidates = hardware.Sensors.Where(s => s.SensorType == type).ToArray();
        if (candidates.Length == 0)
        {
            return null;
        }

        foreach (var name in preferredNames)
        {
            var match = candidates.FirstOrDefault(s => s.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return candidates[0];
    }

    private void CloseComputer()
    {
        try
        {
            _computer?.Close();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }

        _computer = null;
        _cpu = null;
        _gpu = null;
        _cpuTempSensor = null;
        _gpuTempSensor = null;
        _gpuLoadSensor = null;
        _gpuName = null;
        _updateErrors.Clear();
        _sensorOwner.Clear();
    }

    /// <summary>
    /// Releases the sensor hardware without ever blocking the caller.
    ///
    /// Dispose runs on the UI thread when the window closes. A sensor read that is
    /// wedged under load (LibreHardwareMonitor talks to the CPU/GPU drivers) used to
    /// hold <see cref="_gate"/> for as long as it took, so the window sat in
    /// "Not Responding" and Windows had to kill it at shutdown (Winsrv 10002).
    /// Giving up on the close instead only leaks a driver handle until the process exits.
    /// </summary>
    public void Dispose()
    {
        // Set before waiting: a sample that has not entered yet must return empty, not
        // keep the hardware busy while the process is going away.
        _disposed = true;

        if (!Monitor.TryEnter(_gate, DisposeWait))
        {
            Diagnostics.Log("dispose: a sensor sample is still running, hardware close skipped");
            return;
        }

        try
        {
            CloseComputer();
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }
}
