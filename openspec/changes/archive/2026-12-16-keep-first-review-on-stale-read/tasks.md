## 1. Remember reviewed entries

- [x] 1.1 `LetterboxdApiClient`: a static, two-minute memory of entries (member id and entry id) written after an accepted `PATCH /log-entry/{id}`; `AddReviewToDiaryEntryAsync` skips remembered entries when it picks the entry to update; expired entries are removed when one is added
- [x] 1.2 Tests in `ApiClientReviewExistingEntryTests`: a second review against a stale list is refused with no second PATCH; a second client of the same account is refused too; with two entries on the date the other one gets the review; a failed or refused update leaves the entry open; an expired memory lets the list decide

## 2. Live test

- [x] 2.1 `ReviewExistingEntryLiveTests`: poll the client's own list read until the entry shows its review and assert it does, before checking the second review is refused

## 3. Verification

- [x] 3.1 Full unit suite (2026-12-16: 1637 passed)
- [x] 3.2 The live suite passes on the PR (`integration.yml`) (2026-12-16: passed on #217 and again in the v2.16.1 release run)

## 4. Release plumbing

- [x] 4.1 Bump `AssemblyVersion`/`FileVersion` (patch) in `Directory.Build.props` and `LetterboxdSync/LetterboxdSync.csproj`
- [x] 4.2 PR with a `fix:` title, `## Release notes` paragraph and a `site/src/data/release-notes.ts` entry (2026-12-16: #217)
