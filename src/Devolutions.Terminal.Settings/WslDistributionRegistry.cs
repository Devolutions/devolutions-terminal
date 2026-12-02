using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace Devolutions.Terminal.Settings;

// Reads registered WSL distributions the way Windows Terminal does, without
// starting wsl.exe. The inbox wsl.exe stub is present even when WSL is not
// installed, and it can take up to a minute to report that.
public static class WslDistributionRegistry
{
    public const string LxssKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Lxss";

    // LxssDistributionStateInstalled; other states are transient
    // (installing, uninstalling, converting) and hidden by `wsl --list`.
    private const int InstalledState = 1;

    public static IReadOnlyList<string> ReadInstalledDistributionNames(string keyPath = LxssKeyPath) =>
        OperatingSystem.IsWindows() ? ReadFromCurrentUser(keyPath) : [];

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<string> ReadFromCurrentUser(string keyPath)
    {
        try
        {
            using var lxss = Registry.CurrentUser.OpenSubKey(keyPath);
            if (lxss is null)
            {
                return [];
            }

            var names = new List<string>();
            foreach (var subKeyName in lxss.GetSubKeyNames())
            {
                if (!Guid.TryParseExact(subKeyName, "B", out _))
                {
                    continue;
                }

                using var distribution = lxss.OpenSubKey(subKeyName);
                if (distribution?.GetValue("DistributionName") is not string name ||
                    string.IsNullOrWhiteSpace(name) ||
                    distribution.GetValue("State") is int state && state != InstalledState)
                {
                    continue;
                }

                names.Add(name);
            }

            return names;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return [];
        }
    }
}
