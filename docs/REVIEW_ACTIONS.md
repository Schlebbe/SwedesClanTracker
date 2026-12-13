# Review actions: freshness contract

The console remains read-only. For authenticated clients that use the existing
`/api/review` write routes, keep the version **from the decision the operator
actually saw**. Never fetch a fresh version just to retry an old confirmation.

* `GET /api/review/queue` includes `reviewVersion`, `templeRequiredId`,
  `womRequiredId` and `mergeRequiredId`. `GET /api/review/players/{id}/version`
  supplies identity, status and version for explicit selections outside the queue.
* Append `?reviewVersion=<value>` to `POST /api/review/players/{id}/` routes
  `status`, `temple-missing/add`, `temple-missing/remove-db`, `merge/confirm`,
  `merge/reassign` and `merge/abort`. Existing request bodies are unchanged except
  `merge/reassign`: include both `previousUsername` and the selected player's
  `previousVersion` from when that option was shown.
* `merge/manual` is a deliberate, freshly typed previous name. It still accepts
  `previousUsername` alone outside an existing merge. An open merge also requires
  its displayed `reviewVersion`. Neither identity can be taken from another review.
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
merge controls in place, or posts a replacement if the message is missing.
Old cleanup jobs without an exact matching requirement and version do not edit
a card or close any review. No startup migration or historical data rewrite is
required.

Versions are change detectors, not credentials. Auth and Discord role checks
still apply. PostgreSQL locks the selected players and their open review rows
while API/Discord decisions run. A competing decision re-reads the case after
waiting. External writes are not part of the database transaction: a later
failure cannot undo an already accepted Temple or WOM request. Existing
provider verification and retry behavior still applies.
