// SPDX-License-Identifier: Apache-2.0

using Leyline.V1;
using Xunit;

namespace Leyline.Client.Tests;

public class PureTests
{
    [Theory]
    [InlineData("146.52", 146_520_000UL)]
    [InlineData(" 146.940186 ", 146_940_186UL)]
    [InlineData("162.55 MHz", 162_550_000UL)]
    [InlineData("7200k", 7_200_000UL)]
    [InlineData("1.09GHz", 1_090_000_000UL)]
    [InlineData("146520000 Hz", 146_520_000UL)]
    [InlineData("146.9401861", null)] // under a hertz
    [InlineData("-7", null)]
    [InlineData("seven", null)]
    [InlineData("", null)]
    [InlineData("k", null)]
    public void A_typed_frequency_is_read_to_the_hertz(string text, ulong? hz) =>
        Assert.Equal(hz, Frequency.Parse(text));

    [Theory]
    [InlineData(146_520_000UL, "146.520")]
    [InlineData(146_940_186UL, "146.940186")]
    [InlineData(462_612_500UL, "462.6125")]
    public void A_frequency_is_shown_whole(ulong hz, string text)
    {
        Assert.Equal(text, Frequency.Text(hz));
        Assert.Equal(hz, Frequency.Parse(text));
    }

    [Fact]
    public void The_band_table_gives_each_frequency_its_mode()
    {
        Assert.Equal(DemodMode.Lsb, Bands.At(7_200_000)!.ModeAt(7_200_000));
        Assert.Equal(DemodMode.Usb, Bands.At(14_250_000)!.ModeAt(14_250_000));
        Assert.Equal(DemodMode.Wfm, Bands.At(98_100_000)!.ModeAt(98_100_000));
        Assert.Null(Bands.At(1));
        Assert.All(Bands.Listed, b => Assert.True(b.Contains(b.StartHz), b.Name));
    }

    [Fact]
    public void The_socket_is_where_ley_looks()
    {
        static Func<string, string?> Env(params (string, string)[] set) =>
            name => set.FirstOrDefault(v => v.Item1 == name).Item2;
        Assert.Equal(@"C:\Users\a\AppData\Local\Leyline\leyline.sock",
            SocketPath.Default(Env(("LOCALAPPDATA", @"C:\Users\a\AppData\Local")), windows: true));
        Assert.Equal("elsewhere", SocketPath.Default(Env(("LEYLINE_SOCKET", "elsewhere")), windows: true));
        Assert.Equal("/run/user/1/leyline.sock", SocketPath.Default(Env(("XDG_RUNTIME_DIR", "/run/user/1")), windows: false));
    }

    [Fact]
    public void Ids_are_ulids_that_sort_by_time()
    {
        var early = ClientIdentity.NewUlid(DateTimeOffset.FromUnixTimeMilliseconds(1469918176385));
        Assert.Equal(26, early.Length);
        Assert.StartsWith("01ARYZ6S41", early, StringComparison.Ordinal); // the ULID spec's own example
        Assert.True(string.CompareOrdinal(early, ClientIdentity.NewUlid(DateTimeOffset.UtcNow)) < 0);
    }

    [Fact]
    public void Only_the_last_write_of_a_parameter_is_sent()
    {
        var writes = new PendingWrites();
        writes.Set(new ParamWrite { TargetId = "chan_1", OffsetHz = 1 });
        writes.Set(new ParamWrite { TargetId = "cap_1", Gain = new GainWrite { Element = "LNA", Db = 8 } });
        writes.Set(new ParamWrite { TargetId = "cap_1", Gain = new GainWrite { Element = "VGA", Db = 20 } });
        writes.Set(new ParamWrite { TargetId = "chan_1", SquelchDb = -50 });
        writes.Set(new ParamWrite { TargetId = "chan_1", OffsetHz = 2 });
        writes.Set(new ParamWrite { TargetId = "chan_1", SquelchAutoDb = -60 });
        var sent = writes.Drain();
        Assert.Equal([5UL, 2UL, 3UL, 6UL], sent.Select(w => w.Tag));
        Assert.Equal(2, sent[0].OffsetHz);
        Assert.Equal(-60, sent[3].SquelchAutoDb);
        Assert.Empty(writes.Drain());
    }

    [Fact]
    public void Events_replace_whole_objects_and_a_tombstone_removes_one()
    {
        var mirror = Mirror.From(new GetStateResponse
        {
            EventSeq = 4,
            Channels = { new Channel { ChannelId = "chan_1", State = ChannelState.ChannelActive, OffsetHz = 5 } },
        });
        var old = new Event { Seq = 4, Channel = new Channel { ChannelId = "chan_1" } };
        Assert.Same(mirror, mirror.Fold(old));

        var moved = mirror.Fold(new Event
        {
            Seq = 5,
            Channel = new Channel { ChannelId = "chan_1", State = ChannelState.OutOfCapture, OffsetHz = 9 },
        });
        Assert.Equal(9, moved.Channels["chan_1"].OffsetHz);
        Assert.Equal(5, mirror.Channels["chan_1"].OffsetHz);

        var gone = new Event { Seq = 6, Channel = new Channel { ChannelId = "chan_1" } };
        Assert.Empty(moved.Fold(gone).Channels);
        Assert.True(moved.Follows(gone));
        Assert.False(mirror.Follows(gone)); // 5 was missed
    }

    [Fact]
    public void Spectrum_bytes_are_half_decibels_from_minus_120()
    {
        Assert.Equal([-120f, -119.5f, 7.5f], SpectrumRow.Decode([0, 1, 255], FftBinFormat.DbU8));
        Assert.Equal([1f], SpectrumRow.Decode(BitConverter.GetBytes(1f), FftBinFormat.DbF32));
    }

    [Fact]
    public void Auto_squelch_is_ten_over_the_floor_in_the_channels_width()
    {
        // 1000 bins of 1 kHz at -90: a 10 kHz channel holds ten of them, -80 dBFS.
        var row = new SpectrumRow([.. Enumerable.Repeat(-90f, 1000)], 100_000_000, 1_000_000, 1);
        Assert.Equal(-70, row.AutoSquelch(10_000));
    }

    [Fact]
    public void The_picture_shows_a_narrow_carrier_and_marks_the_channel()
    {
        var levels = Enumerable.Repeat(-90f, 4096).ToArray();
        levels[1000] = -20;
        var row = new SpectrumRow(levels, 2048, 4096, 1);
        var picture = new SpectrumPicture(300, 90);
        picture.Draw(row, Viewport.Whole(row), tunedHz: 3000, bandwidthHz: 100);
        int Top(int x) => Enumerable.Range(0, picture.TraceHeight).First(y => picture.Pixels[y * 300 + x] == 0xFF2FB6A3);
        Assert.True(Top(1000 * 300 / 4096) < Top(10) - 10); // 14 bins to a column, and it is still there
        Assert.Equal(0xFFE8814Au, picture.Pixels[89 * 300 + 3000 * 300 / 4096]);
    }

    [Fact]
    public void Zooming_keeps_the_frequency_under_the_pointer_and_stays_in_the_row()
    {
        var row = new SpectrumRow(new float[16], 100_000_000, 2_000_000, 1);
        var whole = Viewport.Whole(row);
        var near = whole.Zoom(0.5, 0.25, row);
        Assert.Equal(whole.HzAt(0.25), near.HzAt(0.25), 1.0);
        Assert.Equal(1_000_000, near.SpanHz);
        Assert.Equal(whole, near.Zoom(100, 0.9, row));
        Assert.Equal(10_000, whole.Zoom(1e-9, 0.5, row).SpanHz);
        var elsewhere = new SpectrumRow(new float[16], 400_000_000, 2_000_000, 2);
        Assert.Equal(Viewport.Whole(elsewhere), near.Within(elsewhere));
    }

    [Fact]
    public void Ticks_are_round_and_few()
    {
        var view = new Viewport(145_300_000, 2_400_000);
        Assert.Equal([145_500_000UL, 146_000_000UL, 146_500_000UL, 147_000_000UL, 147_500_000UL], view.Ticks(6));
        Assert.Empty(default(Viewport).Ticks(6));
    }

    [Theory]
    [InlineData(98_140_000.0, 98_100_000UL)] // FM broadcast sits on odd tenths
    [InlineData(300_000_499.0, 300_000_000UL)] // no band: 1 kHz
    public void A_click_lands_on_the_bands_step(double hz, ulong snapped) => Assert.Equal(snapped, Viewport.Snap(hz));

    [Fact]
    public void The_waterfall_keeps_old_rows_on_their_own_frequencies()
    {
        var waterfall = new Waterfall(100, 3);
        SpectrumRow Row(ulong centre)
        {
            var levels = Enumerable.Repeat(-90f, 100).ToArray();
            levels[50] = -20; // at the centre
            return new SpectrumRow(levels, centre, 100, 1);
        }
        waterfall.Add(Row(1000));
        waterfall.Add(Row(1020));
        var pixels = new uint[300];
        waterfall.Draw(pixels, 970, 100); // the newest row's span
        Assert.Equal(LevelRamp.At(1), pixels[50]); // newest on top, its carrier in the middle
        Assert.Equal(LevelRamp.At(1), pixels[100 + 30]); // the older one 20 Hz below
        Assert.Equal(0xFF0B0D0Fu, pixels[100 + 99]); // which the radio did not hear then
        Assert.Equal(0xFF0B0D0Fu, pixels[200]); // no third row yet
    }

    [Fact]
    public void A_capture_holds_a_channel_only_with_its_width()
    {
        var capture = new Capture { CenterHz = 100_000_000, SampleRate = 2_400_000 };
        Assert.True(RadioSession.Holds(capture, 101_100_000, 200_000));
        Assert.False(RadioSession.Holds(capture, 101_150_000, 200_000));
    }

    [Fact]
    public void A_recording_reads_from_its_metadata()
    {
        var row = RecordingRow.From(new Resource
        {
            Uri = "ley://recordings/job_1",
            SizeBytes = 3 << 20,
            Metadata = { ["frequency_hz"] = "146520000", ["mode"] = "nfm", ["duration_ms"] = "65000", ["parts"] = "2", ["kind"] = "audio" },
        });
        Assert.Equal("146.520 MHz NFM", row.Title);
        Assert.EndsWith("1:05 · 2 parts · 3 MB", row.Detail, StringComparison.Ordinal);
        Assert.True(row.IsAudio);
    }
}
