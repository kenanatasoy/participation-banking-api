# Participation Banking API

[![CI](https://github.com/kenanatasoy/participation-banking-api/actions/workflows/ci.yml/badge.svg)](https://github.com/kenanatasoy/participation-banking-api/actions/workflows/ci.yml)

A core-banking style REST API for a **participation (interest-free) bank**, built with **.NET 8**,
**ASP.NET Core minimal APIs**, **EF Core + PostgreSQL** and **RabbitMQ**.

It focuses on the parts that are hard to get right in real banking backends:

| Concern | How it is handled |
|---|---|
| Money is never created or lost | **Double-entry ledger**: every movement is a balanced `Posting` whose lines sum to zero |
| No overdrafts / lost updates under load | **Optimistic concurrency** on accounts (PostgreSQL `xmin`), automatic retry on fresh data |
| A retried HTTP call must not pay twice | **Idempotency-Key** stored in the same DB transaction as the posting; replays return the original result |
| Events must not be lost or invented | **Transactional outbox** + background relay to RabbitMQ (publisher confirms, `FOR UPDATE SKIP LOCKED`) |
| Participation-banking profit sharing | **Kâr payı dağıtımı** weighted by balance-days, exact to the kuruş (largest-remainder rounding) |
| Security | JWT bearer auth, customers only see their own accounts, staff-only operations behind a policy |
| Errors | RFC 7807 `application/problem+json` with stable error codes |

## Architecture

```mermaid
flowchart LR
    Client -->|JWT| Api[ParticipationBanking.Api<br/>minimal APIs, auth, ProblemDetails]
    Api --> App[Application<br/>use cases, ports, idempotency, retries]
    App --> Domain[Domain<br/>Account, Posting, IBAN, profit calculator]
    Infra[Infrastructure<br/>EF Core, repositories, outbox relay] --> App
    Infra --> PG[(PostgreSQL)]
    Infra -->|outbox relay| MQ[(RabbitMQ<br/>topic: banking.events)]
```

Clean Architecture: the **Domain** has no dependencies, the **Application** layer only knows
interfaces (`IAccountRepository`, `IUnitOfWork`, `IOutbox`, ...), and **Infrastructure** implements them.
The domain and use cases are therefore unit-tested without a database.

### Transfer flow

```mermaid
sequenceDiagram
    participant C as Client
    participant A as API
    participant DB as PostgreSQL
    participant R as Outbox relay
    participant MQ as RabbitMQ
    C->>A: POST /api/v1/transfers (Idempotency-Key: k1)
    A->>DB: key k1 already used?
    alt replay
        DB-->>A: original posting
        A-->>C: 200 OK + Idempotent-Replayed: true
    else first time
        A->>A: Posting.Book(debit from, credit to)
        A->>DB: ONE transaction: balances (xmin check) + posting + lines + idempotency key + outbox row
        A-->>C: 201 Created
        R->>DB: SELECT ... FOR UPDATE SKIP LOCKED
        R->>MQ: publish banking.transfer.completed (confirm)
    end
```

## Domain highlights

- **Accounts**: `Current` (cari hesap), `Participation` (katılma hesabı) and bank-internal `System` accounts
  (cash settlement and profit pool per currency). Turkish IBANs with real ISO 13616 mod-97 check digits
  (fictional bank code `00999`).
- **Ledger**: `Posting` = journal entry, `PostingLine` = signed amount + running balance. Balances are
  materialised on the account and updated in the same transaction as the lines.
- **Profit distribution**: for a closed period the pool profit is split between the bank and depositors by
  the customer share ratio (e.g. 80/20). The customers' part is divided by each participation account's
  **balance-days** (Σ balance × days held), reconstructed from the ledger, and rounded with the
  largest-remainder method so the shares add up to the distributable amount exactly. A period can be
  distributed only once per currency.

## Run it

```bash
docker compose up --build
```

- Swagger UI: http://localhost:8080/swagger
- RabbitMQ UI: http://localhost:15672 (guest / guest) - events arrive on exchange `banking.events`
- [`requests.http`](requests.http) walks through tokens, accounts, a deposit, an idempotent transfer,
  a statement and a profit distribution.

Get a token (Development only) and call the API:

```bash
TOKEN=$(curl -s -X POST localhost:8080/dev/token -H 'Content-Type: application/json' -d '{"subject":"alice"}' | jq -r .access_token)
curl -s -X POST localhost:8080/api/v1/accounts -H "Authorization: Bearer $TOKEN" \
     -H 'Content-Type: application/json' -d '{"type":"Participation","currency":"TRY"}'
```

## API

| Method | Path | Who |
|---|---|---|
| `POST` | `/api/v1/accounts` | customer - open a `Current` or `Participation` account |
| `GET` | `/api/v1/accounts` | customer - my accounts |
| `GET` | `/api/v1/accounts/{id}` | owner / staff |
| `GET` | `/api/v1/accounts/{id}/statement?from&to` | owner / staff - lines with running balance |
| `POST` | `/api/v1/accounts/{id}/deposits` | staff - cash deposit (optional `Idempotency-Key`) |
| `POST` | `/api/v1/transfers` | owner - transfer to an IBAN (**`Idempotency-Key` required**) |
| `POST` | `/api/v1/admin/profit-distributions` | staff - kâr payı dağıtımı for a closed period |
| `GET` | `/health` | anonymous - liveness + database check |

Error codes (in `problem.code`): `insufficient_funds`, `currency_mismatch`, `account_closed`,
`idempotency_key_reused`, `already_distributed`, `contention` (409, safe to retry), ...

## Tests

```bash
dotnet test
```

- **Unit tests** (`tests/ParticipationBanking.UnitTests`): ledger invariants, IBAN check digits,
  balance-days and rounding of profit shares, idempotent replay, retry on concurrency conflicts,
  authorization rules - against in-memory fakes of the ports.
- **Integration tests** (`tests/ParticipationBanking.IntegrationTests`): the real API against PostgreSQL
  started with **Testcontainers** (Docker required). Includes **20 parallel transfers against a balance
  that only covers 10** - the test asserts the account never goes negative and no money is lost.

GitHub Actions runs both suites and builds the Docker image on every push.

## Deliberate simplifications

This is a portfolio project, not a production system. Things a real deployment would add:

- EF Core **migrations** instead of `EnsureCreated` at startup.
- Tokens from a real identity provider (Keycloak, Entra ID); `/dev/token` only exists in Development.
- A hot `CashSettlement` account would be sharded or replaced by batched settlement under real load.
- Daily-accrual profit pools with loss sharing, FX transfers, limits, AML screening and audit trails.

## Tech stack

.NET 8 · ASP.NET Core minimal APIs · EF Core 8 · Npgsql · PostgreSQL 16 · RabbitMQ · JWT ·
Swagger/OpenAPI · xUnit · Testcontainers · Docker / Docker Compose · GitHub Actions
