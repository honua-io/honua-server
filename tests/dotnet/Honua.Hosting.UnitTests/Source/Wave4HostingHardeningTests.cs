// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.Metrics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Edit.Receipts;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Events.Outbox;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.SharedCaching;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;

namespace Honua.Hosting.UnitTests;

public sealed class Wave4HostingHardeningTests
{
    private const string SymmetricTestKey = "Wave4TestSymmetricSigningKeyWithSufficientEntropy!";
    private const string TestIssuer = "https://idp.example.test";
    private const string TestAudience = "honua-test-client";

    [UnitTest]
    public void OidcTokenValidationParametersFactory_SetsAlgorithmAllowlistForSymmetricAndAsymmetricModes()
    {
        var asymmetric = OidcTokenValidationParametersFactory.Build(new OidcAuthenticationOptions());
        asymmetric.Parameters.ValidAlgorithms.Should().Contain(SecurityAlgorithms.RsaSha256);
        asymmetric.Parameters.ValidAlgorithms.Should().NotContain(SecurityAlgorithms.HmacSha256);

        var symmetric = OidcTokenValidationParametersFactory.Build(new OidcAuthenticationOptions
        {
            TokenValidation = new TokenValidationOptions { SymmetricSigningKey = SymmetricTestKey },
        });
        symmetric.Parameters.ValidAlgorithms.Should().Contain(SecurityAlgorithms.HmacSha256);
        symmetric.Parameters.ValidAlgorithms.Should().NotContain(SecurityAlgorithms.RsaSha256);
    }

    [UnitTest]
    public async Task OidcPortalCredentialVerifier_SymmetricSigningKey_PreservesAmrClaimForHumanSessionEvidence()
    {
        var verifier = CreateSymmetricVerifier();
        var token = CreateSymmetricJwt([new Claim("sub", "human-1"), new Claim("amr", "mfa")]);

        var verified = await verifier.VerifyAsync(string.Empty, token, CancellationToken.None);

        verified.Should().NotBeNull();
        verified!.Source.Should().NotBeNull();
        verified.Source!.HasVerifiedPersonalSubject.Should().BeTrue();
    }

    [UnitTest]
    public async Task BoundedHttpDocumentRetriever_EnforcesHttpsAndSizeLimit()
    {
        var oversized = new string('a', OidcBackchannelHttpHandler.MaxMetadataDocumentBytes + 1);
        using var client = new HttpClient(new StubMessageHandler(oversized));
        var retriever = new MultiAuthorityConfigurationManager.BoundedHttpDocumentRetriever(client)
        {
            RequireHttps = true,
        };

        var httpAct = () => retriever.GetDocumentAsync("http://idp.example.test/.well-known/openid-configuration", CancellationToken.None);
        await httpAct.Should().ThrowAsync<ArgumentException>();

        var sizeAct = () => retriever.GetDocumentAsync("https://idp.example.test/.well-known/openid-configuration", CancellationToken.None);
        await sizeAct.Should().ThrowAsync<InvalidOperationException>();
    }

    [UnitTest]
    public async Task BoundedHttpDocumentRetriever_WithinLimit_ReturnsDocument()
    {
        const string payload = """{"issuer":"https://idp.example.test"}""";
        using var client = new HttpClient(new StubMessageHandler(payload));
        var retriever = new MultiAuthorityConfigurationManager.BoundedHttpDocumentRetriever(client);

        var body = await retriever.GetDocumentAsync("https://idp.example.test/.well-known/openid-configuration", CancellationToken.None);

        body.Should().Be(payload);
    }

    [UnitTest]
    public async Task InMemoryPortalItemSharingStore_ConcurrentUnshares_PreserveBothRevocations()
    {
        var store = new InMemoryPortalItemSharingStore();
        await store.ShareAsync("item-1", "owner", new PortalItemShareRequest(false, false, ["g1", "g2", "g3"]), CancellationToken.None);

        await Task.WhenAll(
            store.UnshareAsync("item-1", new PortalItemShareRequest(false, false, ["g1"]), CancellationToken.None),
            store.UnshareAsync("item-1", new PortalItemShareRequest(false, false, ["g2"]), CancellationToken.None));

        var state = await store.GetAsync("item-1", CancellationToken.None);
        state.GroupIds.Should().Equal("g3");
    }

    [UnitTest]
    public async Task InMemoryPortalGroupStore_AddUsersAfterDelete_DoesNotResurrectGroup()
    {
        var store = new InMemoryPortalGroupStore();
        var created = await store.CreateAsync(new PortalGroupRegistration("Team", null, PortalGroupAccess.Private, []), "owner", CancellationToken.None);

        await store.DeleteAsync(created.Id, CancellationToken.None);
        var mutated = await store.AddUsersAsync(created.Id, ["alice"], CancellationToken.None);

        mutated.Should().BeNull();
        (await store.GetAsync(created.Id, CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    public void HotTileTracker_RecordHttpRequest_AllowlistsOnlySafeTileQueryParameters()
    {
        var tracker = new HotTileTracker();
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/tiles/1/2/3/4.mvt";
        context.Request.QueryString = new QueryString("?where=1%3D1&style=dark&cb=999&f=mvt&other=ignored");
        context.Response.StatusCode = StatusCodes.Status200OK;
        SharedCacheResponse.UseClass(context, ResponseCacheClass.Tile);

        tracker.RecordHttpRequest(context);

        var tile = tracker.GetSnapshot(10).TopTiles.Should().ContainSingle().Subject;
        tile.PathAndQuery.Should().Be("/tiles/1/2/3/4.mvt?f=mvt&style=dark");
    }

    [UnitTheory]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://localhost:8080")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://10.0.0.5")]
    [InlineData("http://[::1]:8080")]
    [InlineData("https://user:pass@tiles.example.test")]
    [InlineData("https://tiles.example.test?debug=1")]
    [InlineData("https://tiles.example.test#frag")]
    public void SharedCacheWarmingOptions_ResolveBaseUri_RejectsUnsafeTargets(string rawUrl)
    {
        var options = new SharedCacheWarmingOptions { WarmBaseUrl = rawUrl };

        options.ResolveBaseUri().Should().BeNull();
    }

    [UnitTest]
    public void SharedCacheWarmingOptions_ResolveBaseUri_AcceptsPublicOrigin()
    {
        var options = new SharedCacheWarmingOptions { WarmBaseUrl = "https://tiles.example.test" };

        options.ResolveBaseUri().Should().NotBeNull();
    }

    [UnitTest]
    public async Task InMemorySecurityStores_EnforceCapacityBound()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var tokenStore = InMemorySecurityTokenStore.CreateWithCapacity(clock, maxEntries: 3);
        var replayStore = InMemoryTokenReplayStore.CreateWithCapacity(clock, maxEntries: 3);
        var idempotencyStore = InMemoryIdempotencyReservationStore.CreateWithCapacity(clock, maxEntries: 3);

        for (var i = 0; i < 6; i++)
        {
            await tokenStore.StoreAsync(new SecurityTokenKey(SecurityTokenKind.PortalToken, $"tok-{i}"), new byte[] { 1 }, TimeSpan.FromMinutes(i + 1), CancellationToken.None);
            await replayStore.TryRegisterAsync(new TokenReplayRegistrationRequest($"rep-{i}", "m", TimeSpan.FromMinutes(i + 1)), CancellationToken.None);
            await idempotencyStore.TryReserveAsync($"idem-{i}", TimeSpan.FromMinutes(i + 1), CancellationToken.None);
        }

        tokenStore.Count.Should().Be(3);
        replayStore.Count.Should().Be(3);
        idempotencyStore.Count.Should().Be(3);
    }

    [UnitTest]
    public async Task InMemoryIdempotencyReservationStore_ExtendAsync_RejectsExpiredReservation()
    {
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new InMemoryIdempotencyReservationStore(clock);
        var reservation = await store.TryReserveAsync("scope-1", TimeSpan.FromMinutes(1), CancellationToken.None);
        reservation.Should().NotBeNull();

        clock.Advance(TimeSpan.FromMinutes(2));

        var extended = await store.ExtendAsync(reservation!.Value, TimeSpan.FromMinutes(5), CancellationToken.None);
        extended.Should().BeFalse();
        store.Count.Should().Be(0);
    }

    [UnitTheory]
    [InlineData("nats://broker.example.test:4222")]
    [InlineData("tls://a.example.test:4222,nats://b.example.test:4222")]
    public void NatsFeatureChangeEventSinkOptionsValidator_WithCredentials_RejectsCleartextUrls(string url)
        => ValidateNatsWithToken(url).Failed.Should().BeTrue();

    [UnitTheory]
    [InlineData("tls://broker.example.test:4222")]
    [InlineData("wss://broker.example.test:443")]
    public void NatsFeatureChangeEventSinkOptionsValidator_WithCredentials_AllowsTlsUrls(string url)
        => ValidateNatsWithToken(url).Failed.Should().BeFalse();

    private static ValidateOptionsResult ValidateNatsWithToken(string url)
        => new NatsFeatureChangeEventSinkOptionsValidator().Validate(
            null,
            new NatsFeatureChangeEventSinkOptions { Enabled = true, Url = url, Subject = "feature-changes", Token = "secret-token" });

    [UnitTheory]
    [InlineData("api.example.com:8443", "api.example.com")]
    [InlineData("*.example.com:8443", "sub.example.com")]
    public async Task HostValidationMiddleware_NormalizesPorts_AllowsMatchingHosts(string allowedEntry, string requestHost)
        => (await InvokeHostValidationAsync(allowedEntry, requestHost)).Should().BeTrue();

    [UnitTheory]
    [InlineData("api.example.com:8443", "attacker.example")]
    [InlineData("*.example.com:8443", "example.com")]
    [InlineData("*.example.com:8443", "evil-example.com")]
    public async Task HostValidationMiddleware_NormalizesPorts_RejectsNonMatchingHosts(string allowedEntry, string requestHost)
        => (await InvokeHostValidationAsync(allowedEntry, requestHost)).Should().BeFalse();

    private static async Task<bool> InvokeHostValidationAsync(string allowedEntry, string requestHost)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HostValidation:Enabled"] = "true",
                ["HostValidation:AllowedHosts:0"] = allowedEntry,
            })
            .Build();
        var env = new StubHostEnvironment("Production");
        var nextCalled = false;
        var middleware = new HostValidationMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            config,
            env,
            NullLogger<HostValidationMiddleware>.Instance);
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Host = new HostString(requestHost);
        context.Request.Path = "/ogc/features";

        await middleware.InvokeAsync(context);
        return nextCalled;
    }

    [UnitTest]
    public void GeometryService_ConvertGeoJsonToWkb_StructurallyInvalidGeoJson_ThrowsArgumentException()
    {
        var service = new GeometryService(Options.Create(new LimitsOptions()));

        var act = () => service.ConvertGeoJsonToWkb("""{"type":"Point","coordinates":"bad"}""");

        act.Should().Throw<ArgumentException>().WithMessage("Invalid GeoJSON format*");
    }

    [UnitTest]
    public async Task OutboxDispatcherBackgroundService_ConcurrentHealthReads_RemainConsistentWithoutTearing()
    {
        var dispatcher = CreateOutboxDispatcher();
        using var cts = new CancellationTokenSource();
        var writer = Task.Run(async () =>
        {
            for (var i = 0; i < 100; i++)
            {
                await dispatcher.ExecuteOnceAsync(CancellationToken.None);
            }
            await cts.CancelAsync();
        });
        var reader = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                dispatcher.LastClaimPollSuccessAt?.Year.Should().BeGreaterThanOrEqualTo(2020);
                _ = dispatcher.IsStoragePollFailing;
                _ = dispatcher.LastSuccessfulPollAt;
                _ = dispatcher.LastStorageFailureAt;
            }
        });

        await Task.WhenAll(writer, reader);
    }

    private static OutboxDispatcherBackgroundService CreateOutboxDispatcher()
    {
        var repository = Substitute.For<IFeatureChangeOutboxRepository>();
        var backlog = new OutboxBacklogMetrics { PendingCount = 1, DeadLetteredCount = 0, OldestPendingAgeSeconds = 2 };
        repository.ClaimPendingAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<FeatureChangeOutboxEntry>());
        repository.RecoverExpiredClaimsAsync(Arg.Any<CancellationToken>()).Returns(0);
        repository.GetBacklogMetricsAsync(Arg.Any<CancellationToken>()).Returns(backlog);

        var services = new ServiceCollection()
            .AddSingleton(repository)
            .AddSingleton(Substitute.For<IFeatureChangeEventPublisher>())
            .BuildServiceProvider();
        var capability = Substitute.For<IOutboxCapabilityProvider>();
        capability.SupportsTransactionalOutbox.Returns(true);
        var meterFactory = Substitute.For<IMeterFactory>();
        meterFactory.Create(Arg.Any<MeterOptions>()).Returns(_ => new Meter("outbox-test"));

        return new OutboxDispatcherBackgroundService(
            services,
            capability,
            Options.Create(new OutboxDispatcherOptions { RecoveryIntervalSeconds = 0 }),
            new OutboxMetrics(meterFactory),
            NullLogger<OutboxDispatcherBackgroundService>.Instance);
    }

    private static OidcPortalCredentialVerifier CreateSymmetricVerifier()
    {
        var options = Options.Create(new OidcAuthenticationOptions
        {
            Enabled = true,
            RequireHttps = false,
            Generic = new GenericOidcProviderOptions { Enabled = true, Authority = TestIssuer, ClientId = TestAudience },
            TokenValidation = new TokenValidationOptions
            {
                SymmetricSigningKey = SymmetricTestKey,
                ValidIssuers = [TestIssuer],
                ValidAudiences = [TestAudience],
            },
        });
        var services = new ServiceCollection()
            .AddSingleton<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Enterprise))
            .BuildServiceProvider();
        var transformation = new OidcClaimsTransformation(options, NullLogger<OidcClaimsTransformation>.Instance, services);
        return new OidcPortalCredentialVerifier(
            options,
            transformation,
            new OidcConfigurationManagerCache(),
            NullLogger<OidcPortalCredentialVerifier>.Instance,
            replays: new InMemoryTokenReplayStore());
    }

    private static string CreateSymmetricJwt(IEnumerable<Claim> claims)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SymmetricTestKey));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: TestIssuer,
            audience: TestAudience,
            claims: claims.Append(new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))),
            expires: DateTime.UtcNow.AddMinutes(15),
            signingCredentials: credentials);
        return new JwtSecurityTokenHandler { MapInboundClaims = false }.WriteToken(token);
    }

    private sealed class StubMessageHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class FixedTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Honua.Hosting.UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
