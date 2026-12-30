// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Security.Abstractions;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class ScheduledTickAuthorizationTests
{
    [UnitTheory]
    [SecurityTest]
    [InlineData("aws:secretsmanager:arn:aws:secretsmanager:us-east-1:123456789012:secret:tick")]
    [InlineData("vault:secret/data/scheduled-tick")]
    [InlineData("env:HONUA_TEST_MISSING_TICK_TOKEN_XYZ")]
    public async Task CheckAuthorizationAsync_UnresolvedSecretReference_FailsClosedWith503EvenWhenLiteralPresented(string reference)
    {
        var request = CreateRequest(token: reference);

        var result = await ScheduledTickEndpoints.CheckAuthorizationAsync(request, reference);

        result.Should().NotBeNull();
        StatusOf(result!).Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [UnitTest]
    [SecurityTest]
    public async Task CheckAuthorizationAsync_ResolvesSecretReferenceViaSecretProvider_AndRejectsLiteralReference()
    {
        const string reference = "aws:secretsmanager:scheduled-tick-token";
        const string resolved = "resolved-scheduled-tick-secret";
        var secretProvider = Substitute.For<ISecretProvider>();
        secretProvider.IsSecretReference(reference).Returns(true);
        secretProvider.GetSecretAsync(reference, Arg.Any<CancellationToken>()).Returns(resolved);

        var literalResult = await ScheduledTickEndpoints.CheckAuthorizationAsync(
            CreateRequest(token: reference, secretProvider: secretProvider), reference);
        literalResult.Should().NotBeNull();
        StatusOf(literalResult!).Should().Be(StatusCodes.Status403Forbidden);

        var validResult = await ScheduledTickEndpoints.CheckAuthorizationAsync(
            CreateRequest(token: resolved, secretProvider: secretProvider), reference);
        validResult.Should().BeNull();
    }

    [UnitTest]
    [SecurityTest]
    public async Task CheckAuthorizationAsync_EnvSecretReference_ResolvesAndRejectsLiteral()
    {
        var envName = $"HONUA_TEST_TICK_TOKEN_{Guid.NewGuid():N}";
        const string resolved = "env-resolved-tick-secret";
        Environment.SetEnvironmentVariable(envName, resolved);
        try
        {
            var reference = $"env:{envName}";
            var literalResult = await ScheduledTickEndpoints.CheckAuthorizationAsync(CreateRequest(token: reference), reference);
            literalResult.Should().NotBeNull();
            StatusOf(literalResult!).Should().Be(StatusCodes.Status403Forbidden);

            var validResult = await ScheduledTickEndpoints.CheckAuthorizationAsync(CreateRequest(token: resolved), reference);
            validResult.Should().BeNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    private static HttpRequest CreateRequest(string? token = null, ISecretProvider? secretProvider = null)
    {
        var context = new DefaultHttpContext();
        if (secretProvider is not null)
        {
            var services = new ServiceCollection();
            services.AddSingleton(secretProvider);
            context.RequestServices = services.BuildServiceProvider();
        }

        if (token is not null)
        {
            context.Request.Headers[ScheduledTickEndpoints.TokenHeader] = token;
        }

        return context.Request;
    }

    private static int StatusOf(IResult result)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOptions<JsonOptions>>(Options.Create(new JsonOptions()));
        services.AddLogging();
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Response.Body = Stream.Null;
        result.ExecuteAsync(context).GetAwaiter().GetResult();
        return context.Response.StatusCode;
    }
}
