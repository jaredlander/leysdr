// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using Leyline.V1;

namespace Leyline.Client;

/// <summary>A recording as the list shows it, from the metadata every recording carries
/// (docs/design/recording.md, "The wire").</summary>
public sealed record RecordingRow(
    string Uri, DateTimeOffset Started, ulong FrequencyHz, string Mode, TimeSpan Length, int Parts, ulong Bytes, bool IsAudio)
{
    public static RecordingRow From(Resource r)
    {
        long Number(string key) =>
            long.TryParse(r.Metadata.GetValueOrDefault(key), CultureInfo.InvariantCulture, out var n) ? n : 0;
        var started = Number("started_at_ns") is > 0 and var ns ? ns : r.CreatedAtNs;
        return new(
            r.Uri, DateTimeOffset.FromUnixTimeMilliseconds(started / 1_000_000).ToLocalTime(),
            (ulong)Number("frequency_hz"), r.Metadata.GetValueOrDefault("mode", ""),
            TimeSpan.FromMilliseconds(Number("duration_ms")), (int)Number("parts"), r.SizeBytes,
            r.Metadata.GetValueOrDefault("kind") != "iq");
    }

    public string Title => FrequencyHz == 0 ? "IQ" : $"{Frequency.Text(FrequencyHz)} MHz {Mode.ToUpperInvariant()}";

    public string Detail => string.Join(" · ",
        Started.ToString("g", CultureInfo.CurrentCulture),
        Length.ToString(Length.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture),
        Parts == 1 ? "1 part" : $"{Parts} parts",
        Bytes >= 1 << 20 ? $"{Bytes / 1048576.0:0.#} MB" : $"{Bytes / 1024.0:0.#} KB");
}
