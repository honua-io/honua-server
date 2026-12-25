// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Health;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Server.Features.Operations;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class OperationFaultLogRegistrationTests
{
    private const string OperationId = "admin.server.status";
    private const string Cause = "relation is locked";

    private readonly ErrorLogCapture _logs = new();

    [UnitTest]
    public async Task RegisteredDispatcher_StepThrows_LogsTheCause()
    {
        var policy = Substitute.For<IOperationPolicyDecisionPoint>();
        policy.EvaluateAsync(default!, default!, default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException(Cause));
        await using var provider = BuildProvider(services => services.AddSingleton(policy));
        await using var scope = provider.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<IOperationInvoker>().SubmitAsync(
            new OperationRequest { OperationId = OperationId }, new OperationPolicyContext());

        AssertLogged(typeof(OperationDispatcher), "policy evaluation");
    }

    [UnitTest]
    public async Task RegisteredEnvelopeFactory_StoreThrows_LogsTheCause()
    {
        var store = Substitute.For<IOperationInstanceStore>();
        store.TryCreateAsync(default!, default).ThrowsAsyncForAnyArgs(new InvalidOperationException(Cause));
        await using var provider = BuildProvider(services => services.AddSingleton(store));

        await provider.GetRequiredService<IOperationEnvelopeFactory>().CreateAcceptedAsync(OperationId, new OperationPolicyContext());

        AssertLogged(typeof(OperationEnvelopeFactory), "acceptance");
    }

    private ServiceProvider BuildProvider(Action<IServiceCollection> replace)
    {
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns("Test");
        var readiness = Substitute.For<IReadinessCheckService>();
        readiness.CheckReadinessAsync(default).ReturnsForAnyArgs(ReadinessResult.Ready());
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(_logs));
        services.AddSingleton(readiness);
        replace(services);
        services.AddOperationsToolset(new ConfigurationBuilder().Build(), environment);
        return services.BuildServiceProvider();
    }

    private void AssertLogged(Type category, string stage)
    {
        Assert.Contains($"{category.FullName}: Operation {OperationId} failed during {stage}.", _logs.Diagnostics, StringComparison.Ordinal);
        Assert.Contains(Cause, _logs.Diagnostics, StringComparison.Ordinal);
    }
}
