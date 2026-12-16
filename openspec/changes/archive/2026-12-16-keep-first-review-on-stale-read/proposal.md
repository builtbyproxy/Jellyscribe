## Why

A review of a film that is already in the diary is put on that diary entry, and an entry that already has a review is never written over. The plugin decides "this entry has no review" from Letterboxd's entry list, and that list can lag a write by a few seconds. A second review of the same viewing sent inside that window is therefore written over the first instead of being refused. The weekly live check caught it on 2026-12-15 (#216): the review was on the entry, the list read that followed did not show it, and the second review was accepted.

## What Changes

- The plugin remembers, for a short time, each diary entry it has just put a review on. An entry it remembers counts as reviewed even when Letterboxd's list does not show the review yet, so the second review is refused with the existing "already has a review" answer.
- The live test waits for Letterboxd's list to show the review before it checks that the list is read correctly, so read lag no longer fails the weekly check.

## Non-goals

- No change to how an entry is found, to the "no entry yet" second read, or to the website login path (it cannot add a review to an existing entry).
- No extra request to Letterboxd before the update. A read of the single entry may lag the same way as the list, and that could not be shown either way.
- No protection for a review written on letterboxd.com itself seconds before a review is sent from Jellyfin. The plugin cannot know about a write it did not make.
- The memory is not persisted. A server restart inside the window brings the gap back for that window only.

## Capabilities

### New Capabilities
- `review-on-diary-entry`: a review of a film already in the diary goes on that viewing's entry, and an entry that has a review is never written over, including while Letterboxd's entry list lags a review this server just added.

### Modified Capabilities

None.

## Impact

- `LetterboxdSync/LetterboxdApiClient.cs` (`AddReviewToDiaryEntryAsync`).
- `LetterboxdSync.Tests/ApiClientReviewExistingEntryTests.cs`, `LetterboxdSync.Tests/Integration/ReviewExistingEntryLiveTests.cs`.
- Patch release. No configuration, API or stored-data change.
