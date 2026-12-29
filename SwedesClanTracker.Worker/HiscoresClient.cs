using System.Globalization;
using System.Net;

namespace SwedesClanTracker.Worker;

public enum HiscoreStatus { Found, NotFound, Unavailable, Refused }

public sealed record HiscoreXp(HiscoreStatus Status, long Xp = 0);

public interface IHiscoresClient
{
    Task<HiscoreXp> GetOverallXpAsync(string username, CancellationToken ct);
}

// The official hiscores show the XP a player had when they last logged out.
public sealed class HiscoresClient(HttpClient httpClient) : IHiscoresClient
{
    public async Task<HiscoreXp> GetOverallXpAsync(string username, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://secure.runescape.com/m=hiscore_oldschool/index_lite.ws?player={Uri.EscapeDataString(username.Replace('_', ' '))}");
            request.Headers.UserAgent.ParseAdd("clan-tool/1.0");
            using var response = await httpClient.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) return new(HiscoreStatus.NotFound);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden) return new(HiscoreStatus.Refused);
            if (!response.IsSuccessStatusCode) return new(HiscoreStatus.Unavailable);

            // "rank,level,xp" for the total level comes first, with -1 for too little to be
            // ranked. Anything else is an error page.
            var overall = (await response.Content.ReadAsStringAsync(ct)).Split('\n')[0].Split(',');
            return overall.Length == 3 && long.TryParse(overall[2].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var xp)
                ? new(HiscoreStatus.Found, Math.Max(0, xp)) : new(HiscoreStatus.Unavailable);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return new(HiscoreStatus.Unavailable);
        }
    }
}
