using System.Diagnostics;

namespace DotNetUninstall.Core.Accounts;

/// <summary>
/// The account that owns the current graphical session.
/// </summary>
/// <remarks>
/// Needed because <c>SUDO_USER</c> does not always survive: launching through LaunchServices (for
/// example <c>sudo open -a …</c>) hands the process to <c>launchd</c>, which starts it without the
/// invoking environment. Without a fallback the app would search root's home and report a
/// user-scoped toolchain manager as missing.
/// </remarks>
public static class ConsoleSession
{
    /// <summary>
    /// The console owner, or null when there is none (for example at the login window, where the
    /// console belongs to root and tells us nothing).
    /// </summary>
    public static string? CurrentUser()
    {
        if (!OperatingSystem.IsMacOS())
        {
            // Windows elevation keeps the same account, and Linux desktops are not a target yet.
            return null;
        }

        try
        {
            var startInfo = new ProcessStartInfo("stat", "-f %Su /dev/console")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return null;
            }

            // Wait first: ReadToEnd has no timeout and would hang with the process.
            if (!process.WaitForExit(2000))
            {
                process.Kill();
                return null;
            }

            var output = process.StandardOutput.ReadToEnd().Trim();

            return string.IsNullOrWhiteSpace(output) || output == "root" ? null : output;
        }
        catch
        {
            return null;
        }
    }
}
