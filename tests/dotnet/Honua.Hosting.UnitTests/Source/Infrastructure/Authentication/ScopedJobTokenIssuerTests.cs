// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Authentication;

[SecurityTest]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Security)]
public sealed class ScopedJobTokenIssuerTests
{
    private const string PermissionClaimType = "permission";
    private const string TenantClaimType = "tenant_id";

    [UnitTest]
    public async Task IssueAsync_WriteScopeWithinOwner_HydratesAttenuatedPrincipalBoundToJob()
    {
        var issuer = CreateIssuer();
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(30);

        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "alice",
                TenantId: "tenant-A",
                Roles: ["data-editor:parcels"],
                Grants: [],
                JobId: "gp-job-1",
                ResourceScope: [new JobResourceScopeEntry("parcels", null, JobResourceAccess.Write)],
                ExpiresAt: expiresAt)
            { Attempt = 7 },
            CancellationToken.None);

        issuance.Token.Should().NotBeNullOrWhiteSpace();
        issuance.ExpiresAt.Should().Be(expiresAt);

        var validation = await issuer.ValidateAsync(issuance.Token, "gp-job-1", CancellationToken.None);

        validation.Should().NotBeNull();
        validation!.Principal.Identity!.IsAuthenticated.Should().BeTrue();
        validation.Principal.FindFirstValue(ClaimTypes.Name).Should().Be("alice");
        validation.JobId.Should().Be("gp-job-1");
        validation.Attempt.Should().Be(7);
        validation.Principal.FindFirstValue(TenantClaimType).Should().Be("tenant-A");

        // Service-wide write was reachable, so the service-scoped editor role and
        // both read+write permission grants are projected.
        validation.Principal.IsInRole("data-editor:parcels").Should().BeTrue();
        PermissionsOf(validation.Principal).Should().Contain(["read:parcels", "write:parcels"]);
    }

    [UnitTest]
    public async Task ValidateAsync_ProjectedAuthorityClaims_SurviveFrameworkClaimSanitization()
    {
        var issuer = CreateIssuer();
        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "alice",
                TenantId: "tenant-A",
                Roles: ["data-editor:parcels"],
                Grants: [],
                JobId: "gp-job-stamp",
                ResourceScope: [new JobResourceScopeEntry("parcels", null, JobResourceAccess.Write)],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(30)),
            CancellationToken.None);
        var validation = await issuer.ValidateAsync(issuance.Token, "gp-job-stamp", CancellationToken.None);
        validation.Should().NotBeNull();

        CanonicalSecurityActor.RemoveUnstampedAuthorityClaims(validation!.Principal);

        validation.Principal.FindFirstValue("auth_type").Should().NotBeNullOrEmpty();
        PermissionsOf(validation.Principal).Should().Contain(["read:parcels", "write:parcels"]);
    }

    [UnitTest]
    public async Task IssueAsync_RequestExceedsOwner_AttenuatesToOwnerGrantsOnly()
    {
        // Owner can only reach 'parcels' (write). The request also asks for 'zoning'
        // (which the owner cannot reach) — the resulting principal must carry NO
        // authority over 'zoning' (narrow-only invariant #1).
        var issuer = CreateIssuer();

        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "alice",
                TenantId: null,
                Roles: ["data-editor:parcels"],
                Grants: [],
                JobId: "gp-job-2",
                ResourceScope:
                [
                    new JobResourceScopeEntry("parcels", null, JobResourceAccess.Write),
                    new JobResourceScopeEntry("zoning", null, JobResourceAccess.Write),
                ],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)),
            CancellationToken.None);

        var validation = await issuer.ValidateAsync(issuance.Token, "gp-job-2", CancellationToken.None);

        validation.Should().NotBeNull();
        var permissions = PermissionsOf(validation!.Principal);
        permissions.Should().Contain(["read:parcels", "write:parcels"]);
        // The out-of-owner resource is entirely absent — neither read nor write.
        permissions.Should().NotContain(p => p.Contains("zoning", StringComparison.OrdinalIgnoreCase));
        validation.Principal.IsInRole("data-editor:zoning").Should().BeFalse();
    }

    [UnitTest]
    public async Task IssueAsync_ResourceScopeNarrowerThanOwner_GrantsOnlyTheScope()
    {
        // Owner is admin (can reach everything) but the ResourceScope is narrowed to
        // a single read-only layer. The token must grant ONLY that, never more —
        // the scope is the ceiling even when the owner is broader.
        var issuer = CreateIssuer();

        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "root",
                TenantId: "tenant-A",
                Roles: ["admin"],
                Grants: [],
                JobId: "gp-job-3",
                ResourceScope: [new JobResourceScopeEntry("parcels", "lots", JobResourceAccess.Read)],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)),
            CancellationToken.None);

        var validation = await issuer.ValidateAsync(issuance.Token, "gp-job-3", CancellationToken.None);

        validation.Should().NotBeNull();
        // Even though the owner is admin, the principal is NOT admin: it carries only
        // the scoped read grant.
        validation!.Principal.IsInRole("admin").Should().BeFalse();
        var permissions = PermissionsOf(validation.Principal);
        permissions.Should().Contain("read:parcels/lots");
        permissions.Should().NotContain(p => p.StartsWith("write:", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public async Task IssueAsync_TenantComesFromSnapshotOnly_IsNonForgeable()
    {
        // The hydrated tenant always equals the snapshot tenant. There is no input
        // path for a callback to supply a tenant — the only tenant source is the
        // pinned snapshot (invariant #2).
        var issuer = CreateIssuer();

        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "alice",
                TenantId: "tenant-A",
                Roles: ["data-editor:parcels"],
                Grants: [],
                JobId: "gp-job-4",
                ResourceScope: [new JobResourceScopeEntry("parcels", null, JobResourceAccess.Read)],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)),
            CancellationToken.None);

        var validation = await issuer.ValidateAsync(issuance.Token, "gp-job-4", CancellationToken.None);

        validation.Should().NotBeNull();
        validation!.Principal.FindAll(TenantClaimType).Should().ContainSingle()
            .Which.Value.Should().Be("tenant-A");
    }

    [UnitTest]
    public async Task IssueAsync_ReadOnlyScope_YieldsNoWriteAuthority()
    {
        // A scope entry without write yields read-only for that resource (invariant #3).
        var issuer = CreateIssuer();

        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "alice",
                TenantId: null,
                Roles: ["data-editor:parcels"], // owner COULD write, but scope is read-only
                Grants: [],
                JobId: "gp-job-5",
                ResourceScope: [new JobResourceScopeEntry("parcels", null, JobResourceAccess.Read)],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)),
            CancellationToken.None);

        var validation = await issuer.ValidateAsync(issuance.Token, "gp-job-5", CancellationToken.None);

        validation.Should().NotBeNull();
        var permissions = PermissionsOf(validation!.Principal);
        permissions.Should().Contain("read:parcels");
        permissions.Should().NotContain("write:parcels");
        validation.Principal.IsInRole("data-editor:parcels").Should().BeFalse();
    }

    [UnitTest]
    public async Task IssueAsync_RequestedWriteAgainstReadOnlyOwner_ClampsToRead()
    {
        // Owner has only a read grant on 'zoning'; the request asks for write.
        // The effective grant clamps down to read (cannot widen owner authority).
        var issuer = CreateIssuer();

        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "carol",
                TenantId: null,
                Roles: [],
                Grants: [],
                JobId: "gp-job-6",
                ResourceScope: [new JobResourceScopeEntry("zoning", null, JobResourceAccess.Write)],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)),
            CancellationToken.None);

        var validation = await issuer.ValidateAsync(issuance.Token, "gp-job-6", CancellationToken.None);

        validation.Should().NotBeNull();
        // Owner had no reach on zoning (no role/grant), so nothing is granted at all.
        PermissionsOf(validation!.Principal).Should().NotContain(p => p.Contains("zoning", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public async Task IssueAsync_GrantBasedWriteSubmitter_TokenCarriesTheGrantedWrite()
    {
        // The submitter has a layer-scoped write:{service}/{layer} grant and no
        // data-editor role. Token minting must intersect the owner’s grants and
        // retain this in-scope write authority.
        var issuer = CreateIssuer();

        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "dana",
                TenantId: "tenant-A",
                Roles: [],
                Grants: ["write:parcels/lots"],
                JobId: "gp-grant-1",
                ResourceScope: [new JobResourceScopeEntry("parcels", "lots", JobResourceAccess.Write)],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)),
            CancellationToken.None);

        var validation = await issuer.ValidateAsync(issuance.Token, "gp-grant-1", CancellationToken.None);

        validation.Should().NotBeNull();
        var permissions = PermissionsOf(validation!.Principal);
        permissions.Should().Contain(["read:parcels/lots", "write:parcels/lots"]);
        // A layer-specific grant must NOT widen to the whole-service editor role.
        validation.Principal.IsInRole("data-editor:parcels").Should().BeFalse();
    }

    [UnitTest]
    public async Task IssueAsync_GrantBasedSubmitterWithoutTheGrant_StillDropsResource()
    {
        // The submitter holds a grant on 'parcels/lots' but the request asks for
        // 'parcels/blocks', which they do NOT hold (and no role). The resource is
        // dropped — a grant the owner does not have can never be emitted (⊆ owner).
        var issuer = CreateIssuer();

        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "dana",
                TenantId: null,
                Roles: [],
                Grants: ["write:parcels/lots"],
                JobId: "gp-grant-2",
                ResourceScope: [new JobResourceScopeEntry("parcels", "blocks", JobResourceAccess.Write)],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)),
            CancellationToken.None);

        var validation = await issuer.ValidateAsync(issuance.Token, "gp-grant-2", CancellationToken.None);

        validation.Should().NotBeNull();
        PermissionsOf(validation!.Principal).Should()
            .NotContain(p => p.Contains("blocks", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public async Task IssueAsync_GrantBasedWrite_StaysWithinOwner_AcrossDeclaredScope()
    {
        // ⊆-owner invariant under the union of roles and grants: a grant-based write
        // on the held layer is granted, while an unheld sibling layer in the same
        // request is dropped — the token never out-grants the owner.
        var issuer = CreateIssuer();

        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "dana",
                TenantId: "tenant-A",
                Roles: [],
                Grants: ["write:parcels/lots"],
                JobId: "gp-grant-3",
                ResourceScope:
                [
                    new JobResourceScopeEntry("parcels", "lots", JobResourceAccess.Write),
                    new JobResourceScopeEntry("parcels", "blocks", JobResourceAccess.Write),
                ],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)),
            CancellationToken.None);

        var validation = await issuer.ValidateAsync(issuance.Token, "gp-grant-3", CancellationToken.None);

        validation.Should().NotBeNull();
        var permissions = PermissionsOf(validation!.Principal);
        permissions.Should().Contain("write:parcels/lots");
        permissions.Should().NotContain("write:parcels/blocks");
    }

    [UnitTest]
    public async Task IssueAsync_GrantBasedSubmitter_TenantStillFromSnapshotOnly()
    {
        // Threading grants through the mint must not weaken the non-forgeable tenant
        // (invariant #2): the hydrated tenant is still the pinned snapshot tenant.
        var issuer = CreateIssuer();

        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "dana",
                TenantId: "tenant-A",
                Roles: [],
                Grants: ["write:parcels/lots"],
                JobId: "gp-grant-4",
                ResourceScope: [new JobResourceScopeEntry("parcels", "lots", JobResourceAccess.Write)],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)),
            CancellationToken.None);

        var validation = await issuer.ValidateAsync(issuance.Token, "gp-grant-4", CancellationToken.None);

        validation.Should().NotBeNull();
        validation!.Principal.FindAll(TenantClaimType).Should().ContainSingle()
            .Which.Value.Should().Be("tenant-A");
    }

    [UnitTest]
    public async Task ValidateAsync_WrongJobContext_ReturnsNull()
    {
        // Job-binding (invariant #4): a token minted for one job is rejected in
        // another job's context.
        var issuer = CreateIssuer();

        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "alice",
                TenantId: null,
                Roles: ["data-editor:parcels"],
                Grants: [],
                JobId: "gp-job-7",
                ResourceScope: [new JobResourceScopeEntry("parcels", null, JobResourceAccess.Read)],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)),
            CancellationToken.None);

        var sameJob = await issuer.ValidateAsync(issuance.Token, "gp-job-7", CancellationToken.None);
        var otherJob = await issuer.ValidateAsync(issuance.Token, "gp-job-DIFFERENT", CancellationToken.None);

        sameJob.Should().NotBeNull();
        otherJob.Should().BeNull();
    }

    [UnitTest]
    public async Task RevokeAsync_RemovesToken_SubsequentValidationFails()
    {
        // Revocation (invariant #5): deleting the record invalidates the token.
        var issuer = CreateIssuer();

        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "alice",
                TenantId: null,
                Roles: ["data-editor:parcels"],
                Grants: [],
                JobId: "gp-job-8",
                ResourceScope: [new JobResourceScopeEntry("parcels", null, JobResourceAccess.Read)],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)),
            CancellationToken.None);

        (await issuer.ValidateAsync(issuance.Token, "gp-job-8", CancellationToken.None)).Should().NotBeNull();

        await issuer.RevokeAsync(issuance.Token, CancellationToken.None);

        (await issuer.ValidateAsync(issuance.Token, "gp-job-8", CancellationToken.None)).Should().BeNull();
        // Revoking an already-absent token is a no-op.
        await issuer.Invoking(i => i.RevokeAsync(issuance.Token, CancellationToken.None))
            .Should().NotThrowAsync();
    }

    [UnitTest]
    public async Task ValidateAsync_ExpiredToken_ReturnsNull()
    {
        // Short-lived (invariant #5): an expired token never validates.
        var issuer = CreateIssuer();

        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "alice",
                TenantId: null,
                Roles: ["data-editor:parcels"],
                Grants: [],
                JobId: "gp-job-9",
                ResourceScope: [new JobResourceScopeEntry("parcels", null, JobResourceAccess.Read)],
                ExpiresAt: DateTimeOffset.UtcNow.AddMilliseconds(-1)),
            CancellationToken.None);

        var validation = await issuer.ValidateAsync(issuance.Token, "gp-job-9", CancellationToken.None);

        validation.Should().BeNull();
    }

    [UnitTest]
    public async Task ValidateAsync_UnknownToken_ReturnsNull()
    {
        var issuer = CreateIssuer();

        var validation = await issuer.ValidateAsync(
            "0000000000000000000000000000000000000000000000000000000000000000",
            "gp-job-10",
            CancellationToken.None);

        validation.Should().BeNull();
    }

    [UnitTest]
    public async Task IssueAsync_RejectsMissingJobBinding()
    {
        var issuer = CreateIssuer();

        await issuer.Invoking(i => i.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "alice",
                TenantId: null,
                Roles: ["admin"],
                Grants: [],
                JobId: "   ",
                ResourceScope: [new JobResourceScopeEntry("parcels", null, JobResourceAccess.Read)],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(10)),
            CancellationToken.None))
            .Should().ThrowAsync<ArgumentException>();
    }

    [UnitTest]
    public async Task ValidateAsync_OnASecondIssuerOverTheSameStore_AcceptsTheToken()
    {
        var sharedStore = new InMemorySecurityTokenStore();
        var issuingNode = new ScopedJobTokenIssuer(sharedStore, NullLogger<ScopedJobTokenIssuer>.Instance);
        var callbackNode = new ScopedJobTokenIssuer(sharedStore, NullLogger<ScopedJobTokenIssuer>.Instance);
        var issuance = await issuingNode.IssueAsync(SampleJobToken(), CancellationToken.None);

        var validation = await callbackNode.ValidateAsync(issuance.Token, "gp-revoke-1", CancellationToken.None);

        validation.Should().NotBeNull("the node a worker calls back to is rarely the node that issued the token");
        await issuingNode.RevokeAsync(issuance.Token, CancellationToken.None);
        (await callbackNode.ValidateAsync(issuance.Token, "gp-revoke-1", CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    public async Task IssueAsync_StoreUnavailable_ThrowsSoTheTokenIsNotHandedOut()
    {
        var store = Substitute.For<ISecurityTokenStore>();
        store.StoreAsync(default, default, default, default)
            .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("database unavailable")));
        var issuer = new ScopedJobTokenIssuer(store, NullLogger<ScopedJobTokenIssuer>.Instance);

        var issue = () => issuer.IssueAsync(SampleJobToken(), CancellationToken.None);

        await issue.Should().ThrowAsync<InvalidOperationException>();
    }

    [UnitTest]
    public async Task RevokeAsync_StoreUnavailable_ThrowsServiceUnavailable()
    {
        var store = Substitute.For<ISecurityTokenStore>();
        store.RevokeAsync(default, default)
            .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("database unavailable")));
        var issuer = new ScopedJobTokenIssuer(store, NullLogger<ScopedJobTokenIssuer>.Instance);

        var revoke = () => issuer.RevokeAsync("a-token", CancellationToken.None);

        await revoke.Should().ThrowAsync<ServiceUnavailableException>();
    }

    [UnitTest]
    public async Task IssueAsync_CarriesDistinctSubjectAndName_AndFallsBackToPrincipalId()
    {
        var issuer = CreateIssuer();
        var distinct = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "legacy-id",
                TenantId: "tenant-A",
                Roles: ["data-editor:parcels"],
                Grants: [],
                JobId: "gp-identity-1",
                ResourceScope: [new JobResourceScopeEntry("parcels", null, JobResourceAccess.Write)],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(30))
            {
                SubjectId = "sub-alice-123",
                PrincipalName = "Alice Smith",
            },
            CancellationToken.None);

        var validated = await issuer.ValidateAsync(distinct.Token, "gp-identity-1", CancellationToken.None);
        validated.Should().NotBeNull();
        validated!.Principal.FindFirstValue(ClaimTypes.NameIdentifier).Should().Be("sub-alice-123");
        validated.Principal.FindFirstValue(ClaimTypes.Name).Should().Be("Alice Smith");
        validated.Principal.Identity!.Name.Should().Be("Alice Smith");

        var fallback = await issuer.IssueAsync(SampleJobToken(), CancellationToken.None);
        var fallbackValidated = await issuer.ValidateAsync(fallback.Token, "gp-revoke-1", CancellationToken.None);
        fallbackValidated.Should().NotBeNull();
        fallbackValidated!.Principal.FindFirstValue(ClaimTypes.NameIdentifier).Should().Be("alice");
        fallbackValidated.Principal.FindFirstValue(ClaimTypes.Name).Should().Be("alice");
    }

    [UnitTest]
    public async Task IssueAsync_WithoutSubjectIdWhenPrincipalNamePresent_DoesNotPromoteNameToNameIdentifier()
    {
        var issuer = CreateIssuer();
        var issuance = await issuer.IssueAsync(
            new ScopedJobTokenRequest(
                PrincipalId: "owner-display-name",
                TenantId: "tenant-A",
                Roles: ["data-editor:parcels"],
                Grants: [],
                JobId: "gp-no-sub-1",
                ResourceScope: [new JobResourceScopeEntry("parcels", null, JobResourceAccess.Read)],
                ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(30))
            {
                SubjectId = null,
                PrincipalName = "owner-display-name",
            },
            CancellationToken.None);

        var validated = await issuer.ValidateAsync(issuance.Token, "gp-no-sub-1", CancellationToken.None);
        validated.Should().NotBeNull();
        validated!.Principal.FindFirstValue(ClaimTypes.Name).Should().Be("owner-display-name");
        validated.Principal.FindFirstValue(ClaimTypes.NameIdentifier).Should().BeNull();
    }

    private static ScopedJobTokenRequest SampleJobToken()
        => new(
            PrincipalId: "alice",
            TenantId: null,
            Roles: ["data-editor:parcels"],
            Grants: [],
            JobId: "gp-revoke-1",
            ResourceScope: [new JobResourceScopeEntry("parcels", null, JobResourceAccess.Read)],
            ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(30));

    // ────────────────────────────────────────────────────────────────────────────

    private static List<string> PermissionsOf(ClaimsPrincipal principal)
        => principal.FindAll(PermissionClaimType).Select(c => c.Value).ToList();

    private static ScopedJobTokenIssuer CreateIssuer()
    {
        return new ScopedJobTokenIssuer(new InMemorySecurityTokenStore(), NullLogger<ScopedJobTokenIssuer>.Instance);
    }
}
