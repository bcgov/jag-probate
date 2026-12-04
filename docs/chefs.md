# CHEFS Integration

The API integrates with [CHEFS (Common Hosted Form Service)](https://developer.gov.bc.ca/docs/default/component/chefs-techdocs/) to provide web-component auth tokens and the sidebar structure. Application data is stored only in our own database; the API does not create, update or delete CHEFS submissions. Credentials are configured per logical form; the API sends Basic Authentication using the CHEFS form GUID and that form's API key when requesting a token.

## Configuration

Copy `docker/.env.template` to `docker/.env` and set each form's variables. `docker-compose.yaml` maps these `.env` values onto the ASP.NET Core `Chefs__Forms__<key>__*` configuration keys.

| `.env` variable | Config key | Description |
| --- | --- | --- |
| `CHEFS_BASE_URL` | `Chefs__BaseUrl` | CHEFS app base URL |
| `CHEFS_FORM_<KEY>_FORMID` | `Chefs__Forms__<key>__FormId` | Actual CHEFS form GUID |
| `CHEFS_FORM_<KEY>_API_KEY` | `Chefs__Forms__<key>__ApiKey` | API key for that form |

Example: `CHEFS_FORM_DECEASED_FORMID` maps to `Chefs__Forms__form-deceased__FormId`.

Form GUIDs and API keys stay server-side. CHEFS credentials are attached only to approved form endpoints; other paths are rejected.

## Saving step data

`PUT /api/submissions/{publicId}/steps/{formId}` accepts only logical parent form
keys configured in `Chefs:Forms`. The route key takes precedence over the body
key. Matching is case-insensitive, and writes use the configured spelling so
case variants cannot create additional rows. CHEFS GUIDs, child-panel keys and
unknown keys are rejected with `400`. Authentication and submission ownership
checks remain required.

Each step's decoded `data` string is limited to **3,000,000 UTF-8 bytes (3 MB)**;
oversized data returns `413` without modifying the saved step or submission.
Form IDs and versions are limited to 100 and 50 characters respectively, matching
the database columns. Invalid field lengths return `400`; data is never truncated.

The HTTP request-body limit is **18,004,096 bytes** to accommodate worst-case JSON
string escaping (six bytes per data byte) and the DTO envelope. Both the API and
the nginx step URL location enforce this envelope limit. Other nginx locations
keep their existing limits. Rebuild and deploy both API and web runtime images;
any additional ingress/proxy must permit this envelope for step saves.

These are write-time checks, not a data migration. Existing rows remain readable
and compiled as before. Before rollout, check the target environment for
unknown/retired keys, case variants or collisions, oversized steps, and legacy
drafts stored only in `submissions.submission_data`. Such drafts may require
remediation before their next save. No draft-count or cumulative-storage quota
is introduced by these checks.

## Legacy CHEFS submissions

The `submissions.chefs_submission_id` column was dropped by migration `DropChefsSubmissionIdFromSubmissions`. Back up or export any IDs you still need before applying that migration to a shared environment; CHEFS submissions created by the earlier direct-to-CHEFS flow must be cleaned up manually through CHEFS admin tooling.
