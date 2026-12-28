using Microsoft.Extensions.Configuration;
using SwedesClanTracker.Worker;

namespace SwedesClanTracker.Worker.Tests;

public sealed class DiscordBotStartupTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Checked_in_profiles_supply_neither_activation_nor_destinations(bool production)
    {
        var config = CheckedInSettings(production).Build();
        foreach (var section in new[] { "DiscordBot", "TemporaryDiscordBot" })
        {
            var options = config.GetSection(section).Get<DiscordBotOptions>() ?? new();
            Assert.False(options.Enabled);
            Assert.True(string.IsNullOrEmpty(options.Token));
            Assert.True(options.GuildId == 0 && options.ChannelId == 0 &&
                        options.PetHiscoresChannelId == 0 && options.AdminRoleId == 0);
            Assert.Empty(options.RankRoleIds);
        }
    }

    [Fact]
    public void Development_does_not_inherit_even_an_enabled_production_profile()
    {
        var config = CheckedInSettings(production: false).AddInMemoryCollection(Profile("DiscordBot")).Build();
        Assert.False(DiscordBotOptions.TryLoad(config, false, out var options, out var error));
        Assert.Null(error);
        Assert.False(options.Enabled);
        Assert.Empty(options.Token);
        Assert.Empty(options.RankRoleIds);
    }

    [Theory]
    [InlineData("Enabled", null)]
    [InlineData("Enabled", "false")]
    [InlineData("Token", null)]
    [InlineData("GuildId", null)]
    [InlineData("GuildId", "0")]
    [InlineData("ChannelId", null)]
    [InlineData("ChannelId", "0")]
    public void Partial_temporary_profile_never_borrows_a_production_value(string field, string? value)
    {
        var temporary = Profile("TemporaryDiscordBot");
        temporary[$"TemporaryDiscordBot:{field}"] = value;
        var config = CheckedInSettings(production: false)
            .AddInMemoryCollection(Profile("DiscordBot")).AddInMemoryCollection(temporary).Build();
        Assert.False(DiscordBotOptions.TryLoad(config, false, out var options, out var error));
        if (field == "Enabled") Assert.Null(error);
        else Assert.Contains($"TemporaryDiscordBot:{field}", error);
        Assert.False(options.Enabled);
    }

    [Fact]
    public void Temporary_profile_uses_its_own_settings_and_respects_provider_precedence()
    {
        var config = CheckedInSettings(production: false)
            .AddInMemoryCollection(Profile("DiscordBot"))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TemporaryDiscordBot:Enabled"] = "true",
                ["TemporaryDiscordBot:Token"] = "test-only",
                ["TemporaryDiscordBot:GuildId"] = "777",
                ["TemporaryDiscordBot:ChannelId"] = "888"
            })
            .AddCommandLine(["--TemporaryDiscordBot:ChannelId=999"]).Build();

        Assert.True(DiscordBotOptions.TryLoad(config, false, out var options, out var error), error);
        Assert.True(options.Enabled);
        Assert.Equal("test-only", options.Token);
        Assert.Equal(777ul, options.GuildId);
        Assert.Equal(999ul, options.ChannelId);
        Assert.Equal(0ul, options.AdminRoleId);
        Assert.Equal(0ul, options.PetHiscoresChannelId);
        Assert.Empty(options.RankRoleIds);
    }

    [Fact]
    public void Explicit_deployment_retains_all_settings()
    {
        var config = CheckedInSettings(production: true)
            .AddInMemoryCollection(Profile("DiscordBot"))
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TemporaryDiscordBot:Enabled"] = "false" })
            .Build();
        Assert.True(DiscordBotOptions.TryLoad(config, true, out var options, out var error), error);
        Assert.True(options.Enabled);
        Assert.Equal("fixture-only", options.Token);
        Assert.Equal(111ul, options.GuildId);
        Assert.Equal(222ul, options.ChannelId);
        Assert.Equal(333ul, options.AdminRoleId);
        Assert.Equal(444ul, options.PetHiscoresChannelId);
        Assert.Equal("555", options.RankRoleIds["Captain"]);
    }

    [Fact]
    public void Channel_only_production_supports_explicit_opt_outs()
    {
        var settings = Profile("DiscordBot");
        foreach (var field in new[] { "AdminRoleId", "GuildId", "PetHiscoresChannelId", "WomListRoleId" })
            settings[$"DiscordBot:{field}"] = "0";

        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        Assert.True(DiscordBotOptions.TryLoad(config, true, out var options, out var error), error);
        Assert.Equal(222ul, options.ChannelId);
        Assert.Equal(0ul, options.GuildId);
        Assert.Equal(0ul, options.AdminRoleId);
        Assert.Equal(0ul, options.PetHiscoresChannelId);
    }

    [Theory]
    [InlineData("Enabled", "invalid")]
    [InlineData("Token", "  change_me  ")]
    [InlineData("Token", "secret\nline")]
    [InlineData("ChannelId", "0")]
    [InlineData("ChannelId", "18446744073709551616")]
    [InlineData("GuildId", "invalid")]
    [InlineData("AdminRoleId", "-1")]
    [InlineData("PetHiscoresChannelId", "CHANGE_ME")]
    [InlineData("WomListRoleId", "CHANGE_ME")]
    public void Invalid_settings_give_actionable_diagnostics_without_values(string field, string value)
    {
        var settings = Profile("DiscordBot");
        settings[$"DiscordBot:{field}"] = value;
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        Assert.False(DiscordBotOptions.TryLoad(config, true, out var options, out var error));
        Assert.Contains($"DiscordBot:{field}", error);
        Assert.DoesNotContain("fixture-only", error);
        Assert.DoesNotContain("222", error);
        Assert.DoesNotContain(value, error);
        Assert.False(options.Enabled);
    }

    [Fact]
    public void Token_and_admin_alone_do_not_enable_production_or_bind_invalid_inactive_settings()
    {
        var config = CheckedInSettings(production: true).AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DiscordBot:Token"] = "fixture-only",
            ["DiscordBot:AdminRoleId"] = "333",
            ["DiscordBot:PetHiscoresChannelId"] = "CHANGE_ME"
        }).Build();

        Assert.False(DiscordBotOptions.TryLoad(config, true, out _, out var error));
        Assert.Null(error);
    }

    [Theory]
    [InlineData("Captain", null)]
    [InlineData("Captain", "")]
    [InlineData("Captain", "0")]
    [InlineData("Captain", "+888")]
    [InlineData("Captain", "888\0")]
    [InlineData("Captain", "-1")]
    [InlineData("Captain", "CHANGE_ME")]
    [InlineData("Captain", "18446744073709551616")]
    [InlineData("Commander", "00555")] // same ID as Captain
    [InlineData(" Captain ", "777")]   // same rank after trimming
    [InlineData("Officer", "777")]
    [InlineData("Imp", "777")]
    [InlineData("unknown-private-key", "777")]
    [InlineData("General:Nested", "777")]
    [InlineData("Captain:Nested", "777")]
    public void Invalid_role_rejects_the_whole_map_without_echoing_input(string key, string? value)
    {
        var settings = Profile("DiscordBot");
        settings[$"DiscordBot:RankRoleIds:{key}"] = value;
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        Assert.False(DiscordBotOptions.TryLoad(config, true, out var options, out var error));
        Assert.Contains("DiscordBot:RankRoleIds", error);
        Assert.DoesNotContain("unknown-private-key", error);
        Assert.DoesNotContain("555", error);
        Assert.DoesNotContain("fixture-only", error);
        if (!string.IsNullOrEmpty(value)) Assert.DoesNotContain(value, error);
        Assert.False(options.Enabled);
        Assert.Empty(options.RankRoleIds);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"RankRoleIds\":{}}")]
    public void Omitted_or_empty_maps_are_valid_for_temporary_bots(string json)
    {
        var config = TemporaryProfileWithMap(json);
        Assert.True(DiscordBotOptions.TryLoad(config, false, out var options, out var error), error);
        Assert.Empty(options.RankRoleIds);
    }

    [Theory]
    [InlineData("{\"RankRoleIds\":\"not-a-map\"}")]
    [InlineData("{\"RankRoleIds\":[123]}")]
    [InlineData("{\"RankRoleIds\":{\"General\":null}}")]
    [InlineData("{\"RankRoleIds\":{\"General\":{}}}")]
    [InlineData("{\"RankRoleIds\":{\"General\":1,\"Beast\":1}}")]
    public void Invalid_map_shapes_do_not_turn_into_valid_partial_or_empty_maps(string json)
    {
        var config = TemporaryProfileWithMap(json);
        Assert.False(DiscordBotOptions.TryLoad(config, false, out _, out var error));
        Assert.Contains("TemporaryDiscordBot:RankRoleIds", error);
    }

    [Fact]
    public void All_assignable_ranks_survive_with_case_insensitive_unique_numeric_ids()
    {
        var settings = Profile("DiscordBot");
        settings.Remove("DiscordBot:RankRoleIds:Captain");
        var ranks = Core.RankRules.AssignableClanRanks;
        for (var i = 0; i < ranks.Count; i++)
            settings[$"DiscordBot:RankRoleIds: {ranks[i].ToLowerInvariant()} "] = $" 00{i + 1} ";

        var config = new ConfigurationBuilder().AddInMemoryCollection(settings)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DiscordBot:RankRoleIds: captain "] = "18446744073709551615"
            }).Build();
        Assert.True(DiscordBotOptions.TryLoad(config, true, out var options, out var error), error);
        Assert.Equal(ranks.Count, options.RankRoleIds.Count);
        for (var i = 0; i < ranks.Count; i++)
            Assert.Equal(ranks[i] == "Captain" ? "18446744073709551615" : (i + 1).ToString(),
                options.RankRoleIds[ranks[i]]);
    }

    private static IConfiguration TemporaryProfileWithMap(string json)
    {
        var settings = Profile("TemporaryDiscordBot");
        settings.Remove("TemporaryDiscordBot:RankRoleIds:Captain");
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            $"{{\"TemporaryDiscordBot\":{json}}}"));
        return new ConfigurationBuilder().AddInMemoryCollection(settings).AddJsonStream(stream).Build();
    }

    private static Dictionary<string, string?> Profile(string name) => new()
    {
        [$"{name}:Enabled"] = "true",
        [$"{name}:Token"] = "fixture-only",
        [$"{name}:GuildId"] = "111",
        [$"{name}:ChannelId"] = "222",
        [$"{name}:AdminRoleId"] = "333",
        [$"{name}:PetHiscoresChannelId"] = "444",
        [$"{name}:RankRoleIds:Captain"] = "555"
    };

    private static IConfigurationBuilder CheckedInSettings(bool production)
    {
        // Only the tracked files, not user secrets or process environment.
        var builder = new ConfigurationBuilder()
            .SetBasePath(Path.Combine(AppContext.BaseDirectory, "StartupProfiles"))
            .AddJsonFile("appsettings.json");
        if (!production)
        {
            var profiles = new ConfigurationBuilder()
                .SetBasePath(Path.Combine(AppContext.BaseDirectory, "StartupProfiles"))
                .AddJsonFile("launchSettings.json").Build();
            var profile = profiles.GetSection("profiles:SwedesClanTracker.Worker:environmentVariables");
            Assert.Equal("Development", profile["DOTNET_ENVIRONMENT"]);
            builder.AddJsonFile("appsettings.Development.json").AddInMemoryCollection(profile.GetChildren()
                .Select(p => new KeyValuePair<string, string?>(p.Key.Replace("__", ":"), p.Value)));
        }

        return builder;
    }
}
