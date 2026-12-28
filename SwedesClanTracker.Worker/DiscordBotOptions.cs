using System.Globalization;
using SwedesClanTracker.Core;

namespace SwedesClanTracker.Worker;

public class DiscordBotOptions
{
    public bool Enabled { get; set; }
    public string Token { get; set; } = "";
    public ulong GuildId { get; set; }
    public ulong ChannelId { get; set; }
    public ulong PetHiscoresChannelId { get; set; }
    public ulong AdminRoleId { get; set; }
    // The people who sync Wise Old Man. Each has to take a changed Always Included list.
    // With 0, one press by an admin finishes the card.
    public ulong WomListRoleId { get; set; }
    public Dictionary<string, string> RankRoleIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // A disabled bot returns false without an error. Never bind or log inactive
    // credentials, or fill holes in a temporary setup from production settings.
    public static bool TryLoad(
        IConfiguration configuration, bool production, out DiscordBotOptions options, out string? error)
    {
        options = new();
        error = null;
        var section = configuration.GetSection(production ? "DiscordBot" : "TemporaryDiscordBot");
        if (section[nameof(Enabled)] is not { } rawEnabled) return false;
        if (!bool.TryParse(rawEnabled, out var enabled))
        {
            error = $"Set {section.Key}:Enabled to true or false.";
            return false;
        }
        if (!enabled) return false;

        var token = section[nameof(Token)];
        if (string.IsNullOrWhiteSpace(token) || token.Trim().Equals("CHANGE_ME", StringComparison.OrdinalIgnoreCase) ||
            token.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            error = $"Set {section.Key}:Token to a non-placeholder bot token on one line.";
            return false;
        }
        if (!TryReadId(section.GetSection(nameof(ChannelId)), out var channel) || channel == 0)
        {
            error = $"Set {section.Key}:ChannelId to a positive decimal ID.";
            return false;
        }
        // Production supports channel-only posting (no guild commands).
        if (!TryReadId(section.GetSection(nameof(GuildId)), out var guild) || (!production && guild == 0))
        {
            error = production
                ? "Set DiscordBot:GuildId to a decimal ID or 0 to skip guild commands."
                : "Set TemporaryDiscordBot:GuildId to a positive test guild ID.";
            return false;
        }
        if (!TryReadId(section.GetSection(nameof(AdminRoleId)), out var admin) ||
            !TryReadId(section.GetSection(nameof(PetHiscoresChannelId)), out var pets) ||
            !TryReadId(section.GetSection(nameof(WomListRoleId)), out var womList))
        {
            error = $"Use decimal IDs or 0 for {section.Key}:AdminRoleId, {section.Key}:PetHiscoresChannelId and {section.Key}:WomListRoleId.";
            return false;
        }

        if (!TryReadRankRoles(section.GetSection(nameof(RankRoleIds)), out var roles))
        {
            error = $"Use each assignable clan rank at most once in {section.Key}:RankRoleIds, " +
                    "with unique positive decimal role IDs. Omit the map if unused.";
            return false;
        }

        options = new DiscordBotOptions
        {
            Enabled = true,
            Token = token.Trim(),
            GuildId = guild,
            ChannelId = channel,
            PetHiscoresChannelId = pets,
            AdminRoleId = admin,
            WomListRoleId = womList,
            RankRoleIds = roles
        };
        return true;
    }

    private static bool TryReadRankRoles(IConfigurationSection map, out Dictionary<string, string> roles)
    {
        // Inspect every effective key: dictionary binding can silently skip
        // malformed children and lose evidence of a partially configured map.
        roles = new(StringComparer.OrdinalIgnoreCase);
        if (map.Value is not null) return false;

        var ids = new HashSet<ulong>();
        foreach (var entry in map.GetChildren())
        {
            var key = entry.Key.Trim();
            var rank = RankRules.AssignableClanRanks.FirstOrDefault(
                name => string.Equals(name, key, StringComparison.OrdinalIgnoreCase));
            if (rank is null || !TryReadId(entry, out var id) || id == 0 || !ids.Add(id) ||
                !roles.TryAdd(rank, id.ToString(CultureInfo.InvariantCulture)))
                return false;
        }
        return true;
    }

    private static bool TryReadId(IConfigurationSection field, out ulong id)
    {
        id = 0;
        if (field.GetChildren().Any()) return false;
        if (field.Value is not { } raw) return true;
        var digits = raw.AsSpan().Trim();
        return !digits.ContainsAnyExceptInRange('0', '9') &&
               ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }
}
