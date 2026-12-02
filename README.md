# shophub

The ShopHub panel (spec 004): owners register, sign in and manage their shops. An Angular app and
a .NET API in one image; the API is the only writer of the owners' Shop, Wallet and DiscordChannel
resources (constitution Principle V).

Status (0.2.0): accounts; shop records; the reconciler; the shop API; the panel's pages for
signing in, listing, creating, opening, changing and deleting shops and showing a shop's admin
password. Validated live on Docker Desktop (spec 004 T025). See [Known limits](#known-limits).

## Try it with Docker Compose

To click through the panel in a browser, with Docker:

```sh
docker compose up -d --build   # PostgreSQL + this checkout's image
# open http://localhost:8080
docker compose down -v         # stop and delete the local database
```

The local database trusts every connection on the compose network and publishes no port; it is for
trying the pages only. There is no cluster, so shop pages answer 503 here.

## Settings

The app reads only environment variables. Missing or invalid settings stop the start with a
message that names the variable, never its value.

| Variable | Required | Meaning |
|----------|----------|---------|
| `DATABASE_URL` | ✓ | PostgreSQL URI, e.g. `postgresql://app:pw@host:5432/app` (CNPG Secret `shophub-db-app`, key `uri`) |
| `SHOPS_NAMESPACE` | – | Namespace of the owners' Shops, Wallets and DiscordChannels; default `shops` |
| `SHOP_DOMAIN` | – | Shop host suffix, for display only (URLs come from the Shop status); default `shops.localhost` |
| `MAX_SHOPS_PER_OWNER` | – | Default 5 |
| `TRUSTED_PROXY_HOST` | – | DNS name of the entry point's pods (`traefik-proxies.traefik.svc.cluster.local`). See [Client address](#client-address) |
| `REGISTRATION_RATE_LIMIT_PER_HOUR` | – | Registrations per hour per client address; default 10 |
| `METRICS_PORT` | – | Port of the metrics (`/metrics`, for Prometheus only). Unset: none |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | – | Where traces go (OTLP over HTTP), e.g. `http://tempo.monitoring:4318`. Unset: no traces. Only an allow-list of attributes is sent, never a path, query, header, body or database value |

At start the app applies its schema (`Storage/Postgres/Scripts/NNN_*.sql`, each once, under an
advisory lock, so replicas can start together). Until the database answers it retries with
backoff and does not open its port; `/healthz` answers only while the database does.

## Observability

As in the shop (`shophub-specs/specs/006-observability`):

- **Metrics** (since 0.4.0): `GET /metrics` on `METRICS_PORT`, a listener that serves nothing else; `/metrics`
  on the public port is a 404. The chart's NetworkPolicy admits the port only from Prometheus.
- **Logs** (since 0.5.0): one line per entry on stdout, with `trace=<id>` while a request is traced.
- **Traces** (since 0.5.0): one per answered request, with its database calls and its calls to a shop or the
  Kubernetes API; a call to a shop continues the trace there. Requests about one shop carry its id.
  The allow-list is `AllowedOnly` in `Observability/Tracing.cs`.

Known limit: ASP.NET Core's request logging is on at level Information, so each request's path and query, health
checks included, are in the log (about 8,700 lines an hour with nobody using the panel). No secret
is ever in ShopHub's queries; keep it that way.

## Accounts API

| Method | Path | Answer |
|--------|------|--------|
| GET | `/api/session` | `{signedIn, email?}`; (re)issues the `XSRF-TOKEN` cookie |
| POST | `/api/register` | 202, no body, no cookie, **the same whether or not the email is taken**; then sign in |
| POST | `/api/signin` | 204 + session cookie · 401 "Wrong email or password." for a wrong password and an unknown email alike · 429 locked |
| POST | `/api/signout` | 204; ends this session only |
| POST | `/api/password` | 204; ends every other session of the owner · 401 wrong current password (counts towards the lockout) |

State-changing requests need the `X-XSRF-TOKEN` header. No account enumeration: every path that
checks or sets a password does exactly one PBKDF2 run, and an unknown email is verified against a
fixed dummy hash, so neither the answer nor its timing tells a taken email from a free one. Known
limit: without email verification, registering an email and then signing in with that password
shows whether it was taken (both steps are rate-limited or locked out).

## Panel pages (Angular)

`src/ShopHub.Web/src/app/auth/`:

- **Register** (`/register`): the API answers 202 whether or not the email is taken, so the page
  always goes on to sign in with the same email and password. If that sign-in gets 401, the page
  says only "If you already have an account, sign in with its password." It never says that the
  email is taken; the tests check the wording and that a new and a taken email give the same page.
- **Sign in** (`/signin`): one text for a wrong password and an unknown email; a lockout says how
  many minutes to wait. After sign-in it returns to the page that asked for it (same-site paths
  only).
- **Sign out**: in the header; ends this session only.
- **Guards**: owner pages need a session (otherwise sign-in, then back); a signed-in owner skips
  sign-in and registration.
- **XSRF** (`interceptors.ts`): every state-changing `/api` request sends `X-XSRF-TOKEN`. A missing
  token is fetched from `/api/session` first; a stale one (the session ended on the server) is
  replaced once on the API's XSRF 400. Any other 401 means the session ended: the panel goes to
  sign-in.

## Shops API

`Shops/ShopEndpoints.cs`. All need a session; writes need `X-XSRF-TOKEN`.

| Method | Path | Answer |
|--------|------|--------|
| GET | `/api/shops` | 200 `{shops:[Shop]}`: the caller's shops, newest first, with state, reason and URL from the cluster |
| POST | `/api/shops` | 201 `Shop` (being prepared) and the reconciler is woken. 200 with the existing `Shop` for a repeat of the same create. 400 field errors. 409 `reason: duplicateName` or `reason: limit` |
| GET | `/api/shops/{id}` | 200 `Shop` · 404 |
| PATCH | `/api/shops/{id}` | `{availability?, walletAddress?}`: 200 `Shop`, also when nothing changes (nothing is written). 400 by field for `name`, `database` (even unchanged), any other field, a bad value or `{}`. 404 · 409 `reason: deleting` |
| DELETE | `/api/shops/{id}` | `{confirmName}`: 202 `Shop` (being deleted), also for a repeat. 400 on `confirmName` when it isn't the shop's name (trimmed, exact case) or the body is missing. 404 |
| POST | `/api/shops/{id}/admin-password` | 200 `{password}` with `Cache-Control: no-store` · 409 `reason: notReady` or `reason: changed` · 404 · 503 when the shop doesn't answer |

- **Owner isolation:** another owner's shop and an unknown id get the identical 404, and nothing
  is read from the cluster for them (`tests/.../Integration/Isolation/`). DELETE checks ownership
  before the name, so another owner learns nothing even with the right name.
- **Bodies:** PATCH and DELETE read their JSON body themselves, so a request without one gets
  the 400 above rather than the framework's 404.
- **Admin password hand-off:** checked in this order:
  - ownership;
  - the Shop is ready;
  - the shop itself is asked over its in-cluster Service (`http://<id>.shops.svc.cluster.local/api/shop`)
    whether its admin already changed the password;
  - only then is Secret `<id>-admin` read.

  The password is in no other response and in no log line.
- **503** when the database or the Kubernetes API doesn't answer. Create still works while the
  cluster is down: it writes only the record, and the reconciler applies it later.

## Panel shop pages (Angular)

`src/ShopHub.Web/src/app/shops/` (the start page for a signed-in owner):

- **List:** each shop's name, state, plain-language reason, address, availability, database and
  wallet. While any shop isn't ready, the list reloads every 5 s and stops once all are ready.
- **Open:** a ready shop's name and address open the storefront in a new tab with
  `rel="noopener noreferrer"`, so the tab gets no access to the panel.
- **Create:** a form showing the API's field errors next to their fields, a duplicate name on the
  name field, and the limit message.
- **Edit** (`shop-edit.ts`): availability and wallet address; name and database can't change.
- **Delete** (`shop-delete.ts`): says what is lost, asks for the shop's name and enables the button
  only on an exact match (trimmed, same case). Hidden while the shop is being deleted.
- **Show shop admin password:** fetched only on that click and dropped on "Hide". It comes with a
  link to the shop's admin sign-in and the hint that the shop asks for a new password at the first
  sign-in. Once the admin has changed it, the panel says so instead.

## Security building blocks

Ported from the shop app (shop 0.2.0) with their tests, and adapted to many accounts:

- **Client address** (`ForwardedHeaders.cs`, `ClientAddress.cs`): `X-Forwarded-For`/`-Proto` count
  only when the TCP peer is one of the addresses `TRUSTED_PROXY_HOST` resolves to (refreshed
  every 30 s), and only their last value. Any other peer keeps its own address. Unset, or a failed
  lookup, trusts nobody.
- **Lockout** (`Auth/Lockout.cs`, `Storage/Postgres/PostgresLockoutStore.cs`): 5 failed sign-ins
  for one account (normalised email) from one address within 15 minutes lock that pair for 15
  minutes. 50 failures for one account across all addresses lock that account everywhere for 15
  minutes. Other accounts are never affected. An attempt while either is locked counts nowhere,
  so one address alone can't reach the account-wide limit. State is in PostgreSQL
  (`signin_lockouts`), shared by every replica.
- **Sessions** (`Auth/Sessions.cs`): the cookie names a server-side session, checked on every API
  request. Sign-out ends that session; a password change ends every other session of the owner.
  The session cookie is `Secure`, `HttpOnly`, `SameSite=Strict`, 8 hours, not sliding.
  State-changing requests need `X-XSRF-TOKEN`.
- **Cookies**: every cookie the app writes is `Secure` (cookie policy), whatever the request scheme.
- **Rate limits** (`Auth/RateLimits.cs`): registration per client address, held per replica.
- **Headers**: every response carries `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`,
  `Content-Security-Policy: frame-ancestors 'none'` and `Referrer-Policy: same-origin`.

## Shop records

`Shops/ShopRecords.cs`, table `shops` (one row per shop, the source of truth the reconciler
applies to the cluster):

- **Validation**:
  - name: trimmed, 1 to 100 characters (Unicode code points, as PostgreSQL and the Shop CRD count
    them), no control characters; unique per owner ignoring letter case and surrounding spaces;
  - availability `standard` or `high`; database `standard` or `light`;
  - wallet address `0x` + 40 hex digits. All-lowercase or all-uppercase is accepted; mixed case
    must pass the EIP-55 checksum (`Shops/Eip55.cs`, same rule as shop-operator). It is stored in
    checksummed form.
- **Ids**: `s` + 9 random base32 characters (`a-z`, `2-7`), drawn again on a collision.
- **Create** runs in one transaction under a row lock on the owner, so any number of concurrent
  requests and replicas behave as if one at a time:
  - the same create again (same name, settings and wallet, shop not being deleted) returns the
    existing shop and inserts nothing, so a double submit or retry makes one shop;
  - the same name with other letter case or other settings is a duplicate name;
  - an owner with 5 shops in any state, including ones being deleted, gets the limit.
- **Change** (availability, wallet) runs under a row lock on the shop. A new wallet address takes
  the next Wallet generation (`<id>-w<n>`); `oldest_wallet_generation` is the lowest generation
  that may still exist, so old ones can be deleted later. Repeating the current values writes
  nothing.
- **Delete** sets the row to `Deleting` after checking ownership and then the typed name. The row
  keeps counting towards the limit until the reconciler removes it.
- **Owner filter**: every owner-facing query takes the owner id. Another owner's shop and a missing
  one look the same.

## Reconciler

`Shops/Reconciler.cs` makes the cluster match the `shops` table:

- **When:** at start, every 30 s, and when an API write wakes it.
- **One replica at a time:** a pass holds a PostgreSQL advisory lock for its transaction. The lock
  is released on commit, rollback or a lost connection, and a replica that can't get it skips the
  pass.
- **What it applies:** for every `Active` record, the DiscordChannel, the current Wallet and the
  Shop, in that order, by server-side apply. That one step creates a shop, finishes an interrupted
  create and repairs drift (a deleted object, a field changed by hand). A pass with nothing to
  change changes nothing.
- **By exact name only:** it works from records and the names derived from them. It never lists or
  selects by label, so an object without a record, even one carrying ShopHub's labels, is never
  touched.
- **Old Wallets:** after the Shop points at the current Wallet, generations
  `oldest … current-1` are deleted by name, then `oldest_wallet_generation` moves up.
- **Deleting records:** the Shop, then the DiscordChannel and every Wallet generation are deleted
  by name and read back; the row goes once none of them exists. While finalizers hold any of them,
  passes run every 5 s instead of 30 s.
- **Failures:** one failing shop is logged and retried next pass without stopping the others. A
  host without cluster access starts normally, and with no records it never contacts the cluster.

`Shops/StateMapping.cs` and `Shops/ReasonTexts.cs` turn a record and its Shop status into the
panel state:

- being deleted, ready, being prepared, or needs attention after 10 minutes not ready;
- a plain-language reason. The operator's own message is never shown.
- a shop still being deleted after 2 minutes gets a reason naming what holds it (the shop and its
  database, the notification channel or the wallet record). Only then are its objects read back;
  their names are never shown.

## Kubernetes access

`Shops/KubeGateway.cs` is the only code that talks to the API server, as the pod's
ServiceAccount (a kubeconfig outside the cluster):

- It server-side applies a shop's DiscordChannel, current Wallet and Shop with field manager
  `shophub`, and reads the Shop's status.
- Every object is named exactly from the shop record (`<id>`, `<id>-w<generation>`). Deletes go
  one object at a time; nothing lists or selects by label, so a mistake can't reach another shop.
- The only Secret it reads is `<id>-admin`. RBAC grants `get` on Secrets in `shops` (no list or
  watch) and can't narrow that to a name pattern, so the gateway is what enforces it; the tests
  record every request to prove it.
- RBAC (chart `shophub`, see `tests/.../K3s/Manifests/shophub-rbac.yaml`): a Role in `shops` only.
  Shops, Wallets, DiscordChannels: `get list watch create patch delete`; Secrets: `get`.

## Known limits

Recorded in spec 004's plan ("Deferred follow-ups"):

- **Restoring a deleted Shop restores the resource, not its data** (D-4). If a Shop is deleted
  outside ShopHub, the reconciler recreates it within one pass, but the operator has already
  removed the shop's database, admin password Secret and keys with it: the shop comes back empty.
  Spec 005 is to keep a Shop until ShopHub has marked it for deletion.
- **Old Wallets go right after a wallet change** (D-1). Unpaid orders, and orders placed while the
  old copies are still rolling out, can carry the old address after its Wallet is gone. Spec 005
  is to keep an old Wallet until the rollout is done and those orders are paid or expired.
- **Wallet creates and deletes aren't logged** (D-3, spec 006), so the swap order can't be read
  from logs.

## Tests and the cluster

The k3s tests (`Integration/K3s/`) run the gateway against a real API server with the
shop-operator CRDs from the pinned chart and assert the RBAC with access reviews.

## Run locally (development)

Requirements: .NET SDK (version in `global.json`), Node 24 (or 22), Docker.

```bash
# Build the Angular app into src/ShopHub.Api/wwwroot
(cd src/ShopHub.Web && npm ci && npx ng build)

# A database
docker run -d --name shophub-pg -p 5432:5432 -e POSTGRES_USER=app -e POSTGRES_PASSWORD=dev -e POSTGRES_DB=app postgres:18.7

# Run the API (serves the app on http://localhost:5080)
DATABASE_URL=postgresql://app:dev@localhost:5432/app dotnet run --project src/ShopHub.Api
```

The image works the same way, on port 8080:

```bash
docker build -t shophub:dev .
docker run --rm -p 8080:8080 -e DATABASE_URL=… shophub:dev
```

## Tests

```bash
dotnet test --solution ShopHub.slnx          # unit + Testcontainers PostgreSQL and k3s (needs Docker)
(cd src/ShopHub.Web && npx ng test --watch=false)
```

## Layout

```text
src/ShopHub.Api/     .NET API: Program, settings, forwarded headers, Auth/, Storage/Postgres/
src/ShopHub.Web/     Angular app (built into the API's wwwroot)
tests/ShopHub.Api.Tests/  xUnit v3 on Microsoft.Testing.Platform: Unit/, Integration/
```

## CI

`.github/workflows/ci.yaml`:

| Job | When | What | Limit |
|-----|------|------|-------|
| `lint` | PR, push to `main` | linters | 10 min |
| `test` | PR, push to `main` | unit and integration tests | 10 min |
| `image` | PR | builds the image exactly as `release` does, without pushing (spec 007) | 15 min |
| `workflows` | every run | shared workflow check (`workflows / check`) | 10 min |
| `release` | tag `vX.Y.Z` on `main` | after `lint` and `test`, pushes `ghcr.io/nikola031ue/shophub:X.Y.Z` | 15 min |

Required on `main`: `lint`, `test`, `image`, `title / check`, `workflows / check`. Every PR also runs two shared checks from helm-charts-spec, pinned to a tag commit (`@<sha> # vX.Y.Z`):
`title / check` (the PR title must be a Conventional Commit; squash merges land with the PR title) and `workflows / check`
(actionlint, GitHub-hosted runners only, `GITHUB_TOKEN` as the only secret, every action pinned to a commit). Every job has a time
limit. Dependabot proposes action updates once a month in one PR (`.github/dependabot.yml`). The full contract is
`shophub-specs/specs/007-ci/contracts/ci.md`.

## Releases

CI (`.github/workflows/ci.yaml`) runs `lint` and `test` on every PR and push to main. A tag
`vX.Y.Z` on a commit that is on main builds and pushes `ghcr.io/nikola031ue/shophub:X.Y.Z`; an
existing version is never overwritten.

Rolling out a release:

1. Merge to main, then tag it: `git tag -a vX.Y.Z <sha> -m "…"` and `git push origin vX.Y.Z`.
2. helm-charts: bump chart `shophub` (`version`, and `appVersion` to `X.Y.Z`); merge, and the chart
   is published.
3. kube-state: `clusters/local/shophub/helm.yaml` chart tag and `values.yaml` `image.tag`; merge,
   then `./bring-up.sh`.
