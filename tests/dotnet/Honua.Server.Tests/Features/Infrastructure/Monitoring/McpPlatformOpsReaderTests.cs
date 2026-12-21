// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.ControlPlane;
using Honua.ControlPlane.Executors;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.ControlPlane.Restore;
using Honua.Core.Features.Guardrails.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Core.Features.Observability.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Monitoring;
using Honua.Infrastructure.Security;
using Honua.Server.Tests.Features.Infrastructure.ControlPlane;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed partial class McpPlatformOpsReaderTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposePlatformReleaseConvergence_AfterRollback_UsesFreshLiveProposalIdentity()
    {
        var desired = "sha256:" + new string('a', 64);
        var options = new ControlPlaneOptions
        {
            PlatformRelease = new() { Version = "2026.1-rc.2", ServingArtifactReference = desired },
            DeployTargets = [new()
            {
                TargetId = "compose-local",
                TargetKind = DeployTargetKind.LocalCompose,
                Backend = ComposeDeployBackend.AdapterBackendName
            }]
        };
        var observer = Substitute.For<IManagedComposeObserver>();
        var gateway = ConvergenceGateway();
        using var services = CreateServices(gateway, managedComposeObserver: observer);
        var reader = CreateReader(options: options, services: services);
        var keys = new List<string>();
        foreach (var incarnation in new[] { new string('c', 64), new string('d', 64) })
        {
            observer.ReadAsync(Arg.Any<CancellationToken>()).Returns(new OpsManagedTargetHealthView[]
            {
                new()
                {
                    TargetId = "compose-local",
                    Available = true,
                    Status = "Healthy",
                    ObservedAt = DateTimeOffset.UtcNow,
                    RunningImage = "sha256:" + new string('b', 64),
                    ServerVersion = "2026.1-rc.1",
                    ServingIncarnation = incarnation
                }
            });
            var output = await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(), new McpPlatformReleaseConvergenceArgument(), CancellationToken.None);
            Assert.True(output.RequiresApproval);
            keys.Add(gateway.LastRequest!.IdempotencyKey!);
        }
        Assert.NotEqual(keys[0], keys[1]);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ValidateFindingCandidateBinding_ComposeRestartTargetMismatch_IsRejected()
    {
        var payload = Honua.ControlPlane.Executors.OpsActionExecutionPayloads.RestartComposeService("compose-local", "redis");
        var act = () => McpPlatformOpsReader.ValidateFindingCandidateBinding(OperationClass.AdminConfigChange, payload, "other-target");
        act.Should().Throw<Honua.Geoprocessing.GeoprocessingValidationException>()
            .WithMessage("*candidateId must be the finding's subject.targetId*")
            .Which.Message.Should().NotContain("compose-local", "the refusal names the field, not the expected value");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ValidateFindingCandidateBinding_ComposeRestartSubjectTarget_IsAccepted()
    {
        var payload = Honua.ControlPlane.Executors.OpsActionExecutionPayloads.RestartComposeService("compose-local", "redis");
        var act = () => McpPlatformOpsReader.ValidateFindingCandidateBinding(OperationClass.AdminConfigChange, payload, "compose-local");
        act.Should().NotThrow();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ValidateFindingCandidateBinding_TargetlessFindingActions_DoNotBindCandidateIdToActionTarget()
    {
        // Alert redrive, channel pause and admission findings carry no subject.targetId; their
        // actions do not bind candidateId to an action target. (A certified Studio transcript still
        // binds it to the certified candidate; that check lives in StudioAiTranscriptSigner.)
        string[] payloads =
        [
            Honua.ControlPlane.Executors.OpsActionExecutionPayloads.RedriveDeadLetters(),
            Honua.ControlPlane.Executors.OpsActionExecutionPayloads.PauseChannel("alert-dispatch"),
            Honua.ControlPlane.Executors.OpsActionExecutionPayloads.TuneBoundedAdmission(8),
        ];

        foreach (var payload in payloads)
        {
            var act = () => McpPlatformOpsReader.ValidateFindingCandidateBinding(OperationClass.AdminConfigChange, payload, "any-value");
            act.Should().NotThrow();
        }
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ProposeFindingInputSchema_CandidateId_DescribesSubjectTargetIdAndTargetlessCase()
    {
        var properties = McpPlatformOpsSchemas.ProposeFindingInputSchema.GetProperty("properties");

        properties.GetProperty("candidateId").GetProperty("description").GetString()
            .Should().Contain("subject.targetId").And.Contain("compose-local")
            .And.Contain("Findings without a target").And.Contain("don't bind it to an action target")
            .And.NotContain("any non-empty value", "certified Studio calls still bind candidateId to the certified candidate");
        properties.GetProperty("findingId").GetProperty("description").GetString()
            .Should().Contain("honua_ops_findings");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ValidateFindingCandidateBinding_DeployTargetMismatch_IsRejected()
    {
        var payload = new DeployExecutionPayload
        {
            TargetId = "candidate-b",
            DesiredRevision = "sha256:release-b"
        }.Serialize();

        var act = () => McpPlatformOpsReader.ValidateFindingCandidateBinding(
            OperationClass.Deploy,
            payload,
            "candidate-a");

        act.Should().Throw<Honua.Geoprocessing.GeoprocessingValidationException>()
            .WithMessage("*does not match the certified candidate*candidateId must be the finding's subject.targetId*");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GetPlatformReleaseStatus_Authorized_UsesOpsReadPolicyAndReturnsProjection()
    {
        var principal = CreatePrincipal();
        var authorization = CreateAuthorization(AuthorizationResult.Success());

        using var services = CreateServices();
        var reader = CreateReader(authorization: authorization, services: services);

        var result = await reader.GetPlatformReleaseStatusAsync(principal, CancellationToken.None);

        result.GetProperty("releaseDeclared").GetBoolean().Should().BeTrue();
        result.GetProperty("releaseVersion").GetString().Should().Be("2026.07.01");
        result.GetProperty("skewedIds")
            .EnumerateArray()
            .Select(element => element.GetString())
            .Should()
            .Contain("serving-pinned");
        result.GetProperty("serving")
            .EnumerateArray()
            .Select(element => element.GetProperty("id").GetString())
            .Should()
            .Contain("serving-us-west");
        result.GetProperty("execution")
            .EnumerateArray()
            .Select(element => element.GetProperty("id").GetString())
            .Should()
            .Contain("gp-gdal");

        await authorization.Received(1).AuthorizeAsync(
            principal,
            Arg.Is<object>(resource => IsOpsReadResource(resource, principal)),
            AuthenticationExtensions.OpsReadPolicy);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GetSupportedOperationKinds_Authorized_UsesOpsReadPolicyAndReturnsSortedKinds()
    {
        var principal = CreatePrincipal();
        var authorization = CreateAuthorization(AuthorizationResult.Success());
        var catalog = new MutableExecutorCatalog(
            [OperationClass.MetadataRelease, OperationClass.Deploy, OperationClass.AdminConfigChange]);

        using var services = CreateServices(catalog: catalog);
        var reader = CreateReader(authorization: authorization, services: services);

        var result = await reader.GetSupportedOperationKindsAsync(principal, CancellationToken.None);

        result.SupportedKinds.Should().Equal("AdminConfigChange", "Deploy", "MetadataRelease");
        await authorization.Received(1).AuthorizeAsync(
            principal,
            Arg.Is<object>(resource => IsOpsReadResource(resource, principal)),
            AuthenticationExtensions.OpsReadPolicy);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GetSupportedOperationKinds_EmptyCatalog_ReturnsEmptyKinds()
    {
        using var services = CreateServices(catalog: new MutableExecutorCatalog([]));
        var reader = CreateReader(services: services);

        var result = await reader.GetSupportedOperationKindsAsync(CreatePrincipal(), CancellationToken.None);

        result.SupportedKinds.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GetSupportedOperationKinds_CatalogChanges_ReflectsLatestKinds()
    {
        var catalog = new MutableExecutorCatalog([OperationClass.Deploy]);
        using var services = CreateServices(catalog: catalog);
        var reader = CreateReader(services: services);

        var initial = await reader.GetSupportedOperationKindsAsync(CreatePrincipal(), CancellationToken.None);
        catalog.SupportedKinds = [OperationClass.AdminConfigChange, OperationClass.MetadataRelease];
        var changed = await reader.GetSupportedOperationKindsAsync(CreatePrincipal(), CancellationToken.None);

        initial.SupportedKinds.Should().Equal("Deploy");
        changed.SupportedKinds.Should().Equal("AdminConfigChange", "MetadataRelease");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GetSupportedOperationKinds_WithoutOpsReadPermission_IsRejected()
    {
        using var services = CreateServices(catalog: new MutableExecutorCatalog([OperationClass.Deploy]));
        var reader = CreateReader(
            authorization: CreateAuthorization(AuthorizationResult.Failed()),
            services: services);

        var act = () => reader.GetSupportedOperationKindsAsync(CreatePrincipal(), CancellationToken.None);

        await act.Should().ThrowAsync<Honua.Geoprocessing.GeoprocessingAuthorizationException>();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GetDeployOperations_List_TranslatesFiltersAndClampsPageSize()
    {
        var store = new RecordingWorkflowOperationStore(
            BuildDeployOperation(
                "op-1",
                targetId: "serving-us-west",
                desiredRevision: "rev-2",
                currentRevision: "rev-1",
                status: WorkflowOperationStatus.Submitted));
        using var services = CreateServices();
        var reader = CreateReader(store: store, services: services);

        var result = await reader.GetDeployOperationsAsync(
            CreatePrincipal(),
            new McpDeployOperationsArgument
            {
                Status = "Submitted",
                Kind = "Deploy",
                Page = 0,
                PageSize = 999,
            },
            CancellationToken.None);

        store.LastQuery.Should().NotBeNull();
        store.LastQuery!.Status.Should().Be(WorkflowOperationStatus.Submitted);
        store.LastQuery.Kind.Should().Be(WorkflowOperationKind.Deploy);
        store.LastQuery.Page.Should().Be(1);
        store.LastQuery.PageSize.Should().Be(200);
        result.GetProperty("page").GetInt32().Should().Be(1);
        result.GetProperty("pageSize").GetInt32().Should().Be(200);
        result.GetProperty("items")
            .EnumerateArray()
            .Should()
            .ContainSingle()
            .Which
            .GetProperty("operationId")
            .GetString()
            .Should()
            .Be("op-1");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GetDeployOperations_ById_ReturnsSingleItemEnvelope()
    {
        var store = new RecordingWorkflowOperationStore(
            BuildDeployOperation(
                "op-7",
                targetId: "serving-us-west",
                desiredRevision: "rev-7",
                currentRevision: "rev-6",
                status: WorkflowOperationStatus.Succeeded));
        using var services = CreateServices();
        var reader = CreateReader(store: store, services: services);

        var result = await reader.GetDeployOperationsAsync(
            CreatePrincipal(),
            new McpDeployOperationsArgument { OperationId = " op-7 " },
            CancellationToken.None);

        result.GetProperty("page").GetInt32().Should().Be(1);
        result.GetProperty("pageSize").GetInt32().Should().Be(1);
        result.GetProperty("totalCount").GetInt32().Should().Be(1);
        result.GetProperty("items")
            .EnumerateArray()
            .Should()
            .ContainSingle()
            .Which
            .GetProperty("target")
            .GetProperty("desiredRevision")
            .GetString()
            .Should()
            .Be("rev-7");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposeRollback_ExplicitRevision_RoutesForwardDeployPayload()
    {
        var store = new RecordingWorkflowOperationStore(
            BuildDeployOperation(
                "op-latest",
                targetId: "serving-us-west",
                desiredRevision: "rev-10",
                currentRevision: "rev-9",
                status: WorkflowOperationStatus.Succeeded));
        var gateway = new RecordingGateway(new OperationGatewayResult
        {
            Outcome = OperationGatewayOutcome.ProposalCreated,
            Decision = new GuardrailDecision(
                GuardrailTier.RequiresApproval,
                OperationClass.Deploy,
                HonuaEdition.Pro,
                "test"),
            ProposalId = "proposal-1",
            Message = "queued for approval",
        });

        using var services = CreateServices(
            gateway,
            new StaticExecutorCatalog([OperationClass.MetadataRelease, OperationClass.Deploy]));
        var reader = CreateReader(store: store, services: services);

        var output = await reader.ProposeRollbackAsync(
            CreatePrincipal(),
            new McpProposeRollbackArgument
            {
                TargetId = " serving-us-west ",
                ToRevision = " rev-9 ",
                Reason = "rollback bad release",
                IdempotencyKey = "rollback-key",
                ParameterOverrides = new Dictionary<string, string> { ["activePort"] = "5102", ["backupId"] = "not-the-backup" },
                BackupId = " honua-cert-snap ",
            },
            CancellationToken.None);

        output.Outcome.Should().Be(nameof(OperationGatewayOutcome.ProposalCreated));
        output.RequiresApproval.Should().BeTrue();
        output.ProposalId.Should().Be("proposal-1");
        output.ResourceUri.Should().NotBeNullOrWhiteSpace();
        output.SupportedKinds.Should().Equal("Deploy", "MetadataRelease");
        gateway.LastRequest.Should().NotBeNull();
        gateway.RouteCalls.Should().Be(0, "rollback proposals must never use the direct-execution route");
        gateway.ProposalCalls.Should().Be(1);
        gateway.LastRequest!.Kind.Should().Be(OperationClass.Deploy);
        gateway.LastRequest.RequestedBy.Should().Be("test:subject:-:ops-agent");
        gateway.LastRequest.RequestedByAgent.Should().Be("agent:test:subject:-:ops-agent");
        gateway.LastRequest.Reason.Should().Be("rollback bad release");
        gateway.LastRequest.IdempotencyKey.Should().Be("rollback-key");
        gateway.LastRequest.AutonomyContext.Should().BeNull("direct rollback has no originating finding");
        await services.GetRequiredService<IOperationEnvelopeFactory>().Received(1).CreateAcceptedAsync(
            "control-plane.deploy",
            Arg.Is<OperationPolicyContext>(context =>
                context.AuthorizationOutcome == "admin-policy-authorized" &&
                !context.ScopeGoverned &&
                context.PrincipalId == "test:subject:-:ops-agent" &&
                context.Roles.Contains("agent")),
            Arg.Any<CancellationToken>());

        var payload = DeployExecutionPayload.Parse(gateway.LastRequest.ExecutionPayload);
        payload.Should().NotBeNull();
        payload!.TargetId.Should().Be("serving-us-west");
        payload.ParameterOverrides.Should().Contain("activePort", "5102");
        payload.DesiredRevision.Should().Be("rev-9");
        payload.CurrentRevision.Should().Be("rev-10");
        payload.Rollback.Should().BeTrue();
        payload.BackupId.Should().Be("honua-cert-snap");
        payload.ParameterOverrides.Should().ContainKey("backupId");
        output.BlockingReasons.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposeRollback_WithBlockingReasons_SurfacesBlockingReasonsInOutput()
    {
        const string blockingReason =
            "restore-readback-incomplete: Reader compatibility is unknown, so the prior image was not started. Ensure the database schema journal is readable and configure ControlPlane:Restore:Revisions with the prior revision's MaxSchema.";
        var gateway = new RecordingGateway(new OperationGatewayResult
        {
            Outcome = OperationGatewayOutcome.ProposalCreated,
            Decision = new GuardrailDecision(
                GuardrailTier.RequiresApproval,
                OperationClass.Deploy,
                HonuaEdition.Pro,
                "test"),
            ProposalId = "proposal-blocked",
            BlockingReasons = [blockingReason],
            Message = $"Proposal created and awaiting approval, but plan has blocking reasons: {blockingReason}",
        });
        using var services = CreateServices(gateway);
        var reader = CreateReader(services: services);

        var output = await reader.ProposeRollbackAsync(
            CreatePrincipal(),
            new McpProposeRollbackArgument
            {
                TargetId = "serving-us-west",
                ToRevision = "rev-9",
            },
            CancellationToken.None);

        output.Outcome.Should().Be(nameof(OperationGatewayOutcome.ProposalCreated));
        output.RequiresApproval.Should().BeTrue();
        output.ProposalId.Should().Be("proposal-blocked");
        output.BlockingReasons.Should().Equal(blockingReason);
        output.Message.Should().Contain(PreMigrationRestoreCodes.ReadbackIncomplete)
            .And.Contain("ControlPlane:Restore:Revisions");
    }

    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProposeRollback_LocalDefaultBackup_SealsVerifiedSelectionBeforeApproval(bool verified)
    {
        var store = new RecordingWorkflowOperationStore(
            BuildDeployOperation("new", "local", "candidate", "installed", WorkflowOperationStatus.Succeeded),
            BuildDeployOperation("baseline", "local", "installed", "installed", WorkflowOperationStatus.Succeeded, DateTimeOffset.UtcNow.AddMinutes(-10)));
        var gateway = new RecordingGateway(new OperationGatewayResult
        {
            Outcome = OperationGatewayOutcome.ProposalCreated,
            Decision = new GuardrailDecision(GuardrailTier.RequiresApproval, OperationClass.Deploy, HonuaEdition.Pro, "approval"),
            ProposalId = "rollback-proposal"
        });
        var compose = Substitute.For<IComposeExecutorClient>();
        compose.ExecuteAsync(Arg.Is<ComposeExecutorRequest>(request => request.Op == "plan-rollback" && request.Image == "installed"),
            Arg.Any<CancellationToken>()).Returns(new ComposeExecutorResponse
            {
                Ok = verified,
                ReadbackComplete = verified,
                BackupId = verified ? "backup-selected" : null,
                Code = verified ? null : "restore-backup-unverified"
            });
        using var services = CreateServices(gateway, compose: compose);
        var options = new ControlPlaneOptions
        {
            DeployTargets = [new DeployTargetOptions { TargetId = "local", TargetKind = DeployTargetKind.LocalCompose }]
        };
        var result = await CreateReader(options: options, store: store, services: services).ProposeRollbackAsync(
            CreatePrincipal(), new McpProposeRollbackArgument { TargetId = "local" }, CancellationToken.None);
        if (verified)
        {
            result.ProposalId.Should().Be("rollback-proposal");
            var payload = DeployExecutionPayload.Parse(gateway.LastRequest!.ExecutionPayload)!;
            payload.DesiredRevision.Should().Be("installed");
            payload.CurrentRevision.Should().Be("candidate");
            payload.BackupId.Should().Be("backup-selected");
        }
        else
        {
            result.Outcome.Should().Be("Blocked");
            gateway.ProposalCalls.Should().Be(0);
        }
        await compose.DidNotReceive().ExecuteAsync(Arg.Is<ComposeExecutorRequest>(request => request.Op == "rollback"), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProposeRollback_WithoutRevision_UsesPriorDistinctSucceededRevision(bool repeatedConvergence)
    {
        var store = new RecordingWorkflowOperationStore(
            BuildDeployOperation(
                "op-new",
                targetId: "serving-us-west",
                desiredRevision: "rev-10",
                currentRevision: "rev-9",
                status: WorkflowOperationStatus.Succeeded,
                createdAt: DateTimeOffset.UtcNow),
            BuildDeployOperation(
                "op-prior",
                targetId: "serving-us-west",
                desiredRevision: "rev-9",
                currentRevision: "rev-8",
                status: WorkflowOperationStatus.Succeeded,
                createdAt: DateTimeOffset.UtcNow.AddMinutes(-10)));
        var gateway = new RecordingGateway(new OperationGatewayResult
        {
            Outcome = OperationGatewayOutcome.ProposalCreated,
            Decision = new GuardrailDecision(
                GuardrailTier.RequiresApproval,
                OperationClass.Deploy,
                HonuaEdition.Pro,
                "model-facing-proposal-requires-approval"),
            ProposalId = "proposal-rollback",
            Message = "queued for approval",
        });

        if (repeatedConvergence)
        {
            await store.TryCreateAsync(BuildDeployOperation("op-repeat", "serving-us-west", "rev-10", "rev-10",
                WorkflowOperationStatus.Succeeded, DateTimeOffset.UtcNow.AddMinutes(1)));
        }

        using var services = CreateServices(gateway);
        var reader = CreateReader(store: store, services: services);

        var output = await reader.ProposeRollbackAsync(
            CreatePrincipal(),
            new McpProposeRollbackArgument { TargetId = "serving-us-west" },
            CancellationToken.None);

        output.Outcome.Should().Be(nameof(OperationGatewayOutcome.ProposalCreated));
        output.RequiresApproval.Should().BeTrue();
        gateway.RouteCalls.Should().Be(0, "a direct-execute edition default cannot bypass approval");
        gateway.ProposalCalls.Should().Be(1);
        gateway.LastRequest.Should().NotBeNull();
        gateway.LastRequest!.IdempotencyKey.Should().Be("rollback:serving-us-west:rev-9");

        var payload = DeployExecutionPayload.Parse(gateway.LastRequest.ExecutionPayload);
        payload.Should().NotBeNull();
        payload!.DesiredRevision.Should().Be("rev-9");
        payload.CurrentRevision.Should().Be("rev-10");
        payload.Rollback.Should().BeTrue();
        payload.BackupId.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposeRollback_ReadOnlyOAuthScope_IsDeniedBeforeProposalPersistence()
    {
        var gateway = new RecordingGateway(new OperationGatewayResult
        {
            Outcome = OperationGatewayOutcome.ProposalCreated,
            Decision = new GuardrailDecision(GuardrailTier.RequiresApproval, OperationClass.Deploy, HonuaEdition.Pro, "test"),
        });
        using var services = CreateServices(gateway);
        var reader = CreateReader(scopeAuthorizer: new OperatorScopeAuthorizer(), services: services);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "ops-agent"),
            new Claim(OperatorScopeCatalog.ScopeGovernedClaimType, OperatorScopeCatalog.ScopeGovernedClaimValue),
            new Claim(OperatorScopeCatalog.ScopeClaimType, OperatorScopeCatalog.Read),
        ], "test"));

        var act = () => reader.ProposeRollbackAsync(principal,
            new McpProposeRollbackArgument { TargetId = "serving-us-west", ToRevision = "rev-9" },
            CancellationToken.None);

        await act.Should().ThrowAsync<Honua.Geoprocessing.GeoprocessingAuthorizationException>();
        gateway.ProposalCalls.Should().Be(0);
        gateway.RouteCalls.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposePlatformReleaseConvergence_TargetVersionMismatch_RejectsWithTypedCodeAndPreflightEcho()
    {
        var gateway = ConvergenceGateway();
        using var services = CreateServices(gateway);
        var reader = CreateReader(services: services);

        var output = await reader.ProposePlatformReleaseConvergenceAsync(
            CreatePrincipal(),
            new McpPlatformReleaseConvergenceArgument { TargetVersion = " 2026.1-rc.3 " },
            CancellationToken.None);

        output.Outcome.Should().Be("rejected");
        output.Code.Should().Be("platform_release_version_mismatch");
        output.RequiresApproval.Should().BeFalse();
        output.ProposalId.Should().BeNull();
        output.Targets.Should().BeNull();
        output.DeclaredVersion.Should().Be("2026.07.01");
        output.TargetVersion.Should().Be("2026.1-rc.3");
        output.ServingArtifactReference.Should().Be("ghcr.io/honua/server:2026.07.01");
        output.IsCoVersioned.Should().BeFalse("the fixture's serving-pinned target diverges from the release");
        output.Message.Should().Contain("2026.1-rc.3").And.Contain("2026.07.01");
        gateway.ProposalCalls.Should().Be(0);
        gateway.RouteCalls.Should().Be(0);
        await services.GetRequiredService<IOperationEnvelopeFactory>().DidNotReceiveWithAnyArgs()
            .CreateAcceptedAsync(default!, default!, default);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposePlatformReleaseConvergence_TargetVersionMatchesDeclared_SealsProposalAsToday()
    {
        var gateway = ConvergenceGateway();
        using var services = CreateServices(gateway);
        var reader = CreateReader(services: services);

        var output = await reader.ProposePlatformReleaseConvergenceAsync(
            CreatePrincipal(),
            new McpPlatformReleaseConvergenceArgument { TargetVersion = "honua-v2026.07.01" },
            CancellationToken.None);

        output.Outcome.Should().Be("completed");
        output.Code.Should().BeNull();
        output.RequiresApproval.Should().BeTrue();
        output.Targets.Should().ContainSingle(target => target.TargetId == "serving-us-west" && target.ProposalId == "proposal-converge");
        output.Targets.Should().ContainSingle(target => target.TargetId == "serving-pinned" && target.Outcome == "skipped-pinned");
        gateway.ProposalCalls.Should().Be(1);
        gateway.RouteCalls.Should().Be(0);
        gateway.LastRequest!.IdempotencyKey.Should().Be("converge:2026.07.01:serving-us-west");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposePlatformReleaseConvergence_CompatibleRemoteRollbackWithoutRestore_IsNotBlocked()
    {
        var gateway = ConvergenceGateway();
        using var services = CreateServices(gateway);
        var rollback = BuildDeployOperation("compatible-rollback", "serving-us-west", "rc1", "candidate",
            WorkflowOperationStatus.Succeeded);
        rollback = rollback with
        {
            Audit = new OperationAuditInfo { IdempotencyKey = "compatible-rollback-key" },
            Deploy = rollback.Deploy! with { PreMigrationBackupId = "backup-verified" }
        };
        var store = new RecordingWorkflowOperationStore(rollback);
        var reader = CreateReader(store: store, services: services);

        var result = await reader.ProposePlatformReleaseConvergenceAsync(
            CreatePrincipal(), new McpPlatformReleaseConvergenceArgument(), CancellationToken.None);

        result.Targets.Should().ContainSingle(target => target.TargetId == "serving-us-west" && target.ProposalId == "proposal-converge");
        gateway.LastRequest!.IdempotencyKey.Should().Be("converge:2026.07.01:serving-us-west:after:compatible-rollback");
        await reader.ProposePlatformReleaseConvergenceAsync(
            CreatePrincipal(), new McpPlatformReleaseConvergenceArgument(), CancellationToken.None);
        gateway.LastRequest!.IdempotencyKey.Should().Be("converge:2026.07.01:serving-us-west:after:compatible-rollback");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposePlatformReleaseConvergence_AfterRollback_DefaultKeyChangesAndRetriesRemainStable()
    {
        var gateway = ConvergenceGateway();
        var observer = Substitute.For<IManagedComposeObserver>();
        var observedImage = "rc1";
        var incarnation = new string('c', 64);
        observer.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => new OpsManagedTargetHealthView[]
        {
            new() { TargetId = "serving-us-west", Available = true, Status = "Healthy", RunningImage = observedImage, ServingIncarnation = incarnation }
        });
        using var services = CreateServices(gateway, managedComposeObserver: observer);
        var store = new RecordingWorkflowOperationStore();
        var options = CreateOptions();
        options.DeployTargets[0].TargetKind = DeployTargetKind.LocalCompose;
        var reader = CreateReader(options: options, store: store, services: services);
        var argument = new McpPlatformReleaseConvergenceArgument();
        await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(), argument, CancellationToken.None);
        var initialKey = gateway.LastRequest!.IdempotencyKey;
        await store.TryCreateAsync(BuildDeployOperation("compose-baseline-fixture", "serving-us-west", "rc1", "rc1",
            WorkflowOperationStatus.Succeeded, DateTimeOffset.UtcNow.AddMinutes(-1)));
        await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(), argument, CancellationToken.None);
        gateway.LastRequest!.IdempotencyKey.Should().Be(initialKey);

        await store.TryCreateAsync(BuildDeployOperation("other-deploy", "serving-us-west", "other", "rc1",
            WorkflowOperationStatus.Succeeded, DateTimeOffset.UtcNow.AddSeconds(-30)));
        await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(), argument, CancellationToken.None);
        gateway.LastRequest!.IdempotencyKey.Should().Be(initialKey, "a forward deploy is not a completed rollback");

        var failedRollback = BuildDeployOperation("failed-rollback", "serving-us-west", "rc1", "other",
            WorkflowOperationStatus.Failed, DateTimeOffset.UtcNow.AddSeconds(-10));
        await store.TryCreateAsync(failedRollback with { Deploy = failedRollback.Deploy! with { PreMigrationBackupId = "backup-verified" } });
        await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(), argument, CancellationToken.None);
        gateway.LastRequest!.IdempotencyKey.Should().Be(initialKey, "a failed rollback must not advance the key");

        await store.TryCreateAsync(BuildDeployOperation("candidate-deploy", "serving-us-west", "ghcr.io/honua/server:2026.07.01", "rc1",
            WorkflowOperationStatus.Succeeded, DateTimeOffset.UtcNow));
        observedImage = "ghcr.io/honua/server:2026.07.01";
        var converged = await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(), argument, CancellationToken.None);
        converged.Targets.Should().Contain(target => target.TargetId == "serving-us-west" && target.Outcome == "already-converged");
        observedImage = "rc1";
        incarnation = new string('d', 64);
        // The new container may be visible before the rollback child reaches success.
        var activeRestore = new WorkflowOperationRecord
        {
            OperationId = "active-rollback",
            Kind = WorkflowOperationKind.PreMigrationRestore,
            Status = WorkflowOperationStatus.Reconciling,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var owner = activeRestore with { OperationId = RestoreDeployAdmission.CellOwnerId, CurrentPhase = activeRestore.OperationId };
        await store.TryCreateAsync(activeRestore);
        await store.TryCreateAsync(owner);
        var callsBeforeActive = gateway.ProposalCalls;
        var active = await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(), argument, CancellationToken.None);
        active.Targets.Should().ContainSingle(target => target.TargetId == "serving-us-west" && target.Outcome == "blocked");
        gateway.ProposalCalls.Should().Be(callsBeforeActive);
        await store.TrySetAsync(owner with { CurrentPhase = null });

        var rollback = BuildDeployOperation("rollback-deploy", "serving-us-west", "rc1", "ghcr.io/honua/server:2026.07.01",
            WorkflowOperationStatus.Succeeded, DateTimeOffset.UtcNow.AddMinutes(1));
        rollback = rollback with
        {
            Audit = new OperationAuditInfo { IdempotencyKey = "restore-rollback" },
            Deploy = rollback.Deploy! with { PreMigrationBackupId = "backup-verified" }
        };
        var restore = new WorkflowOperationRecord
        {
            OperationId = "restore-rollback",
            Kind = WorkflowOperationKind.PreMigrationRestore,
            Status = WorkflowOperationStatus.Reconciling,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            PreMigrationRestore = new PreMigrationRestoreContext
            {
                Payload = "{}",
                Phase = "awaiting-local-deploy",
                ApprovedBy = "approver",
                DeployOperationId = rollback.OperationId
            }
        };
        await store.TryCreateAsync(rollback);
        await store.TryCreateAsync(restore);
        var callsBeforePending = gateway.ProposalCalls;
        var pending = await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(), argument, CancellationToken.None);
        pending.Targets.Should().ContainSingle(target => target.TargetId == "serving-us-west" && target.Outcome == "blocked");
        gateway.ProposalCalls.Should().Be(callsBeforePending);
        await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(),
            new McpPlatformReleaseConvergenceArgument { IdempotencyKey = "manual-key" }, CancellationToken.None);
        gateway.LastRequest!.IdempotencyKey.Should().Be("manual-key:serving-us-west");
        await store.TrySetAsync(restore with { Status = WorkflowOperationStatus.Failed });
        var failed = await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(), argument, CancellationToken.None);
        failed.Targets.Should().ContainSingle(target => target.TargetId == "serving-us-west" && target.Outcome == "blocked");
        gateway.ProposalCalls.Should().Be(callsBeforePending + 1);
        await store.TrySetAsync(restore with
        {
            Status = WorkflowOperationStatus.Succeeded,
            PreMigrationRestore = restore.PreMigrationRestore with { DeployOperationId = "another-deploy" }
        });
        var mismatched = await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(), argument, CancellationToken.None);
        mismatched.Targets.Should().ContainSingle(target => target.TargetId == "serving-us-west" && target.Outcome == "blocked");
        gateway.ProposalCalls.Should().Be(callsBeforePending + 1);
        await store.TrySetAsync(restore with { Status = WorkflowOperationStatus.Succeeded });
        await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(), argument, CancellationToken.None);
        var nextKey = gateway.LastRequest!.IdempotencyKey;
        nextKey.Should().NotBe(initialKey);
        nextKey.Should().EndWith(":after:rollback-deploy");
        await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(), argument, CancellationToken.None);
        gateway.LastRequest!.IdempotencyKey.Should().Be(nextKey);
        await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(),
            new McpPlatformReleaseConvergenceArgument { IdempotencyKey = "caller-key" }, CancellationToken.None);
        gateway.LastRequest!.IdempotencyKey.Should().Be("caller-key:serving-us-west");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposePlatformReleaseConvergence_LocalLiveOrExplicitKey_DoesNotReadDeployHistory()
    {
        var desired = "sha256:" + new string('a', 64);
        var observed = desired;
        var options = new ControlPlaneOptions
        {
            PlatformRelease = new() { Version = "2026.1-rc.2", ServingArtifactReference = desired },
            DeployTargets = [new() { TargetId = "compose-local", TargetKind = DeployTargetKind.LocalCompose }]
        };
        var observer = Substitute.For<IManagedComposeObserver>();
        observer.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => new OpsManagedTargetHealthView[]
        {
            new() { TargetId = "compose-local", Available = true, Status = "Healthy", RunningImage = observed }
        });
        var store = Substitute.For<IWorkflowOperationStore>();
        var gateway = ConvergenceGateway();
        using var services = CreateServices(gateway, managedComposeObserver: observer);
        var reader = CreateReader(options: options, store: store, services: services);

        var converged = await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(),
            new McpPlatformReleaseConvergenceArgument(), CancellationToken.None);
        converged.Targets.Should().ContainSingle(target => target.Outcome == "already-converged");
        observed = "sha256:" + new string('b', 64);
        await reader.ProposePlatformReleaseConvergenceAsync(CreatePrincipal(),
            new McpPlatformReleaseConvergenceArgument { IdempotencyKey = "caller-key" }, CancellationToken.None);
        gateway.LastRequest!.IdempotencyKey.Should().Be("caller-key:compose-local");
        await store.DidNotReceive().GetMostRecentSucceededDeployByTargetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposePlatformReleaseConvergence_NoDeclaredRelease_KeepsTheExistingPreconditionOutcome()
    {
        var gateway = ConvergenceGateway();
        using var services = CreateServices(gateway);
        var options = CreateOptions();
        options.PlatformRelease = new PlatformReleaseOptions();
        var reader = CreateReader(options: options, services: services);

        var act = () => reader.ProposePlatformReleaseConvergenceAsync(
            CreatePrincipal(),
            new McpPlatformReleaseConvergenceArgument { TargetVersion = "2026.1-rc.3" },
            CancellationToken.None);

        await act.Should().ThrowAsync<Honua.Geoprocessing.GeoprocessingPreconditionFailedException>()
            .WithMessage("A platform release is not declared.");
        gateway.ProposalCalls.Should().Be(0);
    }

    private static RecordingGateway ConvergenceGateway() => new(new OperationGatewayResult
    {
        Outcome = OperationGatewayOutcome.ProposalCreated,
        Decision = new GuardrailDecision(GuardrailTier.RequiresApproval, OperationClass.Deploy, HonuaEdition.Pro, "test"),
        ProposalId = "proposal-converge",
    });

    [Theory]
    [InlineData("stale", "unavailable")]
    [InlineData("partial", "partial")]
    [InlineData("unavailable", "unavailable")]
    [InlineData("unverified", "unavailable")]
    [InlineData("notConfigured", "notConfigured")]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposeFinding_IncompleteDeploymentEvidence_BlocksBeforeProposalOrActuation(
        string scenario, string expectedCompleteness)
    {
        var evaluation = DeploymentFindingFixture(scenario);
        evaluation.Posture.Sources.Single().Completeness.Should().Be(expectedCompleteness);
        // The diagnosis survives even when its required source cannot authorize an action.
        evaluation.Findings.Single().Subject.TargetId.Should().Be("serving-us-west");
        var source = Substitute.For<IOpsFindingsEvidenceSource>();
        source.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>()).Returns(evaluation);
        var gateway = FindingGateway();
        using var services = CreateServices(gateway, findings: source);
        var reader = CreateReader(services: services);

        var propose = () => reader.ProposeFindingAsync(CreatePrincipal(),
            new McpProposeFindingArgument { FindingId = "deployment-fixture", CandidateId = "serving-us-west" },
            CancellationToken.None);

        // Not done, in plain words: which evidence is missing and what to do next.
        var refusal = (await propose.Should().ThrowAsync<Honua.Geoprocessing.GeoprocessingPreconditionFailedException>()).Which.Message;
        refusal.Should().StartWith("No proposal was filed")
            .And.Contain(evaluation.Posture.Sources.Single().SourceId)
            .And.Contain(OpsFindingsTool.ToolName)
            .And.NotContain("evidencePostureNotActionable");
        gateway.ProposalCalls.Should().Be(0);
        gateway.RouteCalls.Should().Be(0);
        await services.GetRequiredService<IOperationEnvelopeFactory>().DidNotReceive()
            .CreateAcceptedAsync(Arg.Any<string>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("actor")]
    [InlineData("scope")]
    [InlineData("target")]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposeFinding_UnauthorizedDeploymentRequest_CreatesNoProposal(string denial)
    {
        var source = Substitute.For<IOpsFindingsEvidenceSource>();
        source.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>()).Returns(DeploymentFindingFixture("complete"));
        var gateway = FindingGateway();
        using var services = CreateServices(gateway, findings: source);
        var reader = CreateReader(
            authorization: CreateAuthorization(denial == "actor" ? AuthorizationResult.Failed() : AuthorizationResult.Success()),
            scopeAuthorizer: new OperatorScopeAuthorizer(), services: services);
        var principal = denial == "scope"
            ? new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "ops-agent"),
                new Claim(OperatorScopeCatalog.ScopeGovernedClaimType, OperatorScopeCatalog.ScopeGovernedClaimValue),
                new Claim(OperatorScopeCatalog.ScopeClaimType, OperatorScopeCatalog.Read),
            ], "test"))
            : CreatePrincipal();

        var act = () => reader.ProposeFindingAsync(principal,
            new McpProposeFindingArgument
            {
                FindingId = "deployment-fixture",
                CandidateId = denial == "target" ? "another-target" : "serving-us-west",
            }, CancellationToken.None);

        if (denial == "target")
            await act.Should().ThrowAsync<Honua.Geoprocessing.GeoprocessingValidationException>();
        else
            await act.Should().ThrowAsync<Honua.Geoprocessing.GeoprocessingAuthorizationException>();
        gateway.ProposalCalls.Should().Be(0);
        gateway.RouteCalls.Should().Be(0);
        await services.GetRequiredService<IOperationEnvelopeFactory>().DidNotReceive()
            .CreateAcceptedAsync(Arg.Any<string>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposeFinding_CompleteDeploymentEvidence_SealsOnlyTheBoundAction()
    {
        var source = Substitute.For<IOpsFindingsEvidenceSource>();
        source.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>()).Returns(DeploymentFindingFixture("complete"));
        var gateway = FindingGateway();
        using var services = CreateServices(gateway, findings: source);
        var result = await CreateReader(services: services).ProposeFindingAsync(CreatePrincipal(),
            new McpProposeFindingArgument { FindingId = "deployment-fixture", CandidateId = "serving-us-west" },
            CancellationToken.None);

        result.RequiresApproval.Should().BeTrue();
        result.ProposalId.Should().Be("deployment-proposal");
        result.ExecutionOperationId.Should().BeNull();
        gateway.ProposalCalls.Should().Be(1);
        gateway.RouteCalls.Should().Be(0);
        // Authentication scheme + subject kind + absent issuer + subject ID.
        gateway.LastRequest!.RequestedBy.Should().Be("test:subject:-:ops-agent");
        gateway.LastRequest.IdempotencyKey.Should().Be("deployment-fixture");
        var provenance = gateway.LastRequest.AutonomyContext;
        provenance.Should().NotBeNull("the CLI and durable audit must retain the source finding");
        provenance!.FindingId.Should().Be("deployment-fixture");
        provenance.Rule.Should().Be(OpsFindingsService.RuleDeployManualIntervention);
        provenance.ActionDiscriminator.Should().Be("deploy.converge");
        provenance.ActionMarkedAutoSafe.Should().BeFalse();
        provenance.BlastRadius.Should().Be(2);
        provenance.EvidenceRefs.Should().Contain("workflow-operation:deploy-fixture");
        provenance.EvidenceRefs.Should().Contain(reference => reference.StartsWith(
            "evidence:" + EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations + ":",
            StringComparison.Ordinal));
        var payload = DeployExecutionPayload.Parse(gateway.LastRequest.ExecutionPayload!);
        payload!.TargetId.Should().Be("serving-us-west");
        payload.DesiredRevision.Should().Be("rev-2");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ProposeFinding_ConditionRecursWithNewCounts_ReturnsPendingProposalThenRenewsAfterItFinished()
    {
        var source = Substitute.For<IOpsFindingsEvidenceSource>();
        source.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>()).Returns(
            DeploymentFindingFixture("complete", "Apply the declared revision; 3 replicas lag."),
            DeploymentFindingFixture("complete", "Apply the declared revision; 4 replicas lag."),
            DeploymentFindingFixture("complete", "Apply the declared revision; 5 replicas lag."));
        var auditLog = Substitute.For<IAuditLog>();
        auditLog.RecordAsync(Arg.Any<AuditEvent>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<string?>("audit-finding"));
        var instances = new VolatileOperationInstanceStore();
        var gateway = FindingGateway();
        using var services = CreateServices(
            gateway,
            findings: source,
            envelopeFactory: new OperationEnvelopeFactory(instances, auditLog, TimeProvider.System));
        var reader = CreateReader(services: services);
        var argument = new McpProposeFindingArgument { FindingId = "deployment-fixture", CandidateId = "serving-us-west" };

        var first = await reader.ProposeFindingAsync(CreatePrincipal(), argument, CancellationToken.None);
        var firstInvocation = gateway.LastRequest!.OperationInstanceId!;
        var whilePending = await reader.ProposeFindingAsync(CreatePrincipal(), argument, CancellationToken.None);
        var pendingInvocation = gateway.LastRequest!.OperationInstanceId;
        var finished = await instances.GetAsync(firstInvocation);
        await instances.SetAsync(finished! with { Status = OperationHandleStatus.Completed });
        var recurrence = await reader.ProposeFindingAsync(CreatePrincipal(), argument, CancellationToken.None);

        first.RequiresApproval.Should().BeTrue(first.Message);
        whilePending.RequiresApproval.Should().BeTrue(whilePending.Message);
        pendingInvocation.Should().Be(firstInvocation, "a pending proposal for the finding keeps its invocation");
        recurrence.RequiresApproval.Should().BeTrue(recurrence.Message);
        gateway.LastRequest!.OperationInstanceId.Should().NotBe(firstInvocation, "a finished invocation is renewed");
        gateway.ProposalCalls.Should().Be(3);
        (await instances.GetAsync(firstInvocation))!.OperationId.Should().Be("control-plane.deploy");
    }

    private static RecordingGateway FindingGateway() => new(new OperationGatewayResult
    {
        Outcome = OperationGatewayOutcome.ProposalCreated,
        Decision = new GuardrailDecision(GuardrailTier.RequiresApproval, OperationClass.Deploy, HonuaEdition.Pro, "test"),
        ProposalId = "deployment-proposal",
    });

    internal static OpsFindingsEvaluation DeploymentFindingFixture(string scenario, string actionReason = "Apply the declared revision")
    {
        // Fixed, independently specified source observations, not a snapshot of runtime output.
        var now = new DateTimeOffset(2026, 9, 6, 12, 0, 0, TimeSpan.Zero);
        const string sourceId = EvidencePostureVocabulary.SourceIds.FindingsWorkflowOperations;
        const string backend = EvidencePostureVocabulary.BackendKinds.DurableStore;
        var age = TimeSpan.FromMinutes(5);
        var envelope = scenario switch
        {
            "complete" => EvidencePostureFactory.Complete(sourceId, backend, "fixture-redis", now, age),
            "stale" => EvidencePostureFactory.Complete(sourceId, backend, "fixture-redis", now.AddHours(-1), age),
            "partial" => EvidencePostureFactory.Partial(sourceId, backend, "fixture-redis", now, age,
                EvidencePostureVocabulary.ReasonCodes.PartialResult),
            "unavailable" => EvidencePostureFactory.Unavailable(sourceId, backend, "fixture-redis",
                EvidencePostureVocabulary.ReasonCodes.SourceUnavailable),
            "unverified" => EvidencePostureFactory.Complete(sourceId, EvidencePostureVocabulary.BackendKinds.Unverified,
                "fixture-redis", now, age),
            "notConfigured" => EvidencePostureFactory.NotConfigured(sourceId, backend, "fixture-redis"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        return new OpsFindingsEvaluation
        {
            EvaluatedAt = now,
            Posture = EvidencePostureFactory.Build(now, envelope),
            Findings = [new OpsFinding
            {
                Id = "deployment-fixture",
                Rule = OpsFindingsService.RuleDeployManualIntervention,
                Severity = OpsFindingSeverity.Critical,
                Title = "Deployment requires intervention",
                Explanation = "The fixture is serving rev-1; the approved desired revision is rev-2.",
                DetectedAt = now,
                Subject = new OpsFindingSubject { TargetId = "serving-us-west", OperationId = "deploy-fixture" },
                EvidenceRefs = ["workflow-operation:deploy-fixture"],
                RecommendedAction = new OpsFindingRecommendedAction
                {
                    Kind = OperationClass.Deploy,
                    Summary = "Converge deployment",
                    ActionDiscriminator = "deploy.converge",
                    AutoSafe = false,
                    BlastRadius = 2,
                    Reason = actionReason,
                    ExecutionPayload = new DeployExecutionPayload
                    { TargetId = "serving-us-west", CurrentRevision = "rev-1", DesiredRevision = "rev-2" }.Serialize(),
                },
            }],
        };
    }

    internal static McpPlatformOpsReader CreateReader(
        ControlPlaneOptions? options = null,
        IWorkflowOperationStore? store = null,
        IAuthorizationService? authorization = null,
        IOperatorScopeAuthorizer? scopeAuthorizer = null,
        IServiceProvider? services = null)
        => new(
            new StaticOptionsMonitor<ControlPlaneOptions>(options ?? CreateOptions()),
            CreateDeployService(store ?? new RecordingWorkflowOperationStore()),
            authorization ?? CreateAuthorization(AuthorizationResult.Success()),
            scopeAuthorizer ?? NullOperatorScopeAuthorizer.Instance,
            services ?? CreateServices());

    private static DeployWorkflowService CreateDeployService(IWorkflowOperationStore store)
        => new(
            Substitute.For<IDeployTargetRegistry>(),
            [store],
            Array.Empty<IDeployBackend>(),
            Substitute.For<IOperatorApprovalEvaluator>(),
            NullLogger<DeployWorkflowService>.Instance);

    private static IAuthorizationService CreateAuthorization(AuthorizationResult result)
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object>(),
                AuthenticationExtensions.OpsReadPolicy)
            .Returns(result);
        authorization.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object>(),
                AuthenticationExtensions.AdminPolicy)
            .Returns(result);
        return authorization;
    }

    internal static ServiceProvider CreateServices(
        IOperationGateway? gateway = null,
        IOperationExecutorCatalog? catalog = null,
        IOpsFindingsEvidenceSource? findings = null,
        IHttpContextAccessor? accessor = null,
        IAdminApiKeyStore? apiKeys = null,
        Honua.Infrastructure.MultiTenancy.TenantContextOptions? tenantOptions = null,
        IManagedComposeObserver? managedComposeObserver = null,
        IComposeExecutorClient? compose = null,
        IOperationEnvelopeFactory? envelopeFactory = null)
    {
        var services = new ServiceCollection();
        if (managedComposeObserver is not null) services.AddSingleton(managedComposeObserver);
        if (compose is not null) services.AddSingleton(compose);
        if (tenantOptions is not null)
        {
            services.AddSingleton(Options.Create(tenantOptions));
        }
        if (accessor is not null)
        {
            services.AddSingleton(accessor);
        }
        if (apiKeys is not null)
        {
            services.AddSingleton(apiKeys);
        }
        services.AddSingleton(envelopeFactory ?? AcceptingEnvelopeFactory());
        if (findings is not null)
        {
            services.AddSingleton(findings);
        }
        if (gateway is not null)
        {
            services.AddSingleton(gateway);
        }

        if (catalog is not null)
        {
            services.AddSingleton(catalog);
        }

        return services.BuildServiceProvider();
    }

    private static IOperationEnvelopeFactory AcceptingEnvelopeFactory()
    {
        var envelopeFactory = Substitute.For<IOperationEnvelopeFactory>();
        var now = DateTimeOffset.UtcNow;
        envelopeFactory.CreateAcceptedAsync(
                Arg.Any<string>(),
                Arg.Any<OperationPolicyContext>(),
                Arg.Any<CancellationToken>())
            .Returns(new OperationHandle
            {
                OperationInstanceId = "opinst-rollback",
                OperationId = "control-plane.deploy",
                Status = OperationHandleStatus.Accepted,
                CorrelationId = "corr-rollback",
                AuditId = "audit-rollback",
                CreatedAt = now,
                UpdatedAt = now,
            });
        return envelopeFactory;
    }

    internal static ClaimsPrincipal CreatePrincipal()
        => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "ops-agent"),
                new Claim(ClaimTypes.NameIdentifier, "ops-agent"),
            ],
            "test"));

    internal static ClaimsPrincipal CreateApiKeyPrincipal(Guid apiKeyId)
        => new(new ClaimsIdentity(
            [new Claim("api_key_id", apiKeyId.ToString("D"))],
            AuthenticationExtensions.ApiKeyScheme));

    private static bool IsOpsReadResource(object resource, ClaimsPrincipal principal)
        => resource is DefaultHttpContext context &&
            ReferenceEquals(context.User, principal) &&
            string.Equals(context.Request.Method, HttpMethods.Get, StringComparison.Ordinal);

    internal static ControlPlaneOptions CreateOptions()
        => new()
        {
            PlatformRelease = new PlatformReleaseOptions
            {
                Version = "2026.07.01",
                ServingArtifactReference = "ghcr.io/honua/server:2026.07.01",
                Workers =
                [
                    new PlatformReleaseWorkerImageOptions
                    {
                        RuntimeProfile = "gdal",
                        ArtifactReference = "ghcr.io/honua/worker-gdal:2026.07.01",
                    },
                ],
            },
            DeployTargets =
            [
                new DeployTargetOptions
                {
                    TargetId = "serving-us-west",
                    TargetKind = DeployTargetKind.AwsEcs,
                    Backend = "honua-aws-ecs-alb",
                    Environment = "prod",
                    TargetName = "Serving west",
                },
                new DeployTargetOptions
                {
                    TargetId = "serving-pinned",
                    TargetKind = DeployTargetKind.AwsEcs,
                    Backend = "honua-aws-ecs-alb",
                    Environment = "prod",
                    TargetName = "Pinned",
                    ArtifactReference = "ghcr.io/honua/server:old",
                },
            ],
            ExecutionWorkloads =
            [
                new ExecutionWorkloadOptions
                {
                    WorkloadId = "gp-gdal",
                    TargetKind = BatchComputeTargetKind.LocalProcess,
                    Backend = "local-process",
                    WorkloadName = "GDAL workers",
                    RuntimeProfile = "gdal",
                },
            ],
        };

    private static WorkflowOperationRecord BuildDeployOperation(
        string operationId,
        string targetId,
        string desiredRevision,
        string? currentRevision,
        WorkflowOperationStatus status,
        DateTimeOffset? createdAt = null)
    {
        var created = createdAt ?? DateTimeOffset.UtcNow;
        return new WorkflowOperationRecord
        {
            OperationId = operationId,
            Kind = WorkflowOperationKind.Deploy,
            Status = status,
            CreatedAt = created,
            UpdatedAt = created,
            Deploy = new DeployOperationSpec
            {
                TargetId = targetId,
                TargetKind = DeployTargetKind.AwsEcs,
                Backend = "honua-aws-ecs-alb",
                Environment = "prod",
                TargetName = "Honua serving",
                CurrentRevision = currentRevision,
                DesiredRevision = desiredRevision,
            },
        };
    }

    private sealed class RecordingWorkflowOperationStore(params WorkflowOperationRecord[] operations) : IWorkflowOperationStore
    {
        private readonly Dictionary<string, WorkflowOperationRecord> _operations =
            operations.ToDictionary(operation => operation.OperationId, StringComparer.Ordinal);

        public WorkflowOperationQuery? LastQuery { get; private set; }

        public Task<bool> TryAcquireLeaseAsync(
            string operationId,
            string ownerId,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> RenewLeaseAsync(
            string operationId,
            string ownerId,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task ReleaseLeaseAsync(
            string operationId,
            string ownerId,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> TryCreateAsync(
            WorkflowOperationRecord operation,
            TimeSpan? ttl = null,
            CancellationToken cancellationToken = default)
        {
            var created = !_operations.ContainsKey(operation.OperationId);
            _operations[operation.OperationId] = operation;
            return Task.FromResult(created);
        }

        public Task<WorkflowOperationRecord?> GetAsync(
            string operationId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_operations.GetValueOrDefault(operationId));

        public Task<WorkflowOperationRecord?> GetByMetadataPackageIdAsync(
            string packageId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_operations.Values.FirstOrDefault(
                operation => string.Equals(operation.MetadataRelease?.PackageId, packageId, StringComparison.Ordinal)));

        public Task SetAsync(
            WorkflowOperationRecord operation,
            TimeSpan? ttl = null,
            CancellationToken cancellationToken = default)
        {
            _operations[operation.OperationId] = operation;
            return Task.CompletedTask;
        }

        public Task<bool> TrySetAsync(
            WorkflowOperationRecord operation,
            TimeSpan? ttl = null,
            CancellationToken cancellationToken = default)
        {
            _operations[operation.OperationId] = operation;
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<WorkflowOperationRecord>> ListActiveAsync(
            WorkflowOperationKind? kind = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkflowOperationRecord>>(
                _operations.Values
                    .Where(operation => !kind.HasValue || operation.Kind == kind.Value)
                    .ToArray());

        public Task<WorkflowOperationPage> QueryAsync(
            WorkflowOperationQuery query,
            CancellationToken cancellationToken = default)
        {
            LastQuery = query;
            var filtered = _operations.Values
                .Where(operation => !query.Kind.HasValue || operation.Kind == query.Kind.Value)
                .Where(operation => !query.Status.HasValue || operation.Status == query.Status.Value)
                .OrderByDescending(operation => operation.CreatedAt)
                .ToArray();
            var items = filtered
                .Skip((query.Page - 1) * query.PageSize)
                .Take(query.PageSize)
                .ToArray();

            return Task.FromResult(new WorkflowOperationPage
            {
                Items = items,
                Page = query.Page,
                PageSize = query.PageSize,
                TotalCount = filtered.Length,
                HasMore = query.Page * query.PageSize < filtered.Length,
            });
        }

        public Task<WorkflowOperationRecord?> GetMostRecentSucceededDeployByTargetAsync(
            string targetId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_operations.Values
                .Where(operation =>
                    operation.Kind == WorkflowOperationKind.Deploy &&
                    operation.Status == WorkflowOperationStatus.Succeeded &&
                    string.Equals(operation.Deploy?.TargetId, targetId, StringComparison.Ordinal))
                .OrderByDescending(operation => operation.CreatedAt)
                .FirstOrDefault());
    }

    private sealed class RecordingGateway(OperationGatewayResult result) : IOperationGateway
    {
        public OperationGatewayRequest? LastRequest { get; private set; }

        public int RouteCalls { get; private set; }

        public int ProposalCalls { get; private set; }

        public Task<OperationGatewayResult> RouteAsync(
            OperationGatewayRequest request,
            CancellationToken cancellationToken = default)
        {
            RouteCalls++;
            LastRequest = request;
            return Task.FromResult(result);
        }

        public Task<OperationGatewayResult> CreateApprovalProposalAsync(
            string operationInstanceId,
            OperationGatewayRequest request,
            CancellationToken cancellationToken = default)
        {
            ProposalCalls++;
            LastRequest = request;
            return Task.FromResult(result);
        }

        public Task<OperationProposal?> ApplyApprovedProposalAsync(
            string proposalId,
            OperationProposalApprovalContext approval,
            CancellationToken cancellationToken = default)
            => Task.FromResult<OperationProposal?>(null);

        public Task<OperationProposal?> RejectProposalAsync(
            string proposalId,
            string rejectedBy,
            string reason,
            CancellationToken cancellationToken = default)
            => Task.FromResult<OperationProposal?>(null);
    }

    private sealed class StaticExecutorCatalog(IReadOnlyCollection<OperationClass> supportedKinds) : IOperationExecutorCatalog
    {
        public IReadOnlyCollection<OperationClass> SupportedKinds { get; } = supportedKinds;
    }

    private sealed class MutableExecutorCatalog(IReadOnlyCollection<OperationClass> supportedKinds) : IOperationExecutorCatalog
    {
        public IReadOnlyCollection<OperationClass> SupportedKinds { get; set; } = supportedKinds;
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue { get; } = value;

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
