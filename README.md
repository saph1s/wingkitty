# WingKitty

**WingKitty** is a Fair Source, self-hosted, enterprise-grade **Windows Package Manager (`winget`) REST Source server**
built with **.NET 11**, **PostgreSQL 18+**, and **Nuxt 4**.

Think of WingKitty as a focused, lightweight, WinGet-native artifact repository (in the spirit of JFrog Artifactory or
ProGet) packaged as a single stateless container — without cloud lock-in or bloated RMM/MDM complexity.

## Key Capabilities

* **Full WinGet REST Source Protocol (`v1.4`–`v1.12`):** supports `msi`, `msix`, `appx`, `exe`, `inno`, `nullsoft`,
  `wix`, `burn`, `portable`, nested `zip`, and native `font` packages, plus `AppsAndFeaturesEntries`,
  `ExpectedReturnCodes`, `RepairBehavior`, and `Dependencies`.
* **Flexible Feed Topology:** **Hosted**, **Mirror**, and **Virtual (Aggregated)** feeds so Windows endpoints only
  configure a single `winget` source.
* **Enterprise Binary Storage & Delivery:** Content-Addressable Storage (CAS by `SHA-256` + `SHA-512`) backed by
  **S3-compatible storage (SeaweedFS, AWS S3, Ceph RGW)** or **Local FS**, chunked multipart uploads for multi-gigabyte
  installers, and configurable `DeliveryMode` (`DirectPresigned`, `Proxied` with `X-Accel-Redirect`, or `CdnRedirect`).
* **Smart Ingestion & Repackaging:** Linux-native analysis of `.msi` (`msitools`), `.msix`, `.exe` (`PeNet` +
  Authenticode verification), and `.zip`, plus an **MSI + `.mst` transform bundle builder**.
* **Upstream Mirroring & Corporate Overlays:** browse and mirror packages from `microsoft/winget-pkgs` with local binary
  re-hosting and persistent corporate overrides (silent switches, scopes, architecture filters) automatically applied to
  new upstream releases.
* **Governance & Security:** Permission-based RBAC (built-in & custom roles, local & external groups), OIDC
  (Authentik/Keycloak), Promotion Pipeline (`dev` → `staging` → `prod`), 4-eyes approval, immutable `prod` releases,
  Quarantine/Yank, GPO `AdditionalSources` JSON export, Air-Gap mode, and post-quantum-ready cryptography (TLS 1.3
  `X25519MLKEM768`, `.NET 11` `ML-DSA` / `SLH-DSA`, Envelope Encryption via mounted Podman/Docker/Kubernetes secrets).
* **Container-First Deployment:** single rootless container (ASP.NET Core 11 + embedded Nuxt 4 SPA) supporting both
  **Podman** and **Docker**.

## Tech Stack

| Layer             | Technology                                                                                   |
|:------------------|:---------------------------------------------------------------------------------------------|
| **Backend**       | .NET 11 (ASP.NET Core Minimal APIs, C# 15, EF Core 11, Npgsql 11.0, Quartz.NET)              |
| **Database**      | PostgreSQL 18+ (native `UUIDv7`, `jsonb` member indexing, `pg_trgm`)                         |
| **Storage**       | S3-compatible (SeaweedFS, AWS S3, Ceph RGW) or Local FS (CAS)                                |
| **Observability** | NLog 6 (JSON logging), OpenTelemetry (Prometheus `/metrics` + OTLP), opt-in Sentry OTLP      |
| **Frontend**      | Nuxt 4 + Nuxt UI v4 + Unovis (SPA mode, Node.js LTS + Yarn 4 Berry via Corepack, i18n EN/RU) |
| **Containers**    | Rootless Podman & Docker (OpenSSL 3.5+ runtime for native .NET 11 PQC)                       |

## Documentation

* [Agent & Contributor Engineering Guide](AGENTS.md)
* [Container Deployment Guide (Podman & Docker)](docs/deployment/CONTAINERS.md)

## License

Licensed under the [Functional Source License, Version 1.1, ALv2 Future License (`FSL-1.1-ALv2`)](LICENSE.md),
converting to Apache 2.0 two years after each release. See [NOTICE](NOTICE) for attribution details.
