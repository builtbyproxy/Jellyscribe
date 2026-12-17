## Why

When a review is sent for a film the plugin has logged and Letterboxd lists no diary entry for that viewing date, the review is posted as a new entry on that date. Two Jellyfin users linked to the same Letterboxd account who review the same viewing at the same moment both get that answer and both post, so the diary gets two entries for one viewing (#220). Reviews added to an existing entry are already handled one at a time per Letterboxd member and film (v2.16.2), but that step ends before the new entry is posted, and the request's own lock is per Jellyfin user.

## What Changes

- The search for the viewing's diary entry and the new entry posted when none is found are handled as one step per Letterboxd member and film, whichever Jellyfin user sent the review.
- For two minutes after the plugin posts a diary entry with a review, a review of that film on that date for that member is refused with the existing "already has a review" answer while Letterboxd's entry list does not show the new entry yet. When the list shows the entry without its review, the entry is not written over.

## Non-goals

- The website login path. It cannot add a review to an existing entry, so every review of a logged film is a new entry there, whoever sends it and whenever.
- Nothing across servers: two Jellyfin servers signed in to the same Letterboxd account are not coordinated.
- No change to the per-user lock the syncs and the review request hold.

## Capabilities

### New Capabilities

None.

### Modified Capabilities
- `review-on-diary-entry`: adds the requirement that a viewing with no listed diary entry gets one new entry, not one per review sent together.

## Impact

- `LetterboxdSync/ILetterboxdService.cs` (one new method with a default), `LetterboxdSync/LetterboxdApiClient.cs`, `LetterboxdSync/Api/LetterboxdController.cs` (`POST Review`).
- `LetterboxdSync.Tests/ApiClientReviewExistingEntryTests.cs`, `LetterboxdSync.Tests/ReviewExistingEntryTests.cs`.
- Patch release. No configuration, API or stored-data change.
