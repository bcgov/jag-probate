# API Documentation

## Overview

The Probate API is a RESTful service built with .NET 10 and Entity Framework Core.

## Base URL

Local Development: `http://localhost:5000`

## Application ownership

Submissions are owned by the Keycloak user ID (`sub`, or the mapped
`ClaimTypes.NameIdentifier`), stored in `CreatedByUserId`. Requests without a
user ID return `401`. Foreign, missing, and soft-deleted submissions return `404`.
New drafts store only the user ID.

### Legacy username migration (dev/test only)

Older test data is owned by username (`CreatedBy`) with no user ID. When
`SubmissionOwnership:TransferFromUsername` is `true`, listing previous activity
(`GET /api/submissions`) retrieves live rows owned by user ID or by an exact
`preferred_username` match with no user ID. `SubmissionUsernameOwner` claims all
matching legacy rows in one guarded save before returning the collection.

All individual reads, creates, saves, and deletes use user ID only. A legacy
application must be claimed by listing previous activity before it can be opened
or autosaved. No CRUD endpoint falls back to username or claims ownership.

The flag defaults to `false` and must stay off in production. Remove
`SubmissionUsernameOwner`, the option, and `SubmissionOwner.LegacyUsername`
once test data is migrated. See [db/README.md](../db/README.md#submission-owner-id).

All 19 controller endpoints were reviewed:

| Endpoints | Data scope |
| --- | --- |
| `GET /api/submissions`, `POST /api/submissions/draft` | Current user only |
| `GET`, `DELETE /api/submissions/{id}`, `POST /api/submissions/{id}/submit` | Ownership check before reading or changing application data |
| `GET /api/submissions/{publicId}/steps`, `GET .../compiled`, `GET`, `PUT .../{formId}` | Parent submission ownership check |
| `POST /api/report/generate-from-submission` | Renders caller-provided data; does not load stored applications |
| `GET /api/chefs/Auth`, `GET /api/chefs/Sidebar` | Shared form configuration/token for embedding; no stored application data |
| `GET /api/courtlocations` | Shared reference data |
| `GET /api/auth/user` | Current principal only |
| `GET /api/auth/login`, `POST /api/auth/logout`, `GET /api/auth/status`, `GET /api/auth/csrf` | Current session/login flow |
| `GET /api/health` | Public health response; no user data |

### CSRF protection

`SameSite=Lax` on the auth cookie does not stop requests from other `*.gov.bc.ca`
sites, because `gov.bc.ca` is not on the public suffix list. Unsafe requests
(POST/PUT/PATCH/DELETE) therefore have two more checks:

- **Anti-forgery token.** A global filter (`ValidateAntiforgeryTokenFilter`) needs
  an `X-XSRF-TOKEN` header that matches the HttpOnly `Probate.Antiforgery`
  cookie and the signed-in user. The web client gets the token from
  `GET /api/auth/csrf` and adds it in `HttpService`. A rejected token returns
  400 with `X-Antiforgery-Failed: true`.
- **Same-origin check.** `SameOriginRequestMiddleware` returns 403 when
  `Sec-Fetch-Site` is not `same-origin`/`none`, or, without that header, when
  `Origin` is neither the request's own origin nor in `Cors:AllowedOrigins`.
  The OIDC callback is exempt.

`POST /api/auth/logout` is the only action with `[IgnoreAntiforgeryToken]`. It
checks the token itself for signed-in users and skips the check after the
session expires (idle logout), when no session is left to forge against.
A test makes sure no other action opts out.

### Ownership validation

PostgreSQL migration tests run only when an isolated test database is set:

```powershell
$env:PROBATE_OWNERSHIP_TEST_CONNECTION_STRING = '<isolated test PostgreSQL connection>'
dotnet test api.tests\api.tests.csproj --filter "FullyQualifiedName~Submission"
```

Never point these tests at a shared or production database.
