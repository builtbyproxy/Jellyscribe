## ADDED Requirements

### Requirement: A viewing with no listed diary entry gets one new entry
When reviews of the same viewing are sent together for the same Letterboxd member and Letterboxd lists no diary entry for that date, the plugin SHALL post one new entry, whichever Jellyfin users sent them. For two minutes after the plugin posts an entry with a review, a review of that film on that date for that member SHALL be refused as already reviewed while the entry list does not show the new entry, and SHALL NOT replace the review when it does.

#### Scenario: Two Jellyfin users on one Letterboxd account review an unlisted viewing together
- **WHEN** two Jellyfin users linked to the same Letterboxd account each send a review of the same viewing at the same moment, and Letterboxd lists no entry for that viewing
- **THEN** one review is posted as a new entry on the viewing date, and the other is refused with the result that says the entry already has a review

#### Scenario: The new entry is listed without its review
- **WHEN** a second review of the viewing is sent within two minutes, and Letterboxd's list shows the new entry without a review
- **THEN** nothing is sent to change the entry and the result says the entry already has a review

#### Scenario: The first post fails
- **WHEN** the first of two reviews sent together is not accepted by Letterboxd
- **THEN** the second is posted as a new entry

#### Scenario: After the two minutes
- **WHEN** more than two minutes have passed since the entry was posted and Letterboxd still lists no entry for that date
- **THEN** a review of that viewing is posted as a new entry

#### Scenario: A different film
- **WHEN** a review of another film is sent for the same Letterboxd member while the first is still being handled
- **THEN** it is handled without waiting for the first
