using System.Text;

namespace Tf2MvmTracker.Services;

internal static class Tf2VpkSoundExtractor
{
    private const uint Signature = 0x55AA1234;
    private const ushort InlineArchive = 0x7fff;
    internal const int MaximumSoundBytes = 10 * 1024 * 1024;
    internal const string IndexFileName = "tf2_sound_misc_dir.vpk";

    internal sealed record Preset(string Key, string Label, string RelativePath);
    public static IReadOnlyList<Preset> Presets { get; } =
    [
        new("tf2:mvm_warning", "TF2 · MvM 警报音", "sound/mvm/mvm_warning.wav"),
        new("tf2:mvm_bomb_warning", "TF2 · MvM 炸弹警报", "sound/mvm/mvm_bomb_warning.wav"),
        new("tf2:mvm_tank_horn", "TF2 · 坦克号角", "sound/mvm/mvm_tank_horn.wav"),
        new("tf2:mvm_sentry_buster_intro", "TF2 · 自爆兵登场警报", "sound/mvm/mvm_sentry_buster_intro.wav")
    ];

    public static byte[]? ExtractSound(string indexFile, string path)
    {
        using var index = File.OpenRead(indexFile);
        if (!indexFile.EndsWith("_dir.vpk", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("VPK 索引文件名须以 _dir.vpk 结尾。", nameof(indexFile));
        var prefix = indexFile[..^"_dir.vpk".Length];
        return ExtractSound(index, path, number => File.OpenRead(FormattableString.Invariant($"{prefix}_{number:D3}.vpk")));
    }

    public static byte[]? ExtractSound(Stream index, string path, Func<ushort, Stream>? openArchive = null)
    {
        using var reader = new BinaryReader(index, Encoding.UTF8, leaveOpen: true);
        if (reader.ReadUInt32() != Signature)
            throw new InvalidDataException("VPK 文件签名无效。");
        var version = reader.ReadUInt32();
        if (version is not (1 or 2))
            throw new InvalidDataException("仅支持 Valve VPK 版本 1 和 2。");
        var treeSize = reader.ReadUInt32();
        uint? fileDataSize = null;
        if (version == 2)
        {
            fileDataSize = reader.ReadUInt32();
            _ = reader.ReadUInt32();
            _ = reader.ReadUInt32();
            _ = reader.ReadUInt32();
        }
        var treeEnd = index.Position + treeSize;
        if (treeEnd > index.Length)
            throw new InvalidDataException("VPK 目录树不完整。");
        var normalized = path.Replace('\\', '/').Trim('/');
        string ext;
        while ((ext = ReadString(reader, treeEnd)).Length > 0)
        {
            string folder;
            while ((folder = ReadString(reader, treeEnd)).Length > 0)
            {
                string filename;
                while ((filename = ReadString(reader, treeEnd)).Length > 0)
                {
                    RequireRange(index.Position, 18, treeEnd);
                    _ = reader.ReadUInt32(); // CRC
                    var preload = reader.ReadUInt16();
                    var archive = reader.ReadUInt16();
                    var offset = reader.ReadUInt32();
                    var length = reader.ReadUInt32();
                    if (reader.ReadUInt16() != 0xffff)
                        throw new InvalidDataException("VPK 条目标记无效。");
                    RequireRange(index.Position, preload, treeEnd);
                    var entry = (folder == " " ? "" : folder + "/") + filename + (ext == " " ? "" : "." + ext);
                    if (!entry.Equals(normalized, StringComparison.OrdinalIgnoreCase))
                    {
                        index.Position += preload;
                        continue;
                    }
                    if ((long)preload + length > MaximumSoundBytes)
                        throw new InvalidDataException("VPK 音效文件超出大小上限。");
                    var data = new byte[preload + (int)length];
                    index.ReadExactly(data.AsSpan(0, preload));
                    if (length == 0)
                        return data;
                    if (archive == InlineArchive)
                    {
                        var lastOffset = fileDataSize.HasValue ? Math.Min(index.Length, treeEnd + fileDataSize.Value) : index.Length;
                        ReadBody(index, treeEnd + offset, lastOffset, data.AsSpan(preload));
                    }
                    else
                    {
                        using var external = openArchive?.Invoke(archive) ??
                            throw new InvalidDataException("缺少 VPK 外部分卷。");
                        ReadBody(external, offset, external.Length, data.AsSpan(preload));
                    }
                    return data;
                }
            }
        }
        return null;
    }

    private static string ReadString(BinaryReader reader, long treeEnd)
    {
        var bytes = new List<byte>();
        while (reader.BaseStream.Position < treeEnd)
        {
            var next = reader.ReadByte();
            if (next == 0)
                return Encoding.UTF8.GetString(bytes.ToArray());
            if (bytes.Count == 4096)
                break;
            bytes.Add(next);
        }
        throw new InvalidDataException("VPK 目录路径字段不完整。");
    }

    private static void RequireRange(long offset, long count, long end)
    {
        if (offset < 0 || offset > end || count > end - offset)
            throw new InvalidDataException("VPK 数据范围无效。");
    }

    private static void ReadBody(Stream stream, long offset, long end, Span<byte> data)
    {
        RequireRange(offset, data.Length, end);
        stream.Position = offset;
        stream.ReadExactly(data);
    }

    public static byte[] GenerateFallbackWavBytes(bool isHighRisk)
    {
        const int sampleRate = 22050;
        (int Frequency, int Milliseconds)[] sequence = isHighRisk
            ? [(1040, 110), (0, 55), (1370, 125), (0, 110), (1040, 110), (0, 55), (1370, 125),
                (0, 110), (1040, 110), (0, 55), (1370, 125)]
            : [(640, 215), (0, 105), (810, 235)];
        var samples = sequence.Sum(tone => tone.Milliseconds * sampleRate / 1000);
        using var stream = new MemoryStream(44 + samples * 2);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(36 + samples * 2);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(samples * 2);
        foreach (var tone in sequence)
        {
            var length = tone.Milliseconds * sampleRate / 1000;
            for (var sample = 0; sample < length; sample++)
            {
                var fade = Math.Min(1, Math.Min(sample, length - 1 - sample) / (sampleRate * 0.012));
                var sound = Math.Sin(Math.Tau * tone.Frequency * sample / sampleRate) * fade;
                writer.Write((short)(sound * 14000));
            }
        }
        return stream.ToArray();
    }
}
