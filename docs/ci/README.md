# WingKitty CI/CD Integration Templates

WingKitty provides first-class CI/CD publishing and promotion via scoped `FeedToken` credentials (`feed:push`,
`feed:promote`) and the cross-platform `wingkitty` CLI.

## Included Templates

- **[github-actions.yml](github-actions.yml)** — GitHub Actions workflow demonstrating binary analysis, chunked CAS
  upload + push (`wingkitty push`), and cross-feed promotion (`wingkitty promote`).
- **[gitlab-ci.yml](gitlab-ci.yml)** — GitLab CI jobs for tagged releases (`corp-dev` push + manual `corp-prod`
  promotion with 4-Eyes approval support).

## Feed Token Scopes

| Scope          | Used By                                                            | Purpose                                                                |
|:---------------|:-------------------------------------------------------------------|:-----------------------------------------------------------------------|
| `feed:read`    | `winget.exe`, `wingkitty promote --source-token`                   | Read WinGet REST source and read private source feeds during promotion |
| `feed:push`    | `wingkitty push`, `/api/v1/uploads/*`, `/api/v1/feeds/{slug}/push` | Upload CAS blobs and publish/submit package versions                   |
| `feed:promote` | `wingkitty promote`, `/promote`                                    | Promote a published package version into the token's target feed       |

## MSI + Transform (`.mst`) Bundles in CI

```bash
wingkitty push ./dist/MyApp.msi \
  --server https://winget.corp.local \
  --feed corp-dev \
  --token "$WINGKITTY_TOKEN" \
  --mst ./transforms/corp-settings.mst \
  --companion ./dist/license.dat
```

WingKitty repackages the MSI, transforms, and companion files into a WinGet `zip` (`NestedInstallerType: msi`) bundle
with safe `TRANSFORMS="..."` silent switches automatically.

> **Notes:**
> - `--feed-id <FEED_UUID>` is optional; when omitted, `wingkitty push` resolves the feed UUID automatically using the
>   `feed:push` token (passing `--feed-id` skips the lookup request).
> - `wingkitty push` and `wingkitty promote` write progress logs to `stderr` and machine-readable JSON strictly to
>   `stdout` (safe to pipe into `jq`).
