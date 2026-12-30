// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using AccessDecision = Honua.Core.Features.Security.Domain.AccessDecision;

namespace Honua.Server.Tests.Features.Admin;

// Decides access to a Layer as the server does, except for the caller that a test takes it away from.
internal sealed class RefusableLayerAccess : IAccessPolicyEvaluator
{
    private readonly AccessPolicyEvaluator _server = new();

    public Func<ClaimsPrincipal, bool> IsRefused { get; set; } = static _ => false;

    public Task<AccessDecision> EvaluateAsync(ClaimsPrincipal principal, string resource, string action)
        => _server.EvaluateAsync(principal, resource, action);

    public AccessDecision Evaluate(ClaimsPrincipal principal, string resource, string action)
        => _server.Evaluate(principal, resource, action);

    public Task<AccessDecision> EvaluateAsync(
        ClaimsPrincipal principal, AccessPolicy? layerPolicy, AccessPolicy? servicePolicy, object? scope = null)
        => Task.FromResult(Evaluate(principal, layerPolicy, servicePolicy, scope));

    public AccessDecision Evaluate(
        ClaimsPrincipal principal, AccessPolicy? layerPolicy, AccessPolicy? servicePolicy, object? scope = null)
        => IsRefused(principal)
            ? AccessDecision.Forbidden("The test took this Layer away from the caller.")
            : _server.Evaluate(principal, layerPolicy, servicePolicy, scope);
}
