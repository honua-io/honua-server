// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using NSubstitute;
using NSubstitute.Core;
using AccessDecision = Honua.Core.Features.Security.Domain.AccessDecision;

namespace Honua.Server.Tests.Features.Admin;

// Decides access to a Layer as the server does, except for the caller that a test takes it away from.
internal sealed class RefusableLayerAccess
{
    private readonly AccessPolicyEvaluator _server = new();

    public RefusableLayerAccess()
    {
        Evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(call => _server.Evaluate(call.ArgAt<ClaimsPrincipal>(0), call.ArgAt<string>(1), call.ArgAt<string>(2)));
        Evaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(call => _server.EvaluateAsync(call.ArgAt<ClaimsPrincipal>(0), call.ArgAt<string>(1), call.ArgAt<string>(2)));
        Evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(EvaluatePolicies);
        Evaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(call => Task.FromResult(EvaluatePolicies(call)));
    }

    public IAccessPolicyEvaluator Evaluator { get; } = Substitute.For<IAccessPolicyEvaluator>();

    public Func<ClaimsPrincipal, bool> IsRefused { get; set; } = static _ => false;

    private AccessDecision EvaluatePolicies(CallInfo call)
        => IsRefused(call.ArgAt<ClaimsPrincipal>(0))
            ? AccessDecision.Forbidden("The test took this Layer away from the caller.")
            : _server.Evaluate(call.ArgAt<ClaimsPrincipal>(0), call.ArgAt<AccessPolicy?>(1), call.ArgAt<AccessPolicy?>(2), call.ArgAt<object?>(3));
}
