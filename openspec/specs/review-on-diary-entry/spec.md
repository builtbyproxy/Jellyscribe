# review-on-diary-entry Specification

## Purpose
A review of a film already in the Letterboxd diary goes on that viewing's entry and never replaces a review the entry already has, including one this server added moments ago that Letterboxd's entry list does not show yet (the entry behaviour shipped in #158; the lag rule in v2.16.1, #217). Reviews of one film for one Letterboxd member are added one at a time, so Jellyfin users sharing an account cannot overwrite each other (v2.16.2, #221). A viewing with no listed entry gets one new entry however many reviews of it are sent together (v2.16.3, #223).

## Requirements

### Requirement: A review of a logged film goes on that viewing's diary entry
When a member reviews a film that the plugin has already logged to their Letterboxd diary, the plugin SHALL add the review to the diary entry for that viewing date through Letterboxd's API and SHALL NOT create a second entry. An entry that already has a review SHALL NOT be written over: the review is refused and the member is told the entry already has one.

#### Scenario: Entry without a review
- **WHEN** a review is sent for a film whose diary entry on the viewing date has no review
- **THEN** the review is added to that entry and no new entry is created

#### Scenario: Entry that already has a review
- **WHEN** a review is sent for a film whose diary entry on the viewing date already shows a review
- **THEN** nothing is sent to change the entry and the result says the entry already has a review

### Requirement: A review the plugin just added is kept while Letterboxd's entry list lags
For two minutes after Letterboxd accepts a review the plugin added to a diary entry, the plugin SHALL treat that entry as reviewed even when Letterboxd's entry list does not show the review. An update Letterboxd did not accept SHALL NOT mark the entry as reviewed.

#### Scenario: Second review while the list is stale
- **WHEN** a review was added to an entry, and a second review of the same viewing is sent while Letterboxd's list still shows that entry without a review
- **THEN** no update is sent and the result says the entry already has a review

#### Scenario: A second sign-in of the same account
- **WHEN** the second review is sent through a different session of the same Letterboxd account on the same server
- **THEN** it is refused the same way

#### Scenario: Two entries on the same date
- **WHEN** two entries are on the viewing date, the plugin just reviewed one, and the list shows neither with a review
- **THEN** the review goes on the other entry

#### Scenario: Failed update
- **WHEN** Letterboxd answers the update with an error status or an Error message
- **THEN** the entry is not remembered as reviewed, and a later review of it is sent

#### Scenario: After the two minutes
- **WHEN** more than two minutes have passed since the review was added
- **THEN** the entry list alone decides whether the entry has a review

### Requirement: Reviews are added to a member's diary entries for a film one at a time
On one server, the plugin SHALL add reviews to existing diary entries of the same film for the same Letterboxd member one at a time, whichever Jellyfin user sent them, so that a review on an entry is never written over by another that was sent at the same moment. Reviews of other films, or for other Letterboxd members, SHALL NOT wait on it.

#### Scenario: Two Jellyfin users on one Letterboxd account review the same viewing together
- **WHEN** two Jellyfin users linked to the same Letterboxd account each send a review of the same viewing at the same moment, and Letterboxd lists one entry for that viewing
- **THEN** one review is added to the entry, and the other is refused with the result that says the entry already has a review

#### Scenario: A different film
- **WHEN** a review of another film is sent for the same Letterboxd member while the first is still being added
- **THEN** it is handled without waiting for the first

#### Scenario: The first review fails
- **WHEN** the first of two reviews sent together is not accepted by Letterboxd
- **THEN** the second is sent and added to the entry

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
