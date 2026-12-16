## Context

`LetterboxdApiClient.AddReviewToDiaryEntryAsync` lists the member's entries for the film (`GET /log-entries?member=&film=`), picks the first entry on the viewing date whose item has no `review` object, and sends `PATCH /log-entry/{id}`. It already reads the list a second time after 3 s when no entry is on that date, because the list lags writes. Nothing covers the other half of the same lag: an entry is listed, but without the review that was added moments ago. Each `POST Review` request builds its own client, so the memory has to outlive one client.

## Goals / Non-Goals

**Goals:**
- A review this server just put on an entry is never written over by a second review, whatever the list says.
- The refusal is the existing `AlreadyReviewed` result, so the controller and the dashboard need no change.

**Non-Goals:**
- Detecting reviews written elsewhere that the list does not show yet.
- Persisting the memory, or sharing it between servers.

## Decisions

- **A process-wide memory of reviewed entries.** A static `ConcurrentDictionary` in `LetterboxdApiClient`, keyed by member id and entry id, holding the time each entry stops being remembered. It is written after Letterboxd accepts the update (a 2xx reply with no Error message), never before, so a failed update leaves the entry open for a retry. Static, like the token and film caches beside it, because each request has its own client.
- **Two minutes.** The lag seen is a few seconds. Two minutes covers it many times over and keeps the cost of the one downside small: a member who deletes the review on letterboxd.com and sends another from Jellyfin inside two minutes is told the entry already has a review. Expired entries are removed whenever one is added, so the dictionary stays as small as the number of reviews sent in two minutes.
- **The memory only adds to what the list says.** An entry counts as reviewed when the list shows a review or the memory holds it. With two entries on one date, the remembered one is skipped and the other gets the review, the same as for a review the list shows.
- **Alternative considered: read the entry itself (`GET /log-entry/{id}`) before the update.** Rejected. Nothing shows that a single-entry read is fresher than the list, it costs a request on every review, and a wrong guess would leave the bug in place while looking fixed.
- **Live test.** After the first review, the test polls the client's own list read (`GetMemberLogEntriesAsync`) until the entry shows its review, and asserts it does. That keeps the live proof that the list's review shape is parsed, without depending on how fast the list catches up. The refusal of the second review is then checked as before.

## Risks / Trade-offs

- A restart inside the two minutes forgets the entry. Accepted: the window is short and a restart in it is rare.
- A deliberate delete-and-rewrite inside two minutes is refused once. The message already tells the member to edit the review on Letterboxd.
