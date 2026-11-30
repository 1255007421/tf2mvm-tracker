using Microsoft.Win32;

namespace Tf2MvmTracker.Services;

internal sealed class AutoStartService(Func<string?> read, Action<string?> write)
{
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Tf2MvmTracker";

    public AutoStartService() : this(ReadRegistry, WriteRegistry) { }

    internal static string BuildCommand(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) || executable.Contains('"'))
            throw new InvalidOperationException("无法确定记录器的可执行文件路径。");
        if (IsDevelopmentHost(executable))
            throw new InvalidOperationException("dotnet.exe 开发模式无法启用开机自启动，请运行发布版记录器。");
        return $"\"{executable}\" --minimized";
    }

    public void Save(bool enabled, string? executable, Action saveConfig)
    {
        var command = enabled ? BuildCommand(executable) : null;
        if (IsDevelopmentHost(executable))
        {
            if (read() is not null)
                throw new InvalidOperationException("请在发布版记录器中关闭开机自启动。");
            saveConfig();
            return;
        }

        var previous = read();
        if (string.Equals(previous, command, StringComparison.Ordinal))
        {
            saveConfig();
            return;
        }

        write(command);
        try
        {
            saveConfig();
        }
        catch (Exception saveError)
        {
            try { write(previous); }
            catch (Exception rollbackError) when (rollbackError is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                throw new IOException($"{saveError.Message} 无法恢复开机自启动设置：{rollbackError.Message}", saveError);
            }
            throw;
        }
    }

    internal static bool IsDevelopmentHost(string? executable) =>
        string.Equals(Path.GetFileName(executable), "dotnet.exe", StringComparison.OrdinalIgnoreCase);

    private static string? ReadRegistry()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunPath);
        return key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    private static void WriteRegistry(string? command)
    {
        if (command is null)
        {
            using var existing = Registry.CurrentUser.OpenSubKey(RunPath, writable: true);
            existing?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        else
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunPath);
            key.SetValue(ValueName, command, RegistryValueKind.String);
        }
    }
}
