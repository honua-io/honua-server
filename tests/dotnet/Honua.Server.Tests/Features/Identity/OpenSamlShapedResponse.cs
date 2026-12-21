// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Xml;

namespace Honua.Server.Tests.Features.Identity;

// OpenSAML declares xmlns:xs on the Assertion, prefixes the signature with ds, and lists xs on the Reference transform.
internal static class OpenSamlShapedResponse
{
    private const string AssertionNamespace = "urn:oasis:names:tc:SAML:2.0:assertion";
    private const string SchemaNamespace = "http://www.w3.org/2001/XMLSchema";
    private const string TransformPrefixList = "xs";

    public static string Create(X509Certificate2 certificate, string nameId, string canonicalizationMethodPrefixList = "")
    {
        const string signaturePlaceholder = "<!--signature-->";
        var assertionId = "_" + Guid.NewGuid().ToString("N");
        var assertion = BuildAssertion(assertionId, nameId, signaturePlaceholder);
        var unsignedAssertion = assertion.Replace(signaturePlaceholder, string.Empty, StringComparison.Ordinal);
        var digest = SHA256.HashData(ExclusiveCanonicalForm(unsignedAssertion, TransformPrefixList));
        var signature = BuildSignature(
            certificate,
            BuildSignedInfoContent(assertionId, Convert.ToBase64String(digest), canonicalizationMethodPrefixList),
            canonicalizationMethodPrefixList);

        return $"""
            <saml2p:Response xmlns:saml2p="urn:oasis:names:tc:SAML:2.0:protocol" Destination="{SamlTestAssertions.AcsUrl}" ID="_{Guid.NewGuid():N}" IssueInstant="{Timestamp(0)}" Version="2.0"><saml2:Issuer xmlns:saml2="{AssertionNamespace}">{SamlTestAssertions.Issuer}</saml2:Issuer><saml2p:Status><saml2p:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success"/></saml2p:Status>{assertion.Replace(signaturePlaceholder, signature, StringComparison.Ordinal)}</saml2p:Response>
            """;
    }

    private static string BuildAssertion(string assertionId, string nameId, string signature)
        => $"""
            <saml2:Assertion xmlns:saml2="{AssertionNamespace}" xmlns:xs="{SchemaNamespace}" ID="{assertionId}" IssueInstant="{Timestamp(0)}" Version="2.0"><saml2:Issuer>{SamlTestAssertions.Issuer}</saml2:Issuer>{signature}<saml2:Subject><saml2:NameID>{nameId}</saml2:NameID><saml2:SubjectConfirmation Method="urn:oasis:names:tc:SAML:2.0:cm:bearer"><saml2:SubjectConfirmationData NotOnOrAfter="{Timestamp(5)}" Recipient="{SamlTestAssertions.AcsUrl}"/></saml2:SubjectConfirmation></saml2:Subject><saml2:Conditions NotBefore="{Timestamp(-5)}" NotOnOrAfter="{Timestamp(5)}"><saml2:AudienceRestriction><saml2:Audience>{SamlTestAssertions.Audience}</saml2:Audience></saml2:AudienceRestriction></saml2:Conditions><saml2:AttributeStatement><saml2:Attribute Name="Role"><saml2:AttributeValue xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:type="xs:string">viewer</saml2:AttributeValue></saml2:Attribute></saml2:AttributeStatement></saml2:Assertion>
            """;

    private static string BuildSignedInfoContent(string assertionId, string digest, string canonicalizationMethodPrefixList)
        => $"""
            <ds:CanonicalizationMethod Algorithm="{SignedXml.XmlDsigExcC14NTransformUrl}">{InclusiveNamespaces(canonicalizationMethodPrefixList)}</ds:CanonicalizationMethod><ds:SignatureMethod Algorithm="{SignedXml.XmlDsigRSASHA256Url}"/><ds:Reference URI="#{assertionId}"><ds:Transforms><ds:Transform Algorithm="{SignedXml.XmlDsigEnvelopedSignatureTransformUrl}"/><ds:Transform Algorithm="{SignedXml.XmlDsigExcC14NTransformUrl}">{InclusiveNamespaces(TransformPrefixList)}</ds:Transform></ds:Transforms><ds:DigestMethod Algorithm="{SignedXml.XmlDsigSHA256Url}"/><ds:DigestValue>{digest}</ds:DigestValue></ds:Reference>
            """;

    private static string InclusiveNamespaces(string prefixList)
        => prefixList.Length == 0
            ? string.Empty
            : $"""<ec:InclusiveNamespaces xmlns:ec="{SignedXml.XmlDsigExcC14NTransformUrl}" PrefixList="{prefixList}"/>""";

    private static string BuildSignature(
        X509Certificate2 certificate, string signedInfoContent, string canonicalizationMethodPrefixList)
    {
        var signedInfoWithInScopeNamespaces =
            $"""<ds:SignedInfo xmlns:ds="{SignedXml.XmlDsigNamespaceUrl}" xmlns:xs="{SchemaNamespace}">{signedInfoContent}</ds:SignedInfo>""";
        using var rsa = certificate.GetRSAPrivateKey()!;
        var signatureValue = rsa.SignData(
            ExclusiveCanonicalForm(signedInfoWithInScopeNamespaces, canonicalizationMethodPrefixList),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        return $"""<ds:Signature xmlns:ds="{SignedXml.XmlDsigNamespaceUrl}"><ds:SignedInfo>{signedInfoContent}</ds:SignedInfo><ds:SignatureValue>{Convert.ToBase64String(signatureValue)}</ds:SignatureValue></ds:Signature>""";
    }

    private static byte[] ExclusiveCanonicalForm(string xml, string inclusivePrefixList)
    {
        var document = new XmlDocument { PreserveWhitespace = true };
        document.LoadXml(xml);
        var transform = new XmlDsigExcC14NTransform(inclusivePrefixList);
        transform.LoadInput(document);
        using var canonical = (MemoryStream)transform.GetOutput(typeof(Stream));
        return canonical.ToArray();
    }

    private static string Timestamp(int minutesFromNow)
        => DateTimeOffset.UtcNow.AddMinutes(minutesFromNow).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
}
