## 1. One review at a time per member and film

- [x] 1.1 `LetterboxdApiClient.AddReviewToDiaryEntryAsync`: hold `FilmSyncLock` keyed by `review`, the member id and the film's Letterboxd id from before the first list read until the method ends
- [x] 1.2 Tests in `ApiClientReviewExistingEntryTests`: two clients of one account reviewing the same viewing together send one update and the second is refused; a failed first update lets the second through; a review waits only for the same film and the same member

## 2. Verification

- [x] 2.1 Full unit suite (2026-12-17: 1640 passed, `Category!=Integration`)
- [x] 2.2 The live suite passes on the PR (`integration.yml`) (2026-12-17: passed on #221 and in the v2.16.2 release run)

## 3. Release plumbing

- [x] 3.1 Bump `AssemblyVersion`/`FileVersion` (patch) in `Directory.Build.props` and `LetterboxdSync/LetterboxdSync.csproj`
- [x] 3.2 `site/src/data/release-notes.ts` entry
- [x] 3.3 PR with a `fix:` title and a `## Release notes` paragraph (2026-12-17: #221)
