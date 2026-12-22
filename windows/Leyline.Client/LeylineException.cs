// SPDX-License-Identifier: Apache-2.0

using Grpc.Core;
using Leyline.V1;

namespace Leyline.Client;

/// <summary>A refusal with the daemon's stable code, which a caller branches on, and its sentence,
/// which a person reads.</summary>
public sealed class LeylineException(string code, string message, string target = "", Exception? inner = null)
    : Exception(message, inner)
{
    /// <summary>The trailer the daemon puts a serialised <see cref="ErrorDetail"/> in.</summary>
    private const string Trailer = "leyline-error-bin";

    public string Code { get; } = code;
    public string Target { get; } = target;

    /// <summary>Nothing is listening on the socket, or it went away.</summary>
    public bool IsUnreachable => Code == "UNAVAILABLE";

    public static LeylineException From(RpcException e)
    {
        if (e.Trailers.GetValueBytes(Trailer) is { } bytes)
        {
            var detail = ErrorDetail.Parser.ParseFrom(bytes);
            return new(detail.Code, detail.Message, detail.Target, e);
        }
        return e.StatusCode switch
        {
            StatusCode.Unavailable => new("UNAVAILABLE", "The Leyline engine is not running", "", e),
            StatusCode.Cancelled => new("CANCELED", "Cancelled", "", e),
            StatusCode.DeadlineExceeded => new("DEADLINE_EXCEEDED", "The Leyline engine did not answer in time", "", e),
            _ => new(e.StatusCode.ToString().ToUpperInvariant(), e.Status.Detail, "", e),
        };
    }
}
