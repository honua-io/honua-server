// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class StartProcessToolGuardrailTests
{
    private const string ProcessId = "nvidia.geonemo.wildfire_burn_impact";

    [UnitTest]
    public async Task InvokeAsync_WhenGuardrailRequiresValidationAndAiOperationsInactive_ThrowsPreconditionFailed()
    {
        var jobService = BuildJobService();
        var tool = new StartProcessTool(jobService, BuildProcessCatalog(), NullLogger<StartProcessTool>.Instance);
        var policy = BuildPolicy(new AgentGuardrailDecision
        {
            Level = AgentGuardrailLevel.Validated,
            Edition = HonuaEdition.Pro,
            RequiresValidation = true,
            RequiresSnapshot = true,
        });
        var entitlements = BuildEntitlements(
            [FeatureCatalog.AiSpecApplyKey],
            HonuaEdition.Pro);

        using var args = BuildArguments();
        await using var services = BuildServices(policy, entitlements);
        var act = () => tool.InvokeAsync(CreateContext(services), args.RootElement, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage($"*{FeatureCatalog.AiOperationsKey}*");
        await jobService.DidNotReceive().SubmitJobAsync(
            Arg.Any<AnalysisPlan>(),
            Arg.Any<string?>(),
            Arg.Any<ClaimsPrincipal>(),
            Arg.Any<IReadOnlyDictionary<string, string>?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ProposeAsync_WhenGuardrailRequiresApprovalAndApprovalWorkflowsInactive_ThrowsPreconditionFailed()
    {
        var jobService = BuildJobService();
        var tool = new StartProcessTool(jobService, BuildProcessCatalog(), NullLogger<StartProcessTool>.Instance);
        var policy = BuildPolicy(new AgentGuardrailDecision
        {
            Level = AgentGuardrailLevel.Approval,
            Edition = HonuaEdition.Enterprise,
            RequiresValidation = true,
            RequiresApproval = true,
        });
        var entitlements = BuildEntitlements(
            [FeatureCatalog.AiSpecApplyKey, FeatureCatalog.AiOperationsKey],
            HonuaEdition.Enterprise);

        using var args = BuildArguments();
        await using var services = BuildServices(policy, entitlements);
        var act = () => tool.ProposeAsync(CreateContext(services), args.RootElement, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*ai.approval-workflows*");
        await jobService.DidNotReceive().ProposeJobAsync(
            Arg.Any<GeoprocessingJobProposalRequest>(),
            Arg.Any<ClaimsPrincipal>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task InvokeAsync_WhenGuardrailLevelDirect_SucceedsWithoutAiOperationsEntitlement()
    {
        var jobService = BuildJobService();
        var tool = new StartProcessTool(jobService, BuildProcessCatalog(), NullLogger<StartProcessTool>.Instance);
        var policy = BuildPolicy(new AgentGuardrailDecision
        {
            Level = AgentGuardrailLevel.Direct,
            Edition = HonuaEdition.Community,
        });
        var entitlements = BuildEntitlements(
            [FeatureCatalog.AiSpecApplyKey],
            HonuaEdition.Community);

        using var args = BuildArguments();
        await using var services = BuildServices(policy, entitlements);
        var result = await tool.InvokeAsync(CreateContext(services), args.RootElement, CancellationToken.None);

        result.IsError.Should().BeFalse();
        await jobService.Received(1).SubmitJobAsync(
            Arg.Any<AnalysisPlan>(),
            Arg.Any<string?>(),
            Arg.Any<ClaimsPrincipal>(),
            Arg.Any<IReadOnlyDictionary<string, string>?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task InvokeAsync_WhenAllGuardrailEntitlementsActive_EvaluatesDescriptorAndSubmitsJob()
    {
        var jobService = BuildJobService();
        var tool = new StartProcessTool(jobService, BuildProcessCatalog(), NullLogger<StartProcessTool>.Instance);
        AgentOperationDescriptor? evaluated = null;
        var policy = Substitute.For<IAgentGuardrailPolicy>();
        policy.Evaluate(Arg.Do<AgentOperationDescriptor>(descriptor => evaluated = descriptor))
            .Returns(new AgentGuardrailDecision
            {
                Level = AgentGuardrailLevel.Approval,
                Edition = HonuaEdition.Enterprise,
                RequiresValidation = true,
                RequiresApproval = true,
            });
        var entitlements = BuildEntitlements(
            [FeatureCatalog.AiSpecApplyKey, FeatureCatalog.AiOperationsKey, FeatureCatalog.AiApprovalWorkflowsKey],
            HonuaEdition.Enterprise);

        using var args = BuildArguments();
        await using var services = BuildServices(policy, entitlements);
        var result = await tool.InvokeAsync(CreateContext(services), args.RootElement, CancellationToken.None);

        result.IsError.Should().BeFalse();
        evaluated.Should().NotBeNull();
        evaluated!.OperationId.Should().Be(StartProcessTool.ToolName);
        evaluated.Protocol.Should().Be("honua.mcp");
        evaluated.IsMutating.Should().BeTrue();
        evaluated.IsDestructive.Should().BeFalse();
    }

    [UnitTest]
    public async Task InvokeAsync_WhenInputsIsExplicitJsonNull_ThrowsValidationException()
    {
        var jobService = BuildJobService();
        var tool = new StartProcessTool(jobService, BuildProcessCatalog(), NullLogger<StartProcessTool>.Instance);
        var policy = BuildPolicy(new AgentGuardrailDecision
        {
            Level = AgentGuardrailLevel.Direct,
            Edition = HonuaEdition.Community,
        });
        var entitlements = BuildEntitlements([FeatureCatalog.AiSpecApplyKey], HonuaEdition.Community);

        using var args = JsonDocument.Parse($$$"""{"processId":"{{{ProcessId}}}","inputs":null}""");
        await using var services = BuildServices(policy, entitlements);
        var act = () => tool.InvokeAsync(CreateContext(services), args.RootElement, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingValidationException>()
            .WithMessage("*inputs*");
    }

    private static JsonDocument BuildArguments()
        => JsonDocument.Parse($$$"""{"processId":"{{{ProcessId}}}","inputs":{"aoi":"extent"}}""");

    private static ServiceProvider BuildServices(
        IAgentGuardrailPolicy policy,
        ILicenseEntitlementService entitlements)
        => new ServiceCollection()
            .AddSingleton(policy)
            .AddSingleton(entitlements)
            .BuildServiceProvider();

    private static DefaultHttpContext CreateContext(IServiceProvider services) => new()
    {
        RequestServices = services,
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "operator")], "Bearer")),
    };

    private static IAgentGuardrailPolicy BuildPolicy(AgentGuardrailDecision decision)
    {
        var policy = Substitute.For<IAgentGuardrailPolicy>();
        policy.Evaluate(Arg.Any<AgentOperationDescriptor>()).Returns(decision);
        return policy;
    }

    private static ILicenseEntitlementService BuildEntitlements(
        IReadOnlyCollection<string> activeKeys,
        HonuaEdition edition)
    {
        var active = new HashSet<string>(activeKeys, StringComparer.OrdinalIgnoreCase);
        var service = Substitute.For<ILicenseEntitlementService>();
        service.CheckEntitlement(Arg.Any<string>())
            .Returns(call =>
            {
                var key = call.Arg<string>();
                var isActive = active.Contains(key);
                return new LicenseEntitlementDecision(
                    key,
                    isActive,
                    edition,
                    LicenseValidationState.Valid,
                    HonuaEdition.Enterprise,
                    isActive ? string.Empty : $"Entitlement '{key}' is required.");
            });
        return service;
    }

    private static IGeoprocessingJobService BuildJobService()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService.EnsureCallerAuthorizedAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<OperatorResourceType>(),
                Arg.Any<OperatorOperation>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        jobService.DryRunPlan(Arg.Any<AnalysisPlan>(), Arg.Any<ClaimsPrincipal>())
            .Returns(new DryRunResult
            {
                EstimatedDurationSeconds = 10,
                EstimatedArtifacts = [ArtifactKind.FeatureLayer],
                SideEffects = [],
            });
        jobService.SubmitJobAsync(
                Arg.Any<AnalysisPlan>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobRecord
            {
                OperationId = "job-guardrail-1",
                Status = ExecutionJobStatus.Queued,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Spec = new ExecutionJobSpec
                {
                    TargetKind = BatchComputeTargetKind.LocalProcess,
                    Backend = "local",
                    Kind = ExecutionJobKind.Geoprocessing,
                    WorkloadName = ProcessId,
                },
            });
        return jobService;
    }

    private static IProcessCatalog BuildProcessCatalog()
    {
        var catalog = Substitute.For<IProcessCatalog>();
        catalog.GetProcess(ProcessId).Returns(new ProcessDefinition
        {
            ProcessId = ProcessId,
            Title = "Wildfire Burn Impact",
            Description = "Computes wildfire burn impact.",
            Category = "geoai",
            ExecutionKind = ProcessExecutionKind.Job,
            OutputArtifactKinds = [ArtifactKind.FeatureLayer],
            Parameters = [],
        });
        return catalog;
    }
}
