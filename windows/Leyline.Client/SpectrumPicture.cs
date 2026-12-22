// SPDX-License-Identifier: Apache-2.0

namespace Leyline.Client;

/// <summary>The spectrum over the waterfall as BGRA pixels, drawn off the window's thread so a wide
/// window does not make its controls lag.</summary>
public sealed class SpectrumPicture
{
    private const uint Ground = 0xFF0B0D0F;
    private const uint Trace = 0xFF2FB6A3;
    private const uint UnderTrace = 0xFF10262B;
    private const uint Tuned = 0xFFE8814A;

    private readonly Waterfall waterfall;
    private readonly float[] smoothed;
    private Viewport drawnAt;

    public SpectrumPicture(int width, int height)
    {
        Width = Math.Max(1, width);
        Height = Math.Max(4, height);
        TraceHeight = Height / 3;
        waterfall = new Waterfall(Width, Height - TraceHeight);
        smoothed = new float[Width];
        Pixels = new uint[Width * Height];
        Array.Fill(Pixels, Ground);
    }

    public int Width { get; }
    public int Height { get; }
    public int TraceHeight { get; }
    public uint[] Pixels { get; }

    /// <summary>The level range the trace spans, from a little under the noise floor up.</summary>
    public float RangeDb
    {
        get => waterfall.RangeDb;
        set => waterfall.RangeDb = value;
    }

    /// <summary>Adds a row and draws the picture, with the tuned channel marked when there is one.</summary>
    public void Draw(SpectrumRow row, Viewport view, double? tunedHz, double bandwidthHz)
    {
        if (row.Levels.Length == 0)
        {
            return;
        }
        waterfall.Add(row);
        waterfall.Draw(Pixels.AsSpan(TraceHeight * Width), view.LowHz, view.SpanHz);
        DrawTrace(row, view);
        if (tunedHz is { } hz)
        {
            Mark(view, hz, bandwidthHz);
        }
    }

    private void DrawTrace(SpectrumRow row, Viewport view)
    {
        var low = row.Median() - 10;
        var bin = row.SpanHz / (double)row.Levels.Length;
        var fresh = drawnAt != view;
        drawnAt = view;
        Pixels.AsSpan(0, TraceHeight * Width).Fill(Ground);
        for (var x = 0; x < Width; x++)
        {
            var from = Math.Max(0, (int)((view.HzAt(x / (double)Width) - row.LowHz) / bin));
            var to = Math.Max(from + 1, (int)((view.HzAt((x + 1) / (double)Width) - row.LowHz) / bin));
            var level = float.NegativeInfinity;
            for (var i = from; i < to && i < row.Levels.Length; i++)
            {
                level = Math.Max(level, row.Levels[i]);
            }
            // A little of the last row, so the trace is steady enough to read.
            smoothed[x] = fresh || !float.IsFinite(smoothed[x]) ? level : 0.6f * smoothed[x] + 0.4f * level;
            var fraction = Math.Clamp((smoothed[x] - low) / (RangeDb + 10), 0f, 1f);
            var top = float.IsNaN(fraction) ? TraceHeight - 1 : (int)((1 - fraction) * (TraceHeight - 1));
            Pixels[top * Width + x] = Trace;
            for (var y = top + 1; y < TraceHeight; y++)
            {
                Pixels[y * Width + x] = UnderTrace;
            }
        }
    }

    /// <summary>A line at the channel's centre and a lighter ground over its width.</summary>
    private void Mark(Viewport view, double hz, double bandwidthHz)
    {
        var centre = (int)(view.FractionOf(hz) * Width);
        var from = (int)Math.Clamp(view.FractionOf(hz - bandwidthHz / 2) * Width, 0, Width);
        var to = (int)Math.Clamp(view.FractionOf(hz + bandwidthHz / 2) * Width, 0, Width);
        for (var y = 0; y < Height; y++)
        {
            var line = Pixels.AsSpan(y * Width, Width);
            if (y < TraceHeight)
            {
                foreach (ref var pixel in line[from..Math.Max(from, to)])
                {
                    pixel = Lighter(pixel);
                }
            }
            if (centre >= 0 && centre < Width)
            {
                line[centre] = Tuned;
            }
        }
    }

    private static uint Lighter(uint pixel) => 0xFF000000 | ((pixel & 0x00FEFEFE) >> 1) + (0x00E8814A >> 3 & 0x001F1F1F);
}
