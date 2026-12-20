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
        if (ValidateConfiguration(responseXml) is { } configFailure)
        {
            return configFailure;
        }

        var (envelope, envelopeFailure) = ParseResponseEnvelope(responseXml);
        if (envelopeFailure is not null)
        {
            return envelopeFailure;
        }

        return VerifyAssertionSignature(envelope.Assertion) is { } signatureFailure
            ? signatureFailure
            : ValidateAssertionAndReplay(envelope, verifyCorrelation);
    }

    private SamlValidationResult ValidateAssertionAndReplay(ResponseEnvelope envelope, Func<string?, string?>? verifyCorrelation)
    {
        var assertionId = envelope.Assertion.Attribute("ID")?.Value?.Trim();
        if (string.IsNullOrEmpty(assertionId))
        {
            return SamlValidationResult.Failure("SAML assertion has no ID attribute.");
        }

        var window = new InstantWindow(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(Math.Max(0, _options.AllowedClockSkewSeconds)));
        var (notOnOrAfter, conditionsFailure) = ValidateIssuerAndConditions(envelope.Assertion, window.Now, window.Skew);
        if (conditionsFailure is not null)
        {
            return conditionsFailure;
        }

        var (nameId, subjectExpiry, subjectFailure) = ValidateSubjectAndConfirmation(envelope.Assertion, envelope.InResponseTo, window);
        if (subjectFailure is not null)
        {
            return subjectFailure;
        }

        // Check request correlation before recording replay IDs so an uncorrelated submission
        // cannot burn a legitimate assertion ID.
        if (verifyCorrelation?.Invoke(string.IsNullOrEmpty(envelope.InResponseTo) ? null : envelope.InResponseTo) is { } correlationRejection)
        {
            return SamlValidationResult.Failure(correlationRejection);
        }

        var rememberUntil = (notOnOrAfter > subjectExpiry ? notOnOrAfter : subjectExpiry) + window.Skew;
        if (!_replay.TryRemember(assertionId, rememberUntil) || !_replay.TryRememberResponse(envelope.ResponseId, rememberUntil))
        {
            return SamlValidationResult.Failure("SAML assertion replay was detected.");
        }

        return SamlValidationResult.Success(BuildSubject(envelope.Assertion, nameId), envelope.InResponseTo);
    }

    private SamlValidationResult? ValidateConfiguration(string responseXml)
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

        return string.IsNullOrWhiteSpace(_options.IdpSigningCertificate)
            ? SamlValidationResult.Failure("No IdP signing certificate configured.")
            : null;
    }

    private (ResponseEnvelope Envelope, SamlValidationResult? Failure) ParseResponseEnvelope(string responseXml)
    {
        XDocument document;
        try
        {
            document = SecureXmlDocumentParser.Parse(responseXml, LoadOptions.None);
        }
        catch (XmlException)
        {
            return (default, SamlValidationResult.Failure("Malformed SAML XML."));
        }

        return ValidateResponseRoot(document.Root);
    }

    private (ResponseEnvelope Envelope, SamlValidationResult? Failure) ValidateResponseRoot(XElement? root)
    {
        if (root is null || root.Name.LocalName != "Response")
        {
            return (default, SamlValidationResult.Failure("SAML Response is required."));
        }

        if (!string.Equals(root.Attribute("Destination")?.Value?.Trim(), _options.AssertionConsumerServiceUrl, StringComparison.Ordinal))
        {
            return (default, SamlValidationResult.Failure("SAML Response Destination does not match the assertion consumer service."));
        }

        var responseId = root.Attribute("ID")?.Value?.Trim();
        if (string.IsNullOrEmpty(responseId))
        {
            return (default, SamlValidationResult.Failure("SAML Response has no ID attribute."));
        }

        var statusCode = root.Element(XName.Get("Status", SamlProtocolNs))?.Element(XName.Get("StatusCode", SamlProtocolNs))?.Attribute("Value")?.Value;
        if (statusCode is not null && !string.Equals(statusCode, "urn:oasis:names:tc:SAML:2.0:status:Success", StringComparison.Ordinal))
        {
            return (default, SamlValidationResult.Failure("SAML Response status is not Success."));
        }

        var assertions = root.Elements(XName.Get("Assertion", SamlAssertionNs)).Take(2).ToArray();
        if (assertions.Length == 0)
        {
            return (default, SamlValidationResult.Failure("No SAML Assertion element present."));
        }

        return assertions.Length > 1
            ? (default, SamlValidationResult.Failure("SAML Response must contain a single Assertion element."))
            : (new ResponseEnvelope(responseId, root.Attribute("InResponseTo")?.Value?.Trim(), assertions[0]), null);
    }

    private SamlValidationResult? VerifyAssertionSignature(XElement assertion)
    {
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
            return signatureResult.Verified
                ? null
                : SamlValidationResult.Failure(signatureResult.Reason ?? "SAML signature verification failed.");
        }
    }

    private (DateTimeOffset NotOnOrAfter, SamlValidationResult? Failure) ValidateIssuerAndConditions(
        XElement assertion, DateTimeOffset now, TimeSpan skew)
    {
        var issuer = assertion.Element(XName.Get("Issuer", SamlAssertionNs))?.Value?.Trim();
        if (!string.Equals(issuer, _options.IdpEntityId, StringComparison.Ordinal))
        {
            return (default, SamlValidationResult.Failure("SAML assertion issuer does not match the configured IdP."));
        }

        var conditions = assertion.Element(XName.Get("Conditions", SamlAssertionNs));
        if (conditions is null)
        {
            return (default, SamlValidationResult.Failure("SAML assertion has no Conditions."));
        }

        if (ValidateNotBefore(conditions, now, skew) is { } notBeforeFailure)
        {
            return (default, notBeforeFailure);
        }

        if (!TryParseInstant(conditions.Attribute("NotOnOrAfter")?.Value, out var notOnOrAfter))
        {
            return (default, SamlValidationResult.Failure("SAML assertion Conditions have no NotOnOrAfter."));
        }

        if (now - skew >= notOnOrAfter)
        {
            return (default, SamlValidationResult.Failure("SAML assertion has expired (NotOnOrAfter)."));
        }

        var audienceRestrictions = conditions.Elements(XName.Get("AudienceRestriction", SamlAssertionNs)).ToArray();
        if (audienceRestrictions.Length == 0 ||
            audienceRestrictions.Any(restriction => !restriction.Elements(XName.Get("Audience", SamlAssertionNs))
                .Any(audience => string.Equals(audience.Value.Trim(), _options.EntityId, StringComparison.Ordinal))))
        {
            return (default, SamlValidationResult.Failure("SAML assertion audience does not match this SP."));
        }

        return (notOnOrAfter, null);
    }

    private static SamlValidationResult? ValidateNotBefore(XElement conditions, DateTimeOffset now, TimeSpan skew)
    {
        if (conditions.Attribute("NotBefore") is not { } attribute)
        {
            return null;
        }

        if (!TryParseInstant(attribute.Value, out var notBefore))
        {
            return SamlValidationResult.Failure("SAML assertion NotBefore attribute is invalid.");
        }

        return now + skew < notBefore
            ? SamlValidationResult.Failure("SAML assertion is not yet valid (NotBefore).")
            : null;
    }

    private (string NameId, DateTimeOffset SubjectExpiry, SamlValidationResult? Failure) ValidateSubjectAndConfirmation(
        XElement assertion, string? responseInResponseTo, InstantWindow window)
    {
        var subjectElement = assertion.Element(XName.Get("Subject", SamlAssertionNs));
        var nameId = subjectElement?.Element(XName.Get("NameID", SamlAssertionNs))?.Value?.Trim();
        if (subjectElement is null || string.IsNullOrEmpty(nameId))
        {
            return (string.Empty, default, SamlValidationResult.Failure("SAML assertion has no Subject NameID."));
        }

        var confirmation = subjectElement.Elements(XName.Get("SubjectConfirmation", SamlAssertionNs))
            .FirstOrDefault(element => string.Equals(
                element.Attribute("Method")?.Value?.Trim(), BearerConfirmationMethod, StringComparison.Ordinal));
        if (confirmation is null)
        {
            return (string.Empty, default, SamlValidationResult.Failure("SAML SubjectConfirmation Method must be bearer."));
        }

        var (subjectExpiry, confirmationFailure) = ValidateConfirmationData(
            confirmation.Element(XName.Get("SubjectConfirmationData", SamlAssertionNs)), responseInResponseTo, window);
        return confirmationFailure is not null
            ? (string.Empty, default, confirmationFailure)
            : (nameId, subjectExpiry, null);
    }

    private (DateTimeOffset SubjectExpiry, SamlValidationResult? Failure) ValidateConfirmationData(
        XElement? confirmationData, string? responseInResponseTo, InstantWindow window)
    {
        if (confirmationData is null)
        {
            return (default, SamlValidationResult.Failure("SAML assertion has no SubjectConfirmationData."));
        }

        var recipient = confirmationData.Attribute("Recipient")?.Value?.Trim();
        if (!string.Equals(recipient, _options.AssertionConsumerServiceUrl, StringComparison.Ordinal))
        {
            return (default, SamlValidationResult.Failure("SAML SubjectConfirmation Recipient does not match the assertion consumer service."));
        }

        var confirmationInResponseTo = confirmationData.Attribute("InResponseTo")?.Value?.Trim();
        if ((!string.IsNullOrEmpty(responseInResponseTo) || !string.IsNullOrEmpty(confirmationInResponseTo)) &&
            !string.Equals(responseInResponseTo, confirmationInResponseTo, StringComparison.Ordinal))
        {
            return (default, SamlValidationResult.Failure("SAML InResponseTo does not match the subject confirmation."));
        }

        if (!TryParseInstant(confirmationData.Attribute("NotOnOrAfter")?.Value, out var subjectExpiry))
        {
            return (default, SamlValidationResult.Failure("SAML subject confirmation has no NotOnOrAfter."));
        }

        return window.Now - window.Skew >= subjectExpiry
            ? (default, SamlValidationResult.Failure("SAML subject confirmation has expired."))
            : (subjectExpiry, null);
    }

    private SamlSubject BuildSubject(XElement assertion, string nameId)
    {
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

        return new SamlSubject
        {
            NameId = nameId,
            Email = email,
            DisplayName = displayName,
            Roles = roles,
            SessionNotOnOrAfter = sessionExpiry,
            SessionIndex = NullIfBlank(authnStatement?.Attribute("SessionIndex")?.Value),
        };
    }

    private readonly record struct ResponseEnvelope(string ResponseId, string? InResponseTo, XElement Assertion);

    private readonly record struct InstantWindow(DateTimeOffset Now, TimeSpan Skew);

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
