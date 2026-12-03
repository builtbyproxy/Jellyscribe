## ADDED Requirements

### Requirement: Shows being watched are listed as Currently watching
After the plugin logs an episode of a show to a Serializd account, and the plugin has not yet sent any show status for that user, account and show, and the show is not finished (see "Finished shows are marked Watched"), the plugin SHALL add the show to that account's "Currently watching" list. It SHALL do so once per user, account and show, from both the real-time path and the scheduled sync, and SHALL remember that it did across restarts.

#### Scenario: First episode of a show
- **WHEN** a user finishes S1E1 of a show the plugin has sent no status for, and the episode log succeeds
- **THEN** the show is added to the account's Currently watching list, and the plugin records that it was

#### Scenario: Later episodes send nothing more
- **WHEN** the same user then finishes S1E2 of that show
- **THEN** the episode is logged and no Currently watching request is made

#### Scenario: Two accounts of one user
- **WHEN** a user with two enabled Serializd accounts finishes the first episode of a show
- **THEN** each account's Currently watching list gains the show, and each is recorded separately

#### Scenario: Old history alone does not list a show
- **WHEN** the scheduled sync runs and an account has history for an unfinished show, but no episode of it is logged in this run
- **THEN** the show is not added to Currently watching

### Requirement: Finished shows are marked Watched
The plugin SHALL treat a show as finished for a user only when all of these hold: Jellyfin reports the series as ended; Serializd lists at least one regular season for the show and an episode count for each; and for every regular season Serializd lists, the user has played at least that many distinct episodes of the season in Jellyfin. Specials (season 0) SHALL be ignored. For a show Serializd lists as a single season while Jellyfin has several, the comparison SHALL use the total of played regular episodes against that one season's count. When any input is missing or cannot be read, the show is not finished.

When a show is finished and the plugin has not marked it Watched for that user and account, the plugin SHALL mark the show Watched on Serializd and then remove it from Currently watching, once, and SHALL remember that it did across restarts. The removal SHALL be sent whether or not the plugin added the show to Currently watching.

#### Scenario: Last episode of an ended show
- **WHEN** a user finishes the final episode of an ended show whose every regular episode Serializd lists is now played
- **THEN** the show is marked Watched on Serializd and removed from Currently watching

#### Scenario: Caught up on a show still airing
- **WHEN** a user has played every released episode of a show Jellyfin reports as continuing
- **THEN** the show is not marked Watched and stays on Currently watching

#### Scenario: Library holds fewer episodes than Serializd lists
- **WHEN** an ended show has five seasons on Serializd, the Jellyfin library holds two, and the user has played both in full
- **THEN** the show is not marked Watched

#### Scenario: Episode count unavailable
- **WHEN** Serializd gives no episode count for one regular season of an ended show
- **THEN** the show is not marked Watched

#### Scenario: Single-season listing
- **WHEN** Serializd lists an ended show as one season of 24 episodes, Jellyfin has it as two seasons of 12, and the user has played all 24
- **THEN** the show is marked Watched

#### Scenario: Specials are ignored
- **WHEN** every regular episode of an ended show is played and its specials are not
- **THEN** the show is marked Watched

#### Scenario: Finished show the user listed by hand
- **WHEN** a show the plugin never added to Currently watching is found finished
- **THEN** it is marked Watched and a removal from Currently watching is still sent

#### Scenario: Rewatch after Watched
- **WHEN** a user plays an episode of a show the plugin already marked Watched
- **THEN** the episode is logged and no status request is made

### Requirement: Shows finished earlier are marked Watched by the scheduled sync
The scheduled Serializd sync SHALL check each show the account has episode history for and that the plugin has not finished marking Watched, and SHALL mark the finished ones Watched and remove them from Currently watching without requiring a new play. It SHALL never add a show to Currently watching from this check. It SHALL decide from Jellyfin data alone which shows cannot be finished, and SHALL make no Serializd request for those; that shortcut SHALL only ever skip a show and SHALL never mark one.

For this check the sync SHALL make at most 25 Serializd show reads per account per run, taking never-checked shows first and then the least recently checked, SHALL NOT read again within 7 days a show it read and found unfinished, SHALL stop when the run is cancelled, and SHALL start no further show after 5 minutes.

#### Scenario: Show finished before the feature existed
- **WHEN** the scheduled sync runs for an account whose history holds an ended, fully played show with no status sent
- **THEN** the show is marked Watched on Serializd and a removal from Currently watching is sent

#### Scenario: Unfinished show costs no request
- **WHEN** the scheduled sync checks a show Jellyfin reports as continuing, or one with an unplayed episode in the library
- **THEN** no Serializd request is made for that show

#### Scenario: Large backlog is spread out
- **WHEN** an account has 60 shows that pass the Jellyfin-only check
- **THEN** the run reads at most 25 of them from Serializd, and the next run reads 25 others

#### Scenario: Shows that can never finish do not block the rest
- **WHEN** an account has 30 ended shows whose library copies are fully played but shorter than Serializd's listing, and 10 shows that are finished
- **THEN** within two runs every finished show has been marked Watched, and none of the 30 is read a second time inside 7 days

#### Scenario: Unfinished history is not listed
- **WHEN** the scheduled sync checks a show with old history that is not finished
- **THEN** it is not added to Currently watching

#### Scenario: Run is cancelled
- **WHEN** the server shuts down while the check is part way through its list
- **THEN** the check stops without starting another show

### Requirement: Show status follows the account's sync rules and never affects the episode log
Show status SHALL be sent only for enabled Serializd accounts, and never for a show in a library the account excludes. A status request that fails SHALL NOT fail, delay or undo the episode log, SHALL NOT write a failed row to the activity list, and SHALL be attempted again on a later run. The plugin SHALL record a status as sent only after Serializd accepted the request.

#### Scenario: Excluded library
- **WHEN** an episode is in a library the account excludes
- **THEN** no status request is made for its show, as no episode log is made

#### Scenario: Status request fails
- **WHEN** the episode log succeeds and the Currently watching request then fails
- **THEN** the episode stays logged with a success row, the failure is logged, nothing is recorded as sent, and the next logged episode of that show tries again

#### Scenario: Removal fails after Watched succeeded
- **WHEN** the Watched request succeeds and the removal from Currently watching fails
- **THEN** the show is recorded as Watched with its removal outstanding, and the next scheduled sync retries only the removal, even if no further episode of the show is played

#### Scenario: Two finishes of one show at the same moment
- **WHEN** two playback-finished events for the first two episodes of a show are handled at the same time
- **THEN** both episodes are logged and exactly one Currently watching request is made

#### Scenario: Letterboxd is unaffected
- **WHEN** every Serializd status request fails
- **THEN** film syncing to Letterboxd behaves as if none had been made
