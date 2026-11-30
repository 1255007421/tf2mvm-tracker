using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

internal sealed record RatingImportResult(int Added, int Updated, int Skipped);

internal static class RatingTransferService
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<PlayerTier>(allowIntegerValues: false) }
    };

    private sealed record RatingPackage(int Version, DateTimeOffset ExportedAt, IReadOnlyList<LocalRating> Ratings);

    public static void ExportJson(string path, IReadOnlyList<LocalRating> ratings)
    {
        using var file = File.Create(path);
        JsonSerializer.Serialize(file, new RatingPackage(1, DateTimeOffset.UtcNow, ratings), JsonOptions);
    }

    public static void ExportCsv(string path, IEnumerable<LocalRating> ratings)
    {
        using var writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        writer.WriteLine("SteamID64,昵称,分级,评价原因,创建时间,更新时间");
        foreach (var rating in ratings)
        {
            writer.WriteLine(string.Join(',', rating.SteamId64.ToString(CultureInfo.InvariantCulture), CsvExporter.Escape(rating.Nickname),
                PlayerTierHelper.FullLabel(rating.Tier), CsvExporter.Escape(rating.Reason),
                rating.CreatedAt.ToString("O", CultureInfo.InvariantCulture), rating.UpdatedAt.ToString("O", CultureInfo.InvariantCulture)));
        }
    }

    public static RatingImportResult ImportJson(string path, StorageService store)
    {
        using var file = File.OpenRead(path);
        using var doc = JsonDocument.Parse(file);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1 ||
            !root.TryGetProperty("ratings", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("评价文件需要 version: 1 和 ratings 数组。");
        var valid = new Dictionary<long, LocalRating>();
        var skipped = 0;
        var now = DateTimeOffset.UtcNow;
        foreach (var element in rows.EnumerateArray())
        {
            if (ParseRating(element, now) is not { } rating)
            {
                skipped++;
                continue;
            }
            if (valid.TryGetValue(rating.SteamId64, out var existing))
            {
                skipped++;
                if (existing.UpdatedAt >= rating.UpdatedAt)
                    continue;
            }
            valid[rating.SteamId64] = rating;
        }
        var result = store.MergeLocalRatings(valid.Values);
        return new(result.Added, result.Updated, skipped + result.Skipped);
    }

    private static LocalRating? ParseRating(JsonElement row, DateTimeOffset now)
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("steamId64", out var steamId))
            return null;
        var id = steamId.ValueKind switch
        {
            JsonValueKind.Number when steamId.TryGetInt64(out var number) => number,
            JsonValueKind.String => SteamIdentity.ParseSteamId64(steamId.GetString()!) ?? 0,
            _ => 0
        };
        if (!SteamIdentity.IsIndividualSteamId64(id) || !row.TryGetProperty("tier", out var tier) ||
            tier.ValueKind != JsonValueKind.String || !Enum.TryParse<PlayerTier>(tier.GetString(), true, out var level) ||
            !PlayerTierHelper.IsLocalTier(level) || !string.Equals(tier.GetString(), level.ToString(), StringComparison.OrdinalIgnoreCase))
            return null;

        var created = ReadDate(row, "createdAt");
        var updated = ReadDate(row, "updatedAt");
        if (created > updated)
            return null;
        return new(id, ReadString(row, "nickname"), level, ReadString(row, "reason"),
            created ?? updated ?? now, updated ?? created ?? now);
    }

    private static DateTimeOffset? ReadDate(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String &&
        value.TryGetDateTimeOffset(out var date) ? date : null;

    private static string ReadString(JsonElement row, string property) =>
        row.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
}
