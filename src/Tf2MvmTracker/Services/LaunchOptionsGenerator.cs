using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Tf2MvmTracker.Services;

public static class LaunchOptionsGenerator
{
    public static IReadOnlyList<string> Hotkeys { get; } =
        Array.AsReadOnly(new[] { "INS", "PGUP", "PGDN", "HOME", "END", "DEL" });
    private const string CfgMarker = "// TF2 MvM Tracker";

    public static (int Port, string Password) NewCredentials()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return (((IPEndPoint)listener.LocalEndpoint).Port, Convert.ToHexString(RandomNumberGenerator.GetBytes(18)));
        }
        finally
        {
            listener.Stop();
        }
    }

    public static string Build(int port, string password, bool enableRcon) =>
        BuildLaunchOptions(enableRcon);

    public static string BuildLaunchOptions(bool enableRcon) =>
        enableRcon
            ? "-usercon -condebug -conclearlog +exec mvm_logger"
            : "-condebug -conclearlog +exec mvm_logger";

    public static string HotkeyCfg(string key) =>
        BuildCfg(key, 0, "", enableRcon: false);

    public static string BuildCfg(string key, int port, string password, bool enableRcon)
    {
        if (!Hotkeys.Contains(key))
            throw new ArgumentException("不支持该热键。", nameof(key));

        var lines = $"{CfgMarker}\r\nbind {key} \"status\"\r\n";
        if (!enableRcon)
            return lines;

        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "RCON 端口无效。");
        if (string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("RCON 密码不能为空。", nameof(password));

        return lines +
               "ip 0.0.0.0\r\n" +
               "hostport " + port.ToString(CultureInfo.InvariantCulture) + "\r\n" +
               "rcon_password " + password + "\r\n" +
               "net_start\r\n";
    }

    public static string WriteHotkeyCfg(string tfPath, string key) =>
        WriteManagedCfg(tfPath, HotkeyCfg(key));

    public static string WriteManagedCfg(string tfPath, string key, int port, string password, bool enableRcon) =>
        WriteManagedCfg(tfPath, BuildCfg(key, port, password, enableRcon));

    private static string WriteManagedCfg(string tfPath, string content)
    {
        var path = Path.Combine(tfPath, "cfg", "mvm_logger.cfg");
        try
        {
            using var created = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(created);
            writer.Write(content);
            return path;
        }
        catch (IOException) when (File.Exists(path))
        {
            using var existing = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
            using var reader = new StreamReader(existing, leaveOpen: true);
            if (reader.ReadLine() != CfgMarker)
                throw new IOException("已有用户创建的 mvm_logger.cfg。可复制配置并手动合并。");

            existing.Position = 0;
            using var writer = new StreamWriter(existing, leaveOpen: true);
            writer.Write(content);
            writer.Flush();
            existing.SetLength(existing.Position);
        }

        return path;
    }
}
