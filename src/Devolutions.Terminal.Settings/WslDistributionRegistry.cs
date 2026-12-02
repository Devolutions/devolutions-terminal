using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Devolutions.Terminal.Settings;

// Reads registered WSL distributions the way Windows Terminal does, without
// starting wsl.exe. Its inbox stub exists even when WSL is not installed, and
// the previous five-second timeout still delayed every profile load.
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
                distribution.GetValue("State") is not int state ||
                state != InstalledState)
            {
                continue;
            }

            names.Add(name);
        }

        return names;
    }
}
