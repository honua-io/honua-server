// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Infrastructure.Authentication;

public sealed class ApiKeyAuthenticationFailureTests
{
    [UnitTest]
    public void EndpointJudgingItsOwnApiKeyHeader_StillRefusesACredentialRefusedElsewhere()
    {
        var headerRefused = ContextOnCallbackEndpoint();
        ApiKeyAuthenticationFailure.Mark(headerRefused);

        var otherTransportRefused = ContextOnCallbackEndpoint();
        ApiKeyAuthenticationFailure.MarkRefusedCredential(otherTransportRefused);

        ApiKeyAuthenticationFailure.HasFailure(headerRefused).Should().BeFalse("the endpoint judges X-API-Key itself");
        ApiKeyAuthenticationFailure.HasFailure(otherTransportRefused).Should().BeTrue();
    }

    [UnitTest]
    public void Clear_RemovesEveryRefusal()
    {
        var context = new DefaultHttpContext();
        ApiKeyAuthenticationFailure.Mark(context);
        ApiKeyAuthenticationFailure.MarkRefusedCredential(context);

        ApiKeyAuthenticationFailure.Clear(context);

        ApiKeyAuthenticationFailure.HasFailure(context).Should().BeFalse();
    }

    private static DefaultHttpContext ContextOnCallbackEndpoint()
    {
        var context = new DefaultHttpContext();
        context.SetEndpoint(new Endpoint(
            static _ => Task.CompletedTask,
            new EndpointMetadataCollection(new EndpointValidatesApiKeyHeader()),
            "callback"));
        return context;
    }
}
