// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Leyline.V1;
using Xunit;

namespace Leyline.Client.Tests;

/// <summary>The session against a real <c>leylined</c> playing the generated fixtures. Skipped unless
/// <c>LEYLINED_BIN</c> names one; CI does, on Linux and Windows.</summary>
public sealed class DaemonTests : IAsyncLifetime
{
    private static readonly string? Binary = Environment.GetEnvironmentVariable("LEYLINED_BIN");
    private readonly string dir = Path.Combine(Path.GetTempPath(), "leyapp-" + Guid.NewGuid().ToString("N")[..8]);
    private Process? daemon;
    private RadioSession session = null!;

    private string Socket => Path.Combine(dir, "d.sock");

    private static string Fixture(string name, [CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "fixtures", name));

    public async ValueTask InitializeAsync()
    {
        Assert.SkipWhen(Binary is null, "LEYLINED_BIN names no daemon");
        Directory.CreateDirectory(dir);
        StartDaemon();
        session = new RadioSession(Socket);
        session.Start();
        await Until(() => session.Link == LinkState.Live, "the session is live");
    }

    private void StartDaemon()
    {
        var start = new ProcessStartInfo(Binary!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList =
            {
                "--no-hardware", "--no-audio", "--secrets", "file", "--socket", Socket,
                "--pidfile", Path.Combine(dir, "d.pid"), "--store", Path.Combine(dir, "store"),
                "--recordings", Path.Combine(dir, "recordings"), "--data", Path.Combine(dir, "data"),
                "--log-file", Path.Combine(dir, "log.txt"),
            },
        };
        daemon = Process.Start(start);
    }

    private async Task KillDaemon()
    {
        daemon!.Kill();
        await daemon.WaitForExitAsync();
        daemon.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (daemon is null)
        {
            return;
        }
        await session.DisposeAsync();
        await KillDaemon();
        Directory.Delete(dir, recursive: true);
    }

    private async Task Until(Func<bool> reached, string what)
    {
        for (var tries = 0; !reached(); tries++)
        {
            Assert.True(tries < 500, $"not within 10 s: {what}; notice: {session.Notice}");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private async Task TuneTheFixture()
    {
        await session.AttachFileAsync(Fixture("nfm_tone.cf32"));
        await Until(() => session.Device is not null, "the file is a radio");
        Assert.Empty(await session.TuneAsync(146_620_000)); // the tone, 100 kHz above the centre
        Assert.Null(session.Notice);
    }

    [Fact]
    public async Task Tuning_makes_a_channel_with_sound_a_squelch_and_a_spectrum()
    {
        var rows = 0;
        Meter? meter = null;
        session.RowArrived += _ => Interlocked.Increment(ref rows);
        session.Metered += m => meter = m;
        await TuneTheFixture();

        Assert.Equal(146_620_000UL, session.TunedHz);
        Assert.Equal(DemodMode.Nfm, session.Channel!.Mode);
        Assert.False(session.Muted);
        await Until(() => session.Channel!.SquelchSource == SquelchSource.SquelchAuto, "the squelch was measured");
        await Until(() => rows > 5, "spectrum rows");
        await Until(() => meter is { SquelchOpen: true }, "the tone opens the squelch");
        // The strongest bin is the station's.
        var row = session.LatestRow!;
        var peak = Array.IndexOf(row.Levels, row.Levels.Max());
        Assert.Equal(146_620_000, row.LowHz + (peak + 0.5) * row.SpanHz / row.Levels.Length, 5_000.0);
    }

    [Fact]
    public async Task Controls_come_back_as_the_daemons_state()
    {
        await TuneTheFixture();
        await session.SetModeAsync(DemodMode.Wfm); // wider: mode first
        Assert.Equal((DemodMode.Wfm, 200_000u), (session.Channel!.Mode, session.Channel.BandwidthHz));
        await session.SetModeAsync(DemodMode.Cw); // narrower: width first
        Assert.Equal((DemodMode.Cw, 500u), (session.Channel.Mode, session.Channel.BandwidthHz));
        Assert.Null(session.Notice);

        session.SetSquelch(-42);
        await Until(() => session.Channel.SquelchDb == -42, "the squelch");
        session.SetSquelch(double.NaN);
        await Until(() => double.IsNaN(session.Channel.SquelchDb), "no squelch");
        session.SetVolume(0.25);
        await Until(() => session.Sink!.SystemAudio.Volume == 0.25, "the volume");

        await session.SetMutedAsync(true);
        Assert.True(session.Muted);
        await session.SetMutedAsync(false);
        Assert.Equal(0.25, session.Volume);

        await session.StopListeningAsync();
        Assert.Null(session.Channel);
    }

    [Fact]
    public async Task A_refused_tune_says_why_and_changes_nothing()
    {
        await TuneTheFixture();
        await session.TuneAsync(500_000_000); // a file cannot retune
        Assert.NotNull(session.Notice);
        Assert.Equal(146_620_000UL, session.TunedHz);
        await session.TuneAsync(146_500_000);
        Assert.Null(session.Notice);
        Assert.Equal(146_500_000UL, session.TunedHz);
    }

    [Fact]
    public async Task A_recording_is_made_listed_played_and_deleted()
    {
        await TuneTheFixture();
        await session.StartRecordingAsync();
        await Until(() => session.Recording is not null, "a record job runs");
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        await session.StopRecordingAsync();
        await Until(() => session.Recording is null, "the job ended");

        var made = Assert.Single(await session.RecordingsAsync());
        Assert.Equal(146_620_000UL, made.FrequencyHz);
        Assert.True(made.Length > TimeSpan.FromSeconds(1), made.Detail);
        Assert.True(Directory.Exists(await session.FolderAsync(made.Uri)));

        await session.PlayAsync(made.Uri);
        await Until(() => session.Playback is not null, "it plays");
        await session.StopPlaybackAsync();
        await Until(() => session.Playback is null, "it stopped");
        await session.DeleteRecordingAsync(made.Uri);
        Assert.Null(session.Notice);
        Assert.Empty(await session.RecordingsAsync());
    }

    [Fact]
    public async Task A_daemon_that_goes_is_said_and_one_that_returns_is_found()
    {
        await TuneTheFixture();
        session.SetBandwidth(9_000);
        await Until(() => session.Channel!.BandwidthHz == 9_000, "the width");
        await KillDaemon();
        await Until(() => session.Link == LinkState.Offline && session.Notice is not null, "it says so");
        Assert.Empty(session.Mirror.Channels);
        StartDaemon();
        await Until(() => session.Link == LinkState.Live, "it is live again");
        // The daemon remembers no file it was playing, so there is nothing to tune until it is back.
        await session.AttachFileAsync(Fixture("nfm_tone.cf32"));
        await Until(() => session.TunedHz == 146_620_000 && !session.Muted, "it is tuned again");
        Assert.Equal(9_000u, session.Channel!.BandwidthHz);
    }
}
