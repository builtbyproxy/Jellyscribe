## 1. Confirm the Serializd requests (before any production code)

- [ ] 1.1 With the Serializd test account in a browser, capture the requests the web client sends for "add to Currently watching", "remove from Currently watching" and "mark show Watched" (method, path, body, response). Record the exact shapes in design.md under a new "Confirmed requests" heading
- [ ] 1.2 Replay each request against the test account and record: the response to a repeat of the same request, and the response for a show the account already has that status for
- [ ] 1.3 Compare the test account's diary, episode logs, ratings and activity feed before and after marking a show Watched. Also set a series rating and favourite before and after each status write and confirm neither overwrites the other. Record any side effect in design.md. Stop and raise it if user data changes
- [ ] 1.4 Confirm in the Jellyfin 10.11.9 SDK how a series reports that it has ended (`Series.Status`), and what a series with no status returns

## 2. Service operations and state

- [ ] 2.1 Add to `ISerializdService` and `SerializdApiClient`: add to Currently watching, remove from Currently watching, mark show Watched, and list a show's regular seasons with ids and episode counts (reusing the cached show read). Cancellation cancels waits and reads only
- [ ] 2.2 Add `SerializdShowStatusStore`: one state (`Watching`, `WatchedPendingRemoval`, `Watched`) and a last-checked time per user, account and show, keyed without the email, persisted with a temp file and move. Add to `SerializdSyncHistory` a read of the shows an account has `watched` rows for
- [ ] 2.3 Tests in `SerializdApiClientTests`: each new request matches the shape recorded in 1.1, uses snake_case, retries a cold start, and the season list comes from the cached read
- [ ] 2.4 Tests in a new `SerializdShowStatusStoreTests`: states round-trip and survive a reload, are scoped by user and account, the file holds no email, a missing or unreadable file reads as empty; and in `SerializdSyncHistoryTests`, the new read returns only shows with watched rows for that user and account

## 3. The rule and the updater

- [ ] 3.1 Add `SerializdShowStatus` (static, no I/O): `IsFinished` (ended flag, played episodes per season, Serializd seasons with counts, single-season mapping), failing closed on missing input, and the early-out `CannotBeFinished` (Jellyfin data only)
- [ ] 3.2 Add `SerializdShowStatusUpdater.UpdateAsync` implementing the decision table in design.md under a keyed lock per user, account and show; a state is written only after the request it records was accepted; failures are logged with `LogRedaction.AccountTag` and swallowed, except cancellation of the caller's token, which is rethrown
- [ ] 3.3 Tests in a new `SerializdShowStatusTests`: every scenario under "Finished shows are marked Watched", plus multi-episode files and a show with no regular season; and a property-style test that every input `CannotBeFinished` skips is one `IsFinished` rejects
- [ ] 3.4 Tests in a new `SerializdShowStatusUpdaterTests`: every row of the decision table, the order of the two writes, the removal sent for a show the plugin never listed, a failed Currently watching request, a failed removal left as `WatchedPendingRemoval`, two concurrent calls for one show making one request, and a cancelled token propagating

## 4. Entry points

- [ ] 4.1 Call the updater from `PlaybackHandler.HandleEpisodeAsync` after the episode log and its history rows, inside the existing per-account loop and library-exclusion check
- [ ] 4.2 Call the updater from `SerializdSyncRunner.SyncOneAsync` for each show it logged an episode of in the run
- [ ] 4.3 Add the earlier-history pass to `SerializdSyncRunner`: pending removals first, then candidates through `CannotBeFinished`, ordered never-checked then oldest-checked, at most 25 Serializd reads per account per run, a 7-day wait after an unfinished read, a stop on cancellation and after 5 minutes, and never an add to Currently watching
- [ ] 4.4 Tests in `SerializdPlaybackTests`: first episode adds to Currently watching; second sends nothing; a status failure leaves a success row and no failed row; an excluded library sends nothing; a repeated playback-stopped event sends no second status
- [ ] 4.5 Tests in `SerializdSyncRunnerTests` and `SerializdSyncRunnerCatchUpTests`: a show logged in the run gets its status; an old finished show is marked Watched; a continuing show and a show with an unplayed episode cost no request; the cap holds at 25 and a second run reads 25 different shows; shows that can never finish are not read again inside 7 days and do not keep finished shows from being reached; a pending removal is retried with no read; an unfinished show with old history is not added to Currently watching; the pass stops on cancellation and after 5 minutes; a disabled account sends nothing

## 5. Verify and document

- [ ] 5.1 Run the full unit suite and `openspec validate add-serializd-show-status --strict`
- [ ] 5.2 On the throwaway Jellyfin server with the Serializd test account: finish a first episode and see the show on Currently watching; finish an ended show and see it move to Watched; run the scheduled sync and see an earlier finished show move. Record the evidence
- [ ] 5.3 Update the README's TV feature list, and in `CLAUDE.md`: the `SerializdSyncTask` / `SerializdSyncRunner` and `PlaybackHandler` bullets under "Sync entry points" (status after an episode log, the finished rule, the capped and rotated earlier-history pass), and a sentence that a status failure never affects the episode log or the Letterboxd path
- [ ] 5.4 Release plumbing: minor version bump in `Directory.Build.props` and `LetterboxdSync/LetterboxdSync.csproj`, the PR's `## Release notes` paragraph (saying earlier finished shows will move to Watched over the next few runs), and the `site/src/data/release-notes.ts` entry
