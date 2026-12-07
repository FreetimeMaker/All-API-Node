# All API

## This Repo is sponsored by:

[![Sponsor](https://readme.cash/i/49druo4hvl.svg)](https://readme.cash/c/49druo4hvl)

The central backend for Freetime Maker services, built with TypeScript, Express.js and Node.js 24 LTS. Supabase provides the database and authentication.

## Services

| Service | Description |
| --- | --- |
| **GeoWeather** | OAuth callback and deep-link support |
| **Wallora** | Wallpaper catalog, purchases, and platform-aware pricing |
| **Auth** | Supabase OAuth login/logout for the dashboard |
| **Luma Store** | App and game catalog, ratings, favorites, and Fastlane metadata |
| **MD-Blog** | Blog posts and categories |

## Local development

```sh
npm ci
npm run dev
```

The server reads `.env` and defaults to port 3000. Use `PORT` to override it.

## Build and validation

```sh
npm run typecheck
npm test
npm run build
npm start
```

Production code lives in `.ts` files. TypeScript compiles it to CommonJS in
`dist/`; existing JavaScript tests are copied there and run against the compiled
modules. The build also copies images to `dist/assets` and `public/assets`.
Database rows without generated Supabase schema types remain permissively typed;
full strict mode is not enabled yet.

## Vercel hosting

Vercel supports the Express entry point `src/index.ts` directly. The included
`vercel.json` selects Express and runs `npm run build`. Select Node.js 24 and
install development dependencies during the build (`npm ci`, not
`npm ci --omit=dev`). No custom rewrites or separate API wrapper are needed.
The exported Express application handles the existing routes and `/api` aliases.
Vercel serves the generated `public/assets` directory through its CDN because
`express.static()` is not supported by Vercel's Express integration.

Set Supabase credentials and webhook secrets in Vercel's environment settings,
then check `/v2/health` after deploying. A live Vercel deployment is still needed
to verify the project's environment variables and webhook configuration.

## Node.js hosting

Select Node.js 24 on your hosting provider. Use `npm ci && npm run build` during
build and `npm start` to run `dist/index.js`. Development dependencies are needed
for compilation; a runtime-only deployment may install with `npm ci --omit=dev`
after receiving the compiled `dist` directory and root `package.json`.
Set Supabase credentials and webhook secrets in the host's environment settings,
then check `/v2/health`.

The project follows the original Express layout: `src/v1` contains the legacy
routes, `src/v2` contains the current routes, `src/lib` contains shared services,
`src/assets` serves the existing images, and `supabase` keeps the existing database migrations.

## Configuration

| Variable | Purpose |
| --- | --- |
| `SUPABASE_URL`, `SUPABASE_ANON_KEY` | Generic project used by Auth and Wallora |
| `NEXT_PUBLIC_SUPABASE_URL`, `NEXT_PUBLIC_SUPABASE_PUBLISHABLE_KEY` | Legacy generic-project aliases |
| `SUPABASE_SERVICE_ROLE_KEY` | Optional generic-project server key; never substituted for a Luma key |
| `LUMASTORE_SUPABASE_URL`, `LUMASTORE_SUPABASE_PUBLISHABLE_KEY` | Separate Luma Store project; existing public defaults are retained |
| `LUMASTORE_SUPABASE_SERVICE_ROLE_KEY` | Required for metadata writes / repair and game publishing |
| `LUMASTORE_METADATA_WEBHOOK_SECRET` | Separate long random secret authenticating database webhooks |
| `GITHUB_TOKEN` | Recommended read-only token for all-language Fastlane imports |
| `SUPABASE_DEFAULT_REDIRECT` | Optional OAuth redirect base |
| `SUPABASE_ALLOWED_REDIRECT_ORIGINS` | Comma-separated extra HTTP(S) origins allowed to receive OAuth tokens |
| `TRUSTED_PROXIES` | Comma-separated trusted reverse-proxy IP addresses |

Auth and Wallora return configuration errors when their generic project is not
configured. Luma uses its separate project. User-scoped writes forward the
validated user's bearer token, preserving Supabase row-level security. Game
publishing instead uses the dedicated Luma service key after validating the
user and explicitly enforcing ownership, matching the website's server-side
publishing contract.

## Compatible routes

The existing `/v1` and `/v2` paths remain available. `/api/v1` and `/api/v2` are
also accepted, including the legacy OAuth callback URL. Existing snake_case
and camelCase JSON field names are retained. Static images still use `/assets/`.

| Area | Routes |
| --- | --- |
| Discovery/health | `/`, `/v1`, `/v2`, `/v1/health`, `/v2/health` |
| Auth (both versions) | `/v1/auth/*`, `/v2/auth/*`: config, login (GET/POST/provider), logout, me, callback (GET/POST), linked-accounts, link-account, unlink |
| Wallora (both versions) | `/v1/wallora/wallpapers`, `/v2/wallora/wallpapers`: list/create, details, purchase |
| Blog | `/v2/blog/posts`, `/v2/blog/posts/{slug}`, `/v2/blog/categories` |
| Luma apps | `/v2/lumastore/apps`, `/v2/lumastore/apps/{id}`, `/v2/lumastore/developers/{id}` |
| Luma ratings/reviews | `/v2/lumastore/apps/{id}/ratings`, `/reviews`, `/rating/me` (GET/PUT/DELETE), `/v2/lumastore/ratings/me` |
| Luma favorites | `/v2/lumastore/favorites/me`, `/v2/lumastore/apps/{id}/favorite/me` (GET/PUT/DELETE) |
| Release sources | `/v2/lumastore/sources/resolve?url=...&platform=Android` |
| Metadata event hook | `POST /v2/lumastore/metadata/webhook` |

OAuth callbacks retain the browser/deep-link token handoff. Cross-origin token
handoff now requires an explicitly allowed origin; same-origin and the existing
`geoweather://` scheme are supported. Authentication, sessions and linked
identities are managed exclusively by **Supabase Auth**, not a local account
registry. The compatibility callback relays Supabase-issued tokens but no longer
writes a separate `access_token` entry to browser local storage; clients should
manage their sessions with the Supabase SDK.
Wallora's official Android app pricing behavior is retained; client headers
are not proof of payment or a new authorization mechanism.

## Supabase-only authentication

All protected API operations validate the bearer token against the appropriate
Supabase project's `/auth/v1/user` endpoint. Auth wrappers use the generic
`SUPABASE_URL` project; Luma endpoints validate against the separate Luma project.
There are no application-issued JWTs, local user accounts or process-local linked
accounts. Provider configuration, registration, authentication emails, session
refresh and identity linking belong to Supabase. This API does not send auth
emails itself or require a Resend integration.

The existing `/v1/auth` and `/v2/auth` compatibility routes remain:

- `GET /me` returns the current Supabase user plus `linkedAccounts` from that
  user's `identities`; `GET /linked-accounts` returns `{ count, accounts }` with
  those same Supabase identities. Each request reads Supabase, and auth responses
  use `Cache-Control: no-store`.
- `POST /link-account` now accepts **only** `{ "provider": "github",
"redirectTo": "https://your-allowed-app/finish" }` (`redirectTo` is optional).
  It calls Supabase's identity-authorization endpoint with the user's bearer
  token and returns `{ message, provider, redirectUrl }`. The client must complete
  that authorization flow; an identity is not fabricated on the API server.
  Enable manual identity linking and the provider in Supabase, and allow the
  callback URL both in Supabase and this API's redirect configuration.
- `DELETE /link-account/{accountId}` now requires the actual Supabase
  **`identity_id`**, not an arbitrary account/provider ID. Only an identity on
  the authenticated user's current Supabase record can be passed to Supabase
  for deletion. Supabase enforces its remaining unlinking constraints.
- `POST /logout` requires a valid bearer token and calls Supabase logout with
  `scope=global`. It reports success only after Supabase confirms the operation.
  Clients should also clear their Supabase SDK session. As with Supabase itself,
  existing access JWTs may remain valid until expiry after refresh-token revocation.

**Client migration:** remove calls that submit `accountId`, `providerUserId` or
custom `metadata` to create a local linked-account record; these are rejected.
Read the real `identity_id` from Supabase identities for unlinking. Old `acct_*`
identifiers are no longer supported. The former in-memory records were not
verified Supabase identities and are not migrated or persisted.

## Luma Store Games

The API uses the website's current `public.games` catalog, including **browser**,
**mobile**, and **desktop** games. It does not use the browser-only compatibility
view. The existing Games migrations from
[FreetimeMaker/Luma-Store-Website](https://github.com/FreetimeMaker/Luma-Store-Website)
must already be applied to the Luma Store Supabase project; this API adds no SQL
file or schema change.

| Method | Endpoint | Result |
| --- | --- | --- |
| GET | `/v2/lumastore/games` | `{ "games": [...] }`, published games only |
| GET | `/v2/lumastore/games/{id}` | `{ "game": {...} }`, or 404 for missing/unpublished games |
| POST | `/v2/lumastore/games` | Create, or update an owned game when `id` is supplied |

The `/api/v2/lumastore/games` alias works too. Listing supports optional `id`
(UUID), `platform` (`browser`, `mobile`, `desktop`), `category` (`arcade`,
`puzzle`, `action`, `strategy`, `sports`, `other`), `search` (title/description,
maximum 200 characters), `limit` (1–100, default 100), and `offset` (nonnegative,
default 0). Ordering is `created_at DESC, id ASC`. A supplied `status` never
exposes drafts; public reads always filter `published` and need no service key.

```text
GET /v2/lumastore/games?platform=desktop&category=puzzle&limit=20&offset=0
```

POST requires `Authorization: Bearer <Luma Supabase access token>` and the
server's `LUMASTORE_SUPABASE_SERVICE_ROLE_KEY`. Editable fields match the website:
`id` (optional update target), `title`, `description`, `instructions`, `category`,
`platform` (defaults to `browser`), `status` (`draft` or `published`), `play_url`,
`download_url`, `cover_url`, and `source_url`. Text fields are required; title is
limited to 120 Unicode characters and description/instructions to 5000 each.

```json
{
    "title": "My Game",
    "description": "A short description of the game.",
    "instructions": "Use the arrow keys to move.",
    "category": "arcade",
    "platform": "browser",
    "status": "published",
    "play_url": "https://games.free-time.me/my-game"
}
```

Writes are **full replacement**, not partial patches; omitted optional URLs
become null. Browser games require a public HTTPS `play_url` and cannot have a
`download_url`. Mobile/desktop games use only `download_url`, required when
published and optional for drafts. Cover/source URLs are optional public HTTPS
URLs. Local/private-host names, literal IPs, credentials, unsafe ports and the
API's own origin are rejected. This is syntactic validation, not DNS validation;
the backend never fetches game URLs.

Ownership is always derived from the validated session. Read-only/unknown fields
such as `developer_id` are rejected, and updates match both ID and developer.
There is no upsert that could replace another developer's game. Creation returns
201, updates 200, inaccessible updates/details 404, invalid input 400, invalid
sessions 401, and missing publishing configuration 503. Internal database errors
are sanitized. Gameplay service tables (achievements, saves, economy, analytics,
notifications, Live Ops, account links and leaderboards) are not exposed by these
catalog endpoints.

## Public API cache

Successful public JSON reads for Luma apps, games, developers, ratings, reviews,
and the blog are cacheable for 15 seconds in the browser and 60 seconds on
Vercel's CDN. CDN hits avoid invoking the Express function. Requests with an
Authorization header, responses with session cookies, errors, personal routes,
and writes are not opted in. Public reads do not vary by session cookie.

Writes and Fastlane webhooks do not purge Vercel's cache: cached responses can
remain visible until their lifetime ends. The existing Fastlane source cache is
separate. After deploying, request the same public URL twice without credentials
and look for `x-vercel-cache: HIT` (the cache is regional).

## Fastlane: every language, submission and update

All valid language directories under `fastlane/metadata/android` are imported.
The first complete preferred locale supplies default values; missing individual
translated fields fall back to it. Changelogs use the requested Android
versionCode, then the locale's `default.txt`, never an older release. Text and
image URLs reference one immutable Git commit. At most four locales load at
once. Non-404 GitHub errors abort the refresh rather than erase stored languages.

App-level `localized_metadata` and Android `listing_metadata` receive every
translation. Submissions receive the same translations in `localized_metadata`
and their Android artifact's `metadata`. The public developer name comes from
`luma_developer_profiles.display_name`; author names, ownership, version and APK
URLs do not change.

Public app reads use a bounded, five-minute metadata cache and never write to
the database. Failed reads retain stored data and are retried after one minute.
Submission/update events always fetch fresh metadata, including resubmissions
of the same version.

### Automatic webhook integration — configure once

In the **Luma Store Supabase Dashboard → Database → Webhooks**, configure
**INSERT** and **UPDATE** events for each existing `public` table:

1. `luma_submissions`: submissions, resubmissions and submission edits.
2. `store_apps`: publication and published release updates.
3. `store_app_platforms`: artifacts created after their parent app and later
   artifact/repository updates.

Send standard Supabase event JSON with **POST** to your public HTTPS API URL at
`/v2/lumastore/metadata/webhook`, with:

```text
Authorization: Bearer <LUMASTORE_METADATA_WEBHOOK_SECRET>
Content-Type: application/json
```

Set the dedicated Luma service-role key and webhook secret on the API host.
Choose a delivery timeout compatible with multilingual imports and the proxy's
request timeout. The endpoint awaits the complete sync. It trusts only the event
identity, loading the current database record itself. A 5 MiB webhook body limit
supports rows containing translated descriptions; ordinary requests are limited
to 100 KiB.

Updates write only changed fields, so repeated deliveries and the handler's own
events converge to no-op writes. Drafts/archived entries are skipped. Pending
submission events do not overwrite an older published release; publication and
artifact events synchronize that separately.

Webhooks execute **after** the originating database write. This is eventual
synchronization, not a publication gate. A publisher that must wait before
approval should call `syncRecord()` from `src/lib/sync-luma-metadata.ts` inline. The external
publishing worker is not included here. Monitor webhook delivery failures and
retry them; do not assume Supabase's webhook transport retries automatically.

Published app and platform writes remain separate PostgREST requests. Snapshot
checks and scalar revision guards detect stale records but are not a database
transaction. Partial failures return HTTP 503 for retry, never false success.
No new database schema, RPC, trigger SQL file or migration is introduced.

### Optional repair command

```sh
# Read-only preview
npm run sync-metadata

# Apply changes with the dedicated Luma service-role key
npm run sync-metadata -- --apply
```

The CLI exits after completion and returns a nonzero exit code on failure.
After webhook integration is configured, routine submissions/updates do not
require manually running this command. Direct-Supabase website and Android
clients receive stored translations after successful synchronization.

## Tests

```sh
npm test
```

The tests cover metadata, webhooks, and games without writing to Supabase.
