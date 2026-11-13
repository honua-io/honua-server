// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Security;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Honua.TestKit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

internal sealed class HumanApprovalHttpClient(HttpClient client, string actorId) : IDisposable
{
    public HttpClient Client { get; } = client;
    public string ActorId { get; } = actorId;

    public static WebAppFixture Configure(
        WebAppFixture fixture, AdminAuthEndpointsTests.StubHttpClientFactory provider) =>
        AdminAuthEndpointsTests.ConfigureGenericOidcFixture(fixture, provider)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("Security:DisableHttpsRedirection", "true");
                if (string.IsNullOrWhiteSpace(builder.GetSetting("Public:BaseUrl")))
                    builder.UseSetting("Public:BaseUrl", "http://localhost");
            })
            .ConfigureServices(services =>
            {
                services.AddSingleton<ApprovalTlsEndpoint>();
                services.AddOptions<KestrelServerOptions>().Configure<ApprovalTlsEndpoint>((options, endpoint) =>
                    options.ConfigureHttpsDefaults(https => https.ServerCertificate = endpoint.Certificate));
                services.AddSingleton<IStartupFilter, IsolatedApprovalClientAddress>();
                services.RemoveAll<IHttpClientFactory>();
                services.AddHttpClient(AdminAuthEndpoints.AdminAuthHttpClient)
                    .ConfigurePrimaryHttpMessageHandler(provider.CreateMessageHandler);
                services.AddHttpClient(AdminApiOperationExecutor.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(serviceProvider =>
                        CreatePinnedHandler(serviceProvider.GetRequiredService<ApprovalTlsEndpoint>()));
            });

    public static async Task<HumanApprovalHttpClient> AuthenticateAsync(
        WebAppFixture fixture, AdminAuthEndpointsTests.StubHttpClientFactory provider, string subject = "human-approver", string? tenantId = null)
    {
        provider.IdTokenOverride = AdminAuthEndpointsTests.CreateIdTokenForSubject(subject, subject, ["admin"], tenantId);
        var client = CreateApprovalClient(fixture);
        try
        {
            using var authorize = await client.PostAsJsonAsync("/api/v1/admin/auth/providers/oidc/authorize-url", new { });
            authorize.StatusCode.Should().Be(HttpStatusCode.OK);
            var authorization = await authorize.Content.ReadFromJsonAsync(AdminAuthJsonContext.Default.AdminAuthAuthorizeUrlResponse);
            var state = QueryHelpers.ParseQuery(new Uri(authorization!.AuthorizeUrl).Query)["state"].ToString();
            using var token = await client.PostAsJsonAsync("/api/v1/admin/auth/providers/oidc/token", new
            {
                grantType = "authorization_code",
                code = "authorization-code",
                state,
            });
            token.StatusCode.Should().Be(HttpStatusCode.NoContent);
            using var sessionResponse = await client.GetAsync("/api/v1/admin/auth/session");
            sessionResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            var session = await sessionResponse.Content.ReadFromJsonAsync(AdminAuthJsonContext.Default.AdminAuthSessionResponse);
            session!.IsAuthenticated.Should().BeTrue();
            var principal = new ClaimsPrincipal(new ClaimsIdentity(session.Claims.Select(
                claim => new Claim(claim.Type, claim.Value)), OidcAuthenticationExtensions.AdminSessionScheme));
            var actor = CanonicalSecurityActor.Resolve(principal);
            actor.Should().NotBeNull();
            using var csrfResponse = await client.GetAsync("/api/v1/admin/auth/csrf");
            csrfResponse.EnsureSuccessStatusCode();
            using var csrf = JsonDocument.Parse(await csrfResponse.Content.ReadAsStringAsync());
            client.DefaultRequestHeaders.Add("X-Honua-CSRF", csrf.RootElement.GetProperty("requestToken").GetString());
            return new HumanApprovalHttpClient(client, actor!.ActorId);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static HttpClient CreateApprovalClient(WebAppFixture fixture)
    {
        var template = fixture.CreateClient();
        var server = fixture.Services.GetRequiredService<IServer>();
        if (server is TestServer)
        {
            template.BaseAddress = new UriBuilder(template.BaseAddress!) { Scheme = "https", Port = -1 }.Uri;
            return template;
        }

        using (template)
        {
            var endpoint = fixture.Services.GetRequiredService<ApprovalTlsEndpoint>();
            var handler = CreatePinnedHandler(endpoint);
            var client = new HttpClient(handler)
            {
                BaseAddress = new Uri(server.Features.Get<IServerAddressesFeature>()!.Addresses
                    .Single(address => address.StartsWith("https://", StringComparison.Ordinal))),
                Timeout = template.Timeout,
            };
            foreach (var header in template.DefaultRequestHeaders)
                client.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
            return client;
        }
    }

    private static HttpClientHandler CreatePinnedHandler(ApprovalTlsEndpoint endpoint) => new()
    {
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (_, certificate, _, errors) => certificate is not null
            && certificate.RawData.AsSpan().SequenceEqual(endpoint.Certificate.RawData)
            && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None,
    };

    public async Task<OperationHumanApprovalReview> OpenReviewAsync(string proposalId)
    {
        using var response = await Client.GetAsync($"/api/v1/admin/proposals/{proposalId}/approval-review");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var snapshot = await response.Content.ReadFromJsonAsync(ProposalHumanReviewJsonContext.Default.ProposalHumanReviewResponse);
        snapshot!.Proposal.Version.Should().Be(snapshot.Review.ProposalVersion);
        snapshot.Proposal.PlanHash.Should().Be(snapshot.Review.PlanHash);
        return snapshot.Review;
    }

    public async Task<HttpResponseMessage> ApproveAsync(string proposalId) =>
        await SubmitReviewAsync(proposalId, await OpenReviewAsync(proposalId));

    public async Task<HttpResponseMessage> ApproveGateAsync(string workflowId, string gate)
        => await SubmitGateReviewAsync(workflowId, gate, await OpenGateReviewAsync(workflowId, gate));

    public async Task<CoordinatedReleaseHumanReviewResponse> OpenGateReviewAsync(string workflowId, string gate)
    {
        using var response = await Client.GetAsync(
            $"/api/v1/admin/metadata/coordinated-releases/operations/{workflowId}/approval-review/{gate}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var snapshot = await response.Content.ReadFromJsonAsync(
            CoordinatedReleaseJsonContext.Default.CoordinatedReleaseHumanReviewResponse);
        snapshot!.Review.WorkflowId.Should().Be(workflowId);
        return snapshot;
    }

    public async Task<HttpResponseMessage> SubmitGateReviewAsync(
        string workflowId, string gate, CoordinatedReleaseHumanReviewResponse snapshot)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/api/v1/admin/metadata/coordinated-releases/operations/{workflowId}/approve/{gate}");
        request.Headers.Add(OperationHumanApprovalAuthority.CapabilityHeader, snapshot.Review.Capability);
        return await Client.SendAsync(request);
    }

    public async Task<HttpResponseMessage> SubmitReviewAsync(
        string proposalId, OperationHumanApprovalReview review, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/admin/proposals/{proposalId}/approve");
        request.Headers.Add(OperationHumanApprovalAuthority.CapabilityHeader, review.Capability);
        return await Client.SendAsync(request, cancellationToken);
    }

    public void Dispose() => Client.Dispose();
    private sealed class IsolatedApprovalClientAddress : IStartupFilter
    {
        private readonly IPAddress _address = new(Guid.NewGuid().ToByteArray());

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => application =>
        {
            var server = application.ApplicationServices.GetRequiredService<IServer>();
            if (server is not TestServer)
            {
                var addresses = server.Features.Get<IServerAddressesFeature>()!.Addresses;
                var httpAddresses = addresses.ToArray();
                addresses.Clear();
                addresses.Add("https://127.0.0.1:0");
                foreach (var address in httpAddresses)
                    addresses.Add(address);
            }
            application.Use((HttpContext context, RequestDelegate continueRequest) =>
            {
                context.Connection.RemoteIpAddress = _address;
                return continueRequest(context);
            });
            next(application);
        };
    }

    private sealed class ApprovalTlsEndpoint : IDisposable
    {
        public X509Certificate2 Certificate { get; } = CreateCertificate();

        private static X509Certificate2 CreateCertificate()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        }

        public void Dispose() => Certificate.Dispose();
    }

}
