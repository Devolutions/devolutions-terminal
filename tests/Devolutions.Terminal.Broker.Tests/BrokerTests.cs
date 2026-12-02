using System.IO.Pipes;
using Devolutions.Terminal.Broker;
using Xunit;

namespace Devolutions.Terminal.Broker.Tests;

public sealed class BrokerTests
{
    [Fact]
    public async Task ConcurrentClientsAreServedBySinglePrimary()
    {
        using var fixture = new BrokerFixture();
        await using var host = Assert.IsType<BrokerHost>(
            BrokerHost.TryCreate(new EchoHandler(), fixture.Key, fixture.Directory));
        Assert.Null(BrokerHost.TryCreate(new EchoHandler(), fixture.Key, fixture.Directory));

        var clients = Enumerable.Range(0, 24)
            .Select(async index => await new BrokerClient(fixture.Key, fixture.Directory)
                .SendAsync("use-any", $"payload-{index}"))
            .ToArray();
        var responses = await Task.WhenAll(clients);

        Assert.All(responses, response => Assert.Equal(BrokerStatus.Success, response.Status));
        Assert.Equal(
            Enumerable.Range(0, 24).Select(index => $"payload-{index}").Order(),
            responses.Select(response => response.Message).Order());
    }

    [Fact]
    public async Task LockedEndpointFileReadsAsUnavailable()
    {
        using var fixture = new BrokerFixture();
        await using var host = Assert.IsType<BrokerHost>(
            BrokerHost.TryCreate(new EchoHandler(), fixture.Key, fixture.Directory));
        var store = new BrokerEndpointStore(fixture.Directory, fixture.Key);

        using (new FileStream(store.EndpointPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(store.Read());
            var response = await new BrokerClient(fixture.Key, fixture.Directory).SendAsync("use-any", "payload");
            Assert.NotEqual(BrokerStatus.Success, response.Status);
        }

        Assert.Equal(host.Endpoint, store.Read());
    }

    [Fact]
    public async Task AuthenticationTokenMismatchIsRejected()
    {
        using var fixture = new BrokerFixture();
        await using var host = Assert.IsType<BrokerHost>(
            BrokerHost.TryCreate(new EchoHandler(), fixture.Key, fixture.Directory));
        var store = new BrokerEndpointStore(fixture.Directory, fixture.Key);
        store.Write(host.Endpoint with { AuthenticationToken = "BADTOKEN" });

        var response = await new BrokerClient(fixture.Key, fixture.Directory)
            .SendAsync("use-any", "payload");

        Assert.Equal(BrokerStatus.Unauthorized, response.Status);
    }

    [Fact]
    public async Task StaleEndpointIsRemovedAndReported()
    {
        using var fixture = new BrokerFixture();
        var store = new BrokerEndpointStore(fixture.Directory, fixture.Key);
        store.Write(new(
            BrokerProtocol.Version,
            $"missing-{Guid.NewGuid():N}",
            "token",
            int.MaxValue));

        var response = await new BrokerClient(fixture.Key, fixture.Directory)
            .SendAsync("use-any", "payload", TimeSpan.FromMilliseconds(100));

        Assert.Equal(BrokerStatus.Unavailable, response.Status);
        Assert.False(File.Exists(store.EndpointPath));
    }

    [Fact]
    public void ServerEnforcesCurrentUserOnlyPipeOption()
    {
        Assert.True(BrokerHost.SecurePipeOptions.HasFlag(PipeOptions.CurrentUserOnly));
    }

    [Fact]
    public async Task SlowFirstWindowIsDispatchedOnce()
    {
        using var fixture = new BrokerFixture();
        var handler = new GateHandler();
        var client = new BrokerClient(fixture.Key, fixture.Directory);
        // Election happens before the new primary publishes its endpoint.
        var launch = client.ForwardToPrimaryAsync("use-new", "launch").AsTask();
        await using var host = Assert.IsType<BrokerHost>(
            BrokerHost.TryCreate(handler, fixture.Key, fixture.Directory));
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(TimeSpan.FromSeconds(1));
        handler.Release.SetResult();

        Assert.Equal(BrokerStatus.Success, (await launch).Status);
        Assert.Equal(1, handler.DispatchCount);
    }

    [Fact]
    public async Task UnacknowledgedActivationDoesNotPermitAnotherLaunch()
    {
        using var fixture = new BrokerFixture();
        var handler = new GateHandler();
        await using var host = Assert.IsType<BrokerHost>(
            BrokerHost.TryCreate(handler, fixture.Key, fixture.Directory));
        var client = new BrokerClient(fixture.Key, fixture.Directory);

        var pending = client.SendAsync("use-new", "launch", TimeSpan.FromSeconds(1)).AsTask();
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var unacknowledged = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        handler.Release.TrySetResult();

        // A separate, intentional launch with the same payload still works.
        var second = await client.SendAsync("use-new", "launch");

        Assert.Equal(BrokerStatus.Failed, unacknowledged.Status);
        Assert.Equal(BrokerStatus.Success, second.Status);
        Assert.Equal(2, handler.DispatchCount);
        Assert.True(File.Exists(new BrokerEndpointStore(fixture.Directory, fixture.Key).EndpointPath));
    }

    [Fact]
    public async Task ProtocolMismatchReturnsCapabilities()
    {
        using var fixture = new BrokerFixture();
        await using var host = Assert.IsType<BrokerHost>(
            BrokerHost.TryCreate(new EchoHandler(), fixture.Key, fixture.Directory));
        var store = new BrokerEndpointStore(fixture.Directory, fixture.Key);
        store.Write(host.Endpoint with { ProtocolVersion = BrokerProtocol.Version + 1 });

        var response = await new BrokerClient(fixture.Key, fixture.Directory)
            .SendAsync("use-any", "payload");

        Assert.Equal(BrokerStatus.VersionMismatch, response.Status);
    }

    private sealed class EchoHandler : IBrokerRequestHandler
    {
        public ValueTask<BrokerDispatchResult> HandleAsync(
            string targetWindow,
            string payload,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(new BrokerDispatchResult(BrokerStatus.Success, payload, 1, "test"));
    }

    private sealed class GateHandler : IBrokerRequestHandler
    {
        private int _dispatchCount;
        public int DispatchCount => Volatile.Read(ref _dispatchCount);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<BrokerDispatchResult> HandleAsync(
            string targetWindow,
            string payload,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _dispatchCount);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new(BrokerStatus.Success, payload);
        }
    }

    private sealed class BrokerFixture : IDisposable
    {
        public BrokerFixture()
        {
            Directory = Path.Combine(Path.GetTempPath(), $"wt-broker-tests-{Guid.NewGuid():N}");
            System.IO.Directory.CreateDirectory(Directory);
        }

        public string Directory { get; }
        public string Key { get; } = Guid.NewGuid().ToString("N");

        public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
    }
}
