// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Studio;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;

namespace Honua.Core.Tests.Features.Studio;

public sealed class StudioAuthorizationServiceTests
{
    private const string Alice = "alice";
    private const string Bob = "bob";

    [UnitTest]
    public async Task AuthorizeAsync_FlagOff_AdminAllowed()
    {
        var service = BuildService(enabled: false, out _);
        var decision = await service.AuthorizeAsync(
            AdminPrincipal(), Alice, StudioAuthorizationOperation.ReadDraft, resourceOwnerId: Bob, resourceTenantId: null);

        Assert.True(decision.IsAllowed);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOff_NonAdminDeniedEvenOnOwnResource()
    {
        var service = BuildService(enabled: false, out _);
        var decision = await service.AuthorizeAsync(
            UserPrincipal(Alice), Alice, StudioAuthorizationOperation.ReadDraft, resourceOwnerId: Alice, resourceTenantId: null);

        Assert.False(decision.IsAllowed);
        Assert.Equal(StudioAuthorizationService.EndUserModeDisabledCode, decision.Code);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOff_SignedInNonOwnerReadsSharedPublication()
    {
        var service = BuildService(enabled: false, out _);
        var decision = await service.AuthorizeAsync(
            UserPrincipal(Alice), Alice, StudioAuthorizationOperation.ReadSharedPublication, resourceOwnerId: Bob, resourceTenantId: null);

        Assert.True(decision.IsAllowed);
    }

    [UnitTest]
    public async Task AuthorizeAsync_AnonymousSharedPublicationRead_RequiresSignIn()
    {
        var service = BuildService(enabled: true, out _);
        var decision = await service.AuthorizeAsync(
            new ClaimsPrincipal(new ClaimsIdentity()), null, StudioAuthorizationOperation.ReadSharedPublication, resourceOwnerId: Bob, resourceTenantId: null);

        Assert.False(decision.IsAllowed);
        Assert.Equal(StudioAuthorizationService.AuthenticationRequiredCode, decision.Code);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_AdminAllowedRegardlessOfOwnership()
    {
        var service = BuildService(enabled: true, out _);
        var decision = await service.AuthorizeAsync(
            AdminPrincipal(), "admin-1", StudioAuthorizationOperation.DeleteDraft, resourceOwnerId: Bob, resourceTenantId: null);

        Assert.True(decision.IsAllowed);
        Assert.False(decision.IsElevated);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_NonAdminOwnResource_BaselineOperationAllowedWithoutGrant()
    {
        var service = BuildService(enabled: true, out var evaluator);
        var decision = await service.AuthorizeAsync(
            UserPrincipal(Alice), Alice, StudioAuthorizationOperation.UpdateDraft, resourceOwnerId: Alice, resourceTenantId: null);

        Assert.True(decision.IsAllowed);
        Assert.False(decision.IsElevated);
        Assert.Empty(evaluator.Requests);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_NonAdminOwnerlessExistingResource_DeniedFailClosed()
    {
        // The owner_id column is nullable -- legacy rows
        // created before the ownership migration (or a partial backfill) may still have no
        // recorded owner. A null owner must never be treated as "owned by whoever asks" (that
        // would let any authenticated caller claim it); it fails closed to admin-only until an
        // owner is assigned. Endpoints never call AuthorizeAsync with resourceOwnerId: null for, resourceTenantId: null
        // a brand-new resource -- StudioPackageEndpoints resolves ownership to the creating
        // caller before persisting and only authorizes against an existing resource's recorded
        // owner thereafter, so this null-owner path is exclusively the "no owner assigned yet"
        // case in practice.
        var service = BuildService(enabled: true, out _);
        var decision = await service.AuthorizeAsync(
            UserPrincipal(Alice), Alice, StudioAuthorizationOperation.ReadDraft, resourceOwnerId: null, resourceTenantId: null);

        Assert.False(decision.IsAllowed);
        Assert.Equal(StudioAuthorizationService.CrossUserDeniedCode, decision.Code);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_NonAdminOwnerlessResource_PubliclyReadableStillAllowed()
    {
        // A null owner does not defeat public-read visibility: an ownerless-but-published item
        // must remain readable by any authenticated caller, exactly like an owned published item.
        var service = BuildService(enabled: true, out _);
        var decision = await service.AuthorizeAsync(
            UserPrincipal(Alice),
            Alice,
            StudioAuthorizationOperation.ReadContentItem,
            resourceOwnerId: null, resourceTenantId: null,
            isPubliclyReadable: true);

        Assert.True(decision.IsAllowed);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_AdminOwnerlessResource_AllowedRegardlessOfOwnership()
    {
        var service = BuildService(enabled: true, out _);
        var decision = await service.AuthorizeAsync(
            AdminPrincipal(), "admin-1", StudioAuthorizationOperation.DeleteDraft, resourceOwnerId: null, resourceTenantId: null);

        Assert.True(decision.IsAllowed);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_NonAdminCrossUser_BaselineOperationDenied()
    {
        var service = BuildService(enabled: true, out _);
        var decision = await service.AuthorizeAsync(
            UserPrincipal(Alice), Alice, StudioAuthorizationOperation.ReadDraft, resourceOwnerId: Bob, resourceTenantId: null);

        Assert.False(decision.IsAllowed);
        Assert.Equal(StudioAuthorizationService.CrossUserDeniedCode, decision.Code);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_UnmarkedLegacyMcpSubjectOwner_FailsClosed()
    {
        var service = BuildService(enabled: true, out _);

        var decision = await service.AuthorizeAsync(
            UserPrincipal(Alice),
            Alice,
            StudioAuthorizationOperation.ReadDraft,
            resourceOwnerId: "Test:sub:alice", resourceTenantId: null);

        Assert.False(decision.IsAllowed);
        Assert.Equal(StudioAuthorizationService.CrossUserDeniedCode, decision.Code);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_LegacyMcpSubjectOwner_DeniesOtherPrincipal()
    {
        var service = BuildService(enabled: true, out _);

        var decision = await service.AuthorizeAsync(
            UserPrincipal(Bob),
            Bob,
            StudioAuthorizationOperation.ReadDraft,
            resourceOwnerId: "Test:sub:alice", resourceTenantId: null);

        Assert.False(decision.IsAllowed);
        Assert.Equal(StudioAuthorizationService.CrossUserDeniedCode, decision.Code);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_AmbiguousLegacyMcpOwner_FailsClosed()
    {
        var service = BuildService(enabled: true, out _);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", Alice),
            new Claim(ClaimTypes.Role, "creator"),
        ], "Test"));

        var decision = await service.AuthorizeAsync(
            principal,
            service.ResolveCallerId(principal),
            StudioAuthorizationOperation.ReadDraft,
            resourceOwnerId: "Test:authenticated", resourceTenantId: null);

        Assert.False(decision.IsAllowed);
        Assert.Equal(StudioAuthorizationService.CrossUserDeniedCode, decision.Code);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_LegacyIdentityNameOwner_FailsClosed()
    {
        var service = BuildService(enabled: true, out _);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, Alice),
            new Claim(ClaimTypes.Role, "creator"),
        ], "Test"));

        var decision = await service.AuthorizeAsync(
            principal,
            service.ResolveCallerId(principal),
            StudioAuthorizationOperation.ReadDraft,
            resourceOwnerId: "Test:name:alice", resourceTenantId: null);

        Assert.False(decision.IsAllowed);
        Assert.Equal(StudioAuthorizationService.CrossUserDeniedCode, decision.Code);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(null)]
    [InlineData("11111111-2222-3333-4444-555555555555")]
    public async Task AuthorizeAsync_FlagOn_LegacyApiKeyNameOwner_FailsClosed(string? apiKeyId)
    {
        var service = BuildService(enabled: true, out _);
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, "shared-studio-key"),
            new(ClaimTypes.Role, "creator"),
        };
        if (apiKeyId is not null)
        {
            claims.Add(new Claim("api_key_id", apiKeyId));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "ApiKey"));
        var decision = await service.AuthorizeAsync(
            principal,
            service.ResolveCallerId(principal),
            StudioAuthorizationOperation.ReadDraft,
            resourceOwnerId: "ApiKey:name:shared-studio-key", resourceTenantId: null);

        Assert.False(decision.IsAllowed);
        Assert.Equal(StudioAuthorizationService.CrossUserDeniedCode, decision.Code);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_NonAdminCrossUser_PublishedReadAllowed()
    {
        var service = BuildService(enabled: true, out _);
        var decision = await service.AuthorizeAsync(
            UserPrincipal(Alice),
            Alice,
            StudioAuthorizationOperation.ReadContentItem,
            resourceOwnerId: Bob, resourceTenantId: null,
            isPubliclyReadable: true);

        Assert.True(decision.IsAllowed);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_NonAdminCrossUser_NonReadOperationIgnoresPubliclyReadable()
    {
        var service = BuildService(enabled: true, out _);
        var decision = await service.AuthorizeAsync(
            UserPrincipal(Alice),
            Alice,
            StudioAuthorizationOperation.UpdateDraft,
            resourceOwnerId: Bob, resourceTenantId: null,
            isPubliclyReadable: true);

        Assert.False(decision.IsAllowed);
        Assert.Equal(StudioAuthorizationService.CrossUserDeniedCode, decision.Code);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_Unauthenticated_Denied()
    {
        var service = BuildService(enabled: true, out _);
        var decision = await service.AuthorizeAsync(
            new ClaimsPrincipal(new ClaimsIdentity()), callerId: null,
            StudioAuthorizationOperation.ReadDraft, resourceOwnerId: null, resourceTenantId: null);

        Assert.False(decision.IsAllowed);
        Assert.Equal(StudioAuthorizationService.AuthenticationRequiredCode, decision.Code);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_NonAdminOwnResource_ElevatedOperationDeniedWithoutGrant()
    {
        var service = BuildService(enabled: true, out _);
        var decision = await service.AuthorizeAsync(
            UserPrincipal(Alice), Alice, StudioAuthorizationOperation.PublishRequest, resourceOwnerId: Alice, resourceTenantId: null);

        Assert.False(decision.IsAllowed);
        Assert.True(decision.IsElevated);
        Assert.Equal(StudioAuthorizationService.ElevatedGrantRequiredCode, decision.Code);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_NonAdminOwnResource_ElevatedOperationAllowedWithOwnGrant()
    {
        var service = BuildService(enabled: true, out var evaluator);
        evaluator.Allow(OperatorResourceType.StudioDraft, "own", OperatorOperation.Publish);

        var decision = await service.AuthorizeAsync(
            UserPrincipal(Alice), Alice, StudioAuthorizationOperation.PublishRequest, resourceOwnerId: Alice, resourceTenantId: null);

        Assert.True(decision.IsAllowed);
        Assert.True(decision.IsElevated);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_NonAdminOwnResource_RollbackUsesRollbackOperatorOperation()
    {
        var service = BuildService(enabled: true, out var evaluator);
        // A Publish-only grant must not authorize Rollback -- they are distinct operator
        // operations (REQ-003: each elevated operation is independently policy-gated).
        evaluator.Allow(OperatorResourceType.StudioDraft, "own", OperatorOperation.Publish);

        var denied = await service.AuthorizeAsync(
            UserPrincipal(Alice), Alice, StudioAuthorizationOperation.Rollback, resourceOwnerId: Alice, resourceTenantId: null);
        Assert.False(denied.IsAllowed);

        evaluator.Allow(OperatorResourceType.StudioDraft, "own", OperatorOperation.Rollback);
        var allowed = await service.AuthorizeAsync(
            UserPrincipal(Alice), Alice, StudioAuthorizationOperation.Rollback, resourceOwnerId: Alice, resourceTenantId: null);
        Assert.True(allowed.IsAllowed);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_NonAdminOwnResource_GenerateUsesExecuteOperatorOperation()
    {
        // AI generation is elevated and maps to the Execute operator
        // operation. A Publish or Rollback grant must not authorize generation -- each
        // elevated operation is independently policy-gated.
        var service = BuildService(enabled: true, out var evaluator);
        evaluator.Allow(OperatorResourceType.StudioDraft, "own", OperatorOperation.Publish);
        evaluator.Allow(OperatorResourceType.StudioDraft, "own", OperatorOperation.Rollback);

        var denied = await service.AuthorizeAsync(
            UserPrincipal(Alice), Alice, StudioAuthorizationOperation.Generate, resourceOwnerId: Alice, resourceTenantId: null);
        Assert.False(denied.IsAllowed);
        Assert.True(denied.IsElevated);
        Assert.Equal(StudioAuthorizationService.ElevatedGrantRequiredCode, denied.Code);

        evaluator.Allow(OperatorResourceType.StudioDraft, "own", OperatorOperation.Execute);
        var allowed = await service.AuthorizeAsync(
            UserPrincipal(Alice), Alice, StudioAuthorizationOperation.Generate, resourceOwnerId: Alice, resourceTenantId: null);
        Assert.True(allowed.IsAllowed);
        Assert.True(allowed.IsElevated);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_NonAdminCrossUser_ElevatedOperationAllowedWithDelegateGrant()
    {
        // A delegate scenario: an operator granted alice explicit publish rights on bob's
        // specific item without making alice the owner.
        var service = BuildService(enabled: true, out var evaluator);
        evaluator.Allow(OperatorResourceType.StudioDraft, "item-42", OperatorOperation.Publish);

        var decision = await service.AuthorizeAsync(
            UserPrincipal(Alice),
            Alice,
            StudioAuthorizationOperation.PublishRequest,
            resourceOwnerId: Bob, resourceTenantId: null,
            resourceId: "item-42");

        Assert.True(decision.IsAllowed);
        Assert.True(decision.IsElevated);
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_NonAdminCrossUser_ElevatedOperationDeniedWithoutDelegateGrant()
    {
        var service = BuildService(enabled: true, out var evaluator);
        // A grant for a different item must not authorize this one.
        evaluator.Allow(OperatorResourceType.StudioDraft, "item-99", OperatorOperation.Publish);

        var decision = await service.AuthorizeAsync(
            UserPrincipal(Alice),
            Alice,
            StudioAuthorizationOperation.PublishRequest,
            resourceOwnerId: Bob, resourceTenantId: null,
            resourceId: "item-42");

        Assert.False(decision.IsAllowed);
        Assert.True(decision.IsElevated);
        Assert.Equal(StudioAuthorizationService.CrossUserDeniedCode, decision.Code);
    }

    [UnitTest]
    public void IsAdmin_ReturnsTrueOnlyForAdminRole()
    {
        var service = BuildService(enabled: true, out _);
        Assert.True(service.IsAdmin(AdminPrincipal()));
        Assert.False(service.IsAdmin(UserPrincipal(Alice)));
    }

    [UnitTest]
    public void IsAdmin_RecognizesConfiguredOidcAdminRoleAlias()
    {
        // IsAdmin must recognize the same Oidc:AdminRoles aliases (for example "administrator") that
        // OidcAuthenticationExtensions.AddOidcAuthorization uses to widen
        // AdminPolicy/AdminPolicyAlias/the Temporal-* policies -- not just the literal "admin" role --
        // so an OIDC admin authenticated under an alias role is never incorrectly scoped to ownership.
        var service = BuildService(enabled: true, out _, adminRoles: ["admin", "administrator"]);
        var aliasedAdmin = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "oidc-admin-1"),
                new Claim(ClaimTypes.Role, "administrator"),
            ],
            authenticationType: "Test"));

        Assert.True(service.IsAdmin(aliasedAdmin));
    }

    [UnitTest]
    public void IsAdmin_UnconfiguredAlias_NotRecognized()
    {
        var service = BuildService(enabled: true, out _, adminRoles: ["admin", "administrator"]);
        var unrelatedRole = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "user-1"),
                new Claim(ClaimTypes.Role, "superuser"),
            ],
            authenticationType: "Test"));

        Assert.False(service.IsAdmin(unrelatedRole));
    }

    [UnitTest]
    public void IsAdmin_LiteralAdminRoleAlwaysRecognized_EvenWhenAliasListOmitsIt()
    {
        // The literal "admin" role must never regress even if a deployment configures
        // Oidc:AdminRoles to a list that (accidentally or otherwise) omits it -- every other
        // admin check on the platform (AdminApiKeyPermission, AdminSession) always recognizes
        // the literal role unconditionally.
        var service = BuildService(enabled: true, out _, adminRoles: ["administrator"]);
        Assert.True(service.IsAdmin(AdminPrincipal()));
    }

    [UnitTest]
    public async Task AuthorizeAsync_FlagOn_AliasedAdminRole_AllowedRegardlessOfOwnership()
    {
        var service = BuildService(enabled: true, out _, adminRoles: ["admin", "administrator"]);
        var aliasedAdmin = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "oidc-admin-1"),
                new Claim(ClaimTypes.Role, "administrator"),
            ],
            authenticationType: "Test"));

        var decision = await service.AuthorizeAsync(
            aliasedAdmin, "oidc-admin-1", StudioAuthorizationOperation.DeleteDraft, resourceOwnerId: Bob, resourceTenantId: null);

        Assert.True(decision.IsAllowed);
        Assert.False(decision.IsElevated);
    }

    [UnitTest]
    public void ResolveCallerId_PrefersNameIdentifierClaim()
    {
        var service = BuildService(enabled: true, out _);
        Assert.Equal(Alice, service.ResolveCallerId(UserPrincipal(Alice)));
        Assert.Null(service.ResolveCallerId(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    [UnitTest]
    public void ResolveCallerId_IssuerBearingSubject_BindsIssuerAndResolvedTenant()
    {
        var service = BuildService(enabled: true, out _, tenantId: "tenant-a");

        var callerId = service.ResolveCallerId(IssuedPrincipal("https://idp.example/realms/a", "alice"));

        // Independently declared: each component is URI-escaped so ':' and '@' inside an issuer,
        // subject or tenant can never forge a different component boundary.
        Assert.Equal("subject:https%3A%2F%2Fidp.example%2Frealms%2Fa:alice@tenant:tenant-a", callerId);
    }

    [UnitTest]
    public void ResolveCallerId_EqualSubjectFromAnotherIssuerOrTenant_NeverSameOwner()
    {
        var tenantA = BuildService(enabled: true, out _, tenantId: "tenant-a");
        var tenantB = BuildService(enabled: true, out _, tenantId: "tenant-b");
        var issuerOne = IssuedPrincipal("https://idp-one.example", "alice");
        var issuerTwo = IssuedPrincipal("https://idp-two.example", "alice");

        var owner = tenantA.ResolveCallerId(issuerOne);

        Assert.NotEqual(owner, tenantA.ResolveCallerId(issuerTwo));
        Assert.NotEqual(owner, tenantB.ResolveCallerId(issuerOne));
        Assert.NotEqual("alice", owner);
        Assert.Equal(owner, tenantA.ResolveCallerId(IssuedPrincipal("https://idp-one.example", "alice")));
    }

    [UnitTest]
    public async Task AuthorizeAsync_SameSubjectInAnotherTenant_CrossUserDenied()
    {
        var owningTenant = BuildService(enabled: true, out _, tenantId: "public");
        var otherTenant = BuildService(enabled: true, out _, tenantId: "tenant-b");
        var principal = IssuedPrincipal("https://idp.example", "alice");
        var ownerId = owningTenant.ResolveCallerId(principal);

        var decision = await otherTenant.AuthorizeAsync(
            principal,
            otherTenant.ResolveCallerId(principal),
            StudioAuthorizationOperation.ReadDraft,
            resourceOwnerId: ownerId,
            // Deliberately the caller's OWN tenant: the tenant boundary would
            // otherwise answer first, and this case is about the owner key alone --
            // an equal subject minted into another tenant must never own the same draft, even
            // when the record itself sits in the caller's tenant.
            resourceTenantId: "tenant-b");

        Assert.False(decision.IsAllowed);
        Assert.Equal(StudioAuthorizationService.CrossUserDeniedCode, decision.Code);
    }

    [UnitTest]
    public async Task ResolveCallerId_SingleTenantDefault_PreservesExistingPrivateOwner()
    {
        var service = BuildService(enabled: true, out _, tenantId: "public",
            multiTenancyEnabled: false,
            tenantSource: Honua.Core.Features.MultiTenancy.Abstractions.TenantContextSource.Default);
        var principal = IssuedPrincipal("https://idp.example", "alice");
        const string existingOwner = "subject:https%3A%2F%2Fidp.example:alice@tenant:";

        Assert.Equal(existingOwner, service.ResolveCallerId(principal));
        var decision = await service.AuthorizeAsync(principal, service.ResolveCallerId(principal),
            StudioAuthorizationOperation.UpdateDraft, resourceOwnerId: existingOwner, resourceTenantId: "public");
        Assert.True(decision.IsAllowed);
        Assert.NotEqual(existingOwner, service.ResolveCallerId(IssuedPrincipal("https://other.example", "alice")));
        Assert.NotEqual(existingOwner, service.ResolveCallerId(IssuedPrincipal("https://idp.example", "bob")));
    }

    [UnitTest]
    public void ResolveCallerId_SingleTenantFrozenBinding_KeepsTenantComponent()
    {
        var service = BuildService(enabled: true, out _, tenantId: "public", multiTenancyEnabled: false);

        Assert.Equal("subject:https%3A%2F%2Fidp.example:alice@tenant:public",
            service.ResolveCallerId(IssuedPrincipal("https://idp.example", "alice")));
    }

    [UnitTest]
    public void ResolveCallerId_IssuerlessApiKeyPrincipal_KeepsImmutableKeyId()
    {
        var service = BuildService(enabled: true, out _, tenantId: "tenant-a");
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "11111111-2222-3333-4444-555555555555"),
                new Claim("api_key_id", "11111111-2222-3333-4444-555555555555"),
            ],
            authenticationType: "ApiKey"));

        Assert.Equal("11111111-2222-3333-4444-555555555555", service.ResolveCallerId(principal));
    }

    [UnitTest]
    public async Task AuthorizeAsync_MissingResourceAsOwnerlessTarget_MatchesCrossOwnerDenial()
    {
        var service = BuildService(enabled: true, out _);

        var missing = await service.AuthorizeAsync(
            UserPrincipal(Alice), Alice, StudioAuthorizationOperation.UpdateDraft, resourceOwnerId: null, resourceTenantId: null);
        var crossOwner = await service.AuthorizeAsync(
            UserPrincipal(Alice), Alice, StudioAuthorizationOperation.UpdateDraft, resourceOwnerId: Bob, resourceTenantId: null);
        var admin = await service.AuthorizeAsync(
            AdminPrincipal(), "admin-1", StudioAuthorizationOperation.UpdateDraft, resourceOwnerId: null, resourceTenantId: null);

        Assert.False(missing.IsAllowed);
        Assert.Equal(crossOwner.Code, missing.Code);
        Assert.Equal(crossOwner.Reason, missing.Reason);
        Assert.True(admin.IsAllowed);
    }

    [UnitTest]
    public async Task AuthorizeAsync_ReadScopedAdmin_CannotCreateDraft()
    {
        var service = BuildService(enabled: true, out _);
        var principal = ScopeGovernedPrincipal("admin-1", "admin", OperatorScopeCatalog.Read);

        var decision = await service.AuthorizeAsync(
            principal, "admin-1", StudioAuthorizationOperation.CreateDraft, "admin-1", resourceTenantId: null);

        Assert.False(decision.IsAllowed);
        Assert.Equal(StudioAuthorizationService.ScopeDeniedCode, decision.Code);
    }

    [UnitTest]
    public async Task AuthorizeAsync_ReadScopedOwner_CanReadButCannotUpdateOwnDraft()
    {
        var service = BuildService(enabled: true, out _);
        var principal = ScopeGovernedPrincipal(Alice, "creator", OperatorScopeCatalog.Read);

        var read = await service.AuthorizeAsync(
            principal, Alice, StudioAuthorizationOperation.ReadDraft, Alice, resourceTenantId: null);
        var update = await service.AuthorizeAsync(
            principal, Alice, StudioAuthorizationOperation.UpdateDraft, Alice, resourceTenantId: null);

        Assert.True(read.IsAllowed);
        Assert.False(update.IsAllowed);
        Assert.Equal(StudioAuthorizationService.ScopeDeniedCode, update.Code);
    }

    [UnitTest]
    public async Task AuthorizeAsync_CreateScopedOwner_CannotUpdateOrDeleteOwnDraft()
    {
        var service = BuildService(enabled: true, out _);
        var principal = ScopeGovernedPrincipal(Alice, "creator", OperatorScopeCatalog.Create);

        var update = await service.AuthorizeAsync(
            principal, Alice, StudioAuthorizationOperation.UpdateDraft, Alice, resourceTenantId: null);
        var delete = await service.AuthorizeAsync(
            principal, Alice, StudioAuthorizationOperation.DeleteDraft, Alice, resourceTenantId: null);

        Assert.False(update.IsAllowed);
        Assert.Equal(StudioAuthorizationService.ScopeDeniedCode, update.Code);
        Assert.False(delete.IsAllowed);
        Assert.Equal(StudioAuthorizationService.ScopeDeniedCode, delete.Code);
    }

    [UnitTest]
    public async Task AuthorizeAsync_UpdateAndDeleteScopedOwner_UsesMatchingMutationScopes()
    {
        var service = BuildService(enabled: true, out _);
        var updatePrincipal = ScopeGovernedPrincipal(Alice, "creator", OperatorScopeCatalog.Update);
        var deletePrincipal = ScopeGovernedPrincipal(Alice, "creator", OperatorScopeCatalog.Delete);

        var update = await service.AuthorizeAsync(
            updatePrincipal, Alice, StudioAuthorizationOperation.UpdateDraft, Alice, resourceTenantId: null);
        var delete = await service.AuthorizeAsync(
            deletePrincipal, Alice, StudioAuthorizationOperation.DeleteDraft, Alice, resourceTenantId: null);

        Assert.True(update.IsAllowed);
        Assert.True(delete.IsAllowed);
    }

    private static StudioAuthorizationService BuildService(
        bool enabled,
        out FakeOperatorAuthorizationEvaluator evaluator,
        string[]? adminRoles = null,
        string? tenantId = null,
        bool? multiTenancyEnabled = null,
        Honua.Core.Features.MultiTenancy.Abstractions.TenantContextSource tenantSource = Honua.Core.Features.MultiTenancy.Abstractions.TenantContextSource.Claim)
    {
        evaluator = new FakeOperatorAuthorizationEvaluator();
        var options = new StaticOptionsMonitor<StudioEndUserAuthorizationOptions>(new StudioEndUserAuthorizationOptions { Enabled = enabled });
        var adminRoleOptions = new StaticOptionsMonitor<AdminRoleOptions>(new AdminRoleOptions { AdminRoles = adminRoles ?? [] });
        return new StudioAuthorizationService(
            evaluator,
            new OperatorScopeAuthorizer(),
            options,
            adminRoleOptions,
            tenantId is null ? null : new StaticTenantContext(tenantId, tenantSource),
            multiTenancyEnabled is null ? null : new StaticOptionsMonitor<Honua.Core.Features.MultiTenancy.TenantIsolationOptions>(
                new Honua.Core.Features.MultiTenancy.TenantIsolationOptions { Enabled = multiTenancyEnabled.Value }));
    }

    private static ClaimsPrincipal IssuedPrincipal(string issuer, string subject)
        => new(new ClaimsIdentity(
            [
                new Claim("iss", issuer),
                new Claim("sub", subject),
                new Claim(ClaimTypes.Role, "creator"),
            ],
            authenticationType: "Bearer"));

    private sealed class StaticTenantContext(string tenantId,
        Honua.Core.Features.MultiTenancy.Abstractions.TenantContextSource source)
        : Honua.Core.Features.MultiTenancy.Abstractions.ITenantContext
    {
        public string? TenantId { get; } = tenantId;

        public Honua.Core.Features.MultiTenancy.Abstractions.TenantContextSource Source
            => source;

        public bool RequireTenantId(out string tenantId, out string? reason)
        {
            tenantId = TenantId!;
            reason = null;
            return true;
        }
    }

    private static ClaimsPrincipal AdminPrincipal()
        => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "admin-1"),
                new Claim(ClaimTypes.Role, "admin"),
            ],
            authenticationType: "Test"));

    private static ClaimsPrincipal UserPrincipal(string userId)
        => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(ClaimTypes.Role, "creator"),
            ],
            authenticationType: "Test"));

    private static ClaimsPrincipal ScopeGovernedPrincipal(
        string userId,
        string role,
        params string[] scopes)
        => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(ClaimTypes.Role, role),
                new Claim(
                    OperatorScopeCatalog.ScopeGovernedClaimType,
                    OperatorScopeCatalog.ScopeGovernedClaimValue),
                new Claim(OperatorScopeCatalog.ScopeClaimType, string.Join(' ', scopes)),
            ],
            authenticationType: "Bearer"));

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue { get; } = value;

        public T Get(string? name) => CurrentValue;

        public IDisposable OnChange(Action<T, string?> listener) => NullDisposable.Instance;

        private sealed class NullDisposable : IDisposable
        {
            public static readonly NullDisposable Instance = new();
            public void Dispose() { }
        }
    }

    private sealed class FakeOperatorAuthorizationEvaluator : IOperatorAuthorizationEvaluator
    {
        private readonly HashSet<(OperatorResourceType, string, OperatorOperation)> _allowed = [];

        public List<OperatorAuthorizationRequest> Requests { get; } = [];

        public void Allow(OperatorResourceType resourceType, string resourceId, OperatorOperation operation)
            => _allowed.Add((resourceType, resourceId, operation));

        public Task<AccessDecision> EvaluateAsync(
            ClaimsPrincipal principal,
            OperatorAuthorizationRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var key = (request.ResourceType, request.ResourceId ?? string.Empty, request.Operation);
            return Task.FromResult(_allowed.Contains(key)
                ? AccessDecision.Allowed()
                : AccessDecision.Forbidden("no matching grant"));
        }
    }
}
