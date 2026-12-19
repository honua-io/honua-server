// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Xml.Linq;
using System.Xml;
using Honua.Infrastructure.Helpers;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Identity.Saml;

public sealed class SamlValidationResult
{
    private SamlValidationResult(bool succeeded, string? failureReason, SamlSubject? subject)
    {
        Succeeded = succeeded;
        FailureReason = failureReason;
        Subject = subject;
    }

    public bool Succeeded { get; }

    public string? FailureReason { get; }

    public SamlSubject? Subject { get; }

    // The request ID the response answers; null for an unsolicited (IdP-initiated) response.
    public string? InResponseTo { get; private init; }

    public static SamlValidationResult Success(SamlSubject subject, string? inResponseTo = null)
        => new(true, null, subject) { InResponseTo = string.IsNullOrEmpty(inResponseTo) ? null : inResponseTo };

    public static SamlValidationResult Failure(string reason) => new(false, reason, null);
}

public sealed class SamlSubject
{
    public required string NameId { get; init; }

    public string? DisplayName { get; init; }

    public string? Email { get; init; }

    public IReadOnlyList<string> Roles { get; init; } = [];

    public DateTimeOffset? SessionNotOnOrAfter { get; init; }

    // The IdP's handle for this sign-in; a later logout request names it to end this session.
    public string? SessionIndex { get; init; }
}

// Unsigned assertions are rejected, and the signature is checked with primitives rather than the framework signed-XML types.
internal sealed class SamlAssertionValidator(
    IOptions<SamlAuthenticationOptions> options,
    SamlAssertionReplayCache? replayCache = null)
{
    private const string DsigNs = "http://www.w3.org/2000/09/xmldsig#";
    private const string SamlAssertionNs = "urn:oasis:names:tc:SAML:2.0:assertion";
    private const string SamlProtocolNs = "urn:oasis:names:tc:SAML:2.0:protocol";
    private const string BearerConfirmationMethod = "urn:oasis:names:tc:SAML:2.0:cm:bearer";

    private readonly SamlAuthenticationOptions _options = options.Value;
    private readonly SamlAssertionReplayCache _replay = replayCache
        ?? new SamlAssertionReplayCache(new Honua.Infrastructure.Security.InMemoryTokenReplayStore());

    public SamlValidationResult Validate(string responseXml, Func<string?, string?>? verifyCorrelation = null)
    {
        if (string.IsNullOrWhiteSpace(responseXml))
        {
            return SamlValidationResult.Failure("Empty SAML response.");
        }

        if (string.IsNullOrWhiteSpace(_options.EntityId)
            || string.IsNullOrWhiteSpace(_options.IdpEntityId)
            || string.IsNullOrWhiteSpace(_options.AssertionConsumerServiceUrl))
        {
            return SamlValidationResult.Failure("SAML service provider is not fully configured.");
        }

        if (string.IsNullOrWhiteSpace(_options.IdpSigningCertificate))
        {
            return SamlValidationResult.Failure("No IdP signing certificate configured.");
        }

        XDocument document;
        try
        {
            document = SecureXmlDocumentParser.Parse(responseXml, LoadOptions.None);
        }
        catch (XmlException)
        {
            return SamlValidationResult.Failure("Malformed SAML XML.");
        }

        var root = document.Root;
        if (root is null || root.Name.LocalName != "Response")
        {
            return SamlValidationResult.Failure("SAML Response is required.");
        }

        var destination = root.Attribute("Destination")?.Value?.Trim();
        if (!string.Equals(destination, _options.AssertionConsumerServiceUrl, StringComparison.Ordinal))
        {
            return SamlValidationResult.Failure("SAML Response Destination does not match the assertion consumer service.");
        }

        var responseId = root.Attribute("ID")?.Value?.Trim();
        if (string.IsNullOrEmpty(responseId))
        {
            return SamlValidationResult.Failure("SAML Response has no ID attribute.");
        }

        var responseInResponseTo = root.Attribute("InResponseTo")?.Value?.Trim();

        // Status must be Success (when a protocol Response envelope is present).
        var statusCode = root
            .Element(XName.Get("Status", SamlProtocolNs))?
            .Element(XName.Get("StatusCode", SamlProtocolNs))?
            .Attribute("Value")?.Value;
        if (statusCode is not null && !statusCode.EndsWith(":status:Success", StringComparison.Ordinal))
        {
            return SamlValidationResult.Failure("SAML Response status is not Success.");
        }

        var assertion = root.Name.LocalName == "Assertion"
            ? root
            : root.Element(XName.Get("Assertion", SamlAssertionNs));
        if (assertion is null)
        {
            return SamlValidationResult.Failure("No SAML Assertion element present.");
        }

        // ---- Signature: presence + cryptographic verification (forged/unsigned => reject).
        X509Certificate2 certificate;
        try
        {
            certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(_options.IdpSigningCertificate!.Trim()));
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return SamlValidationResult.Failure("IdP signing certificate is not valid base64 DER.");
        }

        using (certificate)
        {
            var signatureResult = SamlSignatureVerifier.Verify(assertion, certificate);
            if (!signatureResult.Verified)
            {
                return SamlValidationResult.Failure(signatureResult.Reason ?? "SAML signature verification failed.");
            }
        }

        var assertionId = assertion.Attribute("ID")?.Value?.Trim();
        if (string.IsNullOrEmpty(assertionId))
        {
            return SamlValidationResult.Failure("SAML assertion has no ID attribute.");
        }

        // ---- Issuer.
        var issuer = assertion.Element(XName.Get("Issuer", SamlAssertionNs))?.Value?.Trim();
        if (!string.Equals(issuer, _options.IdpEntityId, StringComparison.Ordinal))
        {
            return SamlValidationResult.Failure("SAML assertion issuer does not match the configured IdP.");
        }

        var now = DateTimeOffset.UtcNow;
        var skew = TimeSpan.FromSeconds(Math.Max(0, _options.AllowedClockSkewSeconds));

        // ---- Conditions: NotBefore / NotOnOrAfter + AudienceRestriction are required.
        var conditions = assertion.Element(XName.Get("Conditions", SamlAssertionNs));
        if (conditions is null)
        {
            return SamlValidationResult.Failure("SAML assertion has no Conditions.");
        }

        if (TryParseInstant(conditions.Attribute("NotBefore")?.Value, out var notBefore) &&
            now + skew < notBefore)
        {
            return SamlValidationResult.Failure("SAML assertion is not yet valid (NotBefore).");
        }

        if (!TryParseInstant(conditions.Attribute("NotOnOrAfter")?.Value, out var notOnOrAfter))
        {
            return SamlValidationResult.Failure("SAML assertion Conditions have no NotOnOrAfter.");
        }

        if (now - skew >= notOnOrAfter)
        {
            return SamlValidationResult.Failure("SAML assertion has expired (NotOnOrAfter).");
        }

        var audienceRestrictions = conditions.Elements(XName.Get("AudienceRestriction", SamlAssertionNs)).ToArray();
        if (audienceRestrictions.Length == 0 ||
            audienceRestrictions.Any(restriction => !restriction.Elements(XName.Get("Audience", SamlAssertionNs))
                .Any(audience => string.Equals(audience.Value.Trim(), _options.EntityId, StringComparison.Ordinal))))
        {
            return SamlValidationResult.Failure("SAML assertion audience does not match this SP.");
        }

        // ---- Subject.
        if (assertion.Element(XName.Get("Subject", SamlAssertionNs)) is not { } subjectElement)
        {
            return SamlValidationResult.Failure("SAML assertion has no Subject NameID.");
        }

        var nameId = subjectElement.Element(XName.Get("NameID", SamlAssertionNs))?.Value?.Trim();
        // The subjectElement is null check is redundant in practice (a null subjectElement
        // always yields a null/empty nameId above too) but makes subjectElement's non-null
        // state after this guard provable to the compiler, avoiding a redundant `?.` below.
        if (string.IsNullOrEmpty(nameId))
        {
            return SamlValidationResult.Failure("SAML assertion has no Subject NameID.");
        }

        // ---- SubjectConfirmation Method + Recipient, InResponseTo, and NotOnOrAfter.
        var confirmation = subjectElement
            .Elements(XName.Get("SubjectConfirmation", SamlAssertionNs))
            .FirstOrDefault(element => string.Equals(
                element.Attribute("Method")?.Value?.Trim(),
                BearerConfirmationMethod,
                StringComparison.Ordinal));
        if (confirmation is null)
        {
            return SamlValidationResult.Failure("SAML SubjectConfirmation Method must be bearer.");
        }

        var confirmationData = confirmation.Element(XName.Get("SubjectConfirmationData", SamlAssertionNs));
        if (confirmationData is null)
        {
            return SamlValidationResult.Failure("SAML assertion has no SubjectConfirmationData.");
        }

        var recipient = confirmationData.Attribute("Recipient")?.Value?.Trim();
        if (!string.Equals(recipient, _options.AssertionConsumerServiceUrl, StringComparison.Ordinal))
        {
            return SamlValidationResult.Failure("SAML SubjectConfirmation Recipient does not match the assertion consumer service.");
        }

        var confirmationInResponseTo = confirmationData.Attribute("InResponseTo")?.Value?.Trim();
        if (!string.IsNullOrEmpty(responseInResponseTo) || !string.IsNullOrEmpty(confirmationInResponseTo))
        {
            if (!string.Equals(responseInResponseTo, confirmationInResponseTo, StringComparison.Ordinal))
            {
                return SamlValidationResult.Failure("SAML InResponseTo does not match the subject confirmation.");
            }
        }

        if (!TryParseInstant(confirmationData.Attribute("NotOnOrAfter")?.Value, out var subjectExpiry))
        {
            return SamlValidationResult.Failure("SAML subject confirmation has no NotOnOrAfter.");
        }

        if (now - skew >= subjectExpiry)
        {
            return SamlValidationResult.Failure("SAML subject confirmation has expired.");
        }

        // Check request correlation before recording replay IDs so an uncorrelated submission
        // cannot burn a legitimate assertion ID.
        if (verifyCorrelation?.Invoke(string.IsNullOrEmpty(responseInResponseTo) ? null : responseInResponseTo) is { } correlationRejection)
        {
            return SamlValidationResult.Failure(correlationRejection);
        }

        var rememberUntil = (notOnOrAfter > subjectExpiry ? notOnOrAfter : subjectExpiry) + skew;
        if (!_replay.TryRemember(assertionId, rememberUntil) || !_replay.TryRememberResponse(responseId, rememberUntil))
        {
            return SamlValidationResult.Failure("SAML assertion replay was detected.");
        }

        // ---- Attributes -> roles / email / display name.
        var attributes = ReadAttributes(assertion);
        var roles = attributes.TryGetValue(_options.RoleAttribute, out var roleValues)
            ? roleValues.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : [];
        if (roles.Count == 0 && !string.IsNullOrWhiteSpace(_options.DefaultRole))
        {
            roles = [_options.DefaultRole!.Trim()];
        }

        var email = attributes.TryGetValue(_options.EmailAttribute, out var emailValues)
            ? emailValues.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim()
            : null;
        var displayName = attributes.TryGetValue(_options.DisplayNameAttribute, out var nameValues)
            ? nameValues.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim()
            : null;

        DateTimeOffset? sessionExpiry = null;
        var authnStatement = assertion.Element(XName.Get("AuthnStatement", SamlAssertionNs));
        if (authnStatement is not null &&
            TryParseInstant(authnStatement.Attribute("SessionNotOnOrAfter")?.Value, out var parsedSession))
        {
            sessionExpiry = parsedSession;
        }

        return SamlValidationResult.Success(new SamlSubject
        {
            NameId = nameId,
            Email = email,
            DisplayName = displayName,
            Roles = roles,
            SessionNotOnOrAfter = sessionExpiry,
            SessionIndex = NullIfBlank(authnStatement?.Attribute("SessionIndex")?.Value),
        }, responseInResponseTo);
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static Dictionary<string, List<string>> ReadAttributes(XElement assertion)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var statement in assertion.Elements(XName.Get("AttributeStatement", SamlAssertionNs)))
        {
            foreach (var attribute in statement.Elements(XName.Get("Attribute", SamlAssertionNs)))
            {
                var name = attribute.Attribute("Name")?.Value;
                var friendlyName = attribute.Attribute("FriendlyName")?.Value;
                var values = attribute
                    .Elements(XName.Get("AttributeValue", SamlAssertionNs))
                    .Select(v => v.Value)
                    .ToList();

                AddAttribute(result, name, values);
                AddAttribute(result, friendlyName, values);
            }
        }

        return result;
    }

    private static void AddAttribute(Dictionary<string, List<string>> result, string? key, List<string> values)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        if (!result.TryGetValue(key, out var existing))
        {
            existing = [];
            result[key] = existing;
        }

        existing.AddRange(values);
    }

    private static bool TryParseInstant(string? value, out DateTimeOffset instant)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            DateTimeOffset.TryParse(
                value,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out instant))
        {
            return true;
        }

        instant = default;
        return false;
    }
}
