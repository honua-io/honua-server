// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using System.Xml;
using Honua.Core.Exceptions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Identity.Saml;

internal static partial class SamlEndpoints
{
    internal sealed class SamlEndpointsLog;

    // The endpoints are anonymous at the framework because the assertion is the credential, and they enforce the enabled guard themselves.
    public static void MapSamlEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var group = endpoints.MapGroup("/saml")
            .WithTags("Identity", "SAML")
            .WithMetadata(TenantIndependentControlPlaneMetadata.Instance)
            .AllowAnonymous()
            // SAML SP authentication is an Enterprise entitlement (FeatureCatalog
            // .SamlAuthenticationKey; ADR-0024 Identity Governance tier). Gated at the group
            // so /metadata is covered too — an unlicensed deployment must not advertise an
            // SSO surface it cannot serve.
            .AddEndpointFilter((invocationContext, next) =>
            {
                var gate = LicenseGate.RequireEntitlement(
                    invocationContext.HttpContext,
                    FeatureCatalog.SamlAuthenticationKey,
                    "SAML 2.0 authentication");

                return gate is null
                    ? next(invocationContext)
                    : ValueTask.FromResult<object?>(gate);
            });

        group.MapGet("/metadata", HandleMetadata).WithDisplayName("SAML SP Metadata");
        group.MapGet("/login", HandleLogin).WithDisplayName("SAML SP-Initiated Sign-In");
        group.MapPost("/acs", HandleAssertionConsumerService).WithMetadata(new BrowserCsrfProtocolBindingMetadata()).WithDisplayName("SAML Assertion Consumer Service");
        group.MapPost("/slo", HandleSingleLogout).WithMetadata(new BrowserCsrfProtocolBindingMetadata()).WithDisplayName("SAML Single Logout Service");
    }

    private static IResult HandleMetadata(
        HttpContext context,
        [FromServices] IOptions<SamlAuthenticationOptions> options)
    {
        var opts = options.Value;
        if (!opts.Enabled || string.IsNullOrWhiteSpace(opts.EntityId) || string.IsNullOrWhiteSpace(opts.AssertionConsumerServiceUrl))
        {
            return Results.Problem(
                title: "SAML not configured",
                detail: "The SAML SP bridge is not enabled or is missing EntityId/ACS configuration.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var metadata = BuildSpMetadata(opts);
        return Results.Content(metadata, "application/samlmetadata+xml", Encoding.UTF8);
    }

    private static async Task<IResult> HandleAssertionConsumerService(
        HttpContext context,
        [FromServices] IOptions<SamlAuthenticationOptions> options,
        [FromServices] SamlAssertionValidator validator,
        [FromServices] AdminAuthSessionStore sessionStore,
        [FromServices] ILogger<SamlEndpointsLog> logger)
    {
        var opts = options.Value;
        SamlRequestCorrelation.Clear(context);
        if (!opts.Enabled)
        {
            return Results.Problem(
                title: "SAML not enabled",
                detail: "The SAML SP bridge is not enabled.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        // codeql[cs/user-controlled-bypass]: HasFormContentType only gates whether the request
        // body is parsed as a form at all; it does not gate authentication. The session-creation
        // call below (CreateAuthenticatedSessionAsync) is reached only after the SAML assertion
        // passes SamlAssertionValidator.Validate (signature, issuer, audience, and
        // NotBefore/NotOnOrAfter checks) — a server-side cryptographic decision an attacker
        // cannot influence via this header.
        if (!context.Request.HasFormContentType)
        {
            return BadRequest(context, "Expected an HTTP-POST SAML response form.");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        var encodedResponse = form["SAMLResponse"].ToString();
        if (string.IsNullOrWhiteSpace(encodedResponse))
        {
            return BadRequest(context, "Missing SAMLResponse.");
        }

        string responseXml;
        try
        {
            responseXml = Encoding.UTF8.GetString(Convert.FromBase64String(encodedResponse));
        }
        catch (FormatException)
        {
            return BadRequest(context, "SAMLResponse is not valid base64.");
        }

        var correlation = context.RequestServices.GetRequiredService<SamlRequestCorrelation>();
        var result = validator.Validate(responseXml, inResponseTo => correlation.Verify(context, inResponseTo));
        if (!result.Succeeded || result.Subject is null)
        {
            var rejection = result.FailureReason ?? "The SAML assertion could not be validated.";
            // Forged, unsigned, expired, uncorrelated, or otherwise invalid responses land here.
            SamlLog.AssertionRejected(logger, rejection);
            return Results.Problem(
                title: "SAML assertion rejected",
                detail: rejection,
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var subject = result.Subject!;

        // Project the validated SAML subject into the same claim shape OIDC sessions use so the
        // AdminAuthSession handler and downstream RBAC treat both identically. The issuer comes from
        // configuration, never from the assertion.
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, subject.NameId),
            new("iss", opts.SessionIssuer),
            new(ClaimTypes.Name, string.IsNullOrWhiteSpace(subject.DisplayName) ? subject.NameId : subject.DisplayName!),
        };

        if (!string.IsNullOrWhiteSpace(subject.Email))
        {
            claims.Add(new Claim(ClaimTypes.Email, subject.Email!));
        }

        foreach (var role in subject.Roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        // The projector stamps the auth_type itself so an assertion attribute cannot choose
        // it; "saml" keeps this session distinguishable from an OIDC one.
        if (!AdminAuthClaimsProjector.TryProjectValidatedClaims(claims, out var sessionClaims, "saml"))
        {
            return Results.Problem(
                title: "SAML assertion rejected",
                detail: "The SAML assertion produced no usable claims.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var now = DateTimeOffset.UtcNow;
        var lifetime = TimeSpan.FromSeconds(Math.Max(60, opts.SessionLifetimeSeconds));
        var expiresAt = now + lifetime;
        if (subject.SessionNotOnOrAfter is { } sessionExpiry && sessionExpiry < expiresAt)
        {
            expiresAt = sessionExpiry;
        }

        if (expiresAt <= now)
        {
            return Results.Problem(
                title: "SAML assertion rejected",
                detail: "The SAML assertion session window has already elapsed.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        // SAML has no OAuth access token; store an opaque marker so the session record is valid.
        var opaqueToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

        var sessionId = await sessionStore.CreateAuthenticatedSessionAsync(
            providerKey: "saml",
            accessToken: opaqueToken,
            idToken: null,
            claims: sessionClaims,
            expiresAt: expiresAt,
            cancellationToken: context.RequestAborted).ConfigureAwait(false);

        if (subject.SessionIndex is { } sessionIndex
            && await IndexSessionAsync(
                context, new SamlIndexedSession(new SamlSessionReference(subject.NameId, sessionIndex), sessionId, expiresAt))
                .ConfigureAwait(false) is { } notIndexed)
        {
            return notIndexed;
        }

        SetSessionCookie(context, sessionId, expiresAt - now);

        SamlLog.SessionEstablished(logger, subject.NameId, subject.Roles.Count);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> HandleSingleLogout(
        HttpContext context,
        [FromServices] IOptions<SamlAuthenticationOptions> options,
        [FromServices] AdminAuthSessionStore sessionStore,
        [FromServices] ILogger<SamlEndpointsLog> logger)
    {
        var opts = options.Value;
        if (!opts.Enabled)
        {
            return Results.Problem(
                title: "SAML not enabled",
                detail: "The SAML SP bridge is not enabled.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (!context.Request.HasFormContentType)
        {
            return BadRequest(context, "Expected an HTTP-POST SAML logout form.");
        }

        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        var relayState = form["RelayState"].ToString();

        // Unsigned SAMLResponse logout acknowledgements are rejected because this SP has no
        // SP-initiated logout flow or LogoutResponse correlation/signature verification.
        if (string.IsNullOrWhiteSpace(form["SAMLRequest"]) && !string.IsNullOrWhiteSpace(form["SAMLResponse"]))
        {
            SamlLog.SingleLogoutRejected(logger, "unsigned SAMLResponse");
            return LogoutRejected(context, "Unsigned SAML logout responses are not accepted.");
        }

        var encodedRequest = form["SAMLRequest"].ToString();
        if (string.IsNullOrWhiteSpace(encodedRequest))
        {
            return BadRequest(context, "Missing SAMLRequest.");
        }

        string requestXml;
        try
        {
            requestXml = Encoding.UTF8.GetString(Convert.FromBase64String(encodedRequest));
        }
        catch (FormatException)
        {
            return BadRequest(context, "SAMLRequest is not valid base64.");
        }

        XDocument document;
        try
        {
            document = SecureXmlDocumentParser.Parse(requestXml, LoadOptions.None);
        }
        catch (XmlException)
        {
            return BadRequest(context, "Malformed SAML logout request XML.");
        }

        var logoutRequest = document.Root;
        if (logoutRequest is null || logoutRequest.Name.LocalName != "LogoutRequest")
        {
            return BadRequest(context, "Expected a samlp:LogoutRequest.");
        }

        if ((RejectUnverifiedLogoutSignature(context, logoutRequest, logger)
             ?? RejectLogoutRequestPolicy(context, logoutRequest, logger)) is { } rejected)
        {
            return rejected;
        }

        var attempt = await EndSessionOnceAsync(context, logoutRequest, logger).ConfigureAwait(false);
        if (attempt.Rejection is { } notEnded)
        {
            return notEnded;
        }

        var nameId = logoutRequest.Element(XName.Get("NameID", SamlAssertionNs))?.Value?.Trim();
        SamlLog.SingleLogoutProcessed(logger, string.IsNullOrEmpty(nameId) ? "(unknown)" : nameId);

        var requestId = logoutRequest.Attribute("ID")?.Value;
        var logoutResponse = BuildLogoutResponse(opts, requestId, attempt.Status);
        var encodedResponse = Convert.ToBase64String(Encoding.UTF8.GetBytes(logoutResponse));

        // Relay the LogoutResponse back to the IdP via an auto-submitting HTML form (HTTP-POST
        // binding). With no IdP SLO endpoint configured, return the response payload directly.
        if (string.IsNullOrWhiteSpace(opts.IdpSingleLogoutServiceUrl))
        {
            return Results.Content(logoutResponse, "application/samlp+xml", Encoding.UTF8);
        }

        return LogoutRelayPage(context, new LogoutRelay(opts.IdpSingleLogoutServiceUrl!, encodedResponse, relayState));
    }

    // Unsigned or forged logout requests are refused before anything else is read from them.
    private static IResult? RejectUnverifiedLogoutSignature(HttpContext context, XElement logoutRequest, ILogger logger)
    {
        var opts = context.RequestServices.GetRequiredService<IOptions<SamlAuthenticationOptions>>().Value;
        if (string.IsNullOrWhiteSpace(opts.IdpSigningCertificate))
        {
            SamlLog.SingleLogoutRejected(logger, "no signing certificate configured");
            return LogoutRejected(context, "No IdP signing certificate configured.");
        }

        X509Certificate2 certificate;
        try
        {
            certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(opts.IdpSigningCertificate!.Trim()));
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            SamlLog.SingleLogoutRejected(logger, "invalid signing certificate");
            return LogoutRejected(context, "IdP signing certificate is not valid base64 DER.");
        }

        using (certificate)
        {
            var signatureResult = SamlSignatureVerifier.Verify(logoutRequest, certificate);
            if (!signatureResult.Verified)
            {
                // Unsigned or forged LogoutRequests must not be able to terminate sessions.
                SamlLog.SingleLogoutRejected(logger, signatureResult.Reason ?? "signature verification failed");
                return LogoutRejected(context, signatureResult.Reason ?? "The SAML logout request could not be validated.");
            }
        }

        return null;
    }

    // Issuer, freshness and destination checks for a verified logout request.
    private static IResult? RejectLogoutRequestPolicy(HttpContext context, XElement logoutRequest, ILogger logger)
    {
        var opts = context.RequestServices.GetRequiredService<IOptions<SamlAuthenticationOptions>>().Value;
        var issuer = logoutRequest.Element(XName.Get("Issuer", SamlAssertionNs))?.Value?.Trim();
        if (!string.IsNullOrEmpty(opts.IdpEntityId) &&
            !string.Equals(issuer, opts.IdpEntityId, StringComparison.Ordinal))
        {
            SamlLog.SingleLogoutRejected(logger, "issuer mismatch");
            return LogoutRejected(context, "SAML logout request issuer does not match the configured IdP.");
        }

        var logoutValidator = context.RequestServices.GetRequiredService<SamlLogoutRequestValidator>();
        if (logoutValidator.Validate(logoutRequest) is { } logoutFailure)
        {
            SamlLog.SingleLogoutRejected(logger, logoutFailure);
            return LogoutRejected(context, logoutFailure);
        }

        return null;
    }

    private const string SamlAssertionNs = "urn:oasis:names:tc:SAML:2.0:assertion";
    private const string SamlProtocolNs = "urn:oasis:names:tc:SAML:2.0:protocol";

    // A session that an IdP logout request could not find is not issued.
    private static async Task<IResult?> IndexSessionAsync(HttpContext context, SamlIndexedSession session)
    {
        try
        {
            await context.RequestServices.GetRequiredService<SamlSessionIndex>()
                .RecordAsync(session, context.RequestAborted).ConfigureAwait(false);
            return null;
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException and not OperationCanceledException)
        {
            await context.RequestServices.GetRequiredService<AdminAuthSessionStore>()
                .RemoveAuthenticatedSessionAsync(session.SessionId, context.RequestAborted).ConfigureAwait(false);
            return StandardErrorHelpers.CreateRetryableUnavailable(
                context, storeFailure, "Sign-in could not be completed. Retry when the session store is available.");
        }
    }

    // The request is claimed for this caller before the session ends, so a replayed request is refused
    // without ending anyone's session; the same caller may retry after a failed termination.
    private static async Task<SamlLogoutAttempt> EndSessionOnceAsync(HttpContext context, XElement logoutRequest, ILogger logger)
    {
        var validator = context.RequestServices.GetRequiredService<SamlLogoutRequestValidator>();
        var sessionStore = context.RequestServices.GetRequiredService<AdminAuthSessionStore>();
        context.Request.Cookies.TryGetValue(AdminAuthSessionStore.AuthSessionCookieName, out var callerSessionId);
        if (!await validator.TryClaimAsync(logoutRequest, callerSessionId, context.RequestAborted).ConfigureAwait(false))
        {
            SamlLog.SingleLogoutRejected(logger, "replay detected or replay store unavailable");
            return SamlLogoutAttempt.Rejected(LogoutRejected(context, "SAML logout request replay was detected."));
        }

        // Indexed sessions end before the cookie is cleared, so a failed attempt leaves the cookie in
        // place and the same browser's retry still matches its claim.
        var indexed = await TerminateIndexedSessionsAsync(context, logoutRequest, sessionStore).ConfigureAwait(false);
        if ((indexed.Rejection ?? await TerminateLocalSessionAsync(context, sessionStore).ConfigureAwait(false))
            is { } terminationError)
        {
            return SamlLogoutAttempt.Rejected(terminationError);
        }

        if (!await validator.TryCompleteAsync(logoutRequest, callerSessionId, context.RequestAborted).ConfigureAwait(false))
        {
            // The session has ended; the claim stays bound to this caller, so no other caller can reuse it.
            SamlLog.SingleLogoutNotMarkedUsed(logger);
        }

        // With neither the session cookie nor an indexed session found, this SP could not identify the
        // session, so the IdP is told the logout is partial rather than that it succeeded.
        return new SamlLogoutAttempt(
            null, string.IsNullOrEmpty(callerSessionId) ? indexed.Status : SamlLogoutStatus.Success);
    }

    // The IdP's logout request arrives cross-site without the SameSite=Lax session cookie, so the
    // sessions it names by NameID and SessionIndex are found through the index and ended. When
    // SessionIndex is omitted for a named subject, SAML 2.0 Core section 3.7.1 requires ending all
    // sessions for that principal via a revocation marker checked on every authenticated request.
    private static async Task<SamlLogoutAttempt> TerminateIndexedSessionsAsync(
        HttpContext context, XElement logoutRequest, AdminAuthSessionStore sessionStore)
    {
        try
        {
            var nameId = logoutRequest.Element(XName.Get("NameID", SamlAssertionNs))?.Value?.Trim();
            var references = ReadSessionReferences(logoutRequest, nameId).ToList();
            if (references.Count == 0)
            {
                if (string.IsNullOrEmpty(nameId))
                {
                    return new SamlLogoutAttempt(null, SamlLogoutStatus.PartialLogout);
                }

                var opts = context.RequestServices.GetRequiredService<IOptions<SamlAuthenticationOptions>>().Value;
                var oauthStore = context.RequestServices.GetRequiredService<PortalOAuthStore>();
                await oauthStore.RevokePrincipalAsync(
                    opts.SessionIssuer + "|" + nameId, context.RequestAborted).ConfigureAwait(false);
                return new SamlLogoutAttempt(null, SamlLogoutStatus.Success);
            }

            var ended = 0;
            foreach (var reference in references)
            {
                ended += await EndIndexedSessionsAsync(context, reference, sessionStore).ConfigureAwait(false);
            }

            return new SamlLogoutAttempt(null, ended > 0 ? SamlLogoutStatus.Success : SamlLogoutStatus.PartialLogout);
        }
        catch (Exception storeFailure) when (storeFailure is not OutOfMemoryException and not OperationCanceledException)
        {
            return SamlLogoutAttempt.Rejected(StandardErrorHelpers.CreateServiceUnavailable(
                context,
                "Session could not be terminated. Retry logout when the session store is available.",
                retryable: true));
        }
    }

    // Returns how many live sessions the index named for this reference and this request ended.
    private static async Task<int> EndIndexedSessionsAsync(
        HttpContext context, SamlSessionReference reference, AdminAuthSessionStore sessionStore)
    {
        var index = context.RequestServices.GetRequiredService<SamlSessionIndex>();
        var ended = 0;
        foreach (var sessionId in await index.FindAsync(reference, context.RequestAborted).ConfigureAwait(false))
        {
            ended += await EndSessionIfLiveAsync(sessionStore, sessionId, context.RequestAborted).ConfigureAwait(false);
        }

        await index.ForgetAsync(reference, context.RequestAborted).ConfigureAwait(false);
        return ended;
    }

    // Every named session is revoked, unreadable ones included; only live ones count as found.
    private static async Task<int> EndSessionIfLiveAsync(
        AdminAuthSessionStore sessionStore, string sessionId, CancellationToken cancellationToken)
    {
        var live = await sessionStore.GetAuthenticatedSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is not null;
        await sessionStore.RemoveAuthenticatedSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return live ? 1 : 0;
    }

    private static IEnumerable<SamlSessionReference> ReadSessionReferences(XElement logoutRequest, string? nameId)
        => string.IsNullOrEmpty(nameId)
            ? []
            : logoutRequest.Elements(XName.Get("SessionIndex", SamlProtocolNs))
                .Select(element => element.Value.Trim())
                .Where(sessionIndex => sessionIndex.Length > 0)
                .Select(sessionIndex => new SamlSessionReference(nameId, sessionIndex));

    private static async Task<IResult?> TerminateLocalSessionAsync(HttpContext context, AdminAuthSessionStore sessionStore)
    {
        if (context.Request.Cookies.TryGetValue(AdminAuthSessionStore.AuthSessionCookieName, out var sessionId) &&
            !string.IsNullOrWhiteSpace(sessionId))
        {
            try
            {
                await sessionStore.RemoveAuthenticatedSessionAsync(sessionId, context.RequestAborted).ConfigureAwait(false);
            }
            catch (ServiceUnavailableException)
            {
                return StandardErrorHelpers.CreateServiceUnavailable(
                    context,
                    "Session could not be terminated. Retry logout when the session store is available.",
                    retryable: true);
            }
        }

        context.Response.Cookies.Delete(
            AdminAuthSessionStore.AuthSessionCookieName,
            new CookieOptions
            {
                HttpOnly = true,
                IsEssential = true,
                SameSite = SameSiteMode.Lax,
                Secure = AdminAuthEndpoints.UseSecureSessionCookie(context),
                Path = "/",
            });
        return null;
    }

    private static string BuildLogoutResponse(SamlAuthenticationOptions opts, string? inResponseTo, SamlLogoutStatus status)
    {
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = false,
            OmitXmlDeclaration = false,
        };

        var output = new StringWriterUtf8();
        using (var writer = XmlWriter.Create(output, settings))
        {
            writer.WriteStartElement("samlp", "LogoutResponse", SamlProtocolNs);
            writer.WriteAttributeString("ID", "_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant());
            writer.WriteAttributeString("Version", "2.0");
            writer.WriteAttributeString("IssueInstant", DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(inResponseTo))
            {
                writer.WriteAttributeString("InResponseTo", inResponseTo);
            }

            if (!string.IsNullOrWhiteSpace(opts.EntityId))
            {
                writer.WriteStartElement("Issuer", SamlAssertionNs);
                writer.WriteString(opts.EntityId);
                writer.WriteEndElement();
            }

            writer.WriteStartElement("Status", SamlProtocolNs);
            WriteLogoutStatus(writer, status);
            writer.WriteEndElement(); // Status

            writer.WriteEndElement(); // LogoutResponse
        }

        return output.ToString();
    }

    private static void WriteLogoutStatus(XmlWriter writer, SamlLogoutStatus status)
    {
        writer.WriteStartElement("StatusCode", SamlProtocolNs);
        if (status == SamlLogoutStatus.Success)
        {
            writer.WriteAttributeString("Value", "urn:oasis:names:tc:SAML:2.0:status:Success");
            writer.WriteEndElement();
            return;
        }

        writer.WriteAttributeString("Value", "urn:oasis:names:tc:SAML:2.0:status:Responder");
        writer.WriteStartElement("StatusCode", SamlProtocolNs);
        writer.WriteAttributeString("Value", "urn:oasis:names:tc:SAML:2.0:status:PartialLogout");
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static IResult LogoutRejected(HttpContext context, string detail)
        => Results.Problem(title: "SAML logout request rejected", detail: detail, statusCode: StatusCodes.Status401Unauthorized);

    private static string BuildSpMetadata(SamlAuthenticationOptions opts)
    {
        // Emit minimal, valid SP metadata describing the ACS endpoint and supported NameID
        // format. Written with XmlWriter so the output is well-formed and encoding-safe.
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = false,
            OmitXmlDeclaration = false,
        };

        var output = new StringWriterUtf8();
        using (var writer = XmlWriter.Create(output, settings))
        {
            const string md = "urn:oasis:names:tc:SAML:2.0:metadata";
            writer.WriteStartElement("EntityDescriptor", md);
            writer.WriteAttributeString("entityID", opts.EntityId);

            writer.WriteStartElement("SPSSODescriptor", md);
            writer.WriteAttributeString("AuthnRequestsSigned", "false");
            writer.WriteAttributeString("WantAssertionsSigned", "true");
            writer.WriteAttributeString("protocolSupportEnumeration", "urn:oasis:names:tc:SAML:2.0:protocol");

            // SingleLogoutService advertises SP-side support for SAML 2.0 Single Logout (SLO).
            // Schema order places it before NameIDFormat within an SSODescriptor.
            if (!string.IsNullOrWhiteSpace(opts.SingleLogoutServiceUrl))
            {
                writer.WriteStartElement("SingleLogoutService", md);
                writer.WriteAttributeString("Binding", "urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST");
                writer.WriteAttributeString("Location", opts.SingleLogoutServiceUrl);
                writer.WriteEndElement(); // SingleLogoutService
            }

            writer.WriteStartElement("NameIDFormat", md);
            writer.WriteString("urn:oasis:names:tc:SAML:2.0:nameid-format:persistent");
            writer.WriteEndElement();

            writer.WriteStartElement("AssertionConsumerService", md);
            writer.WriteAttributeString("Binding", "urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST");
            writer.WriteAttributeString("Location", opts.AssertionConsumerServiceUrl);
            writer.WriteAttributeString("index", "0");
            writer.WriteAttributeString("isDefault", "true");
            writer.WriteEndElement(); // AssertionConsumerService

            writer.WriteEndElement(); // SPSSODescriptor
            writer.WriteEndElement(); // EntityDescriptor
        }

        return output.ToString();
    }

    private static void SetSessionCookie(HttpContext context, string sessionId, TimeSpan lifetime)
    {
        context.Response.Cookies.Append(
            AdminAuthSessionStore.AuthSessionCookieName,
            sessionId,
            new CookieOptions
            {
                HttpOnly = true,
                IsEssential = true,
                SameSite = SameSiteMode.Lax, // Lax lets the IdP ACS POST set the cookie without sending it on cross-site requests; SLO revokes via SessionIndex or principal marker.
                Secure = AdminAuthEndpoints.UseSecureSessionCookie(context),
                MaxAge = lifetime,
                Path = "/",
            });
    }

    private static IResult BadRequest(HttpContext context, string detail)
        => Results.Problem(title: "Invalid SAML request", detail: detail, statusCode: StatusCodes.Status400BadRequest);

    private sealed class StringWriterUtf8 : StringWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
    }
}
