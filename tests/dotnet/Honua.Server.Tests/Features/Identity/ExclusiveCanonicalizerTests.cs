// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Infrastructure.Helpers;
using Honua.Server.Features.Identity.Saml;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Identity;

public sealed class ExclusiveCanonicalizerTests
{
    private const string SamlAssertionNs = "urn:oasis:names:tc:SAML:2.0:assertion";
    private const string SamlProtocolNs = "urn:oasis:names:tc:SAML:2.0:protocol";
    private const string CustomExtNs = "urn:honua:test:ext";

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
    public void Canonicalize_TwoPrefixesForOneNamespace_PreservesWrittenPrefixesOnElementsAndAttributes()
    {
        var root = SecureXmlDocumentParser.Parse(
            "<r xmlns:a='urn:one' xmlns:b='urn:one'><b:c a:x='1' b:y='2'/></r>").Root!;

        var text = Encoding.UTF8.GetString(ExclusiveCanonicalizer.Canonicalize(root, []));

        Assert.Equal(
            "<r><b:c xmlns:a=\"urn:one\" xmlns:b=\"urn:one\" a:x=\"1\" b:y=\"2\"></b:c></r>",
            text);
    }

    [UnitTest]
    public void Canonicalize_AssertionWithDefaultNamespaceAndAncestorPrefix_PreservesDefaultNamespace()
    {
        var doc = SecureXmlDocumentParser.Parse(
            $"""<samlp:Response xmlns:samlp="{SamlProtocolNs}" xmlns:saml="{SamlAssertionNs}"><Assertion xmlns="{SamlAssertionNs}" ID="_a1"><Issuer>{SamlTestAssertions.Issuer}</Issuer></Assertion></samlp:Response>""");
        var assertion = doc.Root!.Element(XName.Get("Assertion", SamlAssertionNs))!;

        var text = Encoding.UTF8.GetString(ExclusiveCanonicalizer.Canonicalize(assertion, []));

        Assert.Equal(
            $"""<Assertion xmlns="{SamlAssertionNs}" ID="_a1"><Issuer>{SamlTestAssertions.Issuer}</Issuer></Assertion>""",
            text);
    }

    [UnitTest]
    public void Canonicalize_PrefixedAssertionWithInnerDefaultNamespace_PreservesWrittenPrefix()
    {
        var doc = SecureXmlDocumentParser.Parse(
            $"""<samlp:Response xmlns:samlp="{SamlProtocolNs}" xmlns:saml="{SamlAssertionNs}"><saml:Assertion xmlns="{SamlAssertionNs}" ID="_a1"><saml:Issuer>{SamlTestAssertions.Issuer}</saml:Issuer></saml:Assertion></samlp:Response>""");
        var assertion = doc.Root!.Element(XName.Get("Assertion", SamlAssertionNs))!;

        var text = Encoding.UTF8.GetString(ExclusiveCanonicalizer.Canonicalize(assertion, []));

        Assert.Equal(
            $"""<saml:Assertion xmlns:saml="{SamlAssertionNs}" ID="_a1"><saml:Issuer>{SamlTestAssertions.Issuer}</saml:Issuer></saml:Assertion>""",
            text);
    }

    [UnitTheory]
    [InlineData("ancestor-prefix-inner-default-unprefixed")]
    [InlineData("ancestor-prefix-inner-default-prefixed")]
    [InlineData("response-tie-unprefixed")]
    [InlineData("response-tie-prefixed")]
    [InlineData("assertion-tie-unprefixed")]
    [InlineData("deeper-prefix-unprefixed")]
    [InlineData("two-prefixes-same-uri")]
    public void VerifyAndValidate_SignedAssertionWithAmbiguousNamespaceBindings_PreservesDigestVerification(string scenario)
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var signedResponse = SamlTestAssertions.SignAssertionForTest(
            BuildAssertionResponseForScenario(scenario, "user@example.com"), cert);
        var assertion = SecureXmlDocumentParser.Parse(signedResponse).Root!.Element(XName.Get("Assertion", SamlAssertionNs))!;

        var verifyResult = SamlSignatureVerifier.Verify(assertion, cert);
        var validationResult = CreateValidator(SamlTestAssertions.ToBase64Der(cert)).Validate(signedResponse);

        Assert.True(verifyResult.Verified, verifyResult.Reason);
        Assert.True(validationResult.Succeeded, validationResult.FailureReason);
    }

    [UnitTest]
    public void Verify_SignedLogoutRequestWithDefaultNamespaceAndPrefixTie_PreservesDigestVerification()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var issueInstant = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var xml = $"""
            <LogoutRequest xmlns="{SamlProtocolNs}" xmlns:samlp="{SamlProtocolNs}" xmlns:saml="{SamlAssertionNs}" ID="_logout1" Version="2.0" IssueInstant="{issueInstant}" Destination="{SamlTestAssertions.Audience}/saml/slo">
              <saml:Issuer>{SamlTestAssertions.Issuer}</saml:Issuer>
              <saml:NameID Format="urn:oasis:names:tc:SAML:2.0:nameid-format:persistent">user@example.com</saml:NameID>
              <SessionIndex>{SamlTestAssertions.SessionIndex}</SessionIndex>
            </LogoutRequest>
            """;
        var signedLogoutXml = SignLogoutRequestForTest(xml, cert);
        var logoutRequest = SecureXmlDocumentParser.Parse(signedLogoutXml).Root!;

        var verifyResult = SamlSignatureVerifier.Verify(logoutRequest, cert);

        Assert.True(verifyResult.Verified, verifyResult.Reason);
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

    private static readonly Dictionary<string, NamespaceShape> ScenarioShapes = new(StringComparer.Ordinal)
    {
        ["ancestor-prefix-inner-default-unprefixed"] = new()
        {
            ResponseDecls = $"""xmlns:samlp="{SamlProtocolNs}" xmlns:saml="{SamlAssertionNs}" """,
            AssertionDecls = $"""xmlns="{SamlAssertionNs}" """,
        },
        ["ancestor-prefix-inner-default-prefixed"] = new()
        {
            ResponseDecls = $"""xmlns:samlp="{SamlProtocolNs}" xmlns:saml="{SamlAssertionNs}" """,
            AssertionDecls = $"""xmlns="{SamlAssertionNs}" """,
            AssertionPrefix = "saml:",
            IssuerPrefix = "saml:",
        },
        ["response-tie-unprefixed"] = new()
        {
            ResponseDecls = $"""xmlns:samlp="{SamlProtocolNs}" xmlns="{SamlAssertionNs}" xmlns:saml="{SamlAssertionNs}" """,
        },
        ["response-tie-prefixed"] = new()
        {
            ResponseDecls = $"""xmlns:samlp="{SamlProtocolNs}" xmlns="{SamlAssertionNs}" xmlns:saml="{SamlAssertionNs}" """,
            AssertionPrefix = "saml:",
            IssuerPrefix = "saml:",
        },
        ["assertion-tie-unprefixed"] = new()
        {
            ResponseDecls = $"""xmlns:samlp="{SamlProtocolNs}" """,
            AssertionDecls = $"""xmlns="{SamlAssertionNs}" xmlns:saml="{SamlAssertionNs}" """,
        },
        ["deeper-prefix-unprefixed"] = new()
        {
            ResponseDecls = $"""xmlns:samlp="{SamlProtocolNs}" xmlns="{SamlAssertionNs}" """,
            AssertionDecls = $"""xmlns:saml="{SamlAssertionNs}" """,
        },
        ["two-prefixes-same-uri"] = new()
        {
            ResponseDecls = $"""xmlns:samlp="{SamlProtocolNs}" xmlns:saml="{SamlAssertionNs}" xmlns:saml2="{SamlAssertionNs}" xmlns:ext1="{CustomExtNs}" xmlns:ext2="{CustomExtNs}" """,
            AssertionPrefix = "saml2:",
            IssuerPrefix = "saml:",
            ExtraAttributes = " ext1:a=\"1\" ext2:b=\"2\"",
        },
    };

    private static string BuildAssertionResponseForScenario(string scenario, string nameId)
        => BuildResponseXml(ScenarioShapes[scenario], nameId);

    private static string BuildResponseXml(NamespaceShape shape, string nameId)
    {
        var (issueInstant, notBefore, notOnOrAfter) = CreateTimestamps();
        var p = shape.AssertionPrefix;
        var ip = shape.IssuerPrefix;

        return $"""
            <samlp:Response {shape.ResponseDecls}ID="_resp1" Version="2.0" IssueInstant="{issueInstant}" Destination="{SamlTestAssertions.AcsUrl}">
              <samlp:Status><samlp:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success"/></samlp:Status>
              <{p}Assertion {shape.AssertionDecls}ID="_assertion1" Version="2.0" IssueInstant="{issueInstant}"{shape.ExtraAttributes}>
                <{ip}Issuer>{SamlTestAssertions.Issuer}</{ip}Issuer>
                <{p}Subject>
                  <{p}NameID Format="urn:oasis:names:tc:SAML:2.0:nameid-format:persistent">{nameId}</{p}NameID>
                  <{p}SubjectConfirmation Method="urn:oasis:names:tc:SAML:2.0:cm:bearer">
                    <{p}SubjectConfirmationData NotOnOrAfter="{notOnOrAfter}" Recipient="{SamlTestAssertions.AcsUrl}"/>
                  </{p}SubjectConfirmation>
                </{p}Subject>
                <{p}Conditions NotBefore="{notBefore}" NotOnOrAfter="{notOnOrAfter}">
                  <{p}AudienceRestriction><{p}Audience>{SamlTestAssertions.Audience}</{p}Audience></{p}AudienceRestriction>
                </{p}Conditions>
                <{p}AttributeStatement>
                  <{p}Attribute Name="Role"><{p}AttributeValue>viewer</{p}AttributeValue></{p}Attribute>
                </{p}AttributeStatement>
              </{p}Assertion>
            </samlp:Response>
            """;
    }

    private static string SignLogoutRequestForTest(string xml, X509Certificate2 cert)
    {
        var document = new XmlDocument { PreserveWhitespace = true };
        document.LoadXml(xml);
        var root = document.DocumentElement!;
        using var rsa = cert.GetRSAPrivateKey()!;
        var signedXml = new SignedXml(root) { SigningKey = rsa };
        signedXml.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;
        signedXml.SignedInfo.SignatureMethod = SignedXml.XmlDsigRSASHA256Url;

        var reference = new Reference("#" + root.GetAttribute("ID"));
        reference.DigestMethod = SignedXml.XmlDsigSHA256Url;
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(new XmlDsigExcC14NTransform());
        signedXml.AddReference(reference);
        signedXml.ComputeSignature();

        root.InsertAfter(signedXml.GetXml(), root.FirstChild);
        return document.OuterXml;
    }

    private sealed class NamespaceShape
    {
        public string ResponseDecls { get; init; } = string.Empty;
        public string AssertionDecls { get; init; } = string.Empty;
        public string AssertionPrefix { get; init; } = string.Empty;
        public string IssuerPrefix { get; init; } = string.Empty;
        public string ExtraAttributes { get; init; } = string.Empty;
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
