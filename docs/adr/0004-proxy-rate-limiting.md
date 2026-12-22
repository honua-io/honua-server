---
type: reference
title: "ADR-0004: Proxy/Edge Rate Limiting"
description: "Places volumetric rate limiting at the edge (WAF/load balancer) rather than relying on in-process application limits."
---
# ADR-0004: Proxy/Edge Rate Limiting

## Status
Accepted

> **Amendment (2026-12-21):** The core posture stands: volumetric rate limiting belongs at the edge (WAF / load balancer). On `origin/trunk`, `src/Honua.Server/Features/Infrastructure/RateLimiting/RateLimitingOptions.cs` and `src/Honua.Server/appsettings.Security.json` keep general application-level rate limiting off by default (`RateLimiting:General:Enabled: false`) while retaining an opt-in limiter (`RateLimitingMiddleware.cs`, `RateLimitEndpoints.cs`) and active authentication/abuse throttles (`RateLimiting:Throttles:Enabled: true`). References below to the retired external cache describe the former architecture; that cache has been removed from Honua Server.

## Context
The MVP needs protection against abuse and runaway queries. Application-level rate limiting added
complexity (configuration, testing, external cache options) and still enforced limits per instance rather than
globally across a load balancer.

## Decision
Remove application-level rate limiting from Honua Server. Rate limiting is enforced at the edge
(nginx/ALB/API gateway) where limits are global, centralized, and aligned with deployment topology.

## Consequences

### Positive
- Simplifies the application pipeline and configuration surface.
- Avoids per-instance limits and external cache dependencies.
- Edge providers can add WAF/DDoS protections alongside rate limits.

### Negative
- Requires proxy configuration for production environments.
- Rate limit headers/429 behavior is determined by the edge, not the app.

### Mitigation
- Provide deployment templates for nginx and AWS ALB rate limiting (tracked in issue #243).
