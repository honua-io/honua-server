// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class OperationGatewayAutonomyTests
{
    [UnitTest]
    public async Task RouteRemediationAsync_WhenAutonomousExecutionThrows_LogsExceptionWithoutLeakingMessage()
    {
        const string secret = "sql-secret-execution-detail";
        using var capture = new LogEventCapture();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(capture));
        var evaluator = AutoApplyingEvaluator();
        var invoker = Substitute.For<IOperationInvoker>();
        invoker.SubmitAsync(Arg.Any<OperationRequest>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<OperationHandle>(new InvalidOperationException(secret)));
        var sut = BuildGatewayWithLogger(
            invoker,
            RecordingConvergence.Converged(),
            new AutonomyLogSetup(evaluator, loggerFactory.CreateLogger<OperationGateway>()));

        var act = () => sut.RouteRemediationAsync(Request());

        await act.Should().ThrowAsync<InvalidOperationException>();
        capture.Events.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Error
            && entry.Exception is InvalidOperationException
            && entry.Exception.Message == secret);
        evaluator.LastMessage.Should().Be("Autonomous execution failed (InvalidOperationException).");
        evaluator.LastMessage.Should().NotContain(secret);
    }

    [UnitTest]
    public async Task RouteRemediationAsync_WhenVerificationThrows_LogsExceptionAndHidesSecretFromOutcome()
    {
        const string secret = "sql-secret-verification-detail";
        using var capture = new LogEventCapture();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(capture));
        var sut = BuildGatewayWithLogger(
            CompletedInvoker(),
            new ThrowingConvergence(verifyException: new TimeoutException(secret)),
            new AutonomyLogSetup(AutoApplyingEvaluator(), loggerFactory.CreateLogger<OperationGateway>()));

        var result = await sut.RouteRemediationAsync(Request());

        result.Outcome.Should().Be(OperationGatewayOutcome.Indeterminate);
        result.Message.Should().Contain("Post-action verification could not complete (TimeoutException).");
        result.Message.Should().NotContain(secret);
        capture.Events.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning
            && entry.Exception is TimeoutException
            && entry.Exception.Message == secret);
    }

    [UnitTest]
    public async Task RouteRemediationAsync_WhenCompensationThrows_LogsExceptionAndHidesSecretFromOutcome()
    {
        const string secret = "sql-secret-compensation-detail";
        using var capture = new LogEventCapture();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(capture));
        var sut = BuildGatewayWithLogger(
            CompletedInvoker(),
            new ThrowingConvergence(compensateException: new InvalidOperationException(secret)),
            new AutonomyLogSetup(AutoApplyingEvaluator(), loggerFactory.CreateLogger<OperationGateway>()));

        var result = await sut.RouteRemediationAsync(Request());

        result.Outcome.Should().Be(OperationGatewayOutcome.Indeterminate);
        result.Message.Should().Contain("Compensation could not complete (InvalidOperationException).");
        result.Message.Should().NotContain(secret);
        capture.Events.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Error
            && entry.Exception is InvalidOperationException
            && entry.Exception.Message == secret);
    }

    private sealed record AutonomyLogSetup(IOpsAutonomyEvaluator Evaluator, ILogger<OperationGateway> Logger);

    private static IOperationInvoker CompletedInvoker()
    {
        var invoker = Substitute.For<IOperationInvoker>();
        var now = DateTimeOffset.UtcNow;
        invoker.SubmitAsync(Arg.Any<OperationRequest>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new OperationHandle
            {
                OperationInstanceId = $"opinst-{FindingId}",
                OperationId = "admin.config-change",
                CorrelationId = $"corr-{FindingId}",
                JobId = "op-log-1",
                Status = OperationHandleStatus.Completed,
                CreatedAt = now,
                UpdatedAt = now,
            }));
        return invoker;
    }

    private static OperationGateway BuildGatewayWithLogger(
        IOperationInvoker invoker,
        IAutonomousOperationConvergence convergence,
        AutonomyLogSetup setup)
    {
        var store = new MultiProposalStore();
        var ladder = Substitute.For<IGuardrailLadder>();
        ladder.Resolve(OperationClass.AdminConfigChange).Returns(RequiresApprovalDecision());
        ladder.Resolve(OperationClass.AdminConfigChange, RedriveAction).Returns(RequiresApprovalDecision());

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<Honua.Core.Features.AuditLog.Abstractions.IAuditLog>(_ => new RecordingAuditLog());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(invoker);
        services.AddScoped(_ => setup.Evaluator);
        services.AddScoped(_ => convergence);
        var provider = services.BuildServiceProvider();

        return new OperationGateway(
            ladder,
            store,
            provider.GetRequiredService<IServiceScopeFactory>(),
            new NullProposalNotifier(),
            setup.Logger);
    }

    private sealed class NullProposalNotifier : IProposalNotifier
    {
        public Task NotifyPendingAsync(OperationProposal proposal, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task NotifyResolvedAsync(OperationProposal proposal, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class ThrowingConvergence(
        Exception? verifyException = null,
        Exception? compensateException = null) : IAutonomousOperationConvergence
    {
        public bool CanHandle(OperationGatewayRequest request) => true;

        public bool SupportsCompensation(OperationGatewayRequest request) => true;

        public Task<AutonomousVerificationResult> VerifyAsync(
            OperationGatewayRequest request,
            string? executionOperationId,
            CancellationToken cancellationToken = default)
            => verifyException is not null
                ? Task.FromException<AutonomousVerificationResult>(verifyException)
                : Task.FromResult(new AutonomousVerificationResult(AutonomousVerificationState.Failed, "did not converge"));

        public Task<AutonomousCompensationResult> CompensateAsync(
            OperationGatewayRequest request,
            string? executionOperationId,
            CancellationToken cancellationToken = default)
            => compensateException is not null
                ? Task.FromException<AutonomousCompensationResult>(compensateException)
                : Task.FromResult(new AutonomousCompensationResult(AutonomousCompensationState.NotSupported, "not supported"));
    }
}
