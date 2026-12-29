## ADDED Requirements

### Requirement: A rating given shortly after a logged watch also rates that diary entry
When a rating change is pushed for an account and this server logged a watch of the film for that account within the last two days, the plugin SHALL also put the rating on that viewing's diary entries that have no rating or still carry the value it last pushed, through the official API, changing nothing else on the entry. An entry rated any other value SHALL be left alone. A failure to rate the entry SHALL be logged and SHALL NOT retry the push or record a sync failure.

#### Scenario: Rate a film right after it ends
- **WHEN** a film is watched to the end, the playback sync logs it to the diary without a rating, and seconds later the user rates it 8/10
- **THEN** the member's Letterboxd film rating becomes 4 stars and the diary entry for that day shows 4 stars

#### Scenario: Change the rating the same day
- **WHEN** the diary entry already carries the 4 stars this server pushed and the user changes the Jellyfin rating to 6/10
- **THEN** the film rating and the diary entry both become 3 stars

#### Scenario: Entry rated on Letterboxd
- **WHEN** the user rated the diary entry 2.5 stars on Letterboxd and then rates the film 8/10 in Jellyfin
- **THEN** the film rating becomes 4 stars and the diary entry keeps 2.5 stars

#### Scenario: Rating long after the watch
- **WHEN** the watch was logged more than two days before the user rates the film
- **THEN** only the film rating changes

#### Scenario: The entry cannot be rated
- **WHEN** Letterboxd refuses the diary entry update
- **THEN** the film rating stays pushed, a warning is logged, and nothing is retried or recorded as a failure
- **AND** the entry keeps its old rating until the user changes the Jellyfin rating again

### Requirement: A rating carried by a logged watch counts as pushed
When either export path logs a watch whose diary entry carries a rating and Letterboxd accepts it, the plugin SHALL record that rating as the last value pushed for that account and film, so a later rating change can follow that entry.

#### Scenario: Rated before the first play, changed after
- **WHEN** the user rated the film 8/10 before watching, the playback sync logged the watch with 4 stars, and the next day the user changes the rating to 6/10
- **THEN** the film rating and the diary entry both become 3 stars
