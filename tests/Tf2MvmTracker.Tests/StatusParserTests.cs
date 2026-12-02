using Tf2MvmTracker.Services;

namespace Tf2MvmTracker.Tests;

public sealed class StatusParserTests
{
    internal const string Roster = """
        hostname: 测试服务器
        version : 9900000/24 9900000 secure
        udp/ip  : 192.0.2.10:27015 (public ip: 192.0.2.10)
        map     : mvm_mannworks at: 0 x, 0 y, 0 z
        players : 2 humans, 2 bots (6 max)
        # userid name uniqueid connected ping loss state
        # 12 "我自己" [U:1:9001] 05:10 28 0 active
        # 15 "「队友」"昵称" [U:1:9002] 05:40 23 0 active
        # 21 "机器人" BOT active
        # 22 "SourceTV" BOT active
        #end
        """;

    [Theory]
    [InlineData("")]
    [InlineData("[23:09:12] ")]
    [InlineData("11/27/2026 - 23:09:12: ")]
    [InlineData("12/03/2026 23:09:12.123: ")]
    [InlineData("145.123: ")]
    public void ParsesQuotedUnicodeNamesAndIgnoresBots(string prefix)
    {
        var text = string.Join('\n', Roster.Split('\n').Select(line => prefix + line));
        var snapshot = Assert.IsType<Models.StatusSnapshot>(StatusParser.Parse(text));

        Assert.True(snapshot.IsMvm);
        Assert.Equal("mvm_mannworks", snapshot.Map);
        Assert.Equal("192.0.2.10:27015", snapshot.Address);
        Assert.Equal("测试服务器", snapshot.Hostname);
        Assert.Equal(2, snapshot.Players.Count);
        Assert.Equal("「队友」\"昵称", snapshot.Players.Single(p => p.SteamId64 == SteamIdentity.BaseId + 9002).Nickname);
    }

    [Fact]
    public void UsesTheRosterColumnsAfterTheFullNickname()
    {
        var roster = Roster.Replace("「队友」\"昵称", "a\" [U:1:1234] 05:40 1 0 active \"嵌套");
        var snapshot = Assert.IsType<Models.StatusSnapshot>(StatusParser.Parse(roster));
        Assert.Equal("a\" [U:1:1234] 05:40 1 0 active \"嵌套",
            snapshot.Players.Single(p => p.SteamId64 == SteamIdentity.BaseId + 9002).Nickname);
    }

    [Theory]
    [InlineData("STEAM_0:0:4501", 9002L)]
    [InlineData("STEAM_0:1:4501", 9003L)]
    [InlineData("STEAM_1:1:2147483647", 4294967295L)]
    public void NormalizesSteam2AndSteam3InTheSameRoster(string legacyId, long accountId)
    {
        var snapshot = Assert.IsType<Models.StatusSnapshot>(StatusParser.Parse(Roster.Replace("[U:1:9002]", legacyId)));

        Assert.Contains(snapshot.Players, player => player.SteamId64 == SteamIdentity.BaseId + 9001);
        Assert.Equal("「队友」\"昵称",
            snapshot.Players.Single(player => player.SteamId64 == SteamIdentity.BaseId + accountId).Nickname);
    }

    [Theory]
    [InlineData("STEAM_0:0:0")]
    [InlineData("STEAM_0:2:4501")]
    [InlineData("STEAM_0:0:2147483648")]
    public void RejectsInvalidSteam2Identifiers(string legacyId)
    {
        var snapshot = Assert.IsType<Models.StatusSnapshot>(StatusParser.Parse(Roster.Replace("[U:1:9002]", legacyId)));
        Assert.Equal(SteamIdentity.BaseId + 9001, Assert.Single(snapshot.Players).SteamId64);
    }

    [Fact]
    public void AcceptsWorkshopMapAndSteamRelayIdentity()
    {
        var roster = Roster.Replace("mvm_mannworks", "workshop/mvm_custom.ugc123")
            .Replace("192.0.2.10:27015 (public ip: 192.0.2.10)", "0.0.0.0:0\nsteamid : [A:1:9876:1]");
        var snapshot = Assert.IsType<Models.StatusSnapshot>(StatusParser.Parse(roster));
        Assert.Equal("mvm_custom", snapshot.Map);
        Assert.Equal("[A:1:9876:1]", snapshot.Address);
    }

    [Fact]
    public void FallsBackToServerSteamIdOrPublicIpWhenUdpIpIsMasked()
    {
        var withSteamId = Roster.Replace(
            "192.0.2.10:27015 (public ip: 192.0.2.10)",
            "?.?.?.?:?  (public IP from Steam: 198.51.100.42)\nsteamid : [G:1:16619729] (85568392936659153)");
        var relay = Assert.IsType<Models.StatusSnapshot>(StatusParser.Parse(withSteamId));
        Assert.Equal("[G:1:16619729]", relay.Address);
        Assert.Equal(new[] { "198.51.100.42", "[G:1:16619729]" }, relay.ServerAliases.Order(StringComparer.Ordinal));

        var withPublicIpOnly = Roster.Replace(
            "192.0.2.10:27015 (public ip: 192.0.2.10)",
            "?.?.?.?:?  (public IP from Steam: 198.51.100.42)");
        Assert.Equal("198.51.100.42", Assert.IsType<Models.StatusSnapshot>(StatusParser.Parse(withPublicIpOnly)).Address);
    }

    [Fact]
    public void KeepsHumanRowsBeforeTheTableHeader()
    {
        var snapshot = Assert.IsType<Models.StatusSnapshot>(StatusParser.Parse("""
            hostname: MvM
            map     : mvm_mannworks at: 0 x, 0 y, 0 z
            # 240 "早到的队友" [U:1:9002] 05:40 23 0 active
            # userid name uniqueid connected ping loss state
            # 12 "自己" [U:1:9001] 05:10 28 0 active
            #end
            """));

        Assert.Equal(new[] { SteamIdentity.BaseId + 9001, SteamIdentity.BaseId + 9002 },
            snapshot.Players.Select(player => player.SteamId64).Order());
    }

    [Fact]
    public void AcceptsStandardHeadersBetweenRosterRows()
    {
        var snapshot = Assert.IsType<Models.StatusSnapshot>(StatusParser.Parse("""
            hostname: MvM
            # userid name uniqueid connected ping loss state
            edicts  : 1240 used of 2048 max
            sourcetv: port 27020, delay 30.0s
            # 12 "自己" [U:1:9001] 05:10 28 0 active
            players : 2 humans, 0 bots (6 max)
            tags    : mvm
            map     : mvm_mannworks at: 0 x, 0 y, 0 z
            steamid : [G:1:16619729]
            udp/ip  : 192.0.2.10:27015 (public IP from Steam: 198.51.100.42)
            ip      : 192.0.2.11:27015
            account : not logged in
            version : 9900000/24 9900000 secure
            # 240 "新队友" [U:1:9002] 05:40 23 0 active
            #end
            """));

        Assert.Equal("mvm_mannworks", snapshot.Map);
        Assert.Equal(2, snapshot.Players.Count);
        Assert.Contains(snapshot.Players, player => player.Nickname == "新队友");
        Assert.Equal(new[] { "192.0.2.10:27015", "192.0.2.11:27015", "198.51.100.42", "[G:1:16619729]" },
            snapshot.ServerAliases.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void KeepsStatusFieldsAndRowsThatArriveBeforeHostname()
    {
        var snapshot = Assert.IsType<Models.StatusSnapshot>(StatusParser.Parse("""
            udp/ip  : ?.?.?.?:? (public IP from Steam: 198.51.100.42)
            steamid : [G:1:16619729]
            version : 9900000/24 9900000 secure
            map     : mvm_mannworks at: 0 x, 0 y, 0 z
            # 240 "早到的队友" [U:1:9002] 05:40 23 0 active
            hostname: MvM
            # userid name uniqueid connected ping loss state
            #end
            """));

        Assert.Equal("mvm_mannworks", snapshot.Map);
        Assert.Equal("[G:1:16619729]", snapshot.Address);
        Assert.Contains("198.51.100.42", snapshot.ServerAliases);
        Assert.Equal(SteamIdentity.BaseId + 9002, Assert.Single(snapshot.Players).SteamId64);
    }

    [Fact]
    public void RejectsNonStatusConsoleOutput()
    {
        Assert.Null(StatusParser.Parse("Steam networking\nMap: mvm_example\nPlayers: 6 / 6"));
        Assert.Null(StatusParser.Parse("hostname: server\nmap: mvm_example\nMap teaser"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("4294967296")]
    public void RejectsInvalidAccountId(string value) => Assert.Null(SteamIdentity.FromAccountId(value));
}
