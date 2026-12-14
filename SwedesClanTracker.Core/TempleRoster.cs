using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace SwedesClanTracker.Core;

public static class TempleRoster
{
    // Keep the historical default for discovery and existing review controls only.
    // Operator commands that already required explicit configuration must still do so.
    public const int DefaultGroupId = 449;

    public static int GetGroupId(IConfiguration? configuration, bool requireExplicit = false)
    {
        var raw = configuration?["TempleOsrs:GroupId"];
        if (raw is null) return requireExplicit ? 0 : DefaultGroupId;
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : 0;
    }
}
