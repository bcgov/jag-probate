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

### Legacy username fallback (dev/test only)

Older test data is owned by username (`CreatedBy`) with no user ID. When
`SubmissionOwnership:TransferFromUsername` is `true`, `SubmissionUsernameOwner`
is tried only after the user-ID lookup finds nothing. It matches rows with no
user ID and the caller's exact `preferred_username`.

- Read and delete: use the legacy row but do not claim it.
- Save (step upsert, submit): claim the row by setting `CreatedByUserId`.

The flag defaults to `false` and must stay off in production. Remove
`SubmissionUsernameOwner`, the option, and `SubmissionOwner.LegacyUsername`
once test data is migrated. See [db/README.md](../db/README.md#submission-owner-id).

All 18 controller endpoints were reviewed:

| Endpoints | Data scope |
| --- | --- |
| `GET /api/submissions`, `POST /api/submissions/draft` | Current user only |
| `GET`, `DELETE /api/submissions/{id}`, `POST /api/submissions/{id}/submit` | Ownership check before reading or changing application data |
| `GET /api/submissions/{publicId}/steps`, `GET .../compiled`, `GET`, `PUT .../{formId}` | Parent submission ownership check |
| `POST /api/report/generate-from-submission` | Renders caller-provided data; does not load stored applications |
| `GET /api/chefs/Auth`, `GET /api/chefs/Sidebar` | Shared form configuration/token for embedding; no stored application data |
| `GET /api/courtlocations` | Shared reference data |
| `GET /api/auth/user` | Current principal only |
| `GET /api/auth/login`, `GET /api/auth/logout`, `GET /api/auth/status` | Current session/login flow |
| `GET /api/health` | Public health response; no user data |

### Ownership validation

PostgreSQL migration tests run only when an isolated test database is set:

```powershell
$env:PROBATE_OWNERSHIP_TEST_CONNECTION_STRING = '<isolated test PostgreSQL connection>'
dotnet test api.tests\api.tests.csproj --filter "FullyQualifiedName~Submission"
```

Never point these tests at a shared or production database.
