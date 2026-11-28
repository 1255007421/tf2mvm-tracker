using System.Globalization;
using System.Text;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

public static class CsvExporter
{
    public static void Write(string path, IEnumerable<TeammateRecord> players)
    {
        using var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        writer.WriteLine("昵称,SteamID64,Steam 主页,首次遇到,最近遇到,地图数,最近地图");
        foreach (var player in players)
        {
            writer.WriteLine(string.Join(',',
                Escape(player.Nickname),
                player.SteamId64.ToString(CultureInfo.InvariantCulture),
                Escape(player.ProfileUrl),
                player.FirstSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                player.LastSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                player.MatchCount.ToString(CultureInfo.InvariantCulture),
                Escape(player.LastMap)));
        }
    }

    private static string Escape(string value)
    {
        // Spreadsheet programs can interpret player-controlled nicknames as formulas.
        if (value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@' ||
            value.FirstOrDefault() is '\t' or '\r' or '\n')
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
