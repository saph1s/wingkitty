# Container Deployment Guide (Podman & Docker)

WingKitty ships as a **rootless, container-agnostic OCI image** built from [
`deploy/Containerfile`](../../deploy/Containerfile) and works identically with **Podman** and **Docker**.

## Building & Running with Podman

```bash
# Build OCI image
podman build -f deploy/Containerfile -t wingkitty:local .

# Generate a local dev TLS certificate for Nginx (in production, mount your corporate PKI cert/key)
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes \
  -keyout deploy/nginx/certs/tls.key \
  -out deploy/nginx/certs/tls.crt \
  -days 365 \
  -subj "/CN=localhost" \
  -addext "subjectAltName=DNS:localhost,IP:127.0.0.1"

# Start full stack (PostgreSQL 18 + SeaweedFS S3 + rootless Nginx HTTPS)
podman compose -f deploy/compose.yaml up -d

# Or lean stack without external S3 (PostgreSQL 18 + Local FS + rootless Nginx HTTPS)
podman compose -f deploy/compose.localfs.yaml up -d
```

> **SELinux Note (RHEL / Fedora / Rocky / AlmaLinux):** Bind mounts in `deploy/compose.yaml` include the `:Z` label so
> rootless Podman containers can read mounted configs cleanly.
>
> **Nginx `X-Accel-Redirect`:** When running `DeliveryMode=Proxied` with `Local` storage, uncomment the
> `/internal-blobs/` block in [`deploy/nginx/wingkitty.conf`](../../deploy/nginx/wingkitty.conf), mount
> `wingkitty_blobs`
> read-only into Nginx, and set `WingKitty__Storage__XAccelPrefix=/internal-blobs` so Nginx streams multi-gigabyte
> installers directly without buffering through Kestrel.

## Running Testcontainers Integration Tests with Podman

On macOS or rootless Linux, point Testcontainers to the Podman API socket:

```bash
# macOS (after `podman machine start`)
export DOCKER_HOST="unix://$(podman machine inspect --format '{{.ConnectionInfo.PodmanSocket.Path}}')"
export TESTCONTAINERS_RYUK_DISABLED=true

dotnet test --project tests/WingKitty.IntegrationTests/WingKitty.IntegrationTests.csproj
```

## Mounted Secrets & Master KEK (No Plaintext ENV Secrets)

Mount secret files into `/run/secrets` (via OpenBao Agent / HashiCorp Vault Agent, Kubernetes Secrets Store CSI /
projected volumes, Podman secrets, or Docker secrets):

- `WingKitty__Security__SecretsDir=/run/secrets` — loads `KeyPerFile` configuration overrides (e.g.,
  `/run/secrets/WingKitty__Database__ConnectionString`).
- `WingKitty__Security__KekFile=/run/secrets/wingkitty-kek.key` — 256-bit base64 Master KEK for AES-256-GCM envelope
  encryption of stored secrets and signing keys.

## Trusting Custom Corporate Root CAs (Rootless)

Mount your corporate Root CA `.crt` files into `/etc/wingkitty/certs` (read-only). Because the image sets
`SSL_CERT_DIR=/etc/wingkitty/certs:/etc/ssl/certs`, OpenSSL 3.5 and .NET 11 trust mounted CAs automatically **without
needing root privileges**.
