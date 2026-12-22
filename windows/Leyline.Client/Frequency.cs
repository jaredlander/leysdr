// SPDX-License-Identifier: Apache-2.0

using System.Globalization;

namespace Leyline.Client;

/// <summary>Frequencies as a person types and reads them: megahertz to the hertz, never rounded.</summary>
public static class Frequency
{
    /// <summary><c>146.52 MHz</c> as <c>146.520</c>: at least three decimals, and every one that counts.</summary>
    public static string Text(ulong hz)
    {
        var fraction = (hz % 1_000_000).ToString("D6", CultureInfo.InvariantCulture).TrimEnd('0').PadRight(3, '0');
        return $"{hz / 1_000_000}.{fraction}";
    }

    /// <summary>Reads megahertz, or a number with its own <c>hz</c>, <c>k</c>, <c>m</c> or <c>g</c>. Null when
    /// it is not a frequency down to the hertz.</summary>
    public static ulong? Parse(string text)
    {
        var s = text.Trim().ToLowerInvariant().Replace(" ", "", StringComparison.Ordinal);
        var bare = s.EndsWith("hz", StringComparison.Ordinal) ? s[..^2] : s;
        var scale = bare is [.., var last] ? last switch { 'k' => 1e3m, 'm' => 1e6m, 'g' => 1e9m, _ => 0m } : 0m;
        if (scale != 0)
        {
            bare = bare[..^1];
        }
        else
        {
            scale = bare.Length < s.Length ? 1 : 1e6m;
        }
        if (!decimal.TryParse(bare, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
            || number <= 0 || number > 1e12m)
        {
            return null;
        }
        var hz = number * scale;
        return hz == decimal.Truncate(hz) && hz <= 1e12m ? (ulong)hz : null;
    }

    public static string Width(uint hz) => hz >= 1000
        ? (hz / 1000.0).ToString("0.###", CultureInfo.InvariantCulture) + " kHz"
        : hz + " Hz";
}
