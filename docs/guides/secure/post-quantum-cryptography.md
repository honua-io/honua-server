---
type: guide
title: "Post-quantum cryptography and CNSA 2.0 readiness"
description: "Understand which Honua Server cryptographic surfaces ship post-quantum algorithms today, how to verify hybrid TLS 1.3 per hop, and what remains on the CNSA 2.0 roadmap."
---
# Post-quantum cryptography and CNSA 2.0 readiness

Understand which Honua Server cryptographic surfaces ship post-quantum algorithms today, how to verify hybrid TLS 1.3 per hop, and what remains classical or roadmap-tracked under NIST FIPS 203/204/205 and CNSA 2.0.

> **Verify every boundary.** Post-quantum readiness is a property of each cryptographic boundary, not a single server toggle. Do not infer hybrid TLS key exchange from the server container image or from a TLS 1.3 cipher suite alone; qualify each network hop independently.

## Current cryptographic posture

| Surface | Algorithm / mechanism | Status | Notes |
|---|---|---|---|
| Offline Pro/Enterprise license verification | FIPS 204 pure `ML-DSA-65` (1952-byte public key, 3309-byte signature) | Shipped | Verified in-process via BouncyCastle (`MlDsa65` / `MlDsaLicenseSignatureVerifier`); no OpenSSL 3.5 host dependency for signature checks. |
| Studio AI transcript provenance | FIPS 204 pure `ML-DSA-65` via AWS KMS `ML_DSA_65` (`ML_DSA_SHAKE_256`, `EXTERNAL_MU`) | Shipped | Signed server-side and verified cross-implementation by `@honua/sdk-js` (`@noble/post-quantum`). |
| Edge / ingress client TLS | TLS 1.3 hybrid `X25519MLKEM768` (FIPS 203 ML-KEM-768 + X25519) | Deployment-qualified | Enabled on the AWS ALB listener via `ELBSecurityPolicy-TLS13-1-2-Res-PQ-2025-09`; verify each hop with the [deployment TLS qualification guide](https://github.com/honua-io/honua-iac/blob/trunk/docs/tls-qualification.md). |
| Production container TLS stack | Ubuntu 26.04 (`resolute`) runtime rootfs with OpenSSL 3.5+ (`libssl3t64_libs`) | Shipped | Enables native OpenSSL 3.5+ ML-KEM / ML-DSA capability in production serving images. Local dev and CI hosts running OpenSSL 3.0.x report native `MLKem.IsSupported = false` and `MLDsa.IsSupported = false`. |
| Symmetric encryption and HMACs | AES-256-GCM, SHA-256, HMAC-SHA256 | Shipped | 256-bit symmetric keys and SHA-256 hashes retain 128-bit post-quantum security margin; connection encryption uses AES-256-GCM with managed KMS/Vault wrapping keys. |
| OIDC / JWKS token validation | RS256/384/512, PS256/384/512, ES256/384/512, HS256/384/512 | Classical (IdP-dependent) | Governed by your external identity provider and JOSE/JWA standards adoption for post-quantum JWS algorithms. |
| Database and internal hops | PostgreSQL TLS (`SSL Mode=VerifyFull`), internal proxy-to-app hops | Classical / hop-dependent | Managed database services and internal meshes negotiate key exchange independently of the public edge listener. |
| CNSA 2.0 parameter sets (`ML-DSA-87`, `ML-KEM-1024`, `SLH-DSA`) | FIPS 204 Level 5 / FIPS 203 Level 5 / FIPS 205 | Roadmap | License v2 and Studio AI transcript v2 wire contracts currently pin `ML-DSA-65` (NIST Security Category 3). Upgrading to CNSA 2.0 Level 5 parameter sets requires coordinated cross-repo wire-version migration. |

## Steps

### 1. Configure ML-DSA-65 trust and managed signing

- **Offline licensing:** Mount or inject the trusted `ML-DSA-65` public key map through `Licensing__TrustedKeysSecretRef` (or the configured trust file) as documented in [Editions and licensing](../../concepts/editions-and-licensing.md). Version 2 licenses are verified with pure FIPS 204 `ML-DSA-65` without calling an external issuer at runtime.
- **Studio AI transcript signing:** Provision a retained AWS KMS `ML_DSA_65` key (`SIGN_VERIFY`) with IAM `kms:Sign` restricted to `kms:SigningAlgorithm = ML_DSA_SHAKE_256` and wire `StudioAiProxy__TranscriptSigning__*` per [Bring your own model](../../studio/byom.md).

### 2. Qualify hybrid TLS 1.3 per transport hop

TLS termination creates a separate handshake on every hop:

1. Verify the client-to-edge listener negotiates TLS 1.3 with `X25519MLKEM768` using the [deployment TLS qualification guide](https://github.com/honua-io/honua-iac/blob/trunk/docs/tls-qualification.md) and [TLS and mTLS](tls-and-mtls.md).
2. Verify proxy-to-server, PostgreSQL (`SSL Mode=VerifyFull`), and outbound KMS/IdP connections separately — do not treat a passing edge probe as evidence for downstream hops.
3. Once your deployment's client-facing hop is qualified for hybrid `X25519MLKEM768` key exchange, record that attestation for compliance reporting:

```bash
Compliance__Encryption__HybridTlsAttested=true
```

### 3. Inspect post-quantum posture in the compliance dashboard

Read the compliance snapshot through the typed admin control-plane client (`getComplianceDashboard` in `@honua/sdk-js` or `honua-admin`) or the Honua Console compliance view (see [Check compliance posture](compliance.md)), and inspect `encryption.postQuantum`:

- `signingAlgorithms` lists the active post-quantum signing algorithms (`ml-dsa-65`).
- `signingSurfaces` lists active surfaces derived from the running configuration: `licensing` is always active for v2 offline license verification, and `studio-ai-transcripts` is included only when `StudioAiProxy` is enabled with both a `KeyId` and an immutable AWS KMS `KeyArn`.
- `nativeMlKemSupported` and `nativeMlDsaSupported` report live runtime probes (`MLKem.IsSupported` / `MLDsa.IsSupported`) from the host OpenSSL / OS crypto stack — `true` on OpenSSL 3.5+ Resolute containers and `false` on older OpenSSL 3.0 hosts.
- `hybridTlsPosture` reports:
  - `operator-attested` when `Compliance__Encryption__HybridTlsAttested=true`
  - `runtime-capable` when the server runtime itself has native ML-KEM support (`nativeMlKemSupported=true`) without an explicit edge attestation
  - `unverified` when neither edge attestation nor native runtime ML-KEM support is present

Exported PDF compliance reports (`exportComplianceReport` with `format: "pdf"`) include the same post-quantum posture summary under **Encryption posture**.

## CNSA 2.0 alignment notes

- **What Honua aligns with today:** FIPS 204 (`ML-DSA-65`) for offline licensing and Studio AI transcript provenance, FIPS 203 hybrid `X25519MLKEM768` on qualified AWS ALB/NLB edges, OpenSSL 3.5+ production runtime images, and AES-256-GCM / SHA-256 symmetric primitives.
- **What remains ahead for full CNSA 2.0 compliance:**
  - Transitioning signed artifact schemas (licenses, transcripts, and future capture provenance) from Category 3 (`ML-DSA-65`) to Category 5 (`ML-DSA-87`) or stateless hash-based signatures (`SLH-DSA`, FIPS 205) in coordinated versioned contracts.
  - Adopting `ML-KEM-1024` / pure post-quantum TLS key exchange as cloud load balancers, managed PostgreSQL endpoints, and browsers standardize CNSA 2.0 TLS profiles.
  - Migrating OIDC/JWKS token verification once external identity providers and `Microsoft.IdentityModel` ship standardized post-quantum JWS algorithms.

## Next steps

- [Terminate TLS and require client certificates](tls-and-mtls.md)
- [Check compliance posture](compliance.md)
- [Harden a production deployment](production-checklist.md)
