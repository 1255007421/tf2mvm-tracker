using System.Text.RegularExpressions;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

public static class MissionNameFormatter
{
    private static readonly Regex MapRevision = new(@"_(?:a|b|rc|v)\d+[a-z]?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Whitespace = new(@"\s+");
    private static readonly Regex DifficultyToken = new(
        @"(?<![^\s_()/\[\]-])(?:click[0-9]*|mas[0-9]*|master|exp[0-9]*|expert|adv[0-9]*|advanced|int[0-9]*|intermediate|norm[0-9]*|normal)(?![^\s_()/\[\]-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex EmptyEnclosures = new(@"\([\s/-]*\)|\[[\s/-]*\]");
    private static readonly Regex RepeatedSeparators = new(@"([/-])(?:\s*[/-])+");
    private static readonly Regex TitleText = new(@"[^\s_()/\[\]-]");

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

    public static ParsedMission Parse(string? map, string? mission)
    {
        var displayName = Format(map, mission);
        var difficulty = MissionDifficulty.None;
        var cleanTitle = DifficultyToken.Replace(displayName, match =>
        {
            var found = char.ToLowerInvariant(match.Value[0]) switch
            {
                'c' => MissionDifficulty.Click,
                'm' => MissionDifficulty.Master,
                'e' => MissionDifficulty.Expert,
                'a' => MissionDifficulty.Advanced,
                'i' => MissionDifficulty.Intermediate,
                _ => MissionDifficulty.Normal
            };
            if (found > difficulty)
                difficulty = found;
            return "";
        });
        if (difficulty != MissionDifficulty.None)
        {
            if (TitleText.IsMatch(cleanTitle))
            {
                cleanTitle = EmptyEnclosures.Replace(cleanTitle, "");
                cleanTitle = RepeatedSeparators.Replace(cleanTitle, "$1");
                cleanTitle = Whitespace.Replace(cleanTitle, " ").Trim(' ', '-', '/');
            }
            else
                cleanTitle = displayName;
        }
        return new(displayName, cleanTitle, difficulty, GetDifficultyLabel(difficulty));
    }

    public static string GetDifficultyLabel(MissionDifficulty difficulty) => difficulty switch
    {
        MissionDifficulty.Normal => "NORM",
        MissionDifficulty.Intermediate => "INT",
        MissionDifficulty.Advanced => "ADV",
        MissionDifficulty.Expert => "EXP",
        MissionDifficulty.Master => "MAS",
        MissionDifficulty.Click => "CLICK",
        _ => ""
    };
}
