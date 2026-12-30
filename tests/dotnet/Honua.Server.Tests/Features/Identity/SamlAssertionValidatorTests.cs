// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Identity.Saml;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Identity;

[Protocol(TestProtocols.Admin)]
public sealed class SamlAssertionValidatorTests
{
    private static SamlAssertionValidator CreateValidator(string base64Cert, Action<SamlAuthenticationOptions>? configure = null)
    {
        var options = new SamlAuthenticationOptions
        {
            Enabled = true,
            EntityId = SamlTestAssertions.Audience,
            IdpEntityId = SamlTestAssertions.Issuer,
            IdpSigningCertificate = base64Cert,
            RoleAttribute = "Role",
            EmailAttribute = "email",
            DisplayNameAttribute = "displayName",
            AssertionConsumerServiceUrl = SamlTestAssertions.AcsUrl,
        };
        configure?.Invoke(options);
        return new SamlAssertionValidator(Options.Create(options));
    }

    private static string Decode(string base64) => Encoding.UTF8.GetString(Convert.FromBase64String(base64));

    [UnitTest]
    public void Validate_ValidSignedAssertion_SucceedsAndMapsAttributes()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "user@example.com", "Display Name", ["editor", "viewer"]));

        var result = validator.Validate(response);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.NotNull(result.Subject);
        Assert.Equal("user@example.com", result.Subject!.NameId);
        Assert.Equal("Display Name", result.Subject.DisplayName);
        Assert.Equal("user@example.com", result.Subject.Email);
        Assert.Contains("editor", result.Subject.Roles);
        Assert.Contains("viewer", result.Subject.Roles);
    }

    public static TheoryData<string[][]> ExcludingAudienceGroups => new()
    {
        new string[][] { [SamlTestAssertions.Audience, "https://other.example.com/sp"], ["https://other.example.com/sp"] },
        new string[][] { ["https://other.example.com/sp"], [SamlTestAssertions.Audience, "https://other.example.com/sp"] }
    };

    [UnitTheory]
    [MemberData(nameof(ExcludingAudienceGroups))]
    public void Validate_AudienceRestrictionExcludesServiceProvider_IsRejected(string[][] groups)
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));

        var result = validator.Validate(SamlTestAssertions.CreateSignedResponseWithAudienceGroups(cert, groups));

        Assert.False(result.Succeeded);
        Assert.Contains("audience", result.FailureReason);
    }

    [UnitTest]
    public void Validate_EveryAudienceRestrictionPermitsServiceProvider_Succeeds()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = SamlTestAssertions.CreateSignedResponseWithAudienceGroups(cert,
            [["https://other.example.com/sp", SamlTestAssertions.Audience], [SamlTestAssertions.Audience]]);

        var result = validator.Validate(response);

        Assert.True(result.Succeeded, result.FailureReason);
    }

    [UnitTest]
    public void Validate_UnsignedAssertion_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = Decode(SamlTestAssertions.CreateUnsignedResponse("user@example.com"));

        var result = validator.Validate(response);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.FailureReason);
    }

    [UnitTest]
    public void Validate_TamperedAssertion_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = Decode(SamlTestAssertions.CreateTamperedResponse(cert, "user@example.com"));

        var result = validator.Validate(response);

        Assert.False(result.Succeeded);
    }

    [UnitTest]
    public void Validate_SignedByDifferentKey_IsRejected()
    {
        using var signingCert = SamlTestAssertions.CreateSigningCertificate();
        using var otherCert = SamlTestAssertions.CreateSigningCertificate();
        // Server is configured to trust a DIFFERENT certificate than the one that signed.
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(otherCert));
        var response = Decode(SamlTestAssertions.CreateSignedResponse(
            signingCert, "user@example.com", "u@example.com", "U", ["viewer"]));

        var result = validator.Validate(response);

        Assert.False(result.Succeeded);
    }

    [UnitTest]
    public void Validate_ExpiredAssertion_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert), o => o.AllowedClockSkewSeconds = 0);
        var response = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "u@example.com", "U", ["viewer"],
            notBefore: DateTimeOffset.UtcNow.AddMinutes(-30),
            notOnOrAfter: DateTimeOffset.UtcNow.AddMinutes(-10)));

        var result = validator.Validate(response);

        Assert.False(result.Succeeded);
        Assert.Contains("expired", result.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void Validate_WrongAudience_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert), o => o.EntityId = "https://someone-else.example.com/sp");
        var response = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "u@example.com", "U", ["viewer"]));

        var result = validator.Validate(response);

        Assert.False(result.Succeeded);
        Assert.Contains("audience", result.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void Validate_WrongIssuer_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert), o => o.IdpEntityId = "https://wrong-issuer.example.com");
        var response = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "u@example.com", "U", ["viewer"]));

        var result = validator.Validate(response);

        Assert.False(result.Succeeded);
        Assert.Contains("issuer", result.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void Validate_ReplayOfAssertionId_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "user@example.com", "Display Name", ["viewer"]));

        var first = validator.Validate(response);
        var second = validator.Validate(response);

        Assert.True(first.Succeeded, first.FailureReason);
        Assert.False(second.Succeeded);
        Assert.Contains("replay", second.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void Validate_MissingConditions_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "u@example.com", "U", ["viewer"], includeConditions: false));

        var result = validator.Validate(response);

        Assert.False(result.Succeeded);
        Assert.Contains("Conditions", result.FailureReason!, StringComparison.Ordinal);
    }

    [UnitTest]
    public void Validate_MissingNotOnOrAfter_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "u@example.com", "U", ["viewer"], includeNotOnOrAfter: false));

        var result = validator.Validate(response);

        Assert.False(result.Succeeded);
        Assert.Contains("NotOnOrAfter", result.FailureReason!, StringComparison.Ordinal);
    }

    [UnitTest]
    public void Validate_MissingAudience_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "u@example.com", "U", ["viewer"], includeAudience: false));

        var result = validator.Validate(response);

        Assert.False(result.Succeeded);
        Assert.Contains("audience", result.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void Validate_WrongRecipientOrDestination_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var wrongRecipient = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "u@example.com", "U", ["viewer"],
            recipient: "https://attacker.example/acs"));
        var missingDestination = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "u@example.com", "U", ["viewer"], includeDestination: false));

        Assert.False(validator.Validate(wrongRecipient).Succeeded);
        Assert.False(validator.Validate(missingDestination).Succeeded);
    }

    [UnitTest]
    public void Validate_EmptyServiceProviderSettings_FailsClosed()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert), options => options.EntityId = "");
        var response = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "u@example.com", "U", ["viewer"]));

        var result = validator.Validate(response);

        Assert.False(result.Succeeded);
        Assert.Contains("not fully configured", result.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void Validate_MismatchedInResponseTo_IsRejected_AndAbsentPairSucceeds()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var mismatched = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "u@example.com", "U", ["viewer"],
            responseInResponseTo: "_req-a",
            confirmationInResponseTo: "_req-b"));
        var absent = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "idp-initiated@example.com", "u@example.com", "U", ["viewer"]));

        var mismatch = validator.Validate(mismatched);
        var idpInitiated = validator.Validate(absent);

        Assert.False(mismatch.Succeeded);
        Assert.Contains("InResponseTo", mismatch.FailureReason!, StringComparison.Ordinal);
        Assert.True(idpInitiated.Succeeded, idpInitiated.FailureReason);
    }

    [UnitTest]
    public void Validate_PrefixDeclaredOnlyOnResponse_Succeeds()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = Decode(SamlTestAssertions.CreateSignedPrefixedAncestorResponse(cert, "prefixed@example.com"));

        var result = validator.Validate(response);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal("prefixed@example.com", result.Subject!.NameId);
        Assert.Contains("viewer", result.Subject.Roles);
    }

    [UnitTheory]
    [InlineData("")]
    [InlineData("xs")]
    public void Validate_OpenSamlShapedResponse_Succeeds(string canonicalizationMethodPrefixList)
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = OpenSamlShapedResponse.Create(cert, "user@example.com", canonicalizationMethodPrefixList);

        var result = validator.Validate(response);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal("user@example.com", result.Subject!.NameId);
        Assert.Contains("viewer", result.Subject.Roles);
    }

    [UnitTheory]
    [InlineData(">viewer<", ">admin<", "digest mismatch")]
    [InlineData("PrefixList=\"xs\"", "PrefixList=\"xs ds\"", "signature is invalid")]
    [InlineData("</ds:CanonicalizationMethod>", "<ec:InclusiveNamespaces xmlns:ec=\"http://www.w3.org/2001/10/xml-exc-c14n#\" PrefixList=\"xs\"/></ds:CanonicalizationMethod>", "signature is invalid")]
    public void Validate_OpenSamlShapedResponseAlteredAfterSigning_IsRejected(
        string signedText, string alteredText, string expectedReason)
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = OpenSamlShapedResponse.Create(cert, "user@example.com");
        var altered = response.Replace(signedText, alteredText, StringComparison.Ordinal);

        var result = validator.Validate(altered);

        Assert.NotEqual(response, altered);
        Assert.False(result.Succeeded);
        Assert.Contains(expectedReason, result.FailureReason!, StringComparison.Ordinal);
    }

    [UnitTheory]
    [InlineData(256, "signature is invalid")]
    [InlineData(257, "may name at most 256 prefixes")]
    public void Validate_PrefixListOfManyPrefixes_IsReadUpToTheLimit(int prefixCount, string expectedReason)
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var prefixes = string.Join(' ', Enumerable.Range(1, prefixCount - 1).Select(static index => $"p{index}").Prepend("xs"));
        var response = OpenSamlShapedResponse.Create(cert, "user@example.com")
            .Replace("PrefixList=\"xs\"", $"PrefixList=\"{prefixes}\"", StringComparison.Ordinal);

        var result = validator.Validate(response);

        Assert.False(result.Succeeded);
        Assert.Contains(expectedReason, result.FailureReason!, StringComparison.Ordinal);
    }

    [UnitTest]
    public void Validate_InclusiveNamespacesOutsideExcC14nNamespace_IsIgnored()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var foreignSigned = OpenSamlShapedResponse.Create(cert, "user@example.com")
            .Replace(
                "<ec:InclusiveNamespaces xmlns:ec=\"http://www.w3.org/2001/10/xml-exc-c14n#\" PrefixList=\"xs\"/>",
                "<other:InclusiveNamespaces xmlns:other=\"urn:example:not-exc-c14n\" PrefixList=\"xs\"/>",
                StringComparison.Ordinal);
        var foreignAssertion = System.Xml.Linq.XDocument.Parse(foreignSigned).Root!
            .Descendants(System.Xml.Linq.XName.Get("Assertion", "urn:oasis:names:tc:SAML:2.0:assertion"))
            .Single();

        var verifyResult = SamlSignatureVerifier.Verify(foreignAssertion, cert);

        // Because the foreign InclusiveNamespaces element is NOT in the xml-exc-c14n# namespace,
        // it must not pull in xmlns:xs during assertion canonicalization (so digest must mismatch).
        Assert.False(verifyResult.Verified);
        Assert.Contains("digest mismatch", verifyResult.Reason!, StringComparison.Ordinal);
    }

    [UnitTest]
    public void OptionsValidator_EnabledWithoutAssertionConsumer_Fails()
    {
        var result = new SamlAuthenticationOptionsValidator().Validate(
            name: null,
            new SamlAuthenticationOptions
            {
                Enabled = true,
                EntityId = SamlTestAssertions.Audience,
                IdpEntityId = SamlTestAssertions.Issuer,
            });

        Assert.False(result.Succeeded);
    }

    [UnitTest]
    public void ReplayCache_StoreUnavailable_RejectsTheAssertion()
    {
        var replays = Substitute.For<ITokenReplayStore>();
        replays.TryRegister(default).ReturnsForAnyArgs(_ => throw new TimeoutException("database timeout"));
        var cache = new SamlAssertionReplayCache(replays);

        Assert.False(cache.TryRemember("assertion-1", DateTimeOffset.UtcNow.AddMinutes(5)));
        Assert.False(cache.TryRemember("assertion-1", DateTimeOffset.UtcNow.AddMinutes(5)));
    }

    [UnitTest]
    public void ReplayCache_SecondPresentation_IsRejected()
    {
        var cache = new SamlAssertionReplayCache(new InMemoryTokenReplayStore());

        Assert.True(cache.TryRemember("assertion-1", DateTimeOffset.UtcNow.AddMinutes(5)));
        Assert.False(cache.TryRemember("assertion-1", DateTimeOffset.UtcNow.AddMinutes(5)));
    }

    [UnitTest]
    public async Task ReplayCache_ConcurrentFirstUse_OnlyOneClaimSucceeds()
    {
        var replays = new InMemoryTokenReplayStore();
        var expiry = DateTimeOffset.UtcNow.AddMinutes(5);

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
            new SamlAssertionReplayCache(replays).TryRemember("concurrent-assertion", expiry))));

        Assert.Single(results, accepted => accepted);
    }

    [UnitTest]
    public void Validate_MultipleAssertionElements_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "user@example.com", "Display Name", ["viewer"]));
        const string extra = "<Assertion xmlns=\"urn:oasis:names:tc:SAML:2.0:assertion\" ID=\"_evil\"/>";
        var wrapped = response.Replace("</samlp:Response>", extra + "</samlp:Response>", StringComparison.Ordinal);

        var result = validator.Validate(wrapped);

        Assert.False(result.Succeeded);
        Assert.Contains("single", result.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void Validate_SpoofedStatusCodeSuffix_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "user@example.com", "Display Name", ["viewer"]));
        var spoofed = response.Replace(
            "urn:oasis:names:tc:SAML:2.0:status:Success",
            "urn:evil:status:Success",
            StringComparison.Ordinal);

        var result = validator.Validate(spoofed);

        Assert.False(result.Succeeded);
        Assert.Contains("status", result.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void Validate_MalformedNotBeforeAttribute_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var unsigned = Decode(SamlTestAssertions.CreateUnsignedResponse("user@example.com"))
            .Replace("NotBefore=\"", "NotBefore=\"not-a-timestamp\" data-old=\"", StringComparison.Ordinal);
        var signed = SamlTestAssertions.SignAssertionForTest(unsigned, cert);

        var result = validator.Validate(signed);

        Assert.False(result.Succeeded);
        Assert.Contains("NotBefore", result.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void Verify_DuplicateSignatureElement_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var doc = System.Xml.Linq.XDocument.Parse(Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "user@example.com", "Display Name", ["viewer"])));
        var assertion = doc.Descendants(System.Xml.Linq.XName.Get("Assertion", "urn:oasis:names:tc:SAML:2.0:assertion")).Single();
        var signature = assertion.Element(System.Xml.Linq.XName.Get("Signature", "http://www.w3.org/2000/09/xmldsig#"))!;
        assertion.Add(new System.Xml.Linq.XElement(signature));

        var result = SamlSignatureVerifier.Verify(assertion, cert);

        Assert.False(result.Verified);
        Assert.Contains("multiple", result.Reason!, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void Validate_EcdsaSignedAssertionWithIeeeP1363_Succeeds()
    {
        using var cert = CreateEcdsaSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = SignResponseWithEcdsa(
            Decode(SamlTestAssertions.CreateUnsignedResponse("ecdsa@example.com")),
            cert,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        var result = validator.Validate(response);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.NotNull(result.Subject);
        Assert.Equal("ecdsa@example.com", result.Subject!.NameId);
    }

    [UnitTest]
    public void Validate_EcdsaSignedAssertionWithDerFormat_IsRejected()
    {
        using var cert = CreateEcdsaSigningCertificate();
        var validator = CreateValidator(SamlTestAssertions.ToBase64Der(cert));
        var response = SignResponseWithEcdsa(
            Decode(SamlTestAssertions.CreateUnsignedResponse("ecdsa@example.com")),
            cert,
            DSASignatureFormat.Rfc3279DerSequence);

        var result = validator.Validate(response);

        Assert.False(result.Succeeded);
        Assert.Contains("signature is invalid", result.FailureReason!, StringComparison.OrdinalIgnoreCase);
    }

    [UnitTest]
    public void Verify_EcdsaSignedLogoutRequestWithIeeeP1363_Succeeds()
    {
        using var cert = CreateEcdsaSigningCertificate();
        var logoutRequest = XElement.Parse(
            Decode(SamlTestAssertions.CreateUnsignedLogoutRequest("ecdsa@example.com")),
            LoadOptions.None);
        SignElementWithEcdsa(logoutRequest, cert, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        var result = SamlSignatureVerifier.Verify(logoutRequest, cert);

        Assert.True(result.Verified, result.Reason);
    }

    [UnitTest]
    public void Verify_EcdsaSignedLogoutRequestWithDerFormat_IsRejected()
    {
        using var cert = CreateEcdsaSigningCertificate();
        var logoutRequest = XElement.Parse(
            Decode(SamlTestAssertions.CreateUnsignedLogoutRequest("ecdsa@example.com")),
            LoadOptions.None);
        SignElementWithEcdsa(logoutRequest, cert, DSASignatureFormat.Rfc3279DerSequence);

        var result = SamlSignatureVerifier.Verify(logoutRequest, cert);

        Assert.False(result.Verified);
        Assert.Contains("signature is invalid", result.Reason!, StringComparison.OrdinalIgnoreCase);
    }

    private static X509Certificate2 CreateEcdsaSigningCertificate()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(
            "CN=Honua SAML ECDSA Test IdP",
            ecdsa,
            HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static string SignResponseWithEcdsa(
        string responseXml,
        X509Certificate2 certificate,
        DSASignatureFormat signatureFormat)
    {
        var document = XDocument.Parse(responseXml, LoadOptions.None);
        var assertion = document.Descendants(XName.Get("Assertion", "urn:oasis:names:tc:SAML:2.0:assertion")).Single();
        SignElementWithEcdsa(assertion, certificate, signatureFormat);
        return document.ToString(SaveOptions.DisableFormatting);
    }

    private static void SignElementWithEcdsa(
        XElement target,
        X509Certificate2 certificate,
        DSASignatureFormat signatureFormat)
    {
        const string dsigNs = "http://www.w3.org/2000/09/xmldsig#";
        const string ecdsaSha256Url = "http://www.w3.org/2001/04/xmldsig-more#ecdsa-sha256";

        var targetId = target.Attribute("ID")!.Value;
        var digest = SHA256.HashData(ExclusiveCanonicalize(new XElement(target).ToString(SaveOptions.DisableFormatting)));
        var signedInfoContent =
            $"""<ds:CanonicalizationMethod Algorithm="{SignedXml.XmlDsigExcC14NTransformUrl}"/><ds:SignatureMethod Algorithm="{ecdsaSha256Url}"/><ds:Reference URI="#{targetId}"><ds:Transforms><ds:Transform Algorithm="{SignedXml.XmlDsigEnvelopedSignatureTransformUrl}"/><ds:Transform Algorithm="{SignedXml.XmlDsigExcC14NTransformUrl}"/></ds:Transforms><ds:DigestMethod Algorithm="{SignedXml.XmlDsigSHA256Url}"/><ds:DigestValue>{Convert.ToBase64String(digest)}</ds:DigestValue></ds:Reference>""";
        var signedInfoXml = $"""<ds:SignedInfo xmlns:ds="{dsigNs}">{signedInfoContent}</ds:SignedInfo>""";

        using var ecdsa = certificate.GetECDsaPrivateKey()!;
        var signatureBytes = ecdsa.SignData(
            ExclusiveCanonicalize(signedInfoXml),
            HashAlgorithmName.SHA256,
            signatureFormat);
        var signatureXml =
            $"""<ds:Signature xmlns:ds="{dsigNs}"><ds:SignedInfo>{signedInfoContent}</ds:SignedInfo><ds:SignatureValue>{Convert.ToBase64String(signatureBytes)}</ds:SignatureValue></ds:Signature>""";

        target.AddFirst(XElement.Parse(signatureXml, LoadOptions.None));
    }

    private static byte[] ExclusiveCanonicalize(string xml)
    {
        var document = new XmlDocument { PreserveWhitespace = true };
        document.LoadXml(xml);
        var transform = new XmlDsigExcC14NTransform();
        transform.LoadInput(document);
        using var canonical = (MemoryStream)transform.GetOutput(typeof(Stream));
        return canonical.ToArray();
    }
}
