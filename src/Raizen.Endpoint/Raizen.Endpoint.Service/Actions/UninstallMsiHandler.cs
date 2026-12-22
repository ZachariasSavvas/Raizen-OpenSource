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
        timeoutCts.CancelAfter(MsiProcessHelper.MsiTimeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            MsiProcessHelper.TryKill(process);
            try { await Task.WhenAll(stderrTask, stdoutTask); } catch { }
            MsiProcessHelper.CleanupLogFile(msiLogPath);
            return new ActionResult(false, ErrorMessage:
                $"MSI uninstall of '{productName}' timed out after {MsiProcessHelper.MsiTimeout.TotalMinutes} minutes and was terminated.");
        }

        await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode is 0 or 3010)
        {
            MsiProcessHelper.CleanupLogFile(msiLogPath);
            var reboot = process.ExitCode == 3010 ? "; reboot required" : "";
            log.LogInformation("[Request:{RequestId}] MSI uninstall succeeded (exit {Code}).",
                request.Id, process.ExitCode);
            return new ActionResult(true, ResultMessage: $"Successfully uninstalled '{productName}'{reboot}.");
        }

        var reason = MsiProcessHelper.DescribeMsiExitCode(process.ExitCode);
        var logTail = MsiProcessHelper.ReadLogTail(msiLogPath, maxLines: 30);
        MsiProcessHelper.CleanupLogFile(msiLogPath);

        var errorDetail = $"MSI uninstall of '{productName}' failed: {reason} (exit code {process.ExitCode}).";
        if (!string.IsNullOrWhiteSpace(stderr))
            errorDetail += $"\nStderr: {MsiProcessHelper.Truncate(stderr, 500)}";
        if (!string.IsNullOrWhiteSpace(logTail))
            errorDetail += $"\nInstaller log (last lines):\n{logTail}";

        log.LogError("[Request:{RequestId}] {Error}", request.Id, errorDetail);
        return new ActionResult(false, ErrorMessage: errorDetail);
    }

}
