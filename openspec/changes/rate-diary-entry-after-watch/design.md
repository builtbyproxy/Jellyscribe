## Context

`PlaybackHandler` logs a finished film with `POST /log-entries`, carrying the Jellyfin rating it reads at that moment. `RatingSyncHandler` pushes later rating changes with `SetFilmRatingAsync` (`PATCH /film/{id}/me`), which sets the film rating and never touches a diary entry. A rating given a few seconds after the stop therefore lands on the film only. Seen on 2026-12-17: the watch was logged at 06:52:10, the rating pushed at 06:52:44, and the diary entry for that day had no stars.

## Decisions

- **Which entry.** The viewing date comes from this server's own history (`SyncHistory.GetLastSuccessfulSyncDate` for the user, account and film), the same row `POST Review` uses to find the entry to review. No history row, no entry update.
- **Window of two days.** Today and the two days before in the server's time zone (`Helpers.ToLocalViewingDate`), which covers a film that ends just before midnight and is rated the next morning. Older viewings are left alone: rating a film long after a watch is a rating of the film.
- **Which entries on that date.** Those with no rating, or with the value this server last pushed for that account and film (`RatingPushStore`, read before the new value is recorded). An entry already at the new value is skipped; an entry rated anything else was rated on Letterboxd and is not overwritten.
- **Read lag.** Like `AddReviewToDiaryEntryAsync`, the list is read once more after `EntryReadRetryDelay` when nothing is on that date.
- **A rating carried by the diary log.** Both export paths log a watch with the Jellyfin rating already set (a rating given before the first play). That entry's rating is also the member's film rating, so they record it in `RatingPushStore` once Letterboxd accepts the entry. A later change then passes it as the previous value and the entry follows, instead of keeping the old stars while the film moves.
- **Order.** The `Rated` history row and the pushed value are recorded before the entry is rated, so a shutdown during the entry's re-read wait loses nothing that landed.
- **Failure.** Logged as a warning only. The film rating is already pushed and recorded, so retrying the whole push would send it again, and a `Failed` row would feed the diary runner's abandon counter.
- **Website path.** The interface default returns 0, matching `AddReviewToDiaryEntryAsync`'s `Unsupported`.

## Risks

- Two entries for the same film on the same date (a rewatch the same day) are both rated when both are unrated. That matches what the user rated: that day's viewing.
- A failed entry update is not retried. `RatingPushStore` holds the new value, so the same rating is never pushed again, and the entry stays as it was until the rating changes. Retrying would push the film rating again or need a second store for entries; an entry that missed its stars can be rated on Letterboxd.
- Two Jellyfin users on one Letterboxd account who log the same film on the same day get two entries on that date. Both are unrated, so the first user's rating lands on both. The second user's own rating then changes neither, because their previous value for that account is a different key in `RatingPushStore` and the entries no longer match it. The film rating follows the latest push either way; only the entries can disagree with it.
