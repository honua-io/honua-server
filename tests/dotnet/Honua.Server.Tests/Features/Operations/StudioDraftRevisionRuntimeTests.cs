// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Core.Features.Studio.Services;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class StudioDraftRevisionRuntimeTests
{
    [UnitTest]
    public async Task RestoreRevisionAsync_DuplicateDeliveryUsesIdempotencyAndReloadIdentifiesOperation()
    {
        var (store, lifecycle, draftId) = await SeedTwoGenerationDraftAsync("idempotent-undo");
        var (runtime, instanceStore, catalog) = BuildRuntimeWithPolicy(store, lifecycle, CreateAllowAllPolicy());
        using var _ = catalog;

        var context = new StudioDraftMutationContext
        {
            PrincipalId = "owner-a",
            TenantId = "tenant-a",
            CorrelationId = "corr-undo-1",
            IdempotencyKey = "undo-key-1",
            IdempotencyRequestHash = "hash-restore-1-from-2",
        };
        var command = new RestoreStudioDraftRevisionCommand { DraftId = draftId, TargetGeneration = 1, ExpectedGeneration = 2, ActorId = "owner-a" };

        var first = await runtime.RestoreRevisionAsync(command, context);
        var duplicate = await runtime.RestoreRevisionAsync(command, context with { CorrelationId = "corr-undo-2" });

        first.Operation.Status.Should().Be(OperationHandleStatus.Completed);
        first.Value!.Generation.Should().Be(3);
        first.Operation.ResourceIds["draftId"].Should().Be(draftId.ToString("D"));
        first.Operation.ResourceIds["generation"].Should().Be("3");
        duplicate.Operation.OperationInstanceId.Should().Be(first.Operation.OperationInstanceId);
        duplicate.Value!.Generation.Should().Be(3);
        (await store.GetDraftAsync(draftId))!.Generation.Should().Be(3);
        (await instanceStore.GetAsync(first.Operation.OperationInstanceId))!.ResourceIds["generation"].Should().Be("3");

        var conflict = await runtime.RestoreRevisionAsync(
            command with { TargetGeneration = 2 },
            context with { IdempotencyRequestHash = "hash-different" });
        conflict.Operation.Status.Should().Be(OperationHandleStatus.Failed);
        conflict.Operation.Result!.Details["statusCode"].Should().Be("409");
    }

    [UnitTest]
    public async Task RestoreRevisionAsync_NonOwnerOnDefaultPolicy_RequiresApprovalInsteadOfDirectExecute()
    {
        var (store, lifecycle, draftId) = await SeedTwoGenerationDraftAsync("owner-policy-undo");
        var (runtime, _, catalog) = BuildRuntimeWithPolicy(store, lifecycle, CreateDefaultLadderPolicy());
        using var _ = catalog;

        var receipt = await runtime.RestoreRevisionAsync(
            new RestoreStudioDraftRevisionCommand { DraftId = draftId, TargetGeneration = 1, ExpectedGeneration = 2, ActorId = "other-user" },
            new StudioDraftMutationContext { PrincipalId = "other-user", CorrelationId = "corr-other" });

        receipt.Operation.Status.Should().Be(OperationHandleStatus.RequiresApproval);
        receipt.Value.Should().BeNull();
        (await store.GetDraftAsync(draftId))!.Generation.Should().Be(2);
    }

    private static async Task<(InMemoryStudioPackageStore Store, StudioPackageLifecycleService Lifecycle, Guid DraftId)>
        SeedTwoGenerationDraftAsync(string packageKey)
    {
        var store = new InMemoryStudioPackageStore();
        var registry = new StudioPackageFamilyRegistry(store);
        var lifecycle = new StudioPackageLifecycleService(
            store, registry, new StudioPackageValidator(registry, TimeProvider.System), TimeProvider.System);
        var created = await lifecycle.CreateDraftAsync(new CreateStudioPackageDraftCommand
        {
            PackageKey = packageKey,
            WorkspaceId = "ws-a",
            OwnerId = "owner-a",
            ActorId = "owner-a",
            Envelope = BuildEnvelope("1=1"),
        });
        await lifecycle.UpdateDraftAsync(created.DraftId, new UpdateStudioPackageDraftCommand
        {
            PackageKey = packageKey,
            WorkspaceId = "ws-a",
            OwnerId = "owner-a",
            ActorId = "owner-a",
            Generation = 1,
            Envelope = BuildEnvelope("1=0"),
        });
        return (store, lifecycle, created.DraftId);
    }

    private static (StudioDraftMutationRuntime Runtime, VolatileOperationInstanceStore InstanceStore, OperationCatalog Catalog)
        BuildRuntimeWithPolicy(
            IStudioPackageStore store,
            IStudioPackageLifecycleService lifecycle,
            IOperationPolicyDecisionPoint policy)
    {
        var instanceStore = new VolatileOperationInstanceStore();
        var catalog = new OperationCatalog([new ServerOperationDescriptorProvider()], TimeProvider.System);
        var approvalBridge = Substitute.For<IOperationApprovalBridge>();
        approvalBridge.CreateProposalAsync(
                Arg.Any<IOperationDescriptor>(), Arg.Any<OperationRequest>(),
                Arg.Any<OperationPolicyContext>(), Arg.Any<PolicyDecision>(), Arg.Any<CancellationToken>())
            .Returns(new OperationApprovalBridgeResult
            {
                IsDurable = true,
                ProposalId = "proposal-restore-1",
                AuditId = "audit-restore-1",
            });
        var dispatcher = new OperationDispatcher(
            catalog,
            [new StudioDraftRestoreRevisionExecutor(lifecycle, TimeProvider.System)],
            policy,
            TimeProvider.System,
            approvalBridge: approvalBridge,
            instanceStore: instanceStore,
            auditLog: new VolatileOperationAuditLog());
        return (new StudioDraftMutationRuntime(dispatcher, instanceStore, store), instanceStore, catalog);
    }

    private static IOperationPolicyDecisionPoint CreateAllowAllPolicy()
    {
        var policy = Substitute.For<IOperationPolicyDecisionPoint>();
        policy.EvaluateAsync(
                Arg.Any<IOperationDescriptor>(), Arg.Any<OperationRequest>(),
                Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>())
            .Returns(PolicyDecision.Allowed);
        return policy;
    }

    private static IOperationPolicyDecisionPoint CreateDefaultLadderPolicy()
    {
        var entitlements = Substitute.For<ILicenseEntitlementService>();
        entitlements.GetSnapshot().Returns(new LicenseSnapshot(
            HonuaEdition.Enterprise,
            IsValid: true,
            LicenseValidationState.Valid,
            ExpiresAt: null,
            LicensedTo: "test",
            LicenseId: "test",
            IssuedAt: null,
            Entitlements: [],
            ActiveEntitlementKeys: new HashSet<string>(),
            SnapshotVersion: 1,
            KeyId: null));
        return new CanonicalOperationPolicyDecisionPoint(
            new CanonicalOperationPolicyConfiguration(Options.Create(new OperationPolicyOptions())),
            new DefaultGuardrailLadder(entitlements, Options.Create(new GuardrailLadderOptions())),
            resolveInitiation: _ => Task.FromResult((OperationInitiationKind.Human, OperationInitiationChannel.InteractiveOidc)));
    }

    private static StudioPackageEnvelope BuildEnvelope(string where) => new()
    {
        Family = StudioPackageFamily.Query,
        SchemaVersion = "1.0",
        Format = "honua-query/v1",
        Body = JsonSerializer.SerializeToElement(new { source = "content.parcels", where }),
    };
}
