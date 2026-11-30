using System.Media;
using System.Windows.Media;
using Tf2MvmTracker.Models;

namespace Tf2MvmTracker.Services;

internal sealed class AlertSoundPlayer : IDisposable
{
    private readonly string _soundDirectory;
    private readonly MediaPlayer _player = new();
    private SoundPlayer? _wavFallback;
    private long _request;
    private bool _disposed;

    internal sealed record SoundChoice(string Key, string Label);

    public AlertSoundPlayer(string dataDirectory)
    {
        _soundDirectory = Path.Combine(dataDirectory, "sounds");
        _player.MediaFailed += (_, _) => PlayWithSoundPlayer(_player.Source?.LocalPath);
    }

    public IReadOnlyList<SoundChoice> ReadChoices()
    {
        var choices = Tf2VpkSoundExtractor.Presets.Select(preset => new SoundChoice(preset.Key, preset.Label)).ToList();
        choices.Add(new("builtin:red", "内置 · 红级合成警报"));
        choices.Add(new("builtin:orange", "内置 · 橙级合成提示"));
        var customDir = Path.Combine(_soundDirectory, "custom");
        if (Directory.Exists(customDir))
        {
            choices.AddRange(Directory.EnumerateFiles(customDir).Select(path => Path.GetFileName(path))
                .Where(IsCustomFilename).Order(StringComparer.OrdinalIgnoreCase)
                .Select(name => new SoundChoice("custom:" + name, $"自定义 · {name[..8]}{Path.GetExtension(name)}")));
        }
        return choices;
    }

    public static bool HasVpk(string? tfPath) => !string.IsNullOrWhiteSpace(tfPath) &&
        File.Exists(Path.Combine(tfPath, Tf2VpkSoundExtractor.IndexFileName));

    public string ImportSound(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".wav" or ".mp3"))
            throw new InvalidDataException("请选择 WAV 或 MP3 文件。");
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > Tf2VpkSoundExtractor.MaximumSoundBytes)
            throw new InvalidDataException("音效文件大小须在 0 到 10 MB 之间。");
        var data = new byte[(int)file.Length];
        file.ReadExactly(data);
        var name = Guid.NewGuid().ToString("N") + extension;
        WriteCache(Path.Combine(_soundDirectory, "custom", name), data);
        return "custom:" + name;
    }

    public async Task PlayAsync(string? key, PlayerTier tier, string? tfPath, double volume)
    {
        if (_disposed)
            return;
        var request = ++_request;
        _player.Stop();
        _player.Close();
        _wavFallback?.Stop();
        if (!double.IsFinite(volume) || volume <= 0)
            return;
        string? path = null;
        try
        {
            path = await Task.Run(() => ResolvePath(key, tier == PlayerTier.Red, tfPath));
            if (_disposed || request != _request)
                return;
            _player.Open(new Uri(path, UriKind.Absolute));
            _player.Volume = Math.Clamp(volume, 0, 1);
            _player.Play();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            if (!_disposed && request == _request)
                PlayWithSoundPlayer(path);
        }
    }

    internal string ResolvePath(string? key, bool highRisk, string? tfPath)
    {
        if (key?.StartsWith("custom:", StringComparison.Ordinal) == true && IsCustomFilename(key["custom:".Length..]))
        {
            var path = Path.Combine(_soundDirectory, "custom", key["custom:".Length..]);
            if (File.Exists(path))
                return path;
        }
        var preset = Tf2VpkSoundExtractor.Presets.FirstOrDefault(item => item.Key == key);
        if (preset is not null)
        {
            var cached = Path.Combine(_soundDirectory, "tf2", Path.GetFileName(preset.RelativePath));
            if (File.Exists(cached))
                return cached;
            try
            {
                if (HasVpk(tfPath) && Tf2VpkSoundExtractor.ExtractSound(
                    Path.Combine(tfPath!, Tf2VpkSoundExtractor.IndexFileName), preset.RelativePath) is { Length: >= 44 } data &&
                    data.AsSpan().StartsWith("RIFF"u8) && data.AsSpan(8, 4).SequenceEqual("WAVE"u8))
                {
                    WriteCache(cached, data);
                    return cached;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        highRisk = key switch { "builtin:red" => true, "builtin:orange" => false, _ => highRisk };
        var fallback = Path.Combine(_soundDirectory, highRisk ? "alert-red.wav" : "alert-orange.wav");
        if (!File.Exists(fallback))
            WriteCache(fallback, Tf2VpkSoundExtractor.GenerateFallbackWavBytes(highRisk));
        return fallback;
    }

    private static bool IsCustomFilename(string filename) => Path.GetExtension(filename).ToLowerInvariant() is ".wav" or ".mp3" &&
        Path.GetFileName(filename) == filename && Guid.TryParseExact(Path.GetFileNameWithoutExtension(filename), "N", out _);

    private static void WriteCache(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(pending, data);
            try { File.Move(pending, path); }
            catch (IOException) when (File.Exists(path)) { }
        }
        finally { File.Delete(pending); }
    }

    private void PlayWithSoundPlayer(string? path)
    {
        if (_disposed || !string.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            _wavFallback?.Dispose();
            _wavFallback = new SoundPlayer(path!);
            _wavFallback.Play();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException) { }
    }

    public void Dispose()
    {
        _disposed = true;
        _player.Close();
        _wavFallback?.Dispose();
    }
}
