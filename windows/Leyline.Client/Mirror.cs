// SPDX-License-Identifier: Apache-2.0

using System.Collections.Immutable;
using Leyline.V1;

namespace Leyline.Client;

/// <summary>What the daemon last said it has. The app draws this and nothing it assumed (invariant
/// 1): a snapshot, then every event folded in by replacing the whole object it carries.</summary>
public sealed record Mirror
{
    public static readonly Mirror Empty = new();

    public ulong Seq { get; init; }
    public DaemonInfo? Daemon { get; init; }
    public ImmutableSortedDictionary<string, DeviceDescriptor> Devices { get; init; } = Map<DeviceDescriptor>();
    public ImmutableSortedDictionary<string, Capture> Captures { get; init; } = Map<Capture>();
    public ImmutableSortedDictionary<string, Channel> Channels { get; init; } = Map<Channel>();
    public ImmutableSortedDictionary<string, Sink> Sinks { get; init; } = Map<Sink>();
    public ImmutableSortedDictionary<string, Job> Jobs { get; init; } = Map<Job>();
    public ImmutableSortedDictionary<string, Playback> Playbacks { get; init; } = Map<Playback>();

    private static ImmutableSortedDictionary<string, T> Map<T>() =>
        ImmutableSortedDictionary.Create<string, T>(StringComparer.Ordinal);

    public static Mirror From(GetStateResponse s) => new()
    {
        Seq = s.EventSeq,
        Daemon = s.Daemon,
        Devices = Map<DeviceDescriptor>().AddRange(s.Devices.ToDictionary(d => d.DeviceId)),
        Captures = Map<Capture>().AddRange(s.Captures.ToDictionary(c => c.CaptureId)),
        Channels = Map<Channel>().AddRange(s.Channels.ToDictionary(c => c.ChannelId)),
        Sinks = Map<Sink>().AddRange(s.Sinks.ToDictionary(k => k.SinkId)),
        Jobs = Map<Job>().AddRange(s.Jobs.ToDictionary(j => j.JobId)),
        Playbacks = Map<Playback>().AddRange(s.Playbacks.ToDictionary(p => p.PlaybackId)),
    };

    /// <summary>Whether <paramref name="e"/> follows what is here with nothing missed between.</summary>
    public bool Follows(Event e) => e.Seq <= Seq + 1;

    public Mirror Fold(Event e)
    {
        if (e.Seq <= Seq)
        {
            return this; // the snapshot already has it
        }
        var next = this with { Seq = e.Seq };
        // An object whose state is unset is a tombstone: it is gone.
        return e.BodyCase switch
        {
            Event.BodyOneofCase.Device => next with { Devices = Devices.SetItem(e.Device.DeviceId, e.Device) },
            Event.BodyOneofCase.Capture => next with
            {
                Captures = Put(Captures, e.Capture.CaptureId, e.Capture, e.Capture.State != 0),
            },
            Event.BodyOneofCase.Channel => next with
            {
                Channels = Put(Channels, e.Channel.ChannelId, e.Channel, e.Channel.State != 0),
            },
            Event.BodyOneofCase.Sink => next with { Sinks = Put(Sinks, e.Sink.SinkId, e.Sink, e.Sink.State != 0) },
            Event.BodyOneofCase.Job => next with { Jobs = Jobs.SetItem(e.Job.JobId, e.Job) },
            Event.BodyOneofCase.Playback => next with
            {
                Playbacks = Put(Playbacks, e.Playback.PlaybackId, e.Playback, e.Playback.State != 0),
            },
            _ => next,
        };
    }

    private static ImmutableSortedDictionary<string, T> Put<T>(
        ImmutableSortedDictionary<string, T> map, string id, T value, bool alive) =>
        alive ? map.SetItem(id, value) : map.Remove(id);
}
