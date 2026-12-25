using System.IO;
using System.ServiceProcess;
using System.Text.Json;
using Microsoft.Win32;
using PrinterShareOneClick.Models;

namespace PrinterShareOneClick.Services;

public sealed class PrinterFixService
{
    private const string PrintControlKey = @"SYSTEM\CurrentControlSet\Control\Print";
    private const string RpcPolicyKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Printers\RPC";
    private const string PointAndPrintKey = @"SOFTWARE\Policies\Microsoft\Windows NT\Printers\PointAndPrint";
    private const string LanmanWorkstationKey = @"SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters";
    private const string LanmanServerKey = @"SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters";
    private const string LsaKey = @"SYSTEM\CurrentControlSet\Control\Lsa";
    private const string CurrentVersionWindowsKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows";

    private static readonly string BackupFolder = GetBackupFolder();

    private static string GetBackupFolder()
    {
        try
        {
            var local = Path.Combine(AppContext.BaseDirectory, "backups");
            Directory.CreateDirectory(local);
            return local;
        }
        catch
        {
            var fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PrinterShareOneClick",
                "backups");
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    public async Task<List<HealthCheckItem>> RunHealthDiagnosticsAsync(CancellationToken ct = default)
    {
        var items = new List<HealthCheckItem>();

        // 1. Print Spooler Service
        var spoolerStatus = GetServiceState("Spooler");
        items.Add(new HealthCheckItem
        {
            Key = "spooler",
            Title = "Layanan Print Spooler",
            Description = "Service utama Windows untuk cetak & sharing printer.",
            Status = spoolerStatus == ServiceControllerStatus.Running ? HealthStatus.Ok : HealthStatus.Error,
            Detail = spoolerStatus is null ? "Service tidak ditemukan" : $"Status: {spoolerStatus}"
        });

        // 2. Sharing & Network Discovery Services
        var serverOk = GetServiceState("LanmanServer") == ServiceControllerStatus.Running;
        var workstationOk = GetServiceState("LanmanWorkstation") == ServiceControllerStatus.Running;
        var fdResPubOk = GetServiceState("FDResPub") == ServiceControllerStatus.Running;
        items.Add(new HealthCheckItem
        {
            Key = "services",
            Title = "Layanan SMB & Discovery",
            Description = "LanmanServer, Workstation & Function Discovery (LAN).",
            Status = (serverOk && workstationOk && fdResPubOk)
                ? HealthStatus.Ok
                : (serverOk && workstationOk ? HealthStatus.Warning : HealthStatus.Error),
            Detail = $"Server:{(serverOk ? "ON" : "OFF")} | Client:{(workstationOk ? "ON" : "OFF")} | Discovery:{(fdResPubOk ? "ON" : "OFF")}"
        });

        // 3. Network Profile & Firewall (single PowerShell probe)
        var netProbe = await ShellRunner.RunPowerShellAsync(@"
$ErrorActionPreference = 'SilentlyContinue'
$profiles = @(Get-NetConnectionProfile)
$hasPublic = @($profiles | Where-Object { $_.NetworkCategory -eq 'Public' }).Count -gt 0
$profileText = ($profiles | ForEach-Object { ""$($_.Name):$($_.NetworkCategory)"" }) -join ', '
$fpsEnabled = @(Get-NetFirewallRule -Name 'FPS-*' | Where-Object { $_.Enabled -eq 'True' }).Count
[PSCustomObject]@{
    HasPublic = $hasPublic
    ProfileText = if ($profileText) { $profileText } else { 'Tidak terdeteksi' }
    FpsEnabled = $fpsEnabled
} | ConvertTo-Json -Compress
", 15000, ct);

        var hasPublic = false;
        var profileText = "Tidak terdeteksi";
        var fpsEnabled = 0;

        if (!string.IsNullOrWhiteSpace(netProbe.StdOut))
        {
            var idx = netProbe.StdOut.IndexOf('{');
            if (idx >= 0)
            {
                try
                {
                    using var doc = JsonDocument.Parse(netProbe.StdOut[idx..]);
                    var root = doc.RootElement;
                    hasPublic = root.TryGetProperty("HasPublic", out var hp) && hp.ValueKind == JsonValueKind.True;
                    profileText = root.TryGetProperty("ProfileText", out var pt) ? pt.GetString() ?? profileText : profileText;
                    fpsEnabled = root.TryGetProperty("FpsEnabled", out var fp) && fp.TryGetInt32(out var n) ? n : 0;
                }
                catch { /* ignore */ }
            }
        }

        items.Add(new HealthCheckItem
        {
            Key = "network_profile",
            Title = "Profil Jaringan (Private)",
            Description = "Jaringan Public memblokir sharing printer otomatis.",
            Status = hasPublic ? HealthStatus.Error : HealthStatus.Ok,
            Detail = profileText
        });

        items.Add(new HealthCheckItem
        {
            Key = "firewall",
            Title = "Firewall File & Printer Sharing",
            Description = "Port SMB 445 & Print Sharing pada Windows Firewall.",
            Status = fpsEnabled >= 4 ? HealthStatus.Ok : HealthStatus.Error,
            Detail = fpsEnabled >= 4 ? $"{fpsEnabled} rule File & Printer Sharing aktif" : "Rule sharing belum aktif di Firewall"
        });

        // 4. Error 0x0000011b
        var rpcPrivacy = ReadLocalMachineDword(PrintControlKey, "RpcAuthnLevelPrivacyEnabled");
        items.Add(new HealthCheckItem
        {
            Key = "fix_11b",
            Title = "Fix Error 0x0000011b",
            Description = "Patch RPC Auth Privacy (KB5005565).",
            Status = rpcPrivacy == 0 ? HealthStatus.Ok : HealthStatus.Warning,
            Detail = rpcPrivacy == 0 ? "RpcAuthnLevelPrivacyEnabled = 0 (Aktif)" : "Belum dipatch (berisiko 0x0000011b)"
        });

        // 5. Error 0x00000709 (Win11 RPC over Named Pipes)
        var rpcNamedPipe = ReadLocalMachineDword(RpcPolicyKey, "RpcUseNamedPipeProtocol");
        items.Add(new HealthCheckItem
        {
            Key = "fix_709",
            Title = "Fix Error 0x00000709",
            Description = "RPC over Named Pipes untuk Windows 11 22H2–24H2.",
            Status = rpcNamedPipe == 1 ? HealthStatus.Ok : HealthStatus.Warning,
            Detail = rpcNamedPipe == 1 ? "RpcUseNamedPipeProtocol = 1 (Aktif)" : "Default TCP (sering error 0x00000709 di Win 11)"
        });

        // 6. Error 0x00000bcb (Point & Print)
        var restrictDriver = ReadLocalMachineDword(PointAndPrintKey, "RestrictDriverInstallationToAdministrators");
        items.Add(new HealthCheckItem
        {
            Key = "fix_bcb",
            Title = "Fix Error 0x00000bcb",
            Description = "Point & Print agar client bisa install driver otomatis.",
            Status = restrictDriver == 0 ? HealthStatus.Ok : HealthStatus.Warning,
            Detail = restrictDriver == 0 ? "RestrictDriverInstallationToAdministrators = 0" : "Driver install dibatasi Admin (risiko 0x00000bcb)"
        });

        // 7. Win11 24H2 SMB Guest & Signing
        var guestAuth = ReadLocalMachineDword(LanmanWorkstationKey, "AllowInsecureGuestAuth");
        var clientSig = ReadLocalMachineDword(LanmanWorkstationKey, "RequireSecuritySignature");
        var smbReady = guestAuth == 1 && (clientSig is null or 0);
        items.Add(new HealthCheckItem
        {
            Key = "fix_smb24h2",
            Title = "Kompatibilitas Win11 24H2 SMB",
            Description = "AllowInsecureGuestAuth & SMB Signing non-ketat untuk LAN.",
            Status = smbReady ? HealthStatus.Ok : HealthStatus.Warning,
            Detail = $"GuestAuth:{(guestAuth == 1 ? "ON" : "OFF")} | StrictSigning:{(clientSig == 1 ? "ON" : "OFF")}"
        });

        return items;
    }

    public async Task<(bool Success, string Summary)> RunOneClickFixAsync(
        FixOptions options,
        IProgress<OperationLogEntry>? log = null,
        CancellationToken ct = default)
    {
        var stepsDone = 0;
        var warnings = 0;

        Log(log, LogLevel.Info, "=== MEMULAI 1-CLICK FIX PRINTER SHARING ===");

        // 0. Backup registry first (preserve initial snapshot once)
        try
        {
            BackupCurrentRegistry();
            Log(log, LogLevel.Success, "Backup registry tersimpan di folder backups.");
        }
        catch (Exception ex)
        {
            warnings++;
            Log(log, LogLevel.Warning, $"Gagal membuat backup registry: {ex.Message}");
        }

        // 1. Fix 0x0000011b
        if (options.FixError0x11b)
        {
            try
            {
                WriteLocalMachineDword(PrintControlKey, "RpcAuthnLevelPrivacyEnabled", 0);
                stepsDone++;
                Log(log, LogLevel.Success, "Fix 0x0000011b diterapkan (RpcAuthnLevelPrivacyEnabled = 0).");
            }
            catch (Exception ex)
            {
                warnings++;
                Log(log, LogLevel.Error, $"Gagal menerapkan fix 0x0000011b: {ex.Message}");
            }
        }

        // 2. Fix 0x00000709 (Windows 11 RPC over Named Pipes)
        if (options.FixError0x709)
        {
            try
            {
                WriteLocalMachineDword(RpcPolicyKey, "RpcUseNamedPipeProtocol", 1);
                WriteLocalMachineDword(RpcPolicyKey, "RpcProtocols", 7);
                WriteLocalMachineDword(RpcPolicyKey, "RpcAuthentication", 0);
                WriteLocalMachineDword(CurrentVersionWindowsKey, "LegacyDefaultPrinterMode", 1);
                stepsDone++;
                Log(log, LogLevel.Success, "Fix 0x00000709 diterapkan (RPC over Named Pipes + LegacyDefaultPrinterMode).");
            }
            catch (Exception ex)
            {
                warnings++;
                Log(log, LogLevel.Error, $"Gagal menerapkan fix 0x00000709: {ex.Message}");
            }
        }

        // 3. Fix 0x00000bcb & 0x00000005 (Point & Print)
        if (options.FixError0xbcb)
        {
            try
            {
                WriteLocalMachineDword(PointAndPrintKey, "RestrictDriverInstallationToAdministrators", 0);
                WriteLocalMachineDword(PointAndPrintKey, "NoWarningNoElevationOnInstall", 1);
                WriteLocalMachineDword(PointAndPrintKey, "UpdatePromptSettings", 2);
                stepsDone++;
                Log(log, LogLevel.Success, "Fix 0x00000bcb / Point & Print diterapkan.");
            }
            catch (Exception ex)
            {
                warnings++;
                Log(log, LogLevel.Error, $"Gagal menerapkan fix 0x00000bcb: {ex.Message}");
            }
        }

        // 4. Fix Windows 11 24H2 SMB Signing & Guest Logon
        if (options.FixWin11SmbGuest)
        {
            try
            {
                WriteLocalMachineDword(LanmanWorkstationKey, "AllowInsecureGuestAuth", 1);
                WriteLocalMachineDword(LanmanWorkstationKey, "RequireSecuritySignature", 0);
                WriteLocalMachineDword(LanmanServerKey, "RequireSecuritySignature", 0);
                await ShellRunner.RunPowerShellAsync(@"
$ErrorActionPreference = 'SilentlyContinue'
Set-SmbClientConfiguration -RequireSecuritySignature $false -EnableInsecureGuestLogons $true -Force
Set-SmbServerConfiguration -RequireSecuritySignature $false -Force
", 15000, ct);
                stepsDone++;
                Log(log, LogLevel.Success, "Fix Windows 11 24H2 SMB Signing & Guest Auth diterapkan.");
            }
            catch (Exception ex)
            {
                warnings++;
                Log(log, LogLevel.Warning, $"Fix SMB 24H2 selesai dengan peringatan: {ex.Message}");
            }
        }

        // 5. Disable Password Protected Sharing (LAN Tanpa Password)
        if (options.DisablePasswordProtectedSharing)
        {
            try
            {
                WriteLocalMachineDword(LsaKey, "everyoneincludesanonymous", 1);
                WriteLocalMachineDword(LsaKey, "LimitBlankPasswordUse", 0);
                WriteLocalMachineDword(LanmanServerKey, "restrictnullsessaccess", 0);
                stepsDone++;
                Log(log, LogLevel.Success, "Mode sharing LAN tanpa password (Password Protected Sharing OFF) diterapkan.");
            }
            catch (Exception ex)
            {
                warnings++;
                Log(log, LogLevel.Warning, $"Gagal mematikan Password Protected Sharing: {ex.Message}");
            }
        }

        // 6. Network Profile -> Private & Firewall File/Printer Sharing + Network Discovery
        if (options.FixNetworkAndFirewall)
        {
            Log(log, LogLevel.Info, "Mengatur profil jaringan ke Private & membuka Windows Firewall...");
            var netRes = await ShellRunner.RunPowerShellAsync(@"
$ErrorActionPreference = 'SilentlyContinue'
Get-NetConnectionProfile | Where-Object { $_.NetworkCategory -eq 'Public' } | ForEach-Object {
    Set-NetConnectionProfile -InterfaceIndex $_.InterfaceIndex -NetworkCategory Private
}
Enable-NetFirewallRule -Name 'FPS-*'
Enable-NetFirewallRule -Name 'NETDIS-*'
Enable-NetFirewallRule -Name 'CoreNet-Diag-ICMP4-EchoRequest-In'
", 25000, ct);

            if (netRes.IsSuccess)
            {
                stepsDone++;
                Log(log, LogLevel.Success, "Profil jaringan Private & Windows Firewall (SMB/Print/Discovery) diaktifkan.");
            }
            else
            {
                warnings++;
                Log(log, LogLevel.Warning, $"Pengaturan Firewall selesai dengan catatan: {netRes.StdErr}");
            }
        }

        // 7. Critical Services + Spooler Restart & Queue Cleanup
        if (options.FixServicesAndSpooler)
        {
            Log(log, LogLevel.Info, "Mengaktifkan layanan SMB, Network Discovery, dan memperbaiki Print Spooler...");
            var services = new[] { "LanmanServer", "LanmanWorkstation", "FDResPub", "fdPHost", "SSDPSRV", "upnphost" };
            foreach (var svc in services)
            {
                await ShellRunner.RunProcessAsync("sc.exe", $"config {svc} start= auto", 8000, ct);
                TryStartService(svc);
            }

            await RestartSpoolerAndClearQueueAsync(options.ClearStuckSpoolerFiles, log, ct);
            stepsDone++;
        }

        var summary = warnings == 0
            ? $"1-Click Fix selesai sempurna ({stepsDone} modul diperbaiki). Coba share / sambungkan printer sekarang!"
            : $"1-Click Fix selesai ({stepsDone} modul berhasil, {warnings} peringatan). Cek log untuk detail.";

        Log(log, warnings == 0 ? LogLevel.Success : LogLevel.Warning, summary);
        return (true, summary);
    }

    public async Task<(bool Success, string Message)> RestartSpoolerAndClearQueueAsync(
        bool clearStuckFiles,
        IProgress<OperationLogEntry>? log = null,
        CancellationToken ct = default)
    {
        try
        {
            await ShellRunner.RunProcessAsync("sc.exe", "config Spooler start= auto", 8000, ct);

            using (var sc = new ServiceController("Spooler"))
            {
                if (sc.Status is not ServiceControllerStatus.Stopped and not ServiceControllerStatus.StopPending)
                {
                    Log(log, LogLevel.Info, "Menghentikan layanan Print Spooler...");
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
                }
            }

            if (clearStuckFiles)
            {
                var spoolDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "spool",
                    "PRINTERS");

                if (Directory.Exists(spoolDir))
                {
                    var deleted = 0;
                    foreach (var file in Directory.GetFiles(spoolDir))
                    {
                        try
                        {
                            File.Delete(file);
                            deleted++;
                        }
                        catch
                        {
                            // ignore locked
                        }
                    }

                    Log(log, LogLevel.Info, deleted > 0
                        ? $"{deleted} file antrean spooler macet dibersihkan."
                        : "Folder antrean spooler sudah bersih.");
                }
            }

            using (var sc = new ServiceController("Spooler"))
            {
                Log(log, LogLevel.Info, "Menjalankan kembali Print Spooler...");
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
            }

            Log(log, LogLevel.Success, "Print Spooler berhasil di-restart dan berjalan normal.");
            return (true, "Print Spooler berhasil di-restart.");
        }
        catch (Exception ex)
        {
            var err = $"Gagal restart Print Spooler: {ex.Message}";
            Log(log, LogLevel.Error, err);
            return (false, err);
        }
    }

    public async Task<(bool Success, string Message)> RestoreDefaultRegistryAsync(
        IProgress<OperationLogEntry>? log = null,
        CancellationToken ct = default)
    {
        Log(log, LogLevel.Info, "Mengembalikan pengaturan registry printer sharing ke kondisi awal/default...");
        try
        {
            var initialPath = Path.Combine(BackupFolder, "initial-defaults.json");
            if (File.Exists(initialPath))
            {
                var json = await File.ReadAllTextAsync(initialPath, ct);
                var snapshot = JsonSerializer.Deserialize<Dictionary<string, int?>>(json);
                if (snapshot is not null)
                {
                    RestoreValue(PrintControlKey, "RpcAuthnLevelPrivacyEnabled", snapshot);
                    RestoreValue(RpcPolicyKey, "RpcUseNamedPipeProtocol", snapshot);
                    RestoreValue(RpcPolicyKey, "RpcProtocols", snapshot);
                    RestoreValue(RpcPolicyKey, "RpcAuthentication", snapshot);
                    RestoreValue(PointAndPrintKey, "RestrictDriverInstallationToAdministrators", snapshot);
                    RestoreValue(PointAndPrintKey, "NoWarningNoElevationOnInstall", snapshot);
                    RestoreValue(PointAndPrintKey, "UpdatePromptSettings", snapshot);
                    RestoreValue(LanmanWorkstationKey, "AllowInsecureGuestAuth", snapshot);
                    RestoreValue(LanmanWorkstationKey, "RequireSecuritySignature", snapshot);
                    RestoreValue(LanmanServerKey, "RequireSecuritySignature", snapshot);
                    RestoreValue(LanmanServerKey, "restrictnullsessaccess", snapshot);
                    RestoreValue(LsaKey, "everyoneincludesanonymous", snapshot);
                    RestoreValue(LsaKey, "LimitBlankPasswordUse", snapshot);
                    RestoreValue(CurrentVersionWindowsKey, "LegacyDefaultPrinterMode", snapshot);
                }
            }
            else
            {
                DeleteLocalMachineValue(PrintControlKey, "RpcAuthnLevelPrivacyEnabled");
                DeleteLocalMachineValue(RpcPolicyKey, "RpcUseNamedPipeProtocol");
                DeleteLocalMachineValue(RpcPolicyKey, "RpcProtocols");
                DeleteLocalMachineValue(RpcPolicyKey, "RpcAuthentication");
                DeleteLocalMachineValue(PointAndPrintKey, "RestrictDriverInstallationToAdministrators");
                DeleteLocalMachineValue(PointAndPrintKey, "NoWarningNoElevationOnInstall");
                DeleteLocalMachineValue(PointAndPrintKey, "UpdatePromptSettings");
                WriteLocalMachineDword(LanmanWorkstationKey, "AllowInsecureGuestAuth", 0);
                WriteLocalMachineDword(LsaKey, "everyoneincludesanonymous", 0);
                WriteLocalMachineDword(LanmanServerKey, "restrictnullsessaccess", 1);
            }

            await RestartSpoolerAndClearQueueAsync(false, log, ct);
            Log(log, LogLevel.Success, "Pengaturan registry berhasil dikembalikan ke default awal.");
            return (true, "Pengaturan registry berhasil dikembalikan ke default.");
        }
        catch (Exception ex)
        {
            var err = $"Gagal mengembalikan pengaturan: {ex.Message}";
            Log(log, LogLevel.Error, err);
            return (false, err);
        }
    }

    private void BackupCurrentRegistry()
    {
        var snapshot = new Dictionary<string, int?>
        {
            [$"{PrintControlKey}\\RpcAuthnLevelPrivacyEnabled"] = ReadLocalMachineDword(PrintControlKey, "RpcAuthnLevelPrivacyEnabled"),
            [$"{RpcPolicyKey}\\RpcUseNamedPipeProtocol"] = ReadLocalMachineDword(RpcPolicyKey, "RpcUseNamedPipeProtocol"),
            [$"{RpcPolicyKey}\\RpcProtocols"] = ReadLocalMachineDword(RpcPolicyKey, "RpcProtocols"),
            [$"{RpcPolicyKey}\\RpcAuthentication"] = ReadLocalMachineDword(RpcPolicyKey, "RpcAuthentication"),
            [$"{PointAndPrintKey}\\RestrictDriverInstallationToAdministrators"] = ReadLocalMachineDword(PointAndPrintKey, "RestrictDriverInstallationToAdministrators"),
            [$"{PointAndPrintKey}\\NoWarningNoElevationOnInstall"] = ReadLocalMachineDword(PointAndPrintKey, "NoWarningNoElevationOnInstall"),
            [$"{PointAndPrintKey}\\UpdatePromptSettings"] = ReadLocalMachineDword(PointAndPrintKey, "UpdatePromptSettings"),
            [$"{LanmanWorkstationKey}\\AllowInsecureGuestAuth"] = ReadLocalMachineDword(LanmanWorkstationKey, "AllowInsecureGuestAuth"),
            [$"{LanmanWorkstationKey}\\RequireSecuritySignature"] = ReadLocalMachineDword(LanmanWorkstationKey, "RequireSecuritySignature"),
            [$"{LanmanServerKey}\\RequireSecuritySignature"] = ReadLocalMachineDword(LanmanServerKey, "RequireSecuritySignature"),
            [$"{LanmanServerKey}\\restrictnullsessaccess"] = ReadLocalMachineDword(LanmanServerKey, "restrictnullsessaccess"),
            [$"{LsaKey}\\everyoneincludesanonymous"] = ReadLocalMachineDword(LsaKey, "everyoneincludesanonymous"),
            [$"{LsaKey}\\LimitBlankPasswordUse"] = ReadLocalMachineDword(LsaKey, "LimitBlankPasswordUse"),
            [$"{CurrentVersionWindowsKey}\\LegacyDefaultPrinterMode"] = ReadLocalMachineDword(CurrentVersionWindowsKey, "LegacyDefaultPrinterMode")
        };

        var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
        var initialPath = Path.Combine(BackupFolder, "initial-defaults.json");
        if (!File.Exists(initialPath))
        {
            File.WriteAllText(initialPath, json);
        }

        File.WriteAllText(Path.Combine(BackupFolder, "latest-backup.json"), json);
    }

    private static void RestoreValue(string keyPath, string valueName, Dictionary<string, int?> snapshot)
    {
        var fullKey = $"{keyPath}\\{valueName}";
        if (!snapshot.TryGetValue(fullKey, out var original)) return;
        if (original is null)
            DeleteLocalMachineValue(keyPath, valueName);
        else
            WriteLocalMachineDword(keyPath, valueName, original.Value);
    }

    private static int? ReadLocalMachineDword(string subKey, string valueName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKey, false);
            var val = key?.GetValue(valueName);
            return val is int i ? i : (val is not null && int.TryParse(val.ToString(), out var parsed) ? parsed : null);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteLocalMachineDword(string subKey, string valueName, int value)
    {
        using var key = Registry.LocalMachine.CreateSubKey(subKey, true)
            ?? throw new InvalidOperationException($"Tidak dapat membuka registry HKLM\\{subKey}");
        key.SetValue(valueName, value, RegistryValueKind.DWord);
    }

    private static void DeleteLocalMachineValue(string subKey, string valueName)
    {
        using var key = Registry.LocalMachine.OpenSubKey(subKey, true);
        key?.DeleteValue(valueName, false);
    }

    private static ServiceControllerStatus? GetServiceState(string serviceName)
    {
        try
        {
            using var sc = new ServiceController(serviceName);
            return sc.Status;
        }
        catch
        {
            return null;
        }
    }

    private static void TryStartService(string serviceName)
    {
        try
        {
            using var sc = new ServiceController(serviceName);
            if (sc.Status != ServiceControllerStatus.Running)
            {
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(8));
            }
        }
        catch
        {
            // ignore optional discovery service if unavailable on minimal Windows SKUs
        }
    }

    private static void Log(IProgress<OperationLogEntry>? log, LogLevel level, string message) =>
        log?.Report(new OperationLogEntry { Level = level, Message = message });
}
