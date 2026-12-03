# Household Provider Contract

## Connect and renew

DoIt's consent flow uses `POST /api/integrations/household/v1/authorize` under
the normal signed-in session. Household exchanges the one-time code using PKCE S256
at `POST /api/integrations/household/v1/token`. Set `HouseholdIntegration__RedirectUris`
to the exact callback URI registered for `doit` in Household. Access tokens use
the Household-specific authentication scheme and the granted scopes.

The token endpoint accepts `persistentRefreshGrant: true` during code exchange
or when renewing a valid refresh token. A true response flag means the refresh
credential has no time-based expiry and is returned unchanged on renewal;
`refreshExpiresIn` still carries the legacy interval for older clients. Access
tokens keep their short lifetime. An expired or revoked grant cannot be upgraded.
`POST /api/integrations/household/v1/revoke` can revoke either kind of grant.
Without opt-in, new grants keep the existing expiry and rotation rules.

## Tasks and calendar

`GET /api/integrations/household/v1/now` accepts optional `date=YYYY-MM-DD` and optional `timeZoneId` query values under the `tasks.read` scope. `timeZoneId` may be an IANA or Windows identifier supported by .NET. Invalid identifiers return `400 { "code": "invalid_time_zone", "message": "Time zone is invalid." }`.

When `date` is omitted, DoIt derives the response date from the current instant in `timeZoneId`; when both values are omitted it uses UTC. An explicit date is never shifted by the requested timezone.

Every task item preserves `recurrenceType`, `assignmentMode`, `assigneeNames`, `timeZoneId`, and the nullable UTC `completedAt` timestamp. Occurrence actions return `occurrenceId`, `taskId`, `occurrenceDate`, and `occurrenceStatus`.

Integration access remains bound to the connected DoIt user. An admin's integration token does not gain normal DoIt admin visibility or action rights over another user's exclusively assigned task.
