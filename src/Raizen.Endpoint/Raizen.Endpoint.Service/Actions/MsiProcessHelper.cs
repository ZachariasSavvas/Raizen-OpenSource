using System.Diagnostics;
using System.IO;
using System.Text;

namespace Raizen.Endpoint.Service.Actions;

internal static class MsiProcessHelper
{
    internal static readonly TimeSpan MsiTimeout = TimeSpan.FromMinutes(30);

    internal static string DescribeMsiExitCode(int code) => code switch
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

    internal static string ReadLogTail(string path, int maxLines)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length == 0) return "";

            var buffer = new byte[Math.Min(fs.Length, maxLines * 512L)];
            fs.Seek(-buffer.Length, SeekOrigin.End);
            int bytesRead = fs.Read(buffer, 0, buffer.Length);
            var text = Encoding.UTF8.GetString(buffer, 0, bytesRead);
            var lines = text.Split('\n');

            if (lines.Length > maxLines)
                lines = lines[^maxLines..];
            else if (lines.Length > 1)
                lines = lines[1..];

            return string.Join("\n", lines).TrimEnd();
        }
        catch { return ""; }
    }

    internal static void CleanupLogFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    internal static void TryKill(Process process)
    {
        try { process.Kill(entireProcessTree: true); } catch { }
    }

    internal static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "...";
}
