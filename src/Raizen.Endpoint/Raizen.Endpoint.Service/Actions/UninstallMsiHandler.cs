using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Raizen.Shared.DTOs;
using Raizen.Shared.Enums;

namespace Raizen.Endpoint.Service.Actions;

/// <summary>
/// Uninstalls an MSI package by its product code using msiexec.exe.
/// No interactive UI is shown (quiet mode).
///
/// Required parameters:
///   ProductCode  — MSI product code GUID (e.g. {12345678-1234-1234-1234-123456789ABC})
///   ProductName  — display name for logging only
///
/// Security: msiexec.exe is called directly, NOT via cmd or powershell.
/// Product code is validated as a strict GUID format before execution.
/// </summary>
public sealed class UninstallMsiHandler(ILogger<UninstallMsiHandler> log) : IActionHandler, IPreflightCheck
{
    private static readonly Regex ProductCodePattern = new(
        @"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$",
        RegexOptions.None, TimeSpan.FromSeconds(1));

    private static readonly TimeSpan MsiTimeout = TimeSpan.FromMinutes(30);

    public ActionType HandledType => ActionType.UninstallMsi;

    public string? Validate(ElevationRequestDto request)
    {
        var productCode = request.Parameters.GetValueOrDefault("ProductCode", "");
        if (string.IsNullOrWhiteSpace(productCode))
            return "ProductCode parameter is required.";
        if (!ProductCodePattern.IsMatch(productCode))
            return $"ProductCode '{productCode}' is not a valid MSI product code GUID.";
        return null;
    }

    public async Task<ActionResult> ExecuteAsync(ElevationRequestDto request, CancellationToken ct)
    {
        var productCode = request.Parameters.GetValueOrDefault("ProductCode", "");
        var productName = request.Parameters.GetValueOrDefault("ProductName", "Unknown");

        if (!ProductCodePattern.IsMatch(productCode))
            return new ActionResult(false, ErrorMessage: $"ProductCode '{productCode}' is not a valid MSI product code GUID.");

        var msiLogPath = Path.Combine(Path.GetTempPath(), $"raizen-msi-uninstall-{request.Id:N}.log");
        var args = $"/x \"{productCode}\" /qn /norestart REBOOT=ReallySuppress /l*v \"{msiLogPath}\"";

        log.LogInformation(
            "[Request:{RequestId}] Uninstalling MSI: {ProductName} ({ProductCode})",
            request.Id, productName, productCode);

        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe"),
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start msiexec.exe");

        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(MsiTimeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(process);
            CleanupLogFile(msiLogPath);
            return new ActionResult(false, ErrorMessage:
                $"MSI uninstall of '{productName}' timed out after {MsiTimeout.TotalMinutes} minutes and was terminated.");
        }

        var stderr = await stderrTask;

        if (process.ExitCode is 0 or 3010)
        {
            CleanupLogFile(msiLogPath);
            var reboot = process.ExitCode == 3010 ? "; reboot required" : "";
            log.LogInformation("[Request:{RequestId}] MSI uninstall succeeded (exit {Code}).",
                request.Id, process.ExitCode);
            return new ActionResult(true, ResultMessage: $"Successfully uninstalled '{productName}'{reboot}.");
        }

        var reason = DescribeMsiExitCode(process.ExitCode);
        var logTail = ReadLogTail(msiLogPath, maxLines: 30);
        CleanupLogFile(msiLogPath);

        var errorDetail = $"MSI uninstall of '{productName}' failed: {reason} (exit code {process.ExitCode}).";
        if (!string.IsNullOrWhiteSpace(stderr))
            errorDetail += $"\nStderr: {Truncate(stderr, 500)}";
        if (!string.IsNullOrWhiteSpace(logTail))
            errorDetail += $"\nInstaller log (last lines):\n{logTail}";

        log.LogError("[Request:{RequestId}] {Error}", request.Id, errorDetail);
        return new ActionResult(false, ErrorMessage: errorDetail);
    }

    private static string DescribeMsiExitCode(int code) => code switch
    {
        1601 => "The Windows Installer service could not be accessed",
        1602 => "User cancelled installation",
        1603 => "Fatal error during installation (check log for details)",
        1604 => "Installation suspended, incomplete",
        1605 => "This action is only valid for products that are currently installed",
        1618 => "Another MSI installation is already in progress",
        1619 => "This installation package could not be opened — verify the file exists and is accessible",
        1620 => "This installation package could not be opened — contact the application vendor",
        1625 => "This installation is forbidden by system policy",
        1627 => "Function could not be executed",
        1632 => "The Temp folder is on a drive that is full or is inaccessible",
        1638 => "Another version of this product is already installed",
        1641 => "The installer has initiated a reboot",
        _    => "Unknown error",
    };

    private static string ReadLogTail(string path, int maxLines)
    {
        try
        {
            if (!File.Exists(path)) return "";
            var lines = File.ReadAllLines(path);
            var tail = lines.Skip(Math.Max(0, lines.Length - maxLines)).ToArray();
            return string.Join("\n", tail);
        }
        catch { return ""; }
    }

    private static void CleanupLogFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryKill(Process process)
    {
        try { process.Kill(entireProcessTree: true); } catch { }
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "...";
}
