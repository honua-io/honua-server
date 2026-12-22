// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Authorization.Services;
using Honua.Core.Features.Edit.Receipts;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Collaboration;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class AuditWaveHostingSecurityTests
{
    // HSEC-01
    [UnitTest]
    public async Task MultiAuthorityConfigurationManager_SpoofedDiscoveryIssuer_DoesNotPoisonVictimKeys()
    {
        const string issuerA = "https://idp-a.example";
        const string issuerB = "https://idp-b.example";
        using var rsaA = RSA.Create(2048);
        using var rsaB = RSA.Create(2048);
        var keyA = new RsaSecurityKey(rsaA) { KeyId = "key-a" };
        var keyB = new RsaSecurityKey(rsaB) { KeyId = "key-b" };

        var discoveryA = new OpenIdConnectConfiguration { Issuer = issuerA };
        discoveryA.SigningKeys.Add(keyA);
        var spoofedDiscoveryB = new OpenIdConnectConfiguration { Issuer = issuerA };
        spoofedDiscoveryB.SigningKeys.Add(keyB);

        var manager = new MultiAuthorityConfigurationManager(
        [
            (issuerA, discoveryA),
            (issuerB, spoofedDiscoveryB),
        ]);

        var config = await manager.GetConfigurationAsync(CancellationToken.None);
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuers = [issuerA, issuerB],
            ValidateAudience = true,
            ValidAudience = "honua-api",
            ValidateLifetime = true,
            IssuerSigningKeys = config.SigningKeys,
        };
        manager.BindIssuerSigningKeys(parameters);

        var handler = new JsonWebTokenHandler();
        var forged = handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuerA,
            Audience = "honua-api",
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(keyB, SecurityAlgorithms.RsaSha256),
        });

        var result = await handler.ValidateTokenAsync(forged, parameters);
        result.IsValid.Should().BeFalse();
        manager.ResolveSigningKeys(issuerA, keyB.KeyId).Should().BeEmpty();
    }

    // HSEC-02
    [UnitTest]
    public async Task InputValidation_SpoofedApiKeyHeaderOverOneMib_StillEnforcesPreAuthFormCap()
    {
        var called = false;
        var middleware = new InputValidationMiddleware(
            _ => { called = true; return Task.CompletedTask; },
            NullLogger<InputValidationMiddleware>.Instance,
            Options.Create(new InputValidationOptions()),
            Options.Create(new LimitsOptions()));

        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/rest/services/test/GPServer/Buffer/submitJob";
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.Headers["X-API-Key"] = "spoofed-unverified-key";
        var oversized = Encoding.UTF8.GetBytes("f=json&payload=" + new string('a', 1_048_600));
        context.Request.Body = new MemoryStream(oversized);
        context.Request.ContentLength = oversized.Length;
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new AllowAnonymousAttribute(), HandlerAuthorizedEndpointMetadata.Instance),
            "gp-submit"));

        await middleware.InvokeAsync(context);

        called.Should().BeTrue();
        context.Features.Get<IFormFeature>()?.Form.Should().BeNull();
        context.Request.Body.Position.Should().Be(0);
    }

    // HSEC-03
    [UnitTest]
    public async Task PortalOAuthClientCredentials_ClampsToClientExpiryAndInvalidatesOnClientDelete()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var clientStore = new InMemoryOAuthClientStore(clock);
        var created = await clientStore.CreateAsync(
            new OAuthClientRegistration(
                Name: "Short-Lived Client",
                ClientType: OAuthClientType.Confidential,
                AllowedGrantTypes: ["client_credentials"],
                RedirectUris: [],
                AllowedScopes: ["features:read"],
                ExpiresAt: DateTimeOffset.UtcNow.AddSeconds(45),
                CreatedBy: "admin"),
            CancellationToken.None);

        var services = new ServiceCollection();
        services.AddSingleton<IOAuthClientStore>(clientStore);
        services.AddSingleton<IPortalTokenSourceValidator>(sp => new PortalTokenSourceValidator(sp, clock));
        using var provider = services.BuildServiceProvider();

        var tokenStore = new InMemorySecurityTokenStore(clock);
        var tokenIssuer = new PortalTokenIssuer(tokenStore, NullLogger<PortalTokenIssuer>.Instance, provider);
        var oauthStore = new PortalOAuthStore(tokenStore, NullLogger<PortalOAuthStore>.Instance, clock);
        var apiKeyStore = Substitute.For<IAdminApiKeyStore>();
        var tokenOptions = Options.Create(new PortalTokenAuthenticationOptions { DefaultExpirationMinutes = 60 });
        var scopeCatalogue = Substitute.For<IOAuthScopeCatalogue>();
        scopeCatalogue.ResolveGrantAsync(Arg.Any<string?>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new OAuthScopeGrant(["features:read"], ["reader"]));
        var jwtService = new PortalJwtAccessTokenService(tokenIssuer, tokenOptions);
        var federation = new ClientCredentialsFederationService(
            Substitute.For<IHttpClientFactory>(),
            tokenOptions);

        var service = new PortalOAuthTokenService(
            tokenIssuer,
            oauthStore,
            apiKeyStore,
            clientStore,
            scopeCatalogue,
            jwtService,
            federation,
            tokenOptions);

        var issued = await service.ExchangeAsync(
            new PortalOAuthTokenRequest(
                GrantType: "client_credentials",
                Code: null,
                CodeVerifier: null,
                RedirectUri: null,
                ClientId: created.Record.ClientId,
                RefreshToken: null,
                IncludeRefreshToken: false,
                ClientSecret: created.Secret,
                Scope: "features:read",
                ClientIp: "198.51.100.10"),
            requestBinding: "198.51.100.10",
            CancellationToken.None);

        issued.Succeeded.Should().BeTrue();
        issued.ExpiresInSeconds.Should().BeLessThanOrEqualTo(45);

        var binding = new PortalTokenBinding(null, "198.51.100.10");
        (await tokenIssuer.ValidateAsync(issued.AccessToken!, binding, CancellationToken.None)).Should().NotBeNull();

        await clientStore.DeleteAsync(created.Record.Id, CancellationToken.None);
        (await tokenIssuer.ValidateAsync(issued.AccessToken!, binding, CancellationToken.None)).Should().BeNull();
    }

    // HSEC-04
    [UnitTest]
    public async Task LayerAccessAuthorizer_AuthorizePublicationAsync_DoesNotReuseAmbientPrincipalPermissionCache()
    {
        var roleStore = Substitute.For<IRoleStore>();
        roleStore.GetEffectivePermissionsAsync("admin-user", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new EffectivePermissions
            {
                UserId = "admin-user",
                Roles = ["admin-role"],
                Permissions =
                [
                    new PermissionGrant { Service = "city", Layer = "parcels", Operation = "query" },
                    new PermissionGrant { Service = "city", Layer = "parcels", Operation = "update" },
                ],
            });
        roleStore.GetEffectivePermissionsAsync("viewer-user", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new EffectivePermissions
            {
                UserId = "viewer-user",
                Roles = ["viewer-role"],
                Permissions =
                [
                    new PermissionGrant { Service = "city", Layer = "parcels", Operation = "query" },
                ],
            });

        var permissionResolver = new PermissionResolver(roleStore);
        using var sp = new ServiceCollection()
            .AddSingleton(roleStore)
            .AddSingleton<IPermissionResolver>(permissionResolver)
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(Options.Create(new RbacOptions()))
            .BuildServiceProvider();

        var admin = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "admin-user"), new Claim(ClaimTypes.Role, "admin-role")],
            "Test"));
        var viewer = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "viewer-user"), new Claim(ClaimTypes.Role, "viewer-role")],
            "Test"));

        var httpContext = new DefaultHttpContext { RequestServices = sp, User = admin };
        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var authorizer = new LayerAccessAuthorizer(accessor, scopeFactory);

        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["admin-role"] },
        };
        var service = new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "city" } };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "parcels" },
            ServiceId = "svc-1",
            ResourceId = "res-1",
            LayerIndex = 0,
        };

        var adminDecision = await authorizer.AuthorizePublicationAsync(
            admin, publication, resource, service, AuthorizationOperation.Update);
        var viewerDecision = await authorizer.AuthorizePublicationAsync(
            viewer, publication, resource, service, AuthorizationOperation.Update);

        adminDecision.IsAllowed.Should().BeTrue();
        viewerDecision.IsAllowed.Should().BeFalse();
    }

    // HSEC-05
    [UnitTest]
    public async Task LayerAccessAuthorizer_DraftTenantScopedPublication_EnforcesTenantVisibility()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        };
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "city" },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Draft },
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "parcels", Tenant = "tenant-b" },
            ServiceId = "svc-1",
            ResourceId = "res-1",
            LayerIndex = 0,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Draft },
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-1", Name = "bind-1" },
            ResourceId = "res-1",
            StorageLayerId = 42,
        };
        var graph = new MetadataV2Graph
        {
            Resources = [resource],
            Services = [service],
            Publications = [publication],
            StorageBindings = [binding],
        };
        var snapshot = new MetadataV2GraphSnapshot(graph, "v1", DateTimeOffset.UtcNow);
        IMetadataV2GraphProvider graphProvider = new StaticGraphProvider(snapshot);

        var tenantA = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "user-a"), new Claim("tenant_id", "tenant-a")],
            "Test"));

        using var sp = new ServiceCollection()
            .AddSingleton(graphProvider)
            .AddSingleton(Options.Create(new RbacOptions()))
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext { RequestServices = sp, User = tenantA };
        var authorizer = new LayerAccessAuthorizer(
            new HttpContextAccessor { HttpContext = httpContext },
            Substitute.For<IServiceScopeFactory>());

        var decision = await authorizer.AuthorizeLayerAsync(tenantA, 42, AuthorizationOperation.Query);
        decision.IsAllowed.Should().BeFalse();
    }

    // HSEC-06
    [UnitTest]
    public async Task InMemorySecurityStores_PruneExpiredEntriesOnSubsequentWrites()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var tokenStore = new InMemorySecurityTokenStore(clock);
        var replayStore = new InMemoryTokenReplayStore(clock);
        var idempotencyStore = new InMemoryIdempotencyReservationStore(clock);

        for (var i = 0; i < 1000; i++)
        {
            await tokenStore.StoreAsync(
                new SecurityTokenKey(SecurityTokenKind.PortalToken, $"tok-{i}"),
                new byte[] { 1 },
                TimeSpan.FromMinutes(1),
                CancellationToken.None);
            await replayStore.TryRegisterAsync(
                new TokenReplayRegistrationRequest($"rep-{i}", "m", TimeSpan.FromMinutes(1)),
                CancellationToken.None);
            await idempotencyStore.TryReserveAsync($"idem-{i}", TimeSpan.FromMinutes(1), CancellationToken.None);
        }

        clock.Advance(TimeSpan.FromMinutes(2));

        await tokenStore.StoreAsync(
            new SecurityTokenKey(SecurityTokenKind.PortalToken, "live"),
            new byte[] { 1 },
            TimeSpan.FromMinutes(5),
            CancellationToken.None);
        await replayStore.TryRegisterAsync(
            new TokenReplayRegistrationRequest("live", "m", TimeSpan.FromMinutes(5)),
            CancellationToken.None);
        await idempotencyStore.TryReserveAsync("live", TimeSpan.FromMinutes(5), CancellationToken.None);

        tokenStore.Count.Should().Be(1);
        replayStore.Count.Should().Be(1);
        idempotencyStore.Count.Should().Be(1);
    }

    // HSEC-07
    [UnitTest]
    public async Task JobSecurityContextCapture_UsesSubjectIssuerForManagedMembershipRevalidation()
    {
        const string idpIssuer = "https://idp.example";
        var membershipSource = Substitute.For<IPrincipalMembershipSource>();
        membershipSource.ResolveMembershipAsync("user-1", idpIssuer, Arg.Any<CancellationToken>())
            .Returns(new PrincipalMembership(IsActive: true, Roles: ["admin"]));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "user-1"),
                new Claim("iss", "https://honua.local"),
                CanonicalSecurityActor.CreateStampedClaim(OwnerIdentityScope.SubjectIssuerClaim, idpIssuer),
                new Claim(ClaimTypes.Role, "admin"),
            ],
            "OperatorBearer"));

        var managed = await JobSecurityContextCapture.IsManagedMembershipAsync(principal, membershipSource);
        managed.Should().BeTrue();

        var rbacOptions = new RbacOptions();
        var snapshot = JobSecurityContextCapture.Capture(principal, rbacOptions, membershipManaged: managed);

        membershipSource.ResolveMembershipAsync("user-1", idpIssuer, Arg.Any<CancellationToken>())
            .Returns(new PrincipalMembership(IsActive: false, Roles: []));

        var revalidated = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(snapshot, membershipSource, rbacOptions);
        revalidated.Status.Should().Be(JobSecurityContextMembershipStatus.Inactive);
        revalidated.HasRemovedRoles.Should().BeTrue();
        revalidated.Context.Claims.Should().NotContain(c => c.Value == "admin");
    }

    // HSEC-08
    [UnitTest]
    public async Task PortalOAuthStore_RemoveRefreshTokenAsync_FailsClosedOnStoreFailure()
    {
        var failingTokens = Substitute.For<ISecurityTokenStore>();
        failingTokens.RevokeAsync(Arg.Any<SecurityTokenKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new IOException("db offline")));
        var store = new PortalOAuthStore(failingTokens, NullLogger<PortalOAuthStore>.Instance);

        var act = () => store.RemoveRefreshTokenAsync("refresh-token-value", CancellationToken.None);
        await act.Should().ThrowAsync<ServiceUnavailableException>();
    }

    // HSEC-09
    [UnitTest]
    public async Task RowLevelSecurityFilterSource_ResolveCombinedAsync_RefusesObjectIdMask()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            ],
        };
        var graph = new MetadataV2Graph { Resources = [resource] };
        IMetadataV2GraphProvider graphProvider = new StaticGraphProvider(
            new MetadataV2GraphSnapshot(graph, "v1", DateTimeOffset.UtcNow));

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim(ClaimTypes.Role, "viewer")],
                "Test")),
        };
        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var rbacOptions = Options.Create(new RbacOptions());
        var fieldStore = Substitute.For<IFieldMaskPolicyStore>();
        var combinedStore = Substitute.For<IRlsPolicyStore, ICombinedReadPolicyStore>();
        ((ICombinedReadPolicyStore)combinedStore).CanResolveWith(fieldStore).Returns(true);
        ((ICombinedReadPolicyStore)combinedStore)
            .GetEffectiveReadPoliciesAsync(
                fieldStore,
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<IReadOnlyList<string>>(),
                "parcels",
                Arg.Any<CancellationToken>())
            .Returns(new EffectiveReadPolicies(
                RowPolicies: [],
                FieldPolicies: [new FieldMaskPolicy { Role = "viewer", Service = "*", Layer = "parcels", Attribute = "objectid" }]));

        var rlsSource = new RowLevelSecurityFilterSource(
            accessor,
            combinedStore,
            graphProvider,
            Substitute.For<IFilterExpressionService>(),
            rbacOptions,
            NullLogger<RowLevelSecurityFilterSource>.Instance);
        var fieldSource = new FieldMaskSource(
            accessor,
            fieldStore,
            graphProvider,
            rbacOptions,
            NullLogger<FieldMaskSource>.Instance);

        var act = () => rlsSource.ResolveCombinedAsync(resource, fieldSource, CancellationToken.None);
        await act.Should().ThrowAsync<ResourceAccessDeniedException>();
    }

    // PROTO-02
    [UnitTest]
    public async Task LayerIndexPublicationAuthorizer_StorageLayerIdCollidingWithPrivateLayerIndex_DeniesAnonymous()
    {
        var publicRes = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-pub", Name = "public_layer" },
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
        };
        var privateRes = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-priv", Name = "private_zarr" },
            AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["analyst"] },
        };
        var svc = new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "s1" } };
        var publicPub = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-public", Name = "public_layer" },
            ServiceId = "svc-1",
            ResourceId = "res-pub",
            LayerIndex = 0,
        };
        var privatePub = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-private", Name = "private_zarr" },
            ServiceId = "svc-1",
            ResourceId = "res-priv",
            LayerIndex = 1,
        };
        var graph = new MetadataV2Graph
        {
            Resources = [publicRes, privateRes],
            Services = [svc],
            Publications = [publicPub, privatePub],
            StorageBindings =
            [
                new MetadataV2StorageBinding { Metadata = new MetadataV2ObjectMetadata { Id = "b1", Name = "b1" }, ResourceId = "res-pub", StorageLayerId = 1 },
                new MetadataV2StorageBinding { Metadata = new MetadataV2ObjectMetadata { Id = "b2", Name = "b2" }, ResourceId = "res-priv", StorageLayerId = 50 },
            ],
        };
        var snapshot = new MetadataV2GraphSnapshot(graph, "v1", DateTimeOffset.UtcNow);
        IMetadataV2GraphProvider graphProvider = new StaticGraphProvider(snapshot);

        var authorizer = Substitute.For<ILayerAccessAuthorizer>();
        authorizer.AuthorizePublicationAsync(
                Arg.Any<ClaimsPrincipal>(), publicPub, publicRes, svc, AuthorizationOperation.Query, Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());
        authorizer.AuthorizePublicationAsync(
                Arg.Any<ClaimsPrincipal>(), privatePub, privateRes, svc, AuthorizationOperation.Query, Arg.Any<CancellationToken>())
            .Returns(AccessDecision.RequiresAuth());

        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };

        var denied = await LayerIndexPublicationAuthorizer.AuthorizeQueryAsync(
            httpContext,
            new LayerIndexAuthContext(graphProvider, authorizer, LayerId: 1),
            CancellationToken.None);

        denied.Should().NotBeNull();
        await denied!.ExecuteAsync(httpContext);
        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized,
            "the private publication returned RequiresAuth and must not be downgraded or bypassed");
    }

    // FEAT-03 (Hosting side)
    [UnitTest]
    public void FeatureEditLockEnforcement_ResolveHolder_FallsBackToNameIdentifierAndSub()
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "alice-sub-123")],
                "JwtBearer")),
        };
        context.Request.Headers[FeatureEditLockEnforcement.HolderHeaderName] = "editor-a";

        var holder = FeatureEditLockEnforcement.ResolveHolder(context);
        holder.Should().NotBeNull();
        holder!.PrincipalName.Should().Be("alice-sub-123");

        var subOnlyContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "bob-sub-456")], "JwtBearer")),
        };
        var subHolder = FeatureEditLockEnforcement.ResolveHolder(subOnlyContext);
        subHolder.Should().NotBeNull();
        subHolder!.PrincipalName.Should().Be("bob-sub-456");
        subHolder.HolderId.Should().Be("bob-sub-456");
    }

    [UnitTest]
    public async Task InMemoryOAuthClientStore_ValidateSecret_RetriesOnConcurrentTryUpdate()
    {
        var clock = new AdvancingTimeProvider(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var store = new InMemoryOAuthClientStore(clock);
        var created = await store.CreateAsync(
            new OAuthClientRegistration(
                Name: "Contended Client",
                ClientType: OAuthClientType.Confidential,
                AllowedGrantTypes: ["client_credentials"],
                RedirectUris: [],
                AllowedScopes: ["features:read"],
                ExpiresAt: null,
                CreatedBy: "admin"),
            CancellationToken.None);

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 64)
            .Select(_ => Task.Run(async () =>
            {
                await start.Task;
                return await store.ValidateSecretAsync(created.Record.ClientId, created.Secret!, CancellationToken.None);
            }))
            .ToArray();
        start.SetResult();
        var results = await Task.WhenAll(tasks);

        results.Should().OnlyContain(static record => record != null);
    }

    [UnitTest]
    public async Task PortalJwtAccessTokenService_BlankConfiguredIssuer_StillEnforcesDefaultIssuerOnValidation()
    {
        const string signingKey = "test-signing-key-that-is-at-least-32-bytes-long";
        var tokenOptions = Options.Create(new PortalTokenAuthenticationOptions
        {
            OAuth2 = new PortalOAuth2Options
            {
                Jwt = new PortalOAuthJwtOptions
                {
                    EnableJwtAccessTokens = true,
                    SigningKey = signingKey,
                    Issuer = "   ",
                },
            },
        });
        var tokenIssuer = new PortalTokenIssuer(
            new InMemorySecurityTokenStore(), NullLogger<PortalTokenIssuer>.Instance);
        var jwtService = new PortalJwtAccessTokenService(tokenIssuer, tokenOptions);
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)), SecurityAlgorithms.HmacSha256);

        var foreignJwt = CreatePortalJwt("https://other-service.example/issuer", "ref-1", credentials);
        var defaultIssuerJwt = CreatePortalJwt(PortalOAuthJwtOptions.DefaultIssuer, "ref-2", credentials);

        (await jwtService.TryReadReferenceAsync(foreignJwt)).Should().BeNull();
        (await jwtService.TryReadReferenceAsync(defaultIssuerJwt)).Should().Be("ref-2");
    }

    private static string CreatePortalJwt(string issuer, string jti, SigningCredentials credentials)
    {
        var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
        return handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Subject = new ClaimsIdentity([new Claim(JwtRegisteredClaimNames.Jti, jti)]),
            NotBefore = DateTime.UtcNow.AddMinutes(-1),
            IssuedAt = DateTime.UtcNow.AddMinutes(-1),
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = credentials,
        });
    }

    private sealed class AdvancingTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Increment(ref _ticks), TimeSpan.Zero);
    }

    private sealed class TestTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class StaticGraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(snapshot);
    }
}
