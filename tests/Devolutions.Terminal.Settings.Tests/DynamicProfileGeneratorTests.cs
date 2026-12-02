using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using Devolutions.Terminal.Settings;
using Microsoft.Win32;
using Xunit;

namespace Devolutions.Terminal.Settings.Tests;

public sealed class DynamicProfileGeneratorTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact]
    public async Task LinuxShellsUseShellAndPathExecutables()
    {
        using var fixture = new DirectoryFixture();
        var bash = fixture.Touch("path", "bash");
        fixture.Touch("path", "zsh");
        var environment = fixture.Environment(isLinux: true, shell: bash);

        var result = await new LinuxShellProfileGenerator(environment).GenerateAsync(default);

        Assert.Collection(
            result.Profiles,
            profile =>
            {
                Assert.Equal("Bash", profile.Name);
                Assert.Equal(bash, profile.Commandline);
                Assert.Equal(DynamicProfileSource.Linux, profile.Source);
                Assert.Equal(environment.UserProfile, profile.StartingDirectory);
            },
            profile => Assert.Equal("Zsh", profile.Name));
    }

    [Fact]
    public async Task MacOsShellsUseMacOsSourceAndZsh()
    {
        using var fixture = new DirectoryFixture();
        var zsh = fixture.Touch("path", "zsh");
        fixture.Touch("path", "bash");
        var environment = fixture.Environment(isMacOS: true, shell: zsh);

        var result = await new LinuxShellProfileGenerator(
            environment,
            DynamicProfileSource.MacOS).GenerateAsync(default);

        Assert.All(result.Profiles, profile =>
            Assert.Equal(DynamicProfileSource.MacOS, profile.Source));
        Assert.Contains(result.Profiles, profile => profile.Name == "Zsh");
        Assert.All(
            result.Profiles,
            profile => Assert.EndsWith(" -l", profile.Commandline, StringComparison.Ordinal));
        Assert.Equal("macOS shells", new LinuxShellProfileGenerator(
            environment,
            DynamicProfileSource.MacOS).DisplayName);
    }

    [Fact]
    public void UnixShellCommandlineAddsLoginFlagOnBareExecutables()
    {
        Assert.Equal("/bin/zsh -l", UnixShellCommandline.WithLogin("/bin/zsh"));
        Assert.Equal("/bin/zsh -l", UnixShellCommandline.WithLogin("/bin/zsh -l"));
        Assert.Equal(
            OperatingSystem.IsMacOS() ? "/bin/zsh -l" : OperatingSystem.IsWindows()
                ? @"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
                : "/bin/bash",
            UnixShellCommandline.DefaultNewProfileCommandline());
    }

    [Fact]
    public async Task PowerShellProfilesAreStableAndBestVersionGetsLegacyGuid()
    {
        using var fixture = new DirectoryFixture();
        var stable = fixture.Touch("ProgramFiles", "PowerShell", "7", "pwsh.exe");
        fixture.Touch("ProgramFiles", "PowerShell", "7-preview", "pwsh.exe");
        fixture.Touch("ProgramFiles", "PowerShell", "6", "pwsh.exe");
        var environment = fixture.Environment();

        var result = await new PowerShellCoreProfileGenerator(environment).GenerateAsync(default);

        Assert.Equal(3, result.Profiles.Count(profile => profile.Kind == ProfileKind.Terminal));
        Assert.Equal("PowerShell", result.Profiles[0].Name);
        Assert.Equal("{574e775e-4f2a-5b96-ac1e-a2962a402336}", result.Profiles[0].Guid);
        Assert.Equal($"\"{stable}\"", result.Profiles[0].Commandline);
        Assert.Equal(DynamicProfileSource.PowerShellCore, result.Profiles[0].Source);
        Assert.Contains(result.Profiles, profile => profile.Name == "PowerShell 7 Preview");
        Assert.Equal(
            result.Profiles.Select(profile => profile.Guid),
            (await new PowerShellCoreProfileGenerator(environment).GenerateAsync(default))
                .Profiles.Select(profile => profile.Guid));
    }

    [Fact]
    public async Task X86PowerShellNameAndGuidMatchUpstreamSeed()
    {
        using var fixture = new DirectoryFixture();
        fixture.Touch("ProgramFilesX86", "PowerShell", "7", "pwsh.exe");

        var result = await new PowerShellCoreProfileGenerator(fixture.Environment()).GenerateAsync(default);

        var profile = Assert.Single(result.Profiles, profile => profile.Kind == ProfileKind.Terminal);
        Assert.Equal("PowerShell", profile.Name);
        Assert.Equal("{574e775e-4f2a-5b96-ac1e-a2962a402336}", profile.Guid);

        fixture.Touch("ProgramFiles", "PowerShell", "8", "pwsh.exe");
        result = await new PowerShellCoreProfileGenerator(fixture.Environment()).GenerateAsync(default);
        var x86 = Assert.Single(result.Profiles, item => item.Name == "PowerShell 7 (x86)");
        Assert.Equal(ProfileGuid.CreateDynamic("PowerShell 7 (x86)").ToString("B"), x86.Guid);
    }

    [Theory]
    [InlineData(false, false, DynamicProfileSource.PowerShellCore)]
    [InlineData(true, false, DynamicProfileSource.Linux)]
    [InlineData(false, true, DynamicProfileSource.MacOS)]
    public async Task AutomaticIsebergProfileFollowsDetectedPowerShellAndBuildFlag(
        bool isLinux, bool isMacOS, string source)
    {
        using var fixture = new DirectoryFixture();
        var executable = fixture.Touch("path", isLinux || isMacOS ? "pwsh" : "pwsh.exe");
        if (!isLinux && !isMacOS)
        {
            fixture.Touch("ProgramFiles", "PowerShell", "7", "pwsh.exe");
            fixture.Touch("ProgramFiles", "PowerShell", "7-preview", "pwsh.exe");
        }
        var environment = fixture.Environment(isLinux: isLinux, isMacOS: isMacOS);
        var manager = DynamicProfileManager.CreateDefault(environment,
            new StubRunner(new DynamicProfileCommandResult(0, string.Empty, string.Empty, false)));

        var first = await manager.GenerateAsync();
        var second = await manager.GenerateAsync();

        Assert.All(first.Profiles, profile => Assert.Equal(source, profile.Source));
        Assert.Contains(first.Profiles, profile =>
            profile.Kind == ProfileKind.Terminal && profile.Commandline.Contains(executable, StringComparison.Ordinal));
        Assert.Equal(first.Profiles.Select(profile => profile.Guid), second.Profiles.Select(profile => profile.Guid));
#if POWERSHELL_ISE
        var ise = Assert.Single(first.Profiles, profile => profile.Kind == ProfileKind.PowerShellIse);
        Assert.Equal("Iseberg", ise.Name);
        Assert.Equal(ProfileGuid.Create("Iseberg", source).ToString("B"), ise.Guid);
        Assert.Equal(source, ise.Source);
        Assert.Equal(SettingsOrigin.Generated, ise.Origin);
        Assert.Equal(environment.UserProfile, ise.StartingDirectory);
        Assert.Equal(ProfileSettings.PowerShellIseIcon, ise.Icon);
        Assert.Equal(string.Empty, ise.Commandline);
        Assert.Null(ise.ConnectionType);
        Assert.Empty(ise.Environment);
        Assert.False(ise.Hidden);
        Assert.False(ise.IseLoadProfiles);
        var state = new ApplicationStateData();
        first.UpdateState(state);
        Assert.Contains(Guid.Parse(ise.Guid!), state.GeneratedProfiles);
#else
        Assert.DoesNotContain(first.Profiles, profile => profile.Kind == ProfileKind.PowerShellIse);
#endif
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task MissingPowerShellDoesNotGenerateIseberg(bool isLinux, bool isMacOS)
    {
        using var fixture = new DirectoryFixture();
        fixture.Touch("System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        fixture.Touch("path", "bash");
        var manager = DynamicProfileManager.CreateDefault(
            fixture.Environment(isLinux: isLinux, isMacOS: isMacOS),
            new StubRunner(new DynamicProfileCommandResult(0, string.Empty, string.Empty, false)));

        var result = await manager.GenerateAsync();

        Assert.DoesNotContain(result.Profiles, profile => profile.Kind == ProfileKind.PowerShellIse);
        Assert.DoesNotContain(result.Profiles, profile => profile.Name == "PowerShell");
        Assert.NotEmpty(result.Profiles);
    }

    [Theory]
    [InlineData(false, false, DynamicProfileSource.PowerShellCore)]
    [InlineData(true, false, DynamicProfileSource.Linux)]
    [InlineData(false, true, DynamicProfileSource.MacOS)]
    public async Task DisabledPowerShellSourceAlsoDisablesAutomaticIseberg(
        bool isLinux, bool isMacOS, string source)
    {
        using var fixture = new DirectoryFixture();
        fixture.Touch("path", isLinux || isMacOS ? "pwsh" : "pwsh.exe");
        var manager = DynamicProfileManager.CreateDefault(
            fixture.Environment(isLinux: isLinux, isMacOS: isMacOS),
            new StubRunner(new DynamicProfileCommandResult(0, string.Empty, string.Empty, false)));

        var result = await manager.GenerateAsync([source]);

        Assert.DoesNotContain(result.Profiles, profile => profile.Source == source);
        Assert.DoesNotContain(result.Profiles, profile => profile.Kind == ProfileKind.PowerShellIse);
        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Code == "DynamicProfileSourceDisabled" && diagnostic.Source == source);
    }

#if POWERSHELL_ISE
    [Theory]
    [InlineData(false, false, DynamicProfileSource.PowerShellCore)]
    [InlineData(true, false, DynamicProfileSource.Linux)]
    [InlineData(false, true, DynamicProfileSource.MacOS)]
    public async Task AutomaticIsebergPreservesExistingProfilesDefaultAndUserOverrides(
        bool isLinux, bool isMacOS, string source)
    {
        using var fixture = new DirectoryFixture();
        fixture.Touch("path", isLinux || isMacOS ? "pwsh" : "pwsh.exe");
        var environment = fixture.Environment(isLinux: isLinux, isMacOS: isMacOS);
        var manager = DynamicProfileManager.CreateDefault(environment,
            new StubRunner(new DynamicProfileCommandResult(0, string.Empty, string.Empty, false)));
        var iseId = ProfileGuid.Create("Iseberg", source);
        var manualId = Guid.NewGuid();
        const string defaults = """
            { "profiles": { "defaults": {}, "list": [] }, "schemes": [{ "name": "Campbell" }] }
            """;
        var user = $$"""
            {
              "defaultProfile": "{{manualId:B}}",
              "profiles": {
                "list": [
                  { "guid": "{{manualId:B}}", "name": "My terminal", "commandline": "my-shell" },
                  {
                    "guid": "{{iseId:B}}",
                    "name": "My workbench",
                    "hidden": true,
                    "startingDirectory": {{Json(environment.UserProfile)}},
                    "ise": { "colorTheme": "Dark", "showLineNumbers": false }
                  }
                ]
              }
            }
            """;

        var loaded = await DynamicSettingsLoader.LoadAsync(defaults, user, [], manager);
        var reloaded = await DynamicSettingsLoader.LoadAsync(defaults,
            SettingsLoader.SerializeUserDocument(loaded.Settings), [], manager);

        foreach (var settings in new[] { loaded.Settings, reloaded.Settings })
        {
            Assert.Equal(manualId.ToString("B"), settings.DefaultProfile);
            var manual = Assert.Single(settings.Profiles, profile => profile.Guid == manualId.ToString("B"));
            Assert.Equal(ProfileKind.Terminal, manual.Kind);
            Assert.Equal("My terminal", manual.Name);
            Assert.Equal("my-shell", manual.Commandline);
            var ise = Assert.Single(settings.Profiles, profile => profile.Kind == ProfileKind.PowerShellIse);
            Assert.Equal(iseId.ToString("B"), ise.Guid);
            Assert.Equal("My workbench", ise.Name);
            Assert.Equal(source, ise.Source);
            Assert.Equal(SettingsOrigin.Generated, ise.Origin);
            Assert.True(ise.Hidden);
            Assert.False(ise.Orphaned);
            Assert.Equal(environment.UserProfile, ise.StartingDirectory);
            Assert.Equal(IsebergThemes.Dark, ise.IseColorTheme);
            Assert.False(ise.IseShowLineNumbers);
            Assert.Equal(string.Empty, ise.Commandline);
        }
    }
#endif

    [Fact]
    public async Task InboxShellsUseUpstreamGuidsAndCommands()
    {
        using var fixture = new DirectoryFixture();
        fixture.Touch("System32", "cmd.exe");
        fixture.Touch("System32", "WindowsPowerShell", "v1.0", "powershell.exe");

        var result = await new InboxShellProfileGenerator(fixture.Environment()).GenerateAsync(default);

        Assert.Collection(
            result.Profiles,
            profile =>
            {
                Assert.Equal("{61c54bbd-c2c6-5271-96e7-009a87ff44bf}", profile.Guid);
                Assert.Equal(@"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe", profile.Commandline);
            },
            profile =>
            {
                Assert.Equal("{0caa0dad-35be-5f56-a8ff-afceeeaa6101}", profile.Guid);
                Assert.Equal(@"%SystemRoot%\System32\cmd.exe", profile.Commandline);
            });
    }

    [Fact]
    public async Task DefaultManagerRegistersAzureWhenHostProvidesConnectionType()
    {
        using var fixture = new DirectoryFixture();
        var connectionType = Guid.Parse("D9FCFDFA-A479-412C-83B7-C5640E61CD62");
        var manager = DynamicProfileManager.CreateDefaultWithAzure(
            connectionType,
            fixture.Environment(),
            new StubRunner(new DynamicProfileCommandResult(0, string.Empty, string.Empty, false)));

        var result = await manager.GenerateAsync();

        var azure = Assert.Single(
            result.Profiles,
            profile => profile.Source == DynamicProfileSource.Azure);
        Assert.Equal(connectionType.ToString("B"), azure.ConnectionType);
    }

    [Fact]
    public async Task WslProfilesAreSortedFilteredAndUseSystemWsl()
    {
        using var fixture = new DirectoryFixture();
        fixture.Touch("System32", "wsl.exe");
        var environment = fixture.Environment(
            wslDistributions:
            [
                "Ubuntu", "Docker-Desktop", "Debian", "ubuntu", "rancher-desktop-data",
                " Ubuntu ", "   ",
            ]);

        var result = await new WslDistroProfileGenerator(environment).GenerateAsync(default);

        Assert.Equal(["Debian", "Ubuntu"], result.Profiles.Select(profile => profile.Name));
        Assert.Empty(result.Diagnostics);
        Assert.Equal(
            "{2c4de342-38b7-51cf-b940-2309a097f518}",
            result.Profiles.Single(profile => profile.Name == "Ubuntu").Guid);
        Assert.All(result.Profiles, profile =>
        {
            Assert.Equal("~", profile.StartingDirectory);
            Assert.Equal("wsl", profile.PathTranslationStyle);
            Assert.StartsWith($"\"{fixture.PathOf("System32", "wsl.exe")}\" -d ", profile.Commandline);
            Assert.DoesNotContain(" -d \"", profile.Commandline, StringComparison.Ordinal);
        });
        Assert.Equal(
            $"\"{fixture.PathOf("System32", "wsl.exe")}\" -d Ubuntu",
            result.Profiles.Single(profile => profile.Name == "Ubuntu").Commandline);
    }

    [Fact]
    public async Task WslWithoutRegisteredDistributionsIsSkippedWithoutDiagnostics()
    {
        using var fixture = new DirectoryFixture();
        fixture.Touch("System32", "wsl.exe");

        var result = await new WslDistroProfileGenerator(fixture.Environment()).GenerateAsync(default);

        Assert.Empty(result.Profiles);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task WslRegistryFailureProducesGenerationDiagnostic()
    {
        using var fixture = new DirectoryFixture();
        fixture.Touch("System32", "wsl.exe");
        var environment = fixture.Environment(readWslDistributionNames: () =>
            throw new SecurityException("Registry access denied."));
        var manager = new DynamicProfileManager([new WslDistroProfileGenerator(environment)]);

        var result = await manager.GenerateAsync();

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("DynamicProfileGenerationFailed", diagnostic.Code);
        Assert.Contains("Registry access denied.", diagnostic.Message, StringComparison.Ordinal);
    }

    [SupportedOSPlatform("windows")]
    [Fact(Skip = "The registry reader is Windows-only.", SkipUnless = nameof(IsWindows))]
    public void WslRegistryReturnsOnlyInstalledDistributions()
    {
        var root = $@"Software\Devolutions.Terminal.Tests-{Guid.NewGuid():N}";
        var lxssPath = root + @"\Lxss";
        Assert.Empty(WslDistributionRegistry.ReadInstalledDistributionNames(lxssPath));
        try
        {
            using (var lxss = Registry.CurrentUser.CreateSubKey(lxssPath))
            {
                void AddDistribution(string keyName, string? name, int? state)
                {
                    using var key = lxss.CreateSubKey(keyName);
                    if (name is not null)
                    {
                        key.SetValue("DistributionName", name);
                    }

                    if (state is not null)
                    {
                        key.SetValue("State", state.Value, RegistryValueKind.DWord);
                    }
                }

                AddDistribution(Guid.NewGuid().ToString("B"), "Ubuntu", 1);
                AddDistribution(Guid.NewGuid().ToString("B"), "MissingState", null);
                AddDistribution(Guid.NewGuid().ToString("B"), "Installing", 3);
                AddDistribution(Guid.NewGuid().ToString("B"), null, 1);
                AddDistribution(Guid.NewGuid().ToString("B"), "   ", 1);
                AddDistribution("AppxInstallerCache", "NotADistribution", 1);
            }

            Assert.Equal(
                ["Ubuntu"],
                WslDistributionRegistry.ReadInstalledDistributionNames(lxssPath).Order(StringComparer.Ordinal));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public async Task SshConfigRequiresHostNameAndIgnoresPatterns()
    {
        using var fixture = new DirectoryFixture();
        fixture.Touch("System32", "OpenSSH", "ssh.exe");
        var config = fixture.Write(
            "home",
            ".ssh",
            "config",
            """
            Host wildcard-*
                HostName ignored.example
            Host work work-alias
                User dev
                HostName work.example
            Host no-host-name
                User dev
            Host WORK
                HostName duplicate.example
            """);
        var environment = fixture.Environment(readFiles: true);

        var result = await new SshHostProfileGenerator(environment, [config]).GenerateAsync(default);

        Assert.Equal(["SSH - work", "SSH - work-alias"], result.Profiles.Select(profile => profile.Name));
        Assert.All(result.Profiles, profile =>
        {
            Assert.Equal(DynamicProfileSource.Ssh, profile.Source);
            Assert.Contains("ssh.exe\"", profile.Commandline, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task DefaultManagerGatesSshProfilesLikeStableWindowsTerminal()
    {
        using var fixture = new DirectoryFixture();
        fixture.Touch("System32", "OpenSSH", "ssh.exe");
        fixture.Write("home", ".ssh", "config", "Host work\n    HostName work.example");
        var runner = new StubRunner(new DynamicProfileCommandResult(0, string.Empty, string.Empty, false));

        var stable = await DynamicProfileManager.CreateDefault(
            fixture.Environment(readFiles: true, enableSshProfiles: false),
            runner).GenerateAsync();
        var optedIn = await DynamicProfileManager.CreateDefault(
            fixture.Environment(readFiles: true, enableSshProfiles: true),
            runner).GenerateAsync();

        Assert.DoesNotContain(stable.Profiles, profile => profile.Source == DynamicProfileSource.Ssh);
        Assert.Contains(optedIn.Profiles, profile => profile.Source == DynamicProfileSource.Ssh);
    }

    [Fact]
    public async Task VisualStudioProfilesUseVswhereWithoutComAndHideOlderInstances()
    {
        using var fixture = new DirectoryFixture();
        var vswhere = fixture.Touch("vswhere.exe");
        var current = fixture.Directory("VS", "2022");
        var older = fixture.Directory("VS", "2019");
        fixture.TouchAt(current, "Common7", "Tools", "VsDevCmd.bat");
        fixture.TouchAt(current, "Common7", "Tools", "Microsoft.VisualStudio.DevShell.dll");
        fixture.TouchAt(older, "Common7", "Tools", "VsDevCmd.bat");
        fixture.TouchAt(older, "Common7", "Tools", "Microsoft.VisualStudio.DevShell.dll");
        var json = $$"""
            [
              {
                "instanceId": "old",
                "installationPath": {{Json(older)}},
                "installationVersion": "16.11.0",
                "installDate": "2021-01-01T00:00:00Z",
                "catalog": { "productLineVersion": "2019" },
                "properties": { "channelId": "VisualStudio.16.Release" }
              },
              {
                "instanceId": "new",
                "installationPath": {{Json(current)}},
                "installationVersion": "17.10.1",
                "installDate": "2024-01-01T00:00:00Z",
                "catalog": { "productLineVersion": "2022" },
                "properties": { "nickname": "Main" }
              }
            ]
            """;
        var runner = new StubRunner(new DynamicProfileCommandResult(0, json, string.Empty, false));

        var result = await new VisualStudioProfileGenerator(
            runner,
            fixture.Environment(architecture: Architecture.X64),
            vswherePath: vswhere).GenerateAsync(default);

        Assert.Equal(4, result.Profiles.Count);
        Assert.Equal("Developer Command Prompt for VS 2022 (Main)", result.Profiles[0].Name);
        Assert.Equal("Developer PowerShell for VS 2022 (Main)", result.Profiles[1].Name);
        Assert.False(result.Profiles[0].Hidden);
        Assert.False(result.Profiles[1].Hidden);
        Assert.True(result.Profiles[2].Hidden);
        Assert.True(result.Profiles[3].Hidden);
        Assert.Contains("-arch=x64 -host_arch=x64", result.Profiles[0].Commandline);
        Assert.Equal(ProfileGuid.CreateDynamic("VsDevCmdnew").ToString("B"), result.Profiles[0].Guid);
        Assert.Contains("-format", runner.LastCommand!.Arguments);
    }

    [Fact]
    public async Task ManagerHonorsDisabledSourcesAndReconcilesOrphans()
    {
        var active = Guid.NewGuid();
        var orphan = Guid.NewGuid();
        var enabled = new StubGenerator(
            "Enabled",
            [new ProfileSettings { Guid = active.ToString("B"), Name = "Active", Source = "Enabled" }]);
        var disabled = new StubGenerator(
            "Disabled",
            [new ProfileSettings { Guid = Guid.NewGuid().ToString("B"), Name = "Disabled" }]);

        var result = await new DynamicProfileManager([enabled, disabled]).GenerateAsync(
            ["Disabled"],
            [active, orphan]);
        var settings = new AppSettings
        {
            Profiles =
            [
                new ProfileSettings { Guid = active.ToString("B"), Name = "Active" },
                new ProfileSettings { Guid = orphan.ToString("B"), Name = "Orphan" },
            ],
        };
        result.Reconcile(settings);

        Assert.Single(result.Profiles);
        Assert.Equal([orphan], result.OrphanedProfileIds);
        Assert.False(settings.Profiles[0].Orphaned);
        Assert.True(settings.Profiles[1].Orphaned);
        Assert.True(settings.Profiles[1].Hidden);
        Assert.Contains(result.Diagnostics, item => item.Code == "DynamicProfileSourceDisabled");

        ApplicationStateData state = new() { GeneratedProfiles = [active, orphan] };
        result.UpdateState(state);
        Assert.Equal(2, state.GeneratedProfiles.Count);
    }

    [Fact]
    public async Task DynamicLayerReceivesUserOverridesAndGeneratedOrigin()
    {
        var id = Guid.NewGuid();
        var generator = new StubGenerator(
            "Example.Source",
            [
                new ProfileSettings
                {
                    Guid = id.ToString("B"),
                    Name = "Generated",
                    Source = "Example.Source",
                    Commandline = "generated.exe",
                },
            ]);
        const string defaults = """
            { "profiles": { "defaults": {}, "list": [] }, "schemes": [{ "name": "Campbell" }] }
            """;
        var user = $$"""
            { "profiles": { "list": [{ "guid": "{{id:B}}", "startingDirectory": "C:\\src" }] } }
            """;

        var loaded = await DynamicSettingsLoader.LoadAsync(
            defaults,
            user,
            [],
            new DynamicProfileManager([generator]));

        var profile = Assert.Single(loaded.Settings.Profiles);
        Assert.Equal(SettingsOrigin.Generated, profile.Origin);
        Assert.Equal("generated.exe", profile.Commandline);
        Assert.Equal(@"C:\src", profile.StartingDirectory);
    }

    [Fact]
    public async Task NewSettingsPreferGeneratedPowerShellLikeWindowsTerminal()
    {
        var preferred = Guid.Parse("574e775e-4f2a-5b96-ac1e-a2962a402336");
        var generator = new StubGenerator(
            DynamicProfileSource.PowerShellCore,
            [
                new ProfileSettings
                {
                    Guid = preferred.ToString("B"),
                    Name = "PowerShell",
                    Source = DynamicProfileSource.PowerShellCore,
                    Commandline = "pwsh.exe",
                },
            ]);
        const string defaults = """
            {
              "defaultProfile": "{61c54bbd-c2c6-5271-96e7-009a87ff44bf}",
              "profiles": { "defaults": {}, "list": [] },
              "schemes": [{ "name": "Campbell" }]
            }
            """;

        var loaded = await DynamicSettingsLoader.LoadAsync(
            defaults,
            null,
            [],
            new DynamicProfileManager([generator]));

        Assert.Equal(preferred.ToString("B"), loaded.Settings.DefaultProfile);
    }

    [Fact]
    public async Task OrphanIsHiddenWithoutPersistingAUserHiddenOverride()
    {
        var orphan = Guid.NewGuid();
        const string defaults = """
            { "profiles": { "defaults": {}, "list": [] }, "schemes": [{ "name": "Campbell" }] }
            """;
        var user = $$"""
            {
              "profiles": {
                "list": [{
                  "guid": "{{orphan:B}}",
                  "name": "Removed generator profile",
                  "source": "Example.Source"
                }]
              }
            }
            """;

        var loaded = await DynamicSettingsLoader.LoadAsync(
            defaults,
            user,
            [],
            new DynamicProfileManager([]),
            [orphan]);
        var profile = Assert.Single(loaded.Settings.Profiles);

        Assert.True(profile.Orphaned);
        Assert.True(profile.Hidden);
        Assert.DoesNotContain(
            "\"hidden\"",
            SettingsLoader.SerializeUserDocument(loaded.Settings),
            StringComparison.Ordinal);
        Assert.Equal(
            "Windows PowerShell",
            loaded.Settings.GetDefaultProfile().Name);
    }

    [Fact]
    public async Task CancellationPropagatesBetweenGenerators()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var manager = new DynamicProfileManager([new StubGenerator("source", [])]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await manager.GenerateAsync(cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task MachineDependentSmokeTestIsExplicitlyGuarded()
    {
        if (!OperatingSystem.IsWindows() ||
            !string.Equals(
                Environment.GetEnvironmentVariable("WT_RUN_MACHINE_PROFILE_TESTS"),
                "1",
                StringComparison.Ordinal))
        {
            return;
        }

        var manager = new DynamicProfileManager(
        [
            new InboxShellProfileGenerator(),
            new PowerShellCoreProfileGenerator(),
            new WslDistroProfileGenerator(),
            new SshHostProfileGenerator(),
            new VisualStudioProfileGenerator(),
        ]);
        var result = await manager.GenerateAsync();
        Assert.DoesNotContain(result.Diagnostics, item =>
            item.Severity == SettingsDiagnosticSeverity.Error);
    }

    private static string Json(string value) =>
        System.Text.Json.JsonSerializer.Serialize(value);

    private sealed class StubRunner(DynamicProfileCommandResult result) : IDynamicProfileCommandRunner
    {
        public DynamicProfileCommand? LastCommand { get; private set; }

        public ValueTask<DynamicProfileCommandResult> RunAsync(
            DynamicProfileCommand command,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastCommand = command;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class StubGenerator(string source, IReadOnlyList<ProfileSettings> profiles)
        : IDynamicProfileGenerator
    {
        public string Source => source;
        public string DisplayName => source;
        public string Icon => string.Empty;

        public ValueTask<DynamicProfileGeneratorResult> GenerateAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new DynamicProfileGeneratorResult(profiles, []));
        }
    }

    private sealed class DirectoryFixture : IDisposable
    {
        public DirectoryFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), $"terminal-profiles-{Guid.NewGuid():N}");
            System.IO.Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string Directory(params string[] parts)
        {
            var path = PathOf(parts);
            System.IO.Directory.CreateDirectory(path);
            return path;
        }

        public string Touch(params string[] parts) => TouchAt(Root, parts);

        public string TouchAt(string root, params string[] parts)
        {
            var path = Path.Combine([root, .. parts]);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, string.Empty);
            return path;
        }

        public string Write(params string[] parts)
        {
            var content = parts[^1];
            var pathParts = parts[..^1];
            var path = PathOf(pathParts);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }

        public string PathOf(params string[] parts) => Path.Combine([Root, .. parts]);

        public DynamicProfileEnvironment Environment(
            bool readFiles = false,
            Architecture architecture = Architecture.X64,
            bool enableSshProfiles = false,
            bool isLinux = false,
            bool isMacOS = false,
            string? shell = null,
            IReadOnlyList<string>? wslDistributions = null,
            Func<IReadOnlyList<string>>? readWslDistributionNames = null) => new()
        {
            IsWindows = !isLinux && !isMacOS,
            IsLinux = isLinux,
            IsMacOS = isMacOS,
            Shell = shell,
            ProgramFiles = PathOf("ProgramFiles"),
            ProgramFilesX86 = PathOf("ProgramFilesX86"),
            UserProfile = PathOf("home"),
            ProgramData = PathOf("ProgramData"),
            LocalApplicationData = PathOf("LocalAppData"),
            SystemDirectory = PathOf("System32"),
            ProcessArchitecture = architecture,
            EnableSshProfiles = enableSshProfiles,
            FileExists = File.Exists,
            EnumerateDirectories = path =>
                System.IO.Directory.Exists(path) ? System.IO.Directory.EnumerateDirectories(path) : [],
            ReadLines = readFiles ? File.ReadLines : _ => [],
            ReadWslDistributionNames = readWslDistributionNames ?? (() => wslDistributions ?? []),
            ResolveExecutable = executable =>
            {
                var candidate = PathOf("path", executable);
                return File.Exists(candidate) ? candidate : null;
            },
        };

        public void Dispose()
        {
            System.IO.Directory.Delete(Root, recursive: true);
        }
    }
}
