namespace PrinterShareOneClick.Models;

public sealed class PrinterItem
{
    public string Name { get; set; } = string.Empty;
    public string ShareName { get; set; } = string.Empty;
    public bool IsShared { get; set; }
    public string DriverName { get; set; } = string.Empty;
    public string PortName { get; set; } = string.Empty;
    public string StatusText { get; set; } = "Siap";
    public int JobCount { get; set; }
    public bool IsDefault { get; set; }
    public bool IsNetworkPrinter { get; set; }
    public string UncByName { get; set; } = string.Empty;
    public string UncByIp { get; set; } = string.Empty;

    public string ShareStatusBadge => IsShared ? "DIBAGIKAN" : "BELUM SHARE";
    public string ShareActionLabel => IsShared ? "Hentikan Share" : "1-Click Share";
    public string DisplayUnc => IsShared ? UncByIp : "-";
}

public enum HealthStatus
{
    Ok,
    Warning,
    Error
}

public sealed class HealthCheckItem
{
    public string Key { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public HealthStatus Status { get; init; }
    public string StatusLabel => Status switch
    {
        HealthStatus.Ok => "AMAN",
        HealthStatus.Warning => "PERINGATAN",
        _ => "PERLU FIX"
    };
    public string Detail { get; init; } = string.Empty;
}

public sealed class FixOptions
{
    public bool FixError0x11b { get; set; } = true;
    public bool FixError0x709 { get; set; } = true;
    public bool FixError0xbcb { get; set; } = true;
    public bool FixWin11SmbGuest { get; set; } = true;
    public bool DisablePasswordProtectedSharing { get; set; } = true;
    public bool FixNetworkAndFirewall { get; set; } = true;
    public bool FixServicesAndSpooler { get; set; } = true;
    public bool ClearStuckSpoolerFiles { get; set; } = true;
}

public sealed class RemotePrinterItem
{
    public string Host { get; init; } = string.Empty;
    public string ShareName { get; init; } = string.Empty;
    public string Remark { get; init; } = string.Empty;
    public string UncPath => $"\\\\{Host}\\{ShareName}";
}

public enum LogLevel
{
    Info,
    Success,
    Warning,
    Error
}

public sealed class OperationLogEntry
{
    public string Timestamp { get; } = DateTime.Now.ToString("HH:mm:ss");
    public LogLevel Level { get; init; } = LogLevel.Info;
    public string Message { get; init; } = string.Empty;

    public string Prefix => Level switch
    {
        LogLevel.Success => "[OK]",
        LogLevel.Warning => "[WARN]",
        LogLevel.Error => "[ERR]",
        _ => "[INFO]"
    };

    public string Formatted => $"[{Timestamp}] {Prefix} {Message}";
}

public sealed record HostConnectivityResult(
    string Host,
    bool PingSuccess,
    long PingMs,
    bool SmbPort445Open,
    string Summary
);
