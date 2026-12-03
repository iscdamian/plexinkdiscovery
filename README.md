# PlexInk.Discovery

PlexInk.Discovery is a budget-controlled discovery engine. It finds professional tattoo artists across every imported locality in the United States and Mexico. It builds a deduplicated, evidence-linked directory and releases it as CSV exports.

See [ARCHITECTURE.md](ARCHITECTURE.md) for data flow, source decisions and legal notes. See [AGENTS.md](AGENTS.md) for repository conventions and [TODO.md](TODO.md) for delivery status.

## Components

| Path | Purpose |
| --- | --- |
| `src/PlexInk.Discovery.Domain` | Contracts, options and enums with no persistence dependencies |
| `src/PlexInk.Discovery.Application` | Deterministic rules: Instagram normalization, classification, scoring, CSV safety and query generation |
| `src/PlexInk.Discovery.Infrastructure` | PostgreSQL access, embedded SQL migrations, queue, providers, ingestion, website crawling and exports |
| `src/PlexInk.Discovery.Api` | Authenticated administrative REST API (`/api/*`, OpenAPI at `/openapi/v1.json`) |
| `src/PlexInk.Discovery.Worker` | Background worker (queue, crawling, auto-export) and the operator CLI |
| `src/PlexInk.Discovery.Dashboard` | React and TypeScript dashboard served by nginx, which proxies `/api` on the same origin |
| `scripts/geography.py` | Streams official Census, USGS GNIS and INEGI records as JSON Lines |

## Setup

Requirements: Docker with Compose v2, plus `openssl` for generating secrets.

```sh
scripts/setup-env              # creates .env (mode 600) with random database and admin passwords
docker compose up -d --build   # postgres, discovery-api, discovery-worker, discovery-dashboard
./scripts/discovery geography import            # US and MX; downloads are cached in the geography volume
```

Open the dashboard at `http://127.0.0.1:8088` and sign in as `ADMIN_USERNAME` with `ADMIN_PASSWORD` from `.env`. The dashboard binds to loopback only, so put a TLS reverse proxy in front of it for remote access. PostgreSQL is not published.

Migrations run automatically on startup under an advisory lock. No artist data is seeded.

## Operating discovery

Every CLI command runs inside the worker container: `./scripts/discovery <command> [options]`.

| Command | Description |
| --- | --- |
| `geography import [--country US,MX] [--state TX] [--places-only] [--neighborhoods] [--refresh] [--sepomex data/seeds/CPdescarga.txt] [--file rows.jsonl]` | Import or refresh localities. Rerunning reuses cached downloads. Mexican postal codes are attached when you download the SEPOMEX catalogue from Correos de México into `data/seeds/`. |
| `estimate` / `start --dry-run [--country] [--state] [--city]` | Estimate requests and cost without calling providers |
| `start [--country] [--state] [--city]` | Queue one job per locality and provider. Jobs are idempotent. |
| `pause`, `resume`, `cancel`, `retry-failed` | Queue controls |
| `status`, `coverage [--country]` | Statistics and per-state coverage |
| `validate` | Queue the 25-locality validation set (see TODO.md) |
| `import --file artists.csv\|json`, `outreach-import --file outreach.csv` | Manual imports |
| `export [--kind tattoo_artists_all\|--all] [--state] [--city] [--min-lead-score] [--has-email] [--since-last-export] [--bom]` | Stream CSV exports to the `exports` volume |
| `drain` | Process the queue in the foreground until it is empty |

### Scheduling

- Localities that have never been searched are scheduled first. Next, every locality receives its initial queries breadth-first, highest population first. Adaptive expansion then orders jobs by population plus `YieldPriorityBoost` × new artists found in the job's last three queries. Within each tier, cheaper providers are tried first.
- Localities in the same county or municipio with population ≤ `RegionalGroupMaxPopulation` share one regional search of up to `RegionalGroupSize` places (`("A" OR "B") "County" "State"`). Each grouped locality is recorded in `discovery_query_locality`. If the regional search finds no new candidates, those localities are completed until rediscovery. Otherwise they continue individually. Set `RegionalGroupSize=1` to disable grouping.
- A job is saturated after `EmptyThreshold` consecutive queries without new candidates. Queries where at least `DuplicateThreshold` of results are duplicates delay the next query by `DuplicateBackoffHours`. Completed localities are queued again after `RediscoveryDays`.
- Worker leases expire after three minutes, so another replica can recover interrupted work. Failures retry with exponential backoff until `RetryLimit`, then move to `Dead` (use `retry-failed`).

### Paid providers

Billable requests are disabled by default. To enable a provider, all of the following must be true:

1. `ENABLE_PAID_REQUESTS=true`.
2. The provider is enabled and has an API key, for example `BRAVE_ENABLED=true` and `BRAVE_API_KEY=...`.
3. `*_STORAGE_EXPORT_RIGHTS=true`, only after confirming that your contract allows storing results and exporting them.
4. `*_REQUEST_USD` is set from your account's current price schedule. Prices are never hardcoded.

Every request reserves its cost in `provider_usage` before network I/O. Daily, monthly and per-provider limits (`DAILY_BUDGET_USD`, `MONTHLY_BUDGET_USD`, `*_MONTHLY_LIMIT`, or the Budget page) pause billable work while preserving queued jobs. Free work continues.

Wikidata (CC0) is free and enabled by default. Optional OpenAI classification (`AI_*`) and Meta Business Discovery (`META_*`) have separate switches. Website crawling only visits `https://` hosts listed in `AUTHORIZED_WEBSITE_HOST`. It respects `robots.txt` and crawl delays, applies per-host daily quotas, and refuses private network addresses.

## Configuration

Environment variables in `.env` map to `Discovery__*`, `AI__*`, `Meta__*` and `Websites__*` settings (see `docker-compose.yml`). Additional `Discovery` options can be supplied as environment variables in the same way:

| Setting | Default |
| --- | --- |
| `InitialQueriesPerLocality` / `MaxQueriesPerLocality` | 2 / 50 |
| `EnableAdaptiveDiscovery` | true |
| `EmptyThreshold` / `DuplicateThreshold` / `DuplicateBackoffHours` | 5 / 0.9 / 24 |
| `RediscoveryDays` | 90 |
| `RegionalGroupMaxPopulation` / `RegionalGroupSize` | 1000 / 5 |
| `YieldPriorityBoost` | 100000 |
| `RetryLimit` / `MaxConcurrentJobs` | 5 / 5 |

## Exports and outreach

Exports are written atomically to the `exports` volume and can be downloaded from the dashboard or from `GET /api/exports/{id}/download`. Suppressed and rejected artists are always excluded. Values that start with formula characters are neutralized. Incremental exports use a per-scope watermark. Outreach status, history and suppression survive re-discovery and merges.

## Testing

```sh
scripts/test    # starts a throwaway postgres:17 container and runs unit and integration tests
```

Integration tests need `DISCOVERY_TEST_POSTGRES` set to a PostgreSQL superuser connection string. `scripts/test` sets it automatically. Each test creates and drops its own database. Provider and website responses come from local fixtures.

## Backup and restore

```sh
scripts/backup /secure/path/discovery-$(date +%F).dump       # pg_dump custom format, mode 600
scripts/restore /secure/path/discovery-2026-01-01.dump restored_copy   # restores into a NEW database
```

Restore into a new database, verify it, then point `ConnectionStrings__Discovery` at it or rename databases while the services are stopped. The `exports`, `geography` and `logs` volumes are separate. Back them up with your volume tooling if needed.

## Data handling

Keep `.env`, downloaded geography, exports, dumps and logs out of version control (`.gitignore` covers them). The engine never uses an Instagram browser session, never bypasses source controls, never infers home addresses and never marks a record verified without attributable evidence. Review ARCHITECTURE.md before using exported contact data for outreach.
