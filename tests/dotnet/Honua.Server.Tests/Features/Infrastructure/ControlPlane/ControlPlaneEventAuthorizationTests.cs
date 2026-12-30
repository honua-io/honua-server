// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Security.Abstractions;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class ControlPlaneEventAuthorizationTests
{
    // ---- Fail-closed when no token is configured -------------------

    [Fact]
    public void CheckAuthorization_NoTokenConfigured_Returns503()
    {
        var request = Request();
        var config = Configuration(); // no token entries

        var result = ControlPlaneEventEndpoints.CheckAuthorization(request, config);

        result.Should().NotBeNull("an unconfigured deployment must not be accessible");
        StatusOf(result!).Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public void CheckAuthorization_TokenConfiguredViaControlPlaneKey_AndHeaderAbsent_Returns401()
    {
        var request = Request();
        var config = Configuration("ControlPlane:EventToken", "secret-token");

        var result = ControlPlaneEventEndpoints.CheckAuthorization(request, config);

        result.Should().NotBeNull();
        StatusOf(result!).Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public void CheckAuthorization_TokenConfiguredViaEnvVar_AndHeaderAbsent_Returns401()
    {
        var request = Request();
        var config = Configuration("HONUA_CONTROL_PLANE_EVENT_TOKEN", "secret-token");

        var result = ControlPlaneEventEndpoints.CheckAuthorization(request, config);

        result.Should().NotBeNull();
        StatusOf(result!).Should().Be(StatusCodes.Status401Unauthorized);
    }

    [Fact]
    public void CheckAuthorization_TokenConfigured_WrongTokenInHeader_Returns403()
    {
        const string correctToken = "correct-secret";
        var request = Request(token: "wrong-token");
        var config = Configuration("ControlPlane:EventToken", correctToken);

        var result = ControlPlaneEventEndpoints.CheckAuthorization(request, config);

        result.Should().NotBeNull();
        StatusOf(result!).Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public void CheckAuthorization_TokenConfigured_CorrectTokenInHeader_ReturnsNull()
    {
        const string token = "the-correct-token";
        var request = Request(token: token);
        var config = Configuration("ControlPlane:EventToken", token);

        var result = ControlPlaneEventEndpoints.CheckAuthorization(request, config);

        result.Should().BeNull("a correct token must be authorized");
    }

    [Fact]
    public void CheckAuthorization_TokenConfigured_CorrectTokenAsBearer_ReturnsNull()
    {
        const string token = "the-correct-bearer-token";
        var request = Request(bearerToken: token);
        var config = Configuration("ControlPlane:EventToken", token);

        var result = ControlPlaneEventEndpoints.CheckAuthorization(request, config);

        result.Should().BeNull("Bearer authorization header must be accepted alongside the named header");
    }

    [UnitTheory]
    [InlineData("aws:secretsmanager:arn:aws:secretsmanager:us-east-1:123456789012:secret:cp-token")]
    [InlineData("vault:secret/data/control-plane")]
    [InlineData("env:HONUA_TEST_MISSING_CP_TOKEN_XYZ")]
    public void CheckAuthorization_UnresolvedSecretReference_FailsClosedWith503EvenWhenLiteralPresented(string reference)
    {
        var request = Request(token: reference);
        var config = Configuration("ControlPlane:EventToken", reference);

        var result = ControlPlaneEventEndpoints.CheckAuthorization(request, config);

        result.Should().NotBeNull();
        StatusOf(result!).Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [UnitTest]
    public async Task CheckAuthorizationAsync_ResolvesSecretReferenceViaSecretProvider_AndRejectsLiteralReference()
    {
        const string reference = "aws:secretsmanager:control-plane-event-token";
        const string resolvedToken = "resolved-control-plane-secret";
        var secretProvider = Substitute.For<ISecretProvider>();
        secretProvider.IsSecretReference(reference).Returns(true);
        secretProvider.GetSecretAsync(reference, Arg.Any<CancellationToken>()).Returns(resolvedToken);

        var config = Configuration("ControlPlane:EventToken", reference);

        var literalResult = await ControlPlaneEventEndpoints.CheckAuthorizationAsync(
            Request(token: reference, secretProvider: secretProvider), config);
        literalResult.Should().NotBeNull();
        StatusOf(literalResult!).Should().Be(StatusCodes.Status403Forbidden);

        var resolvedResult = await ControlPlaneEventEndpoints.CheckAuthorizationAsync(
            Request(token: resolvedToken, secretProvider: secretProvider), config);
        resolvedResult.Should().BeNull();
    }

    [UnitTest]
    public async Task CheckAuthorizationAsync_SecretProviderFailure_FailsClosedWith503()
    {
        const string reference = "aws:secretsmanager:control-plane-event-token";
        var secretProvider = Substitute.For<ISecretProvider>();
        secretProvider.IsSecretReference(reference).Returns(true);
        secretProvider.GetSecretAsync(reference, Arg.Any<CancellationToken>())
            .Returns<string?>(_ => throw new InvalidOperationException("KMS unavailable"));

        var config = Configuration("ControlPlane:EventToken", reference);
        var result = await ControlPlaneEventEndpoints.CheckAuthorizationAsync(
            Request(token: reference, secretProvider: secretProvider), config);

        result.Should().NotBeNull();
        StatusOf(result!).Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [UnitTest]
    public void CheckAuthorization_EnvSecretReference_ResolvesFromEnvironment()
    {
        var envName = $"HONUA_TEST_CP_EVENT_TOKEN_{Guid.NewGuid():N}";
        const string resolvedToken = "env-resolved-control-plane-token";
        Environment.SetEnvironmentVariable(envName, resolvedToken);
        try
        {
            var config = Configuration("ControlPlane:EventToken", $"env:{envName}");
            ControlPlaneEventEndpoints.CheckAuthorization(Request(token: $"env:{envName}"), config)
                .Should().NotBeNull();
            ControlPlaneEventEndpoints.CheckAuthorization(Request(token: resolvedToken), config)
                .Should().BeNull();
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    // ---- helpers -----------------------------------------------------------

    private static HttpRequest Request(
        string? token = null,
        string? bearerToken = null,
        ISecretProvider? secretProvider = null)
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
            context.Request.Headers[ControlPlaneEventEndpoints.TokenHeader] = token;
        }

        if (bearerToken is not null)
        {
            context.Request.Headers["Authorization"] = $"Bearer {bearerToken}";
        }

        return context.Request;
    }

    private static IConfiguration Configuration(string? key = null, string? value = null)
    {
        var values = new Dictionary<string, string?>();
        if (key is not null)
        {
            values[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static int StatusOf(IResult result)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOptions<JsonOptions>>(Options.Create(new JsonOptions()));
        services.AddLogging();
        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider()
        };
        context.Response.Body = System.IO.Stream.Null;
        result.ExecuteAsync(context).GetAwaiter().GetResult();
        return context.Response.StatusCode;
    }
}
