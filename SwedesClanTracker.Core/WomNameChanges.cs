namespace SwedesClanTracker.Core;

/// <summary>One name change as Wise Old Man records it.</summary>
public sealed record WomNameChange(
    long Id, string OldName, string NewName, string Status, DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt)
{
    // The account that changed name. A free name can be taken by somebody else.
    public long PlayerId { get; init; }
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
    /// Approved changes away from this exact name, newest first. A change that the same
    /// account has undone is left out. A free name can be taken by somebody else, and
    /// their change to it says nothing about the account that left it.
    /// </summary>
    public static IEnumerable<WomNameChange> Away(IReadOnlyCollection<WomNameChange> changes, string username) =>
        Real(changes).Where(x => SameName(x.OldName, username) && !Real(changes).Any(later =>
            SameName(later.NewName, username) && SameAccount(later, x) && (later.At, later.Id).CompareTo((x.At, x.Id)) > 0));

    /// <summary>The latest approved change to this exact name, by whoever has it now.</summary>
    public static WomNameChange? Into(IReadOnlyCollection<WomNameChange> changes, string username) =>
        Real(changes).FirstOrDefault(x => SameName(x.NewName, username));

    /// <summary>
    /// Whether the account that went from the first name to the second has the first one
    /// back. WOM may have missed the first change, so the names count as well as the account.
    /// A record from before that change is how the account got the name in the first place.
    /// </summary>
    public static bool ChangedBack(IReadOnlyCollection<WomNameChange> changes, string first, string second, DateTimeOffset since = default) =>
        Into(changes, first) is { } back && back.At >= since && !Away(changes, first).Any(x => SameAccount(x, back)) &&
        (SameName(back.OldName, second) || Real(changes).Any(x => SameName(x.OldName, first) && SameAccount(x, back)));

    // Without both IDs nothing shows that they differ.
    public static bool SameAccount(WomNameChange left, WomNameChange right) =>
        left.PlayerId == right.PlayerId || left.PlayerId == 0 || right.PlayerId == 0;

    private static IOrderedEnumerable<WomNameChange> Real(IEnumerable<WomNameChange> changes) => changes
        .Where(x => x.IsApproved && x.ChangesName).OrderByDescending(x => x.At).ThenByDescending(x => x.Id);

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
