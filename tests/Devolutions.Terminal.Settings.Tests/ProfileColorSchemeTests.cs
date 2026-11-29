using Devolutions.Terminal.Settings;
using Xunit;

namespace Devolutions.Terminal.Settings.Tests;

/// <summary>
/// Regression tests for https://github.com/Devolutions/devolutions-terminal/issues/74: a profile's
/// color scheme and color overrides must reach the terminal palette.
/// </summary>
public sealed class ProfileColorSchemeTests
{
    private const string ProfileGuid = "{61c54bbd-c2c6-5271-96e7-009a87ff44bf}";

    [Fact]
    public void ProfileResolvesInboxLightScheme()
    {
        var settings = Load("""
            {
                "profiles": {
                    "list": [ { "guid": "%GUID%", "colorScheme": "One Half Light" } ]
                }
            }
            """);

        var scheme = Profile(settings).ResolveScheme();

        Assert.Equal("One Half Light", scheme.Name);
        Assert.Equal(0xFFFAFAFAu, scheme.Background);
        Assert.Equal(0xFF383A42u, scheme.Foreground);
    }

    [Fact]
    public void ProfileResolvesUserDefinedScheme()
    {
        var settings = Load("""
            {
                "profiles": {
                    "list": [ { "guid": "%GUID%", "colorScheme": "My Paper" } ]
                },
                "schemes": [
                    {
                        "name": "My Paper",
                        "foreground": "#101010",
                        "background": "#FFFFF0",
                        "cursorColor": "#202020",
                        "selectionBackground": "#3399FF",
                        "black": "#000000",
                        "red": "#AA0000",
                        "green": "#00AA00",
                        "yellow": "#AA5500",
                        "blue": "#0000AA",
                        "purple": "#AA00AA",
                        "cyan": "#00AAAA",
                        "white": "#AAAAAA",
                        "brightBlack": "#555555",
                        "brightRed": "#FF5555",
                        "brightGreen": "#55FF55",
                        "brightYellow": "#FFFF55",
                        "brightBlue": "#5555FF",
                        "brightPurple": "#FF55FF",
                        "brightCyan": "#55FFFF",
                        "brightWhite": "#FFFFFF"
                    }
                ]
            }
            """);

        var scheme = Profile(settings).ResolveScheme();

        Assert.Equal("My Paper", scheme.Name);
        Assert.Equal(0xFF101010u, scheme.Foreground);
        Assert.Equal(0xFFFFFFF0u, scheme.Background);
        Assert.Equal(0xFF202020u, scheme.Cursor);
        Assert.Equal(0x803399FFu, scheme.SelectionBackground);
        Assert.Equal(0xFFAA0000u, scheme.Resolve(1));
        Assert.Equal(0xFFFFFFFFu, scheme.Resolve(15));
    }

    [Fact]
    public void ProfileColorOverridesApplyOnTopOfScheme()
    {
        var settings = Load("""
            {
                "profiles": {
                    "list": [
                        {
                            "guid": "%GUID%",
                            "colorScheme": "Campbell",
                            "background": "#FFFFFF",
                            "foreground": "#000000",
                            "cursorColor": "#FF0000",
                            "selectionBackground": "#00FF00"
                        }
                    ]
                }
            }
            """);

        var scheme = Profile(settings).ResolveScheme();

        Assert.Equal(0xFFFFFFFFu, scheme.Background);
        Assert.Equal(0xFF000000u, scheme.Foreground);
        Assert.Equal(0xFFFF0000u, scheme.Cursor);
        Assert.Equal(0x8000FF00u, scheme.SelectionBackground);
        Assert.Equal(0xFFC50F1Fu, scheme.Resolve(1));
    }

    [Fact]
    public void ProfileDefaultsBackgroundAppliesToEveryProfile()
    {
        var settings = Load("""
            {
                "profiles": {
                    "defaults": { "background": "#F5F5DC" },
                    "list": []
                }
            }
            """);

        Assert.All(
            settings.Profiles,
            profile => Assert.Equal(0xFFF5F5DCu, profile.ResolveScheme().Background));
    }

    [Fact]
    public void LightAndDarkSchemePairResolvesByTheme()
    {
        var settings = Load("""
            {
                "profiles": {
                    "list": [
                        {
                            "guid": "%GUID%",
                            "colorScheme": { "dark": "One Half Dark", "light": "Solarized Light" }
                        }
                    ]
                }
            }
            """);
        var profile = Profile(settings);

        Assert.Equal("One Half Dark", profile.ResolveScheme(useLightScheme: false).Name);
        Assert.Equal("Solarized Light", profile.ResolveScheme(useLightScheme: true).Name);
        Assert.Equal(0xFFFDF6E3u, profile.ResolveScheme(useLightScheme: true).Background);
    }

    [Fact]
    public void OverriddenColorSchemeFromNewTerminalArgsResolvesFromCatalog()
    {
        var settings = Load("""{ "profiles": { "list": [] } }""");

        var profile = Profile(settings).WithOverrides(new NewTerminalArgs(ColorScheme: "Tango Light"));

        Assert.Equal("Tango Light", profile.ResolveScheme().Name);
    }

    [Fact]
    public void ProfileWithoutCatalogFallsBackToBuiltInSchemes()
    {
        var profile = new ProfileSettings { ColorScheme = "Solarized Dark", Background = "#123456" };

        var scheme = profile.ResolveScheme();

        Assert.Equal("Solarized Dark", scheme.Name);
        Assert.Equal(0xFF123456u, scheme.Background);
    }

    [Fact]
    public void InvalidOverrideColorIsIgnored()
    {
        var profile = new ProfileSettings { Background = "not-a-color" };

        Assert.Equal(Core.ColorScheme.Campbell.Background, profile.ResolveScheme().Background);
    }

    [Fact]
    public void EveryEmbeddedSchemeConvertsToPalette()
    {
        var settings = SettingsService.CreateDefault();

        Assert.All(settings.Schemes, scheme => Assert.NotNull(scheme.ToColorScheme()));
    }

    private static AppSettings Load(string user) =>
        SettingsLoader.Load(SettingsLoader.ReadEmbeddedDefaults(), user.Replace("%GUID%", ProfileGuid, StringComparison.Ordinal));

    private static ProfileSettings Profile(AppSettings settings) =>
        settings.Profiles.Single(profile =>
            string.Equals(profile.Guid, ProfileGuid, StringComparison.OrdinalIgnoreCase));
}
