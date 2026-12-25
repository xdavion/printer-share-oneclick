using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.ServiceProcess;
using System.Text.Json;
using System.Text.RegularExpressions;
using PrinterShareOneClick.Models;

namespace PrinterShareOneClick.Services;

public sealed class PrinterService
{
    public static string GetMachineName() => Environment.MachineName;

    public static string GetLocalIpv4Address()
    {
        try
        {
            string? fallback = null;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;

                var desc = nic.Description.ToLowerInvariant();
                var isVirtual = desc.Contains("virtual") || desc.Contains("vmware") ||
                                desc.Contains("hyper-v") || desc.Contains("vbox") ||
                                desc.Contains("wsl") || desc.Contains("tailscale") ||
                                desc.Contains("zerotier") || desc.Contains("vpn");

                var ipProps = nic.GetIPProperties();
                var hasGateway = ipProps.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !g.Address.Equals(IPAddress.Any));

                foreach (var unicast in ipProps.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = unicast.Address.ToString();
                    if (ip.StartsWith("169.254.") || ip.StartsWith("127.")) continue;

                    if (!isVirtual && hasGateway) return ip;
                    fallback ??= ip;
                }
            }

            return fallback ?? "127.0.0.1";
        }
        catch
        {
            return "127.0.0.1";
        }
    }

    public static string SanitizeShareName(string printerName)
    {
        if (string.IsNullOrWhiteSpace(printerName)) return "SharedPrinter";

        var cleaned = Regex.Replace(printerName.Trim(), @"[^A-Za-z0-9_\-\.]", "_");
        cleaned = Regex.Replace(cleaned, @"_+", "_").Trim('_');
        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = "SharedPrinter";
        if (cleaned.Length > 28) cleaned = cleaned[..28].TrimEnd('_');
        return cleaned;
    }

    public async Task<List<PrinterItem>> GetPrintersAsync(CancellationToken ct = default)
    {
        var pcName = GetMachineName();
        var ip = GetLocalIpv4Address();

        const string script = @"
$ErrorActionPreference = 'SilentlyContinue'
$defaultName = (Get-CimInstance -ClassName Win32_Printer | Where-Object { $_.Default -eq $true } | Select-Object -First 1).Name
$printers = Get-Printer
if ($printers) {
    $result = foreach ($p in $printers) {
        $jobs = @(Get-PrintJob -PrinterName $p.Name -ErrorAction SilentlyContinue).Count
        [PSCustomObject]@{
            Name = [string]$p.Name
            ShareName = [string]$p.ShareName
            Shared = [bool]$p.Shared
            DriverName = [string]$p.DriverName
            PortName = [string]$p.PortName
            Status = [string]$p.PrinterStatus
            JobCount = [int]$jobs
            IsDefault = ($p.Name -eq $defaultName)
            IsNetwork = ($p.Type -eq 'Connection' -or $p.Name -like '\\*')
        }
    }
    @($result) | ConvertTo-Json -Depth 3 -Compress
} else {
    $cim = Get-CimInstance -ClassName Win32_Printer
    $result = foreach ($p in $cim) {
        [PSCustomObject]@{
            Name = [string]$p.Name
            ShareName = [string]$p.ShareName
            Shared = [bool]$p.Shared
            DriverName = [string]$p.DriverName
            PortName = [string]$p.PortName
            Status = if ($p.WorkOffline) { 'Offline' } else { 'Normal' }
            JobCount = 0
            IsDefault = [bool]$p.Default
            IsNetwork = [bool]$p.Network
        }
    }
    @($result) | ConvertTo-Json -Depth 3 -Compress
}
";
        var res = await ShellRunner.RunPowerShellAsync(script, 25000, ct);
        var list = new List<PrinterItem>();

        if (string.IsNullOrWhiteSpace(res.StdOut)) return list;

        var jsonStart = res.StdOut.IndexOfAny(['[', '{']);
        if (jsonStart < 0) return list;

        var json = res.StdOut[jsonStart..].Trim();
        using var doc = JsonDocument.Parse(json);

        IEnumerable<JsonElement> elements = doc.RootElement.ValueKind == JsonValueKind.Array
            ? doc.RootElement.EnumerateArray()
            : [doc.RootElement];

        foreach (var el in elements)
        {
            var name = GetStr(el, "Name");
            if (string.IsNullOrWhiteSpace(name)) continue;

            var isShared = GetBool(el, "Shared");
            var shareName = GetStr(el, "ShareName");
            var statusRaw = GetStr(el, "Status");

            list.Add(new PrinterItem
            {
                Name = name,
                ShareName = shareName,
                IsShared = isShared,
                DriverName = GetStr(el, "DriverName"),
                PortName = GetStr(el, "PortName"),
                StatusText = TranslatePrinterStatus(statusRaw),
                JobCount = GetInt(el, "JobCount"),
                IsDefault = GetBool(el, "IsDefault"),
                IsNetworkPrinter = GetBool(el, "IsNetwork"),
                UncByName = isShared && !string.IsNullOrWhiteSpace(shareName) ? $@"\\{pcName}\{shareName}" : string.Empty,
                UncByIp = isShared && !string.IsNullOrWhiteSpace(shareName) ? $@"\\{ip}\{shareName}" : string.Empty
            });
        }

        // Put physical/local shared & non-virtual printers first
        return list
            .OrderByDescending(p => !IsVirtualPrinter(p.Name))
            .ThenByDescending(p => p.IsShared)
            .ThenByDescending(p => p.IsDefault)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<(bool Success, string ShareName, string Message)> SharePrinterOneClickAsync(
        string printerName,
        string? customShareName,
        IProgress<OperationLogEntry>? log = null,
        CancellationToken ct = default)
    {
        var shareName = string.IsNullOrWhiteSpace(customShareName)
            ? SanitizeShareName(printerName)
            : SanitizeShareName(customShareName);

        Log(log, LogLevel.Info, $"Memulai 1-Click Share untuk printer '{printerName}' (ShareName: {shareName})...");

        // 1. Ensure Spooler & LanmanServer are running
        EnsureServiceRunning("Spooler", log);
        EnsureServiceRunning("LanmanServer", log);
        EnsureServiceRunning("FDResPub", log);

        // 2. Ensure Firewall allows File & Printer Sharing + Network Profile Private
        Log(log, LogLevel.Info, "Mengaktifkan aturan Windows Firewall untuk File & Printer Sharing...");
        var fwScript = @"
$ErrorActionPreference = 'SilentlyContinue'
Get-NetConnectionProfile | Where-Object { $_.NetworkCategory -eq 'Public' } | ForEach-Object {
    Set-NetConnectionProfile -InterfaceIndex $_.InterfaceIndex -NetworkCategory Private
}
Enable-NetFirewallRule -Name 'FPS-*'
Enable-NetFirewallRule -Name 'NETDIS-*'
";
        await ShellRunner.RunPowerShellAsync(fwScript, 20000, ct);

        // 3. Share the printer
        var pEsc = ShellRunner.EscapePsSingleQuoted(printerName);
        var sEsc = ShellRunner.EscapePsSingleQuoted(shareName);
        var shareScript = $@"
$ErrorActionPreference = 'Stop'
Set-Printer -Name '{pEsc}' -Shared $true -ShareName '{sEsc}'
$check = Get-Printer -Name '{pEsc}'
if (-not $check.Shared) {{
    throw 'Printer belum berstatus Shared setelah Set-Printer.'
}}
Write-Output $check.ShareName
";
        var res = await ShellRunner.RunPowerShellAsync(shareScript, 20000, ct);
        if (!res.IsSuccess)
        {
            // Fallback via WMI Win32_Printer
            Log(log, LogLevel.Warning, $"Set-Printer gagal ({res.StdErr}), mencoba fallback WMI...");
            var wmiScript = $@"
$ErrorActionPreference = 'Stop'
$p = Get-CimInstance -ClassName Win32_Printer | Where-Object {{ $_.Name -eq '{pEsc}' }} | Select-Object -First 1
if (-not $p) {{ throw 'Printer tidak ditemukan di WMI.' }}
$p | Set-CimInstance -Property @{{ Shared = $true; ShareName = '{sEsc}' }}
Write-Output '{sEsc}'
";
            res = await ShellRunner.RunPowerShellAsync(wmiScript, 20000, ct);
        }

        if (!res.IsSuccess)
        {
            var err = string.IsNullOrWhiteSpace(res.StdErr) ? "Gagal membagikan printer." : res.StdErr;
            Log(log, LogLevel.Error, $"Gagal share printer: {err}");
            return (false, shareName, err);
        }

        var ip = GetLocalIpv4Address();
        var pc = GetMachineName();
        var msg = $@"Berhasil dibagikan! Alamat akses: \\{ip}\{shareName} atau \\{pc}\{shareName}";
        Log(log, LogLevel.Success, msg);
        return (true, shareName, msg);
    }

    public async Task<(bool Success, string Message)> UnsharePrinterAsync(
        string printerName,
        IProgress<OperationLogEntry>? log = null,
        CancellationToken ct = default)
    {
        var pEsc = ShellRunner.EscapePsSingleQuoted(printerName);
        Log(log, LogLevel.Info, $"Menghentikan sharing printer '{printerName}'...");

        var res = await ShellRunner.RunPowerShellAsync(
            $"$ErrorActionPreference = 'Stop'; Set-Printer -Name '{pEsc}' -Shared $false",
            20000,
            ct);

        if (!res.IsSuccess)
        {
            var err = string.IsNullOrWhiteSpace(res.StdErr) ? "Gagal menghentikan sharing." : res.StdErr;
            Log(log, LogLevel.Error, err);
            return (false, err);
        }

        Log(log, LogLevel.Success, $"Sharing printer '{printerName}' berhasil dimatikan.");
        return (true, "Sharing printer berhasil dimatikan.");
    }

    public async Task<(bool Success, string Message)> PrintTestPageAsync(
        string printerName,
        IProgress<OperationLogEntry>? log = null,
        CancellationToken ct = default)
    {
        var pEsc = ShellRunner.EscapePsSingleQuoted(printerName);
        Log(log, LogLevel.Info, $"Mengirim halaman uji coba (Test Page) ke '{printerName}'...");

        var script = $@"
$ErrorActionPreference = 'Stop'
$p = Get-CimInstance -ClassName Win32_Printer | Where-Object {{ $_.Name -eq '{pEsc}' }} | Select-Object -First 1
if (-not $p) {{ throw 'Printer tidak ditemukan.' }}
$r = Invoke-CimMethod -InputObject $p -MethodName PrintTestPage
if ($r.ReturnValue -ne 0) {{ throw ('PrintTestPage gagal dengan kode: ' + $r.ReturnValue) }}
";
        var res = await ShellRunner.RunPowerShellAsync(script, 20000, ct);
        if (!res.IsSuccess)
        {
            var err = string.IsNullOrWhiteSpace(res.StdErr) ? "Gagal mengirim Test Page." : res.StdErr;
            Log(log, LogLevel.Error, err);
            return (false, err);
        }

        Log(log, LogLevel.Success, $"Test Page dikirim ke '{printerName}'.");
        return (true, "Test Page berhasil dikirim.");
    }

    public async Task<(bool Success, string Message)> ClearPrinterQueueAsync(
        string printerName,
        IProgress<OperationLogEntry>? log = null,
        CancellationToken ct = default)
    {
        var pEsc = ShellRunner.EscapePsSingleQuoted(printerName);
        Log(log, LogLevel.Info, $"Membersihkan antrean cetak untuk '{printerName}'...");

        var script = $@"
$ErrorActionPreference = 'SilentlyContinue'
$jobs = @(Get-PrintJob -PrinterName '{pEsc}')
foreach ($j in $jobs) {{ Remove-PrintJob -InputObject $j }}
Write-Output $jobs.Count
";
        var res = await ShellRunner.RunPowerShellAsync(script, 20000, ct);
        var count = int.TryParse(res.StdOut.Trim(), out var c) ? c : 0;
        var msg = count > 0
            ? $"{count} antrean cetak pada '{printerName}' berhasil dibersihkan."
            : $"Tidak ada antrean cetak macet pada '{printerName}'.";
        Log(log, LogLevel.Success, msg);
        return (true, msg);
    }

    public async Task<(bool Success, string Message)> SetDefaultPrinterAsync(
        string printerName,
        IProgress<OperationLogEntry>? log = null,
        CancellationToken ct = default)
    {
        var pEsc = ShellRunner.EscapePsSingleQuoted(printerName);
        var script = $@"
$ErrorActionPreference = 'Stop'
$p = Get-CimInstance -ClassName Win32_Printer | Where-Object {{ $_.Name -eq '{pEsc}' }} | Select-Object -First 1
if (-not $p) {{ throw 'Printer tidak ditemukan.' }}
Invoke-CimMethod -InputObject $p -MethodName SetDefaultPrinter | Out-Null
";
        var res = await ShellRunner.RunPowerShellAsync(script, 15000, ct);
        if (!res.IsSuccess)
        {
            var err = string.IsNullOrWhiteSpace(res.StdErr) ? "Gagal mengatur printer default." : res.StdErr;
            Log(log, LogLevel.Error, err);
            return (false, err);
        }

        Log(log, LogLevel.Success, $"'{printerName}' diatur sebagai Default Printer.");
        return (true, "Printer default berhasil diubah.");
    }

    public async Task<HostConnectivityResult> TestHostConnectivityAsync(string rawHost, CancellationToken ct = default)
    {
        var host = NormalizeHost(rawHost);
        if (string.IsNullOrWhiteSpace(host))
        {
            return new HostConnectivityResult("", false, -1, false, "Masukkan IP atau nama komputer Host.");
        }

        var pingOk = false;
        long pingMs = -1;
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host, 2500);
            if (reply.Status == IPStatus.Success)
            {
                pingOk = true;
                pingMs = reply.RoundtripTime;
            }
        }
        catch
        {
            pingOk = false;
        }

        var smbOpen = false;
        try
        {
            using var tcp = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(3000);
            await tcp.ConnectAsync(host, 445, timeoutCts.Token);
            smbOpen = tcp.Connected;
        }
        catch
        {
            smbOpen = false;
        }

        var summary = (pingOk, smbOpen) switch
        {
            (true, true) => $"Terhubung! Ping {pingMs} ms & Port 445 (SMB Sharing) TERBUKA.",
            (false, true) => "Port 445 (SMB Sharing) TERBUKA (ICMP Ping diblokir firewall, tetap bisa sharing).",
            (true, false) => $"Ping {pingMs} ms OK, tetapi Port 445 (SMB) TERTUTUP. Jalankan 1-Click Fix di PC Host!",
            _ => "PC Host tidak merespons Ping maupun Port 445. Pastikan satu jaringan LAN/Wi-Fi & Firewall Host sudah dibuka."
        };

        return new HostConnectivityResult(host, pingOk, pingMs, smbOpen, summary);
    }

    public async Task<(List<RemotePrinterItem> Printers, string Message)> DiscoverRemotePrintersAsync(
        string rawHost,
        string? username = null,
        string? password = null,
        IProgress<OperationLogEntry>? log = null,
        CancellationToken ct = default)
    {
        var host = NormalizeHost(rawHost);
        var found = new List<RemotePrinterItem>();
        if (string.IsNullOrWhiteSpace(host))
        {
            return (found, "Masukkan IP atau nama PC Host terlebih dahulu.");
        }

        Log(log, LogLevel.Info, $"Mencari printer yang dibagikan di \\\\{host}...");

        if (!string.IsNullOrWhiteSpace(username))
        {
            await SaveCredentialAsync(host, username, password ?? string.Empty, log, ct);
        }

        // Method 1: net view \\host
        var viewRes = await ShellRunner.RunProcessAsync("net.exe", $"view \\\\{host}", 15000, ct);
        if (viewRes.IsSuccess && !string.IsNullOrWhiteSpace(viewRes.StdOut))
        {
            var lines = viewRes.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                // Matches lines like: "EPSON_L3210          Print   EPSON L3210 Series"
                var match = Regex.Match(line, @"^(.+?)\s{2,}(Print|Cetak)\s*(.*)$", RegexOptions.IgnoreCase);
                if (match.Success)
                {
                    var share = match.Groups[1].Value.Trim();
                    var remark = match.Groups[3].Value.Trim();
                    if (!string.IsNullOrWhiteSpace(share))
                    {
                        found.Add(new RemotePrinterItem
                        {
                            Host = host,
                            ShareName = share,
                            Remark = string.IsNullOrWhiteSpace(remark) ? "Shared Printer" : remark
                        });
                    }
                }
            }
        }

        // Method 2: PowerShell Get-Printer -ComputerName (fallback if net view blocked or empty)
        if (found.Count == 0)
        {
            var hEsc = ShellRunner.EscapePsSingleQuoted(host);
            var psRes = await ShellRunner.RunPowerShellAsync($@"
$ErrorActionPreference = 'SilentlyContinue'
$p = Get-Printer -ComputerName '{hEsc}' | Where-Object {{ $_.Shared -eq $true }}
if ($p) {{
    @($p | ForEach-Object {{ [PSCustomObject]@{{ ShareName = [string]$_.ShareName; Remark = [string]$_.Name }} }}) | ConvertTo-Json -Compress
}}
", 15000, ct);

            if (!string.IsNullOrWhiteSpace(psRes.StdOut))
            {
                var idx = psRes.StdOut.IndexOfAny(['[', '{']);
                if (idx >= 0)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(psRes.StdOut[idx..]);
                        IEnumerable<JsonElement> items = doc.RootElement.ValueKind == JsonValueKind.Array
                            ? doc.RootElement.EnumerateArray()
                            : [doc.RootElement];

                        foreach (var item in items)
                        {
                            var share = GetStr(item, "ShareName");
                            if (!string.IsNullOrWhiteSpace(share) && !found.Any(f => f.ShareName.Equals(share, StringComparison.OrdinalIgnoreCase)))
                            {
                                found.Add(new RemotePrinterItem
                                {
                                    Host = host,
                                    ShareName = share,
                                    Remark = GetStr(item, "Remark")
                                });
                            }
                        }
                    }
                    catch
                    {
                        // ignore parse error
                    }
                }
            }
        }

        if (found.Count > 0)
        {
            var msg = $"Ditemukan {found.Count} shared printer di \\\\{host}.";
            Log(log, LogLevel.Success, msg);
            return (found, msg);
        }

        var failReason = !string.IsNullOrWhiteSpace(viewRes.StdErr)
            ? viewRes.StdErr.Replace("\r", " ").Replace("\n", " ").Trim()
            : $"Tidak ada printer yang dibagikan di \\\\{host} atau akses ditolak. Coba jalankan 1-Click Fix di PC ini & PC Host.";
        Log(log, LogLevel.Warning, failReason);
        return (found, failReason);
    }

    public async Task<(bool Success, string Message)> ConnectRemotePrinterAsync(
        string uncPath,
        string? username = null,
        string? password = null,
        bool setAsDefault = true,
        IProgress<OperationLogEntry>? log = null,
        CancellationToken ct = default)
    {
        var normalized = uncPath.Trim();
        if (!normalized.StartsWith(@"\\"))
        {
            normalized = @"\\" + normalized.TrimStart('\\');
        }

        var parts = normalized.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return (false, @"Format alamat printer harus \\IP_ATAU_HOST\NamaShare (contoh: \\192.168.1.10\Epson_L3210).");
        }

        var host = parts[0];
        if (!string.IsNullOrWhiteSpace(username))
        {
            await SaveCredentialAsync(host, username, password ?? string.Empty, log, ct);
        }

        Log(log, LogLevel.Info, $"Menyambungkan printer jaringan {normalized}...");
        var uEsc = ShellRunner.EscapePsSingleQuoted(normalized);
        var addRes = await ShellRunner.RunPowerShellAsync(
            $"$ErrorActionPreference = 'Stop'; Add-Printer -ConnectionName '{uEsc}'",
            45000,
            ct);

        if (!addRes.IsSuccess)
        {
            Log(log, LogLevel.Warning, $"Add-Printer gagal ({addRes.StdErr}), mencoba rundll32 PrintUI...");
            var uiRes = await ShellRunner.RunProcessAsync(
                "rundll32.exe",
                $"printui.dll,PrintUIEntry /in /n \"{normalized}\"",
                45000,
                ct);

            if (!uiRes.IsSuccess)
            {
                var err = !string.IsNullOrWhiteSpace(addRes.StdErr) ? addRes.StdErr : uiRes.StdErr;
                if (string.IsNullOrWhiteSpace(err)) err = "Gagal menyambungkan printer jaringan. Jalankan 1-Click Fix terlebih dahulu.";
                Log(log, LogLevel.Error, $"Gagal menyambungkan {normalized}: {err}");
                return (false, err);
            }
        }

        if (setAsDefault)
        {
            await ShellRunner.RunProcessAsync("rundll32.exe", $"printui.dll,PrintUIEntry /y /n \"{normalized}\"", 15000, ct);
        }

        var msg = $"Berhasil tersambung ke printer {normalized}!";
        Log(log, LogLevel.Success, msg);
        return (true, msg);
    }

    private static async Task SaveCredentialAsync(
        string host,
        string username,
        string password,
        IProgress<OperationLogEntry>? log,
        CancellationToken ct)
    {
        Log(log, LogLevel.Info, $"Menyimpan kredensial jaringan untuk {host}...");
        await ShellRunner.RunProcessAsync(
            "cmdkey.exe",
            $"/add:{host} /user:\"{username}\" /pass:\"{password}\"",
            10000,
            ct);
    }

    private static void EnsureServiceRunning(string serviceName, IProgress<OperationLogEntry>? log)
    {
        try
        {
            using var sc = new ServiceController(serviceName);
            if (sc.Status != ServiceControllerStatus.Running)
            {
                Log(log, LogLevel.Info, $"Menjalankan layanan Windows '{serviceName}'...");
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
            }
        }
        catch (Exception ex)
        {
            Log(log, LogLevel.Warning, $"Layanan '{serviceName}': {ex.Message}");
        }
    }

    public static string NormalizeHost(string raw)
    {
        var trimmed = raw.Trim().TrimStart('\\');
        var slash = trimmed.IndexOf('\\');
        return slash > 0 ? trimmed[..slash] : trimmed;
    }

    private static bool IsVirtualPrinter(string name)
    {
        var n = name.ToLowerInvariant();
        return n.Contains("microsoft print to pdf") ||
               n.Contains("microsoft xps") ||
               n.Contains("onenote") ||
               n.Contains("fax") ||
               n.Contains("anydesk") ||
               n.Contains("rustdesk") ||
               n.Contains("adobe pdf") ||
               n.Contains("foxit");
    }

    private static string TranslatePrinterStatus(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Siap";
        return raw.ToLowerInvariant() switch
        {
            "normal" or "idle" or "0" => "Siap",
            "printing" => "Mencetak",
            "offline" => "Offline",
            "paused" => "Dijeda",
            "error" => "Error",
            "paperout" => "Kertas Habis",
            "paperjam" => "Kertas Macet",
            _ => raw
        };
    }

    private static string GetStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static bool GetBool(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.True;

    private static int GetInt(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.TryGetInt32(out var i) ? i : 0;

    private static void Log(IProgress<OperationLogEntry>? log, LogLevel level, string message) =>
        log?.Report(new OperationLogEntry { Level = level, Message = message });
}
