using System.Text.Json;

namespace SwedesClanTracker.Core;

public static class PriorityUpdateRequest
{
    public const string EventType = "PRIORITY_UPDATE_REQUEST";
    private const int FailureLimit = 3;
    private const string CountField = "FailedAttempts";

    // Only completed player lookups spend a turn. In particular, CreatedAt
    // (possibly unset on a legacy row) is not evidence that a job ever ran.
    private static int Failures(string metadata) =>
        LifecycleMetadataMatcher.TryGetIntProperty(metadata, CountField, out var count) &&
        count is > 0 and < FailureLimit ? count : 0;

    public static bool IsRetry(LifecycleEvent request) => Failures(request.MetadataJson) > 0;

    internal static void RecordFailure(LifecycleEvent request, string reason)
    {
        var failures = Failures(request.MetadataJson) + 1;
        Dictionary<string, JsonElement> metadata;
        try
        {
            metadata = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(request.MetadataJson) ?? [];
        }
        catch (JsonException)
        {
            // Legacy non-object payloads must not keep an OPEN row retrying
            // indefinitely or copy untrusted raw text into activity details.
            metadata = [];
        }
        metadata[CountField] = JsonSerializer.SerializeToElement(failures);
        metadata["LastFailure"] = JsonSerializer.SerializeToElement(reason);
        if (failures == FailureLimit)
        {
            request.Status = "FAILED";
            metadata["Outcome"] = JsonSerializer.SerializeToElement("Failed");
        }
        request.MetadataJson = JsonUtil.Serialize(metadata);
    }
}
