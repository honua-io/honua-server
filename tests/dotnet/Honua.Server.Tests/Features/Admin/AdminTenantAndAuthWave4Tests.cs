// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class AdminTenantAndAuthWave4Tests
{
    private const string OidcIssuer = "https://127.0.0.1";
    private const string OidcClientId = "wave4-admin-client";

    [UnitTest]
    public async Task ServiceSettings_TenantBoundAdmin_CannotReadOrMutateOtherTenantOrPlatformServices()
    {
        var graph = BuildMultiTenantServicesGraph();
        var provider = new TestMetadataV2GraphProvider(graph);
        var current = await provider.GetCurrentAsync();
        var store = Substitute.For<IMetadataV2GraphStore>();
        store.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(_ => current);
        store.SaveAsync(Arg.Any<MetadataV2Graph>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                current = new MetadataV2GraphSnapshot(call.Arg<MetadataV2Graph>(), "etag-updated", DateTimeOffset.UtcNow);
                provider.SetGraph(current.Graph);
                return Task.FromResult(current);
            });

        await using var services = BuildMultiTenantServices("tenant-a", provider, store);
        var tenantAContext = CreateContext(services, CreatePrincipal("admin-a", "tenant-a", ["admin"]));

        foreach (var forbiddenService in new[] { "tenant-b-svc", "platform-svc" })
        {
            var getResult = await ServiceSettingsEndpoints.HandleGetSettings(
                forbiddenService, provider, store, NullLogger<ServiceSettingsEndpoints.ServiceSettingsEndpointsLog>.Instance, tenantAContext);
            getResult.Result.Should().BeOfType<NotFound<ApiResponse<object>>>();
            tenantAContext.Response.Headers.ETag.ToString().Should().BeEmpty();

            var protocolResult = await ServiceSettingsEndpoints.HandleUpdateProtocols(
                forbiddenService,
                new UpdateProtocolsRequest { EnabledProtocols = [MetadataV2ServiceProtocols.FeatureServer] },
                provider,
                store,
                NullLogger<ServiceSettingsEndpoints.ServiceSettingsEndpointsLog>.Instance,
                tenantAContext);
            protocolResult.Result.Should().BeOfType<NotFound<ApiResponse<object>>>();

            var policyResult = await ServiceSettingsEndpoints.HandleUpdateAccessPolicy(
                forbiddenService,
                new UpdateAccessPolicyRequest { AllowAnonymous = true, AllowAnonymousWrite = true },
                provider,
                store,
                NullLogger<ServiceSettingsEndpoints.ServiceSettingsEndpointsLog>.Instance,
                tenantAContext);
            policyResult.Result.Should().BeOfType<NotFound<ApiResponse<object>>>();
        }

        await store.DidNotReceive().SaveAsync(Arg.Any<MetadataV2Graph>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        // Updating a shared-name service mutates only Tenant A's entry, leaving Tenant B's untouched.
        var sharedUpdate = await ServiceSettingsEndpoints.HandleUpdateAccessPolicy(
            "shared-name",
            new UpdateAccessPolicyRequest { AllowAnonymous = true },
            provider,
            store,
            NullLogger<ServiceSettingsEndpoints.ServiceSettingsEndpointsLog>.Instance,
            tenantAContext);
        sharedUpdate.Result.Should().BeOfType<Ok<ApiResponse<ServiceSettingsResponse>>>();
        current.Graph.Services.Single(s => s.Metadata.Id == "svc-shared-a").AccessPolicy!.AllowAnonymous.Should().BeTrue();
        current.Graph.Services.Single(s => s.Metadata.Id == "svc-shared-b").AccessPolicy!.AllowAnonymous.Should().BeFalse();
    }

    [UnitTest]
    public async Task FolderEndpointsAndMutationService_TenantBoundAdminOmittingNamespace_IsRejectedWith403()
    {
        var globalFolder = new MetadataV2Folder
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "folder-global", Name = "Global", Tenant = null },
        };
        var tenantAFolder = new MetadataV2Folder
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "folder-a", Name = "TenantA", Tenant = "tenant-a" },
        };
        var graph = new MetadataV2Graph { Folders = [globalFolder, tenantAFolder] };
        var provider = new TestMetadataV2GraphProvider(graph);
        var current = await provider.GetCurrentAsync();
        var store = Substitute.For<IMetadataV2GraphStore>();
        store.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(_ => current);
        store.SaveAsync(Arg.Any<MetadataV2Graph>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                current = new MetadataV2GraphSnapshot(call.Arg<MetadataV2Graph>(), "saved", DateTimeOffset.UtcNow);
                return Task.FromResult(current);
            });

        await using var services = BuildMultiTenantServices("tenant-a", provider, store, includeOperatorGate: true);
        var tenantAAdmin = CreatePrincipal("admin-a", "tenant-a", ["admin"]);
        var platformAdmin = CreatePrincipal("platform-admin", tenantId: null, ["admin", "platform_admin"]);

        var unscopedListContext = CreateContext(services, tenantAAdmin);
        var listResult = await FolderEndpoints.List(unscopedListContext);
        listResult.Should().BeOfType<ProblemHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        unscopedListContext.Response.Headers.ETag.ToString().Should().BeEmpty();

        var etag = FolderCatalogPrecondition.Compute(graph);
        var unscopedCreate = await FolderMutationService.ExecuteAsync(new FolderMutationExecution
        {
            Services = services,
            Principal = tenantAAdmin,
            Command = new FolderMutationCommand.Create("Hijacked", default),
            ExpectedEtag = etag,
            Namespace = null,
        });
        unscopedCreate.Failure.Should().BeOfType<FolderExecutionFailure.Mutation>()
            .Which.Refusal.Status.Should().Be(StatusCodes.Status403Forbidden);

        var unscopedDelete = await FolderMutationService.ExecuteAsync(new FolderMutationExecution
        {
            Services = services,
            Principal = tenantAAdmin,
            Command = new FolderMutationCommand.Delete("folder-global"),
            ExpectedEtag = etag,
            Namespace = null,
        });
        unscopedDelete.Failure.Should().BeOfType<FolderExecutionFailure.Mutation>()
            .Which.Refusal.Status.Should().Be(StatusCodes.Status403Forbidden);

        await store.DidNotReceive().SaveAsync(Arg.Any<MetadataV2Graph>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        // Scoped namespace mutations succeed for Tenant A and produce tenant-owned folders.
        var scopedCreate = await FolderMutationService.ExecuteAsync(new FolderMutationExecution
        {
            Services = services,
            Principal = tenantAAdmin,
            Command = new FolderMutationCommand.Create("Owned", default),
            ExpectedEtag = etag,
            Namespace = "workspace",
        });
        scopedCreate.Failure.Should().BeNull();
        scopedCreate.Mutation!.Folder!.Metadata.Tenant.Should().Be("tenant-a");

        // Platform admins retain access to global/platform folders.
        var platformListContext = CreateContext(services, platformAdmin);
        var platformListResult = await FolderEndpoints.List(platformListContext);
        platformListResult.Should().NotBeOfType<ProblemHttpResult>();
    }

    [UnitTest]
    public async Task AdminOidcSessionRefresher_ConcurrentLogoutDuringIdpRefresh_ReturnsNullAndDoesNotResurrectSession()
    {
        using var rsa = RSA.Create(2048);
        var rsaKey = new RsaSecurityKey(rsa) { KeyId = "wave4-key" };
        var tokenStore = new InMemorySecurityTokenStore();
        var sessionStore = new AdminAuthSessionStore(tokenStore, NullLogger<AdminAuthSessionStore>.Instance);
        var now = DateTimeOffset.UtcNow;
        var session = new AdminAuthAuthenticatedSession
        {
            Origin = AdminAuthSessionOrigin.InteractiveOidc,
            ProviderKey = "generic",
            AccessToken = "access-1",
            IdToken = "id-1",
            RefreshToken = "refresh-1",
            CredentialExpiresAt = now.AddMinutes(-1),
            Claims =
            [
                new AdminAuthSessionClaim { Type = ClaimTypes.NameIdentifier, Value = "alice" },
                new AdminAuthSessionClaim { Type = JwtRegisteredClaimNames.Iss, Value = OidcIssuer },
                new AdminAuthSessionClaim { Type = ClaimTypes.Role, Value = "admin" },
            ],
            ExpiresAt = now.AddHours(1),
        };
        var liveSessionId = await sessionStore.CreateAuthenticatedSessionAsync(session, CancellationToken.None);
        var loggedOutSessionId = await sessionStore.CreateAuthenticatedSessionAsync(session, CancellationToken.None);

        var oidcOptions = Options.Create(new OidcAuthenticationOptions
        {
            Enabled = true,
            RequireHttps = true,
            Generic = new GenericOidcProviderOptions
            {
                Enabled = true,
                Authority = OidcIssuer,
                ClientId = OidcClientId,
            },
            TokenValidation = new TokenValidationOptions
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
            },
        });

        var refreshedIdToken = MintIdToken(rsaKey, "alice", now.AddMinutes(30));
        var revokeOnTokenPost = false;
        var tokenPostCount = 0;
        using var stubHandler = new ConcurrentLogoutIdpHandler(
            rsaKey,
            onTokenPostAsync: async ct =>
            {
                tokenPostCount++;
                if (revokeOnTokenPost)
                {
                    await sessionStore.RemoveAuthenticatedSessionAsync(loggedOutSessionId, ct);
                }

                return JsonResponse(new
                {
                    access_token = "access-2",
                    id_token = refreshedIdToken,
                    refresh_token = "refresh-2",
                    expires_in = 1800,
                });
            });
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(stubHandler, disposeHandler: false));

        var hostEnvironment = Substitute.For<IHostEnvironment>();
        hostEnvironment.EnvironmentName.Returns("Test");
        await using var requestServices = new ServiceCollection()
            .AddLogging()
            .AddSingleton(hostEnvironment)
            .BuildServiceProvider();
        var httpContext = new DefaultHttpContext { RequestServices = requestServices };
        var refresher = new AdminOidcSessionRefresher(sessionStore, oidcOptions, httpClientFactory);

        // Positive control: a live session refreshes cleanly through discovery, token exchange, and JWKS validation.
        var liveRefreshed = await refresher.TryRefreshAsync(
            new AdminOidcSessionRefreshRequest(httpContext, liveSessionId, session),
            CancellationToken.None);
        liveRefreshed.Should().NotBeNull();
        liveRefreshed!.RefreshToken.Should().Be("refresh-2");

        // Concurrent logout while /token is in flight must fail closed and must not resurrect the revoked session.
        revokeOnTokenPost = true;
        var revokedRefreshed = await refresher.TryRefreshAsync(
            new AdminOidcSessionRefreshRequest(httpContext, loggedOutSessionId, session),
            CancellationToken.None);

        tokenPostCount.Should().Be(2);
        revokedRefreshed.Should().BeNull("a session logged out during an in-flight IdP refresh must fail closed");
        (await sessionStore.GetAuthenticatedSessionAsync(loggedOutSessionId, CancellationToken.None))
            .Should().BeNull("the logged-out session must not be resurrected in the token store");
    }

    private static MetadataV2Graph BuildMultiTenantServicesGraph() => new()
    {
        Services =
        [
            new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "svc-b", Name = "tenant-b-svc", Tenant = "tenant-b" },
                Protocols = [MetadataV2ServiceProtocols.FeatureServer],
                AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowAnonymousWrite = false },
            },
            new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "svc-platform", Name = "platform-svc", Tenant = null },
                Protocols = [MetadataV2ServiceProtocols.FeatureServer],
                AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowAnonymousWrite = false },
            },
            new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "svc-shared-a", Name = "shared-name", Tenant = "tenant-a" },
                Protocols = [MetadataV2ServiceProtocols.FeatureServer],
                AccessPolicy = new AccessPolicy { AllowAnonymous = false },
            },
            new MetadataV2Service
            {
                Metadata = new MetadataV2ObjectMetadata { Id = "svc-shared-b", Name = "shared-name", Tenant = "tenant-b" },
                Protocols = [MetadataV2ServiceProtocols.FeatureServer],
                AccessPolicy = new AccessPolicy { AllowAnonymous = false },
            },
        ],
    };

    private static ServiceProvider BuildMultiTenantServices(
        string tenantId,
        IMetadataV2GraphProvider provider,
        IMetadataV2GraphStore store,
        bool includeOperatorGate = false)
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(tenantId);
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(tenantContext)
            .AddSingleton(Options.Create(new TenantContextOptions { Enabled = true }))
            .AddSingleton(provider)
            .AddSingleton(store);

        if (includeOperatorGate)
        {
            var authorization = Substitute.For<IOperatorAuthorizationEvaluator>();
            authorization.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(AccessDecision.Allowed()));
            var approvals = Substitute.For<IOperatorApprovalEvaluator>();
            approvals.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
                .Returns(ApprovalRequirement.NotRequired());
            services.AddSingleton(new OperatorApprovalGate(authorization, approvals, NullLogger<OperatorApprovalGate>.Instance));
        }

        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateContext(IServiceProvider services, ClaimsPrincipal user) => new()
    {
        RequestServices = services,
        User = user,
    };

    private static ClaimsPrincipal CreatePrincipal(string subject, string? tenantId, string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, subject) };
        if (tenantId is not null)
        {
            claims.Add(new Claim("tenant_id", tenantId));
        }

        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey"));
    }

    private static string MintIdToken(RsaSecurityKey rsaKey, string subject, DateTimeOffset expiresAt)
    {
        var credentials = new SigningCredentials(rsaKey, SecurityAlgorithms.RsaSha256);
        var token = new JwtSecurityToken(
            issuer: OidcIssuer,
            audience: OidcClientId,
            claims:
            [
                new Claim(JwtRegisteredClaimNames.Sub, subject),
                new Claim("roles", "admin"),
            ],
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            expires: expiresAt.UtcDateTime,
            signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static HttpResponseMessage JsonResponse(object payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
    };

    private sealed class ConcurrentLogoutIdpHandler(
        RsaSecurityKey rsaKey,
        Func<CancellationToken, Task<HttpResponseMessage>> onTokenPostAsync) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(new
                {
                    issuer = OidcIssuer,
                    authorization_endpoint = OidcIssuer + "/authorize",
                    token_endpoint = OidcIssuer + "/token",
                    jwks_uri = OidcIssuer + "/jwks",
                }));
            }

            if (path.EndsWith("/jwks", StringComparison.Ordinal))
            {
                var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(rsaKey);
                return Task.FromResult(JsonResponse(new
                {
                    keys = new[]
                    {
                        new
                        {
                            kty = jwk.Kty,
                            use = "sig",
                            kid = rsaKey.KeyId,
                            alg = SecurityAlgorithms.RsaSha256,
                            n = jwk.N,
                            e = jwk.E,
                        },
                    },
                }));
            }

            if (path.EndsWith("/token", StringComparison.Ordinal))
            {
                return onTokenPostAsync(cancellationToken);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    [UnitTest]
    public async Task AdminOidcSessionRefresher_AcquireLockEntry_RemovesRetiredEntryAndReplacesIt()
    {
        var refresher = new AdminOidcSessionRefresher(
            new AdminAuthSessionStore(new InMemorySecurityTokenStore(), NullLogger<AdminAuthSessionStore>.Instance),
            Options.Create(new OidcAuthenticationOptions()),
            Substitute.For<IHttpClientFactory>());

        var locksField = typeof(AdminOidcSessionRefresher).GetField(
            "_sessionLocks", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var locks = locksField.GetValue(refresher)!;
        var lockEntryType = typeof(AdminOidcSessionRefresher).GetNestedType(
            "LockEntry", System.Reflection.BindingFlags.NonPublic)!;
        var retired = Activator.CreateInstance(lockEntryType, nonPublic: true)!;
        lockEntryType.GetMethod("TryIncrement")!.Invoke(retired, null);
        lockEntryType.GetMethod("DecrementAndCheckLast")!.Invoke(retired, null);

        locks.GetType().GetProperty("Item")!.SetValue(locks, retired, ["stale-key"]);
        var acquire = typeof(AdminOidcSessionRefresher).GetMethod(
            "AcquireLockEntry", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        var task = Task.Run(() => acquire.Invoke(refresher, ["stale-key"]));
        var entry = await task.WaitAsync(TimeSpan.FromSeconds(2));
        entry.Should().NotBeSameAs(retired);
    }
}
