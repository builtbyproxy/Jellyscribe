## 1. One review at a time per member and film

- [ ] 1.1 `LetterboxdApiClient.AddReviewToDiaryEntryAsync`: hold `FilmSyncLock` keyed by `review`, the member id and the film's Letterboxd id from before the first list read until the method ends
- [ ] 1.2 Tests in `ApiClientReviewExistingEntryTests`: two clients of one account reviewing the same viewing together send one update and the second is refused; a failed first update lets the second through; a review of another film does not wait; the lock is released afterwards

## 2. Verification

- [ ] 2.1 Full unit suite
- [ ] 2.2 The live suite passes on the PR (`integration.yml`)

## 3. Release plumbing

- [ ] 3.1 Bump `AssemblyVersion`/`FileVersion` (patch) in `Directory.Build.props` and `LetterboxdSync/LetterboxdSync.csproj`
- [ ] 3.2 PR with a `fix:` title, `## Release notes` paragraph and a `site/src/data/release-notes.ts` entry
