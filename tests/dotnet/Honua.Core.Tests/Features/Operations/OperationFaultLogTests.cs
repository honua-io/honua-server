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
    private IOperationInstanceStore _instances = new VolatileOperationInstanceStore();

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
        AssertLoggedOnce(Cause, stage);
        Assert.Contains(handle.OperationInstanceId, _logger.Entries[0].Message, StringComparison.Ordinal);
        Assert.Contains(Correlation, _logger.Entries[0].Message, StringComparison.Ordinal);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_OperationCompletes_LogsNothing()
    {
        var handle = await SubmitAsync(new FailingAuditLog(null));

        Assert.Equal(OperationHandleStatus.Completed, handle.Status);
        Assert.Empty(_logger.Entries);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_ExecutorTimesOut_LogsTheExceptionOnce()
    {
        var timeout = new TaskCanceledException("The request timed out.");
        _executor.SubmitAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromException<OperationHandle>(timeout));

        var handle = await SubmitAsync(new FailingAuditLog(null));

        Assert.Equal(OperationHandleStatus.Indeterminate, handle.Status);
        AssertLoggedOnce(timeout, "actuation");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_CallerCancelsDuringActuation_LogsNothing()
    {
        using var caller = new CancellationTokenSource();
        _executor.SubmitAsync(default!, default!, default).ReturnsForAnyArgs<Task<OperationHandle>>(async _ =>
        {
            await caller.CancelAsync();
            throw new OperationCanceledException(caller.Token);
        });

        var handle = await SubmitAsync(new FailingAuditLog(null), caller.Token);

        Assert.Equal(OperationHandleStatus.Indeterminate, handle.Status);
        Assert.Empty(_logger.Entries);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_TerminalAuditTimesOut_LogsTheExceptionOnce()
    {
        var timeout = new OperationCanceledException();

        var handle = await SubmitAsync(new FailingAuditLog("operation.completed") { Failure = timeout });

        Assert.Equal(OperationHandleStatus.Indeterminate, handle.Status);
        AssertLoggedOnce(timeout, "terminal audit");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task SubmitAsync_TerminalPersistenceTimesOut_LogsTheExceptionOnce()
    {
        var timeout = new OperationCanceledException();
        _instances = Substitute.For<IOperationInstanceStore>();
        _instances.TryCreateAsync(default!, default).ReturnsForAnyArgs(true);
        _instances.SetAsync(Arg.Is<OperationHandle>(handle => handle.Status == OperationHandleStatus.Completed), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(timeout));

        var handle = await SubmitAsync(new FailingAuditLog(null));

        Assert.Equal(OperationHandleStatus.Indeterminate, handle.Status);
        AssertLoggedOnce(timeout, "terminal persistence");
    }

    private void AssertLoggedOnce(Exception cause, string stage)
    {
        var logged = Assert.Single(_logger.Entries);
        Assert.Same(cause, logged.Exception);
        Assert.Contains(stage, logged.Message, StringComparison.Ordinal);
    }

    private Task<OperationHandle> SubmitAsync(IAuditLog audit, CancellationToken cancellationToken = default)
    {
        var catalog = Substitute.For<IOperationCatalog>();
        catalog.GetDescriptorAsync(default!, default).ReturnsForAnyArgs(Descriptor());
        var dispatcher = new OperationDispatcher(
            catalog, [_executor], _policy, TimeProvider.System, instanceStore: _instances, auditLog: audit, logger: _logger);
        return dispatcher.SubmitAsync(
            new OperationRequest { OperationId = OperationId },
            new OperationPolicyContext { PrincipalId = "operator", CorrelationId = Correlation, AuthorizationOutcome = "authorized" },
            cancellationToken);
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
        public Exception Failure { get; init; } = Cause;

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
            => auditEvent.Action == failingAction ? Task.FromException<string?>(Failure) : Task.FromResult<string?>("audit-test");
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
