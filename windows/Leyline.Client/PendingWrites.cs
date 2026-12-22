// SPDX-License-Identifier: Apache-2.0

using Leyline.V1;

namespace Leyline.Client;

/// <summary>The writes of one tick, the last of each parameter on each target. A drag makes dozens a
/// second, and only where it is now matters.</summary>
internal sealed class PendingWrites
{
    private readonly Dictionary<(string Target, ParamWrite.ParamOneofCase Kind), ParamWrite> pending = [];
    private readonly List<(string, ParamWrite.ParamOneofCase)> order = [];
    private ulong tag;

    public ulong Set(ParamWrite write)
    {
        write.Tag = ++tag;
        // A measured squelch and a chosen one are the same parameter.
        var kind = write.ParamCase == ParamWrite.ParamOneofCase.SquelchAutoDb
            ? ParamWrite.ParamOneofCase.SquelchDb
            : write.ParamCase;
        // Two gain stages of one radio are not.
        var target = kind == ParamWrite.ParamOneofCase.Gain ? $"{write.TargetId}/{write.Gain.Element}" : write.TargetId;
        if (!pending.ContainsKey((target, kind)))
        {
            order.Add((target, kind));
        }
        pending[(target, kind)] = write;
        return write.Tag;
    }

    /// <summary>Everything pending, the longest waiting first, leaving nothing.</summary>
    public IReadOnlyList<ParamWrite> Drain()
    {
        ParamWrite[] writes = [.. order.Select(key => pending[key])];
        pending.Clear();
        order.Clear();
        return writes;
    }
}
