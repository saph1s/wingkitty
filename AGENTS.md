# AGENTS.md — WingKitty Engineering Contract

This document defines the authoritative architecture invariants, conventions, build/verification commands, and module
ownership rules for **WingKitty** (for both human contributors and AI coding agents).

> If `.local/` exists in the local checkout (e.g., `.local/architecture/ARCHITECTURE.md` and
> `.local/roadmap/PHASE_*.md`), consult it for full architecture diagrams and granular phase checklists. Never commit
> anything inside `.local/`.

---

## 1. Non-Negotiable Architecture Invariants

1. **Backend Stack:** **.NET 11** (`net11.0`, C# 15), **ASP.NET Core Minimal APIs only** — do **not** introduce MVC
   Controllers (`[ApiController]` / `ControllerBase`). Group endpoints into vertical feature modules
   (`IEndpointModule` / C# 14 `extension(...)` blocks).
    * Prefer modern C# 14–15 / .NET 11 primitives: primary constructors, `field` keyword for validated/normalized
      properties, `FrozenSet` for static catalogs, `TimeProvider` via DI instead of `DateTimeOffset.UtcNow` in testable
      services, and omit `{}` on simple single-line control-flow statements (`csharp_prefer_braces = when_multiline`).
    * Use built-in Minimal API validation (`AddValidation()`) for Management API (`/api/v1/...`) DTOs with an explicit
      error response shape; **never** apply generic validation/problem-details error envelopes to WinGet REST endpoints
      (`/s/...`), which MUST strictly follow the official `WinGetError` schema.
    * Use `HybridCache` (with feed/package tag invalidation on publish/quarantine) for hot read-only WinGet endpoints
      (`GET /information`, `GET /packageManifests/{id}`).
2. **Database:** **PostgreSQL 18+ minimum** via **EF Core 11 + Npgsql 11.0**. Do **not** add SQLite or dual-provider
   abstractions.
    * Use **`UUIDv7`** (`Guid.CreateVersion7()` in C#, `DEFAULT uuidv7()` in PG 18) for all surrogate UUID primary keys.
    * Keep `Blobs.Sha256` as the natural Content-Addressable primary key (and also store `Sha512`).
    * Leverage Npgsql 11 / EF Core 11 `.ToJson()` Complex Types (for structured JSONB columns such as `Switches`,
      `Authenticode`, `ArpEntries`) with member indexing (`HasIndex`), plus `pg_trgm` GIN indexes for fast
      `POST /manifestSearch`.
3. **WinGet REST Protocol Strictness (`WingKitty.Protocol`):**
    * WinGet REST endpoints MUST use the source-generated **`WinGetJsonContext`** / `WinGetJsonSerializer`
      (**`PropertyNamingPolicy = null` (PascalCase)** and
      **`DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull`**).
    * Never emit empty arrays where the official WinGet OpenAPI schema specifies `minItems: 1` — omit the property
      instead.
    * `POST /manifestSearch` MUST return **`204 No Content`** when no packages match.
    * Store manifests canonically in **v1.12** shape and downgrade dynamically based on the client `Version` header
      (`1.4.0`..`1.12.0`).
    * Keep the WinGet API serializer completely separate from the Management API serializer (`/api/v1/...`, which uses
      camelCase JSON + OpenAPI).
4. **Security, Secrets & Post-Quantum Readiness (PQC):**
    * **Never** require a raw `HMAC_SECRET` in plaintext ENV. Internal `/dl/{token}/{filename}` links MUST use **ASP.NET
      Core Data Protection (`ITimeLimitedDataProtector`)** backed by PostgreSQL `DataProtectionKeys` with automatic
      90-day key rotation.
    * Support **KeyPerFile / mounted container secrets** (`WingKitty__Security__SecretsDir`, Podman/Kubernetes/Docker
      compatible) for all sensitive values and a 256-bit symmetric Master KEK (`WingKitty__Security__KekFile`) or
      Vault/KMS for key-ring encryption at rest (do not wrap keys with RSA-only certificates).
    * Long-lived signatures (Audit Log checkpoints, Offline Air-Gap bundles, external CDN signing) MUST go through
      crypto-agile `ISigningKeyProvider` (`SigningKeys` table with `kid` + `alg`) preferring `.NET 11` **`ML-DSA-65`** /
      **`CompositeMLDsa`** / **`SLH-DSA`** when `IsSupported` (OpenSSL 3.5+), with clean fallback.
    * Store `FeedTokens` with 256-bit CSPRNG entropy hashed as **`SHA-512`**; hash local break-glass passwords with
      **`Argon2id`**.
    * Enforce Zip Bomb limits, Path Traversal checks, and process timeouts on all untrusted binary analyzers (`msiinfo`,
      `ZipArchive`, `PeNet`).
5. **Storage & Delivery:**
    * Support both **`S3`** (SeaweedFS / AWS S3 / Ceph RGW) and **`LocalFs`** behind `IBlobStore` (Content-Addressable
      by SHA-256).
    * Respect `DeliveryMode`: `DirectPresigned`, `Proxied` (with `Accept-Ranges` and optional `X-Accel-Redirect`), and
      `CdnRedirect`.
6. **Permission-Based RBAC & Identity:**
    * Never hardcode role-name checks (`IsInRole("Admin")`) in handlers — always authorize against **atomic permission
      keys** (`package.approve`, `feed.manage`, etc.) resolved from `Roles` + `Groups` + `RoleBindings` (`Global` /
      `Feed` / `PackagePrefix`) using Default-Deny + Union.
    * Enforce **4-Eyes** (`CreatedByUserId != ReviewerUserId`) on feeds with `RequireFourEyesApproval = true`, and
      prevent privilege escalation when assigning roles.
    * Keep `Users` and `Groups` schema ready for **OIDC** (Phase 1) and **SCIM 2.0 / LDAP** (Phase 4): `ExternalId`,
      `IdentitySource`, `IsActive`, `DeactivatedAt`.
7. **Frontend (`web/`):**
    * **Nuxt 4 + Nuxt UI v4 + Unovis (`@unovis/vue`, `@unovis/ts`) + TypeScript + Pinia** with plain CSS (Tailwind CSS
      v4 / Lightning CSS — do not add SCSS), `@nuxt/devtools`, and Prettier (`web/.prettierrc`) +
      `eslint-config-prettier`.
    * **SPA mode (`ssr: false`)** built via `nuxt generate` and embedded into `src/WingKitty.Api/wwwroot/` (zero Node.js
      in the production runtime container).
    * **Package Manager:** **Node.js LTS + Yarn 4 (Berry)** via Corepack with **`nodeLinker: node-modules`** in
      `web/.yarnrc.yml`. Do not enable Yarn PnP or commit `.yarn/cache`.
    * **i18n:** **English (`en`) is the primary/default language**; Russian (`ru`) is the secondary built-in locale.
      Never hardcode untranslated UI strings in components.
    * Generate TypeScript API clients directly from the `.NET 11` Management OpenAPI spec (`openapi-typescript` /
      `openapi-fetch`) — never hand-write duplicate API DTOs in `web/`.
8. **Containers & Tooling (OCI-Standard Naming):**
    * Use container-agnostic OCI names: **`Containerfile`** (not `Dockerfile`) and **`compose.yaml`** /
      `compose.*.yaml` (not `docker-compose.yml`). Keep **`.dockerignore`** at the repository root (the single ignore
      filename honored universally by Podman, Buildah, Docker BuildKit, and `docker compose` / `podman compose`).
    * All container definitions (`deploy/Containerfile`, `deploy/compose.yaml`) MUST run **rootless** and work
      identically on **Podman** and **Docker** (avoid Docker-only assumptions; document `DOCKER_HOST` for Testcontainers
      on Podman).
    * Runtime OCI image MUST include **OpenSSL 3.5+** (for native `.NET 11` PQC), **`msitools`** (`msiinfo`), and
      automatic CA certificate import from `/etc/wingkitty/certs/*.crt`.
9. **Observability & Testing:**
    * Use **NLog 6** for structured logging, **OpenTelemetry** (Prometheus `/metrics` + opt-in OTLP), and opt-in
      **Sentry 7** via `Sentry.OpenTelemetry.Exporter` (all external telemetry MUST be disabled when
      `WingKitty:Network:AirGap = true`).
    * Run .NET tests on **Microsoft.Testing.Platform v2** with **`xunit.v3` 4.x** (do not reintroduce legacy VSTest
      packages).
10. **No Scope Creep into RMM/MDM:**

* Do not build an endpoint management agent. Provide clean APIs, passive download stats, GPO/ADMX exports, and RMM
  integration scripts instead.

---

## 2. Repository Layout & Parallel Module Ownership

When multiple agents (e.g., `/swarm`) or contributors work in parallel, respect these ownership boundaries:

| Path / Project                                                        | Primary Responsibility                                                                                                         | Parallel Edit Safety                                  |
|:----------------------------------------------------------------------|:-------------------------------------------------------------------------------------------------------------------------------|:------------------------------------------------------|
| `Directory.Build.props`, `Directory.Packages.props`, `WingKitty.slnx` | Solution & Central Package Management                                                                                          | **Coordinator-only** (serialize changes)              |
| `src/WingKitty.Core/Data/Migrations/` & `AppDbContext.cs`             | EF Core 11 migrations & `AppDbContext`                                                                                         | **Coordinator-only** (one migration author at a time) |
| `src/WingKitty.Protocol/`                                             | WinGet REST v1.4–v1.12 DTOs, `WinGetVersionComparer`, downgrade mapper, YAML ↔ JSON                                            | Independent vertical                                  |
| `src/WingKitty.Analyzers/`                                            | `msiinfo` MSI parser, MSIX, `PeNet` + Authenticode, ZIP, fonts, MSI+MST packer                                                 | Independent vertical                                  |
| `src/WingKitty.Core/`                                                 | Data models (`Data/`), `Storage/`, `Security/` (DataProtection, KEK, PQC, RBAC), `Features/` (vertical services + Quartz jobs) | Parallel by `Features/<Name>/` or subfolder           |
| `src/WingKitty.Api/`                                                  | Thin ASP.NET Core 11 Minimal API host (`Endpoints/`, `Middleware/`, OpenAPI, SPA `wwwroot`)                                    | Parallel by `Endpoints/<Name>/`                       |
| `src/WingKitty.Cli/`                                                  | Cross-platform CLI (`push`, `analyze`, `promote`, `sync`, `export`)                                                            | Independent vertical                                  |
| `web/`                                                                | Nuxt 4 + Nuxt UI v4 + Unovis SPA                                                                                               | Fully isolated from `.NET`                            |
| `deploy/`, `.github/`                                                 | `Containerfile`, `compose.yaml`, Nginx configs, CI/CD                                                                          | Independent vertical                                  |

---

## 3. Standard Commands (Build, Test, Lint, Format, Codegen)

```bash
# .NET build & tests (Microsoft.Testing.Platform v2 via global.json + xUnit v3 4.x)
dotnet build WingKitty.slnx
dotnet test --solution WingKitty.slnx
dotnet test --project tests/WingKitty.UnitTests/WingKitty.UnitTests.csproj

# .NET integration tests (PostgreSQL 18 + SeaweedFS S3 via Testcontainers; on Podman export DOCKER_HOST first)
dotnet test --project tests/WingKitty.IntegrationTests/WingKitty.IntegrationTests.csproj

# Frontend (Node.js LTS + Yarn 4 via Corepack)
cd web
corepack enable
yarn install --immutable
yarn format:check
yarn lint
yarn typecheck
yarn generate
```

---

## 4. Definition of Done (Every PR / Task)

- [ ] `dotnet build` succeeds with zero warnings treated as errors (nullable reference types enabled).
- [ ] All unit tests pass; protocol changes include tests verified against official WinGet OpenAPI schemas
  (`docs/schemas/`).
- [ ] Any Management API schema change regenerates the TypeScript API types in `web/` and passes `yarn typecheck`.
- [ ] New UI copy is added to both `web/i18n/locales/en.json` (primary) and `web/i18n/locales/ru.json`.
- [ ] No secrets, `.env` files, or `.local/` artifacts are staged in Git.
- [ ] Container & Compose changes remain rootless and compatible with both Podman and Docker.
