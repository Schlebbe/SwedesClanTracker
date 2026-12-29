# Review actions: freshness contract

The console remains read-only. For authenticated clients that use the existing
`/api/review` write routes, keep the version **from the decision the operator
actually saw**. Never fetch a fresh version just to retry an old confirmation.

* `GET /api/review/queue` includes `reviewVersion`, `templeRequiredId`,
  `womRequiredId` and `mergeRequiredId`. `GET /api/review/players/{id}/version`
  supplies identity, status and version for explicit selections outside the queue.
* Append `?reviewVersion=<value>` to `POST /api/review/players/{id}/` routes
  `status`, `temple-missing/add`, `temple-missing/remove-db`, `merge/confirm`,
  `merge/reassign`, `merge/abort`, `merge/manual` and `requeue-discord-card`.
  `status` requires one explicit player status, e.g. `{"status":"ACTIVE"}`.
  Missing, null, combined or undefined statuses return **400 Bad Request**.
  Defined numeric values remain accepted.
* For `merge/reassign`, include both `previousUsername` and the selected player's
  `previousVersion` from when that option was shown. A suggestion or a
  picker selection must be missing or confirmed removed, even on a refreshed
  card. Only the deliberate typed overrides (web manual or Discord manual
  previous name) can select an active identity.
* `merge/manual` still takes a deliberate, freshly typed `previousUsername`.
  Even for an active subject with no open merge, first display the name, status
  and `reviewVersion` returned by the player version endpoint above. Neither
  identity can be taken from another review.
* A stale or missing version returns **409 Conflict**. Reopen the current case,
  check both identities, and make a new decision. A null queue version means the
  evidence is incomplete or conflicting. Let the next successful roster sync
  repair a missing companion. Persistent mismatched names/IDs or conflicting
  open rows require operator investigation; refreshing cannot reconcile them.
  Byte-identical duplicate merge companions are presented once, with every row
  ID included in the version.

Discord buttons, pickers and modals carry the same case version. Legacy controls
cannot mutate a player. Wait for the worker's next successful scan, then reopen
the current card and any selection dialog. The scan updates legacy or changed
merge and Temple rename controls in place, or posts a replacement if the message
is missing.

## Renames

1. A tracked name leaves a roster. The cached roster read that every scan
   already uses shows this, so nothing polls Wise Old Man (WOM) for renames.
2. The worker asks WOM what became of that name: at once, then after about
   10 minutes, 1 hour, 6 hours and daily, seven times in all. It asks about at
   most two players per scan, not at all if more than 15 names vanish together,
   and stops for every request while WOM rate limits.
   When WOM has a new name, it is asked once more about that name, because the player may
   have changed again and somebody in the clan may have the name in between now.
   A free name can be taken by somebody else. WOM records which account changed name,
   so their changes are not mixed up with ours. If they join the clan under the old
   name before Temple is updated, the rename stays open: WOM then has both names,
   which one account cannot.
3. If WOM has an approved record, the card says so and asks for the Temple
   update. Otherwise the card is a guess from rank, timing or stats. It says
   that, and it is replaced when a WOM record arrives.
4. An admin changes the name on Temple and presses the button. The worker then
   reads Temple: the new name must be there, the old one gone, and the stats must
   fit the saved ones. If not, nothing is saved, the reply tags whoever pressed,
   and the card shows what was wrong. If Temple does not answer, only the
   person who pressed is told.
   Nothing is merged while the new name still belongs to another player the tracker
   already knew. That player has probably changed name too, and the card says to
   finish theirs first.
5. The players are merged without a merge card. Rank is not compared or
   recalculated, and WOM is not changed. If the merge cannot be saved, an
   ordinary merge card follows.

If WOM has the record, the worker also finishes by itself once Temple is updated.
A guess always needs the button. When someone confirms a guess, the name change
is submitted to WOM after the Temple check, with only the two names. This needs
`WiseOldMan:VerificationCode`, so a development setup never submits, not even what a
copied database has waiting.

A finished rename is not suggested in reverse for an hour, because rosters lag.
A WOM record of the change back is used at once. Declining a WOM record stops
that record from being suggested again.

If the new name leaves the rosters too, WOM is asked again after 10 minutes, 6 hours
and a day. A later name replaces the card. Without one the player has left: the rename
card closes and the ordinary missing card follows. That card shows the name WOM has
for them, and has no button for adding the old name back. A press on an older button is refused.

### The plugin's Always Included list

Clan players outside the in-game clan are `Member` on WOM and stay there only
because the people who sync list them in the plugin. When one is renamed, the bot
posts a card with the new list. It names everyone who has the
`DiscordBot:WomListRoleId` role right now, with **updated** or **not yet** next to
each name. Those who still have to do it are notified when the card is posted: Discord
ignores tags inside a card, so the bot tags them above it and removes that line at
once. Only they can press
**I've updated my list**; the admin role is not needed. The card follows the role
when someone joins or leaves it, and finishes when all of them have pressed.
Another rename while the card waits replaces it with one newer list that everyone
has to take. Right after a restart the card waits, for ten minutes at most, until Discord
has loaded everyone in the role. If that newer list is the same, because WOM's roster showed the name
before the rename was known, the rename is only added to the card and every press
still counts. If someone on the list leaves WOM while the card waits, a newer card
says so and leaves them out. If the role is `0`, unknown or empty, one press by an admin is enough.

The bot also remembers who belongs on the list. When one of them is gone from WOM and
an admin has removed them with the missing card, it posts the list without them. It
waits for that decision because a name also disappears when somebody syncs a list that
never had it.

`/outside <players>` marks someone as an outside player, and the bot then posts the list
with them on it. Use it right after `/add`; if the tracker doesn't know the player yet,
the request waits for up to a day. Pressing **Ignore** on a rank mismatch card while WOM
shows `Member` does the same, except while a promotion waits for that player. The
`Member` role alone is not enough: `/add` starts everybody as `Member`, and an approved
promotion or an in-game sync gives them a rank later. Until someone is marked they are
not on the posted list either. The first scan only records who is already there and
announces nobody.

`/outside-list` shows the current list, ready to copy. Only admins can use it, but everyone in
the channel sees the reply until it is deleted after the usual delay. It is the same list as on
the cards, and says so if someone marked with `/outside` isn't on it yet or
if a name on it isn't on WOM right now.

`/plugin-check` lists members whose XP never reaches WOM. WOM can only follow a rename by itself
when the player's RuneLite reports to it (XP Updater with Wise Old Man ticked), so it helps to know
who doesn't. The check compares the official hiscores with the group export that the bot already
reads, so it costs WOM nothing. It looks up only members without a WOM update for a week, one a
second, and lists those with over 10,000 XP missing. It runs in the background for a few minutes and
stops if the hiscores refuse or keep failing. A complete result is reused for three hours. It is a
list of people to ask and not proof: playing on mobile, or not restarting RuneLite after a rename,
looks the same. **Update all** on WOM fills in the missing XP and makes everyone look active, so
the list warns when many members were updated at once this week. Run the check before pressing it.
Unlike other replies the list doesn't delete itself. It stays until an admin deletes it or runs
`/clear`, which leaves every other bot message alone, also the one that says a check is running.

The mark is the open `WOM_RANK_MISMATCH_IGNORED` row with `Outside` set. While it holds,
approving a promotion updates only the database and leaves WOM alone. It clears by itself
when WOM shows a clan rank, because an in-game sync gives everybody in the clan theirs;
from then on promotions update WOM too. A rank that WOM already showed when the player
was marked doesn't clear it, since that is there until the next sync. `/unignore` clears
the mark by hand.

If the old name returns and the new one disappears, someone synced with an old
list. The bot says so, in one warning for all the names that sync brought back, and holds
back the missing and WOM-only cards for that player until the list is right. If such a card
was already there, its buttons do nothing. The list in the warning is kept up to date.

### When cards go away

A card that waits for someone stays, and is posted again if it is deleted by hand.
A finished, declined or replaced card loses its buttons, says what happened, and is
deleted after the usual delay (`Tracker:DiscordDeleteDelayMinutes`, 5 by default).
The same goes for a rename card that something else has settled, for the old-list
warning once WOM is right again, and for the reply to an unfinished Temple update.

### Guesses

Guesses from ranks use a six-hour window; existing valid pending reviews can
still be refreshed after it expires. Expired evidence releases only its
unconfirmed reservation.

A WOM-only **Member** is not a rank match. The worker can suggest a Temple
name change if a single old WOM disappearance and single WOM-only Member
arrived in the same roster pass, without competing recent evidence. The new
name must have Temple stats close to the old snapshot, supporting the exact
old non-default rank. Pets are queried only when needed; no override transfers.
The suggestion still requires an admin to verify identity. It does not import a
rank or merge players on detection.

A healthy roster pass with the bot configured yields to queued manual requests
and records a `WOM_MEMBER_RENAME_PROBE` receipt before querying Temple. Each
WOM-only event gets at most one probe even across restarts. A crash, timeout,
missing data or failed check leaves normal reviews available, not an automatic
retry. Each probe may issue at most one stats request and one pets request, with
no HTTP retries; failed stats never trigger pets. The regular worker charges
those attempts to its usual pacing before resuming the queue. Pets are skipped
if a manual request arrives between calls. Discord scans and button validation
never repeat the probe.
A merge suggestion for someone else, a changed identity or a new missing episode
blocks a guess for investigation. A suggestion for the same two names does not:
the rename card finishes it. Posting a merge card cannot complete a confirmed
rename in place of live verification.

## Recovering review cards

An admin can run `/requeue-review-card player:<name>` in the configured guild.
The check and its response are private. It covers Temple/WOM missing, rename,
WOM-only (use the WOM **subject**, not its tracker storage row) and WOM rank
mismatch cards. A live card in the configured channel is refreshed in place
on the next eligible scan. Automatic replacement requires `UnknownMessage`
or a successful deletion of that exact channel/message. Discord.Net can also
return null for a missing message, but this alone cannot distinguish other
404s. A timeout or conflicting identity is not proof of deletion. Retry the
check or use the web review where available. If the current channel is
inaccessible, restore read/history, send and embed access or configure a
working channel.

For an old channel that is still live, forbidden or gone, or an unconfirmed
null lookup, the check offers a private `replace` code. Rerun the same command
with that code to explicitly retire **one** original receipt. The code binds
the case, receipt and destination and is omitted from the saved command options.
The old message may stay visible; its controls no longer work after replacement.
A closed missing/rank episode blocking a later case must belong to the same
verified player. WOM-only posts follow the subject and requirement ID even
when roster sync moves their storage row. Aborting a replacement inline
rename posts a fresh pending promotion instead of restoring the retired message.
A new message starts without controls. It must be readable in the configured
channel before registration. The next eligible scan checks that destination
and the current case again before adding controls. If the channel changes
again before activation, run the command again for the new destination.
A lost Discord response or failed database commit can leave an inert placeholder.
Check again before retrying. Refresh open missing/rename reviews (including
web forms): replacement rotates the affected case version, not its evidence.

Earlier queued requests and web requeues apply only to the same case and exact
post IDs and payloads at request time. The worker retries only unresolved cards,
checking the original again before deletion. A completed sibling is not retried.
After three unsuccessful passes the request fails; use the Discord check above.
Changed or resolved cases are not retried.
Old cleanup jobs without an exact matching requirement and version do not edit
a card or close any review. No startup migration or historical data rewrite is
required.

Versions are change detectors, not credentials. Auth and Discord role checks
still apply. PostgreSQL locks the selected players and their open review rows
while API/Discord decisions run. A competing decision re-reads the case after
waiting. Decisions also recheck the evidence after provider calls: an inserted
requirement can invalidate the decision even while existing rows are locked.
A merge rechecks both identities after loading history and closes only the
reviewed decision IDs. Lifecycle events have no player foreign key, so row
locks cannot prevent a separate writer from inserting a row after the last check.
External writes are not part of the database transaction: a later
failure cannot undo an already accepted Temple or WOM request.

A merge checks the previous name against a fresh WOM roster. Only a current
`Member` role triggers automatic removal. An absent name needs no removal;
other roles are left to the operator. If the roster is unavailable or removal
cannot be confirmed, the rename is not saved. Check the roster before retrying.
A retry checks again, so a deletion that succeeded before a local rollback is
not repeated if the name is already absent.

A successful merge (including manual reassignment) retires the earlier Discord
promotion cards for both identities immediately, even before Discord cleanup.
The next scan posts fresh controls for remaining pending candidates. New posts
bind the tracker ID and displayed name; older receipts cannot cross a completed
merge. Aborting a review does not transfer either identity or invalidate an
otherwise current promotion. This changes neither eligibility nor sync policy.

## Delayed Discord rank controls

A promotion's Discord role confirmation is separate from the approval. It binds
the latest approval, active tracker identity, original public post, role mapping
and selected member. Only a unique exact match to the current tracker name
(ignoring case, outer whitespace and underscores versus spaces) can be offered
directly. Previous names and near or ambiguous matches are hints only.
**Choose any Discord user** lets an officer verify a different current human
guild member. Each accepted choice, even picking the same person twice,
invalidates earlier confirmations and pickers. A background edit overtaken
by another choice or confirmation is retried using the latest receipt.

The card checks the role map and previous-role policy both before offering
**Set** and at confirmation. An incompatible account does not consume the
action: choose another account. An already-correct rank needs no rank write.
Old controls or unbound receipts require a fresh `/discord-rank-review-post`
or an explicit `/discord-rank-set`.

Audit **Accept** and **Manual rank** recheck the active tracker identity, exact
member, rank, ignore state and the complete rank-to-role map. The menu can
deliberately choose a different rank on a current card. The standalone `/discord-rank-set`
remains a direct officer override, independent of tracker standing. An add is
attempted before any removal. Discord and the database are not transactional:
if a write or acknowledgement fails, verify the member's roles before retrying.
A fresh check reads the selected member directly; ambiguity checks use the
gateway roster and fail closed if the guild cache reports incomplete membership.

## Missing-member outcomes

For `temple-missing/add` and `temple-missing/remove-db`, use the **tracker
result** and **provider evidence** separately. The existing `player` and `action`
success fields are unchanged. `added_to_temple_and_wom` and
`removed_from_wom_and_tombstoned` are legacy operation identifiers, **not**
claims that both providers were contacted or that a roster changed.

- `trackerResult`: `ACTIVE` or `REMOVED_CONFIRMED` on success; `NOT_APPLIED` when
  this decision wasn't saved. `message` summarizes the evidence for display.
- `providers.temple` and `providers.wom` each report `request`: `NotRequested`,
  `SkippedUnconfigured`, `Accepted` (HTTP 2xx), `Failed` (other HTTP response)
  or `Unknown` (no reliable response). `httpStatus` is null without a response.
- `membership`: `NotChecked`, `Present`, `Absent` or `Unknown` (roster check
  inconclusive). A roster confirms state, not whether this request caused it.
  For example, a failed WOM deletion can still be followed by confirmed absence.

After a provider attempt, HTTP 400 (provider condition not met), 409 (review
changed) and 502 (write outcome unknown) return this evidence as JSON. Earlier
validation and stale-version errors retain their prior responses. Check the
rosters before retrying: a rejected local decision can follow a successful
external write. No automatic replay is performed.

A missing-card removal first checks the provider that reported the absence.
A Temple-missing review (web or Discord) needs a fresh, complete Temple roster
without the player before deleting from WOM or saving a tombstone. A WOM-missing
Discord review needs a fresh WOM absence before removing from Temple. An
unavailable or malformed roster is not an empty one. If the member has returned
or absence is unconfirmed, no removal is attempted and the review stays open
(web: **409**, `NOT_APPLIED`). Refresh the review after the next scan. The
origin check is recorded as membership evidence, not as a write request.
An ambiguous WOM identity (including dash, underscore or whitespace aliases),
a busy decision lock, or a new Temple sighting during a Temple absence check
also blocks removal. The roster check and external write are separate requests:
database locks cannot prevent an upstream change between them.

The worker also rechecks the exact episode under lock before automatically
reactivating a returned member or repairing a missing card. Neither a newer
episode nor an intervening operator decision can be resolved by that old check.

The existing rules differ by origin. Web add accepts a Temple 2xx without
checking its roster, stops on Temple failure, and skips unconfigured WOM writes.
Discord may attempt WOM even after Temple failure and requires a fresh Temple
membership check for a successful add. A Discord WOM reinstatement still needs
acceptance or observed membership. Removing a Temple-missing member can record
a tracker tombstone with WOM writes skipped; removing a WOM-missing member via
Discord checks Temple absence. The existing applied events include `Providers`;
Discord responses distinguish request outcomes from observations.
