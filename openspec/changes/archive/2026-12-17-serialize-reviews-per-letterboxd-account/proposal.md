## Why

An entry that already has a review is never written over, but two Jellyfin users linked to the same Letterboxd account can still overwrite each other when they review the same viewing at the same moment (#219). The lock around a review is taken per Jellyfin user, so their requests run side by side: each reads the entry list, sees no review, and sends its update. The memory of just-reviewed entries (v2.16.1) is written only after an update is accepted, so it cannot stop a request that is already past its check.

## What Changes

- Reviews added to a diary entry of one film for one Letterboxd member are handled one at a time on a server, whichever Jellyfin user sent them. The second request reads the entry after the first has finished, so it is refused with the existing "already has a review" answer, or goes on another entry of that date when there is one.

## Non-goals

- No change to the per-user lock the syncs and the review request already hold, or to what it protects (the history lookup and the review's history row).
- The new entry posted when no diary entry is found for the viewing is not covered: two users of one account who both find no entry each post one (#220).
- Nothing across servers: two Jellyfin servers signed in to the same Letterboxd account are not coordinated.
- No change to the website login path, which cannot add a review to an existing entry.

## Capabilities

### New Capabilities

None.

### Modified Capabilities
- `review-on-diary-entry`: adds the requirement that reviews of the same film for the same Letterboxd member are applied one at a time.

## Impact

- `LetterboxdSync/LetterboxdApiClient.cs` (`AddReviewToDiaryEntryAsync`), using the existing `FilmSyncLock`.
- `LetterboxdSync.Tests/ApiClientReviewExistingEntryTests.cs`.
- Patch release. No configuration, API or stored-data change.
