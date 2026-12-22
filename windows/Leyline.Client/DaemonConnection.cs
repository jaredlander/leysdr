// SPDX-License-Identifier: Apache-2.0

using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Leyline.V1;

namespace Leyline.Client;

/// <summary>One client of one daemon: gRPC over its Unix socket, which Windows has too. Nothing
/// connects until the first call, and a socket nobody listens on fails that call with
/// <c>UNAVAILABLE</c>.</summary>
public sealed class DaemonConnection : IDisposable
{
    private readonly GrpcChannel channel;

    public DaemonConnection(string? socketPath = null, ClientIdentity? identity = null)
    {
        Path = socketPath ?? SocketPath.Default();
        Identity = identity ?? ClientIdentity.Fresh();
        channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler
            {
                ConnectCallback = async (_, cancel) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path), cancel).ConfigureAwait(false);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                },
                // A proxy set for the web has no business with a socket on this machine.
                UseProxy = false,
                EnableMultipleHttp2Connections = true,
            },
            DisposeHttpClient = true,
            // The assistant's conversations and the ledger make a state larger than gRPC's 4 MB.
            MaxReceiveMessageSize = 64 << 20,
        });
        var invoker = channel.Intercept(metadata =>
        {
            foreach (var entry in Identity.Metadata)
            {
                metadata.Add(entry);
            }
            return metadata;
        });
        Control = new(invoker);
        Bulk = new(invoker);
        Telemetry = new(invoker);
        Jobs = new(invoker);
        Resources = new(invoker);
    }

    public string Path { get; }
    public ClientIdentity Identity { get; }
    public Control.ControlClient Control { get; }
    public Bulk.BulkClient Bulk { get; }
    public Telemetry.TelemetryClient Telemetry { get; }
    public Jobs.JobsClient Jobs { get; }
    public Resources.ResourcesClient Resources { get; }

    /// <summary>Awaits a call and turns its refusal into a <see cref="LeylineException"/>.</summary>
    public static async Task<T> Call<T>(AsyncUnaryCall<T> call)
    {
        using (call)
        {
            try
            {
                return await call.ConfigureAwait(false);
            }
            catch (RpcException e)
            {
                throw LeylineException.From(e);
            }
        }
    }

    /// <summary>The messages of a streaming call until it ends or <paramref name="cancel"/> does.</summary>
    public static async IAsyncEnumerable<T> Read<T>(
        AsyncServerStreamingCall<T> call, [EnumeratorCancellation] CancellationToken cancel = default)
    {
        using (call)
        {
            while (true)
            {
                try
                {
                    if (!await call.ResponseStream.MoveNext(cancel).ConfigureAwait(false))
                    {
                        yield break;
                    }
                }
                catch (RpcException e)
                {
                    cancel.ThrowIfCancellationRequested();
                    throw LeylineException.From(e);
                }
                yield return call.ResponseStream.Current;
            }
        }
    }

    public Task<GetStateResponse> StateAsync(CancellationToken cancel = default) =>
        Call(Control.GetStateAsync(
            new GetStateRequest { Scope = new EventScope { Daemon = true } },
            deadline: DateTime.UtcNow.AddSeconds(5), cancellationToken: cancel));

    public void Dispose() => channel.Dispose();
}
