using System.Text.RegularExpressions;

namespace Tf2MvmTracker.Services;

internal sealed class SteamVdf
{
    private static readonly Regex Token = new(
        """//[^\r\n]*|"((?:\\.|[^"\\])*)"|([{}])|([^\s{}"]+)""",
        RegexOptions.CultureInvariant);
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SteamVdf> _children = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<KeyValuePair<string, string>> Values => _values;
    public IEnumerable<KeyValuePair<string, SteamVdf>> Children => _children;
    public string? Value(string key) => _values.GetValueOrDefault(key);
    public SteamVdf? Child(string key) => _children.GetValueOrDefault(key);

    public static SteamVdf Read(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var root = new SteamVdf();
        var stack = new Stack<SteamVdf>();
        stack.Push(root);
        string? key = null;
        foreach (Match token in Token.Matches(reader.ReadToEnd()))
        {
            if (token.Value.StartsWith("//", StringComparison.Ordinal))
                continue;

            if (token.Groups[2].Value == "{")
            {
                if (key is null || stack.Count >= 32)
                    throw new InvalidDataException("Steam VDF 格式无效。");
                var child = new SteamVdf();
                stack.Peek()._children[key] = child;
                stack.Push(child);
                key = null;
                continue;
            }

            if (token.Groups[2].Value == "}")
            {
                if (stack.Count == 1 || key is not null)
                    throw new InvalidDataException("Steam VDF 格式无效。");
                stack.Pop();
                continue;
            }

            var value = token.Groups[1].Success
                ? token.Groups[1].Value.Replace("\\\\", "\\").Replace("\\\"", "\"")
                : token.Value;
            if (key is null)
                key = value;
            else
            {
                stack.Peek()._values[key] = value;
                key = null;
            }
        }

        return root;
    }
}
