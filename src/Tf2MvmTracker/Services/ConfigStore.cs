using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

internal sealed class ConfigStore(string directory)
{
    private string Pathname => Path.Combine(directory, "settings.json");

    public AppConfig Load() => File.Exists(Pathname)
        ? JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(Pathname)) ?? new AppConfig()
        : new AppConfig();

    public void Save(AppConfig config)
    {
        var pending = Pathname + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(pending, Pathname, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
    }

    public static string ProtectPassword(string password) => Convert.ToBase64String(
        ProtectedData.Protect(Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser));

    public static string ReadPassword(AppConfig config) => string.IsNullOrEmpty(config.ProtectedRconPassword)
        ? ""
        : Encoding.UTF8.GetString(ProtectedData.Unprotect(
            Convert.FromBase64String(config.ProtectedRconPassword), null, DataProtectionScope.CurrentUser));
}
