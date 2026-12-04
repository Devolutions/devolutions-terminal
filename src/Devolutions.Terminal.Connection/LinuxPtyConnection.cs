using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Devolutions.Terminal.Connection;

[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
public sealed class LinuxPtyConnection : IRestartableTerminalConnection
{
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private OrderedInputWriter? _writer;
    private Process? _process;
    private Stream? _input;
    private CancellationTokenSource? _lifetime;
    private Task? _readTask;
    private Task? _stderrTask;
    private Task? _waitTask;
    private CancellationTokenRegistration _cancellationRegistration;
    private TerminalLaunchOptions? _lastOptions;
    private long _generation;
    private TerminalExitReason? _requestedExitReason;
    private bool _exitPublished;
    private bool _hasStarted;
    private bool _disposed;
    private string _stderr = string.Empty;

    public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
    public event EventHandler<int>? Exited;
    public event EventHandler<TerminalExitInfo>? SessionExited;
    public event EventHandler<Exception>? Faulted;

    public bool IsRunning { get; private set; }
    public int Columns { get; private set; }
    public int Rows { get; private set; }
    public TerminalConnectionCapabilities Capabilities { get; } =
        TerminalConnectionCapabilities.Resize |
        TerminalConnectionCapabilities.Restart |
        TerminalConnectionCapabilities.ProcessMetadata;
    public TerminalConnectionState State { get; private set; } =
        TerminalConnectionState.NotConnected;
    public TerminalProcessMetadata? ProcessMetadata { get; private set; }
    public TerminalExitInfo? LastExitInfo { get; private set; }

    public Task StartAsync(
        string commandLine,
        string? workingDirectory,
        int columns,
        int rows,
        CancellationToken cancellationToken = default) =>
        StartAsync(
            new TerminalLaunchOptions
            {
                CommandLine = commandLine,
                WorkingDirectory = workingDirectory,
                Columns = columns,
                Rows = rows,
            },
            cancellationToken);

    public async Task StartAsync(
        TerminalLaunchOptions options,
        CancellationToken cancellationToken = default)
    {
        ValidateOptions(options, cancellationToken);
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_hasStarted)
            {
                throw new InvalidOperationException(
                    "The Unix PTY connection has already been started. Use RestartAsync.");
            }

            StartCore(options, cancellationToken);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task RestartAsync(
        TerminalLaunchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var restartOptions = options ?? _lastOptions
                ?? throw new InvalidOperationException("No Unix PTY launch options are available.");
            ValidateOptions(restartOptions, cancellationToken);
            await StopCoreAsync(TerminalExitReason.Closed, cancellationToken).ConfigureAwait(false);
            StartCore(restartOptions, cancellationToken);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await StopCoreAsync(TerminalExitReason.Closed, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        GetWriter().Post(CreateDataFrame(data));
    }

    public void Write(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Write(Encoding.UTF8.GetBytes(text));
    }

    public async ValueTask WriteAsync(
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken = default)
    {
        if (data.IsEmpty)
        {
            return;
        }

        await GetWriter().Enqueue(CreateDataFrame(data.Span), cancellationToken).ConfigureAwait(false);
    }

    public void Resize(int columns, int rows) => Resize(columns, rows, 0, 0);

    public void Resize(int columns, int rows, int pixelWidth, int pixelHeight)
    {
        columns = Math.Clamp(columns, 1, ushort.MaxValue);
        rows = Math.Clamp(rows, 1, ushort.MaxValue);
        pixelWidth = Math.Clamp(pixelWidth, 0, ushort.MaxValue);
        pixelHeight = Math.Clamp(pixelHeight, 0, ushort.MaxValue);
        GetWriter().Post(Encoding.ASCII.GetBytes($"R {columns} {rows} {pixelWidth} {pixelHeight}\n"));
        Columns = columns;
        Rows = rows;
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            await StopCoreAsync(TerminalExitReason.Disposed, CancellationToken.None).ConfigureAwait(false);
            _disposed = true;
            State = TerminalConnectionState.Disposed;
        }
        finally
        {
            _lifecycleLock.Release();
        }

        GC.SuppressFinalize(this);
    }

    private void StartCore(TerminalLaunchOptions options, CancellationToken cancellationToken)
    {
        State = TerminalConnectionState.Connecting;
        LastExitInfo = null;
        var runtimeIdentifier = UnixPtyHost.GetPortableRuntimeIdentifier(
            OperatingSystem.IsMacOS(),
            RuntimeInformation.ProcessArchitecture);
        var helper = UnixPtyHost.Find(AppContext.BaseDirectory, runtimeIdentifier);
        if (helper is null)
        {
            var error = new FileNotFoundException(
                "The Unix PTY host is missing.",
                UnixPtyHost.GetCandidatePaths(AppContext.BaseDirectory, runtimeIdentifier)[0]);
            RecordStartupFailure(error);
            throw error;
        }

        try
        {
            UnixPtyHost.EnsureExecutable(helper);
        }
        catch (Exception exception)
        {
            RecordStartupFailure(exception);
            throw;
        }

        var process = new Process
        {
            StartInfo = CreateStartInfo(helper, options),
            EnableRaisingEvents = true,
        };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Failed to start the Unix PTY host.");
            }
        }
        catch (Exception exception)
        {
            process.Dispose();
            RecordStartupFailure(exception);
            throw;
        }

        var lifetime = new CancellationTokenSource();
        var generation = Interlocked.Increment(ref _generation);
        _process = process;
        _input = process.StandardInput.BaseStream;
        _lifetime = lifetime;
        var input = _input;
        _writer = new OrderedInputWriter(
            async (data, token) =>
            {
                await input.WriteAsync(data, token).ConfigureAwait(false);
                await input.FlushAsync(token).ConfigureAwait(false);
            },
            error =>
            {
                Faulted?.Invoke(this, error);
                lock (_stateLock)
                {
                    if (generation == _generation && !lifetime.IsCancellationRequested)
                    {
                        _requestedExitReason ??= TerminalExitReason.ConnectionFailure;
                        lifetime.Cancel();
                        KillIfRunning(process);
                    }
                }
            },
            lifetime.Token,
            () => Cancel(generation));
        _lastOptions = options;
        _hasStarted = true;
        _exitPublished = false;
        _requestedExitReason = null;
        _stderr = string.Empty;
        Columns = Math.Clamp(options.Columns, 1, ushort.MaxValue);
        Rows = Math.Clamp(options.Rows, 1, ushort.MaxValue);
        ProcessMetadata = new TerminalProcessMetadata(
            Guid.NewGuid(),
            process.Id,
            options.CommandLine,
            options.WorkingDirectory ?? Environment.CurrentDirectory,
            DateTimeOffset.UtcNow);
        LastExitInfo = null;
        IsRunning = true;
        State = TerminalConnectionState.Connected;
        _readTask = ReadOutputAsync(process.StandardOutput.BaseStream, lifetime.Token);
        _stderrTask = ReadErrorAsync(process.StandardError, lifetime.Token);
        _waitTask = ObserveExitAsync(process, generation, options);
        _cancellationRegistration = cancellationToken.Register(
            static state =>
            {
                var cancellation = (CancellationState)state!;
                cancellation.Connection.Cancel(cancellation.Generation);
            },
            new CancellationState(this, generation));
    }

    private static ProcessStartInfo CreateStartInfo(
        string helper,
        TerminalLaunchOptions options)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = helper,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(Math.Clamp(options.Columns, 1, ushort.MaxValue).ToString());
        startInfo.ArgumentList.Add(Math.Clamp(options.Rows, 1, ushort.MaxValue).ToString());
        startInfo.ArgumentList.Add(options.WorkingDirectory ?? Environment.CurrentDirectory);
        if (options.Arguments is { } arguments)
        {
            // dt-pty-host passes the extra arguments to "sh -lc" as positional
            // parameters of the fixed bootstrap script: data, never source.
            ArgumentVectorLaunch.Validate(arguments);
            startInfo.ArgumentList.Add(ArgumentVectorLaunch.UnixBootstrapScript);
            startInfo.ArgumentList.Add(ArgumentVectorLaunch.UnixBootstrapName);
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }
        }
        else
        {
            startInfo.ArgumentList.Add(options.CommandLine);
        }
        if (!options.InheritEnvironment)
        {
            startInfo.Environment.Clear();
        }

        foreach (var pair in options.EnvironmentVariables)
        {
            if (pair.Value is null)
            {
                startInfo.Environment.Remove(pair.Key);
            }
            else
            {
                startInfo.Environment[pair.Key] = pair.Value;
            }
        }

        UnixTerminalEnvironment.Apply(startInfo.Environment, OperatingSystem.IsMacOS());
        return startInfo;
    }

    private async Task ReadOutputAsync(Stream output, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var count = await output.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (count == 0)
                {
                    return;
                }

                OutputReceived?.Invoke(this, buffer.AsMemory(0, count).ToArray());
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            Faulted?.Invoke(this, exception);
        }
    }

    private async Task ReadErrorAsync(
        StreamReader error,
        CancellationToken cancellationToken)
    {
        try
        {
            _stderr = await error.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task ObserveExitAsync(
        Process process,
        long generation,
        TerminalLaunchOptions options)
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (generation != Volatile.Read(ref _generation) ||
                !ReferenceEquals(process, _process))
            {
                return;
            }

            if (_readTask is not null)
            {
                await _readTask.ConfigureAwait(false);
            }

            if (_stderrTask is not null)
            {
                await _stderrTask.ConfigureAwait(false);
            }

            TerminalExitReason reason;
            lock (_stateLock)
            {
                reason = _requestedExitReason ?? TerminalExitReason.ProcessExited;
            }

            PublishExit(process.ExitCode, reason, options, generation);
            CleanupProcess(process);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void PublishExit(
        int? exitCode,
        TerminalExitReason reason,
        TerminalLaunchOptions options,
        long generation)
    {
        TerminalExitInfo exit;
        lock (_stateLock)
        {
            if (_exitPublished || generation != _generation)
            {
                return;
            }

            _exitPublished = true;
            IsRunning = false;
            State = reason == TerminalExitReason.ProcessExited && exitCode != 0
                ? TerminalConnectionState.Failed
                : TerminalConnectionState.Closed;
            exit = new TerminalExitInfo(
                ProcessMetadata,
                exitCode,
                reason,
                TerminalCloseOnExit.ShouldClose(
                    options.CloseOnExit,
                    reason,
                    exitCode,
                    options.IsDefaultTerminalSession),
                DateTimeOffset.UtcNow);
            LastExitInfo = exit;
        }

        SessionExited?.Invoke(this, exit);
        Exited?.Invoke(this, exitCode.GetValueOrDefault());
        if (exitCode is not 0 && !string.IsNullOrWhiteSpace(_stderr))
        {
            Faulted?.Invoke(
                this,
                new IOException($"Linux PTY host exited with code {exitCode}: {_stderr.Trim()}"));
        }
    }

    private async Task StopCoreAsync(
        TerminalExitReason reason,
        CancellationToken cancellationToken)
    {
        var process = _process;
        if (process is null)
        {
            return;
        }

        State = TerminalConnectionState.Closing;
        var generation = _generation;
        lock (_stateLock)
        {
            _requestedExitReason ??= reason;
        }

        _cancellationRegistration.Dispose();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            if (_writer is { } writer)
            {
                writer.Post("C\n"u8);
                writer.Complete();
                await writer.Completion.WaitAsync(deadline.Token).ConfigureAwait(false);
            }

            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            if (!process.HasExited)
            {
                Faulted?.Invoke(this, new IOException(
                    "Terminal shutdown could not drain input; the PTY host will be terminated.", ex));
                KillIfRunning(process);
            }
        }
        finally
        {
            _writer?.Complete();
            if (_lifetime is not null)
            {
                await _lifetime.CancelAsync().ConfigureAwait(false);
            }
        }

        if (!process.HasExited)
        {
            KillIfRunning(process);
        }

        await process.WaitForExitAsync().ConfigureAwait(false);
        if (_writer is not null)
        {
            await _writer.Completion.ConfigureAwait(false);
        }

        if (_readTask is not null)
        {
            await _readTask.ConfigureAwait(false);
        }

        if (_stderrTask is not null)
        {
            await _stderrTask.ConfigureAwait(false);
        }

        PublishExit(
            process.HasExited ? process.ExitCode : null,
            reason,
            _lastOptions!,
            generation);
        if (_lifetime is not null)
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
        }

        CleanupProcess(process);
    }

    private void CleanupProcess(Process process)
    {
        _cancellationRegistration.Dispose();
        var input = _input;
        var lifetime = _lifetime;
        lock (_stateLock)
        {
            _process = null;
            _input = null;
            _writer = null;
            _lifetime = null;
        }

        input?.Dispose();
        process.Dispose();
        lifetime?.Dispose();
        _readTask = null;
        _stderrTask = null;
        _waitTask = null;
    }

    private void RecordStartupFailure(Exception? error)
    {
        lock (_stateLock)
        {
            IsRunning = false;
            State = TerminalConnectionState.Failed;
            LastExitInfo = new TerminalExitInfo(
                null,
                null,
                TerminalExitReason.StartupFailure,
                false,
                DateTimeOffset.UtcNow);
        }

        if (error is not null)
        {
            Faulted?.Invoke(this, error);
        }
    }

    private OrderedInputWriter GetWriter()
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (State != TerminalConnectionState.Connected)
            {
                throw new InvalidOperationException("The Linux PTY connection is not accepting input.");
            }

            return _writer ?? throw new InvalidOperationException(
                "The Linux PTY connection is not running.");
        }

    }

    private void Cancel(long generation)
    {
        lock (_stateLock)
        {
            if (_disposed || generation != _generation || _process is null)
            {
                return;
            }

            _requestedExitReason = TerminalExitReason.Cancelled;
            _lifetime?.Cancel();
            KillIfRunning(_process);
        }
    }

    private static void KillIfRunning(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
        }
    }

    private static byte[] CreateDataFrame(ReadOnlySpan<byte> data)
    {
        if (data.Length > OrderedInputWriter.MaximumBytes - 32)
        {
            throw new IOException("Terminal input exceeds the 4 MiB queue limit.");
        }

        var header = Encoding.ASCII.GetBytes($"D {data.Length}\n");
        var frame = new byte[header.Length + data.Length];
        header.CopyTo(frame, 0);
        data.CopyTo(frame.AsSpan(header.Length));
        return frame;
    }

    private static void ValidateOptions(
        TerminalLaunchOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.CommandLine);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("Unix PTY requires Linux or macOS.");
        }

        if (options.Columns is < 1 or > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(TerminalLaunchOptions.Columns),
                "Columns must be between 1 and 65535.");
        }

        if (options.Rows is < 1 or > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(TerminalLaunchOptions.Rows),
                "Rows must be between 1 and 65535.");
        }
    }

    private sealed record CancellationState(LinuxPtyConnection Connection, long Generation);
}
