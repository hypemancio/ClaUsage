using System.Runtime.InteropServices;
using System.Text;

namespace ClaUsage.Core;

public sealed record GpuSensors(string Name, double? TemperatureC, double? PowerW, double? PowerLimitW, double? FanPercent,
    double? CoreClockMhz, long? MemoryUsed, long? MemoryTotal);

/// <summary>
/// NVIDIA cards through NVML, the library the driver installs (nvml.dll in System32). It needs no
/// administrator rights. Without an NVIDIA driver <see cref="TryOpen"/> returns null.
/// </summary>
public sealed class NvidiaGpu : IDisposable
{
    private readonly List<IntPtr> _devices;

    private NvidiaGpu(List<IntPtr> devices) => _devices = devices;

    public static NvidiaGpu? TryOpen()
    {
        try
        {
            if (nvmlInit_v2() != 0) return null;
            if (nvmlDeviceGetCount_v2(out var count) != 0 || count == 0) { nvmlShutdown(); return null; }
            var devices = new List<IntPtr>();
            for (uint i = 0; i < count; i++)
                if (nvmlDeviceGetHandleByIndex_v2(i, out var device) == 0) devices.Add(device);
            if (devices.Count == 0) { nvmlShutdown(); return null; }
            return new NvidiaGpu(devices);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    public List<GpuSensors> Read()
    {
        var list = new List<GpuSensors>();
        foreach (var d in _devices)
        {
            var name = new StringBuilder(96);
            var gotName = nvmlDeviceGetName(d, name, (uint)name.Capacity) == 0;
            double? temp = nvmlDeviceGetTemperature(d, 0, out var t) == 0 ? t : null;
            double? power = nvmlDeviceGetPowerUsage(d, out var mw) == 0 ? mw / 1000.0 : null;
            double? limit = nvmlDeviceGetEnforcedPowerLimit(d, out var lmw) == 0 ? lmw / 1000.0 : null;
            double? fan = nvmlDeviceGetFanSpeed(d, out var f) == 0 ? f : null;
            double? clock = nvmlDeviceGetClockInfo(d, 0, out var mhz) == 0 ? mhz : null;
            long? used = null, total = null;
            if (nvmlDeviceGetMemoryInfo(d, out var memory) == 0) { used = (long)memory.Used; total = (long)memory.Total; }
            list.Add(new GpuSensors(gotName ? name.ToString() : "NVIDIA GPU", temp, power, limit, fan, clock, used, total));
        }
        return list;
    }

    public void Dispose()
    {
        try { nvmlShutdown(); } catch (DllNotFoundException) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory { public ulong Total, Free, Used; }

    private const string Lib = "nvml.dll";
    [DllImport(Lib)] private static extern int nvmlInit_v2();
    [DllImport(Lib)] private static extern int nvmlShutdown();
    [DllImport(Lib)] private static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport(Lib)] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport(Lib, CharSet = CharSet.Ansi)] private static extern int nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);
    [DllImport(Lib)] private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint celsius);
    [DllImport(Lib)] private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
    [DllImport(Lib)] private static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr device, out uint milliwatts);
    [DllImport(Lib)] private static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint percent);
    [DllImport(Lib)] private static extern int nvmlDeviceGetClockInfo(IntPtr device, int type, out uint mhz);
    [DllImport(Lib)] private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);
}
