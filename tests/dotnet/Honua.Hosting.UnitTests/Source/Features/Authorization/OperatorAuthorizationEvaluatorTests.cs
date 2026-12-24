using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Authorization;

public sealed class OperatorAuthorizationEvaluatorTests
{
    private readonly TestRoleStore _roleStore = new();
    private readonly OperatorAuthorizationEvaluator _evaluator;

    public OperatorAuthorizationEvaluatorTests()
    {
        var rbacOptions = Options.Create(new RbacOptions { RoleClaimType = "roles" });
        _evaluator = new OperatorAuthorizationEvaluator(
            new SingleStoreScopeFactory(_roleStore),
            rbacOptions,
            NullLogger<OperatorAuthorizationEvaluator>.Instance);
    }

    [UnitTest]
    public void Evaluator_AsSingleton_BuildsWithScopedRoleStore_NoCaptiveDependency()
    {
        // The evaluator is registered as a singleton, but a durable
        // IRoleStore (PostgresRoleStore) is scoped. ValidateOnBuild + ValidateScopes would
        // throw "Cannot consume scoped service from singleton" if the evaluator captured the
        // store directly — it resolves it per call via IServiceScopeFactory instead.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions()));
        services.AddScoped<IRoleStore>(_ => new TestRoleStore());
        services.AddSingleton<IOperatorAuthorizationEvaluator, OperatorAuthorizationEvaluator>();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true,
        });

        provider.GetRequiredService<IOperatorAuthorizationEvaluator>().Should().NotBeNull();
    }

    [UnitTest]
    public async Task Evaluate_UnauthenticatedPrincipal_RequiresAuth()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity());
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Process,
            Operation = OperatorOperation.Execute
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_AdminRole_AllowedForAnyResource()
    {
        var principal = CreatePrincipal("user-1", "admin");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Deployment,
            Operation = OperatorOperation.Publish
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_AdminRoleCaseInsensitive_AllowedForAnyResource()
    {
        var principal = CreatePrincipal("user-1", "Admin");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Package,
            Operation = OperatorOperation.Create
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_PersonalWorkspace_OwnerAllowed()
    {
        _roleStore.AddGrant("operator", "operator:workspace", "*", "read");
        var principal = CreatePrincipal("user-1", "operator");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Workspace,
            Operation = OperatorOperation.Read,
            WorkspaceVisibility = WorkspaceVisibility.Personal,
            WorkspaceOwnerId = "user-1"
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_PersonalWorkspace_NonOwnerDenied()
    {
        _roleStore.AddGrant("operator", "operator:workspace", "*", "read");
        var principal = CreatePrincipal("user-2", "operator");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Workspace,
            Operation = OperatorOperation.Read,
            WorkspaceVisibility = WorkspaceVisibility.Personal,
            WorkspaceOwnerId = "user-1"
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_PersonalWorkspace_MissingOwnerDenied()
    {
        _roleStore.AddGrant("operator", "operator:workspace", "*", "read");
        var principal = CreatePrincipal("user-1", "operator");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Workspace,
            Operation = OperatorOperation.Read,
            WorkspaceVisibility = WorkspaceVisibility.Personal,
            WorkspaceOwnerId = null
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("read")]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task Evaluate_WildcardDataGrant_DoesNotMatchOperatorResourceTypes(string operation)
    {
        _roleStore.AddGrant("viewer", "*", "*", operation);
        var principal = CreatePrincipal("user-1", "viewer");

        foreach (var resourceType in Enum.GetValues<OperatorResourceType>())
        {
            var request = new OperatorAuthorizationRequest
            {
                ResourceType = resourceType,
                Operation = Enum.Parse<OperatorOperation>(operation, ignoreCase: true),
                WorkspaceVisibility = resourceType == OperatorResourceType.Workspace
                    ? WorkspaceVisibility.Organization
                    : null
            };

            (await _evaluator.EvaluateAsync(principal, request)).IsAllowed.Should().BeFalse(
                $"data-plane wildcard grant (*,*,{operation}) must not authorize {resourceType}.{operation}");
        }
    }

    [UnitTheory]
    [InlineData("job", OperatorResourceType.Job)]
    [InlineData("process", OperatorResourceType.Process)]
    [InlineData("catalog", OperatorResourceType.Catalog)]
    [InlineData("deployment", OperatorResourceType.Deployment)]
    [InlineData("workspace", OperatorResourceType.Workspace)]
    [InlineData("5", OperatorResourceType.Job)]
    [InlineData("+5", OperatorResourceType.Job)]
    [InlineData("0", OperatorResourceType.Catalog)]
    [InlineData("Catalog,Job", OperatorResourceType.Job)]
    public async Task Evaluate_UnnamespacedOrNumericOrCommaServiceGrant_IsDenied(
        string collidingService,
        OperatorResourceType requested)
    {
        _roleStore.AddGrant("data-reader", collidingService, "*", "read");
        var principal = CreatePrincipal("user-1", "data-reader");

        var request = new OperatorAuthorizationRequest
        {
            ResourceType = requested,
            Operation = OperatorOperation.Read,
            WorkspaceVisibility = requested == OperatorResourceType.Workspace
                ? WorkspaceVisibility.Organization
                : null
        };

        (await _evaluator.EvaluateAsync(principal, request)).IsAllowed.Should().BeFalse(
            $"grant on '{collidingService}' must not match operator resource {requested}");
    }

    [UnitTheory]
    [InlineData("0")]
    [InlineData("+0")]
    [InlineData("Read,Execute")]
    public async Task Evaluate_NumericOrCommaOperationGrant_IsDenied(string collidingOperation)
    {
        _roleStore.AddGrant("operator-reader", "operator:job", "*", collidingOperation);
        var principal = CreatePrincipal("user-1", "operator-reader");

        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Job,
            Operation = OperatorOperation.Read,
        };

        (await _evaluator.EvaluateAsync(principal, request)).IsAllowed.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_ExplicitOperatorWildcardGrant_MatchesAllResourceTypes()
    {
        _roleStore.AddGrant("operator-reader", "operator:*", "*", "read");
        var principal = CreatePrincipal("user-1", "operator-reader");

        foreach (var resourceType in Enum.GetValues<OperatorResourceType>())
        {
            var request = new OperatorAuthorizationRequest
            {
                ResourceType = resourceType,
                Operation = OperatorOperation.Read,
                WorkspaceVisibility = resourceType == OperatorResourceType.Workspace
                    ? WorkspaceVisibility.Organization
                    : null
            };

            (await _evaluator.EvaluateAsync(principal, request)).IsAllowed.Should().BeTrue(
                $"explicit operator:* wildcard grant should match {resourceType}.Read");
        }
    }

    [UnitTest]
    public async Task Evaluate_SpecificResourceTypeGrant_MatchesOnly()
    {
        _roleStore.AddGrant("executor", "operator:process", "*", "execute");
        var principal = CreatePrincipal("user-1", "executor");

        var allowed = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Process,
            Operation = OperatorOperation.Execute
        };
        (await _evaluator.EvaluateAsync(principal, allowed)).IsAllowed.Should().BeTrue();

        var denied = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Deployment,
            Operation = OperatorOperation.Execute
        };
        (await _evaluator.EvaluateAsync(principal, denied)).IsAllowed.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_SpecificResourceId_MatchesExact()
    {
        _roleStore.AddGrant("scoped", "operator:process", "proc-42", "execute");
        var principal = CreatePrincipal("user-1", "scoped");

        var matchingRequest = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Process,
            ResourceId = "proc-42",
            Operation = OperatorOperation.Execute
        };
        (await _evaluator.EvaluateAsync(principal, matchingRequest)).IsAllowed.Should().BeTrue();

        var nonMatchingRequest = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Process,
            ResourceId = "proc-99",
            Operation = OperatorOperation.Execute
        };
        (await _evaluator.EvaluateAsync(principal, nonMatchingRequest)).IsAllowed.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_NullResourceId_ScopedGrant_Denied()
    {
        _roleStore.AddGrant("scoped", "operator:process", "proc-42", "execute");
        var principal = CreatePrincipal("user-1", "scoped");

        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Process,
            ResourceId = null,
            Operation = OperatorOperation.Execute
        };

        (await _evaluator.EvaluateAsync(principal, request)).IsAllowed.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_NullResourceId_WildcardGrant_Allowed()
    {
        _roleStore.AddGrant("executor", "operator:process", "*", "execute");
        var principal = CreatePrincipal("user-1", "executor");

        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Process,
            ResourceId = null,
            Operation = OperatorOperation.Execute
        };

        (await _evaluator.EvaluateAsync(principal, request)).IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_NoRoles_Forbidden()
    {
        var principal = CreatePrincipal("user-1");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Catalog,
            Operation = OperatorOperation.Discover
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_UnrecognizedServiceString_DeniesGracefully()
    {
        _roleStore.AddGrant("tester", "unknown-service", "*", "read");
        var principal = CreatePrincipal("user-1", "tester");

        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Catalog,
            Operation = OperatorOperation.Read
        };

        (await _evaluator.EvaluateAsync(principal, request)).IsAllowed.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_WildcardOperationGrant_MatchesAllOperations()
    {
        _roleStore.AddGrant("full-process", "operator:process", "*", "*");
        var principal = CreatePrincipal("user-1", "full-process");

        foreach (var op in Enum.GetValues<OperatorOperation>())
        {
            var request = new OperatorAuthorizationRequest
            {
                ResourceType = OperatorResourceType.Process,
                Operation = op
            };

            (await _evaluator.EvaluateAsync(principal, request)).IsAllowed.Should().BeTrue(
                $"wildcard operation grant should match Process.{op}");
        }
    }

    [UnitTest]
    public async Task Evaluate_CaseInsensitiveConventionMapping_Works()
    {
        _roleStore.AddGrant("caser", "operator:Catalog", "*", "Discover");
        var principal = CreatePrincipal("user-1", "caser");

        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Catalog,
            Operation = OperatorOperation.Discover
        };

        (await _evaluator.EvaluateAsync(principal, request)).IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_MultipleRoles_CombinesPermissions()
    {
        _roleStore.AddGrant("reader", "operator:catalog", "*", "read");
        _roleStore.AddGrant("executor", "operator:process", "*", "execute");
        var principal = CreatePrincipal("user-1", "reader", "executor");

        (await _evaluator.EvaluateAsync(principal, new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Catalog,
            Operation = OperatorOperation.Read
        })).IsAllowed.Should().BeTrue();

        (await _evaluator.EvaluateAsync(principal, new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Process,
            Operation = OperatorOperation.Execute
        })).IsAllowed.Should().BeTrue();

        (await _evaluator.EvaluateAsync(principal, new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Deployment,
            Operation = OperatorOperation.Publish
        })).IsAllowed.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_BaselineProcessExecuteGrant_DoesNotMatchMutatingExecution()
    {
        _roleStore.AddGrant("analyst", "operator:process", "*", "execute");
        var principal = CreatePrincipal("user-1", "analyst");

        var baselineDecision = await _evaluator.EvaluateAsync(principal, new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Process,
            Operation = OperatorOperation.Execute
        });
        var mutatingDecision = await _evaluator.EvaluateAsync(principal, new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Process,
            Operation = OperatorOperation.ExecuteMutatingProcess
        });

        baselineDecision.IsAllowed.Should().BeTrue();
        mutatingDecision.IsAllowed.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_StandardRoleClaim_AdminBypassed()
    {
        var principal = CreatePrincipalWithStandardRoleClaim("user-1", "admin");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Deployment,
            Operation = OperatorOperation.Publish
        };

        (await _evaluator.EvaluateAsync(principal, request)).IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_StandardRoleClaim_GrantMatched()
    {
        _roleStore.AddGrant("operator", "operator:process", "*", "execute");
        var principal = CreatePrincipalWithStandardRoleClaim("user-1", "operator");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Process,
            Operation = OperatorOperation.Execute
        };

        (await _evaluator.EvaluateAsync(principal, request)).IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_MixedRoleClaims_CombinesPermissions()
    {
        _roleStore.AddGrant("reader", "operator:catalog", "*", "read");
        _roleStore.AddGrant("executor", "operator:process", "*", "execute");

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, "user-1"),
            new("roles", "reader"),
            new(ClaimTypes.Role, "executor")
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestScheme"));

        (await _evaluator.EvaluateAsync(principal, new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Catalog,
            Operation = OperatorOperation.Read
        })).IsAllowed.Should().BeTrue();

        (await _evaluator.EvaluateAsync(principal, new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Process,
            Operation = OperatorOperation.Execute
        })).IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_PublicWorkspaceRead_UnauthenticatedAllowed()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity());
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Workspace,
            Operation = OperatorOperation.Read,
            WorkspaceVisibility = WorkspaceVisibility.Public,
            ResourceId = "ws-public-1"
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_PublicWorkspaceDiscover_UnauthenticatedAllowed()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity());
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Workspace,
            Operation = OperatorOperation.Discover,
            WorkspaceVisibility = WorkspaceVisibility.Public
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_PublicWorkspaceCreate_UnauthenticatedRequiresAuth()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity());
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Workspace,
            Operation = OperatorOperation.Create,
            WorkspaceVisibility = WorkspaceVisibility.Public
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeTrue();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(OperatorOperation.Create)]
    [InlineData(OperatorOperation.Execute)]
    [InlineData(OperatorOperation.Promote)]
    [InlineData(OperatorOperation.Publish)]
    public async Task Evaluate_PublicWorkspaceMutation_AuthenticatedWithGrant_Denied(OperatorOperation operation)
    {
        _roleStore.AddGrant("operator", "operator:workspace", "*", "*");
        var principal = CreatePrincipal("user-1", "operator");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Workspace,
            Operation = operation,
            WorkspaceVisibility = WorkspaceVisibility.Public,
            ResourceId = "ws-public-1"
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_SharedWorkspace_MatchingScope_Allowed()
    {
        _roleStore.AddGrant("operator", "operator:workspace", "*", "read");
        var principal = CreatePrincipalWithScopeClaim("user-1", "team-alpha", "operator");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Workspace,
            Operation = OperatorOperation.Read,
            WorkspaceVisibility = WorkspaceVisibility.Shared,
            WorkspaceScopeId = "team-alpha"
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_SharedWorkspace_NonMatchingScope_Denied()
    {
        _roleStore.AddGrant("operator", "operator:workspace", "*", "read");
        var principal = CreatePrincipalWithScopeClaim("user-1", "team-alpha", "operator");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Workspace,
            Operation = OperatorOperation.Read,
            WorkspaceVisibility = WorkspaceVisibility.Shared,
            WorkspaceScopeId = "team-beta"
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_SharedWorkspace_MissingScopeId_Denied()
    {
        _roleStore.AddGrant("operator", "operator:workspace", "*", "read");
        var principal = CreatePrincipalWithScopeClaim("user-1", "team-alpha", "operator");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Workspace,
            Operation = OperatorOperation.Read,
            WorkspaceVisibility = WorkspaceVisibility.Shared,
            WorkspaceScopeId = null
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_Workspace_MissingVisibility_Denied()
    {
        _roleStore.AddGrant("operator", "operator:workspace", "*", "read");
        var principal = CreatePrincipal("user-1", "operator");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Workspace,
            Operation = OperatorOperation.Read,
            WorkspaceVisibility = null
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_OrganizationWorkspace_AuthenticatedWithGrant_Allowed()
    {
        _roleStore.AddGrant("operator", "operator:workspace", "*", "read");
        var principal = CreatePrincipal("user-1", "operator");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Workspace,
            Operation = OperatorOperation.Read,
            WorkspaceVisibility = WorkspaceVisibility.Organization
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_ApiKeyPrincipal_LooksUpGrantsUnderApiKeyId()
    {
        // API-key principals carry neither NameIdentifier nor "sub"
        // (ApiKeyAuthenticationHandler stamps Name/Role/api_key_id/api_key_name). Collapsing
        // every API-key caller onto the same empty subject id would mean per-key grants never
        // match and a role-level grant authorizes every scoped key. The grant-lookup subject
        // must be the api_key_id, mirroring StudioAuthorizationService.ResolveCallerId so
        // ownership ids and grant-subject ids agree.
        _roleStore.AddGrant("scoped-api-key", "operator:process", "*", "execute");
        var principal = CreateApiKeyPrincipal("key-1111", "alice-key", "scoped-api-key");

        var decision = await _evaluator.EvaluateAsync(principal, new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Process,
            Operation = OperatorOperation.Execute,
            ResourceId = "proc-1"
        });

        decision.IsAllowed.Should().BeTrue();
        _roleStore.LastRequestedUserId.Should().Be("key-1111");
    }

    [UnitTest]
    public async Task Evaluate_ApiKeyPrincipal_WithoutKeyId_FallsBackToApiKeyName()
    {
        _roleStore.AddGrant("scoped-api-key", "operator:process", "*", "execute");
        var principal = CreateApiKeyPrincipal(apiKeyId: null, apiKeyName: "alice-key", "scoped-api-key");

        var decision = await _evaluator.EvaluateAsync(principal, new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Process,
            Operation = OperatorOperation.Execute,
            ResourceId = "proc-1"
        });

        decision.IsAllowed.Should().BeTrue();
        _roleStore.LastRequestedUserId.Should().Be("alice-key");
    }

    [UnitTest]
    public async Task Evaluate_NameIdentifierTakesPrecedenceOverApiKeyClaims()
    {
        _roleStore.AddGrant("operator", "operator:process", "*", "execute");
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, "user-1"),
            new("api_key_id", "key-1111"),
            new("roles", "operator")
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestScheme"));

        var decision = await _evaluator.EvaluateAsync(principal, new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Process,
            Operation = OperatorOperation.Execute,
            ResourceId = "proc-1"
        });

        decision.IsAllowed.Should().BeTrue();
        _roleStore.LastRequestedUserId.Should().Be("user-1");
    }

    [UnitTest]
    public async Task Evaluate_ScopedAdminReadKey_AllowedForJobRead()
    {
        // A key minted with only admin:read authenticates with
        // role "scoped-admin-key", never "admin", so the operator-RBAC role-store
        // lookup below has no grant for it and must not be the last word on Read.
        var principal = CreateScopedAdminKeyPrincipal("admin:read");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Job,
            Operation = OperatorOperation.Read
        };

        (await _evaluator.EvaluateAsync(principal, request)).IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_ScopedAdminReadApproveKey_AllowedForJobRead()
    {
        var principal = CreateScopedAdminKeyPrincipal("admin:read", "admin:approve");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Job,
            Operation = OperatorOperation.Read
        };

        (await _evaluator.EvaluateAsync(principal, request)).IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public async Task Evaluate_ScopedAdminReadKey_DeniedForJobExecute()
    {
        // The read bypass must not widen to Execute (job cancel/retry): only
        // admin:write/admin:manage confer the full "admin" role.
        var principal = CreateScopedAdminKeyPrincipal("admin:read");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Job,
            Operation = OperatorOperation.Execute
        };

        var decision = await _evaluator.EvaluateAsync(principal, request);

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_ScopedAdminWriteKey_AllowedForPublishedServicePublish_ReadKeyDenied()
    {
        var writePrincipal = CreateScopedAdminKeyPrincipal("admin:write", "agent");
        var readPrincipal = CreateScopedAdminKeyPrincipal("admin:read", "agent");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.PublishedService,
            Operation = OperatorOperation.Publish
        };

        (await _evaluator.EvaluateAsync(writePrincipal, request)).IsAllowed.Should().BeTrue();
        (await _evaluator.EvaluateAsync(readPrincipal, request)).IsAllowed.Should().BeFalse();
    }

    [UnitTest]
    public async Task Evaluate_ScopedNonAdminKey_DeniedForJobRead()
    {
        // A genuinely non-admin scoped key (e.g. layer-scoped write) carries neither
        // the "admin" nor "scoped-admin-key" role and must stay denied.
        _roleStore.AddGrant("scoped-api-key", "operator:workspace", "*", "read");
        var principal = CreatePrincipal("user-1", "scoped-api-key");
        var request = new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Job,
            Operation = OperatorOperation.Read
        };

        (await _evaluator.EvaluateAsync(principal, request)).IsAllowed.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("read:*")]
    [InlineData("read:parcels")]
    [InlineData(null)]
    public async Task Evaluate_ScopedAdminReadKey_AllowedOnlyForReadsAndCatalogDiscovery(string? readGrant)
    {
        string[] grants = readGrant is null ? ["agent", "admin:read"] : ["agent", "admin:read", readGrant];

        var allowed = await AllowedRequestsAsync(CreateScopedAdminKeyPrincipal(grants));

        allowed.Should().BeEquivalentTo(Enum.GetValues<OperatorResourceType>()
            .Select(static resourceType => (resourceType, OperatorOperation.Read))
            .Append((OperatorResourceType.Catalog, OperatorOperation.Discover)));
    }

    [UnitTheory]
    [InlineData("read:*")]
    [InlineData("read:parcels")]
    [InlineData("read:parcels/roads")]
    public async Task Evaluate_ReadGrantKey_AllowedOnlyForCatalogDiscovery(string readGrant)
    {
        var allowed = await AllowedRequestsAsync(CreateScopedKeyPrincipal("agent", readGrant));

        allowed.Should().Equal((OperatorResourceType.Catalog, OperatorOperation.Discover));
    }

    [UnitTheory]
    [InlineData("agent")]
    [InlineData("ops:read")]
    [InlineData("execute:parcels/buffer")]
    [InlineData("read:")]
    [InlineData("read:*/roads")]
    public async Task Evaluate_KeyWithoutAUsableReadGrant_IsRefusedCatalogDiscovery(string grant)
    {
        (await AllowedRequestsAsync(CreateScopedKeyPrincipal("agent", grant))).Should().BeEmpty();
    }

    [UnitTest]
    public async Task Evaluate_ReadPermissionWithoutAKeyRole_IsRefusedCatalogDiscovery()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "user-1"), new Claim(ClaimTypes.Role, "viewer"), new Claim("permission", "read:*")],
            "TestScheme"));

        (await AllowedRequestsAsync(principal)).Should().BeEmpty();
    }

    private async Task<List<(OperatorResourceType ResourceType, OperatorOperation Operation)>> AllowedRequestsAsync(ClaimsPrincipal principal)
    {
        var allowed = new List<(OperatorResourceType, OperatorOperation)>();
        foreach (var resourceType in Enum.GetValues<OperatorResourceType>())
        {
            foreach (var operation in Enum.GetValues<OperatorOperation>())
            {
                var request = new OperatorAuthorizationRequest { ResourceType = resourceType, Operation = operation };
                if ((await _evaluator.EvaluateAsync(principal, request)).IsAllowed)
                {
                    allowed.Add((resourceType, operation));
                }
            }
        }

        return allowed;
    }

    private static ClaimsPrincipal CreateScopedKeyPrincipal(params string[] permissions)
        => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, LayerScopedWriteKey.ScopedKeyRole),
                new Claim(ClaimTypes.Role, LayerScopedWriteKey.ScopedKeyRole),
                .. LayerScopedWriteKey.KeyClaims("key-scoped", "reader", permissions),
            ],
            "TestScheme"));

    private static ClaimsPrincipal CreateScopedAdminKeyPrincipal(params string[] permissions)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, "scoped-admin-key"),
            new(ClaimTypes.Role, AdminApiKeyPermission.ScopedAdminRole),
            new("api_key_id", "key-scoped-admin"),
        };

        foreach (var permission in permissions)
        {
            claims.Add(new Claim(AdminApiKeyPermission.PermissionClaimType, permission));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestScheme"));
    }

    [UnitTest]
    public async Task Evaluate_PersonalWorkspace_ApiKeyOwnerAllowed()
    {
        // The same resolved subject id is used for personal-workspace ownership, so an API-key
        // principal can own a personal workspace under its api_key_id.
        _roleStore.AddGrant("scoped-api-key", "operator:workspace", "*", "read");
        var principal = CreateApiKeyPrincipal("key-1111", "alice-key", "scoped-api-key");

        var decision = await _evaluator.EvaluateAsync(principal, new OperatorAuthorizationRequest
        {
            ResourceType = OperatorResourceType.Workspace,
            Operation = OperatorOperation.Read,
            WorkspaceVisibility = WorkspaceVisibility.Personal,
            WorkspaceOwnerId = "key-1111"
        });

        decision.IsAllowed.Should().BeTrue();
    }

    private static ClaimsPrincipal CreateApiKeyPrincipal(string? apiKeyId, string? apiKeyName, params string[] roles)
    {
        // Mirrors the claim shape ApiKeyAuthenticationHandler stamps for a scoped key:
        // Name + role + api_key_id/api_key_name, and no NameIdentifier or "sub".
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, apiKeyName ?? "scoped-api-key")
        };

        if (apiKeyId is not null)
        {
            claims.Add(new Claim("api_key_id", apiKeyId));
        }

        if (apiKeyName is not null)
        {
            claims.Add(new Claim("api_key_name", apiKeyName));
        }

        foreach (var role in roles)
        {
            claims.Add(new Claim("roles", role));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestScheme"));
    }

    private static ClaimsPrincipal CreatePrincipalWithScopeClaim(string userId, string scopeGroup, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId),
            new("groups", scopeGroup)
        };

        foreach (var role in roles)
        {
            claims.Add(new Claim("roles", role));
        }

        var identity = new ClaimsIdentity(claims, "TestScheme");
        return new ClaimsPrincipal(identity);
    }

    private static ClaimsPrincipal CreatePrincipal(string userId, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId)
        };

        foreach (var role in roles)
        {
            claims.Add(new Claim("roles", role));
        }

        var identity = new ClaimsIdentity(claims, "TestScheme");
        return new ClaimsPrincipal(identity);
    }

    private static ClaimsPrincipal CreatePrincipalWithStandardRoleClaim(string userId, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId)
        };

        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var identity = new ClaimsIdentity(claims, "TestScheme");
        return new ClaimsPrincipal(identity);
    }

    // Minimal scope factory that hands out the supplied role store, mirroring how the
    // evaluator resolves IRoleStore from a per-call scope without a full DI container.
    private sealed class SingleStoreScopeFactory(IRoleStore store)
        : IServiceScopeFactory, IServiceScope, IServiceProvider
    {
        public IServiceScope CreateScope() => this;

        public IServiceProvider ServiceProvider => this;

        public object? GetService(Type serviceType)
            => serviceType == typeof(IRoleStore) ? store : null;

        public void Dispose()
        {
        }
    }

    private sealed class TestRoleStore : IRoleStore
    {
        private readonly Dictionary<string, List<PermissionGrant>> _roleGrants = new(StringComparer.OrdinalIgnoreCase);

        public string? LastRequestedUserId { get; private set; }

        public void AddGrant(string roleName, string service, string layer, string operation)
        {
            if (!_roleGrants.TryGetValue(roleName, out var grants))
            {
                grants = [];
                _roleGrants[roleName] = grants;
            }

            grants.Add(new PermissionGrant { Service = service, Layer = layer, Operation = operation });
        }

        public Task<EffectivePermissions> GetEffectivePermissionsAsync(
            string userId, IReadOnlyList<string> roles, CancellationToken cancellationToken = default)
        {
            LastRequestedUserId = userId;
            var permissions = roles
                .Where(r => _roleGrants.ContainsKey(r))
                .SelectMany(r => _roleGrants[r])
                .ToList();

            return Task.FromResult(new EffectivePermissions
            {
                UserId = userId,
                Roles = roles,
                Permissions = permissions
            });
        }

        public Task<IReadOnlyList<RoleDefinition>> ListRolesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RoleDefinition>>([]);

        public Task<RoleDefinition?> GetRoleAsync(Guid roleId, CancellationToken cancellationToken = default)
            => Task.FromResult<RoleDefinition?>(null);

        public Task<RoleDefinition> CreateRoleAsync(RoleDefinition role, CancellationToken cancellationToken = default)
            => Task.FromResult(role);

        public Task<RoleDefinition?> UpdateRoleAsync(RoleDefinition role, CancellationToken cancellationToken = default)
            => Task.FromResult<RoleDefinition?>(role);

        public Task<bool> DeleteRoleAsync(Guid roleId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<IReadOnlyList<PermissionGrant>> GetPermissionsAsync(Guid roleId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PermissionGrant>>([]);

        public Task<IReadOnlyList<PermissionGrant>> SetPermissionsAsync(
            Guid roleId, IReadOnlyList<PermissionGrant> permissions, CancellationToken cancellationToken = default)
            => Task.FromResult(permissions);
    }
}
