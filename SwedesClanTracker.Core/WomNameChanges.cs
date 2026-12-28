namespace SwedesClanTracker.Core;

/// <summary>One name change as Wise Old Man records it.</summary>
public sealed record WomNameChange(
    long Id, string OldName, string NewName, string Status, DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt)
{
    public bool IsApproved => string.Equals(Status, "approved", StringComparison.OrdinalIgnoreCase);
    public bool IsPending => string.Equals(Status, "pending", StringComparison.OrdinalIgnoreCase);
    public DateTimeOffset At => ResolvedAt ?? CreatedAt;
    // WOM also records capitalisation changes. Those are not a new identity.
    public bool ChangesName => !WomNameChanges.SameName(OldName, NewName);
}

/// <param name="Final">False only when the same submission is worth sending again later.</param>
public sealed record WomNameChangeSubmission(bool Accepted, bool Final, string Details);

public interface IWomNameChangeClient
{
    /// <summary>Newest first. WOM matches by prefix, so callers must compare whole names.</summary>
    Task<IReadOnlyList<WomNameChange>> FindNameChangesAsync(string username, CancellationToken ct);
    Task<WomNameChangeSubmission> SubmitNameChangeAsync(string oldName, string newName, CancellationToken ct);
}

public static class WomNameChanges
{
    // Wise Old Man treats spaces, hyphens and underscores in a name as equal.
    public static bool SameName(string? left, string? right) => UsernameRules.SameWomRoleSubject(left, right);

    /// <summary>The spelling used by a roster, or null when the name is not on it.</summary>
    public static string? FindName(IEnumerable<string> names, string? username) =>
        names.FirstOrDefault(name => SameName(name, username));

    /// <summary>
    /// The latest approved change that involves this exact name. It is a rename away
    /// from the name only when that name is its old side.
    /// </summary>
    public static WomNameChange? Latest(IEnumerable<WomNameChange> changes, string username) => changes
        .Where(x => x.IsApproved && x.ChangesName && (SameName(x.OldName, username) || SameName(x.NewName, username)))
        .OrderByDescending(x => x.At).ThenByDescending(x => x.Id).FirstOrDefault();

    /// <summary>
    /// Whether one account can have gone from the saved stats to the current ones.
    /// Progress only goes up and is limited by playing time. Rank is never evidence:
    /// some players hold a higher rank than their stats give.
    /// </summary>
    public static bool CanBeSameAccount(PlayerSnapshot saved, PlayerStatsDto current, DateTimeOffset now)
    {
        // Snapshots are stored when stats change, so the age covers a quiet period too.
        var hours = Math.Max(0, (now - saved.Timestamp).TotalHours);
        return current.TotalLevel >= saved.TotalLevel &&
            current.Collections >= saved.Collections - RenameMatchRules.MaxCollectionsDeltaWithStrongIdentity &&
            Gain(saved.Ehp, current.Ehp, RenameMatchRules.MaxEhpDelta) &&
            Gain(saved.Ehb, current.Ehb, RenameMatchRules.MaxEhbDeltaWithStrongIdentity);

        // Temple recalculates its rates, so allow a small drop as well.
        bool Gain(double before, double after, double tolerance) =>
            double.IsFinite(after) && after >= before - tolerance && after <= before + tolerance + hours;
    }
}
