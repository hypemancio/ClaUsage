using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace ClaUsage.Core;

public sealed record DriveStat(string Name, long Used, long Total);

/// <summary>A group of processes sharing a name ("node ×12"), with CPU as a share of the whole machine.</summary>
public sealed record ProcessStat(string Name, int Count, double CpuPercent, long Memory);

public sealed class SystemStats
{
    public double CpuPercent { get; init; }
    public long MemoryUsed { get; init; }
    public long MemoryTotal { get; init; }
    public double? GpuPercent { get; init; }
    public long? GpuMemoryUsed { get; init; }
    public long? GpuMemoryTotal { get; init; }
    public double? DiskActivePercent { get; init; }
    public List<DriveStat> Drives { get; init; } = new();
    public List<ProcessStat> TopProcesses { get; init; } = new();
    /// <summary>NVIDIA cards read through NVML; empty for other GPUs.</summary>
    public List<GpuSensors> Gpus { get; init; } = new();
}

/// <summary>
/// Reads CPU, memory, GPU, disk and per-process load. Rates need two readings, so the first
/// <see cref="Sample"/> after creation returns zeros for CPU and process load.
/// </summary>
public sealed class SystemMonitor : IDisposable
{
    private long _idle, _kernel, _user;
    private Dictionary<int, TimeSpan> _procTimes = new();
    private DateTime _procAt;
    private readonly Pdh? _gpu = Pdh.TryOpen(@"\GPU Engine(*)\Utilization Percentage");
    private readonly Pdh? _vram = Pdh.TryOpen(@"\GPU Adapter Memory(*)\Dedicated Usage");
    private readonly Pdh? _disk = Pdh.TryOpen(@"\PhysicalDisk(_Total)\% Idle Time");
    private readonly long? _vramTotal = DedicatedVideoMemory();
    private readonly NvidiaGpu? _nvidia = NvidiaGpu.TryOpen();

    public SystemMonitor() => Sample();

    public SystemStats Sample()
    {
        var memory = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref memory);
        _gpu?.Collect(); _vram?.Collect(); _disk?.Collect();
        return new SystemStats
        {
            CpuPercent = Cpu(),
            MemoryUsed = (long)(memory.ullTotalPhys - memory.ullAvailPhys),
            MemoryTotal = (long)memory.ullTotalPhys,
            GpuPercent = _gpu?.Values() is { Count: > 0 } engines ? Math.Min(100, GpuBusiest(engines)) : null,
            GpuMemoryUsed = _vram?.Values() is { Count: > 0 } adapters ? (long)adapters.Values.Max() : null,
            GpuMemoryTotal = _vramTotal,
            DiskActivePercent = _disk?.Values() is { Count: > 0 } idle ? Math.Clamp(100 - idle.Values.First(), 0, 100) : null,
            Drives = Drives(),
            TopProcesses = Processes(),
            Gpus = _nvidia?.Read() ?? new(),
        };
    }

    /// <summary>Task Manager's figure: the busiest engine, each engine summed over the processes using it.</summary>
    public static double GpuBusiest(Dictionary<string, double> instances) => instances
        .GroupBy(kv => EngineKey(kv.Key))
        .Select(g => g.Sum(kv => kv.Value))
        .DefaultIfEmpty(0)
        .Max();

    /// <summary>"pid_12_luid_0x0_0x1_phys_0_eng_3_engtype_3D" reads "luid_0x0_0x1_phys_0_eng_3".</summary>
    public static string EngineKey(string instance)
    {
        var start = instance.IndexOf("luid_", StringComparison.Ordinal);
        var end = instance.IndexOf("_engtype_", StringComparison.Ordinal);
        return start < 0 ? instance : end > start ? instance[start..end] : instance[start..];
    }

    private double Cpu()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
        long di = idle - _idle, dk = kernel - _kernel, du = user - _user;
        _idle = idle; _kernel = kernel; _user = user;
        var total = dk + du; // kernel time includes idle time
        return total <= 0 ? 0 : Math.Clamp(100.0 * (total - di) / total, 0, 100);
    }

    private static List<DriveStat> Drives()
    {
        var list = new List<DriveStat>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady || drive.TotalSize <= 0) continue;
                list.Add(new DriveStat(drive.Name.TrimEnd('\\'), drive.TotalSize - drive.TotalFreeSpace, drive.TotalSize));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return list;
    }

    private List<ProcessStat> Processes()
    {
        var now = DateTime.UtcNow;
        var elapsed = (now - _procAt).TotalMilliseconds * Environment.ProcessorCount;
        var first = _procTimes.Count == 0;
        var times = new Dictionary<int, TimeSpan>();
        var groups = new Dictionary<string, (int Count, double Cpu, long Memory)>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id is 0 or 4) continue; // Idle, System
                    var name = process.ProcessName;
                    var memory = process.WorkingSet64;
                    double cpu = 0;
                    try
                    {
                        var time = process.TotalProcessorTime;
                        times[process.Id] = time;
                        if (!first && elapsed > 0 && _procTimes.TryGetValue(process.Id, out var before))
                            cpu = Math.Max(0, (time - before).TotalMilliseconds / elapsed * 100);
                    }
                    catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { } // protected process
                    groups.TryGetValue(name, out var g);
                    groups[name] = (g.Count + 1, g.Cpu + cpu, g.Memory + memory);
                }
                catch (InvalidOperationException) { } // exited meanwhile
            }
        }
        _procTimes = times;
        _procAt = now;
        return groups
            .Select(kv => new ProcessStat(kv.Key, kv.Value.Count, Math.Min(100, kv.Value.Cpu), kv.Value.Memory))
            .OrderByDescending(p => p.CpuPercent).ThenByDescending(p => p.Memory)
            .ToList();
    }

    /// <summary>The largest dedicated memory among the display adapters, from the driver's registry entry.</summary>
    private static long? DedicatedVideoMemory()
    {
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls is null) return null;
            long best = 0;
            foreach (var name in cls.GetSubKeyNames())
            {
                if (!int.TryParse(name, out _)) continue;
                try
                {
                    using var key = cls.OpenSubKey(name);
                    var value = key?.GetValue("HardwareInformation.qwMemorySize") switch
                    {
                        long l => l,
                        byte[] { Length: 8 } b => BitConverter.ToInt64(b),
                        byte[] { Length: 4 } b => BitConverter.ToUInt32(b),
                        int i => (uint)i,
                        _ => 0L,
                    };
                    best = Math.Max(best, value);
                }
                catch (System.Security.SecurityException) { }
            }
            return best > 0 ? best : null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException) { return null; }
    }

    public void Dispose()
    {
        _gpu?.Dispose(); _vram?.Dispose(); _disk?.Dispose(); _nvidia?.Dispose();
    }

    // ---------------------------------------------------------------- native

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    /// <summary>One wildcard performance counter read through PDH, by its English path.</summary>
    private sealed class Pdh : IDisposable
    {
        private readonly IntPtr _query, _counter;

        private Pdh(IntPtr query, IntPtr counter) { _query = query; _counter = counter; }

        public static Pdh? TryOpen(string path)
        {
            try
            {
                if (PdhOpenQuery(null, IntPtr.Zero, out var query) != 0) return null;
                if (PdhAddEnglishCounter(query, path, IntPtr.Zero, out var counter) != 0) { PdhCloseQuery(query); return null; }
                PdhCollectQueryData(query);
                return new Pdh(query, counter);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return null; }
        }

        public void Collect() => PdhCollectQueryData(_query);

        public Dictionary<string, double> Values()
        {
            var result = new Dictionary<string, double>();
            uint size = 0, count = 0;
            const uint PDH_FMT_DOUBLE = 0x200, PDH_FMT_NOCAP100 = 0x8000, PDH_MORE_DATA = 0x800007D2;
            var status = PdhGetFormattedCounterArray(_counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, ref count, IntPtr.Zero);
            if (status != PDH_MORE_DATA || size == 0) return result;
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArray(_counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, ref size, ref count, buffer) != 0) return result;
                var itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
                for (var i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(buffer + i * itemSize);
                    if (item.CStatus is not (0 or 1)) continue; // valid or new data
                    var name = Marshal.PtrToStringUni(item.szName) ?? "";
                    result[name] = result.GetValueOrDefault(name) + item.doubleValue;
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
            return result;
        }

        public void Dispose() => PdhCloseQuery(_query);

        [StructLayout(LayoutKind.Sequential)]
        private struct PDH_FMT_COUNTERVALUE_ITEM
        {
            public IntPtr szName;
            public uint CStatus;
            public double doubleValue; // the value union, aligned to 8
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQuery(string? source, IntPtr user, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
        [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint size, ref uint count, IntPtr buffer);
        [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(IntPtr query);
    }
}
