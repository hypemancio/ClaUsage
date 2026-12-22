using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;

namespace ClaUsage.Core;

/// <summary>
/// Installs the PawnIO driver (CPU temperatures, power, motherboard fans) from its official release, during the
/// elevated sensors setup. The installer must match GitHub's SHA-256 for the asset and carry a valid Authenticode
/// signature from its author; otherwise nothing runs. It is saved under Program Files, where only administrators
/// can write, and stays locked against writes while it runs.
/// </summary>
public static class PawnIo
{
    private const string Repo = "namazso/PawnIO.Setup";
    private const string AssetName = "PawnIO_setup.exe";
    /// <summary>The signer of PawnIO releases.</summary>
    private const string Publisher = "CN=namazso.eu";

    /// <summary>True when PawnIO is installed, or got installed now. Failures are logged, never thrown.</summary>
    public static bool Ensure(string workDir)
    {
        if (Sensors.PawnIoInstalled) return true;
        try
        {
            Task.Run(() => InstallAsync(workDir)).GetAwaiter().GetResult();
            return Sensors.PawnIoInstalled;
        }
        catch (Exception e)
        {
            Log.Write("PawnIO install failed: " + e.Message);
            return false;
        }
    }

    private static async Task InstallAsync(string workDir)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var response = await Http.Get($"https://api.github.com/repos/{Repo}/releases/latest", new Dictionary<string, string>
        {
            ["Accept"] = "application/vnd.github+json",
            ["User-Agent"] = $"ClaUsage/{Updater.Current}",
            ["X-GitHub-Api-Version"] = "2022-11-28",
        }, cts.Token);
        if (!response.Ok) throw new ProviderException($"GitHub answered HTTP {response.Code}.");
        string? url = null, digest = null;
        foreach (var asset in response.Json()?["assets"] as JsonArray ?? new JsonArray())
        {
            if (JsonRead.Str(asset?["name"]) != AssetName) continue;
            url = JsonRead.Str(asset?["browser_download_url"]);
            digest = JsonRead.Str(asset?["digest"]);
        }
        if (url is null || digest?.StartsWith("sha256:", StringComparison.Ordinal) != true)
            throw new ProviderException($"The PawnIO release has no {AssetName} with a checksum.");

        var bytes = await Http.Client.GetByteArrayAsync(url, cts.Token);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(digest["sha256:".Length..], StringComparison.OrdinalIgnoreCase))
            throw new ProviderException("The PawnIO download doesn't match its checksum.");

        Directory.CreateDirectory(workDir);
        var setup = Path.Combine(workDir, AssetName);
        try
        {
            await File.WriteAllBytesAsync(setup, bytes, cts.Token);
            // Held open with read-only sharing: nobody can swap the file between the checks and the run.
            await using (new FileStream(setup, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (!SignedByPublisher(setup)) throw new ProviderException("The PawnIO installer isn't signed by its author.");

                using var process = Process.Start(new ProcessStartInfo(setup, "-install -silent") { UseShellExecute = false, CreateNoWindow = true })
                    ?? throw new ProviderException("The PawnIO installer didn't start.");
                await process.WaitForExitAsync(cts.Token);
                // 3010: installed, a restart finishes it.
                if (process.ExitCode is not (0 or 3010)) throw new ProviderException($"The PawnIO installer exited with {process.ExitCode}.");
                Log.Write($"PawnIO installed (exit {process.ExitCode})");
            }
        }
        finally
        {
            try { File.Delete(setup); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>A valid, trusted Authenticode signature whose signer is PawnIO's author.</summary>
    public static bool SignedByPublisher(string path)
    {
        if (!AuthenticodeValid(path)) return false;
        try
        {
#pragma warning disable SYSLIB0057 // reads the signer of a signed file, not a certificate file
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            return cert.Subject.Split(',').Select(p => p.Trim()).Contains(Publisher, StringComparer.Ordinal);
        }
        catch (CryptographicException) { return false; }
    }

    private static bool AuthenticodeValid(string path)
    {
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = path,
        };
        var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, filePtr, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,            // WTD_UI_NONE
                fdwRevocationChecks = 0,   // WTD_REVOKE_NONE
                dwUnionChoice = 1,         // WTD_CHOICE_FILE
                pFile = filePtr,
                dwStateAction = 0,
                dwProvFlags = 0x80,        // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
            };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            return WinVerifyTrust(IntPtr.Zero, ref action, ref data) == 0;
        }
        finally
        {
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(filePtr);
            Marshal.FreeHGlobal(filePtr);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);
}
