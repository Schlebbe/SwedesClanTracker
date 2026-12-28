# Brassican rank policy

This document is the permanent policy reference for rank eligibility and
standing. The completed 2026-11-01 transition is retained separately in the
[migration archive](../tools/migrations/2026-11-01-brassican/README.md) for audit
and recovery; it is outside the normal application build and sync workflow.

## Canonical ranks

The canonical order, from lowest to highest, is:

`Brassican`, `Commander`, `Lieutenant`, `Captain`, `General`, `Colonel`,
`Brigadier`, `Admiral`, `Marshal`, `Beast`.

`Brassican` is an ordinary, assignable clan rank. It is the default and
fallback when no higher requirement matches. `Officer` and `Astral` are not
active ranks. Legacy database values are handled by the explicit transition
mapping; they are not silently reintroduced into the active policy.

[RankRules and RankEvaluator](../SwedesClanTracker.Core/Domain.cs) define
the active ladder and matching rules. Discord's `/rank-conditions`
formats the evaluator's descriptions, with a separate label for the default.
When changing the table, check both those descriptions and the
[boundary tests](../SwedesClanTracker.Core.Tests/RankRulesTests.cs). The
archived one-time mappings are not live rank rules.

## Eligibility rules

Every metric comparison is inclusive. A rank matches when **any** condition in
its row is true, and the evaluator returns the highest matching rank.

| Rank | Inclusive eligibility rule |
| --- | --- |
| Brassican | Default when no higher rank matches |
| Commander | Total level >= 2200 |
| Lieutenant | EHB >= 750 **OR** EHP >= 1000 |
| Captain | EHB >= 1000 **OR** EHP >= 1500 **OR** pets >= 10 **OR** collections >= 800 |
| General | EHB >= 1250 **OR** EHP >= 1750 **OR** pets >= 15 **OR** collections >= 900 |
| Colonel | EHB >= 1500 **OR** EHP >= 2000 **OR** pets >= 25 **OR** collections >= 1050 |
| Brigadier | EHB >= 2000 **OR** EHP >= 2500 **OR** pets >= 35 **OR** collections >= 1200 |
| Admiral | EHB >= 3000 **OR** EHP >= 4000 **OR** pets >= 45 **OR** collections >= 1350 |
| Marshal | EHB >= 4000 **OR** EHP >= 5000 **OR** pets >= 55 **OR** collections >= 1450 |
| Beast | EHB >= 5000 **OR** EHP >= 7000 **OR** pets >= 65 **OR** collections >= 1550 |

There is no total-level prerequisite for ranks above Commander. For example,
an account can qualify for Beast through EHB, EHP, pets, or collections even
when its total level is below 2200. Commander is simply one independent rule
in the same highest-match evaluation.

The evaluator starts at Brassican and walks the canonical order. This makes
the fallback deterministic and ensures that a mixed-stat snapshot receives
the highest rank it has earned rather than the first matching rank.

## Eligibility versus standing

On an accepted [player sync](../SwedesClanTracker.Core/SyncService.cs),
`EligibleRank` records what the evaluated stats qualify for. A rejected
contaminated sample leaves eligibility, stored pets and `LastSynced` intact.
Eligibility can also change outside a sync (see below). It is not a demotion
instruction or proof that someone currently holds the role.

`CurrentRank` is the stored standing. Sync may refresh `EligibleRank` and may
create a promotion candidate when eligibility is higher than the standing,
but it must not lower `CurrentRank` automatically. Existing standing above
current eligibility is grandfathered indefinitely until an operator performs
an explicit, separately reviewed change. A temporary stat drop is therefore
not an earned demotion.

[Approval](../SwedesClanTracker.Core/PromotionApprovalService.cs) checks
that the pending promotion still belongs to the active player, that its
starting and target ranks match the known standing and eligibility, and that
the target is higher. It re-evaluates the latest snapshot (timestamp, then
ID) with the current pet value, without changing that snapshot. An open
rename review involving the player can block approval.

Approval can update Wise Old Man (WOM) as well as local standing. A stored
clan rank **at or above** the target always remains a database-only approval
(for example an alt that holds a higher rank than its own stats earn): the
standing changes, WOM does not. It skips even the WOM
read unless a prior write for this member is unresolved. In that case the
fresh role must match the target exactly; if not, verify the roster and dismiss the
stale proposal before requesting a new one. A stored observation
(`WomRoleAtEvaluation`) is not permission to overwrite a live role. Any
approval that might write to WOM, including a retry or a candidate with an
unknown role, first checks a fresh roster.

- A fresh match or a higher clan rank needs no role write, whatever role
  the proposal stored. When WOM stays higher, an ignored mismatch remains
  ignored; without an ignore, the next sync opens a mismatch with the new
  standing. A known lower clan rank allows a
  promotion write. If the fresh role is `Member`, review the player and
  approve **individually** on the Discord card or through the single
  web approval endpoint. `approve-all` skips this player, leaves the proposal
  pending and reports a non-retryable item without sending a PUT.
- The fresh role controls this restriction, not the role on the proposal.
  For example, a proposal created for `Member` can proceed in bulk if WOM
  now shows a lower clan rank. The reverse requires individual approval.
  Neither action bypasses an unresolved write or a verified rank floor.
- An unavailable roster, absent member or protected role leaves the promotion
  pending. So does a higher rank while an earlier role write or verified
  observation for this member is unresolved. Ignoring a mismatch does not authorize a downgrade.
- The approval event records the role used for the decision. A fresh check
  and a role write are separate requests, not a conditional update. Neither
  verifies an in-game change or a Discord role.

### Interrupted WOM promotion writes

Before sending a role PUT, the tracker commits a `PROMOTION_WOM_WRITE_ATTEMPT`
on an independent connection while retaining the decision locks. An ordinary
success becomes the existing `WOM_ROLE_UPDATE_APPLIED` event when the local
approval commits. If the approval rolls back, the attempt survives. Its
`Acknowledged` outcome means WOM returned success, not that the local rank
changed. `Unknown` covers both a lost response and a stop before dispatch.
A known non-send or an explicit 4xx rejection (except 408) closes the attempt.

The 10-second approval budget covers the fresh read, intent and possible
PUT. A deadline opening or writing the independent journal is retryable
(HTTP 503, a failed item in `approve-all`, or feedback on the Discord card).
Before dispatch, a bounded lookup can mark only that request's exact nonce
and unchanged intent as `NotSent`, even if its INSERT committed before the
timeout. If cleanup fails, an open record still blocks replay. Once dispatch
is possible, a timeout cannot certify a non-send. Caller cancellation is
not a provider timeout and never approves the promotion.

When a write is unresolved, even a replacement card or changed target requires
a fresh check. A lower observation is **not** permission to repeat the PUT
or write a lesser rank. Only a write-capable proposal for a strictly higher
promotion can send a new PUT, and only once the fresh role reaches or exceeds
the outstanding target and the usual approval checks pass. An exact roster
match can update the current eligible standing without a PUT. It does not
prove who changed WOM or close another target's evidence.

Verify the member and role in WOM. If a higher rank is correct, an authorized
administrator can import it via **Set tracker to (rank)** on the current
mismatch card. Correct WOM separately only if appropriate.
Retry approval after verification, or dismiss an obsolete proposal. A renamed
or transferred original proposal must be replaced rather than resumed.
There is no background replay.

### Reconcile an orphaned WOM attempt

Use the existing **Admin** login cookie. This is a separate, read-only WOM
check, not a forced unlock. It also works after dismissal, replacement or
deletion of the proposal.

1. `GET /api/promotions/wom-attempts`. Check the attempted name, original
   player ID, current owner, transfer receipts and requested role in WOM.
   A null `reviewVersion` means the listed `blockedReason` must be resolved
   first. Never edit the journal or approve an unrelated card to clear it.
2. To confirm only that observation, send
   `POST /api/promotions/wom-attempts/{attemptId}/reconcile` with
   `Content-Type: application/json` and the selected row's version:

   ```json
   { "reviewVersion": "<reviewVersion from GET>", "confirmObservation": true }
   ```

The server rechecks the exact attempt and unique, active identity under lock.
It requires a fresh, unique entry for the **original** WOM name at the
requested clan rank or higher. A transfer needs a continuous merge-receipt
chain binding the attempt ID and both owners at every step. An unrelated
new name, old receipt listing only candidate IDs, competing rename, missing
member, lower role or protected role leaves the hold in place. On 409 check
the roster and reload the list. On 503 wait and retry the check. Do not
change a correct external role just to satisfy this check.

Success closes only that attempt, keeps its original actor and outcome,
and logs the verifier and observed rank separately. It sends **no PUT**
and changes neither standing nor proposal. Other open attempts still apply.
If standing trails the observation, the new reconciliation record stays
`OPEN` for ordinary promotions only: even replacement cards cannot act on
a later lower read. This restriction follows the canonical tracker owner
through a rename, not the name if another player later uses it. Each new
proposal still needs its own fresh check of the current identity. The
observation becomes `DONE` when standing catches up through approval or
import, or a separate authorized WOM role write succeeds. Normal fresh-read
rules then resume. Even after retirement the original candidate ID remains
bound to its exact original player, name, starting rank and target; dismiss
and replace a proposal whose identity or transition changed.
**Set WOM to (rank)** and `/wom-role-update` still require their own fresh
role checks; the observation is not authorization for those actions.

## WOM and legacy values

Rank comparisons trim names, replace underscores with spaces and ignore
case. Unknown names also sort at position zero, so `RankOrder` alone cannot
identify Brassican. Use `IsKnownClanRank` for admission and
`IsExactKnownClanRankMatch` for equality.

The following distinctions are intentional:

- `Member` is a Wise Old Man role, not an alias for `Brassican` or any other
  clan rank. It can be the **source** of an individual update, never a
  target or a rank to import into the tracker. If eligibility exceeds the
  current clan standing, sync can create a promotion for a WOM `Member`.
  Sync does not send the role update. The archived batch migration's
  direct role-update method still refuses to replace `Member`.
- Legacy WOM `Recruit` remains a protected/special role. It must not be
  treated as ordinary Brassican.
- Other nonblank, unrecognized WOM labels are special and excluded from
  routine promotion creation. Missing or blank role data is not a special
  role: a candidate may be created with `unknown_wom_role`, which must be
  resolved before approval.
- `Brassican` itself is not special. A Brassican player with a WOM `Member`
  role has a real mismatch unless the operator has ignored the alert.
  Ignoring a mismatch suppresses that alert, not the separate evaluation
  of earned promotions.

The normal role vocabulary and configuration keys contain only the canonical
assignable ranks. Historical `Recruit`, `Officer`, and `Astral` values may
still appear in retained records, restored backups, old cards, lifecycle
history, or audit exports. Compatibility code
for those records must remain narrow and must never make a retired value
assignable again.

The [Discord bot](../SwedesClanTracker.Worker/DiscordPromotionBotWorker.cs)
allows an admin to replace a current `Member` with a clan rank using
**Set WOM to (rank)** on the current mismatch card or the explicit
`/wom-role-update` command. The command also offers `Imp` as a **target**
from an existing clan rank only, never from `Member`. No role update can
overwrite a current `Imp`, other special role or unknown role.

Every write requires a fresh, unique roster entry and no ambiguous tracker
identity. A failed or cached read cannot authorize a write. A contradictory
role in a 2xx reply does not confirm the update; a promotion attempt stays
unresolved. The check and PUT are separate requests, so changes outside the
tracker or delayed WOM data can still race.

Both mismatch directions require the current version of the active review
and posted message. **Set WOM to (rank)** also checks the observed role still
matches the card, the tracker standing is assignable, and there is no
unresolved promotion attempt or competing rename. The same holds for
`/wom-role-update`: verify and reconcile unresolved promotions first. The
guard checks both sides of open rename reviews, including an untracked WOM
destination. For role writes only, WOM treats dashes, underscores and
whitespace as spaces, preserving consecutive spaces. **Set tracker to (rank)**
only imports an observed clan rank and can replace a legacy standing. Neither
action changes the in-game rank. Roster add/remove operations are separate.

## Pet counts and transfers: current behavior

Current eligibility, promotion approval and Discord's current pet displays use
the higher of `StoredPetCount` and `ManualPetOverride` (when set). A lower
override cannot hide pets already recorded from Temple. Clearing the override
restores the stored count; neither approval nor clearing rewrites history.

- Sync raises `StoredPetCount` only for a higher provider count. HTTP 402
  from the pets endpoint supplies no new value. The manual override wins
  while higher; an accepted sync clears it when the stored count catches up
  or already exceeds it.
- Discord `/set-pets` accepts a nonnegative count. With a prior snapshot it
  reevaluates eligibility immediately and saves a snapshot if stats differ,
  without advancing the provider refresh time. With no snapshot it only sets
  the override. The [legacy API](../SwedesClanTracker.Api/Controllers/TrackerController.cs)
  `POST /api/players/{id}/manual-pets` saves a nonnegative `count` (including
  zero) or clears the override with `{"count":null}`, without recalculating
  eligibility. An omitted `count` or a negative count returns HTTP 400 without
  changing the player.
- Approval rechecks the exact proposed rank from the latest accepted snapshot
  with the current effective pet count. A change to a different eligible rank
  still requires a new proposal.
- A [rename merge](../SwedesClanTracker.Core/MergeReviewService.cs) keeps
  the previous identity's standing, the greater stored count and the higher
  eligibility. A non-null override on the new identity replaces the old
  override. This transfers evidence, not a fresh provider calculation.

## Grandfathering and manual presentation

Standing protection continues during normal operation:

- sync never performs automatic rank downgrades;
- exclusions or missing evidence are not permission to change standing; and
- the actual game roster remains authoritative for in-game assignments.

Rank imagery is a separate presentation concern. Use the existing text or
generic presentation where an icon is unavailable. Images do not change rank
evaluation, role IDs, or stored standing.

## Invariants for future changes

Any future rank-policy change must preserve or explicitly review these
invariants:

1. the canonical order and all thresholds are covered by boundary tests;
2. every metric rule states whether it is an inclusive OR condition;
3. the highest matching rank wins, with Brassican as the deterministic default;
4. no total-level gate is added to higher ranks unless this policy is
   deliberately changed;
5. eligibility updates never silently lower current standing;
6. Member and legacy/special WOM values are not silently equated with
   Brassican; and
7. API contracts, database schema, stat sources, and sync cadence remain
   unchanged unless a separate change is approved.
