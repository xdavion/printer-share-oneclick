using System.Diagnostics;
using System.Text;

namespace PrinterShareOneClick.Services;

public sealed record CommandResult(int ExitCode, string StdOut, string StdErr)
{
    public bool IsSuccess => ExitCode == 0;
}

public static class ShellRunner
{
    public static async Task<CommandResult> RunPowerShellAsync(
        string script,
        int timeoutMs = 45000,
        CancellationToken ct = default)
    {
        // Force UTF-8 output so printer names and Indonesian/English messages parse cleanly.
        var wrapped = "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " +
                      "$OutputEncoding = [System.Text.Encoding]::UTF8; " +
                      script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wrapped));
        return await RunProcessAsync(
            "powershell.exe",
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            timeoutMs,
            ct);
    }

    public static async Task<CommandResult> RunProcessAsync(
        string fileName,
        string arguments,
        int timeoutMs = 30000,
        CancellationToken ct = default)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null) stdout.AppendLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) stderr.AppendLine(e.Data);
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(timeoutMs);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore cleanup failure
            }

            if (ct.IsCancellationRequested) throw;
            return new CommandResult(-1, stdout.ToString().Trim(), "Proses melebihi batas waktu (timeout).");
        }

        return new CommandResult(process.ExitCode, stdout.ToString().Trim(), stderr.ToString().Trim());
    }

    public static string EscapePsSingleQuoted(string value) => value.Replace("'", "''");
}
