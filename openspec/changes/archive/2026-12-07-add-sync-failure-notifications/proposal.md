# Proposal: add-sync-failure-notifications

## Why

When syncing stops for an account, nothing reaches the person who can fix it. A paused Letterboxd login writes one entry to Jellyfin's activity log and shows a badge on the Jellyscribe dashboard; a rejected Serializd login and a film the plugin gives up on appear only in the server log. All three are found by someone who happens to look, often weeks later, with a gap in the diary by then. No GitHub issue exists.

## What Changes

- The admin can enter a notification address (an ntfy topic URL) and an optional access token on the Integrations tab. With no address saved, nothing is sent and nothing changes.
- Jellyscribe sends one push notification when:
  - a Letterboxd account's login keeps failing and its syncing is paused,
  - Serializd rejects an account's login,
  - a run gives up on one or more films after repeated failures.
- Each notification says which Jellyfin user and which service are affected and what to do. It never contains a password, cookie, token, Serializd email address or raw error text.
- Repeats are limited: a paused Letterboxd login notifies once per pause, a rejected Serializd login at most once a day per account, and a film once when it is given up on.
- A "Send test" button sends a test notification with the values in the form.
- The access token is stored like the other secrets: encrypted on disk, never returned to the browser, kept when the field is left blank, removable with a checkbox.
- A notification that cannot be sent is logged and changes nothing else.

## Capabilities

### New Capabilities

- `sync-failure-notifications`: the optional push notifications the plugin sends to an admin-configured address when an account's login is paused or rejected, or films are given up on.

### Modified Capabilities

None. The activity-log entry in `auth-circuit-breaker` stays as it is; the push notification is sent in addition.

## Impact

- `LetterboxdSync/Configuration/PluginConfiguration.cs`: `NotificationUrl`, and a write-only, encrypted `NotificationToken` with `HasNotificationToken` and `ClearNotificationToken`. `Configuration/SecretMerge.cs` gains the token.
- New `LetterboxdSync/Notifications/`: the sender, the message texts, and a small persisted record of what was sent when.
- `LetterboxdSync/AuthBreaker.cs` (inside the method that already writes the activity-log entry), `LetterboxdSync/Serializd/SerializdServiceFactory.cs` (the one place Serializd sync logins go through), and the end of a run in `LetterboxdSyncRunner` and of a failed film in `PlaybackHandler`: one call each. `SyncHistory` gains a failure-streak lookup with a cut-off time.
- `LetterboxdSync/Api/LetterboxdController.cs`: an admin-only `Notifications/Test` action, added to `ControllerAuthorizationTests`.
- `LetterboxdSync/Web/configPage.html`: a Notifications panel on the Integrations tab. The user page is unchanged.
- A new outbound destination, chosen by the admin and off until they set it. README and the privacy notes say what is sent and where.
- Tests for the sender, the limits, the messages, the secret handling, the endpoint and the markup.
- Ships a minor release: version bump, `## Release notes`, `release-notes.ts` entry, before and after screenshots of the Integrations tab.

## Non-goals

- Services other than ntfy (email, Discord, Slack, Gotify, generic webhooks).
- Notifications to individual users. One address, set by the admin.
- A notification when a problem clears.
- Notifications for single failed films, rate limits, outages, watchlist or Seerr problems.
- A Serializd login breaker. Serializd logins are not paused by this change; only the notification is added.
- Changing or replacing the activity-log entry and dashboard badge for a paused Letterboxd login.
- Reporting whether notifications are in use through telemetry.
