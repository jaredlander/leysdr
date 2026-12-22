// SPDX-License-Identifier: Apache-2.0

using System.Security.Cryptography;
using Grpc.Core;

namespace Leyline.Client;

/// <summary>Who this process is on every RPC. gRPC has no connection identity, so the daemon
/// attributes what a client causes to these three keys (docs/dev/engine-internals.md, "Client
/// identity and ownership").</summary>
public sealed record ClientIdentity(string Id, string Kind, string Label)
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static ClientIdentity Fresh(string kind = "app", string label = "Leyline") =>
        new($"{kind}_{NewUlid(DateTimeOffset.UtcNow)}", kind, label);

    internal Metadata Metadata => new()
    {
        { "leyline-client-id", Id },
        { "leyline-client-kind", Kind },
        { "leyline-client-label", Label },
    };

    /// <summary>48 bits of milliseconds and 80 of entropy, as 26 characters of Crockford base32.</summary>
    internal static string NewUlid(DateTimeOffset now)
    {
        var value = (UInt128)(ulong)now.ToUnixTimeMilliseconds() << 80;
        foreach (var b in RandomNumberGenerator.GetBytes(10).Select((b, i) => (UInt128)b << (8 * i)))
        {
            value |= b;
        }
        return string.Create(26, value, static (text, v) =>
        {
            for (var i = text.Length - 1; i >= 0; i--, v >>= 5)
            {
                text[i] = Alphabet[(int)(v & 31)];
            }
        });
    }
}
