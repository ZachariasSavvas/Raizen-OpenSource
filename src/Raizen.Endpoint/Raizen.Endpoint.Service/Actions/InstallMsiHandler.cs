using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Raizen.Shared.DTOs;
using Raizen.Shared.Enums;

namespace Raizen.Endpoint.Service.Actions;

/// <summary>
/// Installs an MSI or MSIX package using msiexec.exe with a controlled, auditable
/// set of arguments. No interactive UI is shown (quiet mode).
///
/// Required parameters:
///   PackagePath  — full UNC or local path to the .msi file
///   ProductName  — display name for logging only
///
/// Optional parameters:
///   MsiProperties — additional PROPERTY=VALUE pairs (e.g. "REBOOT=ReallySuppress")
///                   Space-separated; values must not contain semicolons or quotes.
///
/// Security: msiexec.exe is called directly — NOT via cmd or powershell.
/// Path is validated against an allowlist pattern before execution.
/// </summary>
public sealed class InstallMsiHandler(ILogger<InstallMsiHandler> log) : IActionHandler, IPreflightCheck
{
    // Allowlist: UNC paths (\\server\share\file.msi) or local absolute paths with no ..\
    private static readonly Regex AllowedPath = new(
        @"^(\\\\[\w\.\-]+\\[\w\.\-$\\]+|[A-Za-z]:\\(?!.*\.\.)[^""<>|?*\r\n]+)\.msi$",
        RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    // Only allow safe MSI property tokens (UPPER=value, no cmd injection chars)
    private static readonly Regex SafeProperty = new(
        @"^[A-Z_][A-Z0-9_]*=[^;""<>|&\r\n]{0,256}$",
        RegexOptions.None, TimeSpan.FromSeconds(1));

    private static readonly TimeSpan MsiTimeout = TimeSpan.FromMinutes(30);

    public ActionType HandledType => ActionType.InstallMsi;

    public string? Validate(ElevationRequestDto request)
    {
        var path = request.Parameters.GetValueOrDefault("PackagePath", "");
        if (string.IsNullOrWhiteSpace(path)) return "PackagePath parameter is required.";
        return File.Exists(path) ? null : $"Package file not found: {path}";
    }

    public async Task<ActionResult> ExecuteAsync(ElevationRequestDto request, CancellationToken ct)
    {
        var packagePath = request.Parameters.GetValueOrDefault("PackagePath", "");
        var productName = request.Parameters.GetValueOrDefault("ProductName", "Unknown");
        var extraProps = request.Parameters.GetValueOrDefault("MsiProperties", "");

        if (!AllowedPath.IsMatch(packagePath))
            return new ActionResult(false, ErrorMessage: $"PackagePath '{packagePath}' is not an allowed MSI path.");

        if (!File.Exists(packagePath))
            return new ActionResult(false, ErrorMessage: $"Package file not found: {packagePath}");

        // Validate extra properties
        var propArgs = "";
        if (!string.IsNullOrWhiteSpace(extraProps))
        {
            var props = extraProps.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (var prop in props)
            {
                if (!SafeProperty.IsMatch(prop))
                    return new ActionResult(false, ErrorMessage: $"Unsafe MSI property: {prop}");
            }
            propArgs = " " + string.Join(" ", props);
        }

        // Write msiexec verbose log to a temp file for diagnostics on failure
        var msiLogPath = Path.Combine(Path.GetTempPath(), $"raizen-msi-{request.Id:N}.log");

        // msiexec.exe arguments — no shell; double-quote path, quiet install, no reboot, verbose log
        var args = $"/i \"{packagePath}\" /qn /norestart REBOOT=ReallySuppress /l*v \"{msiLogPath}\"{propArgs}";

        log.LogInformation(
            "[Request:{RequestId}] Installing MSI: {ProductName} from {Path}",
            request.Id, productName, packagePath);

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
                $"MSI install of '{productName}' timed out after {MsiTimeout.TotalMinutes} minutes and was terminated.");
        }

        var stderr = await stderrTask;

        if (process.ExitCode is 0 or 3010)
        {
            CleanupLogFile(msiLogPath);
            var reboot = process.ExitCode == 3010 ? " — reboot required" : "";
            log.LogInformation("[Request:{RequestId}] MSI install succeeded (exit {Code}).",
                request.Id, process.ExitCode);
            return new ActionResult(true, ResultMessage: $"Successfully installed '{productName}'{reboot}.");
        }

        var reason = DescribeMsiExitCode(process.ExitCode);
        var logTail = ReadLogTail(msiLogPath, maxLines: 30);
        CleanupLogFile(msiLogPath);

        var errorDetail = $"MSI install of '{productName}' failed: {reason} (exit code {process.ExitCode}).";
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
        1623 => "The language of this installation package is not supported",
        1625 => "This installation is forbidden by system policy",
        1627 => "Function could not be executed",
        1628 => "Invalid or incomplete script",
        1629 => "Install already in an error state from a previous failed install — uninstall first",
        1632 => "The Temp folder is on a drive that is full or is inaccessible",
        1633 => "This installation package is not supported by this processor type",
        1638 => "Another version of this product is already installed",
        1639 => "Invalid command line argument",
        1641 => "The installer has initiated a reboot",
        1642 => "The installer cannot install the upgrade patch because the program being upgraded may be missing or the upgrade patch updates a different version",
        1643 => "The upgrade patch is not allowed by software restriction policy",
        1644 => "One or more customizations are not permitted by system policy",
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
