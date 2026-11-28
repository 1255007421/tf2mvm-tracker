using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;

namespace Tf2MvmTracker.Services;

public sealed record SteamEnvironment(string? SteamPath, string? TfPath, long? SteamId64);

public sealed class SteamPathDetector
{
    public SteamEnvironment Detect()
    {
        var steamPath = SteamRoots().FirstOrDefault(path => File.Exists(Path.Combine(path, "steam.exe")));
        var tfPath = steamPath is null ? null : FindTfPath(steamPath);
        return new SteamEnvironment(steamPath, tfPath, DetectSteamId(steamPath));
    }

    public long? DetectSteamId(string? steamPath)
    {
        if (RegistryValue(RegistryHive.CurrentUser, @"Software\Valve\Steam\ActiveProcess", "ActiveUser") is int active &&
            active != 0)
        {
            return SteamIdentity.BaseId + unchecked((uint)active);
        }

        if (steamPath is null)
            return null;
        var users = ReadVdf(Path.Combine(steamPath, "config", "loginusers.vdf"))?.Child("users");
        return users?.Children
            .OrderByDescending(pair => pair.Value.Value("MostRecent") == "1")
            .ThenByDescending(pair => long.TryParse(pair.Value.Value("Timestamp"), out var timestamp) ? timestamp : 0)
            .Select(pair => SteamIdentity.ParseSteamId64(pair.Key))
            .FirstOrDefault(id => id.HasValue);
    }

    public static bool IsTfPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(Path.Combine(path, "cfg")))
            return false;

        var root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
        return root is not null && (File.Exists(Path.Combine(root, "tf_win64.exe")) ||
                                    File.Exists(Path.Combine(root, "hl2.exe")) ||
                                    File.Exists(Path.Combine(path, "gameinfo.txt")));
    }

    private static IEnumerable<string> SteamRoots()
    {
        foreach (var key in new[]
                 {
                     (RegistryHive.CurrentUser, "SteamPath"),
                     (RegistryHive.LocalMachine, "InstallPath")
                 })
        {
            if (RegistryValue(key.Item1, @"Software\Valve\Steam", key.Item2) is string path)
                yield return path.Replace('/', Path.DirectorySeparatorChar);
        }

        foreach (var process in Process.GetProcessesByName("steam"))
        {
            using (process)
            {
                string? path = null;
                try { path = Path.GetDirectoryName(process.MainModule?.FileName); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
                if (path is not null)
                    yield return path;
            }
        }

        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
    }

    private static string? FindTfPath(string steamPath)
    {
        var roots = new List<string> { steamPath };
        var library = ReadVdf(Path.Combine(steamPath, "steamapps", "libraryfolders.vdf"))?.Child("libraryfolders");
        if (library is not null)
        {
            roots.AddRange(library.Children.Select(pair => pair.Value.Value("path")).OfType<string>());
            roots.AddRange(library.Values.Where(pair => uint.TryParse(pair.Key, NumberStyles.None,
                CultureInfo.InvariantCulture, out _)).Select(pair => pair.Value));
        }

        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var steamApps = Path.Combine(root, "steamapps");
            var manifest = ReadVdf(Path.Combine(steamApps, "appmanifest_440.acf"))?.Child("AppState");
            var installDir = manifest?.Value("installdir") ?? "Team Fortress 2";
            if (Path.GetFileName(installDir) != installDir)
                continue;
            var tfPath = Path.Combine(steamApps, "common", installDir, "tf");
            if (IsTfPath(tfPath))
                return tfPath;
        }

        return null;
    }

    private static object? RegistryValue(RegistryHive hive, string path, string name)
    {
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey(path);
                if (key?.GetValue(name) is { } value)
                    return value;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }

        return null;
    }

    private static SteamVdf? ReadVdf(string path)
    {
        try { return SteamVdf.Read(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }
}
