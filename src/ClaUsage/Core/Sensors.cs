using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace ClaUsage.Core;

public sealed record SensorValue(string Name, string Type, double Value);

public sealed record HardwareSensors(string Name, string Type, List<SensorValue> Sensors)
{
    public IEnumerable<SensorValue> Of(string type) => Sensors.Where(s => s.Type == type);

    public double? Named(string type, params string[] names)
    {
        foreach (var name in names)
            if (Sensors.FirstOrDefault(s => s.Type == type && s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } hit)
                return hit.Value;
        return null;
    }
}

public sealed record SensorReport(string Version, List<HardwareSensors> Hardware)
{
    public IEnumerable<HardwareSensors> OfType(params string[] types) => Hardware.Where(h => types.Any(t => h.Type.StartsWith(t, StringComparison.OrdinalIgnoreCase)));

    public static SensorReport? Parse(string json)
    {
        var root = JsonNode.Parse(json);
        if (root?["hardware"] is not JsonArray array) return null;
        var hardware = new List<HardwareSensors>();
        foreach (var h in array)
        {
            var sensors = new List<SensorValue>();
            foreach (var s in h?["sensors"] as JsonArray ?? new JsonArray())
            {
                var value = s?["value"]?.GetValue<double>();
                if (value is { } v && double.IsFinite(v))
                    sensors.Add(new SensorValue(JsonRead.Str(s?["name"]) ?? "", JsonRead.Str(s?["type"]) ?? "", v));
            }
            hardware.Add(new HardwareSensors(JsonRead.Str(h?["name"]) ?? "", JsonRead.Str(h?["type"]) ?? "", sensors));
        }
        return new SensorReport(JsonRead.Str(root["version"]) ?? "", hardware);
    }
}

/// <summary>
/// Hardware sensors (CPU and disk temperatures, disk health, fans) need administrator rights. A scheduled task
/// starts ClaUsage elevated at sign-in (<c>--sensors</c>); the tray app stays a normal process and asks it for
/// a reading over a named pipe. The elevated exe must sit where only administrators can write: the installed
/// exe when it is in Program Files, otherwise a copy in Program Files\ClaUsage Sensors.
/// </summary>
public static class Sensors
{
    public const string TaskName = "ClaUsage Sensors";
    private const string MarkerKey = @"SOFTWARE\ClaUsage";
    private const string MarkerValue = "SensorsHelper";
    private static string ProgramFilesRoot =>
        Environment.GetEnvironmentVariable("ProgramW6432") is { Length: > 0 } root ? root : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    public static string CopyDir => Path.Combine(ProgramFilesRoot, "ClaUsage Sensors");

    /// <summary>The exe the task runs, recorded in HKLM (readable by all, written only elevated).</summary>
    public static string? HelperExe
    {
        get
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(MarkerKey);
                return key?.GetValue(MarkerValue) as string;
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException) { return null; }
        }
    }

    public static bool IsInstalled => HelperExe is { } exe && File.Exists(exe);

    /// <summary>Inside Program Files, where a process without administrator rights can't change files.</summary>
    public static bool IsProtected(string folder)
    {
        var roots = new[] { ProgramFilesRoot, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) };
        var full = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
        return roots.Where(r => !string.IsNullOrEmpty(r)).Any(r => full.StartsWith(Path.GetFullPath(r).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
    }
    public static string PawnIoPage => "https://pawnio.eu/";

    /// <summary>CPU temperatures go through the PawnIO driver, installed separately.</summary>
    public static bool PawnIoInstalled
    {
        get
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO");
                return key is not null;
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException) { return false; }
        }
    }

    private static string PipeName(SecurityIdentifier user) => "ClaUsage.Sensors." + user.Value;

    // ---------------------------------------------------------------- tray side

    /// <summary>A reading from the helper, or null when it isn't running.</summary>
    public static SensorReport? Read(int timeoutMs = 1500)
    {
        var user = WindowsIdentity.GetCurrent().User;
        if (user is null) return null;
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName(user), PipeDirection.In);
            pipe.Connect(timeoutMs);
            using var reader = new StreamReader(pipe, Encoding.UTF8);
            var read = reader.ReadToEndAsync();
            if (!read.Wait(timeoutMs * 2)) return null;
            return SensorReport.Parse(read.Result);
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or AggregateException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Runs this exe elevated with one of the setup switches; false when the UAC prompt is declined or it fails.</summary>
    public static async Task<bool> RunElevated(string argument)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, argument) { UseShellExecute = true, Verb = "runas" });
            if (process is null) return false;
            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223) // canceled
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- elevated setup

    /// <summary>
    /// <c>--install-sensors</c>: registers the sign-in task on a protected exe, copying this build if needed, and
    /// installs the PawnIO driver when it is missing.
    /// </summary>
    public static int Install()
    {
        try
        {
            if (!IsElevated()) return 2;
            StopHelper();
            var exe = Environment.ProcessPath!;
            var source = Path.GetDirectoryName(exe)!;
            string helper;
            if (IsProtected(source))
            {
                helper = exe;
                if (Directory.Exists(CopyDir)) Directory.Delete(CopyDir, recursive: true);
            }
            else
            {
                Directory.CreateDirectory(CopyDir);
                helper = Path.Combine(CopyDir, Path.GetFileName(exe));
                // A single-file build is the exe alone; a plain build needs its dlls next to it.
#pragma warning disable IL3000 // empty Location is exactly the single-file signal
                var singleFile = string.IsNullOrEmpty(typeof(Sensors).Assembly.Location);
#pragma warning restore IL3000
                if (singleFile) File.Copy(exe, helper, overwrite: true);
                else CopyDirectory(source, CopyDir);
            }
            using (var key = Registry.LocalMachine.CreateSubKey(MarkerKey)) key.SetValue(MarkerValue, helper);
            // Before the helper starts: it opens the driver once, at start. A failure leaves CPU sensors off, nothing else.
            var setupDir = Path.Combine(Path.GetDirectoryName(helper)!, "PawnIO setup");
            PawnIo.Ensure(setupDir);
            try { if (Directory.Exists(setupDir)) Directory.Delete(setupDir, recursive: true); } catch (IOException) { }
            RegisterTask(helper);
            return 0;
        }
        catch (Exception e)
        {
            Log.Write("sensors install failed: " + e);
            return 1;
        }
    }

    /// <summary><c>--uninstall-sensors</c>: stops the helper, removes the task and the Program Files copy.</summary>
    public static int Uninstall()
    {
        try
        {
            if (!IsElevated()) return 2;
            StopHelper();
            try
            {
                dynamic service = TaskService();
                service.GetFolder("\\").DeleteTask(TaskName, 0);
            }
            catch (Exception e) when (e is System.Runtime.InteropServices.COMException or IOException) { } // not registered
            if (Directory.Exists(CopyDir)) Directory.Delete(CopyDir, recursive: true);
            using (var key = Registry.LocalMachine.OpenSubKey(MarkerKey, writable: true))
                key?.DeleteValue(MarkerValue, throwOnMissingValue: false);
            try { Registry.LocalMachine.DeleteSubKey(MarkerKey, throwOnMissingSubKey: false); } catch (InvalidOperationException) { } // has other values
            return 0;
        }
        catch (Exception e)
        {
            Log.Write("sensors uninstall failed: " + e);
            return 1;
        }
    }

    public static bool IsElevated() => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    /// <summary>After an elevated update replaced the exe the task runs: start the new one.</summary>
    public static void RestartHelper()
    {
        if (!IsInstalled || !IsElevated()) return;
        try
        {
            StopHelper();
            dynamic service = TaskService();
            service.GetFolder("\\").GetTask(TaskName).Run(null);
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or IOException) { Log.Write("sensors restart: " + e.Message); }
    }

    private static dynamic TaskService()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
        service.Connect();
        return service;
    }

    private static void RegisterTask(string helper)
    {
        var user = WindowsIdentity.GetCurrent().Name;
        dynamic service = TaskService();
        dynamic task = service.NewTask(0);
        task.RegistrationInfo.Description = "Reads hardware sensors for ClaUsage. Remove it from the PC tab in ClaUsage.";
        task.Principal.UserId = user;
        task.Principal.LogonType = 3;          // interactive token
        task.Principal.RunLevel = 1;           // highest
        task.Settings.DisallowStartIfOnBatteries = false;
        task.Settings.StopIfGoingOnBatteries = false;
        task.Settings.ExecutionTimeLimit = "PT0S";
        task.Settings.MultipleInstances = 2;   // ignore a second start
        task.Settings.Priority = 7;
        dynamic trigger = task.Triggers.Create(9); // at logon
        trigger.UserId = user;
        dynamic action = task.Actions.Create(0);
        action.Path = helper;
        action.Arguments = "--sensors";
        dynamic folder = service.GetFolder("\\");
        folder.RegisterTaskDefinition(TaskName, task, 6, user, null, 3);
        folder.GetTask(TaskName).Run(null);
    }

    private static void StopHelper()
    {
        try
        {
            dynamic service = TaskService();
            service.GetFolder("\\").GetTask(TaskName).Stop(0);
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or IOException) { } // no task yet
        foreach (var process in Process.GetProcessesByName("ClaUsage"))
        {
            using (process)
            {
                try
                {
                    var path = process.MainModule?.FileName;
                    // Only the copy; the installed exe is also the tray app, and the task's Stop ends its own run.
                    if (path is not null && path.StartsWith(CopyDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        process.Kill();
                        process.WaitForExit(3000);
                    }
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), overwrite: true);
    }

    // ---------------------------------------------------------------- elevated helper

    /// <summary><c>--sensors</c>: answers each pipe connection with a fresh reading, until signed out.</summary>
    public static void RunHelper()
    {
        using var single = new Mutex(true, "ClaUsage.Sensors", out var first);
        if (!first) return;
        var user = WindowsIdentity.GetCurrent().User!;
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));

        using var hardware = new HardwareReader();
        var version = Updater.Current.ToString(3);
        while (true)
        {
            try
            {
                using var pipe = NamedPipeServerStreamAcl.Create(PipeName(user), PipeDirection.Out, 1,
                    PipeTransmissionMode.Byte, PipeOptions.None, 0, 64 * 1024, security);
                pipe.WaitForConnection();
                var json = hardware.Read(version);
                var bytes = Encoding.UTF8.GetBytes(json);
                pipe.Write(bytes, 0, bytes.Length);
                pipe.Flush();
                try { pipe.WaitForPipeDrain(); } catch (IOException) { }
            }
            catch (IOException e)
            {
                Log.Write("sensors pipe: " + e.Message);
                Thread.Sleep(1000);
            }
            catch (UnauthorizedAccessException)
            {
                return; // another process owns the pipe name
            }
        }
    }
}

/// <summary>LibreHardwareMonitor, kept in its own class so the tray app never loads it.</summary>
internal sealed class HardwareReader : IDisposable
{
    private readonly LibreHardwareMonitor.Hardware.Computer _computer = new()
    {
        IsCpuEnabled = true,
        IsGpuEnabled = true,
        IsMemoryEnabled = true,
        IsMotherboardEnabled = true,
        IsStorageEnabled = true,
        IsBatteryEnabled = true,
    };

    public HardwareReader() => _computer.Open();

    public string Read(string version)
    {
        var hardware = new JsonArray();
        foreach (var h in _computer.Hardware)
        {
            Add(h, h.HardwareType.ToString(), hardware);
            foreach (var sub in h.SubHardware) Add(sub, h.HardwareType.ToString(), hardware);
        }
        return new JsonObject { ["version"] = version, ["hardware"] = hardware }.ToJsonString();
    }

    private static void Add(LibreHardwareMonitor.Hardware.IHardware h, string type, JsonArray into)
    {
        try { h.Update(); } catch (Exception e) { Log.Write($"sensors update {h.Name}: {e.Message}"); }
        var sensors = new JsonArray();
        foreach (var s in h.Sensors)
        {
            if (s.Value is not { } value || !float.IsFinite(value)) continue;
            sensors.Add(new JsonObject { ["name"] = s.Name, ["type"] = s.SensorType.ToString(), ["value"] = Math.Round(value, 2) });
        }
        into.Add(new JsonObject { ["name"] = h.Name, ["type"] = type, ["sensors"] = sensors });
    }

    public void Dispose() => _computer.Close();
}
