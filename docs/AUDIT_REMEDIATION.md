# SwedesClanTracker audit remediation

Audit reference: `3f8c642`. Remediation branch: `audit/remediation`, based on `5a54a30`. The table accounts for all 63 entries in the original audit. An addressed item may be a verified fix, an added regression test, or a documentation correction, depending on the original finding.

| Disposition | Count | Audit IDs |
| --- | ---: | --- |
| Addressed by earlier changes | 3 | ST-01, ST-06, ST-07 |
| Addressed on this local branch | 41 | ST-02, ST-03, ST-04, ST-05, ST-08, ST-09, ST-10, ST-12, ST-14, ST-16, ST-17, ST-18, ST-19, ST-22, ST-23, ST-24, ST-25, ST-26, ST-27, ST-28, ST-29, ST-30, ST-31, ST-32, ST-33, ST-36, ST-38, ST-40, ST-44, ST-45, ST-46, ST-48, ST-50, ST-51, ST-52, ST-53, ST-55, ST-56, ST-57, ST-58, ST-61 |
| Improved or investigated, still open | 7 | ST-13, ST-15, ST-20, ST-21, ST-47, ST-49, ST-54 |
| Remaining implementation backlog | 5 | ST-35, ST-41, ST-42, ST-62, ST-63 |
| Needs environment evidence | 1 | ST-60 |
| Policy decided and implemented on this branch | 2 | ST-11, ST-59 |
| Retained or deferred deliberately | 4 | ST-34, ST-37, ST-39, ST-43 |

## What changed

- **Discovery and reviews:** Player discovery and its history save together. Manual refresh requests survive interrupted processing. Rename and review decisions use current case evidence, with separate tests for stale controls, delayed discovery and concurrent PostgreSQL operations.
- **Provider and Discord actions:** Invalid or stale roster data no longer counts as absence. Merge cleanup and promotion writes check fresh WOM evidence. Delayed Discord rank controls revalidate the current case, identity and role map. Review cards retry unknown delivery and show recorded outcomes separately from requested actions.
- **Console:** Overview and its status bar share one poll. Expired sessions clear earlier data, failed sign-out is visible, activity filters include the whole local calendar day, and activity links follow the subject rather than an unrelated storage owner.
- **Operations:** Deploy, backup and staging scripts report intermediate failures. Discord is off by default without explicit configuration; development settings are isolated. Known development markers are checked before frontend artifacts are published or reused.

## Decisions recorded 2026-12-14

- **ST-11 / ST-59 (decided):** Discord rank audits, including summaries and CSVs, are restricted to the configured Discord admin role. Only the admin who runs the command sees its output.
- **Pet overrides:** Use the higher of the manual override and the last accepted Temple count for display and eligibility. Keep the override until it is manually cleared or an accepted Temple sync reaches or exceeds it. Missing or unusable provider data does not clear it.

## Where to go next

- **ST-21 / ST-15:** Fresh Discord sends now recheck the candidate and exact owner after acknowledgement. Stale cards cannot approve, dismiss, or open a rename. Existing-card edits, a database failure after acknowledgement, and post-merge eligibility remain open. External writes and database commits are separate. Continue with a durable record of intent and outcome rather than blind replay. Do not select post-merge promotion eligibility policy as part of the posting fix.
- **ST-13 / ST-20 / ST-47 / ST-49:** Keep provider requirements, event provenance, query performance and historical diagnostic data separate from the corrections already made. ST-13 now reports tracker and provider results truthfully; it does not unify the legacy HTTP and Discord policies. Post-attempt HTTP 400/409 bodies are now JSON and 502 explicitly represents an unknown provider write. Success operation IDs are unchanged.
- **ST-54 / ST-60:** Runtime and staging validate Discord rank mappings; API sample-auth placeholder handling and actual TLS/proxy configuration still need verification. Before a release, verify explicit production Discord settings and legacy client expectations. No live environment was checked here.
- The other backlog is transport/pacing consolidation (ST-35/62), an isolated tooling upgrade (ST-41), moving Worker-facing tests after the behavior stabilizes (ST-42), and shutdown/acknowledgment handling (ST-63). Legacy endpoints, public Core interface members and historical cutover tools remain available.

## Verification

Code checkpoint: `30f72669e580f8712235f9ddd8125d3e5d98947a`.
**884 .NET tests passed with no skips**, including real loopback Kestrel cookie/session coverage and disposable migrated PostgreSQL tests. **42 frontend tests**, lint, Release frontend build and the bundle guard passed. Synthetic Node, Bash and PowerShell 7 script suites passed; the final Windows service follow-up was parsed on 5.1, but its local execution policy prevented rerunning those mocks on 5.1. The checks used synthetic data and fake services. No audit changes were pushed, merged into main, deployed, or run against production.
