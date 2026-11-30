using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Tests;

public sealed class SettingsAndFormattingTests
{
    private const string Executable = @"C:\Mann Co\Tf2MvmTracker.exe";
    private const string DevelopmentHost = @"C:\Program Files\dotnet\DOTNET.EXE";

    [Theory]
    [InlineData(null, null, "未公开")]
    [InlineData("mvm_decoy", "  ", "未公开")]
    [InlineData("mvm_decoy", "6 波任务", "6 波任务")]
    [InlineData("mvm_gd_caster2", "mvm_gd_caster2_1_norm_melting_point", "1 norm melting point")]
    [InlineData("mvm_decoy", "MVM_DECOY_intermediate", "intermediate")]
    [InlineData("mvm_mannworks", "mvm_mannworks_ironman", "ironman")]
    [InlineData("mvm_bigrock", "mvm_bigrock_adv_broken_parts", "adv broken parts")]
    [InlineData("mvm_hbr_b5a", "mvm_hbr_b5a_a_b", "a b")]
    [InlineData("mvm_hbr_b5a", "mvm_hbr_a_b", "a b")]
    [InlineData("mvm_hbr_rc1", "mvm_hbr_a_b", "a b")]
    [InlineData("mvm_hbr_a2", "mvm_hbr_a_b", "a b")]
    [InlineData("mvm_hbr_v2", "mvm_hbr_a_b", "a b")]
    [InlineData("mvm_hbr", "unrelated__ big  \t_rock ", "unrelated big rock")]
    [InlineData("mvm_hbr", "mvm_hbr___", "未公开")]
    public void MissionFormatterUsesMapPrefixAndNormalizesSpaces(string? map, string? mission, string expected) =>
        Assert.Equal(expected, MissionNameFormatter.Format(map, mission));

    [Fact]
    public void AutoStartQuotesPathAndAppliesEnableDisableIdempotently()
    {
        string? command = null;
        var writes = 0;
        var saves = 0;
        var service = new AutoStartService(() => command, value => { command = value; writes++; });
        Assert.Equal("\"C:\\Mann Co\\Tf2MvmTracker.exe\" --minimized", AutoStartService.BuildCommand(Executable));
        service.Save(true, Executable, () => saves++);
        Assert.Equal(AutoStartService.BuildCommand(Executable), command);
        service.Save(true, Executable, () => saves++);
        Assert.Equal(1, writes);
        service.Save(false, Executable, () => saves++);
        service.Save(false, Executable, () => saves++);
        Assert.Null(command);
        Assert.Equal(2, writes);
        Assert.Equal(4, saves);
    }

    [Fact]
    public void AutoStartRejectsDotnetHostWithoutWritingAndPreservesDefaultOff()
    {
        var service = new AutoStartService(() => null, _ => throw new InvalidOperationException("Unexpected write"));
        var error = Assert.Throws<InvalidOperationException>(() =>
            service.Save(true, DevelopmentHost, () => throw new InvalidOperationException("Unexpected save")));
        Assert.Contains("dotnet.exe", error.Message);
        var saved = false;
        service.Save(false, DevelopmentHost, () => saved = true);
        Assert.True(saved);
    }

    [Fact]
    public void AutoStartRestoresPreviousCommandWhenSavingConfigurationFails()
    {
        var previous = "\"C:\\Old Install\\Tf2MvmTracker.exe\" --minimized";
        var command = previous;
        var service = new AutoStartService(() => command, value => command = value);
        Assert.Throws<IOException>(() => service.Save(true, Executable, () => throw new IOException()));
        Assert.Equal(previous, command);
    }
}
