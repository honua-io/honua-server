// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Security;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.Infrastructure.Validation;

namespace Honua.Server.Tests.Features.Security;

public sealed class AccessPolicyEvaluatorTests
{
    private readonly AccessPolicyEvaluator _evaluator = new();

    [Fact]
    public void Evaluate_WithNoPolicies_AnonymousPrincipal_RequiresAuth()
    {
        var decision = _evaluator.Evaluate(
            new ClaimsPrincipal(new ClaimsIdentity()),
            layerPolicy: null,
            servicePolicy: null);

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_WithRestrictedLayerPolicy_AnonymousPrincipal_RequiresAuth()
    {
        var decision = _evaluator.Evaluate(
            new ClaimsPrincipal(new ClaimsIdentity()),
            new AccessPolicy { AllowAnonymous = false },
            servicePolicy: null);

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_WithPermissiveLayerAndRestrictedService_DeniesAnonymousRead()
    {
        var decision = _evaluator.Evaluate(
            new ClaimsPrincipal(new ClaimsIdentity()),
            new AccessPolicy { AllowAnonymous = true },
            new AccessPolicy { AllowedRoles = ["service-reader"] });

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_WithConflictingRoles_RequiresBothPolicies()
    {
        var principal = new ClaimsPrincipal(
            new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "test-user"), new Claim(ClaimTypes.Role, "layer-reader")],
                authenticationType: "Test"));

        var decision = _evaluator.Evaluate(
            principal,
            new AccessPolicy { AllowedRoles = ["layer-reader"] },
            new AccessPolicy { AllowedRoles = ["service-reader"] });

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData(AccessScope.Read)]
    [InlineData(AccessScope.Write)]
    public void Evaluate_RoleListsTheAdministratorLacks_AdministratorPasses(AccessScope scope)
    {
        var policy = new AccessPolicy { AllowedRoles = ["viewer"], AllowedWriteRoles = ["editor"] };

        var decision = _evaluator.Evaluate(Principal(new Claim(ClaimTypes.Role, "admin")), policy, policy, scope);

        decision.IsAllowed.Should().BeTrue();
    }

    [UnitTest]
    public void Evaluate_RoleList_ReadOnlyAdministrativeKeyStillRefused()
    {
        var decision = _evaluator.Evaluate(
            Principal(new Claim(ClaimTypes.Role, "admin"), new Claim(AdminApiKeyPermission.PermissionClaimType, "admin:read")),
            new AccessPolicy { AllowedRoles = ["viewer"] },
            servicePolicy: null);

        decision.IsAllowed.Should().BeFalse();
        decision.RequiresAuthentication.Should().BeFalse();
    }

    private static ClaimsPrincipal Principal(params Claim[] claims)
        => new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "test-user"), .. claims], authenticationType: "Test"));
}
