// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[SecurityTest]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public sealed class OidcPortalCredentialVerifierTests
{
    private const string SigningKey = "ThisIsATestSigningKeyThatIsLongEnoughForHS256Algorithm!";
    private const string Issuer = "https://idp.example.com";
    private const string Audience = "honua-portal-client";

    [UnitTest]
    public async Task VerifyAsync_ValidOidcToken_ProjectsPrincipalIdNameTenantAndRoles()
    {
        var verifier = CreateVerifier(enabled: true);
        var token = CreateToken(
            subject: "user-123",
            name: "Ada Lovelace",
            roles: ["editor", "viewer"],
            tenantId: "tenant-A");

        var result = await verifier.VerifyAsync("ada", token, CancellationToken.None);

        result.Should().NotBeNull();
        result!.PrincipalId.Should().Be("user-123");
        result.DisplayName.Should().Be("Ada Lovelace");
        result.TenantId.Should().Be("tenant-A");
        result.Roles.Should().Contain("editor").And.Contain("viewer");
    }

    [UnitTest]
    public async Task VerifyAndIssue_UuidSubWithEmail_KeepsSubjectReferenceAndProjectsReadableUsername()
    {
        const string subjectUuid = "8418b428-90b1-701b-1234-567890abcdef";
        var verifier = CreateVerifier(enabled: true);
        var token = CreateToken(
            subject: subjectUuid,
            name: string.Empty,
            roles: ["editor"],
            tenantId: null,
            additionalClaims: [new Claim("email", "a@b")]);

        var verified = await verifier.VerifyAsync(string.Empty, token, CancellationToken.None);

        verified.Should().NotBeNull();
        verified!.PrincipalId.Should().Be(subjectUuid);
        verified.Username.Should().Be("a@b");
        verified.DisplayName.Should().Be("a@b");
        verified.Source!.Reference.Should().Be($"{Issuer}|{subjectUuid}");

        var validated = await IssueAndValidateBearerAsync(verified);
        validated.Should().NotBeNull();
        validated!.Principal.FindFirstValue(ClaimTypes.NameIdentifier).Should().Be(subjectUuid);
        validated.Principal.FindFirstValue(ClaimTypes.Name).Should().Be("a@b");
        ServiceDataEditorAuthorization.ResolveOwnerSubject(validated.Principal).Should().Be("a@b");
    }

    [UnitTest]
    public async Task VerifyAsync_TokenWithoutASubject_ReturnsNull()
    {
        var verifier = CreateVerifier(enabled: true);
        var token = CreateToken(subject: null, name: "Ada Lovelace", roles: ["editor"], tenantId: null);

        var result = await verifier.VerifyAsync("ada", token, CancellationToken.None);

        result.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("oid", "sub")]
    [InlineData("employee_id", "employee_id")]
    public async Task VerifyAsync_SubjectInAnotherClaim_ProjectsThatSubject(string claimType, string userIdClaimType)
    {
        var verifier = CreateVerifier(
            enabled: true, claimsMapping: new ClaimsMappingOptions { UserIdClaimType = userIdClaimType });
        var token = CreateToken(
            subject: null,
            name: "Ada Lovelace",
            roles: ["editor"],
            tenantId: null,
            additionalClaims: [new Claim(claimType, "user-123")]);

        var result = await verifier.VerifyAsync("ada", token, CancellationToken.None);

        result!.PrincipalId.Should().Be("user-123");
    }

    private static async Task<PortalTokenValidation?> IssueAndValidateBearerAsync(PortalCredentialPrincipal verified)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILicenseEntitlementService>(new MutableLicenseEntitlementService(HonuaEdition.Enterprise));
        services.AddSingleton<IPortalTokenSourceValidator>(sp => new PortalTokenSourceValidator(sp));
        var issuer = new PortalTokenIssuer(
            new Honua.Infrastructure.Security.InMemorySecurityTokenStore(),
            NullLogger<PortalTokenIssuer>.Instance,
            serviceProvider: services.BuildServiceProvider());
        var issuance = await issuer.IssueAsync(
            new PortalTokenIssueRequest(
                verified.PrincipalId, verified.DisplayName, verified.TenantId, verified.Roles,
                PortalTokenClientType.Bearer, string.Empty, DateTimeOffset.UtcNow.AddMinutes(10),
                Source: verified.Source)
            {
                Username = verified.Username,
            },
            CancellationToken.None);
        return await issuer.ValidateAsync(issuance.Token, new PortalTokenBinding(null, null), CancellationToken.None);
    }

    [UnitTest]
    public async Task VerifyAsync_ValidOidcToken_RecordsBridgedTokenAsSourceWithItsOwnExpiry()
    {
        var verifier = CreateVerifier(enabled: true);
        var expiresAt = DateTime.UtcNow.AddMinutes(4);
        var token = CreateToken(
            subject: "user-123",
            name: "Ada Lovelace",
            roles: ["editor"],
            tenantId: null,
            expires: expiresAt);

        var result = await verifier.VerifyAsync("ada", token, CancellationToken.None);

        result.Should().NotBeNull();
        result!.Source.Should().NotBeNull();
        result.Source!.Kind.Should().Be(PortalCredentialSourceKind.FederatedToken);
        result.Source.Reference.Should().Be($"{Issuer}|user-123");
        // JWT `exp` has second resolution, so compare at that granularity.
        result.Source.ExpiresAt.Should().NotBeNull();
        result.Source.ExpiresAt!.Value.Should().BeCloseTo(new DateTimeOffset(expiresAt), TimeSpan.FromSeconds(1));
    }

    [UnitTest]
    public async Task VerifyAsync_SourceExpiredWithinOidcClockSkew_ReturnsNull()
    {
        var verifier = CreateVerifier(enabled: true);
        var token = CreateToken(
            subject: "user-123",
            name: "Ada",
            roles: ["editor"],
            tenantId: null,
            expires: DateTime.UtcNow.AddMinutes(-1));

        var result = await verifier.VerifyAsync("ada", token, CancellationToken.None);

        result.Should().BeNull("clock skew must not permit issuing an already-expired portal token");
    }

    [UnitTest]
    public async Task VerifyAndIssue_BridgedToken_ClampsPortalTokenToTheBridgedTokenExpiry()
    {
        var verifier = CreateVerifier(enabled: true);
        var bridgedExpiry = DateTime.UtcNow.AddMinutes(4);
        var token = CreateToken(
            subject: "user-123",
            name: "Ada",
            roles: ["editor"],
            tenantId: null,
            expires: bridgedExpiry);
        var verified = await verifier.VerifyAsync("ada", token, CancellationToken.None);

        var issuer = new PortalTokenIssuer(new Honua.Infrastructure.Security.InMemorySecurityTokenStore(),
            NullLogger<PortalTokenIssuer>.Instance,
            serviceProvider: EnterpriseEntitledServices());
        var issuance = await issuer.IssueAsync(
            new PortalTokenIssueRequest(
                PrincipalId: verified!.PrincipalId,
                DisplayName: verified.DisplayName,
                TenantId: verified.TenantId,
                Roles: verified.Roles,
                ClientType: PortalTokenClientType.Ip,
                BindingValue: "192.0.2.13",
                // A caller asking for the configured ceiling must not outlive the IdP token.
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(
                    PortalTokenAuthenticationOptions.DefaultMaxExpirationMinutesValue),
                Source: verified.Source),
            CancellationToken.None);

        issuance.ExpiresAt.Should().Be(verified.Source!.ExpiresAt);
    }

    [UnitTest]
    public async Task VerifyAsync_Disabled_ReturnsNull()
    {
        var verifier = CreateVerifier(enabled: false);
        var token = CreateToken(subject: "user-123", name: "Ada", roles: ["editor"], tenantId: null);

        var result = await verifier.VerifyAsync("ada", token, CancellationToken.None);

        result.Should().BeNull();
    }

    [UnitTest]
    public async Task VerifyAsync_WrongSigningKey_ReturnsNull()
    {
        var verifier = CreateVerifier(enabled: true);
        var token = CreateToken(
            subject: "user-123",
            name: "Ada",
            roles: ["editor"],
            tenantId: null,
            signingKey: "AnEntirelyDifferentSigningKeyThatIsAlsoLongEnoughForHS256!");

        var result = await verifier.VerifyAsync("ada", token, CancellationToken.None);

        result.Should().BeNull();
    }

    [UnitTest]
    public async Task VerifyAsync_GarbageCredential_ReturnsNull()
    {
        var verifier = CreateVerifier(enabled: true);

        var result = await verifier.VerifyAsync("ada", "not-a-jwt", CancellationToken.None);

        result.Should().BeNull();
    }

    [UnitTest]
    public async Task VerifyAndIssue_ReservedProvenanceMappingsCannotPersistInjectedAdminAfterExpiry()
    {
        var entitlements = new MutableLicenseEntitlementService(HonuaEdition.Enterprise);
        using var services = new ServiceCollection()
            .AddSingleton<ILicenseEntitlementService>(entitlements)
            .BuildServiceProvider();
        var verifier = CreateVerifier(
            enabled: true,
            services,
            new ClaimsMappingOptions
            {
                CustomMappings = new Dictionary<string, string>
                {
                    ["forged_mapping_marker"] = OidcClaimsTransformation.RolesFromClaimsMappingClaimType,
                    ["forged_fallback_role"] = OidcClaimsTransformation.RolesWithoutClaimsMappingClaimType,
                    ["forged_tenant_marker"] = OidcClaimsTransformation.TenantFromClaimsMappingClaimType,
                },
            });
        var oidcToken = CreateToken(
            subject: "user-123",
            name: "Ada",
            roles: ["viewer"],
            tenantId: "tenant-A",
            additionalClaims:
            [
                new Claim("forged_mapping_marker", "1"),
                new Claim("forged_fallback_role", "admin"),
                new Claim("forged_tenant_marker", "tenant_id"),
            ]);

        var verified = await verifier.VerifyAsync("ada", oidcToken, CancellationToken.None);

        verified.Should().NotBeNull();
        verified!.Roles.Should().Equal("viewer");
        verified.RolesRequireClaimsMappingEntitlement.Should().BeFalse();
        verified.RolesWithoutClaimsMapping.Should().BeNull();
        verified.TenantRequiresClaimsMappingEntitlement.Should().BeFalse();

        var issuer = new PortalTokenIssuer(new Honua.Infrastructure.Security.InMemorySecurityTokenStore(),
            NullLogger<PortalTokenIssuer>.Instance,
            serviceProvider: services);
        var issuance = await issuer.IssueAsync(
            new PortalTokenIssueRequest(
                verified.PrincipalId,
                verified.DisplayName,
                verified.TenantId,
                verified.Roles,
                PortalTokenClientType.Ip,
                "192.0.2.12",
                DateTimeOffset.UtcNow.AddMinutes(30),
                verified.RolesRequireClaimsMappingEntitlement,
                verified.TenantRequiresClaimsMappingEntitlement,
                verified.RolesWithoutClaimsMapping),
            CancellationToken.None);

        entitlements.Expire();

        var validation = await issuer.ValidateAsync(
            issuance.Token,
            new PortalTokenBinding(Referer: null, ClientIp: "192.0.2.12"),
            CancellationToken.None);
        var introspection = await issuer.IntrospectAsync(issuance.Token, CancellationToken.None);

        validation.Should().NotBeNull();
        validation!.Principal.IsInRole("viewer").Should().BeTrue();
        validation.Principal.IsInRole("admin").Should().BeFalse();
        validation.Principal.FindFirstValue(PortalTokenIssuer.TenantClaimType).Should().Be("tenant-A");
        introspection.Should().NotBeNull();
        introspection!.Roles.Should().Equal("viewer");
        introspection.TenantId.Should().Be("tenant-A");
    }

    [UnitTest]
    public async Task VerifyAsync_InactiveMembership_ReturnsNull()
    {
        var verifier = CreateVerifier(
            enabled: true,
            membershipSource: new StaticMembershipSource(new PrincipalMembership(IsActive: false, Roles: [])));
        var token = CreateToken(subject: "user-123", name: "Ada", roles: ["editor"], tenantId: "tenant-A");

        var result = await verifier.VerifyAsync("ada", token, CancellationToken.None);

        result.Should().BeNull();
    }

    [UnitTest]
    public async Task VerifyAsync_MembershipSourceThrows_ReturnsNull()
    {
        var verifier = CreateVerifier(
            enabled: true,
            membershipSource: new ThrowingMembershipSource());
        var token = CreateToken(subject: "user-123", name: "Ada", roles: ["editor"], tenantId: "tenant-A");

        var result = await verifier.VerifyAsync("ada", token, CancellationToken.None);

        result.Should().BeNull();
    }

    [UnitTest]
    public async Task VerifyAsync_ActiveMembership_ProjectsRevalidatedRoles()
    {
        var verifier = CreateVerifier(
            enabled: true,
            membershipSource: new StaticMembershipSource(new PrincipalMembership(IsActive: true, Roles: ["viewer"])));
        var token = CreateToken(subject: "user-123", name: "Ada", roles: ["editor"], tenantId: "tenant-A");

        var result = await verifier.VerifyAsync("ada", token, CancellationToken.None);

        result.Should().NotBeNull();
        result!.Roles.Should().Equal("viewer");
        result.PrincipalId.Should().Be("user-123");
    }


    private static ServiceProvider EnterpriseEntitledServices()
        => new ServiceCollection()
            .AddSingleton<Honua.Core.Features.Licensing.Abstractions.ILicenseEntitlementService>(
                new Honua.TestKit.Helpers.TestLicenseEntitlementService(Honua.Core.Features.Licensing.Domain.HonuaEdition.Enterprise))
            .BuildServiceProvider();

    private static OidcPortalCredentialVerifier CreateVerifier(
        bool enabled,
        IServiceProvider? services = null,
        ClaimsMappingOptions? claimsMapping = null,
        IPrincipalMembershipSource? membershipSource = null)
    {
        var options = new OidcAuthenticationOptions
        {
            Enabled = enabled,
            RequireHttps = false,
            Generic = new GenericOidcProviderOptions
            {
                Enabled = true,
                Authority = Issuer,
                ClientId = Audience,
            },
            TokenValidation = new TokenValidationOptions
            {
                SymmetricSigningKey = SigningKey,
                ValidIssuers = [Issuer],
                ValidAudiences = [Audience],
                // The replay/lifetime defaults are fine; metadata discovery is
                // bypassed by the static symmetric key.
            },
            ClaimsMapping = claimsMapping ?? new ClaimsMappingOptions(),
        };

        var wrapped = Options.Create(options);
        var transformation = new OidcClaimsTransformation(
            wrapped,
            NullLogger<OidcClaimsTransformation>.Instance,
            services ?? EnterpriseEntitledServices(),
            membershipSource);
        return new OidcPortalCredentialVerifier(
            wrapped,
            transformation,
            new OidcConfigurationManagerCache(),
            NullLogger<OidcPortalCredentialVerifier>.Instance,
            replays: new Honua.Infrastructure.Security.InMemoryTokenReplayStore());
    }

    private static string CreateToken(
        string? subject,
        string name,
        string[] roles,
        string? tenantId,
        string? signingKey = null,
        IReadOnlyCollection<Claim>? additionalClaims = null,
        DateTime? expires = null)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey ?? SigningKey));
        var credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>
        {
            new("name", name),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
        };

        if (subject is not null)
        {
            claims.Add(new Claim("sub", subject));
        }

        foreach (var role in roles)
        {
            claims.Add(new Claim("roles", role));
        }

        if (tenantId is not null)
        {
            claims.Add(new Claim("tenant_id", tenantId));
        }

        if (additionalClaims is not null)
        {
            claims.AddRange(additionalClaims);
        }

        var token = new JwtSecurityToken(
            issuer: Issuer,
            audience: Audience,
            claims: claims,
            expires: expires ?? DateTime.UtcNow.AddMinutes(30),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed class StaticMembershipSource(PrincipalMembership membership) : IPrincipalMembershipSource
    {
        public Task<PrincipalMembership?> ResolveMembershipAsync(
            string principalId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<PrincipalMembership?>(membership);
    }

    private sealed class ThrowingMembershipSource : IPrincipalMembershipSource
    {
        public Task<PrincipalMembership?> ResolveMembershipAsync(
            string principalId,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("membership store unavailable");
    }

    private sealed class MutableLicenseEntitlementService : ILicenseEntitlementService
    {
        private LicenseSnapshot _snapshot;

        public MutableLicenseEntitlementService(HonuaEdition edition)
            => _snapshot = LicenseTestSupport.CreateSnapshot(edition);

        public void Expire()
            => _snapshot = LicenseTestSupport.CreateSnapshot(
                HonuaEdition.Community,
                LicenseValidationState.Expired,
                entitlements: []);

        public LicenseSnapshot GetSnapshot() => _snapshot;

        public LicenseEntitlementDecision CheckEntitlement(string entitlementKey)
        {
            var active = _snapshot.HasEntitlement(entitlementKey);
            return new LicenseEntitlementDecision(
                entitlementKey,
                active,
                _snapshot.Edition,
                _snapshot.ValidationState,
                RequiredEdition: null,
                UpgradeMessage: active ? string.Empty : $"'{entitlementKey}' is not active.");
        }
    }
}
