# sync-failure-notifications Specification

## Purpose
Optional ntfy push notifications to the admin when syncing stops: a paused Letterboxd login, a rejected Serializd login, or films given up on. Shipped in v2.16.0 (#210).
## Requirements
### Requirement: Notifications are off until the admin sets an address
The plugin SHALL send push notifications only when an administrator has saved a notification address. The address SHALL be an absolute `http` or `https` URL. The settings page SHALL refuse to save any other value and SHALL show an error beside the field; a save that reaches the server with any other value SHALL store no address. With no address saved, the plugin SHALL make no notification request of any kind.

#### Scenario: Nothing configured
- **WHEN** no notification address is saved and a Letterboxd login is paused
- **THEN** no notification request is made, and the activity-log entry is written as before

#### Scenario: Invalid address typed in the page
- **WHEN** an admin enters `ftp://example.com/topic` or `not a url` as the address and presses Save
- **THEN** nothing is saved and an error is shown beside the address field

#### Scenario: Invalid address sent straight to the server
- **WHEN** a configuration save reaches the server with `ftp://example.com/topic` as the address
- **THEN** that address is not stored, the address and token saved before stay as they were, a warning is logged, and no notification is ever sent to it

#### Scenario: Address with a login in it
- **WHEN** `https://user:password@ntfy.example.com/topic` is given as the address
- **THEN** it is refused like any other invalid address

#### Scenario: Address removed
- **WHEN** the admin clears the address and a login is then rejected
- **THEN** no notification request is made

### Requirement: A paused Letterboxd login sends one notification
When an account's Letterboxd login breaker opens, the plugin SHALL send one notification, in addition to the activity-log entry, whichever entry point caused it. While the breaker stays open the plugin SHALL NOT send another for that account.

#### Scenario: Breaker opens
- **WHEN** an account's third consecutive Letterboxd login failure opens its breaker and an address is saved
- **THEN** exactly one notification is sent, marked high priority, naming the Jellyfin user and the Letterboxd username and saying syncing is paused until the login is updated

#### Scenario: Later runs while paused
- **WHEN** ten further runs skip the paused account
- **THEN** no further notification is sent

#### Scenario: Paused again after being fixed
- **WHEN** the login is re-saved, works, and weeks later fails three times in a row again
- **THEN** a new notification is sent

### Requirement: A rejected Serializd login sends at most one notification a day
When Serializd refuses an account's login with HTTP 401 or 403, the plugin SHALL send a notification, at most once per account per 24 hours. Saving a different password for that account SHALL lift the daily limit, but the plugin SHALL never send more than one such notification per account per hour. A login that fails for any other reason (timeout, refused connection, 429, 5xx) SHALL NOT send one.

#### Scenario: Login rejected
- **WHEN** Serializd answers an account's login with 401 and an address is saved
- **THEN** one high-priority notification is sent naming the Jellyfin user

#### Scenario: Rejected again the same day
- **WHEN** the same account's login is rejected on five more runs within 24 hours
- **THEN** no further notification is sent

#### Scenario: Still rejected the next day
- **WHEN** the same account's login is rejected again more than 24 hours after the last notification
- **THEN** one notification is sent

#### Scenario: Serializd is unreachable
- **WHEN** an account's login times out or Serializd answers 503
- **THEN** no notification is sent

#### Scenario: Wrong password in the login check
- **WHEN** a user presses "Verify" in the settings form with a wrong Serializd password
- **THEN** no notification is sent

#### Scenario: Two runs at the same moment
- **WHEN** a real-time sync and a scheduled sync both have the same account's login rejected at the same time
- **THEN** one notification is sent

#### Scenario: Password changed, still wrong
- **WHEN** a different password is saved for the account an hour after a notification and the next login is rejected
- **THEN** a notification is sent

#### Scenario: Passwords saved over and over
- **WHEN** a user saves a new wrong password every ten minutes and each is rejected
- **THEN** at most one notification is sent in any hour

#### Scenario: Same password saved again
- **WHEN** the password already stored is typed and saved again, and the login is rejected inside 24 hours of the last notification
- **THEN** no notification is sent

### Requirement: Films the plugin gives up on send one notification per account per run
When a failed sync takes a film across the give-up threshold for an account, the plugin SHALL include that film in one notification for that account at the end of the run, whether the run was scheduled or a real-time playback sync. Two accounts with films given up on in the same run SHALL each get their own notification. A film SHALL be named once, in the run where it crossed the threshold, and never in later runs. The notification SHALL name at most 10 films and state how many more there are.

#### Scenario: One film crosses the threshold
- **WHEN** a film's third consecutive "not found" failure is recorded for an account
- **THEN** one default-priority notification names the Jellyfin user, the Letterboxd username and the film

#### Scenario: Several films in one run
- **WHEN** three films cross the threshold for the same account in one run
- **THEN** one notification names all three

#### Scenario: Two accounts in one run
- **WHEN** one film crosses the threshold for each of two accounts in the same run
- **THEN** two notifications are sent, one per account

#### Scenario: More than ten
- **WHEN** fourteen films cross the threshold for one account in one run
- **THEN** one notification names ten of them and says there are 4 more

#### Scenario: Film held as two library items
- **WHEN** a film that is in the library twice fails twice in a run and crosses the threshold on the first of those failures
- **THEN** the notification names it once

#### Scenario: Run cancelled after a film was given up on
- **WHEN** a film crosses the threshold and the run is then cancelled
- **THEN** the notification for that film is still sent

#### Scenario: Later runs
- **WHEN** later runs skip a film already given up on
- **THEN** no notification names it again

#### Scenario: An outage is not giving up
- **WHEN** every film in a run fails and the run is marked as an outage
- **THEN** no film notification is sent

### Requirement: Notifications never carry secrets or addresses
A notification's title and body SHALL contain only: fixed text, a Jellyfin user name, a Letterboxd username, a date, and film titles with years. They SHALL NOT contain a password, cookie, access token, Serializd email address, or error text returned by a service. The record the plugin keeps of sent notifications SHALL NOT contain an email address.

#### Scenario: Serializd message
- **WHEN** a Serializd login for `person@example.com` is rejected
- **THEN** the notification names the Jellyfin user and does not contain `person@example.com`

#### Scenario: Error text is left out
- **WHEN** a Letterboxd login fails with an error message that includes part of a response body
- **THEN** the notification contains none of that message

#### Scenario: Stored record
- **WHEN** a Serializd notification has been sent and the plugin's record of it is read from disk
- **THEN** it contains no email address

### Requirement: A failed notification changes nothing else
Sending a notification SHALL NOT fail or change the result of the sync that raised it, SHALL happen after that sync's writes, and SHALL add at most 10 seconds per account per run. A failure to send SHALL be logged with the notification server's host only, never the topic, a query string or the access token, and SHALL NOT be recorded as sent. A notification request SHALL NOT follow a redirect.

#### Scenario: Notification server is down
- **WHEN** the notification request cannot connect
- **THEN** the sync finishes with the same result, a warning is logged, and the breaker and history are unchanged

#### Scenario: Notification server is slow
- **WHEN** the notification server does not answer
- **THEN** the request is abandoned after 10 seconds and the sync continues

#### Scenario: Notification server redirects
- **WHEN** the notification server answers with a redirect to another address
- **THEN** nothing is sent to that address, and the send counts as refused

#### Scenario: Topic name stays out of the log
- **WHEN** a send to `https://ntfy.sh/a-private-topic` fails
- **THEN** the log line names `https://ntfy.sh` and does not contain `a-private-topic`

#### Scenario: Failed send is retried by the limit
- **WHEN** a Serializd notification fails to send and the login is rejected again on the next run
- **THEN** a notification is attempted again, because the first was never recorded as sent

### Requirement: The access token is a write-only stored secret
The optional access token SHALL be encrypted on disk and SHALL NOT appear in any response; responses SHALL carry only whether one is saved. A save with a blank token SHALL keep the stored token, a typed token SHALL replace it, and an explicit remove SHALL drop it. When the saved address changes and no token is typed in the same save, the stored token SHALL be dropped.

#### Scenario: Reading the configuration
- **WHEN** an admin loads the plugin configuration with a token saved
- **THEN** the response says a token is saved and does not contain it

#### Scenario: Saving without retyping
- **WHEN** an admin saves the Integrations tab with the token field blank and the address unchanged
- **THEN** the stored token is kept

#### Scenario: Removing
- **WHEN** an admin ticks "Remove saved token" and saves
- **THEN** no token is stored and later notifications are sent without one

#### Scenario: Address changed
- **WHEN** an admin changes the address and leaves the token field blank
- **THEN** the stored token is dropped and is not sent to the new address

### Requirement: An admin can send a test notification
The plugin SHALL offer an administrator-only action that sends a test notification to the address in the form, and reports whether it was accepted. A blank token in the form SHALL use the stored token only when the form's address is the stored address. The reply SHALL describe a failure in fixed terms and SHALL NOT include the remote server's response body.

#### Scenario: Test succeeds
- **WHEN** an admin presses "Send test" with a working address
- **THEN** a test notification arrives and the page says it was sent

#### Scenario: Test fails
- **WHEN** the address refuses the request with 403
- **THEN** the page says the server refused it with status 403, and shows nothing from the response body

#### Scenario: Token that cannot be sent
- **WHEN** the token holds a space or a line break
- **THEN** nothing is sent and the page says the token cannot be sent

#### Scenario: Stored token and a different address
- **WHEN** an admin types a new address, leaves the token blank and presses "Send test"
- **THEN** the request is sent without the stored token

#### Scenario: Non-admin caller
- **WHEN** a user without administrator rights calls the test action
- **THEN** the request is refused and nothing is sent

