# Finance Control - BFF

**English** | [Português (Brasil)](README.pt-BR.md)

Backend for Frontend responsible for authentication, security, CRUD facades and aggregation of the Finance and Debt services. The Angular frontend accesses only this service.

## Place in the architecture

The BFF is the only public API consumed by the web frontend and mobile app. It
validates sessions, applies authorization, aggregates domains and forwards internal
calls to Finance Service and Debt Service. Clients never access microservices directly.

### Project map

| Repository | Role |
|---|---|
| [`finance-control-frontend`](https://github.com/Matheus22003/finance-control-frontend) | Angular web client |
| [`finance-control-mobile`](https://github.com/Matheus22003/finance-control-mobile) | Native Expo client |
| `finance-control-bff` | Public API and gateway |
| [`finance-control-finance-service`](https://github.com/Matheus22003/finance-control-finance-service) | Income, expenses and planning |
| [`finance-control-debt-service`](https://github.com/Matheus22003/finance-control-debt-service) | People, groups and debts |
| [`finance-control-infra`](https://github.com/Matheus22003/finance-control-infra) | Integrated environment and deployment |
| [`finance-control-docs`](https://github.com/Matheus22003/finance-control-docs) | Contracts and operations |

Versioned public contracts live in `openapi/openapi-v1.json`; contract changes
must be assessed together with clients and both domain services.

```mermaid
flowchart LR
    Web[Web frontend] -->|HTTPS /api/v1| BFF[BFF: authentication and public API]
    Mobile[Mobile app] -->|HTTPS /api/v1| BFF
    BFF -->|Internal HTTP| Finance[Finance Service]
    BFF -->|Internal HTTP| Debt[Debt Service]
    BFF --> BffDb[(BFF database)]
    Finance --> FinanceDb[(Finance database)]
    Debt --> DebtDb[(Debt database)]
```

All three databases use PostgreSQL. Each service accesses only its own database.
The BFF derives `X-Finance-Control-User-Id` from the authenticated user for internal
calls; this header does not replace authentication at the public boundary.

## Stack

- .NET 10
- Minimal APIs
- JWT Bearer
- Typed `HttpClient`
- SignalR authenticated with JWT
- Native OpenAPI 3.1
- Scalar and Swagger UI
- ProblemDetails (RFC 7807)
- Local SMTP and the Brevo HTTPS API for staging

## Public endpoints

| Method | Path | Description |
|---|---|---|
| `GET` | `/health` | Application status |
| `POST` | `/api/v1/auth/register` | Creates an account and sends email confirmation |
| `POST` | `/api/v1/auth/login` | Authenticates and creates a session per device |
| `POST` | `/api/v1/auth/refresh` | Rotates the refresh token in an HttpOnly cookie |
| `POST` | `/api/v1/auth/confirm-email` | Confirms email using a temporary token |
| `POST` | `/api/v1/auth/resend-confirmation` | Resends confirmation without revealing existing accounts |
| `POST` | `/api/v1/auth/forgot-password` | Sends a recovery link with a neutral response |
| `POST` | `/api/v1/auth/reset-password` | Resets the password and revokes all sessions |
| `POST` | `/api/v1/auth/confirm-email-change` | Confirms an email change |
| `POST` | `/api/v1/auth/mobile/login` | Authenticates the mobile app and creates a session per installation |
| `POST` | `/api/v1/auth/mobile/refresh` | Rotates the mobile refresh token supplied in the body |
| `POST` | `/api/v1/auth/mobile/logout` | Revokes the session identified by the mobile refresh token |

These routes do not require JWT, but validate the credentials or tokens for their
respective flows. Business routes require JWT Bearer. Web uses a refresh token in
an HttpOnly cookie; mobile uses an opaque refresh token in the body, bound to the installation.

## Protected endpoints

| Group | Paths |
|---|---|
| Dashboard | `GET /api/v1/dashboard` |
| Finance | Summary, trends, cash flow projections, goals with manual contributions or contributions linked to available income, allocation details per income, default and custom categories, filters, income/expense CRUD, recurring transactions and monthly budgets under `/api/v1/finance` |
| People | CRUD under `/api/v1/people` |
| Debts | Summary, CRUD, payments, history and registration/confirmation of simplified settlement plans under `/api/v1/debts` |
| Notifications | Persistent inbox, preferences per event/channel, Web Push devices, synchronization, reading and counts under `/api/v1/notifications`; hub at `/api/v1/notifications/hub` |
| Security | Password change at `POST /api/v1/auth/change-password` and management under `/api/v1/auth/sessions` |
| Social | Friendships under `/api/v1/friends` and groups under `/api/v1/groups` |
| Reports | History and CSV under `/api/v1/reports` |

For accounts, `/api/v1/users/me` provides profile, preferences, avatar, email change, export and deletion.

Deletion requires a password and the literal confirmation `EXCLUIR`. The BFF checks outstanding obligations with Debt Service, removes private data from domain services and deletes the identity last. Open debts, pending payments, active simplified plans and administered groups block deletion.

See the examples in [FinanceControl.Bff.http](src/FinanceControl.Bff/FinanceControl.Bff.http), the [versioned OpenAPI contract](openapi/openapi-v1.json) and [endpoints](src/FinanceControl.Bff/Endpoints) for payload and response details.

In `Development`, the `/openapi/v1.json` specification, Scalar at `/scalar/v1` and Swagger UI at `/swagger` also require JWT. Outside Development/Testing, the runtime specification is not mapped; visual interfaces exist only in Development. Web logout, password changes and session management require JWT.

## Real-time notifications

The BFF persists notifications for users involved in friendships, groups, debts, payments and simplified settlements. Expense or budget changes generate alerts when crossing 80% or 100% of the monthly category limit. Goals generate alerts when completed, within 30 days of their deadline, or overdue without reaching their target. After persistence, the SignalR hub sends `notificationReceived` only to that user's authenticated connections.

`POST /api/v1/notifications/sync` reevaluates budgets and goals against the current state. Each rule uses a persistent deduplication key, so opening the site, reconnecting SignalR or bringing the app to the foreground does not repeat an alert already emitted for the same event.

The real-time event signals a change; clients always query protected REST endpoints again for the authoritative state. This combination of REST synchronization and SignalR delivery supports web and mobile clients. The hub token is accepted in the query string only under `/api/v1/notifications/hub`, accommodating browser WebSocket/SSE transport limitations.

Each of the 24 event types has independent preferences for the application inbox,
Web Push and email. The inbox starts enabled, Push also respects the global account
switch, and granular email starts disabled to avoid unexpected messages.
Preferences live in `notification_preferences`; browser subscriptions live in
`push_subscriptions`, always linked to the authenticated user.

Protected `GET/PUT /api/v1/notifications/preferences` endpoints manage the channel
matrix. `GET/POST/DELETE /api/v1/notifications/push/subscriptions` manage devices
without returning endpoints or private keys to the client. The BFF uses `WebPush`
`1.0.13` and automatically removes expired subscriptions on provider responses `404` or `410`.

To enable Web Push in production, configure one VAPID key pair per environment:

```text
WebPush__Enabled=true
WebPush__Subject=mailto:owner@example.org
WebPush__PublicKey=sua-chave-publica-vapid
WebPush__PrivateKey=sua-chave-privada-vapid
```

Only the public key is delivered to clients. The private key stays in the BFF
and must not be committed to Git.

Mobile has separate registration at `GET/POST /api/v1/notifications/mobile-devices`,
removal at `DELETE /api/v1/notifications/mobile-devices/{installationId}/{platform}`
and an authenticated test at `POST /api/v1/notifications/mobile-devices/test`.
The Expo sender is controlled by `MobilePush__Enabled` (default `false`); the
presence of code does not establish provider configuration or delivery to a physical device.

## Observability

Each request receives a UUID in `X-Correlation-ID`. The BFF preserves a valid
client value or generates a new one, returns it in the response and propagates
it to Finance Service and Debt Service. JSON logs include correlation ID, method,
path, HTTP status and duration. ProblemDetails responses include `correlationId`
and `traceId`, connecting errors across the three services without logging tokens,
payloads or sensitive parameters.

## Finance and Debt integrations

### Financial and debt analysis

`POST /api/v1/ai/analyze` requires JWT and is limited to five requests per user every five minutes outside the test environment. Its body accepts `month` in `yyyy-MM` format.

`POST /api/v1/ai/ask` accepts a question of 3 to 500 characters about income, expenses and debts. Chat is not persisted and each question is answered independently using the current service state. The route allows 15 questions per user every five minutes outside tests.

The BFF combines Finance Service's monthly summary with the analytical context calculated by Debt Service. Before calling the provider, it removes identifiers, names, emails and descriptions; groups are sent only as `Grupo 1`, `Grupo 2` or `Sem grupo`.

`IAiAnalysisProvider` has two implementations:

- `Mock`: local default, deterministic and requires no key;
- `OpenAiCompatible`: uses `POST /chat/completions` and works with Groq, OpenRouter and other compatible providers.

No vendor SDK is needed. Example configuration for Groq's free tier:

```text
Ai__Provider=OpenAiCompatible
Ai__BaseUrl=https://api.groq.com/openai/v1/
Ai__ApiKey=sua-chave
Ai__Model=openai/gpt-oss-20b
Ai__TimeoutSeconds=30
Ai__MaxOutputTokens=800
Ai__UseJsonResponseFormat=false
```

To try OpenRouter's free router, change only:

```text
Ai__BaseUrl=https://openrouter.ai/api/v1/
Ai__Model=openrouter/free
Ai__ApplicationUrl=http://localhost:4200
Ai__ApplicationName=Finance Control
```

The external provider receives sanitized aggregates. For detailed questions, people, groups, debts and transaction descriptions become stable aliases for that request. The BFF restores names only after receiving the response, without exposing the alias map to Groq. Displayed metrics still come from deterministic domain calculations, never model-generated text. Invalid responses return ProblemDetails `502`, external unavailability or rate limits return `503`, and timeouts return `504`.

Factual questions about who owes money, the source of payables, expense totals, budget usage and goal feasibility are answered deterministically by the BFF. Sanitized AI context includes category limits, trends, aliased goals and projections for the next six months. The model is used for open questions and explanations, avoiding creditor/debtor reversals, treating projections as guarantees or inventing amounts.

The BFF is the only API consumed by the frontend. Internally, it calls:

- Finance Service under `/api/v1/finance/*`;
- Debt Service under `/api/v1/people/*` and `/api/v1/debts/*`.

The dashboard queries Finance summary, trends, budgets, goals and projections, plus the Debt summary, in parallel. Other routes act as typed facades returning BFF-owned contracts.

In development, the BFF expects Finance Service at `http://localhost:8081` and Debt Service at `http://localhost:8082`.

| Variable | Required | Development default |
|---|---|---|
| `FinanceService__BaseUrl` | Yes | `http://localhost:8081` |
| `FinanceService__TimeoutSeconds` | No | `5` |
| `DebtService__BaseUrl` | Yes | `http://localhost:8082` |
| `DebtService__TimeoutSeconds` | No | `5` |

The BFF returns integration failures as ProblemDetails:

- `400`, `404`, `409` or `422`: business rejection preserved from the service;
- `502`: invalid service response;
- `503`: unavailable service;
- `504`: service call timeout.

## Local execution

Run PowerShell commands from this repository's root. Requires SDK `10.0.301`
specified in [global.json](global.json) (`latestPatch`), an existing accessible
PostgreSQL database dedicated to the BFF and, for integrated operations, Finance
on port `8081` and Debt on port `8082`. Local email flows expect SMTP at
`localhost:1025`, for example Mailpit.

```powershell
dotnet restore FinanceControl.Bff.sln --locked-mode
dotnet run --project src/FinanceControl.Bff/FinanceControl.Bff.csproj --launch-profile http
```

The `http` profile selects Development and listens at `http://localhost:5111`.
[appsettings.Development.json](src/FinanceControl.Bff/appsettings.Development.json)
targets `finance_control_bff` at `localhost:5432`, with local username/password
`finance_control`. For another database, set `ConnectionStrings__BffDatabase`.
The [initializer](src/FinanceControl.Bff/Persistence/BffDatabaseInitializer.cs)
applies EF Core migrations at startup and creates persisted demo accounts if absent.
Use only a disposable local database for development.

Development demo account credentials:

```text
email: demo@financecontrol.local
password: ChangeMe123!
```

Outside Development, configure `ConnectionStrings__BffDatabase`, `Jwt__Key`
(at least 32 bytes), `DemoUser__Email`, `DemoUser__Password`,
`FinanceService__BaseUrl`, `DebtService__BaseUrl` and `Cors__AllowedOrigin` for
the environment. See all defaults in [appsettings.json](src/FinanceControl.Bff/appsettings.json).
Keep credentials in environment variables or secret storage.

### Staging email

Development uses SMTP and Mailpit. Staging can select Brevo without changing the
interface used by endpoints:

```text
Email__Provider=Brevo
Email__ApiBaseUrl=https://api.brevo.com/v3/
Email__ApiKey=sua-chave-brevo
Email__FromAddress=remetente-validado@example.com
Email__FromName=Finance Control
Email__FrontendBaseUrl=https://finance-control.pages.dev
```

The key is sent only in the `api-key` header of the server-to-server request.
It is never returned to the frontend or logged.

ASP.NET Core Data Protection keys are persisted in the BFF's dedicated PostgreSQL
database. Restarting or recreating a container does not invalidate confirmation,
recovery or email change links that are still within their lifetime.

## Tests

The [test factory](tests/FinanceControl.Bff.Tests/BffApplicationFactory.cs)
replaces PostgreSQL with EF InMemory, skips relational initialization and uses
fake domain clients and email sender. The suite checks HTTP behavior and rules
under those conditions; it does not validate PostgreSQL migrations, relational
constraints, real services or external delivery. `/health` has no database or
dependency checks registered in `Program.cs`.

```powershell
dotnet restore FinanceControl.Bff.sln --locked-mode
dotnet test FinanceControl.Bff.sln --configuration Release --no-restore
```

## Continuous integration

The [ci.yml](.github/workflows/ci.yml) workflow runs on pushes and pull requests
to `main` and `develop`, and manually. It restores locked dependencies, runs
Release tests and validates the BFF Docker image. It also validates the OpenAPI
snapshot with oasdiff and, for PRs whose base has a contract, blocks breaking
changes classified as errors.

The [publish-image.yml](.github/workflows/publish-image.yml) workflow publishes
`ghcr.io/matheus22003/finance-control-bff` for `linux/amd64` and `linux/arm64`,
with SBOM and provenance, on pushes to `main`/`develop`, `v*` tags or manual runs.
`main` and `develop` receive the branch tag and `sha-<first 12 characters>`;
`v*` tags lose the `v` prefix; manual runs on another branch use `manual-<12 characters>`.
CI and publication are separate workflows; publication does not wait for the CI
workflow result. There is no path filter: merging only README changes into `main`
can also publish an image. A consumer with automatic updates may deploy it;
publication, deployment and database migration are distinct operations.

## Docker

With PostgreSQL, Finance and Debt accessible from the container, the example below
uses Docker Desktop and local ports `5432`, `8081` and `8082`. Prepare the database
and replace placeholders before running:

```powershell
docker build --tag finance-control-bff:local .
docker run --rm --publish 8080:8080 `
  --env ConnectionStrings__BffDatabase="Host=host.docker.internal;Port=5432;Database=finance_control_bff;Username=finance_control;Password=replace-this-password" `
  --env Jwt__Key="replace-with-a-secret-key-containing-at-least-32-bytes" `
  --env DemoUser__Email="demo@example.com" `
  --env DemoUser__Password="replace-this-password" `
  --env FinanceService__BaseUrl="http://host.docker.internal:8081" `
  --env DebtService__BaseUrl="http://host.docker.internal:8082" `
  --env Email__Host="host.docker.internal" `
  finance-control-bff:local
```

The container listens at `http://localhost:8080`. TLS should terminate at the
ingress proxy, which forwards `X-Forwarded-Proto`.

## Version sources and contributing

Exact versions are in the [application project](src/FinanceControl.Bff/FinanceControl.Bff.csproj),
[test project](tests/FinanceControl.Bff.Tests/FinanceControl.Bff.Tests.csproj),
their `packages.lock.json` files and the [Dockerfile](Dockerfile).
Use PRs for changes and run the checks above. Public changes must keep the
OpenAPI snapshot and clients compatible. Keep `README.md` (English) and
`README.pt-BR.md` synchronized, including commands, links and diagrams; both
languages should be reviewed before merging.
