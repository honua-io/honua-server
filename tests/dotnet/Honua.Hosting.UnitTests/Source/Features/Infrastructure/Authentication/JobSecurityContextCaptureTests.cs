// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.Authentication;

public sealed class JobSecurityContextCaptureTests
{
    [UnitTest]
    public void Capture_ReservedAuthenticationRoleClaimType_RefusesSubmission()
    {
        var options = new RbacOptions { RoleClaimType = "honua:job-authenticated" };
        Action capture = () => JobSecurityContextCapture.Capture(
            new ClaimsPrincipal(new ClaimsIdentity()), options);

        capture.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Tier", "Fast")]
    public void Capture_ThenRestore_PreservesAuthenticationState(bool authenticated)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("region", "west"), new Claim("honua:job-authenticated", authenticated ? bool.FalseString : bool.TrueString)],
            authenticated ? "test" : null));

        var restored = JobSecurityContextCapture.Restore(
            JobSecurityContextCapture.Capture(principal, new RbacOptions()));

        restored.Identity!.IsAuthenticated.Should().Be(authenticated);
    }

    [UnitTest]
    public async Task RevalidateRoleMembership_RoleRevoked_ReplacesOnlyRoleClaims()
    {
        var context = new JobSecurityContext(
            "workflow-author",
            TenantId: "tenant-a",
            [
                new JobSecurityClaim(ClaimTypes.Role, "restricted-analyst"),
                new JobSecurityClaim("region", "west"),
            ]);
        var source = new FixedMembershipSource(
            new PrincipalMembership(IsActive: true, Roles: ["viewer"]));

        var result = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            context, source, new RbacOptions());

        result.Status.Should().Be(JobSecurityContextMembershipStatus.Changed);
        result.HasRemovedRoles.Should().BeTrue();
        var restored = JobSecurityContextCapture.Restore(result.Context);
        restored.IsInRole("restricted-analyst").Should().BeFalse();
        restored.IsInRole("viewer").Should().BeTrue();
        restored.FindFirst("region")?.Value.Should().Be("west");
        restored.FindFirst("tenant_id")?.Value.Should().Be("tenant-a");
    }

    [UnitTest]
    public async Task RevalidateRoleMembership_UnmanagedPrincipal_PreservesSnapshotExplicitly()
    {
        var context = new JobSecurityContext(
            "external-author",
            TenantId: null,
            [new JobSecurityClaim(ClaimTypes.Role, "external-role")]);

        var result = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            context,
            new FixedMembershipSource(null),
            new RbacOptions());

        result.Status.Should().Be(JobSecurityContextMembershipStatus.SnapshotFallback);
        result.Context.Should().BeSameAs(context);
    }

    [UnitTest]
    public async Task RevalidateRoleMembership_LegacySnapshot_UsesCapturedNameIdentifier()
    {
        var context = new JobSecurityContext(
            "display-login",
            TenantId: null,
            [
                new JobSecurityClaim(ClaimTypes.NameIdentifier, "managed-user-123"),
                new JobSecurityClaim(ClaimTypes.Role, "workflow-author"),
            ]);
        var source = new FixedMembershipSource(
            new PrincipalMembership(IsActive: false, Roles: []));

        var result = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            context, source, new RbacOptions());

        source.ResolvedPrincipalId.Should().Be("managed-user-123");
        result.Status.Should().Be(JobSecurityContextMembershipStatus.Inactive);
        result.HasRemovedRoles.Should().BeTrue();
    }

    [UnitTest]
    public async Task RevalidateRoleMembership_LegacySnapshot_UsesCapturedSubject()
    {
        var context = new JobSecurityContext(
            "display-login",
            TenantId: null,
            [
                new JobSecurityClaim("sub", "managed-user-456"),
                new JobSecurityClaim(ClaimTypes.Role, "workflow-author"),
            ]);
        var source = new FixedMembershipSource(
            new PrincipalMembership(IsActive: true, Roles: []));

        var result = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            context, source, new RbacOptions());

        source.ResolvedPrincipalId.Should().Be("managed-user-456");
        result.Status.Should().Be(JobSecurityContextMembershipStatus.Changed);
        result.HasRemovedRoles.Should().BeTrue();
    }

    [UnitTest]
    public async Task RevalidateRoleMembership_LegacyCustomRoleClaim_RemovesRevokedRole()
    {
        const string configuredRoleClaimType = "roles";
        var context = new JobSecurityContext(
            "managed-user-789",
            TenantId: null,
            [
                new JobSecurityClaim(ClaimTypes.NameIdentifier, "managed-user-789"),
                new JobSecurityClaim(configuredRoleClaimType, "restricted-analyst"),
                new JobSecurityClaim("region", "west"),
            ]);
        var source = new FixedMembershipSource(
            new PrincipalMembership(IsActive: true, Roles: ["viewer"]));

        var result = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            context,
            source,
            new RbacOptions { RoleClaimType = configuredRoleClaimType });

        result.Status.Should().Be(JobSecurityContextMembershipStatus.Changed);
        result.HasRemovedRoles.Should().BeTrue();
        result.Context.RoleClaimType.Should().Be(configuredRoleClaimType);
        result.Context.Claims.Should().NotContain(claim =>
            claim.Type == configuredRoleClaimType && claim.Value == "restricted-analyst");
        result.Context.Claims.Should().Contain(claim =>
            claim.Type == configuredRoleClaimType && claim.Value == "viewer");
        result.Context.Claims.Should().Contain(claim =>
            claim.Type == "region" && claim.Value == "west");
    }

    [UnitTest]
    public async Task RevalidateRoleMembership_PassesCapturedIssuerWithSubject()
    {
        var context = new JobSecurityContext(
            "SharedSubject",
            TenantId: null,
            [
                new JobSecurityClaim(ClaimTypes.NameIdentifier, "SharedSubject"),
                new JobSecurityClaim("iss", "https://issuer-a.example.com"),
                new JobSecurityClaim(ClaimTypes.Role, "viewer"),
            ]);
        var source = new FixedMembershipSource(
            new PrincipalMembership(IsActive: true, Roles: ["viewer"]));

        await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            context, source, new RbacOptions());

        source.ResolvedPrincipalId.Should().Be("SharedSubject");
        source.ResolvedIssuer.Should().Be("https://issuer-a.example.com");
    }

    [UnitTest]
    public async Task RevalidateRoleMembership_LegacyCustomRoleClaim_NormalizesCurrentRoleForRestore()
    {
        const string configuredRoleClaimType = "roles";
        var context = new JobSecurityContext(
            "managed-user-789",
            TenantId: null,
            [
                new JobSecurityClaim(ClaimTypes.NameIdentifier, "managed-user-789"),
                new JobSecurityClaim(configuredRoleClaimType, "viewer"),
            ]);
        var source = new FixedMembershipSource(
            new PrincipalMembership(IsActive: true, Roles: ["viewer"]));

        var result = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            context,
            source,
            new RbacOptions { RoleClaimType = configuredRoleClaimType });

        result.Status.Should().Be(JobSecurityContextMembershipStatus.Current);
        result.Context.RoleClaimType.Should().Be(configuredRoleClaimType);
        JobSecurityContextCapture.Restore(result.Context).IsInRole("viewer").Should().BeTrue();
    }

    [UnitTest]
    public async Task RevalidateRoleMembership_ManagedPrincipalUnresolved_FailsClosed()
    {
        // A managed identity (carries the marker) that the live source can no longer resolve —
        // a node-local store miss on another replica, or an identifier the store cannot match.
        // Trusting the captured roles would let a revoked/deactivated managed identity keep
        // authorizing deferred work, so this must fail closed rather than snapshot-fallback.
        var context = new JobSecurityContext(
            "managed-user-999",
            TenantId: "tenant-a",
            [
                new JobSecurityClaim(JobSecurityContextClaimTypes.ManagedMembershipMarker,
                    JobSecurityContextClaimTypes.ManagedMembershipMarkerValue),
                new JobSecurityClaim(ClaimTypes.NameIdentifier, "managed-user-999"),
                new JobSecurityClaim(ClaimTypes.Role, "restricted-analyst"),
                new JobSecurityClaim("region", "west"),
            ]);

        var result = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            context,
            new FixedMembershipSource(null),
            new RbacOptions());

        result.Status.Should().Be(JobSecurityContextMembershipStatus.ManagedUnresolved);
        result.HasRemovedRoles.Should().BeTrue();
        result.Context.Claims.Should().NotContain(claim => claim.Type == ClaimTypes.Role);
        JobSecurityContextCapture.Restore(result.Context).IsInRole("restricted-analyst").Should().BeFalse();
        // Non-role identity inputs (and the marker itself) are preserved.
        result.Context.Claims.Should().Contain(claim => claim.Type == "region" && claim.Value == "west");
    }

    [UnitTest]
    public async Task RevalidateRoleMembership_ManagedPrincipalWithNoResolvableIdentifier_FailsClosed()
    {
        // A managed snapshot whose identifier the source cannot key on (no NameIdentifier/sub and
        // no PrincipalId) is still a managed miss: fail closed rather than trust the roles.
        var context = new JobSecurityContext(
            PrincipalId: null,
            TenantId: null,
            [
                new JobSecurityClaim(JobSecurityContextClaimTypes.ManagedMembershipMarker,
                    JobSecurityContextClaimTypes.ManagedMembershipMarkerValue),
                new JobSecurityClaim(ClaimTypes.Role, "restricted-analyst"),
            ]);

        var result = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            context,
            new FixedMembershipSource(new PrincipalMembership(IsActive: true, Roles: ["viewer"])),
            new RbacOptions());

        result.Status.Should().Be(JobSecurityContextMembershipStatus.ManagedUnresolved);
        result.HasRemovedRoles.Should().BeTrue();
    }

    [UnitTest]
    public async Task RevalidateRoleMembership_NoSourceConfigured_SnapshotFallbackEvenWhenManaged()
    {
        // With no membership authority configured, the marker's premise does not hold — the
        // documented snapshot-fallback mode wins so these deployments are not broken.
        var context = new JobSecurityContext(
            "managed-user-1001",
            TenantId: null,
            [
                new JobSecurityClaim(JobSecurityContextClaimTypes.ManagedMembershipMarker,
                    JobSecurityContextClaimTypes.ManagedMembershipMarkerValue),
                new JobSecurityClaim(ClaimTypes.Role, "restricted-analyst"),
            ]);

        var result = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            context, source: null, new RbacOptions());

        result.Status.Should().Be(JobSecurityContextMembershipStatus.SnapshotFallback);
        result.Context.Should().BeSameAs(context);
    }

    [UnitTest]
    public async Task RevalidateRoleMembership_ManagedMarkerPresent_StillUsesLiveRolesWhenResolvable()
    {
        // The marker only governs the UNRESOLVED path; a resolvable managed identity revalidates
        // to its live roles exactly as an unmarked one does.
        var context = new JobSecurityContext(
            "managed-user-1000",
            TenantId: null,
            [
                new JobSecurityClaim(JobSecurityContextClaimTypes.ManagedMembershipMarker,
                    JobSecurityContextClaimTypes.ManagedMembershipMarkerValue),
                new JobSecurityClaim(ClaimTypes.NameIdentifier, "managed-user-1000"),
                new JobSecurityClaim(ClaimTypes.Role, "restricted-analyst"),
            ]);

        var result = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            context,
            new FixedMembershipSource(new PrincipalMembership(IsActive: true, Roles: ["viewer"])),
            new RbacOptions());

        result.Status.Should().Be(JobSecurityContextMembershipStatus.Changed);
        JobSecurityContextCapture.Restore(result.Context).IsInRole("viewer").Should().BeTrue();
    }

    [UnitTest]
    public async Task Capture_ManagedMembershipMarker_SurvivesClaimBudgetAndDrivesFailClosed()
    {
        // The marker is budget-exempt: even behind a flood of descriptive claims it must reach
        // the durable snapshot, because losing it would downgrade a later unresolved
        // revalidation from fail-closed to snapshot-fallback (a fail-OPEN).
        var claims = new List<(string Type, string Value)>
        {
            (ClaimTypes.NameIdentifier, "managed-user-budget"),
            (ClaimTypes.Role, "restricted-analyst"),
            (JobSecurityContextClaimTypes.ManagedMembershipMarker,
                JobSecurityContextClaimTypes.ManagedMembershipMarkerValue),
        };
        for (var i = 0; i < 300; i++)
        {
            claims.Add(($"filler-{i}", i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        claims.Add(("iss", "https://issuer.example.com"));

        var captured = JobSecurityContextCapture.Capture(BuildPrincipal(claims.ToArray()), new RbacOptions());

        captured.Claims.Should().Contain(claim =>
            claim.Type == JobSecurityContextClaimTypes.ManagedMembershipMarker
            && claim.Value == JobSecurityContextClaimTypes.ManagedMembershipMarkerValue);
        captured.Claims.Should().Contain(claim =>
            claim.Type == "iss" && claim.Value == "https://issuer.example.com");

        // End to end: the captured marker makes an unresolved revalidation fail closed.
        var result = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            captured, new FixedMembershipSource(null), new RbacOptions());
        result.Status.Should().Be(JobSecurityContextMembershipStatus.ManagedUnresolved);
    }

    [UnitTest]
    public async Task IsManagedMembership_ResolvableManagedIdentity_ReturnsTrue()
    {
        var principal = BuildPrincipal(
            (ClaimTypes.NameIdentifier, "managed-user-1"),
            ("iss", "https://issuer.example.com"));
        var source = new FixedMembershipSource(new PrincipalMembership(IsActive: true, Roles: ["viewer"]));
        var managed = await JobSecurityContextCapture.IsManagedMembershipAsync(
            principal,
            source);
        managed.Should().BeTrue();
        source.ResolvedIssuer.Should().Be("https://issuer.example.com");
    }

    [UnitTest]
    public async Task IsManagedMembership_UnresolvedOrNoSource_ReturnsFalse()
    {
        var principal = BuildPrincipal((ClaimTypes.NameIdentifier, "federated-user"));
        (await JobSecurityContextCapture.IsManagedMembershipAsync(principal, new FixedMembershipSource(null)))
            .Should().BeFalse();
        (await JobSecurityContextCapture.IsManagedMembershipAsync(principal, source: null))
            .Should().BeFalse();
    }

    [UnitTest]
    public async Task Capture_MembershipManaged_StampsMarkerThatDrivesFailClosed()
    {
        // The producer path: when the source owns this principal, Capture records the marker, and a
        // later unresolved revalidation then fails closed end to end.
        var principal = BuildPrincipal(
            (ClaimTypes.NameIdentifier, "managed-user-2"),
            (ClaimTypes.Role, "restricted-analyst"));

        var captured = JobSecurityContextCapture.Capture(
            principal, new RbacOptions(), tenantContext: null, membershipManaged: true);

        captured.Claims.Should().Contain(claim =>
            claim.Type == JobSecurityContextClaimTypes.ManagedMembershipMarker
            && claim.Value == JobSecurityContextClaimTypes.ManagedMembershipMarkerValue);

        var result = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            captured, new FixedMembershipSource(null), new RbacOptions());
        result.Status.Should().Be(JobSecurityContextMembershipStatus.ManagedUnresolved);
    }

    [UnitTest]
    public void Capture_MembershipUnmanaged_DoesNotStampMarker()
    {
        var principal = BuildPrincipal((ClaimTypes.NameIdentifier, "federated-user"));
        var captured = JobSecurityContextCapture.Capture(
            principal, new RbacOptions(), tenantContext: null, membershipManaged: false);
        captured.Claims.Should().NotContain(claim =>
            claim.Type == JobSecurityContextClaimTypes.ManagedMembershipMarker);
    }

    [UnitTest]
    public void Capture_RawSubjectOnly_PreservesPrincipalId()
    {
        var principal = BuildPrincipal(("sub", "subject-only-user"));

        var captured = JobSecurityContextCapture.Capture(principal, new RbacOptions());

        captured.PrincipalId.Should().Be("subject-only-user");
    }

    [UnitTest]
    public void Capture_StampedCanonicalActor_PreservesIssuerQualifiedPrincipalId()
    {
        const string canonicalActor = "bearer:subject:https%3A%2F%2Fissuer.example:shared-subject";
        var principal = BuildPrincipal(
            ("sub", "shared-subject"),
            ("iss", "https://issuer.example"),
            ("honua:canonical_actor", canonicalActor));
        principal.FindFirst("honua:canonical_actor")!
            .Properties[CanonicalSecurityActor.FrameworkOwnedClaimProperty] = bool.TrueString;

        var captured = JobSecurityContextCapture.Capture(principal, new RbacOptions());

        captured.PrincipalId.Should().Be(canonicalActor);
        captured.TenantId.Should().BeNull();
    }

    [UnitTest]
    public async Task RevalidateRoleMembership_NameOnlyManagedPrincipal_UsesRawMembershipIdentifier()
    {
        const string rawName = "managed-name-only";
        const string canonicalActor = "Federation:name:managed-name-only";
        var principal = BuildPrincipal(
            (ClaimTypes.Name, rawName),
            (ClaimTypes.Role, "viewer"),
            (JobSecurityContextClaimTypes.MembershipPrincipalId, "forged-membership-id"),
            (CanonicalSecurityActor.CanonicalActorClaim, canonicalActor));
        principal.FindFirst(CanonicalSecurityActor.CanonicalActorClaim)!
            .Properties[CanonicalSecurityActor.FrameworkOwnedClaimProperty] = bool.TrueString;
        var source = new FixedMembershipSource(
            new PrincipalMembership(IsActive: true, Roles: ["viewer"]));

        var captured = JobSecurityContextCapture.Capture(
            principal,
            new RbacOptions(),
            membershipManaged: true);
        var result = await JobSecurityContextCapture.RevalidateRoleMembershipAsync(
            captured,
            source,
            new RbacOptions());

        captured.PrincipalId.Should().Be(canonicalActor,
            "durable attribution must retain the framework-stamped canonical actor");
        source.ResolvedPrincipalId.Should().Be(rawName,
            "membership revalidation must use the identifier accepted by the membership source");
        result.Status.Should().Be(JobSecurityContextMembershipStatus.Current);
        JobSecurityContextCapture.Restore(result.Context).IsInRole("viewer").Should().BeTrue();
    }

    [UnitTest]
    public void Capture_UnstampedCanonicalActor_IgnoresIssuerValue()
    {
        var principal = BuildPrincipal(
            ("sub", "validated-subject"),
            ("honua:canonical_actor", "forged-actor"));

        var captured = JobSecurityContextCapture.Capture(principal, new RbacOptions());

        captured.PrincipalId.Should().Be("validated-subject");
    }

    [UnitTest]
    public void Capture_ThenRestore_PreservesRoleAndPolicyClaims()
    {
        var principal = BuildPrincipal(
            ("name", "analyst@example.test"),
            (ClaimTypes.Role, "restricted-analyst"),
            ("roles", "field-crew"),
            ("category", "test"),
            ("category", "pilot"));

        var restored = JobSecurityContextCapture.Restore(
            JobSecurityContextCapture.Capture(principal, new RbacOptions()));

        // Roles drive field masking; both the standard and configured role claim types survive.
        restored.FindAll(ClaimTypes.Role).Select(c => c.Value).Should().Contain("restricted-analyst");
        restored.FindAll("roles").Select(c => c.Value).Should().Contain("field-crew");

        // RLS predicates are built as `attribute IN (claim values)` over an arbitrary claim type,
        // so EVERY value of that claim must round-trip or the predicate silently narrows/widens.
        restored.FindAll("category").Select(c => c.Value).Should().BeEquivalentTo(["test", "pilot"]);
    }

    [UnitTest]
    public void Capture_ExcludesCredentialClaims()
    {
        // A durable job record is replicated to Redis and, for out-of-process backends, onto a
        // worker payload. Policy identity belongs there; bearer credentials do not.
        var principal = BuildPrincipal(
            (ClaimTypes.Role, "analyst"),
            ("access_token", "super-secret"),
            ("refresh_token", "also-secret"));

        var captured = JobSecurityContextCapture.Capture(principal, new RbacOptions());

        captured.Claims.Should().NotContain(claim => claim.Type == "access_token");
        captured.Claims.Should().NotContain(claim => claim.Type == "refresh_token");
        captured.Claims.Should().Contain(claim => claim.Value == "analyst");
    }

    [UnitTest]
    public void Capture_PrioritizesRoleClaims_SoMaskingIsNeverTruncatedAway()
    {
        // Field masking keys purely on roles, and a dropped role means a mask that should have
        // applied does not — the one truncation outcome that is NOT fail-secure. Roles are
        // therefore captured first, ahead of the (large) non-role claim set.
        var claims = new List<(string Type, string Value)>();
        for (var i = 0; i < 400; i++)
        {
            claims.Add(($"filler{i}", i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        claims.Add((ClaimTypes.Role, "restricted-analyst"));

        var captured = JobSecurityContextCapture.Capture(BuildPrincipal([.. claims]), new RbacOptions());

        captured.Claims.Should().Contain(claim => claim.Value == "restricted-analyst");
    }

    [UnitTest]
    public void Capture_MoreRolesThanTheClaimBudget_KeepsEveryRole()
    {
        // Capturing roles FIRST is not sufficient on its own: with more roles than the budget,
        // the role pass itself hit the ceiling and dropped roles. A dropped role that owns an
        // RLS or field-mask policy WIDENS access — RowLevelSecurityFilterSource returns no
        // filter when no policy matches and FieldMaskSource returns an empty mask — so roles
        // are exempt from the budget entirely.
        var claims = new List<(string Type, string Value)>();
        for (var i = 0; i < 400; i++)
        {
            claims.Add((ClaimTypes.Role, $"role-{i.ToString(System.Globalization.CultureInfo.InvariantCulture)}"));
        }

        var captured = JobSecurityContextCapture.Capture(BuildPrincipal([.. claims]), new RbacOptions());

        captured.Claims.Count(claim => claim.Type == ClaimTypes.Role).Should().Be(400);
        captured.Claims.Should().Contain(claim => claim.Value == "role-399",
            "the last role must survive as surely as the first");
    }

    [UnitTest]
    public void Capture_ConfiguredRoleClaimType_IsAlsoExemptFromTheBudget()
    {
        // The exemption follows RbacOptions.EffectiveRoleClaimType, not just ClaimTypes.Role,
        // or a deployment using a custom role claim would still truncate policy identity.
        var options = new RbacOptions { RoleClaimType = "honua_roles" };
        var claims = new List<(string Type, string Value)>();
        for (var i = 0; i < 300; i++)
        {
            claims.Add(("honua_roles", $"custom-{i.ToString(System.Globalization.CultureInfo.InvariantCulture)}"));
        }

        var captured = JobSecurityContextCapture.Capture(BuildPrincipal([.. claims]), options);

        captured.Claims.Count(claim => claim.Type == "honua_roles").Should().Be(300);
    }

    [UnitTest]
    public void Capture_ThenRestore_PreservesConfiguredRoleClaimTypeForIsInRole()
    {
        const string customRoleClaimType = "honua_roles";
        var options = new RbacOptions { RoleClaimType = customRoleClaimType };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(customRoleClaimType, "workflow-approver")],
            "Test",
            ClaimTypes.Name,
            customRoleClaimType));

        var restored = JobSecurityContextCapture.Restore(
            JobSecurityContextCapture.Capture(principal, options));

        restored.Identity.Should().BeOfType<ClaimsIdentity>()
            .Which.RoleClaimType.Should().Be(customRoleClaimType);
        restored.IsInRole("workflow-approver").Should().BeTrue(
            "deferred coarse-role authorization must match the submitting identity");
    }

    [UnitTheory]
    [InlineData(LayerScopedWriteKey.ScopedKeyRole)]
    [InlineData(AdminApiKeyPermission.ScopedAdminRole)]
    [InlineData(AdminApiKeyPermission.ApprovedOperationRole)]
    public void Capture_ThenRestore_ScopedApiKeyUnderOidcRoleClaimType_StaysScopeGoverned(string marker)
    {
        // The API-key handler stamps its scope-governance marker as ClaimTypes.Role, while the
        // snapshot records the configured OIDC role claim type ("roles" by default). The restored
        // identity must still answer IsInRole for the marker and read as scope-governed, or a
        // scoped key resumed on a deferred lane bypasses its grants.
        var principal = ScopedApiKeyPrincipal(marker, "read:svcA/layer1");
        var options = new RbacOptions { RoleClaimType = "roles" };

        var restored = JobSecurityContextCapture.Restore(JobSecurityContextCapture.Capture(principal, options));

        restored.Identity.Should().BeOfType<ClaimsIdentity>().Which.RoleClaimType.Should().Be("roles");
        restored.IsInRole(marker).Should().BeTrue();
        LayerScopedWriteKey.IsScopeGovernedPrincipal(restored).Should().BeTrue();
    }

    [UnitTest]
    public void Restore_ScopedApiKeyUnderOidcRoleClaimType_RefusesLayerOutsideItsGrant()
    {
        var restored = JobSecurityContextCapture.Restore(JobSecurityContextCapture.Capture(
            ScopedApiKeyPrincipal(LayerScopedWriteKey.ScopedKeyRole, "read:svcA/layer1"),
            new RbacOptions { RoleClaimType = "roles" }));

        var outOfGrant = AccessPolicyHelpers.EvaluateScopedKeyAccess(
            restored, "svcB", "layer1", AuthorizationOperation.Query);
        var inGrant = AccessPolicyHelpers.EvaluateScopedKeyAccess(
            restored, "svcA", "layer1", AuthorizationOperation.Query);

        outOfGrant.Should().NotBeNull("a restored scoped key must be evaluated against its grants");
        outOfGrant!.Value.IsAllowed.Should().BeFalse();
        inGrant.Should().NotBeNull();
        inGrant!.Value.IsAllowed.Should().BeTrue();
        new AccessPolicyEvaluator().Evaluate(restored, layerPolicy: null, servicePolicy: null).IsAllowed
            .Should().BeFalse("the coarse authenticated-user fallback must not admit a scoped key");
    }

    [UnitTest]
    public void Restore_LegacySnapshotWithScopedMarkerUnderStandardRoleType_FailsClosedToGoverned()
    {
        // Legacy snapshots with the marker under ClaimTypes.Role and RoleClaimType
        // roles must restore as governed principals.
        var legacySnapshot = new JobSecurityContext(
            "scoped-api-key",
            TenantId: null,
            [
                new JobSecurityClaim(ClaimTypes.Role, LayerScopedWriteKey.ScopedKeyRole),
                new JobSecurityClaim("permission", "read:svcA/layer1"),
                new JobSecurityClaim("honua:job-authenticated", bool.TrueString),
            ],
            RoleClaimType: "roles");

        var restored = JobSecurityContextCapture.Restore(legacySnapshot);

        restored.IsInRole(LayerScopedWriteKey.ScopedKeyRole).Should().BeTrue();
        LayerScopedWriteKey.IsScopeGovernedPrincipal(restored).Should().BeTrue();
    }

    [UnitTest]
    public void IsScopeGovernedPrincipal_MarkerUnderStandardRoleTypeOnCustomRoleIdentity_IsGoverned()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, LayerScopedWriteKey.ScopedKeyRole)],
            "Test",
            ClaimTypes.Name,
            "roles"));

        principal.IsInRole(LayerScopedWriteKey.ScopedKeyRole).Should().BeFalse();
        LayerScopedWriteKey.IsScopeGovernedPrincipal(principal).Should().BeTrue();
    }

    [UnitTest]
    public void Restore_OrdinaryOidcRoleUnderStandardRoleType_IsNotMirrored()
    {
        // Only the scope-governance markers are mirrored; every other ClaimTypes.Role value keeps
        // the restored identity's existing IsInRole semantics so restore can never widen access.
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Role, "admin"), new Claim("roles", "viewer")],
            "Test",
            ClaimTypes.Name,
            "roles"));

        var restored = JobSecurityContextCapture.Restore(
            JobSecurityContextCapture.Capture(principal, new RbacOptions { RoleClaimType = "roles" }));

        restored.IsInRole("viewer").Should().BeTrue();
        restored.IsInRole("admin").Should().BeFalse();
        LayerScopedWriteKey.IsScopeGovernedPrincipal(restored).Should().BeFalse();
    }

    private static ClaimsPrincipal ScopedApiKeyPrincipal(string marker, string permission)
        => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "scoped-key"),
                new Claim(ClaimTypes.Role, marker),
                new Claim("auth_type", "api_key"),
                new Claim("permission", permission),
            ],
            "ApiKey"));

    [UnitTest]
    public void Restore_LegacySnapshot_UsesStandardRoleClaimType()
    {
        var legacySnapshot = new JobSecurityContext(
            "subject-123",
            TenantId: null,
            [new JobSecurityClaim(ClaimTypes.Role, "workflow-approver")]);

        var restored = JobSecurityContextCapture.Restore(legacySnapshot);

        restored.Identity.Should().BeOfType<ClaimsIdentity>()
            .Which.RoleClaimType.Should().Be(ClaimTypes.Role);
        restored.IsInRole("workflow-approver").Should().BeTrue();
    }

    [UnitTest]
    public void Capture_ScopeGovernanceClaims_SurviveTheBudget()
    {
        // The mirror image of the role exemption. OperatorScopeCatalog.IsScopeGoverned decides
        // whether OAuth scope narrowing applies by looking for exactly these claims, so a
        // principal presenting enough other claims to push them past the budget would restore
        // as UNGOVERNED — and an approval resume or a triggered firing would then apply the
        // captured roles to operations the original token never delegated. Dropping them
        // removes a restriction, which the budget must never do.
        var claims = new List<(string Type, string Value)>();
        for (var i = 0; i < 400; i++)
        {
            claims.Add(($"filler{i}", i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        // Declared LAST, so enumeration order alone would have truncated them away.
        claims.Add((OperatorScopeCatalog.ScopeGovernedClaimType, "true"));
        claims.Add((OperatorScopeCatalog.ScopeClaimType, "honua.mcp.read"));
        claims.Add((OperatorScopeCatalog.ScpClaimType, "honua.mcp.execute"));

        var captured = JobSecurityContextCapture.Capture(BuildPrincipal([.. claims]), new RbacOptions());

        captured.Claims.Should().Contain(claim => claim.Type == OperatorScopeCatalog.ScopeGovernedClaimType);
        captured.Claims.Should().Contain(claim => claim.Type == OperatorScopeCatalog.ScopeClaimType);
        captured.Claims.Should().Contain(claim => claim.Type == OperatorScopeCatalog.ScpClaimType);

        // The restored identity must still read as scope-governed, which is the property that
        // actually matters — the claims are only the means.
        OperatorScopeCatalog.IsScopeGoverned(JobSecurityContextCapture.Restore(captured))
            .Should().BeTrue();
    }

    [UnitTest]
    public void Restore_SnapshotWhoseTenantClaimWasTruncated_KeepsTheTenantScope()
    {
        // Tenant is captured in its own field as well as among the claims. The deferred lanes
        // authorize against the restored identity, and the layer gate scopes on its tenant, so
        // a restored identity that lost its tenant would widen rather than narrow.
        var context = new JobSecurityContext(
            "subject-123", TenantId: "tenant-a", [new JobSecurityClaim(ClaimTypes.Role, "analyst")]);

        var restored = JobSecurityContextCapture.Restore(context);

        restored.FindFirst("tenant_id")?.Value.Should().Be("tenant-a");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("selected-tenant")]
    [InlineData(null)]
    public void Capture_DetachedRequest_PreservesTrustedEffectiveTenant(string? effectiveTenant)
    {
        var principal = BuildPrincipal(("sub", "subject"), ("tenant_id", "token-tenant"));
        CanonicalSecurityActor.StampRequestBinding(principal, effectiveTenant);

        var captured = JobSecurityContextCapture.Capture(principal, new RbacOptions());

        captured.TenantId.Should().Be(effectiveTenant);
    }

    [UnitTest]
    public void Capture_ForgedEffectiveTenantBinding_DoesNotOverrideTokenTenant()
    {
        var principal = BuildPrincipal(
            ("tenant_id", "token-tenant"),
            (CanonicalSecurityActor.CanonicalActorClaim, "forged-actor"),
            (CanonicalSecurityActor.EffectiveTenantClaim, "foreign-tenant"));

        JobSecurityContextCapture.Capture(principal, new RbacOptions()).TenantId.Should().Be("token-tenant");
    }

    [UnitTest]
    public void Capture_EffectiveTenantContext_OverridesTokenTenantClaims()
    {
        // A multi-tenant admin can select a different effective tenant through the request
        // header. Deferred authorization must replay the middleware result, not either raw
        // tenant alias from the original token.
        var principal = BuildPrincipal(("tenant_id", "token-tenant"), ("tid", "token-tenant"));
        var tenantContext = new TestTenantContext("selected-tenant", TenantContextSource.Header);

        var captured = JobSecurityContextCapture.Capture(principal, new RbacOptions(), tenantContext);
        var restored = JobSecurityContextCapture.Restore(captured);

        captured.TenantId.Should().Be("selected-tenant");
        restored.FindAll("tenant_id").Select(claim => claim.Value).Should().Equal("selected-tenant");
        restored.FindAll("tid").Select(claim => claim.Value).Should().Equal("selected-tenant");
    }

    [UnitTest]
    public void Capture_ResolvedTenantlessContext_DoesNotFallBackToRawClaims()
    {
        // When tenant middleware is registered, its null result is authoritative. Falling back
        // to a claim the configured claim list rejected would execute the job in the wrong
        // tenant instead of preserving the live request's effective context.
        var principal = BuildPrincipal(("tenant_id", "ignored-tenant"), ("tid", "ignored-tenant"));
        var tenantContext = new TestTenantContext(null, TenantContextSource.Anonymous);

        var restored = JobSecurityContextCapture.Restore(
            JobSecurityContextCapture.Capture(principal, new RbacOptions(), tenantContext));

        restored.FindFirst("tenant_id").Should().BeNull();
        restored.FindFirst("tid").Should().BeNull();
    }

    [UnitTest]
    public void LayerAuthorization_RestoredPrincipalTenantWinsOverAmbientApproverTenant()
    {
        var restoredSubmitter = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("tenant_id", "submitter-tenant")],
            "HonuaJobSecurityContext"));

        var tenantId = LayerAccessAuthorizer.ResolveAuthorizationTenantId(
            restoredSubmitter,
            ambientTenantId: "approver-tenant");

        tenantId.Should().Be("submitter-tenant",
            "the ambient request can belong to a cross-tenant approver");
    }

    [UnitTest]
    public void Restore_UnscopedSubmitter_StampsFrameworkBindingToPreventApproverTenantSubstitution()
    {
        var submitter = BuildPrincipal(("sub", "unscoped-user"), (ClaimTypes.Role, "viewer"));
        var captured = JobSecurityContextCapture.Capture(submitter, new RbacOptions());
        var restored = JobSecurityContextCapture.Restore(captured);

        CanonicalSecurityActor.FindStampedValue(restored, CanonicalSecurityActor.CanonicalActorClaim)
            .Should().Be("unscoped-user");
        LayerAccessAuthorizer.ResolveAuthorizationTenantId(restored, ambientTenantId: "approver-tenant")
            .Should().BeNull("an unscoped restored submitter must never inherit the approver's ambient tenant");
    }

    [UnitTest]
    public void Capture_ThenRestore_RestampsFrameworkOwnerProvenanceAndDropsForgedClaims()
    {
        var identity = new ClaimsIdentity(
            [
                new Claim("sub", "user-42"),
                CanonicalSecurityActor.CreateStampedClaim(OwnerIdentityScope.OwnerClaim, "idp-abc|user-42"),
                CanonicalSecurityActor.CreateStampedClaim(OwnerIdentityScope.SubjectIssuerClaim, "https://idp.example"),
                new Claim(JobSecurityContextClaimTypes.ActiveSchema, "forged_schema"),
            ],
            "Test");
        var captured = JobSecurityContextCapture.Capture(new ClaimsPrincipal(identity), new RbacOptions());
        var restored = JobSecurityContextCapture.Restore(captured);

        CanonicalSecurityActor.FindStampedValue(restored, OwnerIdentityScope.OwnerClaim).Should().Be("idp-abc|user-42");
        CanonicalSecurityActor.FindStampedValue(restored, OwnerIdentityScope.SubjectIssuerClaim).Should().Be("https://idp.example");
        captured.Claims.Should().NotContain(c => c.Type == JobSecurityContextClaimTypes.ActiveSchema);

        var forged = BuildPrincipal(
            ("sub", "user-42"),
            (OwnerIdentityScope.OwnerClaim, "forged|owner"),
            (OwnerIdentityScope.SubjectIssuerClaim, "https://evil.example"));
        var capturedForged = JobSecurityContextCapture.Capture(forged, new RbacOptions());
        var restoredForged = JobSecurityContextCapture.Restore(capturedForged);
        CanonicalSecurityActor.FindStampedValue(restoredForged, OwnerIdentityScope.OwnerClaim).Should().BeNull();
        CanonicalSecurityActor.FindStampedValue(restoredForged, OwnerIdentityScope.SubjectIssuerClaim).Should().BeNull();
    }

    [UnitTest]
    public void Capture_NonRoleClaims_AreStillBounded()
    {
        // The bloat guard the budget exists for must survive the exemption: descriptive claims
        // are still capped so a pathological token cannot inflate every durable job record.
        var claims = new List<(string Type, string Value)>();
        for (var i = 0; i < 2000; i++)
        {
            claims.Add(($"filler{i}", i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        var captured = JobSecurityContextCapture.Capture(BuildPrincipal([.. claims]), new RbacOptions());

        captured.Claims.Should().HaveCountLessThan(2000);
    }

    [UnitTest]
    public void Capture_PrincipalWithNoClaims_ProducesAnonymousSnapshotRatherThanNull()
    {
        var captured = JobSecurityContextCapture.Capture(new ClaimsPrincipal(new ClaimsIdentity()), new RbacOptions());

        captured.Should().NotBeNull();
        JobSecurityContextCapture.Restore(captured).Identity!.IsAuthenticated.Should().BeFalse();
        captured.Claims.Should().ContainSingle(claim => claim.Type == "honua:job-authenticated" && claim.Value == bool.FalseString);
    }

    private static ClaimsPrincipal BuildPrincipal(params (string Type, string Value)[] claims)
        => new(new ClaimsIdentity(
            claims.Select(claim => new Claim(claim.Type, claim.Value)),
            "Test",
            ClaimTypes.Name,
            ClaimTypes.Role));

    private sealed class TestTenantContext(string? tenantId, TenantContextSource source) : ITenantContext
    {
        public string? TenantId { get; } = tenantId;

        public TenantContextSource Source { get; } = source;

        public bool RequireTenantId(out string tenant, out string? reason)
        {
            tenant = TenantId ?? string.Empty;
            reason = TenantId is null ? "no tenant context resolved" : null;
            return TenantId is not null;
        }
    }

    private sealed class FixedMembershipSource(PrincipalMembership? membership)
        : IPrincipalMembershipSource
    {
        public string? ResolvedPrincipalId { get; private set; }

        public string? ResolvedIssuer { get; private set; }

        public Task<PrincipalMembership?> ResolveMembershipAsync(
            string principalId,
            CancellationToken cancellationToken = default)
        {
            ResolvedPrincipalId = principalId;
            return Task.FromResult(membership);
        }

        public Task<PrincipalMembership?> ResolveMembershipAsync(
            string principalId,
            string? issuer,
            CancellationToken cancellationToken = default)
        {
            ResolvedPrincipalId = principalId;
            ResolvedIssuer = issuer;
            return Task.FromResult(membership);
        }
    }
}
