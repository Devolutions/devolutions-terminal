using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;

namespace Devolutions.Terminal.Broker;

public sealed class BrokerClient
{
    private static readonly TimeSpan ActivationTimeout = TimeSpan.FromSeconds(30);
    private readonly BrokerEndpointStore _endpointStore;

    public BrokerClient(string instanceKey = "default", string? endpointDirectory = null)
    {
        _endpointStore = new BrokerEndpointStore(endpointDirectory, instanceKey);
    }

    public async ValueTask<BrokerResponse> ForwardToPrimaryAsync(string targetWindow, string payload)
    {
        // The election winner may not have published its endpoint yet.
        for (var attempt = 1; ; attempt++)
        {
            var response = await SendToEndpointAsync(
                targetWindow, payload, TimeSpan.FromMilliseconds(500), ActivationTimeout, CancellationToken.None)
                .ConfigureAwait(false);
            if (response.Status != BrokerStatus.Unavailable || attempt == 10)
            {
                return response;
            }

            await Task.Delay(50).ConfigureAwait(false);
        }
    }

    public ValueTask<BrokerResponse> SendAsync(
        string targetWindow,
        string payload,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        SendToEndpointAsync(targetWindow, payload, timeout ?? TimeSpan.FromSeconds(2),
            timeout ?? ActivationTimeout, cancellationToken);

    private async ValueTask<BrokerResponse> SendToEndpointAsync(
        string targetWindow,
        string payload,
        TimeSpan connectTimeout,
        TimeSpan requestTimeout,
        CancellationToken cancellationToken)
    {
        var endpoint = _endpointStore.Read();
        if (endpoint is null)
        {
            return BrokerResponse.Unavailable("No Devolutions Terminal broker is running.");
        }

        if (endpoint.ProtocolVersion != BrokerProtocol.Version)
        {
            return new(
                BrokerProtocol.Version,
                string.Empty,
                BrokerStatus.VersionMismatch,
                $"Endpoint protocol {endpoint.ProtocolVersion} is not supported.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(requestTimeout);
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        connect.CancelAfter(connectTimeout);
        var request = new BrokerRequest(
            BrokerProtocol.Version,
            Guid.NewGuid().ToString("N"),
            BrokerIdentity.CurrentUser,
            endpoint.AuthenticationToken,
            targetWindow,
            payload);
        try
        {
            while (true)
            {
                await using var pipe = new NamedPipeClientStream(
                    ".",
                    endpoint.PipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.ConnectAsync(connect.Token).ConfigureAwait(false);
                }
                catch (IOException) when (!connect.IsCancellationRequested)
                {
                    await Task.Delay(10, connect.Token).ConfigureAwait(false);
                    continue;
                }

                return await SendConnectedAsync(pipe, request, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException)
        {
            DeleteStaleEndpoint(endpoint);
            return BrokerResponse.Unavailable($"Could not connect to the broker: {ex.Message}");
        }
    }

    private static async ValueTask<BrokerResponse> SendConnectedAsync(
        NamedPipeClientStream pipe, BrokerRequest request, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(request, BrokerJsonContext.Default.BrokerRequest);
        try
        {
            await BrokerHost.WriteFrameAsync(pipe, bytes, cancellationToken).ConfigureAwait(false);
            var responseBytes = await BrokerHost.ReadFrameAsync(pipe, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize(responseBytes, BrokerJsonContext.Default.BrokerResponse)
                ?? throw new InvalidDataException("The broker returned an empty response.");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or
            InvalidDataException or JsonException)
        {
            // Unavailable invites a retry (or a new host). Losing the reply does not undo the window.
            return new(BrokerProtocol.Version, request.RequestId, BrokerStatus.Failed,
                $"The broker did not confirm the launch. It may already have been executed: {ex.Message}");
        }
    }

    private void DeleteStaleEndpoint(BrokerEndpoint endpoint)
    {
        try
        {
            using var process = Process.GetProcessById(endpoint.ProcessId);
            if (!process.HasExited)
            {
                return;
            }
        }
        catch (ArgumentException)
        {
        }

        _endpointStore.DeleteIfMatches(endpoint);
    }
}
