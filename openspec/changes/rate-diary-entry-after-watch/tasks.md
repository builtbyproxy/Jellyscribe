## 1. Rate the recent diary entry

- [x] 1.1 `ILetterboxdService.RateDiaryEntriesAsync`, default returns 0 (website session); `LetterboxdApiClient` implementation: entries on the date with no rating or the previous pushed value, `PATCH /log-entry/{id}` with only `rating`, second read after `EntryReadRetryDelay`, refused or failed update throws; `LogEntrySummary` carries the entry's rating
- [x] 1.2 Tests in `ApiClientRateDiaryEntryTests`: unrated entry gets only the rating, review kept, previous value followed, Letterboxd-set rating left alone, same value sends nothing, second read finds a lagging entry, no entry sends nothing, refused and failed updates throw, website session updates nothing
- [x] 1.3 `RatingSyncHandler`: after a successful push, rate the entry of the watch this server logged for that account within `DiaryEntryWindow` (2 days), passing the previous pushed value; a failure is a warning only
- [x] 1.4 Tests in `RatingSyncHandlerTests`: today's and yesterday's watch rated, changed rating passes the previous value, older watch, no watch and another account's watch rate the film only, a failed entry rating keeps the push and records no failure
- [x] 1.5 Review follow-ups (2026-12-28): both export paths record a rating carried by the diary log in `RatingPushStore` (`PlaybackHandlerEarlyExitTests`, `LetterboxdSyncRunnerTests`), the `Rated` row is recorded before the entry is rated, the design names the shared-account and no-retry risks, and the spec scenarios cover both

## 2. Verification

- [x] 2.1 Full unit suite (`Category!=Integration`): 1672 passed, 0 failed (2026-12-29, after the second review round)
- [ ] 2.2 The live suite passes on the PR (`integration.yml`). Outstanding: a fork PR gets no secrets, so the live suite skips here, and it has no test of the rating-only `PATCH /log-entry/{id}`. A manual check on a real account is reported in the PR conversation.

## 3. Release plumbing

- [x] 3.1 Bump `AssemblyVersion`/`FileVersion` (patch) in `Directory.Build.props` and `LetterboxdSync/LetterboxdSync.csproj`
- [x] 3.2 `site/src/data/release-notes.ts` entry
- [x] 3.3 PR with a `fix:` title and a `## Release notes` paragraph (#225, body filled 2026-12-28)
