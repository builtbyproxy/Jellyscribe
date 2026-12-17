## Context

`POST Review` holds `FilmSyncLock` for (Jellyfin user, Letterboxd account, film), calls `ILetterboxdService.AddReviewToDiaryEntryAsync`, and on `NoEntry` calls `PostReviewAsync` with the viewing date. `LetterboxdApiClient.AddReviewToDiaryEntryAsync` takes the member lock (`ReviewLockKey`: member id and film id) for its own duration only, so the post happens outside it. Holding the lock longer is not enough on its own: Letterboxd's entry list lags writes, so the second request can still find no entry after the first has posted.

## Goals / Non-Goals

**Goals:**
- The search for the entry and the new entry posted after `NoEntry` are one step per Letterboxd member and film.
- A request that follows a post, while the list lags, does not post a second entry or write over the first review.

**Non-Goals:**
- Changing what the website session does, or the key of the per-user lock.

## Decisions

- **The controller holds the member lock, through the service.** `ILetterboxdService` gains `HoldReviewLockAsync(tmdbId)`, returning a handle to dispose, with a default that returns nothing (the website session). The API client resolves the film, takes `FilmSyncLock` under `ReviewLockKey` and notes the key as held by this client; `AddReviewToDiaryEntryAsync` on the same client then skips taking it (the lock is not re-entrant) and still takes it itself when called without the hold, so every other caller keeps the protection. `POST Review` holds it around the entry update and the fallback post, only on the path that looks for an entry. The client stays the owner of the key because only it knows the member id.
- **Alternative considered: let the client post the new entry itself.** Rejected: the caller decides what to post after `NoEntry` and `Unsupported`, and its reply and history row depend on which happened; moving the post would change the interface contract and most of the controller's tests for no gain.
- **Remember posted review entries for `ReviewedMemory`.** `PostReviewAsync` with review text remembers (member, film, diary date) for two minutes, in the same kind of static map as the reviewed-entry memory, and remembers the new entry's id from the reply as reviewed when the reply carries one. `AddReviewToDiaryEntryAsync` answers `AlreadyReviewed` when nothing is listed on the date and the date is remembered, without the 3 s second read. A listed entry is covered by the id memory.
- **Lock order** is unchanged: per-user lock, then member lock, then at most the session-renewal lock.

## Risks / Trade-offs

- A member who reviews a film, deletes the new entry on Letterboxd and reviews it again within two minutes is refused once. Accepted: the answer tells them the entry has a review, and it works two minutes later.
- If Letterboxd's reply to the post carries no entry id and the list then shows the new entry without its review, a second review inside the lag would replace the first. Not seen in practice (the API returns the entry); the date memory still covers the unlisted case.
- The member lock is now held across one more request (the post). Reviews of the same film for the same member wait for it, as they already wait for the update.
