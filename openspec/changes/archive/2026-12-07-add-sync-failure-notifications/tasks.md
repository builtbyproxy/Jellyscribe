## 1. Confirm the transport

- [x] 1.1 Read ntfy's publishing documentation and record in design.md: the header names for title, priority and tags, the bearer-token header, the rule for non-ASCII header values, and the status codes for success, a wrong token and an unknown topic
- [x] 1.2 Send the four messages by hand to a throwaway ntfy server (a container), with and without a token, and record the requests that worked

## 2. Configuration and secrets

- [x] 2.1 Add `NotificationUrl`, and `NotificationToken` with its write-only input, `HasNotificationToken`, `ClearNotificationToken` and encrypted XML form, to `PluginConfiguration`, copying the Seerr API key pattern
- [x] 2.2 Extend `SecretMerge.KeepSecretsFrom` for the token, including dropping the stored token when the address changes and no token is typed
- [x] 2.3 Address validation in three places: the page refuses to save an invalid address and shows the error beside the field; `Plugin.UpdateConfiguration` stores no address when the incoming one is not an absolute `http` or `https` URL, and logs a warning; the sender and the test action refuse one
- [x] 2.4 Tests in `WriteOnlySecretsTests`: blank keeps, typed replaces, remove drops, a changed address drops, the token never serialises to JSON, the XML form is encrypted; and tests that `Plugin.UpdateConfiguration` stores no address for each invalid form

## 3. Sender, messages and limits

- [x] 3.1 Add `Notifications/NotificationMessages`: pure builders for the four messages in design.md decision 5, with the 10-title cap
- [x] 3.2 Add `Notifications/NotificationSender` and the static `Notifications.Notify` entry point: reads current configuration per call, no-op without a valid address, one shared `HttpClient`, 10-second timeout, bearer token when saved, resolves the Jellyfin user name from an id (and from a Serializd email through the configuration), never throws, logs failures without the token or the address's query string. Register it in `ServiceRegistrator`
- [x] 3.3 Add `Notifications/NotificationLog`: a JSON dictionary persisted as `SerializdCollectionStore` does (temp file, then move), keyed by the SHA-256 of the lower-cased email for Serializd accounts, with `TryBegin`/`Sent`/`Failed` under one process-wide lock, entries older than 30 days dropped, and an account's entry cleared when its password is saved
- [x] 3.4 Tests in a new `NotificationMessagesTests`: each message's title, priority and body; no email, error text or secret in any of them; the cap and the "and N more" wording; non-ASCII titles stay in the body
- [x] 3.5 Tests in a new `NotificationSenderTests`: no request without an address; the request shape recorded in 1.1; the token header only when saved; a refused connection, a non-2xx reply and a timeout each log, return, and do not throw
- [x] 3.6 Tests in a new `NotificationLogTests`: the 24-hour window, the reset on password save, a failed send not recorded, no email on disk, pruning, and two concurrent `TryBegin` calls for one key of which exactly one wins

## 4. Raising the notifications

- [x] 4.1 Send the paused notification from inside `AuthBreaker.NotifyOpenedAsync`, beside the activity-log entry. No entry point changes
- [x] 4.2 In `SerializdServiceFactory.CreateAuthenticatedAsync`, catch `SerializdRequestException`, raise the rejected notification through `NotificationLog` for 401 and 403, and rethrow unchanged
- [x] 4.3 Add `GiveUpNotice.AfterRun` and call it once after the film loop in `LetterboxdSyncRunner` (after `SyncHistory.MarkOutage`) and once from `PlaybackHandler` after its film's failure is recorded. It takes the run's failed rows and compares each film's streak now with its streak before that row
- [x] 4.4 Tests in `AuthBreakerTests`: one notification when the breaker opens, with the failing-since date; none while open; one more after a reset and a new pause; the activity-log entry unchanged; nothing sent and nothing thrown when no sender is registered (done in `AuthBreakerNotificationTests`, a new class in `NotificationTriggerTests.cs`, because these tests need a plugin instance and a registered sender that `AuthBreakerTests` does not build)
- [x] 4.5 Tests in a new `SerializdServiceFactoryTests`: 401 and 403 notify once and the exception still reaches the caller; a timeout, 429 and 503 do not notify; the daily limit; the reset on password save. A test that the login-check action does not notify
- [x] 4.6 Tests in a new `GiveUpNoticeTests`: the crossing failure is kept, earlier and later failures are not, several films share one message, two accounts get one each, a run marked as an outage keeps none. One test each in `LetterboxdSyncRunnerTests` and `PlaybackHandlerTests` that the helper is called once per account after the writes (the two entry-point tests are in `GiveUpNoticeTests` beside the helper's own, driving a real `LetterboxdSyncRunner` and `PlaybackHandler`, so one fixture holds the sender and both entry points)
- [x] 4.7 Tests that a sender failure leaves every sync result, breaker state and history row as it would be with notifications off

## 5. Test action and dashboard

- [x] 5.1 Add the admin-only `POST Notifications/Test` action with the stored-token rule from design.md decision 7 and fixed failure descriptions
- [x] 5.2 Add the action to `ControllerAuthorizationTests` as admin-only, and tests for: success, each failure description, the stored token used only for the stored address, and no response body in the reply
- [x] 5.3 Add the Notifications panel to the Integrations tab in `configPage.html`: address with its inline validation error, token with "Saved" badge and "Remove saved token" (the Seerr key's markup repeated with its own ids), "Send test", help text. Every lookup through the page root and every value escaped
- [x] 5.4 Extend `DashboardMarkupTests` for the new panel: scoping, labels, contrast in both palettes, phone layout, keyboard order
- [x] 5.5 Playwright run against throwaway Jellyfin 10.11 (with a base URL) and 12 containers plus the throwaway ntfy server: save, reload shows "Saved" and no token, send test arrives, remove works. Capture before and after screenshots of the Integrations tab (2026-12-03: throwaway Jellyfin 10.11.11 under base URL `/jellyfin` and 12.4.0, with ntfy 2.38.3 containers. On both: an `ftp://` address showed the inline error and stored nothing; a valid address and token saved; after a reload the "Saved" badge showed, the token field was empty and the configuration response held no token; "Send test" arrived on the topic; "Remove saved token" cleared the badge and the next test said "The server refused the notification with status 403."; no sideways scroll at 390 px. Two defects found in the screenshots and fixed: the ntfy link was unreadable browser blue, and "Send test" wrapped onto two lines on a phone)

## 6. Verify and document

- [x] 6.1 Run the full unit suite and `openspec validate add-sync-failure-notifications --strict` (2026-12-03: 1,632 tests, 1,615 passed, 17 skipped as on main, 0 failed; validation passes)
- [ ] 6.2 On the throwaway Jellyfin server with the test accounts: break a Letterboxd login until it pauses, break a Serializd password, and force a film across the threshold; confirm one notification each and none on the following run. Record the evidence
  - 2026-12-03, throwaway Jellyfin 10.11.11 with made-up logins (no real account was used): three scheduled runs failed the Letterboxd login, the third opened the breaker and one "Letterboxd sync paused" notification arrived (high priority, Jellyfin user, Letterboxd username, failing-since time); runs four and five sent nothing. The first Serializd run was refused with 401 and one "Serializd login rejected" notification arrived; runs two and three sent nothing. The record on disk held a hash and a time, no address.
  - 2026-12-07: left unticked. The remaining live check is tracked in #212.
  - Still to do: force a film across the give-up threshold on a server with a working Letterboxd login. That needs the test account's credentials, which were not on the machine used. Covered so far by `GiveUpNoticeTests`, which drives the real runner and playback handler against a service that has no such film.
- [x] 6.3 Update the README (a Notifications section, and what is sent and where in the privacy notes), `SECURITY.md` (the access token as a stored secret in scope for reports), and `CLAUDE.md` (add the access token to the stored-secrets sentence, and a plugin-surface bullet for the sender, its three choke points and the admin-only test action)
- [x] 6.4 Release plumbing: minor version bump in `Directory.Build.props` and `LetterboxdSync/LetterboxdSync.csproj`, the PR's `## Release notes` paragraph and `## Screenshots` section, and the `site/src/data/release-notes.ts` entry
  - 2026-12-04: version 2.16.0.0 in both files, the `release-notes.ts` entry, and pull request #210 with its `## Release notes` paragraph and a `## Screenshots` section holding before and after screenshots of the Integrations tab on Jellyfin 10.11.11 and 12.4.0.

## 7. Review of the implementation

- [x] 7.1 Independent review of the working-tree diff for security and correctness (2026-12-03), seven findings, all applied with tests: a film held as two library items is reported at its first failure of the run; a changed password is needed to lift the Serializd limit and one notification per account per hour is the floor; log lines name the host only; a cancelled run still reports; a reset during a send keeps the window lifted; the production transport is pinned to follow no redirect; a token that cannot be sent is reported as such. The page's address check was narrowed to the forms the server accepts
- [x] 7.2 Full unit suite after the fixes: 1,646 tests, 1,629 passed, 17 skipped as on main, 0 failed
- [x] 7.3 A test that a cancelled run still sends the films notification (`CancelledRun_StillNamesTheFilmItGaveUpOn`; the check at the top of the film loop now reports too)
- [x] 7.4 Security review gate on the committed diff (2026-12-03): pass with two notes, both accepted and recorded under Risks in the design (a token sent over `http`, now also explained in the README; the stored-token check ignoring the query string)
- [x] 7.5 Code-quality review gate on the committed diff (2026-12-03), applied: an invalid address in a save keeps the saved address and token instead of wiping them; an address with a login in it is refused; a run cancelled between films still reports; the registration test resolves the hosted service and checks it is the singleton; the design no longer mentions an interface that was not built. Accepted and recorded under Risks: the bounded wait on a send, and 403 counted as a rejected Serializd login
- [x] 7.6 Playwright run repeated on the final build (2026-12-04, throwaway Jellyfin 10.11.11 under base URL `/jellyfin` and 12.4.0, ntfy with access control): every step of 5.5 passed again on both; five half-formed addresses (`http://`, no host, a login in the address, a space in the host, no scheme) each showed the inline error and stored nothing; the refused test's log line named the server's host only
