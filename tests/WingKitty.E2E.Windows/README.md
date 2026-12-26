# WingKitty Windows E2E Tests (`winget.exe`)

This folder contains an end-to-end verification harness that tests **real `winget.exe`** against a live HTTPS
**WingKitty** instance backed by **PostgreSQL 18**.

## What It Verifies

1. Generates and trusts a local TLS certificate (simulating Corporate PKI).
2. Starts `wingkitty-server` over HTTPS with automatic PostgreSQL 18 migrations.
3. Bootstraps the initial SuperAdmin, creates a `UrlToken` feed, issues a 256-bit feed token, and generates GPO
   onboarding metadata.
4. Builds two real Windows portable executables (`1.0.0` and `1.1.0`), uploads them via the resumable **Chunked Upload
   API**, and publishes them to the feed.
5. Executes the full native `winget.exe` lifecycle over HTTPS:
    - `winget source add --type Microsoft.Rest`
    - `winget search`
    - `winget show`
    - `winget install` (downloading via time-limited DataProtection `/dl/{token}/{filename}`)
    - `winget upgrade` (`1.0.0` -> `1.1.0`)
    - `winget uninstall`
    - `winget source remove`

## Running Locally (Elevated PowerShell on Windows 11 / Server)

```powershell
.\tests\WingKitty.E2E.Windows\Run-WinGetE2E.ps1 `
  -ConnectionString "Host=localhost;Port=5432;Database=wingkitty_e2e;Username=postgres;Password=postgres"
```
