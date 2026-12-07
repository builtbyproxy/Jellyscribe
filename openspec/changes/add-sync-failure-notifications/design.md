## Context

Three conditions stop syncing for an account without anyone being told directly:

1. **Letterboxd login paused.** `AuthBreaker.RecordFailure` returns true on the closed-to-open transition. Five entry points (`LetterboxdSyncRunner`, `PlaybackHandler`, `WatchlistSyncRunner`, `DiaryImportTask`, `RatingSyncHandler`) then call `AuthBreaker.NotifyOpenedAsync`, which writes one Jellyfin activity-log entry.
2. **Serializd login rejected.** `SerializdApiClient` throws `SerializdRequestException` carrying the HTTP status when `/login` is refused. There is no breaker on this side; every run tries again and logs a warning.
3. **Film given up on.** `LetterboxdSyncRunner.ShouldAbandon` drops a film from the queue once its failure streak crosses a threshold (3 "not found" failures in a row, or 10 other failures over at least 7 days). The run logs a count.

Stored secrets follow one pattern (`SecretProtector`, `SecretMerge`): the plaintext property is `[JsonIgnore]`, responses carry a `Has*` flag, a blank value keeps the stored secret, a `Clear*` flag drops it, and a stored secret is only ever sent to the URL it was saved for (`SecretMerge.IsStoredUrl`).

Constraints:

- Nothing leaves the server unless the admin configured it.
- A Serializd email address is never logged or sent; an account is named by its Jellyfin user.
- New controller actions are pinned in `ControllerAuthorizationTests`.
- Both dashboards share element ids and scope every lookup and style to their root.

## Goals / Non-Goals

**Goals:**

- The admin hears about the three conditions within one sync run of them happening.
- No notification storm: each condition notifies once, not once per run.
- The notification path cannot fail a sync, and adds at most one request of up to 10 seconds per account per run, sent after the run's last write and never inside a per-film loop.
- The access token gets the same protection as the Seerr API key.

**Non-Goals:**

- See the proposal's Non-goals.

## Decisions

### 1. ntfy, by plain HTTP POST

A notification is `POST <topic URL>` with the message as the body and `Title`, `Priority` and `Tags` headers, plus `Authorization: Bearer <token>` when a token is saved. ntfy is self-hostable, needs no account for a private topic on one's own server, and its publish call needs no client library.

Titles are fixed ASCII strings. Anything that can hold non-ASCII text (a film title, a Jellyfin user name) goes in the body, so no header encoding is needed. Task 1.1 confirms the header names and the encoding rule against ntfy's documentation before the sender is written.

Confirmed on 2026-12-03 against ntfy's publishing documentation and a throwaway ntfy 2.38.3 server (tasks 1.1 and 1.2):

- Headers: `Title`, `Priority` and `Tags` (short forms of `X-Title`, `X-Priority`, `X-Tags`). Priority takes a name (`min`, `low`, `default`, `high`, `max`) or 1 to 5; `high` is stored as 4 and `default` as 3. The paused and rejected messages send `Tags: warning`; the other two send no tags.
- Token: `Authorization: Bearer <token>`.
- Non-ASCII header values: ntfy accepts UTF-8 in headers and RFC 2047 encoded words, and warns that not every client library can send either. The plugin sends neither, because every header value is fixed ASCII. A UTF-8 body ("Zoë", "Amélie (2001)") arrived unchanged.
- Limits: a message body up to 4,096 bytes (longer bodies become attachments), a title up to 1 KB. The longest body the plugin builds is ten film titles, which the builder cuts to stay under the limit.
- Replies seen: 200 with a JSON body for an accepted message; 401 for a token the server does not know; 403 for no token, or a token without write access, on a server that denies anonymous publishing; 404 for a topic name with characters ntfy does not allow; 400 for a POST to the server root with a non-JSON body. The documentation does not list status codes, so the sender treats any 2xx as accepted and anything else as refused, and reports only the number. A topic that does not exist yet is created by the first message.

The requests that worked, with the message as the body of a POST to `<server>/<topic>`:

| Message | Headers |
|---|---|
| Letterboxd paused | `Title: Jellyscribe: Letterboxd sync paused`, `Priority: high`, `Tags: warning` |
| Serializd rejected | `Title: Jellyscribe: Serializd login rejected`, `Priority: high`, `Tags: warning` |
| Films given up on | `Title: Jellyscribe: films no longer retried`, `Priority: default` |
| Test | `Title: Jellyscribe: test notification`, `Priority: default` |

Each was sent once without a token to a server that allows anonymous publishing and once with `Authorization: Bearer` to a server that denies it.

Alternative considered: a generic webhook with a JSON body. Rejected for now, because every receiving service wants a different shape and the result is a template language.

Alternative considered: rely on the existing activity-log entry and let admins forward it with other tooling. Rejected, because it covers only one of the three conditions and depends on a setup most servers do not have.

### 2. One sender, three message builders

`Notifications/NotificationSender` (registered once in `ServiceRegistrator` as a singleton that is also a hosted service, one shared `HttpClient` that follows no redirects, 10-second timeout) exposes `SendAsync(NotificationMessage)`. `Notifications/NotificationMessages` builds the messages as pure functions. Because `AuthBreaker`, `SerializdServiceFactory` and the stores are static, the sender is also reachable through one static entry point, `Notifications.Notify`, set when the sender starts with the server and a no-op until then (and in tests that do not set it).

Callers pass ids, not display names. The sender resolves the Jellyfin user name from the user id through `IUserManager`; for a Serializd account it finds the owning user by looking the email up in the plugin configuration.

`SendAsync` reads the current configuration on each call, returns at once when no address is saved or the saved address is not `http`/`https`, catches every exception, logs a warning that names the server's host only (on a public ntfy server the topic name in the path is what keeps a topic private, and log lines reach the Logs tab and log bundles), and never throws. It follows no redirect, so a token is never carried to another host, and it refuses a token that holds a space, a line break or a non-ASCII character before building the request.

### 3. Each notification is raised at one choke point

No entry point is edited to add a notification. Each condition already passes through one place:

- **Letterboxd paused:** inside `AuthBreaker.NotifyOpenedAsync`, next to the activity-log entry it already writes. The five entry points that call it stay as they are. The failing-since date comes from `AuthBreaker.GetState(...).FirstFailureUtc`, which that method already reads.
- **Serializd rejected:** inside `SerializdServiceFactory.CreateAuthenticatedAsync`, which the four sync entry points and the review action all log in through. It catches `SerializdRequestException`, raises the notification when the status is 401 or 403, and rethrows unchanged, so callers behave as before. A timeout, a refused connection, a 429 or a 5xx is the service being unavailable and sends nothing. The login-check ("Verify") action builds its own client and does not go through the factory, so a mistyped password in the settings form never notifies.
- **Films given up on:** one helper, `GiveUpNotice.AfterRun(user, account, failures, years)`, called once at the end of a run, after `SyncHistory.MarkOutage` has had its say. It takes the run's failed history rows, re-reads each film's streak, and keeps those for which `LetterboxdSyncRunner.ShouldAbandon` is now true and was not before this run's failure (the streak counted from rows older than the failure, through a `GetFailureStreak` overload that takes a cut-off time). `LetterboxdSyncRunner` calls it after its film loop; `PlaybackHandler` records its own failures (it does not go through the runner for that), so it calls the same helper with its one film. One notification per account per run names every film kept (up to 10 titles, then "and N more"), using the titles recorded in sync history and the year the caller has for each film.

A film held as two library items fails twice in one run, so "before" is taken ahead of the film's first failure of the run. A run that is cancelled calls the helper before the cancellation is rethrown: a film it gave up on leaves the queue, so no later run would name it.

Evaluating at the end of the run is what makes the outage rule hold without special handling: an outage run's failures are marked before the helper looks, and marked failures count toward no streak. An abandoned film is dropped from later queues, so the crossing happens once per film and needs no stored "already told" flag.

A Serializd login that is rejected in the middle of a run (a cached token expires and the re-login is refused) does not pass through the factory. That run fails as it does today, and the next run's login raises the notification.

Alternative considered: a call at each entry point. Rejected, because one rule would be written five times for Letterboxd and four for Serializd, and a later entry point would silently send nothing.

### 4. Limits

| Condition | Limit | How |
|---|---|---|
| Letterboxd paused | once per pause | `RecordFailure` returns true only on the transition |
| Serializd rejected | once per account per 24 hours; a changed password lifts that, down to a floor of once per account per hour | `Notifications/NotificationLog` |
| Films given up on | once per film | raised only at the moment the threshold is crossed |

`NotificationLog` is a small JSON dictionary in the plugin data folder, persisted the way `SerializdCollectionStore` persists its own (serialise to a temp file, then `File.Move` over the target): a key and the time last sent. The key for a Serializd account is the SHA-256 of the lower-cased email, the same hashing `SerializdCollectionStore` and `LogRedaction.AccountTag` use, so the file holds no address. Entries older than 30 days are dropped on write.

The check and the record are one operation under a process-wide lock: `TryBegin(key)` returns false when a send for that key is inside the window or already in progress, and the caller reports back with `Sent(key)` or `Failed(key)`. Real-time playback and a scheduled run can reach the same account at the same moment, and without the lock both would pass the check. A send that failed is not recorded, so the next run tries again.

Any signed-in user can save their own Serializd password and then trigger a login (a review, a sync), so a reset with no lower bound would let a user send the admin a notification per attempt. Two rules close that: only a password that differs from the stored one resets the window, and each send also records a floor entry that a reset does not remove, checked for one hour. A reset that arrives while a send for that key is under way keeps the window lifted when the send lands.

The key is the email alone, because the factory is given only the email. Two Jellyfin users who link the same Serializd email therefore share one limit, and the message names the first of them in the configuration.

### 5. What a message contains

| Condition | Title | Priority | Body |
|---|---|---|---|
| Letterboxd paused | `Jellyscribe: Letterboxd sync paused` | high | Jellyfin user name, Letterboxd username, failing-since date, "update the login in Jellyscribe settings" |
| Serializd rejected | `Jellyscribe: Serializd login rejected` | high | Jellyfin user name, "update the Serializd login in Jellyscribe settings" |
| Films given up on | `Jellyscribe: films no longer retried` | default | Jellyfin user name, Letterboxd username, film titles with years |
| Test | `Jellyscribe: test notification` | default | "Notifications are working." |

A Letterboxd username is a public handle and is already in the activity-log entry. A Serializd email is an address, so the Serializd message names the Jellyfin user only. No message carries error text from a service, because those strings have held response bodies before.

### 6. Configuration and secrets

`NotificationUrl` is a plain setting. It must be an absolute `http` or `https` URL.

The Integrations tab saves through Jellyfin's own plugin-configuration POST (`ApiClient.updatePluginConfiguration`, handled by `Plugin.UpdateConfiguration`), which returns nothing, so the server cannot answer a save with a field message. Validation is therefore in three places: the page checks the address before saving and shows the error beside the field without sending the save; `Plugin.UpdateConfiguration` does not store an invalid incoming address (it keeps the saved address and token, and logs a warning), for clients that skip the page; and the sender and the test action refuse an invalid address. A saved account password lifts that account's daily limit in one place for both save paths: `SecretMerge.KeepSecretsFrom` for a Serializd account, which the user endpoint and `Plugin.UpdateConfiguration` both call, clears the account's `NotificationLog` entry when a password was typed.

`NotificationToken` copies the `JellyseerrApiKey` pattern exactly: `[XmlIgnore][JsonIgnore]` plaintext, a write-only JSON input, `HasNotificationToken`, `ClearNotificationToken`, and an encrypted `NotificationTokenProtected` for the XML. `SecretMerge.KeepSecretsFrom` gains one line using `TypedClearedOrKept`.

When the saved URL changes and no new token is typed, the stored token is dropped, not kept. A token belongs to the server it was issued for, and keeping it would send it to the new address on the next notification.

### 7. The test action

`POST Notifications/Test`, `RequiresElevation`, body `{ url, token }`. It sends the test message to the given URL. A blank token uses the stored one only when the given URL is the stored URL (`SecretMerge.IsStoredUrl`), the rule `TestJellyseerr` follows. The reply is `{ success, error }`, where the error is a short fixed description (not an http or https address, a token that cannot be sent, could not connect, refused with status N, timed out), never the remote response body.

Admin-only matters here: the action makes the server request an address the caller chooses.

### 8. Dashboard

A "Notifications" panel on the admin page's Integrations tab, below Seerr: the URL field, the token field with a "Saved" badge and "Remove saved token" checkbox, a "Send test" button, and one line of help text naming the three conditions. Saved with the rest of the tab. Nothing is added to the user page.

The Seerr key's badge and checkbox are inline markup and a few lines of page script in `configPage.html` (`jellyseerrApiKeySaved`, `jellyseerrApiKeyClearRow`, `jellyseerrApiKeyClear`), not a shared component. The token field repeats that markup with its own ids. Two fields do not justify factoring out a component; a third would.

## Risks / Trade-offs

- [The address is a public ntfy server and the topic name is guessable] → Messages hold a Jellyfin user name, a Letterboxd handle and film titles, nothing secret. The help text and README say to use a private topic or an access token.
- [The token is sent to a wrong address after a URL edit] → The stored token is dropped when the URL changes (decision 6), and the test action sends it only to the stored URL (decision 7).
- [The admin makes the server call an internal address] → Admin-only setting and admin-only test action, the same trust as the Seerr URL. The test reply never includes the remote body.
- [A slow notification server delays a sync] → 10-second timeout, one attempt, no retry, sent after the run's writes. The worst case is 10 seconds added to the end of a run for an account that has something to report.
- [A Serializd outage answers 401 for everyone] → At most one notification per account per day (decision 4). Acceptable noise for a rare event.
- [Film titles in a header break the request] → Titles are fixed ASCII; variable text is in the body (decision 1).
- [A user saves wrong Serializd passwords in a loop to flood the admin] → At most one notification per account per hour, whatever is saved (decision 4).
- [An access token sent to an `http` address can be read on the network] → Accepted: self-hosted ntfy on a home network is commonly plain `http`, and the Seerr key is sent the same way. The README says to use `https` unless the network is trusted.
- [The stored-token check ignores the query string] → Accepted: the test action is admin-only and the token still goes only to the stored scheme, host, port and path.
- [A send waits up to 10 seconds on a slow notification server, including while a run is being cancelled at shutdown] → Accepted: one bounded wait per notification.
- [Serializd answers a login with 403 for a reason other than the password] → The message would then be wrong. Accepted: the Serializd catch-up already treats 401 and 403 alike as the account being refused.
- [The topic name leaks through a log bundle] → Log lines name the host only (decision 2).
- [A notification is lost because the server was down at that moment] → Letterboxd paused is still in the activity log and on the dashboard; Serializd rejected is sent again the next day while it lasts; a lost films message is not resent. Accepted.

## Migration Plan

Additive. With no URL saved the feature does nothing. The work can land as two stacked pull requests: the setting, sender, test action, panel and the Letterboxd paused notification first; the Serializd and films notifications second. Old configuration files load unchanged; an older build ignores the new elements. Rolling back leaves the two settings and `NotificationLog` on disk, unused.

## Open Questions

- Should the films message also be raised for TV, when Serializd has no match for a show? Default answer: no, Serializd has no give-up rule today.
