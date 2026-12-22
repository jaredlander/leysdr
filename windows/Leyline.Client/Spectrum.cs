// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using Leyline.V1;

namespace Leyline.Client;

/// <summary>One row of the capture's spectrum, in dBFS per bin from the lowest frequency up.</summary>
public sealed record SpectrumRow(float[] Levels, ulong CenterHz, ulong SpanHz, ulong Generation)
{
    /// <summary>Decodes a frame against the descriptor the daemon answered, which may not be what was
    /// asked for. A frame carries its own tuning, because a retune does not end the stream.</summary>
    public static SpectrumRow From(Frame frame, StreamDescriptor descriptor)
    {
        var own = frame.CenterHz != 0 && frame.SpanHz != 0;
        return new(
            Decode(frame.Payload.Span, descriptor.Fft.BinFormat),
            own ? frame.CenterHz : descriptor.CenterHz,
            own ? frame.SpanHz : descriptor.SpanHz,
            frame.TuningGeneration);
    }

    public static float[] Decode(ReadOnlySpan<byte> payload, FftBinFormat format)
    {
        if (format == FftBinFormat.DbU8)
        {
            var bytes = new float[payload.Length];
            for (var i = 0; i < bytes.Length; i++)
            {
                bytes[i] = payload[i] / 2f - 120f;
            }
            return bytes;
        }
        var levels = new float[payload.Length / 4];
        for (var i = 0; i < levels.Length; i++)
        {
            levels[i] = BinaryPrimitives.ReadSingleLittleEndian(payload[(4 * i)..]);
        }
        return levels;
    }

    public double LowHz => CenterHz - SpanHz / 2.0;

    /// <summary>The median bin: the noise floor, for a scale and a squelch. Not a detector.</summary>
    public float Median()
    {
        if (Levels.Length == 0)
        {
            return float.NaN;
        }
        var sorted = (float[])Levels.Clone();
        Array.Sort(sorted);
        return sorted[sorted.Length / 2];
    }

    /// <summary>The squelch <c>ley tune</c> would set from this row: 10 dB over the floor in the
    /// channel's width, in whole dB. NaN from an empty row.</summary>
    public double AutoSquelch(uint bandwidthHz)
    {
        var bin = SpanHz / (double)Levels.Length;
        return Math.Round(Median() + 10 * Math.Log10(bandwidthHz / bin) + 10, MidpointRounding.AwayFromZero);
    }

    /// <summary>The levels at <paramref name="width"/> columns, the loudest bin in each, so a narrow
    /// carrier does not vanish between two pixels.</summary>
    public void Fit(Span<float> columns)
    {
        for (var x = 0; x < columns.Length; x++)
        {
            var from = (int)((long)x * Levels.Length / columns.Length);
            var to = Math.Max(from + 1, (int)((long)(x + 1) * Levels.Length / columns.Length));
            var loudest = float.NegativeInfinity;
            for (var i = from; i < to && i < Levels.Length; i++)
            {
                loudest = Math.Max(loudest, Levels[i]);
            }
            columns[x] = loudest;
        }
    }
}

/// <summary>The level ramp the Mac app's waterfall uses (docs/dev/app.md, "Palette and type").</summary>
public static class LevelRamp
{
    private static readonly uint[] Stops = [0x10262B, 0x14555A, 0x2FB6A3, 0xC9C06A, 0xE8814A, 0xF6E6DA];
    private static readonly uint[] Table = [.. Enumerable.Range(0, 256).Select(i => Mix(i / 255f))];

    /// <summary>The colour at <paramref name="fraction"/> of the ramp, as 0xAARRGGBB.</summary>
    public static uint At(float fraction) =>
        Table[float.IsNaN(fraction) ? 0 : (int)(Math.Clamp(fraction, 0f, 1f) * 255)];

    private static uint Mix(float fraction)
    {
        var x = fraction * (Stops.Length - 1);
        var i = Math.Min((int)x, Stops.Length - 2);
        var t = x - i;
        uint Channel(int shift)
        {
            float a = (Stops[i] >> shift) & 255, b = (Stops[i + 1] >> shift) & 255;
            return (uint)MathF.Round(a + (b - a) * t) << shift;
        }
        return 0xFF000000 | Channel(16) | Channel(8) | Channel(0);
    }
}

/// <summary>The waterfall's pixels, newest row at the top, as BGRA. A row of another tuning is drawn
/// where its frequencies are now, and what the radio did not cover then is the ground colour.</summary>
public sealed class Waterfall(int width, int height)
{
    private const uint Ground = 0xFF0B0D0F;
    private readonly SpectrumRow?[] rows = new SpectrumRow?[height];
    private readonly float[] floors = new float[height];
    private int newest;

    public int Width { get; } = width;
    public int Height { get; } = height;

    /// <summary>How much above the floor the ramp's hot end is, in dB.</summary>
    public float RangeDb { get; set; } = 50;

    public void Add(SpectrumRow row)
    {
        newest = (newest + Height - 1) % Height;
        rows[newest] = row;
        floors[newest] = row.Median();
    }

    public void Draw(Span<uint> pixels, double lowHz, double spanHz)
    {
        for (var y = 0; y < Height; y++)
        {
            var at = (newest + y) % Height;
            var line = pixels.Slice(y * Width, Width);
            if (rows[at] is not { Levels.Length: > 0 } row)
            {
                line.Fill(Ground);
                continue;
            }
            // A few dB under the floor is the cold end, so noise has some texture.
            var cold = floors[at] - 5;
            var bin = row.SpanHz / (double)row.Levels.Length;
            var step = spanHz / Width / bin;
            var from = (lowHz - row.LowHz) / bin;
            for (var x = 0; x < Width; x++, from += step)
            {
                var first = (int)Math.Floor(from);
                var last = Math.Max(first, (int)Math.Ceiling(from + step) - 1);
                if (last < 0 || first >= row.Levels.Length)
                {
                    line[x] = Ground;
                    continue;
                }
                var loudest = float.NegativeInfinity;
                for (var i = Math.Max(0, first); i <= last && i < row.Levels.Length; i++)
                {
                    loudest = Math.Max(loudest, row.Levels[i]);
                }
                line[x] = LevelRamp.At((loudest - cold) / RangeDb);
            }
        }
    }
}
