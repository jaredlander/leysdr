// SPDX-License-Identifier: Apache-2.0

using System.Threading.Channels;
using Leyline.V1;
using Channel = Leyline.V1.Channel;

namespace Leyline.Client;

public enum LinkState { Connecting, Live, Offline }

/// <summary>What the window listens to, kept so a daemon that comes back is tuned to it again.</summary>
public sealed record Listening(ulong Hz, DemodMode Mode, uint BandwidthHz);

/// <summary>
/// One window's radio: the mirror of the daemon's state, the capture it looks at, and the channel and
/// sink it made. Every property is what the daemon said; a command asks, and the event that answers
/// changes the property.
/// </summary>
/// <remarks>Commands run one at a time. The events are raised on whichever thread the news came in on,
/// so a window posts them to its own.</remarks>
public sealed class RadioSession : IAsyncDisposable
{
    private static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan WriteTick = TimeSpan.FromMilliseconds(20);

    private readonly DaemonConnection daemon;
    private readonly Engine? engine;
    private readonly CancellationTokenSource closing = new();
    private readonly SemaphoreSlim commands = new(1);
    private readonly Lock gate = new();
    private readonly PendingWrites pending = new();
    private readonly Channel<bool> writesWaiting = System.Threading.Channels.Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    private Task running = Task.CompletedTask;
    private string? channelId;
    private string? sinkId;
    private string? chosenDevice;
    private Listening? wanted;
    private double volume = 1;
    private (string Id, CancellationTokenSource Cancel)? spectrum;
    private (string Id, CancellationTokenSource Cancel)? telemetry;
    private volatile SpectrumRow? latest;

    public RadioSession(string? socketPath = null, Engine? engine = null)
    {
        daemon = new DaemonConnection(socketPath);
        this.engine = engine;
    }

    /// <summary>The state, the link or the notice changed.</summary>
    public event Action? Changed;

    /// <summary>A row of the capture's spectrum arrived.</summary>
    public event Action<SpectrumRow>? RowArrived;

    /// <summary>The channel's level, ten times a second.</summary>
    public event Action<Meter>? Metered;

    public Mirror Mirror { get; private set; } = Mirror.Empty;
    public LinkState Link { get; private set; } = LinkState.Connecting;

    /// <summary>The last thing that went wrong, as a sentence; null once dismissed or once a command works.</summary>
    public string? Notice { get; private set; }

    /// <summary>The radio in use: the one chosen, or the first that can be used.</summary>
    public DeviceDescriptor? Device =>
        chosenDevice is { } id && Mirror.Devices.TryGetValue(id, out var chosen)
            ? chosen
            : Mirror.Devices.Values.OrderBy(d => d.State switch
            {
                DeviceState.Available => 0,
                DeviceState.InUse => d.Features.ContainsKey("held_externally") ? 2 : 1,
                _ => 3,
            }).FirstOrDefault();

    /// <summary>The device's capture, whoever made it: a radio has one, and clients share it.</summary>
    public Capture? Capture => Device is { } d ? Mirror.Captures.Values.FirstOrDefault(c => c.DeviceId == d.DeviceId) : null;

    /// <summary>The channel this window made.</summary>
    public Channel? Channel => channelId is { } id ? Mirror.Channels.GetValueOrDefault(id) : null;

    public Sink? Sink => sinkId is { } id ? Mirror.Sinks.GetValueOrDefault(id) : null;
    public bool Muted => Channel is not null && Sink is null;
    public double Volume => Sink is { SystemAudio: { } audio } ? (audio.HasVolume ? audio.Volume : 1) : volume;
    public SpectrumRow? LatestRow => latest;
    public string SocketPath => daemon.Path;

    public ulong? TunedHz => Channel is { } ch && Mirror.Captures.TryGetValue(ch.CaptureId, out var c)
        ? (ulong)((long)c.CenterHz + ch.OffsetHz)
        : null;

    /// <summary>The recording of what this window hears, while it runs.</summary>
    public Job? Recording => Mirror.Jobs.Values.FirstOrDefault(j =>
        j.State is JobState.Running or JobState.Degraded
        && j.ConfigCase == Job.ConfigOneofCase.Record && j.Record.ChannelId is { Length: > 0 } on && on == channelId);

    public Playback? Playback => Mirror.Playbacks.Values.FirstOrDefault(p => p.CreatedBy?.ClientId == daemon.Identity.Id);

    /// <summary>Connects, and stays connected until disposed. Starts the engine once if nothing answers.</summary>
    public void Start() => running = Task.WhenAll(FollowAsync(closing.Token), FlushWritesAsync(closing.Token));

    public void Dismiss()
    {
        Notice = null;
        Changed?.Invoke();
    }

    // The link.

    private async Task FollowAsync(CancellationToken cancel)
    {
        var mayStart = engine is not null;
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                await FollowOnceAsync(cancel).ConfigureAwait(false);
                // The stream ended or an event was missed: take a new snapshot.
                mayStart = engine is not null;
                continue;
            }
            catch (LeylineException e) when (e.IsUnreachable && mayStart)
            {
                mayStart = false;
                SetLink(LinkState.Connecting, null);
                try
                {
                    await engine!.StartAsync(daemon.Path, cancel).ConfigureAwait(false);
                    continue;
                }
                catch (LeylineException failure)
                {
                    SetLink(LinkState.Offline, failure.Message);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
            catch (LeylineException e)
            {
                // Keeps the reason the engine did not start, which says more than "not running".
                SetLink(LinkState.Offline, e.IsUnreachable ? Notice ?? e.Message : e.Message);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                return;
            }
            StopStreams();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>A snapshot, then events folded over it, until one is missed or the stream ends.</summary>
    private async Task FollowOnceAsync(CancellationToken cancel)
    {
        var snapshot = Mirror.From(await daemon.StateAsync(cancel).ConfigureAwait(false));
        // Holding this open is also what keeps the window's own channel alive.
        var scope = new EventScope { Daemon = true, SinceSeq = snapshot.Seq };
        using var call = daemon.Control.WatchEvents(scope, cancellationToken: cancel);
        lock (gate)
        {
            Mirror = snapshot;
        }
        SetLink(LinkState.Live, null);
        _ = ResumeAsync();
        await foreach (var e in DaemonConnection.Read(call, cancel).ConfigureAwait(false))
        {
            if (!Mirror.Follows(e))
            {
                return;
            }
            lock (gate)
            {
                Mirror = Mirror.Fold(e);
            }
            if (e.BodyCase == Event.BodyOneofCase.WriteRejected && e.CausedBy?.ClientId == daemon.Identity.Id)
            {
                Notice = e.WriteRejected.Error?.Message;
            }
            Remember();
            if (e.BodyCase == Event.BodyOneofCase.Device)
            {
                _ = ResumeAsync(); // a daemon that restarted finds its radios after it answers
            }
            FollowStreams();
            Changed?.Invoke();
        }
    }

    /// <summary>Tunes to what the window was hearing before the daemon went away, if anything.</summary>
    private async Task ResumeAsync()
    {
        if (wanted is { } was && Channel is null && Device is not null)
        {
            channelId = sinkId = null;
            await TuneAsync(was.Hz, was.Mode, was.BandwidthHz).ConfigureAwait(false);
        }
    }

    private void SetLink(LinkState link, string? notice)
    {
        Link = link;
        Notice = notice;
        if (link != LinkState.Live)
        {
            Mirror = Mirror.Empty; // nothing here is known to be so any more
        }
        FollowStreams();
        Changed?.Invoke();
    }

    // The two streams under the window: the capture's spectrum and the channel's meter.

    private void FollowStreams()
    {
        lock (gate)
        {
            var live = Link == LinkState.Live;
            Keep(ref spectrum, live ? Capture?.CaptureId : null, SpectrumAsync);
            Keep(ref telemetry, live ? Channel?.ChannelId : null, TelemetryAsync);
        }
    }

    private void StopStreams()
    {
        lock (gate)
        {
            Keep(ref spectrum, null, SpectrumAsync);
            Keep(ref telemetry, null, TelemetryAsync);
        }
    }

    private void Keep(
        ref (string Id, CancellationTokenSource Cancel)? stream, string? id,
        Func<string, CancellationToken, Task> run)
    {
        if (stream?.Id == id)
        {
            return;
        }
        stream?.Cancel.Cancel();
        stream = null;
        if (id is null)
        {
            return;
        }
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        stream = (id, cancel);
        _ = Task.Run(() => RepeatAsync(id, run, cancel.Token));
    }

    /// <summary>Opens a stream again when it ends early, as long as it is still wanted.</summary>
    private static async Task RepeatAsync(string id, Func<string, CancellationToken, Task> run, CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                await run(id, cancel).ConfigureAwait(false);
            }
            catch (LeylineException)
            {
                // The object is going, and its tombstone is on the way; or the link is, and the
                // loop above says so.
            }
            catch (OperationCanceledException)
            {
                return;
            }
            await Task.Delay(500, cancel).ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
        }
    }

    private async Task SpectrumAsync(string captureId, CancellationToken cancel)
    {
        latest = null;
        var descriptor = await DaemonConnection.Call(daemon.Bulk.SubscribeAsync(new SubscribeRequest
        {
            CaptureId = captureId,
            Kind = StreamKind.Fft,
            Policy = DeliveryPolicy.LatestWins,
            Fft = new FftParams { Bins = 4096, BinFormat = FftBinFormat.DbU8, RowsPerSecond = 25 },
        }, cancellationToken: cancel)).ConfigureAwait(false);
        var frames = daemon.Bulk.Stream(new StreamRef { StreamId = descriptor.StreamId }, cancellationToken: cancel);
        await foreach (var frame in DaemonConnection.Read(frames, cancel).ConfigureAwait(false))
        {
            var row = SpectrumRow.From(frame, descriptor);
            latest = row;
            RowArrived?.Invoke(row);
        }
    }

    private async Task TelemetryAsync(string channel, CancellationToken cancel)
    {
        var call = daemon.Telemetry.Subscribe(
            new TelemetrySubscription { ChannelId = channel, Types_ = { TelemetryType.Meter } }, cancellationToken: cancel);
        await foreach (var message in DaemonConnection.Read(call, cancel).ConfigureAwait(false))
        {
            if (message.Meter is { } meter)
            {
                Metered?.Invoke(meter);
            }
        }
    }

    // Writes: recorded at once, sent once a tick.

    private void Write(ParamWrite write)
    {
        lock (pending)
        {
            pending.Set(write);
        }
        writesWaiting.Writer.TryWrite(true);
    }

    private async Task FlushWritesAsync(CancellationToken cancel)
    {
        try
        {
            while (await writesWaiting.Reader.WaitToReadAsync(cancel).ConfigureAwait(false))
            {
                writesWaiting.Reader.TryRead(out _);
                IReadOnlyList<ParamWrite> writes;
                lock (pending)
                {
                    writes = pending.Drain();
                }
                try
                {
                    using var call = daemon.Control.WriteParams(cancellationToken: cancel);
                    foreach (var write in writes)
                    {
                        await call.RequestStream.WriteAsync(write, cancel).ConfigureAwait(false);
                    }
                    await call.RequestStream.CompleteAsync().ConfigureAwait(false);
                    await call.ResponseAsync.ConfigureAwait(false);
                }
                catch (Grpc.Core.RpcException e) when (!cancel.IsCancellationRequested)
                {
                    Report(LeylineException.From(e));
                }
                await Task.Delay(WriteTick, cancel).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or Grpc.Core.RpcException)
        {
            // Closing.
        }
    }

    /// <summary>Waits for the state to become what was asked for; false when it does not in time.</summary>
    private async Task<bool> ConfirmAsync(Func<bool> reached)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Look()
        {
            if (reached())
            {
                changed.TrySetResult();
            }
        }
        Changed += Look;
        try
        {
            Look();
            await changed.Task.WaitAsync(ConfirmTimeout, closing.Token).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            Changed -= Look;
        }
    }

    // Commands.

    /// <summary>Runs one command after the last. A refusal becomes the notice.</summary>
    private async Task<T?> CommandAsync<T>(Func<Task<T>> body)
    {
        try
        {
            await commands.WaitAsync(closing.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return default;
        }
        try
        {
            if (Notice is not null && Link == LinkState.Live)
            {
                Dismiss();
            }
            return await body().ConfigureAwait(false);
        }
        catch (LeylineException e)
        {
            Report(e);
            return default;
        }
        catch (OperationCanceledException)
        {
            return default;
        }
        finally
        {
            commands.Release();
        }
    }

    private Task CommandAsync(Func<Task> body) => CommandAsync(async () =>
    {
        await body().ConfigureAwait(false);
        return true;
    });

    private void Report(LeylineException e)
    {
        if (e.Code != "CANCELED")
        {
            Notice = e.Message;
            Changed?.Invoke();
        }
    }

    public Task SelectDeviceAsync(string deviceId) => CommandAsync(async () =>
    {
        if (deviceId == Device?.DeviceId)
        {
            chosenDevice = deviceId;
            return;
        }
        await LeaveAsync().ConfigureAwait(false);
        chosenDevice = deviceId;
        FollowStreams();
        Changed?.Invoke();
    });

    /// <summary>
    /// Listens at <paramref name="hz"/>, in the band's mode unless one is given. The radio itself moves
    /// only when its span does not hold the frequency, and not over a job or another person until
    /// <paramref name="moveAnyway"/>: the answer is then who it would interrupt, and nothing has changed.
    /// </summary>
    public async Task<IReadOnlyList<string>> TuneAsync(
        ulong hz, DemodMode? mode = null, uint? bandwidthHz = null, bool moveAnyway = false) =>
        await CommandAsync(() => TuneCoreAsync(hz, mode, bandwidthHz, moveAnyway)).ConfigureAwait(false) ?? [];

    private async Task<IReadOnlyList<string>> TuneCoreAsync(ulong hz, DemodMode? mode, uint? width, bool moveAnyway)
    {
        var device = Device ?? throw new LeylineException("NO_DEVICE", "No radio is plugged in");
        var band = Bands.At(hz);
        // Inside one band the channel keeps what was chosen; another band brings its own.
        var stays = Channel is not null && TunedHz is { } was && Bands.At(was) == band;
        var m = mode ?? (stays ? Channel!.Mode : band?.ModeAt(hz) ?? DemodMode.Nfm);
        var bw = width ?? (stays && m == Channel!.Mode
            ? Channel.BandwidthHz
            : band is { BandwidthHz: > 0 } && band.ModeAt(hz) == m ? band.BandwidthHz : Modes.DefaultBandwidth(m));

        if (Capture is not { } capture)
        {
            capture = await DaemonConnection.Call(daemon.Control.CreateCaptureAsync(
                new CreateCaptureRequest { DeviceId = device.DeviceId, CenterHz = CentreFor(device, hz) })).ConfigureAwait(false);
            await ConfirmAsync(() => Mirror.Captures.ContainsKey(capture.CaptureId)).ConfigureAwait(false);
        }
        var centre = capture.CenterHz;
        if (!Holds(capture, hz, bw))
        {
            centre = CentreFor(device, hz);
            if (Math.Abs((double)hz - centre) + bw / 2.0 > capture.SampleRate / 2.0)
            {
                throw new LeylineException("FREQ_OUT_OF_RANGE", $"{Frequency.Text(hz)} MHz is outside what {device.Model} tunes");
            }
            if (!moveAnyway && await InterruptsAsync(capture, centre).ConfigureAwait(false) is { Count: > 0 } names)
            {
                return names;
            }
            Write(new ParamWrite { TargetId = capture.CaptureId, CenterHz = centre });
        }
        var offset = (long)hz - (long)centre;
        if (Channel is { } channel && channel.CaptureId == capture.CaptureId)
        {
            await ApplyModeAsync(channel, m, bw).ConfigureAwait(false);
            if (channel.OffsetHz != offset)
            {
                Write(new ParamWrite { TargetId = channel.ChannelId, OffsetHz = offset });
            }
            await ConfirmAsync(() => TunedHz == hz || Notice is not null).ConfigureAwait(false);
        }
        else
        {
            if (centre != capture.CenterHz
                && !await ConfirmAsync(() => Capture?.CenterHz == centre || Notice is not null).ConfigureAwait(false))
            {
                throw new LeylineException("DEVICE_IO", $"The radio did not move to {Frequency.Text(hz)} MHz");
            }
            await ListenAsync(capture.CaptureId, offset, m, bw).ConfigureAwait(false);
        }
        return [];
    }

    /// <summary>A new channel, its measured squelch and its sound.</summary>
    private async Task ListenAsync(string captureId, long offset, DemodMode mode, uint bandwidth)
    {
        var made = await DaemonConnection.Call(daemon.Control.CreateChannelAsync(new CreateChannelRequest
        {
            CaptureId = captureId,
            OffsetHz = offset,
            Mode = mode,
            BandwidthHz = bandwidth,
        })).ConfigureAwait(false);
        channelId = made.ChannelId;
        await ConfirmAsync(() => Channel is not null).ConfigureAwait(false);
        FollowStreams();
        try
        {
            await AttachAsync().ConfigureAwait(false);
        }
        catch (LeylineException e)
        {
            // A machine with nothing to play through still shows the station and records it.
            Report(e);
        }
        // Not from a row of the band before.
        var generation = Mirror.Captures.GetValueOrDefault(captureId)?.TuningGeneration;
        for (var wait = 0; wait < 40 && (latest is null || latest.Generation != generation); wait++)
        {
            await Task.Delay(50, closing.Token).ConfigureAwait(false);
        }
        MeasureSquelch();
    }

    private async Task AttachAsync()
    {
        if (channelId is not { } id)
        {
            return;
        }
        var made = await DaemonConnection.Call(daemon.Control.AttachSinkAsync(new AttachSinkRequest
        {
            ChannelId = id,
            Sink = new Sink { SystemAudio = new SystemAudioSink { Volume = volume } },
        })).ConfigureAwait(false);
        sinkId = made.SinkId;
        await ConfirmAsync(() => Sink is not null).ConfigureAwait(false);
        Changed?.Invoke();
    }

    /// <summary>Where the radio sits to hear <paramref name="hz"/>: there, or as near as it tunes.</summary>
    internal static ulong CentreFor(DeviceDescriptor device, ulong hz) => device.TuningRanges.Count == 0
        ? hz
        : device.TuningRanges.Select(r => Math.Clamp(hz, r.MinHz, r.MaxHz)).MinBy(c => Math.Max(c, hz) - Math.Min(c, hz));

    /// <summary>Whether the capture's span holds a channel of this width there.</summary>
    internal static bool Holds(Capture capture, ulong hz, uint bandwidth) =>
        Math.Abs((double)hz - capture.CenterHz) + bandwidth / 2.0 <= capture.SampleRate / 2.0;

    /// <summary>Who moving the capture would interrupt, from the daemon's own plan. Views do not count.</summary>
    private async Task<IReadOnlyList<string>> InterruptsAsync(Capture capture, ulong centre)
    {
        var plan = await DaemonConnection.Call(daemon.Control.PlanAsync(new PlanRequest
        {
            Retune = new RetunePlan { CaptureId = capture.CaptureId, CenterHz = centre },
        })).ConfigureAwait(false);
        if (plan.Decline is { } no)
        {
            throw new LeylineException(no.Code, no.Reason);
        }
        return [.. (plan.Retune?.Displaced ?? [])
            .Where(c => c.Priority != ClaimPriority.PriorityView && c.Holder?.ClientId != daemon.Identity.Id)
            .Select(c => c.Holder is { Label.Length: > 0 } holder ? holder.Label : c.Holder?.Kind ?? "another client")
            .Distinct()];
    }

    public Task SetModeAsync(DemodMode mode) => CommandAsync(async () =>
    {
        if (Channel is { } channel && channel.Mode != mode)
        {
            await ApplyModeAsync(channel, mode, Modes.DefaultBandwidth(mode)).ConfigureAwait(false);
            // The squelch is a level in the channel's width, and the width changed.
            if (channel.SquelchSource == SquelchSource.SquelchAuto)
            {
                MeasureSquelch();
            }
        }
    });

    /// <summary>Mode and width in the order the daemon takes them: a narrow mode refuses a wide channel,
    /// so the width goes first when narrowing and the mode first when widening.</summary>
    private async Task ApplyModeAsync(Channel channel, DemodMode mode, uint bandwidth)
    {
        var id = channel.ChannelId;
        async Task Mode()
        {
            if (channel.Mode != mode)
            {
                Write(new ParamWrite { TargetId = id, Mode = mode });
                await ConfirmAsync(() => Channel?.Mode == mode || Notice is not null).ConfigureAwait(false);
            }
        }
        async Task Width()
        {
            if (channel.BandwidthHz != bandwidth)
            {
                Write(new ParamWrite { TargetId = id, BandwidthHz = bandwidth });
                await ConfirmAsync(() => Channel?.BandwidthHz == bandwidth || Notice is not null).ConfigureAwait(false);
            }
        }
        if (bandwidth < channel.BandwidthHz)
        {
            await Width().ConfigureAwait(false);
            await Mode().ConfigureAwait(false);
        }
        else
        {
            await Mode().ConfigureAwait(false);
            await Width().ConfigureAwait(false);
        }
    }

    public void SetBandwidth(uint hz)
    {
        if (Channel is { } channel)
        {
            Write(new ParamWrite { TargetId = channel.ChannelId, BandwidthHz = hz });
        }
    }

    /// <summary>What to return to if the daemon goes away, with every change made since the tune.</summary>
    private void Remember()
    {
        if (TunedHz is { } hz && Channel is { } ch)
        {
            wanted = new Listening(hz, ch.Mode, ch.BandwidthHz);
        }
    }

    /// <summary>The squelch, in dBFS of channel power; NaN opens it for good.</summary>
    public void SetSquelch(double dbfs)
    {
        if (Channel is { } channel)
        {
            Write(new ParamWrite { TargetId = channel.ChannelId, SquelchDb = dbfs });
        }
    }

    /// <summary>Sets the squelch from the noise floor as it is now.</summary>
    public void MeasureSquelch()
    {
        if (Channel is { } channel && latest?.AutoSquelch(channel.BandwidthHz) is { } level && double.IsFinite(level))
        {
            Write(new ParamWrite { TargetId = channel.ChannelId, SquelchAutoDb = level });
        }
    }

    public void SetVolume(double level)
    {
        volume = Math.Clamp(level, 0, 1);
        if (Sink is { } sink)
        {
            Write(new ParamWrite { TargetId = sink.SinkId, SinkVolume = volume });
        }
    }

    /// <summary>One gain stage of the radio: a level in dB, or null for the tuner's own choice.</summary>
    public void SetGain(string element, double? db)
    {
        if (Capture is { } capture)
        {
            var gain = db is { } level ? new GainWrite { Element = element, Db = level } : new GainWrite { Element = element, Auto = true };
            Write(new ParamWrite { TargetId = capture.CaptureId, Gain = gain });
        }
    }

    /// <summary>Muting takes the sink away, so the radio counts as free for a job that wants it.</summary>
    public Task SetMutedAsync(bool muted) => CommandAsync(async () =>
    {
        if (muted && Sink is { } sink)
        {
            await DaemonConnection.Call(daemon.Control.DetachSinkAsync(
                new DetachSinkRequest { SinkId = sink.SinkId })).ConfigureAwait(false);
            await ConfirmAsync(() => Sink is null).ConfigureAwait(false);
        }
        else if (!muted && Sink is null)
        {
            await AttachAsync().ConfigureAwait(false);
        }
    });

    public Task StopListeningAsync() => CommandAsync(LeaveAsync);

    private async Task LeaveAsync()
    {
        if (Channel is { } channel)
        {
            await DaemonConnection.Call(daemon.Control.DestroyChannelAsync(
                new DestroyChannelRequest { ChannelId = channel.ChannelId })).ConfigureAwait(false);
            await ConfirmAsync(() => Channel is null).ConfigureAwait(false);
        }
        channelId = sinkId = null;
        wanted = null;
    }

    // Recordings.

    /// <summary>Records what the channel hears until <see cref="StopRecordingAsync"/>; the daemon keeps
    /// silence out when the squelch is on.</summary>
    public Task StartRecordingAsync() => CommandAsync(async () =>
    {
        if (Channel is { } channel && Recording is null)
        {
            await DaemonConnection.Call(daemon.Jobs.StartJobAsync(new StartJobRequest
            {
                Record = new RecordConfig { ChannelId = channel.ChannelId, SquelchDbfs = double.NaN },
            })).ConfigureAwait(false);
        }
    });

    public Task StopRecordingAsync() => CommandAsync(async () =>
    {
        if (Recording is { } job)
        {
            await DaemonConnection.Call(daemon.Jobs.CancelJobAsync(new JobRef { JobId = job.JobId })).ConfigureAwait(false);
        }
    });

    /// <summary>The daemon's recordings, newest first; empty when it could not be asked.</summary>
    public async Task<IReadOnlyList<RecordingRow>> RecordingsAsync()
    {
        try
        {
            var answer = await DaemonConnection.Call(daemon.Resources.ListResourcesAsync(
                new ListResourcesRequest { Kind = ResourceKind.Recording })).ConfigureAwait(false);
            return [.. answer.Resources.Select(RecordingRow.From).OrderByDescending(r => r.Started)];
        }
        catch (LeylineException e)
        {
            Report(e);
            return [];
        }
    }

    public Task PlayAsync(string uri) => CommandAsync(async () =>
    {
        await StopPlaybackCoreAsync().ConfigureAwait(false);
        await DaemonConnection.Call(daemon.Control.StartPlaybackAsync(
            new StartPlaybackRequest { ResourceUri = uri, Volume = volume })).ConfigureAwait(false);
    });

    public Task StopPlaybackAsync() => CommandAsync(StopPlaybackCoreAsync);

    private async Task StopPlaybackCoreAsync()
    {
        if (Playback is { } playing)
        {
            await DaemonConnection.Call(daemon.Control.StopPlaybackAsync(
                new StopPlaybackRequest { PlaybackId = playing.PlaybackId })).ConfigureAwait(false);
        }
    }

    public Task DeleteRecordingAsync(string uri) => CommandAsync(async () =>
        await DaemonConnection.Call(daemon.Resources.DeleteResourceAsync(new ResourceRef { Uri = uri })).ConfigureAwait(false));

    /// <summary>The recording's folder on this machine, or null.</summary>
    public Task<string?> FolderAsync(string uri) => CommandAsync<string?>(async () =>
        (await DaemonConnection.Call(daemon.Resources.ResolveLocalPathAsync(new ResourceRef { Uri = uri }))
            .ConfigureAwait(false)).Path);

    /// <summary>Attaches a radio on another machine that <c>rtl_tcp</c> serves.</summary>
    public Task AttachRtlTcpAsync(string host, uint port) => CommandAsync(async () =>
        await DaemonConnection.Call(daemon.Control.AttachDeviceAsync(new AttachDeviceRequest
        {
            Source = new DeviceSource { RtlTcp = new RtlTcpSource { Host = host, Port = port } },
        })).ConfigureAwait(false));

    /// <summary>Attaches an IQ recording as a radio that plays it round and round.</summary>
    public Task AttachFileAsync(string path) => CommandAsync(async () =>
        await DaemonConnection.Call(daemon.Control.AttachDeviceAsync(new AttachDeviceRequest
        {
            Source = new DeviceSource { File = new FileSource { Path = path, Loop = true } },
        })).ConfigureAwait(false));

    public async ValueTask DisposeAsync()
    {
        await closing.CancelAsync().ConfigureAwait(false);
        await running.ConfigureAwait(false);
        daemon.Dispose();
        commands.Dispose();
        closing.Dispose();
    }
}
