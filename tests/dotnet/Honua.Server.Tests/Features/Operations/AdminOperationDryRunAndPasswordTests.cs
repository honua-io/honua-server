// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class AdminOperationDryRunAndPasswordTests
{
    [UnitTest]
    public async Task DryRun_InvokesMarkerExecutor_AndSkipsOtherSupportsDryRunExecutors()
    {
        var marker = new MarkerProbeExecutor("admin.marker", OperationHandleStatus.Failed);
        var plain = new ProbeExecutor("admin.plain", OperationHandleStatus.Failed);
        var catalog = new OperationCatalog(
            [
                new SingleDescriptorProvider(Descriptor("admin.marker")),
                new SingleDescriptorProvider(Descriptor("admin.plain")),
            ],
            TimeProvider.System);
        var dispatcher = new OperationDispatcher(
            catalog,
            [marker, plain],
            new AllowAllPolicyDecisionPoint(),
            TimeProvider.System);

        var marked = await dispatcher.SubmitAsync(
            new OperationRequest { OperationId = "admin.marker", DryRun = true },
            new OperationPolicyContext(),
            CancellationToken.None);
        var synthetic = await dispatcher.SubmitAsync(
            new OperationRequest { OperationId = "admin.plain", DryRun = true },
            new OperationPolicyContext(),
            CancellationToken.None);

        marker.SubmitCalls.Should().Be(1);
        marked.Status.Should().Be(OperationHandleStatus.Failed);
        plain.SubmitCalls.Should().Be(0);
        synthetic.Status.Should().Be(OperationHandleStatus.Completed);
        synthetic.Reason.Should().Be("Dry run completed; no actuator was invoked.");
    }

    [UnitTest]
    public async Task DryRun_DeferredWrapper_PreservesInnerMarker()
    {
        var marker = new MarkerProbeExecutor("admin.marker", OperationHandleStatus.Failed);
        var plain = new ProbeExecutor("admin.plain", OperationHandleStatus.Failed);
        var wrappedMarker = new DeferredOperationExecutor("admin.marker", () => marker);
        var wrappedPlain = new DeferredOperationExecutor("admin.plain", () => plain);
        var catalog = new OperationCatalog(
            [
                new SingleDescriptorProvider(Descriptor("admin.marker")),
                new SingleDescriptorProvider(Descriptor("admin.plain")),
            ],
            TimeProvider.System);
        var dispatcher = new OperationDispatcher(
            catalog,
            [wrappedMarker, wrappedPlain],
            new AllowAllPolicyDecisionPoint(),
            TimeProvider.System);

        var marked = await dispatcher.SubmitAsync(
            new OperationRequest { OperationId = "admin.marker", DryRun = true },
            new OperationPolicyContext(),
            CancellationToken.None);
        var synthetic = await dispatcher.SubmitAsync(
            new OperationRequest { OperationId = "admin.plain", DryRun = true },
            new OperationPolicyContext(),
            CancellationToken.None);

        marker.SubmitCalls.Should().Be(1);
        marked.Status.Should().Be(OperationHandleStatus.Failed);
        plain.SubmitCalls.Should().Be(0);
        synthetic.Status.Should().Be(OperationHandleStatus.Completed);
        synthetic.Reason.Should().Be("Dry run completed; no actuator was invoked.");
    }

    [UnitTest]
    public async Task Validate_SecretReferenceRefusedByAnEmptyAllowlist_IsRejectedBeforeAnyProposal()
    {
        var definition = AdminConnectImportOperationCatalog.Definitions.Single(item => item.OperationId == "admin.connections.create");
        var executor = new AdminConnectImportOperationExecutor(
            definition,
            new AdminConnectImportDependencies
            {
                HttpClientFactory = Substitute.For<IHttpClientFactory>(),
                HttpContextAccessor = Substitute.For<IHttpContextAccessor>(),
                AdminApiKeyStore = Substitute.For<IAdminApiKeyStore>(),
                Clock = TimeProvider.System,
                LineageAttestationStore = new OperationLineageAttestationStore(TimeProvider.System),
                SecretReferences = new RequestSecretReferenceResolver(
                    Substitute.For<IConnectionSecretResolver>(),
                    new RequestSecretReferenceOptions(),
                    NullLogger<RequestSecretReferenceResolver>.Instance),
            });

        var validation = await executor.ValidateAsync(
            new OperationRequest
            {
                OperationId = definition.OperationId,
                Parameters = new Dictionary<string, string?> { ["secretReference"] = "env:ANY_DATABASE_PASSWORD" },
            });

        validation.IsValid.Should().BeFalse();
        validation.Messages.Should().ContainSingle(message =>
            message.StartsWith("secretReference:", StringComparison.Ordinal) && message.Contains("Console", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task Validate_PasswordAnyCase_IsRejected()
    {
        var executor = Executor();

        var validation = await executor.ValidateAsync(
            new OperationRequest
            {
                OperationId = "admin.connections.test-draft",
                Parameters = new Dictionary<string, string?> { ["Password"] = "secret" },
            });

        validation.IsValid.Should().BeFalse();
        validation.Messages.Should().Contain("Inline passwords cannot be persisted for approval; use secretReference.");
    }

    [UnitTest]
    public void From_InlinePassword_ThrowsBeforeCopyingParameters()
    {
        var act = () => AdminConnectImportApprovalPayload.From(
            new OperationRequest
            {
                OperationId = "admin.connections.test-draft",
                Parameters = new Dictionary<string, string?> { ["PASSWORD"] = "secret" },
            },
            new OperationPolicyContext());

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("Inline passwords cannot be persisted for approval; use secretReference.");
    }

    [UnitTest]
    public void From_EmptyPassword_IsDropped()
    {
        var payload = AdminConnectImportApprovalPayload.From(
            new OperationRequest
            {
                OperationId = "admin.connections.test-draft",
                Parameters = new Dictionary<string, string?> { ["Password"] = "" },
            },
            new OperationPolicyContext());

        payload.Parameters.Keys.Should().NotContain(key =>
            string.Equals(key, "password", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public async Task GetStatus_QueuedImport_MapsJobProgress()
    {
        var jobs = Substitute.For<IImportJobService>();
        jobs.GetProgressAsync("job-1", Arg.Any<CancellationToken>()).Returns(new ImportProgress
        {
            JobId = "job-1",
            Status = ImportStatus.Completed,
            TableName = "features",
            Format = SupportedFileFormat.GeoJson,
        });
        var executor = Executor("admin.import.upload-url", jobs);

        var completed = await executor.GetStatusAsync(Handle(OperationHandleStatus.Queued, "job-1"));

        completed.Status.Should().Be(OperationHandleStatus.Completed);

        jobs.GetProgressAsync("job-2", Arg.Any<CancellationToken>()).Returns((ImportProgress?)null);
        var missing = await executor.GetStatusAsync(Handle(OperationHandleStatus.Queued, "job-2"));
        missing.Status.Should().Be(OperationHandleStatus.Indeterminate);
        missing.Reason.Should().Be("Queued import job is no longer present.");

        jobs.GetProgressAsync("job-3", Arg.Any<CancellationToken>()).Returns(new ImportProgress
        {
            JobId = "job-3",
            Status = ImportStatus.Completed,
            TableName = "features",
            Format = SupportedFileFormat.GeoJson,
        });
        var running = await executor.GetStatusAsync(Handle(OperationHandleStatus.Running, "job-3"));
        running.Status.Should().Be(OperationHandleStatus.Completed);
        await jobs.Received(1).GetProgressAsync("job-3", Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [InlineData(ImportValidationErrorCodes.SourceFileInvalid, "Import failed (import.source_file_invalid).")]
    [InlineData(null, "Import failed.")]
    public async Task GetStatus_FailedImport_NamesTheErrorCode(string? errorCode, string reason)
    {
        var jobs = Substitute.For<IImportJobService>();
        jobs.GetProgressAsync("job-1", Arg.Any<CancellationToken>()).Returns(new ImportProgress
        {
            JobId = "job-1",
            Status = ImportStatus.Failed,
            TableName = "features",
            Format = SupportedFileFormat.GeoJson,
            ErrorCode = errorCode,
            ErrorMessage = "Row 2: Column 'name' holds 'row-value'.",
        });

        var failed = await Executor("admin.import.upload-url", jobs).GetStatusAsync(Handle(OperationHandleStatus.Queued, "job-1"));

        failed.Status.Should().Be(OperationHandleStatus.Failed);
        failed.Reason.Should().Be(reason);
    }

    private static AdminConnectImportOperationExecutor Executor(
        string operationId = "admin.connections.test-draft",
        IImportJobService? jobs = null)
    {
        var definition = AdminConnectImportOperationCatalog.Definitions.Single(item => item.OperationId == operationId);
        return new AdminConnectImportOperationExecutor(
            definition,
            new AdminConnectImportDependencies
            {
                HttpClientFactory = Substitute.For<IHttpClientFactory>(),
                HttpContextAccessor = Substitute.For<IHttpContextAccessor>(),
                AdminApiKeyStore = Substitute.For<IAdminApiKeyStore>(),
                Clock = TimeProvider.System,
                LineageAttestationStore = new OperationLineageAttestationStore(TimeProvider.System),
                SecretReferences = new PermitAllSecretReferences(),
                ImportJobs = jobs,
            });
    }

    private static OperationHandle Handle(OperationHandleStatus status, string? jobId) => new()
    {
        OperationInstanceId = "inst-1",
        OperationId = "admin.import.upload-url",
        Status = status,
        CorrelationId = "corr-1",
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
        JobId = jobId,
    };

    private static OperationDescriptor Descriptor(string operationId) => new()
    {
        OperationId = operationId,
        ProviderId = "test",
        Title = operationId,
        Description = operationId,
        Category = "admin",
        ExecutionKind = OperationExecutionKind.Synchronous,
        ApprovalModel = OperationApprovalModel.None,
        Policy = new OperationPolicyMetadata
        {
            BlastRadiusClass = OperationBlastRadiusClass.None,
            SideEffectClass = OperationSideEffectClass.ReadOnly,
            Determinism = OperationDeterminism.Deterministic,
            SupportsDryRun = true,
        },
    };

    private sealed class SingleDescriptorProvider(OperationDescriptor descriptor) : IOperationDescriptorProvider
    {
        public string ProviderId => descriptor.ProviderId;

        public Task<IReadOnlyList<IOperationDescriptor>> ListDescriptorsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<IOperationDescriptor>>([descriptor]);
    }

    private class ProbeExecutor(string operationId, OperationHandleStatus status) : IOperationExecutor
    {
        public string OperationId { get; } = operationId;

        public int SubmitCalls { get; private set; }

        public Task<OperationValidation> ValidateAsync(OperationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new OperationValidation { IsValid = true, Status = "valid" });

        public Task<OperationHandle> SubmitAsync(
            OperationRequest request,
            OperationPolicyContext context,
            CancellationToken cancellationToken = default)
        {
            SubmitCalls++;
            var now = DateTimeOffset.UnixEpoch;
            return Task.FromResult(new OperationHandle
            {
                OperationInstanceId = "probe",
                OperationId = OperationId,
                Status = status,
                CorrelationId = "probe",
                CreatedAt = now,
                UpdatedAt = now,
            });
        }

        public Task<OperationStatus> GetStatusAsync(OperationHandle handle, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class MarkerProbeExecutor(string operationId, OperationHandleStatus status)
        : ProbeExecutor(operationId, status), IOperationDryRunExecutor;
}
