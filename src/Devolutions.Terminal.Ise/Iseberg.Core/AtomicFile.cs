using System.Collections.Concurrent;

namespace Iseberg.Core;

/// <summary>
/// Writes a file through a temporary file and a rename. On Windows the rename fails with
/// "access denied" while any handle is open on the destination, even one that shares
/// deletion: an antivirus or indexer opening the file it just saw, or another save or load
/// of the same file. Saves and loads of one path are serialized in this process, and the
/// rename is retried briefly while another process holds the file.
/// </summary>
internal static class AtomicFile
{
    private const int ReplaceAttempts = 10;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static async Task WriteAsync(string path, byte[] contents, bool ownerOnly = false)
    {
        var gate = Gate(path);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (ownerOnly && !OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                await using (var stream = new FileStream(temporary, options))
                    await stream.WriteAsync(contents).ConfigureAwait(false);
                await ReplaceAsync(temporary, path).ConfigureAwait(false);
            }
            finally { File.Delete(temporary); }
        }
        finally { gate.Release(); }
    }

    public static async Task<string> ReadAllTextAsync(string path)
    {
        var gate = Gate(path);
        await gate.WaitAsync().ConfigureAwait(false);
        try { return await File.ReadAllTextAsync(path).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private static SemaphoreSlim Gate(string path) => Gates.GetOrAdd(Path.GetFullPath(path), static _ => new SemaphoreSlim(1, 1));

    private static async Task ReplaceAsync(string temporary, string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temporary, path, overwrite: true);
                return;
            }
            catch (Exception exception) when (attempt < ReplaceAttempts &&
                exception is UnauthorizedAccessException or IOException and not FileNotFoundException and not DirectoryNotFoundException)
            {
                await Task.Delay(10 * attempt).ConfigureAwait(false);
            }
        }
    }
}
