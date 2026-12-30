// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Honua.Infrastructure.Helpers;
using Honua.Server.Features.Identity.Saml;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Identity;

public sealed class ExclusiveCanonicalizerTests
{
    [UnitTheory]
    [InlineData(1, 10)]
    [InlineData(1, 1_000)]
    [InlineData(20, 10)]
    public void Canonicalize_ManyNamespacedAttributes_AllocatesInProportionToTheText(int elements, int namespaceLength)
    {
        var names = string.Join(' ', Enumerable.Range(0, 1_000).Select(index => $"p:zz{index}=''"));
        var element = SecureXmlDocumentParser.Parse(
            $"<r xmlns:p='{new string('n', namespaceLength)}'>{string.Concat(Enumerable.Repeat($"<e {names}/>", elements))}</r>").Root!;
        ExclusiveCanonicalizer.Canonicalize(element, []);
        var before = GC.GetAllocatedBytesForCurrentThread();

        ExclusiveCanonicalizer.Canonicalize(element, []);

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 2_000_000L * elements);
    }

    [UnitTest]
    public void Canonicalize_PrefixDeclaredAgain_WritesTheNearestDeclaration()
    {
        var root = SecureXmlDocumentParser.Parse(
            "<a:r xmlns:a='urn:one' xmlns:b='urn:one'><a:c xmlns:a='urn:two' b:y='1' a:x='2'/></a:r>").Root!;

        var text = Encoding.UTF8.GetString(ExclusiveCanonicalizer.Canonicalize(root, []));

        Assert.Equal(
            "<a:r xmlns:a=\"urn:one\"><a:c xmlns:a=\"urn:two\" xmlns:b=\"urn:one\" b:y=\"1\" a:x=\"2\"></a:c></a:r>", text);
    }

    [UnitTest]
    public void Canonicalize_AssertionWithDefaultNamespaceAndAncestorPrefix_PreservesDefaultNamespace()
    {
        const string saml = "urn:oasis:names:tc:SAML:2.0:assertion";
        const string samlp = "urn:oasis:names:tc:SAML:2.0:protocol";
        var doc = SecureXmlDocumentParser.Parse(
            $"""<samlp:Response xmlns:samlp="{samlp}" xmlns:saml="{saml}"><Assertion xmlns="{saml}" ID="_a1"><Issuer>{SamlTestAssertions.Issuer}</Issuer></Assertion></samlp:Response>""");
        var assertion = doc.Root!.Element(XName.Get("Assertion", saml))!;

        var text = Encoding.UTF8.GetString(ExclusiveCanonicalizer.Canonicalize(assertion, []));

        Assert.Equal(
            $"""<Assertion xmlns="{saml}" ID="_a1"><Issuer>{SamlTestAssertions.Issuer}</Issuer></Assertion>""",
            text);
    }

    [UnitTest]
    public void Verify_SignedAssertionWithDefaultNamespaceAndAncestorPrefix_PreservesDigestVerification()
    {
        const string saml = "urn:oasis:names:tc:SAML:2.0:assertion";
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var signedResponse = SamlTestAssertions.SignAssertionForTest(
            BuildDefaultNamespaceAssertionResponse("user@example.com"), cert);
        var assertion = SecureXmlDocumentParser.Parse(signedResponse).Root!.Element(XName.Get("Assertion", saml))!;

        var verifyResult = SamlSignatureVerifier.Verify(assertion, cert);
        var validationResult = CreateValidator(SamlTestAssertions.ToBase64Der(cert)).Validate(signedResponse);

        Assert.True(verifyResult.Verified, verifyResult.Reason);
        Assert.True(validationResult.Succeeded, validationResult.FailureReason);
    }

    [UnitTest]
    public void Validate_SignedPrefixedAssertionWithInScopeDefaultNamespace_PreservesDigestVerification()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var signedResponse = SamlTestAssertions.SignAssertionForTest(
            BuildPrefixedAssertionWithDefaultNamespaceResponse("user@example.com"), cert);

        var validationResult = CreateValidator(SamlTestAssertions.ToBase64Der(cert)).Validate(signedResponse);

        Assert.True(validationResult.Succeeded, validationResult.FailureReason);
    }

    private static SamlAssertionValidator CreateValidator(string base64Cert)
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
        return new SamlAssertionValidator(Options.Create(options));
    }

    private static string BuildDefaultNamespaceAssertionResponse(string nameId)
    {
        const string saml = "urn:oasis:names:tc:SAML:2.0:assertion";
        const string samlp = "urn:oasis:names:tc:SAML:2.0:protocol";
        var (issueInstant, notBefore, notOnOrAfter) = CreateTimestamps();

        return $"""
            <samlp:Response xmlns:samlp="{samlp}" xmlns:saml="{saml}" ID="_resp1" Version="2.0" IssueInstant="{issueInstant}" Destination="{SamlTestAssertions.AcsUrl}">
              <saml:Issuer>{SamlTestAssertions.Issuer}</saml:Issuer>
              <samlp:Status><samlp:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success"/></samlp:Status>
              <Assertion xmlns="{saml}" ID="_assertion1" Version="2.0" IssueInstant="{issueInstant}">
                <Issuer>{SamlTestAssertions.Issuer}</Issuer>
                <Subject>
                  <NameID Format="urn:oasis:names:tc:SAML:2.0:nameid-format:persistent">{nameId}</NameID>
                  <SubjectConfirmation Method="urn:oasis:names:tc:SAML:2.0:cm:bearer">
                    <SubjectConfirmationData NotOnOrAfter="{notOnOrAfter}" Recipient="{SamlTestAssertions.AcsUrl}"/>
                  </SubjectConfirmation>
                </Subject>
                <Conditions NotBefore="{notBefore}" NotOnOrAfter="{notOnOrAfter}">
                  <AudienceRestriction><Audience>{SamlTestAssertions.Audience}</Audience></AudienceRestriction>
                </Conditions>
                <AttributeStatement>
                  <Attribute Name="Role"><AttributeValue>viewer</AttributeValue></Attribute>
                </AttributeStatement>
              </Assertion>
            </samlp:Response>
            """;
    }

    private static string BuildPrefixedAssertionWithDefaultNamespaceResponse(string nameId)
    {
        const string saml = "urn:oasis:names:tc:SAML:2.0:assertion";
        const string samlp = "urn:oasis:names:tc:SAML:2.0:protocol";
        var (issueInstant, notBefore, notOnOrAfter) = CreateTimestamps();

        return $"""
            <samlp:Response xmlns:samlp="{samlp}" xmlns="{saml}" xmlns:saml="{saml}" ID="_resp1" Version="2.0" IssueInstant="{issueInstant}" Destination="{SamlTestAssertions.AcsUrl}">
              <Issuer>{SamlTestAssertions.Issuer}</Issuer>
              <samlp:Status><samlp:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success"/></samlp:Status>
              <saml:Assertion ID="_assertion1" Version="2.0" IssueInstant="{issueInstant}">
                <saml:Issuer>{SamlTestAssertions.Issuer}</saml:Issuer>
                <saml:Subject>
                  <saml:NameID Format="urn:oasis:names:tc:SAML:2.0:nameid-format:persistent">{nameId}</saml:NameID>
                  <saml:SubjectConfirmation Method="urn:oasis:names:tc:SAML:2.0:cm:bearer">
                    <saml:SubjectConfirmationData NotOnOrAfter="{notOnOrAfter}" Recipient="{SamlTestAssertions.AcsUrl}"/>
                  </saml:SubjectConfirmation>
                </saml:Subject>
                <saml:Conditions NotBefore="{notBefore}" NotOnOrAfter="{notOnOrAfter}">
                  <saml:AudienceRestriction><saml:Audience>{SamlTestAssertions.Audience}</saml:Audience></saml:AudienceRestriction>
                </saml:Conditions>
                <saml:AttributeStatement>
                  <saml:Attribute Name="Role"><saml:AttributeValue>viewer</saml:AttributeValue></saml:Attribute>
                </saml:AttributeStatement>
              </saml:Assertion>
            </samlp:Response>
            """;
    }

    private static (string IssueInstant, string NotBefore, string NotOnOrAfter) CreateTimestamps()
    {
        var now = DateTimeOffset.UtcNow;
        return (
            now.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            now.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            now.AddMinutes(5).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
    }
}
