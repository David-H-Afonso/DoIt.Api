# DoIt API

[English](README.md) · [Español](README.es.md) · [Web client](https://github.com/David-H-Afonso/DoIt.Front) · [Actions](https://github.com/David-H-Afonso/DoIt.Api/actions) · [Releases](https://github.com/David-H-Afonso/DoIt.Api/releases)

DoIt is a self-hosted task and routine planner. The API manages tasks, recurring
occurrences, calendars, household assignments and optional Web Push notifications.
It uses ASP.NET Core, EF Core and SQLite.

## Run locally

Install the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0). Before
starting, set `JwtSettings__SecretKey` to a unique random signing key with at least
32 characters in the process environment. Keep the key outside Git.

```sh
git clone https://github.com/David-H-Afonso/DoIt.Api.git
cd DoIt.Api
mkdir -p .tmp
export DatabaseSettings__DatabasePath="$PWD/.tmp/doit.db"
dotnet restore DoIt.Api.sln
dotnet run --project DoIt.Api.csproj --launch-profile http
```

On PowerShell, use `$env:NAME = 'value'` to set environment variables. The HTTP
profile serves **http://localhost:5098**. Check `/api/health` for service status
and `/openapi/v1.json` for the development API schema. SQLite migrations run on startup.

## Configuration and Household

| Setting | Purpose |
| --- | --- |
| `JwtSettings__SecretKey` | JWT signing key shared by API instances of this deployment. |
| `DatabaseSettings__DatabasePath` | Writable SQLite path. The container defaults to `/app/data/doit.db`. |
| `CorsSettings__AllowedOrigins__0` | Exact browser origin; add numbered entries for other frontends. |
| `HouseholdIntegration__RedirectUris` | Comma-separated exact Household callback URI allowlist. |
| `DOIT_WEBPUSH_ENABLED` | Opt into Web Push; delivery also requires `DOIT_WEBPUSH_PUBLIC_KEY`, `DOIT_WEBPUSH_PRIVATE_KEY` and `DOIT_WEBPUSH_SUBJECT`. |

The [Household provider contract](docs/household-provider-contract.md) covers
consent, task/calendar scopes, renewal and revocation. A persistent grant can
survive downtime without a new consent prompt after the updated Household API
has negotiated it.

## Build, test and publish

```sh
dotnet build DoIt.Api.sln --configuration Release
dotnet test DoIt.Api.sln --configuration Release --no-build
node scripts/versioning/cli.mjs install
```

Node.js 22+ is needed only for the [commit versioning tools](scripts/versioning/README.md).
The tests in `tests/DoIt.Api.Tests` use disposable SQLite. Actions validate every
commit, run the tests and publish the verified `master` HEAD as
`ghcr.io/david-h-afonso/doit.api:<version>` and a GitHub release. Pushes to `ci/*`
build an image without publishing it. The workflow does not deploy to a host.

The container exposes port **8080**. Keep `/app/data` mounted and back up SQLite
before upgrading. If startup fails, check the signing key and database permissions.
If the Household consent page rejects a request, compare its callback to the exact
allowlist. Report reproducible problems in [GitHub Issues](https://github.com/David-H-Afonso/DoIt.Api/issues).
