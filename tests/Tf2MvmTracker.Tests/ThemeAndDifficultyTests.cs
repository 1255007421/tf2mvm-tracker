using Tf2MvmTracker.Models;
using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Tests;

public sealed class ThemeAndDifficultyTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("tf2-mvm-theme-difficulty-").FullName;

    [Theory]
    [InlineData(ThemeMode.System, true, ThemeMode.Light)]
    [InlineData(ThemeMode.System, false, ThemeMode.Dark)]
    [InlineData(ThemeMode.Dark, true, ThemeMode.Dark)]
    [InlineData(ThemeMode.Light, false, ThemeMode.Light)]
    public void ResolvesTheme(ThemeMode mode, bool systemIsLight, ThemeMode expected) =>
        Assert.Equal(expected, ThemeService.ResolveTheme(mode, systemIsLight));

    [Fact]
    public void LoadsLegacySettingsAndRoundTripsNewFields()
    {
        var file = Path.Combine(_directory, "settings.json");
        File.WriteAllText(file, """{"SetupCompleted":true,"StartWithWindows":true,"Hotkey":"F9"}""");
        var store = new ConfigStore(_directory);
        var old = store.Load();
        Assert.True(old.SetupCompleted);
        Assert.True(old.StartWithWindows);
        Assert.Equal("F9", old.Hotkey);
        Assert.Equal(ThemeMode.System, old.Theme);
        Assert.True(old.AutoCheckUpdates);
        Assert.Equal("", old.SkippedUpdateVersion);

        var updated = old with { Theme = ThemeMode.Light, AutoCheckUpdates = false, SkippedUpdateVersion = "v2.1.0" };
        store.Save(updated);
        Assert.Contains("\"Theme\": \"Light\"", File.ReadAllText(file));
        Assert.Equal(updated, store.Load());
    }

    [Theory]
    [InlineData("\"Sepia\"")]
    [InlineData("\"999\"")]
    [InlineData("999")]
    [InlineData("null")]
    [InlineData("{\"future\":true}")]
    public void UnknownThemeFallsBackWithoutLosingOtherSettings(string themeJson)
    {
        File.WriteAllText(Path.Combine(_directory, "settings.json"),
            $$"""{"Theme":{{themeJson}},"AutoCheckUpdates":false,"SkippedUpdateVersion":"v2.1.0"}""");
        var config = new ConfigStore(_directory).Load();
        Assert.Equal(ThemeMode.System, config.Theme);
        Assert.False(config.AutoCheckUpdates);
        Assert.Equal("v2.1.0", config.SkippedUpdateVersion);
    }

    [Theory]
    [InlineData("norm", MissionDifficulty.Normal, "NORM")]
    [InlineData("normal", MissionDifficulty.Normal, "NORM")]
    [InlineData("norm12", MissionDifficulty.Normal, "NORM")]
    [InlineData("int", MissionDifficulty.Intermediate, "INT")]
    [InlineData("intermediate", MissionDifficulty.Intermediate, "INT")]
    [InlineData("int2", MissionDifficulty.Intermediate, "INT")]
    [InlineData("adv", MissionDifficulty.Advanced, "ADV")]
    [InlineData("advanced", MissionDifficulty.Advanced, "ADV")]
    [InlineData("ADV1", MissionDifficulty.Advanced, "ADV")]
    [InlineData("exp", MissionDifficulty.Expert, "EXP")]
    [InlineData("expert", MissionDifficulty.Expert, "EXP")]
    [InlineData("exp3", MissionDifficulty.Expert, "EXP")]
    [InlineData("mas", MissionDifficulty.Master, "MAS")]
    [InlineData("master", MissionDifficulty.Master, "MAS")]
    [InlineData("mas4", MissionDifficulty.Master, "MAS")]
    [InlineData("click", MissionDifficulty.Click, "CLICK")]
    [InlineData("click5", MissionDifficulty.Click, "CLICK")]
    public void ParsesDifficultyTokens(string token, MissionDifficulty difficulty, string label)
    {
        var mission = MissionNameFormatter.Parse("mvm_decoy_rc2", $"mvm_decoy_{token}_Steel_Trap");
        Assert.Equal($"{token} Steel Trap", mission.DisplayName);
        Assert.Equal("Steel Trap", mission.CleanTitle);
        Assert.Equal(difficulty, mission.Difficulty);
        Assert.Equal(label, mission.DifficultyLabel);
    }

    [Theory]
    [InlineData("Iron / [expert] / Storm", "Iron / Storm", MissionDifficulty.Expert)]
    [InlineData("adv-Operation (EXP)/mas Click2", "Operation", MissionDifficulty.Click)]
    [InlineData("Surge INT-NORM/adv [expert] master", "Surge", MissionDifficulty.Master)]
    [InlineData("exp adv int norm Sky", "Sky", MissionDifficulty.Expert)]
    [InlineData("int ADV/ normal Rush", "Rush", MissionDifficulty.Advanced)]
    [InlineData("int norm Blast", "Blast", MissionDifficulty.Intermediate)]
    [InlineData("mvm_decoy_intermediate", "intermediate", MissionDifficulty.Intermediate)]
    [InlineData("[norm / adv]", "[norm / adv]", MissionDifficulty.Advanced)]
    [InlineData("abnormal export winter point advance mastermind clickbait", "abnormal export winter point advance mastermind clickbait", MissionDifficulty.None)]
    [InlineData(null, "未公开", MissionDifficulty.None)]
    public void HandlesBoundariesPriorityAndEmptyTitles(string? raw, string cleanTitle, MissionDifficulty difficulty)
    {
        var parsed = MissionNameFormatter.Parse("mvm_decoy", raw);
        Assert.Equal(MissionNameFormatter.Format("mvm_decoy", raw), parsed.DisplayName);
        Assert.Equal(cleanTitle, parsed.CleanTitle);
        Assert.Equal(difficulty, parsed.Difficulty);
    }

    [Fact]
    public void UsesHighestDifficultyByDayAndLatestSessionInHistoryAndReport()
    {
        var storage = new StorageService(Path.Combine(_directory, "history.db"));
        var now = new DateTimeOffset(DateTime.Today.AddHours(12));
        using (var connection = storage.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO players VALUES (42, '队友', $earlier, $later, 2, 'mvm_steel', 0);
                INSERT INTO sessions (id, server_key, map, started_at, last_seen_at, mission) VALUES
                    (1, 'fixture', 'mvm_decoy', $earlier, $earlier, 'mvm_decoy_expert_Furnace'),
                    (2, 'fixture', 'mvm_steel', $later, $later, 'mvm_steel_norm_&Guard');
                INSERT INTO session_players VALUES (1, 42), (2, 42);
                """;
            command.Parameters.AddWithValue("$earlier", now.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$later", now.AddMinutes(15).ToUnixTimeMilliseconds());
            command.ExecuteNonQuery();
        }

        var day = DateOnly.FromDateTime(now.LocalDateTime);
        var daily = storage.ReadPlayersByDate(day);
        var player = Assert.Single(daily.Players);
        Assert.True(player.HasRecentDifficulty);
        Assert.Equal("EXP", player.RecentDifficultyLabel);
        Assert.Equal(MissionDifficulty.Normal, Assert.Single(storage.ReadPlayers()).RecentDifficulty);

        var encounters = storage.ReadEncounters(42);
        Assert.Equal(MissionDifficulty.Normal, encounters[0].Difficulty);
        Assert.Equal("&Guard", encounters[0].MissionCleanTitle);

        var report = Path.Combine(_directory, "report.html");
        HtmlReportExporter.Write(report, daily.Players, daily.Encounters, day);
        var html = File.ReadAllText(report);
        Assert.Contains(@"class=""difficulty diff-norm"">NORM</span>&amp;Guard", html);
        Assert.Contains(@"class=""difficulty diff-exp"">EXP</span>Furnace", html);
        Assert.Contains(@"title=""norm &amp;Guard""", html);
    }

    [Fact]
    public void DarkAndLightThemesDefineIdenticalKeysAndReadableContrast()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dark = (System.Windows.ResourceDictionary)System.Windows.Application.LoadComponent(
                    new Uri("/Tf2MvmTracker;component/Themes/DarkTheme.xaml", UriKind.Relative));
                var light = (System.Windows.ResourceDictionary)System.Windows.Application.LoadComponent(
                    new Uri("/Tf2MvmTracker;component/Themes/LightTheme.xaml", UriKind.Relative));

                var darkKeys = dark.Keys.Cast<object>().Select(k => k.ToString()!).OrderBy(k => k).ToArray();
                var lightKeys = light.Keys.Cast<object>().Select(k => k.ToString()!).OrderBy(k => k).ToArray();
                Assert.Equal(darkKeys, lightKeys);

                static double Contrast(System.Windows.Media.Color a, System.Windows.Media.Color b)
                {
                    static double Channel(byte v)
                    {
                        var s = v / 255.0;
                        return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
                    }
                    static double Lum(System.Windows.Media.Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
                    var (l1, l2) = (Lum(a), Lum(b));
                    return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
                }

                static System.Windows.Media.Color BrushColor(System.Windows.ResourceDictionary dict, string key) =>
                    ((System.Windows.Media.SolidColorBrush)dict[key]).Color;

                Assert.True(Contrast(BrushColor(dark, "Ink"), BrushColor(dark, "Canvas")) >= 7.0);
                Assert.True(Contrast(BrushColor(dark, "Ink"), BrushColor(dark, "Surface")) >= 7.0);
                Assert.True(Contrast(BrushColor(dark, "AccentInk"), BrushColor(dark, "Accent")) >= 4.5);
                Assert.True(Contrast(BrushColor(light, "Ink"), BrushColor(light, "Canvas")) >= 7.0);
                Assert.True(Contrast(BrushColor(light, "Ink"), BrushColor(light, "Surface")) >= 7.0);
                Assert.True(Contrast(BrushColor(light, "AccentInk"), BrushColor(light, "Accent")) >= 4.5);
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw new AggregateException(failure);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);
}
