## ADDED Requirements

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
