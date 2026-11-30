using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

internal sealed class ConfigStore(string directory)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new ThemeModeConverter() }
    };

    private string Pathname => Path.Combine(directory, "settings.json");
    internal string DataDirectory => directory;

    public AppConfig Load() => File.Exists(Pathname)
        ? JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(Pathname), JsonOptions) ?? new AppConfig()
        : new AppConfig();

    public void Save(AppConfig config)
    {
        var pending = Pathname + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(config, JsonOptions));
            File.Move(pending, Pathname, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
    }

    public static string ProtectPassword(string password) => ProtectSecret(password);
    public static string ReadPassword(AppConfig config) => ReadSecret(config.ProtectedRconPassword);
    public static string ProtectSecret(string secret) => string.IsNullOrEmpty(secret) ? "" : Convert.ToBase64String(
        ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser));

    public static string ReadSecret(string? protectedSecret) => string.IsNullOrEmpty(protectedSecret)
        ? ""
        : Encoding.UTF8.GetString(ProtectedData.Unprotect(
            Convert.FromBase64String(protectedSecret), null, DataProtectionScope.CurrentUser));

    private sealed class ThemeModeConverter : JsonConverter<ThemeMode>
    {
        private static readonly JsonSerializerOptions EnumOptions = new()
        {
            Converters = { new JsonStringEnumConverter<ThemeMode>(allowIntegerValues: false) }
        };

        public override ThemeMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var value = JsonDocument.ParseValue(ref reader);
            try { return value.RootElement.Deserialize<ThemeMode>(EnumOptions); }
            catch (JsonException) { return ThemeMode.System; }
        }

        public override void Write(Utf8JsonWriter writer, ThemeMode value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, Enum.IsDefined(value) ? value : ThemeMode.System, EnumOptions);
    }
}
