// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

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
            CreateDisplaySetProposal(),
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
    [InlineData("Imported data")]
    [InlineData("Straße")]
    public async Task EnrichDiffAsync_WhenServiceNameNeedsEscaping_GrantsThePathTheServerReceives(string serviceName)
    {
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        using var handler = new AuthenticatedLoopbackHandler(
            apiKeyStore, "{\"success\":true,\"data\":{\"description\":\"Before\"}}");
        await using var harness = CreateSessionLoopbackHarness(handler, apiKeyStore);

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateProposal("admin.metadata.service-discovery.set", new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["serviceName"] = serviceName,
                ["description"] = "After",
            }),
            DisplayStoredDiff,
            harness.Context);

        result.Should().Contain("\"description\": current \"Before\" -> new \"After\"");
        (await apiKeyStore.ListAsync(CancellationToken.None)).Should().ContainSingle().Which.Permissions.Should().Contain(
            AdminApiKeyPermission.CreateApprovedOperationGrant("GET", $"/api/v1/admin/services/{serviceName}/discovery"));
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
            CreateDisplaySetProposal(),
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
            CreateDisplaySetProposal(),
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
            CreateDisplaySetProposal(),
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
            CreateDisplaySetProposal(),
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
            CreateDisplaySetProposal(),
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
            CreateDisplaySetProposal(),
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
            CreateDisplaySetProposal(),
            DisplayStoredDiff,
            harness.Context);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await apiKeyStore.ListAsync(CancellationToken.None)).Should().ContainSingle().Which.RevokedAt.Should().NotBeNull();
    }

    [UnitTheory]
    [InlineData("https://tiles.example/1.png?key=c2VjcmV0")]
    [InlineData("Password = c2VjcmV0")]
    public async Task EnrichDiffAsync_CredentialInsideCurrentOrProposedText_IsReplaced(string description)
    {
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        var current = JsonSerializer.Serialize(new { success = true, data = new { description = $"Before. {description}" } });
        using var handler = new AuthenticatedLoopbackHandler(apiKeyStore, current);
        await using var harness = CreateSessionLoopbackHarness(handler, apiKeyStore);

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateDescriptionProposal($"After. {description}"),
            DisplayStoredDiff,
            harness.Context);

        var line = result.Should().ContainSingle(shown => shown.StartsWith("\"description\": ", StringComparison.Ordinal)).Which;
        line.Should().Contain("Before.").And.Contain("After.").And.Contain(CredentialText.Marker).And.NotContain("c2VjcmV0");
    }

    [UnitTest]
    public async Task EnrichDiffAsync_CredentialInsideProposedTextWhenReadFails_IsReplaced()
    {
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        using var handler = new AuthenticatedLoopbackHandler(apiKeyStore, null, HttpStatusCode.ServiceUnavailable);
        await using var harness = CreateSessionLoopbackHarness(handler, apiKeyStore);

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateDescriptionProposal("After. Password = c2VjcmV0"),
            DisplayStoredDiff,
            harness.Context);

        result.Should().Contain(AdminOperationChangeComparison.UnavailableHeader);
        result.Should().ContainSingle(line => line.Contains(CredentialText.Marker, StringComparison.Ordinal));
        result.Should().NotContain(line => line.Contains("c2VjcmV0", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task EnrichDiffAsync_InvisibleCharacterInCurrentText_IsWrittenAsItsCode()
    {
        var apiKeyStore = new InMemoryAdminApiKeyStore();
        using var handler = new AuthenticatedLoopbackHandler(
            apiKeyStore, JsonSerializer.Serialize(new { success = true, data = new { description = "a\u200Bb" } }));
        await using var harness = CreateSessionLoopbackHarness(handler, apiKeyStore);

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateDescriptionProposal("ab"), DisplayStoredDiff, harness.Context);

        result.Should().ContainSingle(line => line.Contains("a\\u200Bb", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task EnrichDiffAsync_WhenRevokingLoopbackKeyFails_StillShowsCurrentValues()
    {
        var store = Substitute.For<IAdminApiKeyStore>();
        var inner = new InMemoryAdminApiKeyStore();
        store.CreateAsync(
                Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<DateTimeOffset?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call => inner.CreateAsync(
                call.ArgAt<string>(0), call.ArgAt<IReadOnlyList<string>>(1), call.ArgAt<DateTimeOffset?>(2), call.ArgAt<string?>(3), call.ArgAt<CancellationToken>(4)));
        store.RevokeAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Key store unavailable"));
        using var handler = new AuthenticatedLoopbackHandler(inner, WrappedDisplaySettingsEnvelope);
        await using var harness = CreateSessionLoopbackHarness(handler, store);

        var result = await AdminOperationCurrentSettingsReader.EnrichDiffAsync(
            CreateDisplaySetProposal(), DisplayStoredDiff, harness.Context);

        result.Should().Contain("\"displayField\": current \"old_name\" -> new \"new_name\"");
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

    private static OperationProposal CreateDescriptionProposal(string description)
        => CreateProposal("admin.metadata.layer-discovery.set", new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["storageLayerId"] = "15",
            ["description"] = description,
        });

    private static OperationProposal CreateProposal(string operationId, Dictionary<string, string?> parameters)
    {
        var payload = new AdminApiOperationApprovalPayload { OperationId = operationId, Parameters = parameters };
        return CreateDisplaySetProposal() with
        {
            OperationId = payload.OperationId,
            Plan = new OperationProposalPlan
            {
                ExecutionPayload = JsonSerializer.Serialize(payload, AdminApiOperationApprovalJsonContext.Default.AdminApiOperationApprovalPayload),
            },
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
