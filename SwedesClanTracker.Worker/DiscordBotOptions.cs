using System.Globalization;

namespace SwedesClanTracker.Worker;

public class DiscordBotOptions
{
    public bool Enabled { get; set; }
    public string Token { get; set; } = "";
    public ulong GuildId { get; set; }
    public ulong ChannelId { get; set; }
    public ulong PetHiscoresChannelId { get; set; }
    public ulong AdminRoleId { get; set; }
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
        if (!TryReadId(section, nameof(ChannelId), out var channel) || channel == 0)
        {
            error = $"Set {section.Key}:ChannelId to a positive decimal ID.";
            return false;
        }
        // Production supports channel-only posting (no guild commands).
        if (!TryReadId(section, nameof(GuildId), out var guild) || (!production && guild == 0))
        {
            error = production
                ? "Set DiscordBot:GuildId to a decimal ID or 0 to skip guild commands."
                : "Set TemporaryDiscordBot:GuildId to a positive test guild ID.";
            return false;
        }
        if (!TryReadId(section, nameof(AdminRoleId), out var admin) ||
            !TryReadId(section, nameof(PetHiscoresChannelId), out var pets))
        {
            error = $"Use decimal IDs or 0 for {section.Key}:AdminRoleId and {section.Key}:PetHiscoresChannelId.";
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
            RankRoleIds = section.GetSection(nameof(RankRoleIds)).Get<Dictionary<string, string>>() ??
                new(StringComparer.OrdinalIgnoreCase)
        };
        return true;
    }

    private static bool TryReadId(IConfiguration section, string key, out ulong id)
    {
        id = 0;
        var field = section.GetSection(key);
        return !field.GetChildren().Any() &&
               (field.Value is null || ulong.TryParse(field.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out id));
    }
}
