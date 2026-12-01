# Database Setup

This directory contains database migrations and setup scripts.

## Entity Framework Core Migrations

### Creating a Migration

From the project root directory:

```bash
dotnet ef migrations add <MigrationName> --project db --startup-project api
```

Example:
```bash
dotnet ef migrations add InitialCreate --project db --startup-project api
```

### Applying Migrations

Migrations are automatically applied when the API starts up. However, you can manually apply them:

```bash
dotnet ef database update --project db --startup-project api
```

### Reverting Migrations

```bash
dotnet ef database update <PreviousMigrationName> --project db --startup-project api
```

### Removing Last Migration

```bash
dotnet ef migrations remove --project db --startup-project api
```

## Submission owner ID

`20261127050141_AddCreatedByUserIdToSubmissions` adds nullable
`submissions.created_by_user_id` with an index and makes `created_by` nullable.
Existing usernames are kept. `Down` throws `NotSupportedException`; roll forward only.

`created_by_user_id` is the owner. `created_by` is deprecated and used only by the
dev/test migration (`SubmissionOwnership:TransferFromUsername`), which claims
all matching live legacy rows when previous activity is listed. All individual
CRUD operations use user ID only. Production keeps the flag off.

Remaining legacy rows:

```sql
SELECT count(*) FROM submissions WHERE created_by_user_id IS NULL;
```

Once retired, a later migration drops `created_by` and makes
`created_by_user_id` non-null.
When scaffolding migrations, use valid API configuration so startup supplies
the runtime snake-case naming convention. Reject generated table/column renames
if EF falls back to an unconfigured context after a startup configuration error.

## Connection String

Default local development connection string:
```
Host=db;Port=5432;Database=probatedb;Username=probate;Password=probate123
```

## PostgreSQL Access

### Connect via Docker

```bash
docker exec -it jag-probate-db-1 psql -U probate -d probatedb
```

### Common PostgreSQL Commands

```sql
-- List tables
\dt

-- Describe table
\d+ submissions

-- Show submissions
SELECT * FROM submissions;

-- Exit
\q
```