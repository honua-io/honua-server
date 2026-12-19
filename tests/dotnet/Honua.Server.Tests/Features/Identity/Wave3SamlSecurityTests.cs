// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Identity.Saml;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Identity;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class Wave3SamlSecurityTests
{
    [IntegrationTest]
    [Endpoint("POST /saml/slo")]
    public async Task Slo_UnsignedSamlResponse_IsRejectedAndKeepsSession()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        await using var fixture = CreateSamlFixture(cert);
        await fixture.InitializeAsync();
        var sessionId = await SeedSamlSessionAsync(fixture, "csrf-victim@example.com");
        using var client = fixture.CreateClient(allowAutoRedirect: false);
        client.DefaultRequestHeaders.Add("Cookie", $"{AdminAuthSessionStore.AuthSessionCookieName}={sessionId}");
        using var content = new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = "forged" });

        using var response = await client.PostAsync("/saml/slo", content);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await using var scope = fixture.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<AdminAuthSessionStore>();
        Assert.NotNull(await sessions.GetAuthenticatedSessionAsync(sessionId, CancellationToken.None));
    }

    [UnitTest]
    public async Task Validate_ResponseIdCollidingWithLogoutId_DoesNotPoisonLogoutReplay()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var options = CreateSamlOptions(cert);
        var replay = new SamlAssertionReplayCache(new InMemoryTokenReplayStore());
        var validator = new SamlAssertionValidator(Options.Create(options), replay);
        var logoutValidator = new SamlLogoutRequestValidator(Options.Create(options), replay);
        var signedXml = Decode(SamlTestAssertions.CreateSignedResponse(
            cert, "user@example.com", "user@example.com", "User", ["viewer"]));
        var poisonedXml = ReplaceResponseId(signedXml, "logout:_victim-logout-1");
        var logoutXml = XElement.Parse(
            $"""<samlp:LogoutRequest xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol" ID="_victim-logout-1" IssueInstant="{DateTimeOffset.UtcNow:O}" Destination="{options.SingleLogoutServiceUrl}" />""");

        var validation = validator.Validate(poisonedXml);
        var claimed = await logoutValidator.TryClaimAsync(logoutXml, "session-a", CancellationToken.None);

        Assert.True(validation.Succeeded, validation.FailureReason);
        Assert.True(claimed);
    }

    [UnitTest]
    public void Validate_NonBearerSubjectConfirmationMethod_IsRejected()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        var options = CreateSamlOptions(cert);
        var validator = new SamlAssertionValidator(Options.Create(options));
        var hokXml = BuildSignedHolderOfKeyResponse(cert);

        var result = validator.Validate(hokXml);

        Assert.False(result.Succeeded);
        Assert.Contains("bearer", result.FailureReason, StringComparison.OrdinalIgnoreCase);
    }

    [IntegrationTest]
    [Endpoint("POST /saml/acs")]
    public async Task Acs_UncorrelatedSignedResponse_DoesNotConsumeAssertionReplayId()
    {
        using var cert = SamlTestAssertions.CreateSigningCertificate();
        await using var fixture = CreateSamlFixture(cert);
        await fixture.InitializeAsync();
        const string requestId = "_solicited-req-1";
        var samlResponse = SamlTestAssertions.CreateSignedResponse(
            cert,
            "user@example.com",
            "user@example.com",
            "User",
            ["viewer"],
            responseInResponseTo: requestId,
            confirmationInResponseTo: requestId);
        using var uncorrelatedClient = fixture.CreateClient(allowAutoRedirect: false);
        using var firstContent = new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = samlResponse });
        using var first = await uncorrelatedClient.PostAsync("/saml/acs", firstContent);
        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);

        var correlationCookie = IssueCorrelationCookie(fixture, requestId);
        using var correlatedClient = fixture.CreateClient(allowAutoRedirect: false);
        correlatedClient.DefaultRequestHeaders.Add("Cookie", correlationCookie);
        using var secondContent = new FormUrlEncodedContent(new Dictionary<string, string> { ["SAMLResponse"] = samlResponse });
        using var second = await correlatedClient.PostAsync("/saml/acs", secondContent);

        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);
    }

    private static WebAppFixture CreateSamlFixture(X509Certificate2 cert)
        => new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("Licensing:DevGrantEdition", "Enterprise");
                builder.UseSetting("Saml:Enabled", "true");
                builder.UseSetting("Saml:EntityId", SamlTestAssertions.Audience);
                builder.UseSetting("Saml:IdpEntityId", SamlTestAssertions.Issuer);
                builder.UseSetting("Saml:AssertionConsumerServiceUrl", SamlTestAssertions.AcsUrl);
                builder.UseSetting("Saml:SingleLogoutServiceUrl", SamlTestAssertions.Audience + "/saml/slo");
                builder.UseSetting("Saml:IdpSingleSignOnServiceUrl", "https://idp.example.com/sso");
                builder.UseSetting("Saml:IdpSigningCertificate", SamlTestAssertions.ToBase64Der(cert));
            });

    private static SamlAuthenticationOptions CreateSamlOptions(X509Certificate2 cert) => new()
    {
        Enabled = true,
        EntityId = SamlTestAssertions.Audience,
        IdpEntityId = SamlTestAssertions.Issuer,
        IdpSigningCertificate = SamlTestAssertions.ToBase64Der(cert),
        AssertionConsumerServiceUrl = SamlTestAssertions.AcsUrl,
        SingleLogoutServiceUrl = SamlTestAssertions.Audience + "/saml/slo",
    };

    private static async Task<string> SeedSamlSessionAsync(WebAppFixture fixture, string nameId)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<AdminAuthSessionStore>();
        return await store.CreateAuthenticatedSessionAsync(
            "saml", "opaque-token", idToken: null,
            [new AdminAuthSessionClaim { Type = ClaimTypes.NameIdentifier, Value = nameId }],
            DateTimeOffset.UtcNow.AddMinutes(10), CancellationToken.None);
    }

    private static string IssueCorrelationCookie(WebAppFixture fixture, string requestId)
    {
        using var scope = fixture.Services.CreateScope();
        var correlation = scope.ServiceProvider.GetRequiredService<SamlRequestCorrelation>();
        var http = new DefaultHttpContext();
        correlation.Issue(http, requestId);
        var setCookie = http.Response.Headers.SetCookie.Single()!;
        return setCookie.Split(';', 2)[0];
    }

    private static string ReplaceResponseId(string xml, string newId)
    {
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xml);
        doc.DocumentElement!.SetAttribute("ID", newId);
        return doc.OuterXml;
    }

    private static string BuildSignedHolderOfKeyResponse(X509Certificate2 cert)
    {
        var now = DateTimeOffset.UtcNow;
        var issue = now.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        var nb = now.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        var noa = now.AddMinutes(5).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        var xml = $"""
            <samlp:Response xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol" xmlns="urn:oasis:names:tc:SAML:2.0:assertion" ID="_hok-resp-1" Version="2.0" IssueInstant="{issue}" Destination="{SamlTestAssertions.AcsUrl}">
              <Issuer>{SamlTestAssertions.Issuer}</Issuer>
              <samlp:Status><samlp:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success"/></samlp:Status>
              <Assertion ID="_hok-assert-1" Version="2.0" IssueInstant="{issue}">
                <Issuer>{SamlTestAssertions.Issuer}</Issuer>
                <Subject>
                  <NameID>user@example.com</NameID>
                  <SubjectConfirmation Method="urn:oasis:names:tc:SAML:2.0:cm:holder-of-key">
                    <SubjectConfirmationData NotOnOrAfter="{noa}" Recipient="{SamlTestAssertions.AcsUrl}"/>
                  </SubjectConfirmation>
                </Subject>
                <Conditions NotBefore="{nb}" NotOnOrAfter="{noa}">
                  <AudienceRestriction><Audience>{SamlTestAssertions.Audience}</Audience></AudienceRestriction>
                </Conditions>
              </Assertion>
            </samlp:Response>
            """;
        return SignAssertionElement(xml, cert);
    }

    private static string SignAssertionElement(string xml, X509Certificate2 cert)
    {
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xml);
        var nsmgr = new XmlNamespaceManager(doc.NameTable);
        nsmgr.AddNamespace("saml", "urn:oasis:names:tc:SAML:2.0:assertion");
        var assertion = (XmlElement)doc.SelectSingleNode("//*[@ID='_hok-assert-1']")!;
        using var rsa = cert.GetRSAPrivateKey()!;
        var signed = new SignedXml(assertion) { SigningKey = rsa };
        signed.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;
        signed.SignedInfo.SignatureMethod = SignedXml.XmlDsigRSASHA256Url;
        var reference = new Reference("#_hok-assert-1") { DigestMethod = SignedXml.XmlDsigSHA256Url };
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(new XmlDsigExcC14NTransform());
        signed.AddReference(reference);
        signed.ComputeSignature();
        assertion.InsertAfter(signed.GetXml(), assertion.SelectSingleNode("saml:Issuer", nsmgr));
        return doc.OuterXml;
    }

    private static string Decode(string base64) => Encoding.UTF8.GetString(Convert.FromBase64String(base64));
}
