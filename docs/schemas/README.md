# Official WinGet REST Source OpenAPI Reference Schemas

These OpenAPI 3.0.1 YAML specifications are sourced directly from Microsoft's official reference repository:
https://github.com/microsoft/winget-cli-restsource/tree/main/documentation (MIT License).

They are stored in-repository to enable offline contract testing of `WingKitty.Protocol` and WinGet REST API endpoints
across supported client versions:

- `WinGet-1.4.0.yaml` — baseline enterprise REST schema (Windows 10 / older WinGet clients)
- `WinGet-1.7.0.yaml` — Entra ID authentication, `Icons`, `DownloadCommandProhibited`
- `WinGet-1.10.0.yaml` — `RepairBehavior`, `ArchiveBinariesDependOnPath`, `HasInstallerType`, `InstallerAuthentication`
