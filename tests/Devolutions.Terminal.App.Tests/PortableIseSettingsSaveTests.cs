using Iseberg.Core;
using Xunit;

namespace Devolutions.Terminal.App.Tests;

public sealed class PortableIseSettingsSaveTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("dt-ise-settings-");

    private string SettingsPath => Path.Combine(directory.FullName, "settings.json");

    public void Dispose() => directory.Delete(recursive: true);

    [Fact]
    public async Task ASaveWaitsForAnotherProcessToReleaseTheSettingsFile()
    {
        await new UserSettings { FontSize = 11 }.SaveAsync(SettingsPath);
        // Like an antivirus or indexer: the handle shares everything, yet a rename over the file fails on Windows.
        var scanner = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Task save;
        try
        {
            save = new UserSettings { FontSize = 12 }.SaveAsync(SettingsPath);
            await Task.Delay(100);
        }
        finally { await scanner.DisposeAsync(); }

        await save.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(12, (await UserSettings.LoadAsync(SettingsPath)).FontSize);
        Assert.Equal(["settings.json"], directory.GetFiles().Select(file => file.Name));
    }

    [Fact]
    public async Task ConcurrentSavesAndLoadsOfOneFileAllSucceed()
    {
        await new UserSettings().SaveAsync(SettingsPath);
        var sizes = Enumerable.Range(8, 40).Select(size => (double)size).ToArray();
        await Task.WhenAll(sizes.Select(size => Task.Run(async () =>
        {
            await new UserSettings { FontSize = size }.SaveAsync(SettingsPath);
            _ = await UserSettings.LoadAsync(SettingsPath);
        })));

        Assert.Contains((await UserSettings.LoadAsync(SettingsPath)).FontSize, sizes);
        Assert.Equal(["settings.json"], directory.GetFiles().Select(file => file.Name));
    }

    [Fact]
    public async Task ASaveStillFailsWhenTheFileStaysHeld()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows refuses to rename over an open file.");
        }

        await new UserSettings { FontSize = 11 }.SaveAsync(SettingsPath);
        await using (new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                new UserSettings { FontSize = 12 }.SaveAsync(SettingsPath).WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Equal(11, (await UserSettings.LoadAsync(SettingsPath)).FontSize);
        Assert.Equal(["settings.json"], directory.GetFiles().Select(file => file.Name));
    }
}
