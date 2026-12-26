---
type: reference
title: "SCIM / SAML IdP Conformance Matrix"
description: "Which SAML 2.0 and SCIM 2.0 capabilities are supported, partial or unsupported against Okta, Entra ID, Auth0 and PingFederate, with the per-provider attribute settings and quirks."
resource: "honua://capability/identity.scim"
resources:
  - "honua://capability/identity.saml"
---
# SCIM / SAML IdP Conformance Matrix

This matrix records the supported / partial / unsupported status of Honua's identity surfaces against the four major identity
providers, plus the known per-provider quirks operators should account for.

Honua provisions and authenticates into a **single durable role store**: SCIM,
SAML, and OIDC all land in the same identity/role model rather than parallel stores. SCIM
provisioning follows RFC 7643 and RFC 7644 and is provider-agnostic; SAML attribute mapping is
the main per-provider variable and is exercised by the conformance matrix tests.

## SAML 2.0 SSO

| Capability | Okta | Entra ID | Auth0 | PingFederate |
|---|---|---|---|---|
| Signed assertion consumption (RSA/ECDSA, SHA-256/384/512, Exclusive C14N) | Supported | Supported | Supported | Supported |
| AudienceRestriction / Issuer / NotBefore-NotOnOrAfter enforcement | Supported | Supported | Supported | Supported |
| NameID → subject | Supported | Supported | Supported | Supported |
| Email / display-name attribute mapping | Supported | Supported | Supported | Supported |
| Role/group attribute mapping | Supported | Supported | Supported | Supported |
| Default-role fallback when no role claim is present | Supported | Supported | Supported | Supported |
| Single Logout (SLO) — IdP-initiated, HTTP-POST, signed `LogoutRequest` | Supported | Supported | Supported | Supported |
| Single Logout (SLO) — SP-initiated / HTTP-Redirect binding | Partial (deferred) | Partial (deferred) | Partial (deferred) | Partial (deferred) |

Each `AudienceRestriction` condition must include the configured SP entity ID among its
`Audience` values. Alternatives within a condition are allowed; every separate condition
must pass. Assertions are accepted only once, including concurrent submissions on the same
node. With a system database, replay claims are shared across replicas and fail closed when
the database is unavailable. Without one, replay protection applies to the current node only.

### Per-provider attribute configuration

Set `Saml:RoleAttribute`, `Saml:EmailAttribute`, and `Saml:DisplayNameAttribute` to match
the attribute `Name` your IdP emits:

| Provider | Role attribute | Email attribute | Display-name attribute |
|---|---|---|---|
| Okta | `groups` (or your group-claim name) | `email` | `displayName` |
| Entra ID | `http://schemas.microsoft.com/ws/2008/06/identity/claims/role` | `http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress` | `http://schemas.microsoft.com/identity/claims/displayname` |
| Auth0 | namespaced custom claim, e.g. `https://your-domain/saml/roles` | `http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress` | `http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name` |
| PingFederate | `memberOf` (directory attribute) | `mail` | `cn` |

The validator resolves an attribute by both its `Name` and `FriendlyName`, so either form
works when an IdP emits both.

### SP-initiated sign-in and unsolicited responses

Set `Saml:IdpSingleSignOnServiceUrl` to the IdP's single sign-on endpoint (an absolute
`https` URL) to enable `GET /saml/login`. It redirects the browser to the IdP with an
`AuthnRequest` (HTTP-Redirect binding) and sets a short-lived, single-use correlation cookie.
The assertion consumer service accepts a response that carries `InResponseTo` only when it
names the request issued to that browser, and only once. Start `/saml/login` on the same host
and path base as `Saml:AssertionConsumerServiceUrl`, because the correlation cookie is scoped
to that host's `/saml` routes; a newer sign-in in another tab replaces the earlier one.

A response without `InResponseTo` is IdP-initiated. `Saml:AllowUnsolicitedResponses` controls
whether those are accepted. When it is unset, they are accepted only while
`Saml:IdpSingleSignOnServiceUrl` is unset, so an IdP-initiated-only deployment keeps working
and a deployment that offers SP-initiated sign-in refuses them by default. Startup fails when
`Saml:AllowUnsolicitedResponses` is `false` and no sign-on URL is set, because no sign-in could
succeed.

### Single Logout (SLO) configuration

Set `Saml:SingleLogoutServiceUrl` to the SP's own `/saml/slo` endpoint to advertise a
`SingleLogoutService` (HTTP-POST binding) in SP metadata. When the IdP front-channels a signed
`LogoutRequest` there, Honua verifies the signature against `Saml:IdpSigningCertificate`,
terminates the local admin session (store record + cookie), and emits a `LogoutResponse`.
The IdP's request arrives cross-site, so the browser usually sends no session cookie with it.
Honua therefore records each sign-in's `SessionIndex` in the shared store and ends the
sessions that the request names by `NameID` and `SessionIndex`. If a request carries neither
a session cookie nor a `SessionIndex`, Honua cannot identify a session and answers with status
`Responder` / `PartialLogout` instead of `Success`. Each `LogoutRequest` is honoured once. A
repeat is refused before any session ends, and only the same browser may retry after a store
outage. Set
`Saml:IdpSingleLogoutServiceUrl` to relay that `LogoutResponse` back to the IdP via an
auto-submitting HTTP-POST form; leave it unset to return the `LogoutResponse` directly. Only
signed `LogoutRequest`s are honored — unsigned or forged logout requests are rejected so they
cannot terminate a session.

Admin OIDC logout and SAML SLO require successful removal of the shared session record.
If the configured session store is unavailable, they return a retryable HTTP `503`,
preserve the session cookie, and do not emit a successful logout response. The session
has not been revoked: retry logout after recovery. A successful retry deletes the
shared record before clearing the cookie, including for other replicas.

### Known quirks

- **Okta** — group membership is delivered as a multi-valued `groups` attribute; map it to
  `RoleAttribute`. Okta defaults the NameID to the user's email/login.
- **Entra ID** — emits long Microsoft/WS-\* claim-type URIs; the role claim only appears when
  app roles or group claims are explicitly configured on the enterprise application. Group
  claims may arrive as group **object IDs** rather than names unless the app is configured to
  emit display names.
- **Auth0** — custom claims must be **namespaced** (a non-namespaced custom claim is dropped
  by Auth0); configure a SAML mapping that emits roles under a namespaced attribute.
- **PingFederate** — typically maps straight from directory attributes; `memberOf` values are
  often full LDAP DNs, so RBAC role names should match the DN or be normalized by the
  operator's role-mapping configuration.

## SCIM 2.0 provisioning

`Scim:BearerToken` must contain at least 32 characters; use a randomly generated secret.
SCIM authentication shares the `Authentication:FailedAttempts` source limit. A blocked
source receives HTTP 429 with `Retry-After`, including on discovery endpoints.
Hosted IdPs provision from egress addresses shared by many tenants, so wrong tokens
sent from one tenant could block your provisioning. Add your IdP's published egress
ranges to `Authentication:FailedAttempts:ExemptNetworks`; the token check still applies.

`Scim:OidcIssuer` is required whenever `Scim:BearerToken` enables provisioning and must
match the exact OIDC `iss` value for the IdP connected to this SCIM endpoint. Honua
persists that trusted configuration with each SCIM `externalId`, forming an
issuer-plus-subject key, so identical `sub` values from different configured issuers
never share role membership. User creation therefore requires the IdP to send its OIDC
subject in the SCIM `externalId` field.

When the same IdP signs users in through SAML, set `Scim:OidcIssuer` to `saml:` followed by
the exact `Saml:IdpEntityId` value (for example `saml:https://idp.example.com/metadata`) and
send the user's SAML NameID as the SCIM `externalId`; use a persistent NameID. SAML sessions
carry that issuer, so roles follow the provisioned user and deactivating the user ends the
session. A NameID is never matched to a managed user by user name. With SAML as the only
sign-in method, the server does not start unless `Scim:OidcIssuer` names the SAML issuer.
With both OIDC and SAML enabled, SCIM provisions the one issuer named here; users of the
other sign-in method keep the roles their IdP asserts.

In this table, **Supported** means that an automated test sends the request as that provider publishes it.
**Standard** means that the endpoint follows RFC 7643 and RFC 7644 and is tested with standard requests, but not with
that provider's published request.

| Capability | Okta | Entra ID | Auth0 | PingFederate |
|---|---|---|---|---|
| User lookup before create (`filter=userName eq "..."`) | Supported | Supported | Standard | Standard |
| User create / replace (PUT) | Standard | Standard | Standard | Standard |
| User deactivate (PATCH `active`) | Supported | Supported | Standard | Standard |
| User delete | Standard | Standard | Standard | Standard |
| User PATCH of other attributes | Not supported | Not supported | Not supported | Not supported |
| Group create / replace (PUT) / delete | Standard | Standard | Standard | Standard |
| Group rename (PATCH `displayName`) | Not supported | Not supported | Not supported | Not supported |
| Group member add (PATCH `members`) | Standard | Supported | Standard | Standard |
| Group member remove (PATCH `members` with a list) | Standard | Supported | Standard | Standard |
| Group member remove (PATCH `members[value eq "..."]`) | Not supported | Not supported | Not supported | Not supported |
| Pagination (`startIndex`, `count`) | Standard | Standard | Standard | Standard |
| Bearer-token authentication | Standard | Standard | Standard | Standard |
| Discovery documents (`/ServiceProviderConfig`, `/ResourceTypes`, `/Schemas`) | Standard | Standard | Standard | Standard |

Attribute names in a SCIM request are read without regard to case, and so are the `op` values of a PATCH. A PATCH
`path` can also name the attribute with its schema URN. `active` can be a boolean or the text `true` or `false`.
Answers use the names of the standard, such as `Resources` in a list.

A user PATCH applies `active` only. A PATCH with no `path` that holds `active` and other attributes applies `active` and
ignores the others; any other PATCH that is not supported is answered with `400` and changes nothing. Use PUT to change
other attributes of a user or the name of a group. `excludedAttributes` is ignored: a group always lists its members.

### Known quirks

- **Okta** — provisions users, then assigns groups with a group membership PATCH. It deactivates a user with a PATCH
  that has no `path` and an object as `value`.
- **Entra ID** — looks a user up with `/scim/v2/Users?filter=userName eq "..."` before it creates the user. Its PATCH
  requests write `Add`, `Replace` and `Remove` with a capital letter, and can send `active` as text.
- **Auth0** — group-to-role mapping flows through the group display name (each SCIM group maps to a Honua role).

## Not yet supported

- SP-initiated SAML logout (Honua generating and signing its own `LogoutRequest`) and the
  HTTP-Redirect SLO binding (with its query-string signature scheme). IdP-initiated,
  HTTP-POST, signed Single Logout is supported today.
