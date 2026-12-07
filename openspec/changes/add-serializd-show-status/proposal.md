# Proposal: add-serializd-show-status

## Why

Jellyscribe marks episodes watched on Serializd and writes diary logs, but it never touches a show's status. A Serializd profile has two show lists that people use to see where they are: "Currently watching" and "Watched". Today both stay empty for shows watched through Jellyfin unless the user sets them by hand on serializd.com, so the profile says less than the watch history the plugin already sent. No GitHub issue exists.

## What Changes

- When Jellyscribe logs an episode of a show for a Serializd account and that show has no status from the plugin yet, it adds the show to the account's "Currently watching" list.
- When a show has ended and the user has played every episode Serializd lists for it, Jellyscribe marks the show "Watched" on Serializd and takes it off "Currently watching".
- The scheduled Serializd sync also checks shows the account already has history for, so shows finished before this release move to "Watched" without another play.
- A status update that fails is retried on a later run. It never fails, delays, or undoes the episode log it followed.
- Status updates follow the same account rules as episode logs: only enabled accounts, and never for a show in a library the account excludes.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `serializd-sync`: gains requirements for the "Currently watching" and "Watched" show status.

## Impact

- `LetterboxdSync/Serializd/ISerializdService.cs` and `SerializdApiClient.cs`: three new operations (add to Currently watching, remove from it, mark a show Watched) and one read (the seasons Serializd lists for a show, with their episode counts).
- New `LetterboxdSync/Serializd/SerializdShowStatus.cs` (the pure rule), `SerializdShowStatusUpdater.cs` (the calls and state changes both entry points use) and `SerializdShowStatusStore.cs` (one state per user, account and show).
- `LetterboxdSync/PlaybackHandler.cs` (`HandleEpisodeAsync`) and `LetterboxdSync/Serializd/SerializdSyncRunner.cs`: call the updater after a successful episode log; the runner also runs the check for shows with earlier history.
- `LetterboxdSync/Serializd/SerializdSyncHistory.cs`: one new read, the shows an account has episode history for.
- More Serializd traffic: at most one show read per status decision, shared with the read the episode log already makes in the same run.
- Tests in `SerializdSyncRunnerTests`, `SerializdSyncRunnerCatchUpTests`, `SerializdPlaybackTests`, `SerializdApiClientTests`, and new `SerializdShowStatusTests`, `SerializdShowStatusUpdaterTests` and `SerializdShowStatusStoreTests`. A live check against the Serializd test account before the write shapes are relied on.
- Ships a minor release: version bump, `## Release notes`, `release-notes.ts` entry, README feature list.

## Non-goals

- Reading show status back from Serializd into Jellyfin.
- Setting "Currently watching" when playback starts. The plugin acts on finished plays only, so a show sampled for two minutes is not listed.
- Putting a show back on "Currently watching" after it was marked "Watched" (a rewatch leaves the status alone).
- Any other Serializd list or status (paused, dropped, custom lists).
- A new account setting. Status follows the account's existing sync switch.
- Activity rows for status changes. They are logged, not listed on the dashboard.
- Films and Letterboxd.
