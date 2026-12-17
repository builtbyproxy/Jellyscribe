## 1. One new entry per viewing

- [x] 1.1 `ILetterboxdService.HoldReviewLockAsync(tmdbId)` with a default that holds nothing; `LetterboxdApiClient` takes the member lock for the film and `AddReviewToDiaryEntryAsync` does not take it again on a client that holds it
- [x] 1.2 `LetterboxdApiClient.PostReviewAsync` remembers a posted review entry (member, film, date, and the entry id when the reply has one) for `ReviewedMemory`; `AddReviewToDiaryEntryAsync` answers `AlreadyReviewed` for a remembered date with nothing listed
- [x] 1.3 `POST Review` holds the member lock around the entry update and the fallback post
- [x] 1.4 Tests: two clients of one account reviewing an unlisted viewing together post one entry and the second is refused; a failed first post lets the second through; the memory ends after two minutes; a new entry listed without its review is not written over; the controller holds the lock until after the post

## 2. Verification

- [x] 2.1 Full unit suite (2026-12-17: 1648 passed, `Category!=Integration`)
- [x] 2.2 The live suite passes on the PR (`integration.yml`) (2026-12-17: passed on #223 and in the v2.16.3 release run)

## 3. Release plumbing

- [x] 3.1 Bump `AssemblyVersion`/`FileVersion` (patch) in `Directory.Build.props` and `LetterboxdSync/LetterboxdSync.csproj`
- [x] 3.2 `site/src/data/release-notes.ts` entry
- [x] 3.3 `CLAUDE.md`: the `POST Review` paragraph
- [x] 3.4 PR with a `fix:` title and a `## Release notes` paragraph (2026-12-17: #223)
