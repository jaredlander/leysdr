// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Serialization;
using Leyline.V1;

namespace Leyline.Client;

/// <summary>One channel of a band's plan.</summary>
public sealed record PlanChannel(string Name, ulong Hz, string Mode = "", uint BandwidthHz = 0, string Note = "");

/// <summary>A band from the table <c>ley bands --json</c> prints, which the Mac app carries too.</summary>
public sealed record Band(
    string Name, ulong MinHz, ulong MaxHz, string Mode, uint BandwidthHz, uint StepHz,
    string Note = "", IReadOnlyList<string>? Parts = null, IReadOnlyList<PlanChannel>? Channels = null)
{
    public bool Contains(ulong hz) => hz >= MinHz && hz <= MaxHz;

    /// <summary>What to demodulate here. Amateur HF is lower sideband under 10 MHz and upper above.</summary>
    public DemodMode ModeAt(ulong hz) => Mode == "usb/lsb"
        ? (hz < 10_000_000 ? DemodMode.Lsb : DemodMode.Usb)
        : Modes.Parse(Mode);

    /// <summary>Where a click on the band goes: its first channel, or its middle on the step.</summary>
    [JsonIgnore]
    public ulong StartHz => Channels is [var first, ..]
        ? first.Hz
        : MinHz + (MaxHz - MinHz) / 2 / Math.Max(1, StepHz) * Math.Max(1, StepHz);
}

public static class Bands
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static IReadOnlyList<Band> All { get; } = Load();

    /// <summary>The bands to list: a group stands for its parts.</summary>
    public static IReadOnlyList<Band> Listed { get; } = [.. All
        .Where(b => !All.Any(group => group.Parts?.Contains(b.Name) == true))
        .OrderBy(b => b.MinHz)];

    /// <summary>The narrowest single band around <paramref name="hz"/>.</summary>
    public static Band? At(ulong hz) => All
        .Where(b => b.Contains(hz) && b.Parts is not { Count: > 0 })
        .MinBy(b => b.MaxHz - b.MinHz);

    private static List<Band> Load()
    {
        using var stream = typeof(Bands).Assembly.GetManifestResourceStream("bands.json")!;
        return JsonSerializer.Deserialize<List<Band>>(stream, Json)!;
    }
}

public static class Modes
{
    /// <summary>The modes that make sound, in the order the app lists them.</summary>
    public static readonly IReadOnlyList<DemodMode> Heard =
        [DemodMode.Nfm, DemodMode.Wfm, DemodMode.Am, DemodMode.Usb, DemodMode.Lsb, DemodMode.Cw];

    public static DemodMode Parse(string name) =>
        Enum.TryParse<DemodMode>(name, ignoreCase: true, out var mode) ? mode : DemodMode.Nfm;

    public static string Name(DemodMode mode) => mode == DemodMode.RawIq ? "IQ" : mode.ToString().ToUpperInvariant();

    /// <summary>The engine's default width for a mode, in hertz.</summary>
    public static uint DefaultBandwidth(DemodMode mode) => mode switch
    {
        DemodMode.Am => 10_000,
        DemodMode.Wfm => 200_000,
        DemodMode.Usb or DemodMode.Lsb => 2_800,
        DemodMode.Cw => 500,
        _ => 12_500,
    };
}
