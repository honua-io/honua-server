// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Server.Features.CloudDemo;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.CloudDemo;

public sealed class CloudDemoSecretReferenceTests
{
    [UnitTheory]
    [SecurityTest]
    [InlineData("aws:secretsmanager:arn:aws:secretsmanager:us-east-1:123456789012:secret:demo")]
    [InlineData("vault:secret/data/cloud-demo")]
    [InlineData("env:HONUA_TEST_MISSING_CLOUD_DEMO_TOKEN_XYZ")]
    public void CloudDemoConfiguration_SyncTokens_FailClosedOnUnresolvedSecretReferences(string reference)
    {
        var config = CreateConfig(resetToken: reference, writeToken: reference);

        CloudDemoConfiguration.ResetToken(config).Should().BeNull();
        CloudDemoConfiguration.WriteToken(config).Should().BeNull();
    }

    [UnitTest]
    [SecurityTest]
    public void CloudDemoConfiguration_SyncTokens_ResolveEnvReferences()
    {
        var resetEnv = $"HONUA_TEST_DEMO_RESET_{Guid.NewGuid():N}";
        var writeEnv = $"HONUA_TEST_DEMO_WRITE_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(resetEnv, "resolved-reset-value");
        Environment.SetEnvironmentVariable(writeEnv, "resolved-write-value");
        try
        {
            var config = CreateConfig(resetToken: $"env:{resetEnv}", writeToken: $"env:{writeEnv}");
            CloudDemoConfiguration.ResetToken(config).Should().Be("resolved-reset-value");
            CloudDemoConfiguration.WriteToken(config).Should().Be("resolved-write-value");
        }
        finally
        {
            Environment.SetEnvironmentVariable(resetEnv, null);
            Environment.SetEnvironmentVariable(writeEnv, null);
        }
    }

    [UnitTest]
    [SecurityTest]
    public async Task CloudDemoConfiguration_AsyncTokens_ResolveViaSecretProviderAndFailClosedOnFailure()
    {
        const string reference = "aws:secretsmanager:cloud-demo-token";
        var config = CreateConfig(resetToken: reference, writeToken: reference);

        var okProvider = Substitute.For<ISecretProvider>();
        okProvider.IsSecretReference(reference).Returns(true);
        okProvider.GetSecretAsync(reference, Arg.Any<CancellationToken>()).Returns("resolved-token");

        (await CloudDemoConfiguration.ResolveResetTokenAsync(config, okProvider)).Should().Be("resolved-token");
        (await CloudDemoConfiguration.ResolveWriteTokenAsync(config, okProvider)).Should().Be("resolved-token");

        var failingProvider = Substitute.For<ISecretProvider>();
        failingProvider.IsSecretReference(reference).Returns(true);
        failingProvider.GetSecretAsync(reference, Arg.Any<CancellationToken>())
            .Returns<string?>(_ => throw new InvalidOperationException("KMS offline"));

        (await CloudDemoConfiguration.ResolveResetTokenAsync(config, failingProvider)).Should().BeNull();
        (await CloudDemoConfiguration.ResolveWriteTokenAsync(config, failingProvider)).Should().BeNull();
    }

    [UnitTest]
    [SecurityTest]
    public async Task UseCloudDemoWritableFeatureGuard_UnresolvedSecretReference_Returns503EvenWhenLiteralPresented()
    {
        const string reference = "aws:secretsmanager:cloud-demo-write-token";
        var config = CreateConfig(writeToken: reference);
        var nextCalled = false;
        var middleware = BuildGuardMiddleware(config, secretProvider: null, () => nextCalled = true);

        var context = CreateWriteContext(config, secretProvider: null, presentedToken: reference);
        await middleware(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        nextCalled.Should().BeFalse();
    }

    [UnitTest]
    [SecurityTest]
    public async Task UseCloudDemoWritableFeatureGuard_ResolvedSecretReference_AllowsResolvedTokenAndRejectsLiteral()
    {
        const string reference = "aws:secretsmanager:cloud-demo-write-token";
        const string resolved = "resolved-demo-write-secret";
        var config = CreateConfig(writeToken: reference);
        var secretProvider = Substitute.For<ISecretProvider>();
        secretProvider.IsSecretReference(reference).Returns(true);
        secretProvider.GetSecretAsync(reference, Arg.Any<CancellationToken>()).Returns(resolved);

        var nextCalls = 0;
        var middleware = BuildGuardMiddleware(config, secretProvider, () => nextCalls++);

        var literalContext = CreateWriteContext(config, secretProvider, presentedToken: reference);
        await middleware(literalContext);
        literalContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        nextCalls.Should().Be(0);

        var validContext = CreateWriteContext(config, secretProvider, presentedToken: resolved);
        await middleware(validContext);
        validContext.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        nextCalls.Should().Be(1);
    }

    private static IConfiguration CreateConfig(string? resetToken = null, string? writeToken = null)
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CloudDemoServices:Enabled"] = "true",
            ["CloudDemoServices:AllowWrites"] = "true",
            ["CloudDemoServices:ResetToken"] = resetToken,
            ["CloudDemoServices:WriteToken"] = writeToken,
        }).Build();

    private static RequestDelegate BuildGuardMiddleware(
        IConfiguration config,
        ISecretProvider? secretProvider,
        Action onNext)
    {
        var services = new ServiceCollection();
        services.AddSingleton(config);
        if (secretProvider is not null)
        {
            services.AddSingleton(secretProvider);
        }

        var builder = new ApplicationBuilder(services.BuildServiceProvider());
        builder.UseCloudDemoWritableFeatureGuard();
        builder.Run(_ =>
        {
            onNext();
            return Task.CompletedTask;
        });
        return builder.Build();
    }

    private static DefaultHttpContext CreateWriteContext(
        IConfiguration config,
        ISecretProvider? secretProvider,
        string presentedToken)
    {
        var services = new ServiceCollection();
        services.AddSingleton(config);
        if (secretProvider is not null)
        {
            services.AddSingleton(secretProvider);
        }

        var context = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/rest/services/field-inspections-demo-writable/FeatureServer/0/applyEdits";
        context.Request.Headers[CloudDemoConfiguration.WriteTokenHeader] = presentedToken;
        context.Response.Body = new MemoryStream();
        return context;
    }
}
