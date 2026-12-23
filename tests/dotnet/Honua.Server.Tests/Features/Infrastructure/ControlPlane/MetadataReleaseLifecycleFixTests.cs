// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Exceptions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class MetadataReleaseLifecycleFixTests
{
    [Fact]
    public async Task PreflightGate_ResolvedAsSingletonUnderScopeValidation_ResolvesScopedPrevalidationPerEvaluation()
    {
        // Validate DI scopes as in production and development. The singleton gate must
        // resolve the scoped canonical prevalidation service within an evaluation scope.
        var recordingPrevalidation = new RecordingPrevalidationService();
        var services = new ServiceCollection();
        services.AddScoped<IMetadataCompatibilityPrevalidationService>(_ => recordingPrevalidation);
        services.AddSingleton<IMetadataReleasePreflightGate, MetadataReleasePreflightGate>();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        // Resolve the gate from the ROOT provider (as the singleton reconciler does).
        var gate = provider.GetRequiredService<IMetadataReleasePreflightGate>();

        // A GUID package ID exercises canonical prevalidation within its evaluation scope.
        var plan = CreatePlan(packageId: Guid.NewGuid().ToString());
        var result = await gate.EvaluateAsync(plan);

        result.CanProceed.Should().BeTrue();
        result.RollbackClassification.Should().Be(MetadataRollbackReadinessClassification.ScriptReversible);
        recordingPrevalidation.Calls.Should().Be(1);
    }

    [Fact]
    public async Task CreateAsync_IdempotencyKeyReusedForDifferentRequest_ThrowsConflict()
    {
        var store = new InMemoryWorkflowOperationStore();
        var service = new MetadataReleaseControlService(new[] { (IWorkflowOperationStore)store });
        const string idempotencyKey = "demo-b-owner-email";

        var first = CreatePlan(
            packageId: "pkg-demo-b",
            resourceSemanticId: "parcels",
            newFieldName: "owner_email");
        var created = await service.CreateAsync(first, requestedBy: "tester", reason: null, idempotencyKey, correlationId: null);
        created.Status.Should().Be(WorkflowOperationStatus.Submitted);

        // Replaying the SAME request with the SAME key returns the original operation idempotently.
        var replay = await service.CreateAsync(first, requestedBy: "tester", reason: null, idempotencyKey, correlationId: null);
        replay.OperationId.Should().Be(created.OperationId);

        // Reusing the key for a DIFFERENT field must conflict rather than silently returning the
        // prior operation and dropping the new release.
        var mismatched = CreatePlan(
            packageId: "pkg-demo-b",
            resourceSemanticId: "parcels",
            newFieldName: "owner_phone");

        var act = async () => await service.CreateAsync(
            mismatched, requestedBy: "tester", reason: null, idempotencyKey, correlationId: null);

        await act.Should().ThrowAsync<ResourceConflictException>()
            .WithMessage($"*'{idempotencyKey}'*");
    }

    [UnitTheory]
    [InlineData("data-populate-fields")]
    [InlineData("data-populate-fields-order")]
    [InlineData("inverse-operations")]
    public async Task MetadataRelease_CreateAsync_IdempotencyKeyReusedWithMutatedExecutionPlan_ThrowsConflict(string mutation)
    {
        var store = new InMemoryWorkflowOperationStore();
        var service = new MetadataReleaseControlService([(IWorkflowOperationStore)store]);
        const string idempotencyKey = "metadata-replay-mutation";
        var baseline = CreatePlanWithInverseOperations("col_a", "col_b");

        var created = await service.CreateAsync(baseline, requestedBy: "tester", reason: null, idempotencyKey, correlationId: null);
        var replay = await service.CreateAsync(baseline, requestedBy: "tester", reason: null, idempotencyKey, correlationId: null);
        replay.OperationId.Should().Be(created.OperationId);

        var mutated = MutateMetadataPlan(baseline, mutation);
        var act = async () => await service.CreateAsync(
            mutated, requestedBy: "tester", reason: null, idempotencyKey, correlationId: null);

        await act.Should().ThrowAsync<ResourceConflictException>()
            .WithMessage($"*'{idempotencyKey}'*");
    }

    [UnitTheory]
    [InlineData("current-image")]
    [InlineData("requires-approval")]
    [InlineData("plan-environment")]
    [InlineData("data-populate-workload")]
    [InlineData("data-populate-fields")]
    [InlineData("script-reversible")]
    [InlineData("forward-field-type")]
    [InlineData("forward-nullable")]
    [InlineData("forward-extra-op")]
    [InlineData("inverse-operations")]
    public async Task CoordinatedRelease_CreateAsync_IdempotencyKeyReusedWithMutatedPayload_ThrowsConflict(string mutation)
    {
        var store = new InMemoryWorkflowOperationStore();
        var service = new CoordinatedReleaseControlService([(IWorkflowOperationStore)store]);
        const string idempotencyKey = "coordinated-replay-mutation";
        var baseContainer = new CoordinatedReleaseContainerSpec
        {
            TargetId = "ecs-prod",
            CurrentImage = "ghcr.io/honua-io/honua-server:1.0.0",
            DesiredImage = "ghcr.io/honua-io/honua-server:1.1.0",
            RequiresExplicitApproval = true
        };
        var basePlan = CreatePlanWithInverseOperations("owner_email");

        var created = await service.CreateAsync(
            baseContainer, basePlan, "production", requestedBy: "tester", reason: null, idempotencyKey, correlationId: null);
        var replay = await service.CreateAsync(
            baseContainer, basePlan, "production", requestedBy: "tester", reason: null, idempotencyKey, correlationId: null);
        replay.OperationId.Should().Be(created.OperationId);

        var (mutatedContainer, mutatedPlan) = MutateCoordinatedRelease(baseContainer, basePlan, mutation);
        var act = async () => await service.CreateAsync(
            mutatedContainer, mutatedPlan, "production", requestedBy: "tester", reason: null, idempotencyKey, correlationId: null);

        await act.Should().ThrowAsync<ResourceConflictException>()
            .WithMessage($"*'{idempotencyKey}'*");
    }

    private static MetadataReleaseExecutionPlan CreatePlanWithInverseOperations(params string[] dataPopulateFields)
    {
        var plan = CreatePlan();
        return plan with
        {
            DataPopulateFields = dataPopulateFields,
            Script = plan.Script with
            {
                InverseOperations = [DropColumnOperation("owner_email")]
            }
        };
    }

    private static MetadataReleaseScriptOperation DropColumnOperation(string fieldName) => new()
    {
        Kind = MetadataReleaseScriptOperationKind.DropColumn,
        ResourceSemanticId = "parcels",
        FieldName = fieldName,
        FieldType = "String",
        Nullable = true
    };

    private static MetadataReleaseExecutionPlan MutateMetadataPlan(MetadataReleaseExecutionPlan baseline, string mutation) => mutation switch
    {
        "data-populate-fields" => baseline with { DataPopulateFields = ["col_a", "col_c"] },
        "data-populate-fields-order" => baseline with { DataPopulateFields = ["col_b", "col_a"] },
        "inverse-operations" => baseline with { Script = baseline.Script with { InverseOperations = [DropColumnOperation("other_column")] } },
        _ => throw new ArgumentOutOfRangeException(nameof(mutation))
    };

    private static (CoordinatedReleaseContainerSpec, MetadataReleaseExecutionPlan) MutateCoordinatedRelease(
        CoordinatedReleaseContainerSpec container, MetadataReleaseExecutionPlan plan, string mutation) => mutation switch
        {
            "current-image" => (container with { CurrentImage = "ghcr.io/honua-io/honua-server:0.9.0" }, plan),
            "requires-approval" => (container with { RequiresExplicitApproval = false }, plan),
            "plan-environment" => (container, plan with { TargetEnvironment = "staging" }),
            "data-populate-workload" => (container, plan with { DataPopulateWorkloadId = "populate-other" }),
            "data-populate-fields" => (container, plan with { DataPopulateFields = ["owner_phone"] }),
            "script-reversible" => (container, plan with { Script = plan.Script with { Reversible = false } }),
            "forward-field-type" => (container, plan with { Script = plan.Script with { ForwardOperations = [plan.Script.ForwardOperations[0] with { FieldType = "Integer" }] } }),
            "forward-nullable" => (container, plan with { Script = plan.Script with { ForwardOperations = [plan.Script.ForwardOperations[0] with { Nullable = false }] } }),
            "forward-extra-op" => (container, plan with { Script = plan.Script with { ForwardOperations = [plan.Script.ForwardOperations[0], new() { Kind = MetadataReleaseScriptOperationKind.AddColumn, ResourceSemanticId = "parcels", FieldName = "extra_col", FieldType = "String", Nullable = true }] } }),
            "inverse-operations" => (container, plan with { Script = plan.Script with { InverseOperations = [DropColumnOperation("different_col")] } }),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };

    [UnitTest]
    public async Task CoordinatedRelease_CreateAsync_IdempotencyKeyReusedWithNullVsEmptyCurrentImage_ThrowsConflict()
    {
        var store = new InMemoryWorkflowOperationStore();
        var service = new CoordinatedReleaseControlService(new[] { (IWorkflowOperationStore)store });
        const string idempotencyKey = "coordinated-null-vs-empty-image";

        var baseContainer = new CoordinatedReleaseContainerSpec
        {
            TargetId = "ecs-prod",
            CurrentImage = null,
            DesiredImage = "ghcr.io/honua-io/honua-server:1.1.0",
            RequiresExplicitApproval = true
        };
        var plan = CreatePlan();

        await service.CreateAsync(
            baseContainer, plan, "production", requestedBy: "tester", reason: null, idempotencyKey, correlationId: null);

        var act = async () => await service.CreateAsync(
            baseContainer with { CurrentImage = string.Empty },
            plan, "production", requestedBy: "tester", reason: null, idempotencyKey, correlationId: null);

        await act.Should().ThrowAsync<ResourceConflictException>()
            .WithMessage($"*'{idempotencyKey}'*");
    }

    public static TheoryData<string> MetadataReleaseIds => new()
    {
        MetadataReleaseControlService.CreateLegacyOperationId("metadata-release", EarlierReleaseRecords.MetadataKey)!,
        MetadataReleaseControlService.CreateOperationId("pkg-legacy", EarlierReleaseRecords.MetadataKey)
    };

    [UnitTheory]
    [MemberData(nameof(MetadataReleaseIds))]
    public async Task CreateAsync_MetadataReleaseStoredByAnEarlierBuild_ReusesOnMatchAndConflictsOnMismatch(string storedId)
    {
        const string key = EarlierReleaseRecords.MetadataKey;
        var store = new InMemoryWorkflowOperationStore();
        await store.SetAsync(EarlierReleaseRecords.Metadata(storedId));
        var service = new MetadataReleaseControlService([(IWorkflowOperationStore)store]);
        var plan = CreatePlan(packageId: "pkg-legacy");

        var reused = await service.CreateAsync(plan, "tester", null, key, null);

        reused.OperationId.Should().Be(storedId);
        var otherField = async () => await service.CreateAsync(
            CreatePlan(packageId: "pkg-legacy", newFieldName: "owner_phone"), "tester", null, key, null);
        await otherField.Should().ThrowAsync<ResourceConflictException>();
        var otherWorkload = async () => await service.CreateAsync(
            CreatePlan(packageId: "pkg-legacy", dataPopulateWorkloadId: "populate-other"), "tester", null, key, null);
        await otherWorkload.Should().ThrowAsync<ResourceConflictException>();
    }

    public static TheoryData<string> CoordinatedReleaseIds => new()
    {
        MetadataReleaseControlService.CreateLegacyOperationId("coordinated-release", "pkg-coord-legacy")!,
        CoordinatedReleaseControlService.CreateOperationId("pkg-coord-legacy", "pkg-coord-legacy")
    };

    [UnitTheory]
    [MemberData(nameof(CoordinatedReleaseIds))]
    public async Task CoordinatedRelease_StoredByAnEarlierBuild_ReusesOnMatchAndConflictsOnMismatch(string storedId)
    {
        const string packageId = "pkg-coord-legacy";
        var store = new InMemoryWorkflowOperationStore();
        await store.SetAsync(EarlierReleaseRecords.Coordinated(storedId));
        var service = new CoordinatedReleaseControlService([(IWorkflowOperationStore)store]);
        var plan = CreatePlan(packageId: packageId);

        (await service.GetByPackageIdAsync(packageId))!.OperationId.Should().Be(storedId);
        var reused = await service.CreateAsync(EarlierContainer, plan, "production", "tester", null, null, null);

        reused.OperationId.Should().Be(storedId);
        var otherField = async () => await service.CreateAsync(
            EarlierContainer, CreatePlan(packageId: packageId, newFieldName: "owner_phone"), "production", "tester", null, null, null);
        await otherField.Should().ThrowAsync<ResourceConflictException>();
        // The earlier fingerprint did not cover the populate workload.
        var otherWorkload = async () => await service.CreateAsync(
            EarlierContainer, CreatePlan(packageId: packageId, dataPopulateWorkloadId: "populate-other"), "production", "tester", null, null, null);
        await otherWorkload.Should().ThrowAsync<ResourceConflictException>();
    }

    [UnitTest]
    public async Task CoordinatedRelease_StoredByAnEarlierBuildWithRolloutStarted_IgnoresTheObservedCurrentImage()
    {
        const string packageId = "pkg-coord-legacy";
        var stored = EarlierReleaseRecords.Coordinated(CoordinatedReleaseControlService.CreateOperationId(packageId, packageId));
        var store = new InMemoryWorkflowOperationStore();
        await store.SetAsync(stored with
        {
            CoordinatedRelease = stored.CoordinatedRelease! with
            {
                ContainerOperationId = "deploy-1",
                Container = stored.CoordinatedRelease.Container with { CurrentImage = "ghcr.io/honua/server:2026.11.0" }
            }
        });
        var service = new CoordinatedReleaseControlService([(IWorkflowOperationStore)store]);

        var reused = await service.CreateAsync(
            EarlierContainer, CreatePlan(packageId: packageId), "production", "tester", null, null, null);

        reused.OperationId.Should().Be(stored.OperationId);
    }

    private static CoordinatedReleaseContainerSpec EarlierContainer { get; } = new()
    {
        TargetId = "ecs-prod",
        DesiredImage = "ghcr.io/honua/server:2026.12.0"
    };

    [UnitTest]
    public async Task CoordinatedRelease_LegacyUnhashedOperationId_DifferentPackageWithSameNormalizedKey_ReturnsNull()
    {
        var store = new InMemoryWorkflowOperationStore();
        var service = new CoordinatedReleaseControlService([(IWorkflowOperationStore)store]);
        var container = new CoordinatedReleaseContainerSpec
        {
            TargetId = "ecs-prod",
            DesiredImage = "ghcr.io/honua/server:2026.12.0"
        };
        var plan = CreatePlan(packageId: "pkg_A", resourceSemanticId: "parcels", newFieldName: "owner_email");
        var current = await service.CreateAsync(container, plan, "production", "tester", null, null, null);
        var legacyId = MetadataReleaseControlService.CreateLegacyOperationId("coordinated-release", plan.PackageId)!;

        var legacyStore = new InMemoryWorkflowOperationStore();
        await legacyStore.SetAsync(current with { OperationId = legacyId });
        var legacyService = new CoordinatedReleaseControlService([(IWorkflowOperationStore)legacyStore]);

        MetadataReleaseControlService.CreateLegacyOperationId("coordinated-release", "pkg-a").Should().Be(legacyId);
        (await legacyService.GetByPackageIdAsync("pkg-a")).Should().BeNull();
        (await legacyService.GetByPackageIdAsync("pkg_A")).Should().NotBeNull();
    }

    private static MetadataReleaseExecutionPlan CreatePlan(
        string packageId = "pkg-demo-b",
        string targetEnvironment = "production",
        string resourceSemanticId = "parcels",
        string newFieldName = "owner_email",
        string? dataPopulateWorkloadId = "populate-owner-email")
        => new()
        {
            PackageId = packageId,
            TargetEnvironment = targetEnvironment,
            ResourceSemanticId = resourceSemanticId,
            NewFieldName = newFieldName,
            DataPopulateWorkloadId = dataPopulateWorkloadId,
            Script = new MetadataReleaseScript
            {
                ScriptId = $"add-{newFieldName}",
                Reversible = true,
                ForwardOperations =
                [
                    new MetadataReleaseScriptOperation
                    {
                        Kind = MetadataReleaseScriptOperationKind.AddColumn,
                        ResourceSemanticId = resourceSemanticId,
                        FieldName = newFieldName,
                        FieldType = "String",
                        Nullable = true
                    }
                ]
            }
        };

    private sealed class RecordingPrevalidationService : IMetadataCompatibilityPrevalidationService
    {
        public int Calls { get; private set; }

        public Task<MetadataCompatibilityReport> PrevalidateAsync(
            MetadataCompatibilityPrevalidationRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new MetadataCompatibilityReport
            {
                TargetEnvironment = request.TargetEnvironment,
                GeneratedAt = DateTimeOffset.UtcNow,
                Status = MetadataCompatibilityStatus.Ready,
                RollbackReadiness = new MetadataRollbackReadiness
                {
                    Classification = MetadataRollbackReadinessClassification.ScriptReversible,
                    Reason = "Additive nullable adds are reversible."
                }
            });
        }
    }

    private sealed class InMemoryWorkflowOperationStore : IWorkflowOperationStore
    {
        private readonly ConcurrentDictionary<string, WorkflowOperationRecord> _operations = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _metadataPackageIndex = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _leases = new(StringComparer.Ordinal);

        public Task<bool> TryAcquireLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(_leases.TryAdd(operationId, ownerId));

        public Task<bool> RenewLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(_leases.TryGetValue(operationId, out var currentOwner) && currentOwner == ownerId);

        public Task ReleaseLeaseAsync(string operationId, string ownerId, CancellationToken cancellationToken = default)
        {
            _leases.TryRemove(new KeyValuePair<string, string>(operationId, ownerId));
            return Task.CompletedTask;
        }

        public Task<bool> TryCreateAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            var created = _operations.TryAdd(operation.OperationId, operation);
            if (created)
            {
                Index(operation);
            }

            return Task.FromResult(created);
        }

        public Task<WorkflowOperationRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default)
            => Task.FromResult(_operations.TryGetValue(operationId, out var operation) ? operation : null);

        public Task<WorkflowOperationRecord?> GetByMetadataPackageIdAsync(string packageId, CancellationToken cancellationToken = default)
            => Task.FromResult(
                _metadataPackageIndex.TryGetValue(packageId, out var operationId) &&
                _operations.TryGetValue(operationId, out var operation)
                    ? operation
                    : null);

        public Task SetAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            _operations[operation.OperationId] = operation;
            Index(operation);
            return Task.CompletedTask;
        }

        public Task<bool> TrySetAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            _operations[operation.OperationId] = operation;
            Index(operation);
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<WorkflowOperationRecord>> ListActiveAsync(WorkflowOperationKind? kind = null, CancellationToken cancellationToken = default)
        {
            var operations = _operations.Values
                .Where(operation => !kind.HasValue || operation.Kind == kind.Value)
                .ToArray();
            return Task.FromResult<IReadOnlyList<WorkflowOperationRecord>>(operations);
        }

        private void Index(WorkflowOperationRecord operation)
        {
            if (operation.Kind == WorkflowOperationKind.MetadataRelease &&
                !string.IsNullOrWhiteSpace(operation.MetadataRelease?.PackageId))
            {
                _metadataPackageIndex[operation.MetadataRelease.PackageId] = operation.OperationId;
            }
        }
    }
}
