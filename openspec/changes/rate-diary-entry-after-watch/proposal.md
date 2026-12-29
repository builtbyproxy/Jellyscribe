## Why

A film watched to the end is logged to the diary the moment playback stops, before the user has rated it. When the user then rates it, the rating goes to the member's Letterboxd film rating only, so the diary entry for that viewing shows no stars: the film page has the rating and the diary does not. Anyone who rates a film right after it ends (in a client, or from a prompt that writes the Jellyfin rating seconds after the stop) hits this every time. No linked issue.

## What Changes

- When a rating change is pushed to Letterboxd and this server logged a watch of that film for the same account within the last two days, the rating also goes on that viewing's diary entry, through the official API (`PATCH /log-entry/{id}` with only `rating`).
- Only an entry with no rating, or one still carrying the value this server last pushed, is updated, so a later change of the Jellyfin rating follows, and a rating the user set on Letterboxd itself is left alone.
- A failure to rate the entry is logged as a warning. The film rating has already landed, so nothing is retried and nothing counts against the diary sync.

## Non-goals

- No change to when or how a watch is logged: the playback sync still logs at playback stop, with the rating it can see then.
- Watches logged more than two days before the rating, or by another tool, are not touched: a rating given weeks later rates the film, not that viewing.
- The website login path cannot edit an existing entry and keeps rating the film only.
- No change to the review modal, which already puts its rating on the entry it reviews.

## Capabilities

### New Capabilities

None.

### Modified Capabilities
- `rating-streaming`: a rating given shortly after a logged watch also rates that viewing's diary entry.

## Impact

- `LetterboxdSync/ILetterboxdService.cs` (new `RateDiaryEntriesAsync`, default updates nothing), `LetterboxdSync/LetterboxdApiClient.cs` (implementation; `LogEntrySummary` now carries the entry's rating), `LetterboxdSync/RatingSyncHandler.cs` (calls it after a successful push and its `Rated` row; the warning on a failed entry update is sanitized like the file's other error logs).
- `LetterboxdSync/PlaybackHandler.cs` and `LetterboxdSync/LetterboxdSyncRunner.cs` record a rating carried by a logged diary entry in `RatingPushStore` (`LetterboxdSync/RatingPushStore.cs`, doc comment only).
- Tests: `LetterboxdSync.Tests/ApiClientRateDiaryEntryTests.cs` (new), `LetterboxdSync.Tests/RatingSyncHandlerTests.cs`, `LetterboxdSync.Tests/PlaybackHandlerTests2.cs`, `LetterboxdSync.Tests/LetterboxdSyncRunnerTests.cs`, and isolation of `RatingPushStore` in the test classes that drive either export path.
- Patch release. No configuration or API change. Stored data: `RatingPushStore`'s existing file now also gets a line when a watch is logged with a rating, in the same format as a pushed rating.
