using System.Text.Json.Serialization;

namespace SwedesClanTracker.Core;

[JsonConverter(typeof(JsonStringEnumConverter<MissingWrite>))]
public enum MissingWrite { NotRequested, SkippedUnconfigured, Accepted, Failed, Unknown }

[JsonConverter(typeof(JsonStringEnumConverter<MissingMembership>))]
public enum MissingMembership { NotChecked, Present, Absent, Unknown }

// A successful write response and a fresh observation are different evidence.
// Neither a failed request nor the desired roster state proves what caused it.
public sealed record MissingProviderOutcome(
    MissingWrite Request, int? HttpStatus = null, MissingMembership Membership = MissingMembership.NotChecked)
{
    public static MissingProviderOutcome From(HttpResponseMessage response) =>
        new(response.IsSuccessStatusCode ? MissingWrite.Accepted : MissingWrite.Failed, (int)response.StatusCode);

    public MissingProviderOutcome WithMembership(bool? present) => this with
    {
        Membership = present switch
        {
            true => MissingMembership.Present,
            false => MissingMembership.Absent,
            null => MissingMembership.Unknown
        }
    };

    internal string Describe()
    {
        var request = Request switch
        {
            MissingWrite.NotRequested => "not requested",
            MissingWrite.SkippedUnconfigured => "skipped (not configured)",
            MissingWrite.Accepted => "request accepted",
            MissingWrite.Failed => $"request failed (HTTP {HttpStatus})",
            _ => "request outcome unknown"
        };
        return request + (Membership switch
        {
            MissingMembership.Present => "; roster confirms membership",
            MissingMembership.Absent => "; roster confirms absence",
            MissingMembership.Unknown => "; membership could not be verified",
            _ => "; membership not checked"
        });
    }
}

// One instance per decision. Each adapter retains its own completion rules.
public sealed class MissingProviderOutcomes
{
    public MissingProviderOutcome Temple { get; set; } = new(MissingWrite.NotRequested);
    public MissingProviderOutcome Wom { get; set; } = new(MissingWrite.NotRequested);

    public string Describe() => $"Temple: {Temple.Describe()}. Wise Old Man: {Wom.Describe()}.";
}
