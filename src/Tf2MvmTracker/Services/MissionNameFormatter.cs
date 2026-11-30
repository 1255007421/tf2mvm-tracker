using System.Text.RegularExpressions;

namespace Tf2MvmTracker.Services;

public static class MissionNameFormatter
{
    private static readonly Regex MapRevision = new(@"_(?:a|b|rc|v)\d+[a-z]?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Whitespace = new(@"\s+");

    public static string Format(string? map, string? mission)
    {
        var name = mission?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(map))
        {
            var exact = map.Trim();
            var baseMap = MapRevision.Replace(exact, "");
            if (name.StartsWith(exact + "_", StringComparison.OrdinalIgnoreCase))
                name = name[(exact.Length + 1)..];
            else if (name.StartsWith(baseMap + "_", StringComparison.OrdinalIgnoreCase))
                name = name[(baseMap.Length + 1)..];
        }

        name = Whitespace.Replace(name.Replace('_', ' '), " ").Trim();
        return name.Length == 0 ? "未公开" : name;
    }
}
