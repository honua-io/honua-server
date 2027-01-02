---
type: guide
title: "Terminate TLS and require client certificates"
description: "Configure browser-to-edge and PostgreSQL TLS, verify each deployment hop independently, and optionally require client certificates on admin and native surfaces."
resource: "honua://capability/identity.mtls-client-certificate"
---
# Terminate TLS and require client certificates

Configure browser-to-edge and PostgreSQL TLS, verify each deployment hop independently, and optionally require client certificates on admin and native surfaces.

> **Experimental.** Native mTLS / client-certificate authentication (`security.mtls`) is off
> by default. `Authentication__ClientCertificates__Mode` alone has no effect — also set
> `Capabilities__Experimental__security.mtls__Enabled=true` (or the global
> `Capabilities__Experimental__Enabled=true` switch) to enable it.

**Prerequisites:** A reverse proxy or load balancer you control (nginx, ALB, Application Gateway, ingress), and an admin API key for the trust-management endpoints.

## Steps

### 1. Terminate TLS at the edge

Terminate TLS at your proxy/load balancer — Honua binds plain HTTP behind it — then tell Honua about the proxy so client IPs and public URLs resolve correctly:

```bash
ForwardedHeaders__Enabled=true
ForwardedHeaders__ForwardLimit=2
ForwardedHeaders__KnownProxies__0=10.0.0.10
PUBLIC_BASE_URL=https://gis.example.com
SecurityHeaders__EnableHsts=true
SecurityHeaders__HstsMaxAge=31536000
```

`KnownProxies` must list only trusted hops; when the proxy's address changes (a cloud load balancer), list its subnet in `ForwardedHeaders__KnownNetworks__0` (CIDR) instead. If TLS ends at an edge in front of an HTTP load balancer that rewrites `X-Forwarded-Proto`, set `ForwardedHeaders__ProtoHeaderName` to the header the edge sends (for CloudFront, `CloudFront-Forwarded-Proto`; see [AWS ECS/Fargate](../deploy/cloud-deployments.md#aws-ecsfargate)). `PUBLIC_BASE_URL` drives absolute links and `Location` headers (the request `Host` header is never reflected). Direct Kestrel HTTPS is supported, but the proxy-first pattern keeps certificate rotation out of the app.

### 2. Verify each transport hop

TLS termination creates a new connection on each side of the proxy. Record the
negotiated TLS version and key exchange group for each hop and use a separate
capture or platform log for a proxy-initiated connection. A successful
TLS 1.3 handshake that selects `X25519MLKEM768` demonstrates hybrid key
exchange for that connection. The certificate authentication algorithm and the
TLS 1.3 cipher suite do not identify the key exchange group.

The production AWS ALB listener supports hybrid key exchange through the IaC
policy. Helm delegates client TLS to the installed ingress controller, and its
default backend to Honua uses HTTP. Direct container and Compose installations
use their configured proxy or Kestrel listener. Check PostgreSQL and the
managed key service separately from the client-facing connection. The
[deployment TLS qualification guide](https://github.com/honua-io/honua-iac/blob/trunk/docs/tls-qualification.md)
lists the checks and platform boundaries.

### 3. Encrypt the database connection

Honua connects to PostgreSQL via Npgsql. In production use full verification:

```bash
ConnectionStrings__DefaultConnection="Host=db.example.com;Port=5432;Database=honua;Username=honua_app;Password=$DB_PASSWORD;SSL Mode=VerifyFull;Root Certificate=/etc/ssl/certs/rds-ca.pem;Trust Server Certificate=false"
```

| SSL mode | Use |
|---|---|
| `Require` | Encrypted, no cert verification — internal/staging only |
| `VerifyCA` | Verifies the server CA — managed services with custom CAs |
| `VerifyFull` | Verifies CA and hostname — production |

For AWS RDS/Aurora download the bundle from `https://truststore.pki.rds.amazonaws.com/global/global-bundle.pem`; for Azure Flexible Server use DigiCert Global Root G2 (`https://cacerts.digicert.com/DigiCertGlobalRootG2.crt.pem`). Mount the file into the container and reference it via `Root Certificate`.

### 4. Choose an mTLS enforcement mode

Client-certificate authentication is server-side validation of the *caller's* certificate, aimed at native operator clients and the admin surface:

```bash
Authentication__ClientCertificates__Mode=RequiredForAdmin
```

| Mode | Behavior |
|---|---|
| `Disabled` | Ignore client certificates (default) |
| `Optional` | A valid mapped certificate is one more admin auth scheme; API key/OIDC still work |
| `RequiredForAdmin` | Certificate required for admin path prefixes (default `/api/v1/admin`) |
| `RequiredForNative` | Certificate required for the native gRPC services |
| `RequiredForEnvironment` | Admin paths and the protected gRPC services on every transport, including gRPC-Web |

### 5. Define a trust profile and principal mapping

A trust profile says which issuers to trust; principal mappings turn a certificate SAN into a Honua principal with roles:

```bash
Authentication__ClientCertificates__TrustProfilesRevision=1
Authentication__ClientCertificates__TrustProfiles__0__ProfileId=prod-native
Authentication__ClientCertificates__TrustProfiles__0__EnvironmentId=prod
Authentication__ClientCertificates__TrustProfiles__0__AcceptedIssuerSubjects__0=CN=Honua Prod Operator CA
Authentication__ClientCertificates__TrustProfiles__0__RequireChainTrust=true
Authentication__ClientCertificates__TrustProfiles__0__AllowedSanTypes__0=SanUri
Authentication__ClientCertificates__TrustProfiles__0__PrincipalMappings__0__MappingId=prod-console-admin
Authentication__ClientCertificates__TrustProfiles__0__PrincipalMappings__0__MatchType=SanUri
Authentication__ClientCertificates__TrustProfiles__0__PrincipalMappings__0__MatchValue=spiffe://honua/prod/console-admin
Authentication__ClientCertificates__TrustProfiles__0__PrincipalMappings__0__PrincipalId=native-prod-admin
Authentication__ClientCertificates__TrustProfiles__0__PrincipalMappings__0__Roles__0=admin
```

`AcceptedIssuerSubjects` alone is forgeable, so the server requires `RequireChainTrust=true` with it; for a private CA not in the OS trust store, add `CustomTrustAnchorCertificates`. Prefer SAN URI/email mappings over subject fallback. The mapped principal must still satisfy admin RBAC.

### 6. Forward certificates from a trusted proxy (optional)

If TLS (including the client handshake) terminates at the proxy, enable forwarded certificates only when the proxy strips inbound spoofed headers:

```bash
Authentication__ClientCertificates__ForwardedCertificate__Enabled=true
Authentication__ClientCertificates__ForwardedCertificate__HeaderName=X-Forwarded-Client-Cert
Authentication__ClientCertificates__ForwardedCertificate__TrustedProxyNetworks__0=10.0.0.0/24
```

Headers arriving from outside `TrustedProxyNetworks` are rejected with `client_certificate_forwarding_untrusted`.

### 7. Manage trust at runtime

Profiles, mappings, and revocations are also manageable without restarts under `/api/v1/admin/security/client-certificates/*` (list/create/update/delete profiles, `.../mappings`, `.../revocations` by SHA-256 fingerprint or issuer+serial). Mirror admin mutations back into your configuration source so they survive restarts and multi-node rollout.

## Verify

Probe a certificate without storing it:

> Use the authorized [API explorer](../../reference/openapi-and-explorer.md) for `POST /api/v1/admin/security/client-certificates/validate`.

```json
{ "success": true, "data": { "valid": true, "profileId": "prod-native" } }
```

Untrusted certificates return `200` with `data.valid=false` and a stable `data.code`. Then hit a protected admin route with and without the certificate: failures return `401` problem details with codes like `client_certificate_missing`.

## Troubleshoot

| Symptom | Fix |
|---|---|
| `client_certificate_untrusted_issuer` / `_untrusted_chain` | The chain must build cryptographically without AIA downloads (`DisableCertificateDownloads`); install intermediate CAs in the server's trust store, or configure the private root CA in `CustomTrustAnchorCertificates`. An intermediate can be listed beside its root, but an intermediate alone stays untrusted. |
| TLS handshake or request validation fails for a client certificate issued by an intermediate CA | Honua disables AIA issuer downloads during both the Kestrel TLS handshake and request-time chain validation (direct TLS and forwarded certificates). Have the client send its full chain for the TLS handshake, and install intermediate CAs in the server's trust store or list the issuing intermediate beside its root CA in `CustomTrustAnchorCertificates` so request-time validation can build the chain. |
| `client_certificate_forwarding_untrusted` behind a proxy | The immediate peer IP is outside `TrustedProxyNetworks`; when `ForwardedHeaders__Enabled=true` Honua checks the pre-rewrite peer IP, so list the proxy's real address. |
| Profile rejected at startup or upsert (`400`) | Enabled profiles need an issuer subject, thumbprint, or custom anchor — and `AcceptedIssuerSubjects` requires `RequireChainTrust=true`. |
| Browser/gRPC-Web users prompted for certificates | `RequiredForNative` and `RequiredForAdmin` exempt `application/grpc-web*` requests to the gRPC services. `RequiredForEnvironment` has no transport exemption: gRPC-Web callers need a client certificate, presented directly or forwarded by a trusted proxy. |
| Native gRPC mTLS fails locally | mTLS-required modes need HTTPS/HTTP2 to Kestrel (or trusted TLS termination); local h2c ports cannot satisfy them. |

More general failures: [Troubleshooting](../deploy/troubleshooting.md).

## Next steps

- [Post-quantum cryptography and CNSA 2.0 readiness](post-quantum-cryptography.md)
- [Production security checklist](production-checklist.md)
- [Authenticate clients](authentication.md)

Increment `Authentication__ClientCertificates__TrustProfilesRevision` whenever changing the configured trust-profile set, including removals and principal mappings. PostgreSQL commits the profiles and their ownership record together and ignores equal or older revisions, so an older task starting during a rolling deployment cannot undo the new configuration. Administrator revocations and disables remain effective across configuration updates.
