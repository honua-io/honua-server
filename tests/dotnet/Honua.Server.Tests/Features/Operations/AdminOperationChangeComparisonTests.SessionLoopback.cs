// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed partial class AdminOperationChangeComparisonTests
{
    private const string WrappedDisplaySettingsEnvelope =
        "{\"success\":true,\"data\":{\"displayField\":\"old_name\"},\"message\":null,\"timestamp\":\"2026-12-30T00:00:00Z\"}";

    private static readonly string[] DisplayStoredDiff =
        ["Mode: execute", "Target operation: PUT /api/v1/admin/metadata/layers/15/display", "\"displayField\": \"new_name\""];

    [UnitTest]
    public async Task EnrichDiffAsync_WithBrowserSessionCookieOnly_UnwrapsApiResponseEnvelopeAndShowsCurrentValues()
    {
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        using var handler = new AuthenticatedLoopbackHandler(apiKeyStore, WrappedDisplaySettingsEnvelope);
        await using var harness = CreateSessionLoopbackHarness(handler, apiKeyStore);

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateSessionDisplaySetProposal(),
            DisplayStoredDiff,
            harness.Context);

        result.Should().Contain("\"displayField\": current \"old_name\" -> new \"new_name\"");
        var keys = await apiKeyStore.ListAsync(CancellationToken.None);
        keys.Should().ContainSingle();
        keys[0].Permissions.Should().Contain(
            AdminApiKeyPermission.CreateApprovedOperationGrant("GET", "/api/v1/admin/metadata/layers/15/display"));
        keys[0].RevokedAt.Should().NotBeNull();
    }

    [UnitTheory]
    [InlineData("{\"success\":false,\"data\":null,\"message\":\"failed\",\"timestamp\":\"2026-12-30T00:00:00Z\"}")]
    [InlineData("{\"success\":true,\"data\":null,\"message\":null,\"timestamp\":\"2026-12-30T00:00:00Z\"}")]
    [InlineData("{\"success\":true,\"data\":\"not-an-object\"}")]
    [InlineData("{\"success\":true,\"message\":\"missing data\"}")]
    public async Task EnrichDiffAsync_WithUnsuccessfulOrNonObjectEnvelope_SurfacesUnavailableIndicator(string responseJson)
    {
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        using var handler = new AuthenticatedLoopbackHandler(apiKeyStore, responseJson);
        await using var harness = CreateSessionLoopbackHarness(handler, apiKeyStore);

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateSessionDisplaySetProposal(),
            DisplayStoredDiff,
            harness.Context);

        result.Should().Contain(AdminOperationChangeComparison.UnavailableHeader);
        result.Should().Contain("\"displayField\": current unavailable -> new \"new_name\"");
        result.Should().NotContain(line => line.Contains("current (none)", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task EnrichDiffAsync_WhenCurrentSettingsReadFails_SurfacesUnavailableIndicator()
    {
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        using var handler = new AuthenticatedLoopbackHandler(apiKeyStore, null, HttpStatusCode.ServiceUnavailable);
        await using var harness = CreateSessionLoopbackHarness(handler, apiKeyStore);

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateSessionDisplaySetProposal(),
            DisplayStoredDiff,
            harness.Context);

        result.Should().Contain(AdminOperationChangeComparison.UnavailableHeader);
        result.Should().Contain("\"displayField\": current unavailable -> new \"new_name\"");
        var keys = await apiKeyStore.ListAsync(CancellationToken.None);
        keys.Should().ContainSingle().Which.RevokedAt.Should().NotBeNull();
    }

    [UnitTheory]
    [InlineData("X-Honua-Token", "explicit-token", null)]
    [InlineData(null, null, "?key=explicit-query-key")]
    public async Task EnrichDiffAsync_WithExplicitCredentialAlongsideSessionCookie_DoesNotMintLoopbackKey(
        string? headerName,
        string? headerValue,
        string? queryString)
    {
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        using var handler = new AuthenticatedLoopbackHandler(apiKeyStore, WrappedDisplaySettingsEnvelope);
        await using var harness = CreateSessionLoopbackHarness(handler, apiKeyStore);
        if (headerName is not null && headerValue is not null)
        {
            harness.Context.Request.Headers[headerName] = headerValue;
        }

        if (queryString is not null)
        {
            harness.Context.Request.QueryString = new QueryString(queryString);
        }

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateSessionDisplaySetProposal(),
            DisplayStoredDiff,
            harness.Context);

        result.Should().Contain(AdminOperationChangeComparison.UnavailableHeader);
        (await apiKeyStore.ListAsync(CancellationToken.None)).Should().BeEmpty();
    }

    [UnitTest]
    public async Task EnrichDiffAsync_WhenCallerLacksTargetGetAuthority_DoesNotMintAndShowsUnavailable()
    {
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        using var handler = new AuthenticatedLoopbackHandler(apiKeyStore, WrappedDisplaySettingsEnvelope);
        var unauthorizedPrincipal = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.Role, "viewer")], "session"));
        await using var harness = CreateSessionLoopbackHarness(handler, apiKeyStore, unauthorizedPrincipal);

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateSessionDisplaySetProposal(),
            DisplayStoredDiff,
            harness.Context);

        result.Should().Contain(AdminOperationChangeComparison.UnavailableHeader);
        (await apiKeyStore.ListAsync(CancellationToken.None)).Should().BeEmpty();
        handler.CallCount.Should().Be(0);
    }

    [UnitTest]
    public async Task EnrichDiffAsync_WhenMintingLoopbackKeyFails_SurfacesUnavailableWithoutThrowing()
    {
        var failingStore = Substitute.For<IAdminApiKeyStore>();
        failingStore.CreateAsync(
                Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<DateTimeOffset?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<AdminApiKeyCreateResult>>(_ => throw new InvalidOperationException("Key store unavailable"));
        using var handler = new AuthenticatedLoopbackHandler(failingStore, WrappedDisplaySettingsEnvelope);
        await using var harness = CreateSessionLoopbackHarness(handler, failingStore);

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateSessionDisplaySetProposal(),
            DisplayStoredDiff,
            harness.Context);

        result.Should().Contain(AdminOperationChangeComparison.UnavailableHeader);
        handler.CallCount.Should().Be(0);
    }

    [UnitTest]
    public async Task EnrichDiffAsync_WhenLoopbackClientTimesOut_SurfacesUnavailableIndicator()
    {
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        using var handler = new ThrowingLoopbackHandler(() => new TaskCanceledException("Simulated timeout"));
        await using var harness = CreateSessionLoopbackHarness(handler, apiKeyStore);

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateSessionDisplaySetProposal(),
            DisplayStoredDiff,
            harness.Context);

        result.Should().Contain(AdminOperationChangeComparison.UnavailableHeader);
        (await apiKeyStore.ListAsync(CancellationToken.None)).Should().ContainSingle().Which.RevokedAt.Should().NotBeNull();
    }

    [UnitTest]
    public async Task EnrichDiffAsync_WhenCallerCancels_PropagatesCancellation()
    {
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        using var cts = new CancellationTokenSource();
        using var handler = new ThrowingLoopbackHandler(() =>
        {
            cts.Cancel();
            return new TaskCanceledException("Caller cancelled", null, cts.Token);
        });
        await using var harness = CreateSessionLoopbackHarness(handler, apiKeyStore);
        harness.Context.RequestAborted = cts.Token;

        var act = () => AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateSessionDisplaySetProposal(),
            DisplayStoredDiff,
            harness.Context);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await apiKeyStore.ListAsync(CancellationToken.None)).Should().ContainSingle().Which.RevokedAt.Should().NotBeNull();
    }

    private static SessionLoopbackHarness CreateSessionLoopbackHarness(
        HttpMessageHandler handler,
        IAdminApiKeyStore apiKeyStore,
        ClaimsPrincipal? principal = null)
    {
        var httpClient = new HttpClient(handler);
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(AdminApiOperationExecutor.HttpClientName).Returns(httpClient);
        var services = new ServiceCollection()
            .AddSingleton(httpClientFactory)
            .AddSingleton(apiKeyStore)
            .AddSingleton(TimeProvider.System)
            .BuildServiceProvider();
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = principal ?? CreateAdminSessionPrincipal(),
        };
        context.Connection.LocalPort = 5000;
        context.Request.Host = new HostString("localhost", 5000);
        context.Request.Headers.Cookie = $"{AdminAuthSessionStore.AuthSessionCookieName}=browser-session-token";
        return new SessionLoopbackHarness(httpClient, services, context);
    }

    private static ClaimsPrincipal CreateAdminSessionPrincipal()
        => new(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "human-approver"), new Claim(ClaimTypes.Role, "admin")],
            "session"));

    private static OperationProposal CreateSessionDisplaySetProposal()
    {
        var payload = new AdminApiOperationApprovalPayload
        {
            OperationId = "admin.layer.display.set",
            Parameters = new Dictionary<string, string?>(StringComparer.Ordinal) { ["storageLayerId"] = "15", ["displayField"] = "new_name" },
        };
        var now = DateTimeOffset.UtcNow;
        return new OperationProposal
        {
            ProposalId = "prop-session-1",
            OperationId = "admin.layer.display.set",
            Kind = OperationClass.AdminConfigChange,
            Status = OperationProposalStatus.AwaitingApproval,
            Plan = new OperationProposalPlan
            {
                ExecutionPayload = JsonSerializer.Serialize(payload, AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload),
            },
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    private sealed class SessionLoopbackHarness(HttpClient client, ServiceProvider services, DefaultHttpContext context) : IAsyncDisposable
    {
        public DefaultHttpContext Context { get; } = context;

        public ValueTask DisposeAsync()
        {
            client.Dispose();
            return services.DisposeAsync();
        }
    }

    private sealed class AuthenticatedLoopbackHandler(IAdminApiKeyStore apiKeyStore, string? responseJson, HttpStatusCode? forcedStatus = null) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            if (forcedStatus.HasValue) return new HttpResponseMessage(forcedStatus.Value);
            if (!request.Headers.TryGetValues("X-API-Key", out var keys)
                || keys.FirstOrDefault() is not { Length: > 0 } key
                || await apiKeyStore.ValidateAsync(key, cancellationToken).ConfigureAwait(false) is null)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson ?? "{}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class ThrowingLoopbackHandler(Func<Exception> exceptionFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(exceptionFactory());
    }
}
