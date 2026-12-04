# .NET 10 regression tests

Framework-free executable tests against the actual C# API classes. No test runner, NuGet test packages, JavaScript runtime, network services, or database credentials are required.

From the repository root, with the .NET 10 SDK installed:

```sh
dotnet run --project Tests/AllApi.Tests.csproj
```

Or use the .NET 10 SDK container from the repository root:

```sh
docker run --rm --mount type=bind,source=.,target=/work -w /work -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 mcr.microsoft.com/dotnet/sdk:10.0 dotnet run --project Tests/AllApi.Tests.csproj
```

The runner prints each case, failures with stack traces, and totals for cases/assertions. It exits **0** on success and **1** if any case fails. Each case has a 20-second deadline; the loopback server and HTTP client have separate bounded startup/request/shutdown deadlines. Assertion totals include strict HTTP fixture checks.

## Coverage

- Games catalog list/detail and publishing routes through a loopback server: public published-only queries across platforms, filters/pagination, explicit columns, invalid IDs, session validation, dedicated writer key, owner-scoped updates without upsert, full replacements, URL safety, Unicode limits, invalid JSON, unknown/read-only fields, sanitized errors and no external game-URL fetching.
- Supabase-only Auth wrappers across v1/v2: current identities on every read, provider verification flows instead of local account creation, spoofed-field/redirect rejection, owned `identity_id` unlinking, authenticated global logout without false success, no callback local-storage persistence, configuration errors and sanitized upstream failures.
- Supabase shared-client public/user/service credential isolation (including JWT and modern API keys), encoded filters, unsafe paths, backend status/code and sanitized failures.
- Fastlane ranked multiple partial locales, fallback fields, version/default changelog priority, numeric screenshot ordering, primary icon, immutable commit URLs, API-only GitHub token, invalid repository rejection, atomic secondary-locale failure, incomplete listings, clone isolation, cached normal reads, fresh same-version success/failure/pending bypass, singleflight, and caller cancellation isolation.
- Actual metadata synchronization through an in-memory HTTP/PostgREST fixture: dry-run/default bulk dry-run, app/platform delegation, published and submission localized metadata, canonical developer name, preservation of author/ownership/version/artifacts/other platforms/custom metadata, idempotence independent of JSON object order, fresh same-version updates, inactive/no-Android skips, unsupported tables, incomplete metadata refusal, pre-write stale JSON snapshot and scalar revision guards, and partial published-write repair on retry.
- Webhook execution with `DefaultHttpContext` and real `IResult.ExecuteAsync` services: missing configuration/auth, invalid auth/schema/table/event/UUID/JSON, all supported INSERT/UPDATE identities, awaited success/failure, missing dedicated writer credentials, constant sanitized retry errors, and `no-store` responses.
- Real `MapMetadataEndpoints` registration and dependency binding through an in-process `WebApplication` on an OS-assigned loopback port, plus method rejection. This is an endpoint-mapping smoke test, not a launch of the production top-level `Program` or a substitute for deployment/Docker smoke tests.

All outbound service HTTP uses a fake `IHttpClientFactory`/`HttpMessageHandler`. Unexpected requests fail the test; there are no real GitHub/Supabase calls or database writes. The only actual socket traffic is to the temporary loopback test server. Fixtures use synthetic credentials. No files under `src/` or runtime assets are needed.

The fake database implements the scalar equality/null guards exercised by these tests, not the full PostgREST protocol. These tests do not claim transactional atomicity for a JSON-only edit after the final snapshot read; the production service explicitly documents that limitation.
