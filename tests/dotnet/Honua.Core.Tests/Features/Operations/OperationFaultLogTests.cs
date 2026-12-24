// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Core.Tests.OperationScopes;

public sealed class OperationFaultLogTests
{
    private const string OperationId = "service.publish";
    private const string Correlation = "corr-fault-log";
    private static readonly InvalidOperationException Cause = new("relation is locked");

    private readonly CapturingLogger _logger = new();
    private readonly IOperationExecutor _executor = Substitute.For<IOperationExecutor>();
    private readonly IOperationPolicyDecisionPoint _policy = Substitute.For<IOperationPolicyDecisionPoint>();
    private readonly VolatileOperationInstanceStore _instances = new();

    public OperationFaultLogTests()
    {
        _executor.OperationId.Returns(OperationId);
        _executor.ValidateAsync(default!, default).ReturnsForAnyArgs(new OperationValidation { IsValid = true, Status = "valid" });
        _policy.EvaluateAsync(default!, default!, default!, default).ReturnsForAnyArgs(new PolicyDecision { Kind = PolicyDecisionKind.Allow });
        _executor.SubmitAsync(default!, default!, default).ReturnsForAnyArgs(new OperationHandle
        {
            OperationInstanceId = "executor",
            OperationId = OperationId,
            CorrelationId = "executor",
            Status = OperationHandleStatus.Completed,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("validation")]
    [InlineData("policy evaluation")]
    [InlineData("actuation")]
    [InlineData("terminal audit")]
    [InlineData("acceptance")]
    public async Task SubmitAsync_StepThrows_LogsTheExceptionWithTheIdsOfTheHandle(string stage)
    {
        var audit = new FailingAuditLog(stage switch
        {
            "terminal audit" => "operation.completed",
            "acceptance" => "operation.accepted",
            _ => null,
        });
        if (stage == "validation")
        {
            _executor.ValidateAsync(default!, default).ReturnsForAnyArgs(Task.FromException<OperationValidation>(Cause));
        }
        else if (stage == "policy evaluation")
        {
            _policy.EvaluateAsync(default!, default!, default!, default).ReturnsForAnyArgs(Task.FromException<PolicyDecision>(Cause));
        }
        else if (stage == "actuation")
        {
            _executor.SubmitAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromException<OperationHandle>(Cause));
        }

        var handle = await SubmitAsync(audit);

        Assert.DoesNotContain(Cause.Message, handle.Reason, StringComparison.Ordinal);
        var logged = Assert.Single(_logger.Entries);
        Assert.Same(Cause, logged.Exception);
        Assert.Contains(stage, logged.Message, StringComparison.Ordinal);
        Assert.Contains(handle.OperationInstanceId, logged.Message, StringComparison.Ordinal);
        Assert.Contains(Correlation, logged.Message, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_OperationCompletes_LogsNothing()
    {
        var handle = await SubmitAsync(new FailingAuditLog(null));

        Assert.Equal(OperationHandleStatus.Completed, handle.Status);
        Assert.Empty(_logger.Entries);
    }

    private Task<OperationHandle> SubmitAsync(IAuditLog audit)
    {
        var catalog = Substitute.For<IOperationCatalog>();
        catalog.GetDescriptorAsync(default!, default).ReturnsForAnyArgs(Descriptor());
        var dispatcher = new OperationDispatcher(
            catalog, [_executor], _policy, TimeProvider.System, instanceStore: _instances, auditLog: audit, logger: _logger);
        return dispatcher.SubmitAsync(
            new OperationRequest { OperationId = OperationId },
            new OperationPolicyContext { PrincipalId = "operator", CorrelationId = Correlation, AuthorizationOutcome = "authorized" });
    }

    private static OperationDescriptor Descriptor() => new()
    {
        OperationId = OperationId,
        ProviderId = "test",
        Title = "Publish",
        Description = "Publish a layer",
        Category = "Publishing",
        ExecutionKind = OperationExecutionKind.Synchronous,
        ApprovalModel = OperationApprovalModel.None,
        Policy = new OperationPolicyMetadata
        {
            BlastRadiusClass = OperationBlastRadiusClass.ServiceScope,
            SideEffectClass = OperationSideEffectClass.CreatesMetadata,
            Determinism = OperationDeterminism.Deterministic,
            SupportsDryRun = false,
        },
    };

    private sealed class FailingAuditLog(string? failingAction) : IAuditLog
    {
        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
            => auditEvent.Action == failingAction ? Task.FromException<string?>(Cause) : Task.FromResult<string?>("audit-test");
    }

    private sealed class CapturingLogger : ILogger<OperationDispatcher>
    {
        public List<(string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((formatter(state, exception), exception));
    }
}
