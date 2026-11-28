using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Tests;

public sealed class LaunchOptionsTests
{
    [Fact]
    public void GeneratesCompactLaunchOptionsAndManagedCfg()
    {
        var (port, password) = LaunchOptionsGenerator.NewCredentials();
        var options = LaunchOptionsGenerator.Build(port, password, true);
        Assert.InRange(port, 1024, 65535);
        Assert.Matches("^[0-9A-F]{36}$", password);
        Assert.Equal("-usercon -condebug -conclearlog +exec mvm_logger", options);
        Assert.DoesNotContain(password, options);
        Assert.DoesNotContain("-insecure", options);
        Assert.Equal("-condebug -conclearlog +exec mvm_logger", LaunchOptionsGenerator.Build(port, password, false));

        var cfg = LaunchOptionsGenerator.BuildCfg("INS", port, password, enableRcon: true);
        Assert.Contains("bind INS \"status\"", cfg);
        Assert.Contains("ip 0.0.0.0", cfg);
        Assert.Contains($"hostport {port}", cfg);
        Assert.Contains($"rcon_password {password}", cfg);
        Assert.Contains("net_start", cfg);
        Assert.DoesNotContain("127.0.0.1", cfg);

        var manualCfg = LaunchOptionsGenerator.BuildCfg("PGUP", port, password, enableRcon: false);
        Assert.Contains("bind PGUP \"status\"", manualCfg);
        Assert.DoesNotContain("rcon_password", manualCfg);
        Assert.DoesNotContain("net_start", manualCfg);
    }

    [Fact]
    public void ConfigUpdatesGeneratedBindingAndPreservesUserFiles()
    {
        var directory = Directory.CreateTempSubdirectory("tf2-mvm-cfg-").FullName;
        try
        {
            var cfg = Directory.CreateDirectory(Path.Combine(directory, "cfg")).FullName;
            var autoexec = Path.Combine(cfg, "autoexec.cfg");
            File.WriteAllText(autoexec, "// existing settings");
            var generated = LaunchOptionsGenerator.WriteHotkeyCfg(directory, "INS");
            Assert.Contains("bind INS \"status\"", File.ReadAllText(generated));
            Assert.Equal(generated, LaunchOptionsGenerator.WriteHotkeyCfg(directory, "END"));
            Assert.Contains("bind END \"status\"", File.ReadAllText(generated));
            Assert.Equal("// existing settings", File.ReadAllText(autoexec));

            File.WriteAllText(generated, "// user-created");
            Assert.Throws<IOException>(() => LaunchOptionsGenerator.WriteHotkeyCfg(directory, "DEL"));
            Assert.Equal("// user-created", File.ReadAllText(generated));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
