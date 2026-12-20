// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;

namespace Honua.Server.Tests.Features.Identity;

internal static class SamlTestAssertions
{
    public const string Issuer = "https://idp.example.com/metadata";
    public const string Audience = "https://honua.example.com/sp";

    public const string AcsUrl = Audience + "/saml/acs";

    // The IdP session handle that signed responses carry and logout requests name.
    public const string SessionIndex = "_session1";

    public static X509Certificate2 CreateSigningCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Honua SAML Test IdP",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    public static string ToBase64Der(X509Certificate2 certificate)
        => Convert.ToBase64String(certificate.Export(X509ContentType.Cert));

    public static string CreateSignedResponse(
        X509Certificate2 certificate,
        string nameId,
        string email,
        string displayName,
        IReadOnlyList<string> roles,
        DateTimeOffset? notOnOrAfter = null,
        DateTimeOffset? notBefore = null,
        string? recipient = null,
        string? responseInResponseTo = null,
        string? confirmationInResponseTo = null,
        bool includeConditions = true,
        bool includeAudience = true,
        bool includeNotOnOrAfter = true,
        bool includeDestination = true)
    {
        var xml = BuildResponseXml(
            nameId,
            email,
            displayName,
            roles,
            notBefore,
            notOnOrAfter,
            recipient,
            responseInResponseTo,
            confirmationInResponseTo,
            includeConditions,
            includeAudience,
            includeNotOnOrAfter,
            includeDestination);
        var signed = SignAssertion(xml, certificate);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(signed));
    }

    public static string CreateSignedResponseWithAudienceGroups(
        X509Certificate2 certificate, IReadOnlyList<string[]> audienceGroups)
    {
        const string saml = "urn:oasis:names:tc:SAML:2.0:assertion";
        var document = new XmlDocument { PreserveWhitespace = false };
        document.LoadXml(BuildResponseXml("user@example.com", "user@example.com", "User", ["viewer"], null, null));
        var conditions = (XmlElement)document.GetElementsByTagName("Conditions", saml)[0]!;
        foreach (var restriction in conditions.ChildNodes.OfType<XmlElement>().ToArray())
        {
            conditions.RemoveChild(restriction);
        }
        foreach (var group in audienceGroups)
        {
            var restriction = document.CreateElement("AudienceRestriction", saml);
            foreach (var value in group)
            {
                var audience = document.CreateElement("Audience", saml);
                audience.InnerText = value;
                restriction.AppendChild(audience);
            }
            conditions.AppendChild(restriction);
        }
        return SignAssertion(document.OuterXml, certificate);
    }

    public static string CreateSignedPrefixedAncestorResponse(X509Certificate2 certificate, string nameId)
    {
        const string saml = "urn:oasis:names:tc:SAML:2.0:assertion";
        const string samlp = "urn:oasis:names:tc:SAML:2.0:protocol";
        const string xs = "http://www.w3.org/2001/XMLSchema";
        const string xsi = "http://www.w3.org/2001/XMLSchema-instance";
        var now = DateTimeOffset.UtcNow;
        var noa = now.AddMinutes(5).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var nb = now.AddMinutes(-5).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var issueInstant = now.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var xml = $"""
            <samlp:Response xmlns:samlp="{samlp}" xmlns:saml="{saml}" xmlns:xs="{xs}" xmlns:xsi="{xsi}" ID="_respPrefixed" Version="2.0" IssueInstant="{issueInstant}" Destination="{AcsUrl}">
              <saml:Issuer>{Issuer}</saml:Issuer>
              <samlp:Status><samlp:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success"/></samlp:Status>
              <saml:Assertion ID="_assertionPrefixed" Version="2.0" IssueInstant="{issueInstant}">
                <saml:Issuer>{Issuer}</saml:Issuer>
                <saml:Subject>
                  <saml:NameID Format="urn:oasis:names:tc:SAML:2.0:nameid-format:persistent">{nameId}</saml:NameID>
                  <saml:SubjectConfirmation Method="urn:oasis:names:tc:SAML:2.0:cm:bearer">
                    <saml:SubjectConfirmationData NotOnOrAfter="{noa}" Recipient="{AcsUrl}"/>
                  </saml:SubjectConfirmation>
                </saml:Subject>
                <saml:Conditions NotBefore="{nb}" NotOnOrAfter="{noa}">
                  <saml:AudienceRestriction><saml:Audience>{Audience}</saml:Audience></saml:AudienceRestriction>
                </saml:Conditions>
                <saml:AttributeStatement>
                  <saml:Attribute Name="Role">
                    <saml:AttributeValue xsi:type="xs:string">viewer</saml:AttributeValue>
                  </saml:Attribute>
                </saml:AttributeStatement>
              </saml:Assertion>
            </samlp:Response>
            """;
        var signed = SignElement(xml, "_assertionPrefixed", new SigningParameters(certificate));
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(signed));
    }

    public static string CreateUnsignedResponse(string nameId)
    {
        var xml = BuildResponseXml(nameId, "x@example.com", "X", ["viewer"], null, null);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(xml));
    }

    public static string CreateTamperedResponse(X509Certificate2 certificate, string nameId)
    {
        var xml = BuildResponseXml(nameId, "x@example.com", "X", ["viewer"], null, null);
        var signed = SignAssertion(xml, certificate);
        // Tamper: flip the role value in the signed XML.
        var tampered = signed.Replace(">viewer<", ">admin<", StringComparison.Ordinal);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(tampered));
    }

    public static string CreateSignedResponseWithAttributes(
        X509Certificate2 certificate,
        string nameId,
        IReadOnlyList<(string Name, IReadOnlyList<string> Values)> attributes,
        DateTimeOffset? notOnOrAfter = null,
        DateTimeOffset? notBefore = null)
    {
        var xml = BuildResponseXml(nameId, attributes, notBefore, notOnOrAfter);
        var signed = SignAssertion(xml, certificate);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(signed));
    }

    public static string CreateSignedLogoutRequest(X509Certificate2 certificate, string nameId)
        => SignLogoutRequest(certificate, nameId, $"<samlp:SessionIndex>{SessionIndex}</samlp:SessionIndex>");

    // A logout request that names the subject but none of its sessions.
    public static string CreateSignedLogoutRequestWithoutSessionIndex(X509Certificate2 certificate, string nameId)
        => SignLogoutRequest(certificate, nameId, sessionIndexXml: string.Empty);

    public static string CreateUnsignedLogoutRequest(string nameId)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(
            BuildLogoutRequestXml(nameId, "_logout-unsigned", $"<samlp:SessionIndex>{SessionIndex}</samlp:SessionIndex>")));

    private static string SignLogoutRequest(X509Certificate2 certificate, string nameId, string sessionIndexXml)
    {
        var id = "_logout" + Guid.NewGuid().ToString("N");
        var xml = BuildLogoutRequestXml(nameId, id, sessionIndexXml);
        var signed = SignElement(xml, id, new SigningParameters(certificate));
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(signed));
    }

    private static string BuildLogoutRequestXml(string nameId, string id, string sessionIndexXml)
    {
        const string saml = "urn:oasis:names:tc:SAML:2.0:assertion";
        const string samlp = "urn:oasis:names:tc:SAML:2.0:protocol";
        var issueInstant = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        // Realistic IdP shape: a prefixed samlp:LogoutRequest root with samlp-prefixed and
        // assertion-default-namespace children, exercising exclusive-C14N prefix rendering.
        return $"""
            <samlp:LogoutRequest xmlns:samlp="{samlp}" xmlns="{saml}" ID="{id}" Version="2.0" IssueInstant="{issueInstant}" Destination="{Audience}/saml/slo">
              <Issuer>{Issuer}</Issuer>
              <NameID Format="urn:oasis:names:tc:SAML:2.0:nameid-format:persistent">{nameId}</NameID>
              {sessionIndexXml}
            </samlp:LogoutRequest>
            """;
    }

    private static string BuildResponseXml(
        string nameId,
        string email,
        string displayName,
        IReadOnlyList<string> roles,
        DateTimeOffset? notBefore,
        DateTimeOffset? notOnOrAfter,
        string? recipient = null,
        string? responseInResponseTo = null,
        string? confirmationInResponseTo = null,
        bool includeConditions = true,
        bool includeAudience = true,
        bool includeNotOnOrAfter = true,
        bool includeDestination = true)
        => BuildResponseXml(
            nameId,
            new (string, IReadOnlyList<string>)[]
            {
                ("email", new[] { email }),
                ("displayName", new[] { displayName }),
                ("Role", roles),
            },
            notBefore,
            notOnOrAfter,
            recipient,
            responseInResponseTo,
            confirmationInResponseTo,
            includeConditions,
            includeAudience,
            includeNotOnOrAfter,
            includeDestination);

    private static string BuildResponseXml(
        string nameId,
        IReadOnlyList<(string Name, IReadOnlyList<string> Values)> attributes,
        DateTimeOffset? notBefore,
        DateTimeOffset? notOnOrAfter,
        string? recipient = null,
        string? responseInResponseTo = null,
        string? confirmationInResponseTo = null,
        bool includeConditions = true,
        bool includeAudience = true,
        bool includeNotOnOrAfter = true,
        bool includeDestination = true)
    {
        const string saml = "urn:oasis:names:tc:SAML:2.0:assertion";
        const string samlp = "urn:oasis:names:tc:SAML:2.0:protocol";

        var now = DateTimeOffset.UtcNow;
        var nb = (notBefore ?? now.AddMinutes(-5)).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var noa = (notOnOrAfter ?? now.AddMinutes(5)).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var issueInstant = now.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var acs = recipient ?? AcsUrl;
        var destinationAttr = includeDestination ? $" Destination=\"{AcsUrl}\"" : string.Empty;
        var responseInResponseToAttr = responseInResponseTo is null ? string.Empty : $" InResponseTo=\"{responseInResponseTo}\"";
        var confirmationInResponseToAttr = confirmationInResponseTo is null
            ? string.Empty
            : $" InResponseTo=\"{confirmationInResponseTo}\"";
        var notOnOrAfterAttr = includeNotOnOrAfter ? $" NotOnOrAfter=\"{noa}\"" : string.Empty;
        var audienceXml = includeAudience
            ? $"<AudienceRestriction><Audience>{Audience}</Audience></AudienceRestriction>"
            : string.Empty;
        var conditionsXml = includeConditions
            ? $"""
                <Conditions NotBefore="{nb}"{notOnOrAfterAttr}>
                  {audienceXml}
                </Conditions>
                """
            : string.Empty;

        var attributesXml = new StringBuilder();
        foreach (var (name, values) in attributes)
        {
            attributesXml.Append(CultureInfo.InvariantCulture, $"<Attribute Name=\"{name}\">");
            foreach (var value in values)
            {
                attributesXml.Append(CultureInfo.InvariantCulture, $"<AttributeValue>{value}</AttributeValue>");
            }

            attributesXml.Append("</Attribute>");
        }

        return $"""
            <samlp:Response xmlns:samlp="{samlp}" xmlns="{saml}" ID="_resp1" Version="2.0" IssueInstant="{issueInstant}"{destinationAttr}{responseInResponseToAttr}>
              <Issuer>{Issuer}</Issuer>
              <samlp:Status><samlp:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success"/></samlp:Status>
              <Assertion ID="_assertion1" Version="2.0" IssueInstant="{issueInstant}">
                <Issuer>{Issuer}</Issuer>
                <Subject>
                  <NameID Format="urn:oasis:names:tc:SAML:2.0:nameid-format:persistent">{nameId}</NameID>
                  <SubjectConfirmation Method="urn:oasis:names:tc:SAML:2.0:cm:bearer">
                    <SubjectConfirmationData NotOnOrAfter="{noa}" Recipient="{acs}"{confirmationInResponseToAttr}/>
                  </SubjectConfirmation>
                </Subject>
                {conditionsXml}
                <AuthnStatement AuthnInstant="{issueInstant}" SessionIndex="{SessionIndex}">
                  <AuthnContext><AuthnContextClassRef>urn:oasis:names:tc:SAML:2.0:ac:classes:Password</AuthnContextClassRef></AuthnContext>
                </AuthnStatement>
                <AttributeStatement>
                  {attributesXml}
                </AttributeStatement>
              </Assertion>
            </samlp:Response>
            """;
    }

    internal static string SignAssertionForTest(string responseXml, X509Certificate2 certificate)
        => SignAssertion(responseXml, certificate);

    private static string SignAssertion(string responseXml, X509Certificate2 certificate)
        => SignElement(responseXml, "_assertion1", new SigningParameters(certificate));

    private sealed record SigningParameters(
        X509Certificate2 Certificate,
        string DigestMethod = SignedXml.XmlDsigSHA256Url,
        string SignatureMethod = SignedXml.XmlDsigRSASHA256Url);

    public static string CreateSignedResponseWithAlgorithms(
        X509Certificate2 certificate, string digestMethod, string signatureMethod)
    {
        var xml = BuildResponseXml("user@example.com", "user@example.com", "User", ["viewer"], null, null);
        var signed = SignElement(xml, "_assertion1", new SigningParameters(certificate, digestMethod, signatureMethod));
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(signed));
    }

    private static string SignElement(string xml, string referenceId, SigningParameters parameters)
    {
        var document = new XmlDocument { PreserveWhitespace = true };
        document.LoadXml(xml);

        var nsmgr = new XmlNamespaceManager(document.NameTable);
        nsmgr.AddNamespace("saml", "urn:oasis:names:tc:SAML:2.0:assertion");
        var element = (XmlElement)document.SelectSingleNode($"//*[@ID='{referenceId}']")!;
        // The replay store is shared across test hosts and remembers both the Assertion and the
        // Response ID, so every signed message and its enclosing Response need their own IDs.
        var uniqueId = referenceId + "-" + Guid.NewGuid().ToString("N");
        element.SetAttribute("ID", uniqueId);
        var root = document.DocumentElement!;
        if (!ReferenceEquals(root, element) && root.HasAttribute("ID"))
        {
            root.SetAttribute("ID", root.GetAttribute("ID") + "-" + Guid.NewGuid().ToString("N"));
        }

        using var rsa = parameters.Certificate.GetRSAPrivateKey()!;
        var signedXml = new SignedXml(element) { SigningKey = rsa };
        signedXml.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;
        signedXml.SignedInfo.SignatureMethod = parameters.SignatureMethod;

        var reference = new Reference("#" + uniqueId);
        reference.DigestMethod = parameters.DigestMethod;
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(new XmlDsigExcC14NTransform());
        signedXml.AddReference(reference);

        signedXml.ComputeSignature();
        var signatureElement = signedXml.GetXml();

        // Insert the signature as a direct child after the Issuer; the verifier locates it as a
        // direct child regardless of position.
        element.InsertAfter(signatureElement, element.SelectSingleNode("saml:Issuer", nsmgr));

        return document.OuterXml;
    }
}
