# Nginx TLS Certificates Directory

Place your server TLS certificate and private key here before starting `deploy/compose.yaml` or
`deploy/compose.localfs.yaml`:

- `tls.crt` — PEM certificate (or fullchain from your corporate CA / ACME)
- `tls.key` — PEM private key (readable by rootless Nginx UID `101` or `0644` inside a restricted dir)

`*.crt` and `*.key` files are gitignored and will never be committed.

## Quick Local Development Certificate

```bash
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes \
  -keyout deploy/nginx/certs/tls.key \
  -out deploy/nginx/certs/tls.crt \
  -days 365 \
  -subj "/CN=localhost" \
  -addext "subjectAltName=DNS:localhost,IP:127.0.0.1"
```
