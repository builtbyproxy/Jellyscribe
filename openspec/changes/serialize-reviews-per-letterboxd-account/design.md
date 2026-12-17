## Context

`POST Review` holds `FilmSyncLock` for (Jellyfin user, Letterboxd account, film) and then calls `LetterboxdApiClient.AddReviewToDiaryEntryAsync`, which lists the member's entries, picks one without a review, sends `PATCH /log-entry/{id}` and remembers the entry as reviewed. Sharing one Letterboxd account between Jellyfin users is supported, and those users hold different locks.

## Goals / Non-Goals

**Goals:**
- The read of the entry list, the update and the remembering happen as one step per Letterboxd member and film.

**Non-Goals:**
- Changing the key of the per-user lock. The syncs rely on it being per user: their history rows are per user.

## Decisions

- **A second lock, inside the client.** `AddReviewToDiaryEntryAsync` takes `FilmSyncLock` with the key `review`, the member id and the film's Letterboxd id, after the film lookup and before the first list read, and holds it until it returns or throws. The client is the right place because it knows the member id (two spellings of a username, or a username and an email, are one member) and because every caller gets the protection.
- **Reuse `FilmSyncLock`.** Its keyed overload already exists for callers that prefix their keys, removes entries nobody holds, and is tested. The `review` prefix keeps the key apart from film and episode keys.
- **Lock order.** The controller takes the per-user lock first and the client takes the member lock second. Nothing takes them the other way round. While holding the member lock the client may take only the session-renewal lock (a list read or the update can renew the session), which is never held while waiting for a review lock, so two requests cannot wait on each other in a cycle.
- **The wait for a late entry stays inside the lock.** When no entry is listed, the method waits 3 s and reads again. A second request for the same member and film waits for that too. Accepted: it is the same film and the same member, and the answer it gets is then correct.
- **Alternative considered: key the controller's lock by Letterboxd account.** Rejected. Accounts are named by the text each user typed, so two users can name one member differently, and the syncs' lock would have to change with it.

## Risks / Trade-offs

- The lock ends when the method returns. When it answers that no entry exists, the caller posts a new entry outside the lock, so two users of one account can each post one (#220). Not widened here.
- The wait for the lock cannot be cancelled: the method takes no cancellation token, and adding one changes the service interface. A browser that gives up leaves its request waiting until the one ahead of it ends.

- A request that hangs on Letterboxd holds the lock until the HTTP timeout, and other reviews of that film for that member wait behind it. They would have raced it otherwise.
