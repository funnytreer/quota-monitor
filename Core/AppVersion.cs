using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;

namespace QuotaMonitor;

internal readonly record struct AppVersion(int Major, int Minor, int Patch, string? PreRelease = null) : IComparable<AppVersion>
{
    private static readonly Regex Format = new(
        @"^[vV]?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:\.(0|[1-9][0-9]*)(?:\.(0|[1-9][0-9]*))?)?(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static bool TryParse(string? raw, out AppVersion version)
    {
        version = default;
        if (raw is null || raw.Length > 256) return false;
        var m = Format.Match(raw.Trim());
        if (!m.Success) return false;
        var numbers = new int[4];
        for (int i = 0; i < numbers.Length; i++)
            if (m.Groups[i + 1].Success && !int.TryParse(m.Groups[i + 1].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out numbers[i])) return false;
        var pre = m.Groups[5].Value;
        if (pre.Split('.').Any(id => id.Length > 1 && id[0] == '0' && id.All(char.IsAsciiDigit))) return false;
        version = new(numbers[0], numbers[1], numbers[2], pre.Length == 0 ? null : pre);
        return true;
    }

    public int CompareTo(AppVersion other)
    {
        int core = (Major, Minor, Patch).CompareTo((other.Major, other.Minor, other.Patch));
        if (core != 0 || PreRelease == other.PreRelease) return core;
        if (PreRelease == null || other.PreRelease == null) return PreRelease == null ? 1 : -1;
        var left = PreRelease.Split('.');
        var right = other.PreRelease.Split('.');
        for (int i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            bool a = left[i].All(char.IsAsciiDigit), b = right[i].All(char.IsAsciiDigit);
            if (a != b) return a ? -1 : 1;
            if (a && left[i].Length != right[i].Length) return left[i].Length.CompareTo(right[i].Length);
            int diff = string.CompareOrdinal(left[i], right[i]);
            if (diff != 0) return diff;
        }
        return left.Length.CompareTo(right.Length);
    }

    public static AppVersion Current()
    {
        var assembly = typeof(App).Assembly;
        return TryParse(assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion, out var version)
            || TryParse(assembly.GetName().Version?.ToString(), out version) ? version : new(1, 0, 0);
    }

    public override string ToString() => FormattableString.Invariant($"{Major}.{Minor}.{Patch}") +
        (PreRelease == null ? "" : "-" + PreRelease);
}
