namespace Devolutions.Terminal.Settings;

public sealed class WslDistroProfileGenerator : IDynamicProfileGenerator
{
    private const string ProfileIcon =
        "ms-appx:///ProfileIcons/{9acb9455-ca41-5af7-950f-6bca1bc9722f}.png";
    private readonly DynamicProfileEnvironment _environment;

    public WslDistroProfileGenerator(DynamicProfileEnvironment? environment = null)
    {
        _environment = environment ?? new DynamicProfileEnvironment();
    }

    public string Source => DynamicProfileSource.Wsl;
    public string DisplayName => "Windows Subsystem for Linux";
    public string Icon => "ms-appx:///ProfileGeneratorIcons/WSL.png";

    // Distributions come from the registry rather than `wsl.exe --list`:
    // wsl.exe exists even when WSL is not installed and may block for up to a
    // minute, which used to delay startup until the command timed out.
    public ValueTask<DynamicProfileGeneratorResult> GenerateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_environment.FileExists(Path.Combine(_environment.SystemDirectory, "wsl.exe")))
        {
            return ValueTask.FromResult(DynamicProfileGeneratorResult.Empty);
        }

        var profiles = _environment.ReadWslDistributionNames()
            .Select(name => name.Trim())
            .Where(name =>
                name.Length > 0 &&
                !name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase) &&
                !name.StartsWith("rancher-desktop", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(CreateProfile)
            .ToArray();
        return ValueTask.FromResult(new DynamicProfileGeneratorResult(profiles, []));
    }

    private ProfileSettings CreateProfile(string name) => new()
    {
        Guid = ProfileGuid.CreateDynamic(name).ToString("B"),
        Name = name,
        Source = Source,
        Origin = SettingsOrigin.Generated,
        Commandline = $"\"{Path.Combine(_environment.SystemDirectory, "wsl.exe")}\" -d {FormatDistroArgument(name)}",
        StartingDirectory = "~",
        Icon = ProfileIcon,
        ColorScheme = "Campbell",
        PathTranslationStyle = "wsl",
    };

    // wsl.exe treats quotes as part of the distribution name when it is the
    // ConPTY console process. Quote only names that CreateProcess would split.
    private static string FormatDistroArgument(string name) =>
        name.IndexOfAny([' ', '\t', '"']) >= 0
            ? "\"" + name.Replace("\"", "\\\"") + "\""
            : name;
}
