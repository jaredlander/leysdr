// SPDX-License-Identifier: Apache-2.0

namespace Leyline.Client;

/// <summary>The stretch of spectrum on screen: all of what the radio hears, or part of it.</summary>
public readonly record struct Viewport(double LowHz, double SpanHz)
{
    private const double SmallestSpan = 10_000;

    public static Viewport Whole(SpectrumRow row) => new(row.LowHz, row.SpanHz);

    public double HzAt(double fraction) => LowHz + fraction * SpanHz;

    public double FractionOf(double hz) => (hz - LowHz) / SpanHz;

    /// <summary>Scales the span about the frequency at <paramref name="fraction"/>, which stays put,
    /// and never shows more than the radio hears.</summary>
    public Viewport Zoom(double factor, double fraction, SpectrumRow row)
    {
        var span = Math.Clamp(SpanHz * factor, Math.Min(SmallestSpan, row.SpanHz), row.SpanHz);
        return new Viewport(HzAt(fraction) - fraction * span, span).Within(row);
    }

    /// <summary>The same span moved inside the row, or the whole row when it is on another band.</summary>
    public Viewport Within(SpectrumRow row)
    {
        var high = row.LowHz + row.SpanHz;
        if (SpanHz <= 0 || SpanHz > row.SpanHz || LowHz >= high || LowHz + SpanHz <= row.LowHz)
        {
            return Whole(row);
        }
        return this with { LowHz = Math.Clamp(LowHz, row.LowHz, high - SpanHz) };
    }

    /// <summary>Round frequencies to label, at most <paramref name="most"/> of them.</summary>
    public IReadOnlyList<ulong> Ticks(int most)
    {
        if (SpanHz <= 0 || most < 1)
        {
            return [];
        }
        var step = 1_000.0;
        for (var i = 0; SpanHz / step > most; i++)
        {
            step *= i % 3 == 1 ? 2.5 : 2; // 1, 2, 5, 10
        }
        var ticks = new List<ulong>();
        for (var hz = Math.Ceiling(LowHz / step) * step; hz <= LowHz + SpanHz; hz += step)
        {
            if (hz > 0)
            {
                ticks.Add((ulong)hz);
            }
        }
        return ticks;
    }

    /// <summary>The frequency a click means: the nearest on the band's step, or on 1 kHz outside one.</summary>
    public static ulong Snap(double hz)
    {
        var near = (ulong)Math.Max(1, Math.Round(hz));
        var band = Bands.At(near);
        var step = Math.Max(1, band?.StepHz ?? 1_000);
        // Channels count from the band's edge: FM broadcast's are at odd tenths, not at multiples of 200 kHz.
        var origin = band?.Channels is [var first, ..] ? first.Hz : band?.MinHz ?? 0;
        return (ulong)((long)origin + (long)Math.Round((hz - origin) / step) * step);
    }
}
