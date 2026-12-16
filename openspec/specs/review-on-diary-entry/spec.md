# review-on-diary-entry Specification

## Purpose
A review of a film already in the Letterboxd diary goes on that viewing's entry and never replaces a review the entry already has, including one this server added moments ago that Letterboxd's entry list does not show yet (the entry behaviour shipped in #158; the lag rule in v2.16.1, #217).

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

