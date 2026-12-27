// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class PublishServiceToolTests
{
    private const string PublishProposalId = "proposal-publish";

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    [Endpoint("POST /mcp resources/read honua://proposals/{proposalId}")]
    public async Task ProposalStatus_ApprovedPublish_ReportsServiceAndLayerIdsToTheProposer()
    {
        var publishedIds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["storageLayerId"] = "77",
            ["serviceName"] = "parcels",
            ["serviceLayerIndex"] = "0",
        };
        var context = PublishProposalContext(publishedIds);

        var status = await ReadProposalAsync(context);

        status.GetProperty("status").GetString().Should().Be("Succeeded");
        status.GetProperty("resourceIds").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!)
            .Should().BeEquivalentTo(publishedIds);
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    [Endpoint("POST /mcp resources/read honua://proposals/{proposalId}")]
    public async Task ProposalStatus_PublishAwaitingApproval_ReportsNoResourceIds()
    {
        var context = PublishProposalContext(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["storageLayerId"] = "77" },
            OperationProposalStatus.AwaitingApproval);

        var status = await ReadProposalAsync(context);

        status.TryGetProperty("resourceIds", out _).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    [Endpoint("POST /mcp resources/read honua://proposals/{proposalId}")]
    public async Task ProposalStatus_PublishWhoseTargetChanged_TellsTheAgentToProposeAgain()
    {
        var settlement = Substitute.For<IOperationProposalSettlement>();
        settlement.SettleAsync(Arg.Any<OperationProposal>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<OperationProposal>() with
            {
                Status = OperationProposalStatus.Rejected,
                ResolutionReason = LayerPublicationBaseChanged.ProposalReason,
            });
        var context = PublishProposalContext(
            new Dictionary<string, string>(StringComparer.Ordinal),
            OperationProposalStatus.AwaitingApproval,
            new ProposalContextOptions { Settlement = settlement });

        var status = await ReadProposalAsync(context);

        status.GetProperty("status").GetString().Should().Be("Rejected");
        status.GetProperty("requiresReproposal").GetBoolean().Should().BeTrue();
        status.GetProperty("resolutionReason").GetString().Should().Be(LayerPublicationBaseChanged.ProposalReason);
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    [Endpoint("POST /mcp resources/read honua://proposals/{proposalId}")]
    public async Task ProposalStatus_PublishAwaitingApproval_DoesNotAskForAFreshProposal()
    {
        var context = PublishProposalContext(
            new Dictionary<string, string>(StringComparer.Ordinal), OperationProposalStatus.AwaitingApproval);

        var status = await ReadProposalAsync(context);

        status.GetProperty("requiresReproposal").GetBoolean().Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    [Endpoint("POST /mcp resources/read honua://proposals/{proposalId}")]
    public async Task ProposalStatus_Proposer_ReadsExecutionPayload()
    {
        const string payload = "{\"arguments\":\"{\\\"serviceName\\\":\\\"parcels\\\"}\"}";
        var context = PublishProposalContext(
            new Dictionary<string, string>(StringComparer.Ordinal),
            OperationProposalStatus.AwaitingApproval,
            options: new ProposalContextOptions { ExecutionPayload = payload });

        var status = await ReadProposalAsync(context);

        status.GetProperty("executionPayload").GetString().Should().Be(payload);
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    [Endpoint("POST /mcp resources/read honua://proposals/{proposalId}")]
    public async Task ProposalStatus_NonProposerAdmin_DoesNotExposeExecutionPayload()
    {
        const string payload = "{\"arguments\":\"{\\\"serviceName\\\":\\\"parcels\\\"}\"}";
        var context = PublishProposalContext(
            new Dictionary<string, string>(StringComparer.Ordinal),
            OperationProposalStatus.AwaitingApproval,
            options: new ProposalContextOptions
            {
                ExecutionPayload = payload,
                RequestedBy = "other-agent",
                AuthorizeAdmin = true
            });

        var status = await ReadProposalAsync(context);

        status.TryGetProperty("executionPayload", out _).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    [Endpoint("POST /mcp resources/read honua://proposals/{proposalId}")]
    public async Task ProposalStatus_Proposer_OmitsOversizedExecutionPayload()
    {
        var oversized = new string('x', (8 * 1024) + 1);
        var context = PublishProposalContext(
            new Dictionary<string, string>(StringComparer.Ordinal),
            OperationProposalStatus.AwaitingApproval,
            options: new ProposalContextOptions { ExecutionPayload = oversized });

        var status = await ReadProposalAsync(context);

        status.TryGetProperty("executionPayload", out _).Should().BeFalse();
    }

    private sealed class ProposalContextOptions
    {
        public IOperationProposalSettlement? Settlement { get; init; }
        public string? ExecutionPayload { get; init; }
        public string? RequestedBy { get; init; }
        public bool AuthorizeAdmin { get; init; }
    }

    private static async Task<JsonElement> ReadProposalAsync(Microsoft.AspNetCore.Http.HttpContext context)
    {
        var resource = new ProposalStatusResource(NullLogger<ProposalStatusResource>.Instance);
        var response = await resource.ReadAsync(context, $"honua://proposals/{PublishProposalId}", default);
        return McpTestFactory.ParseJson(response.Contents.Single().Text!);
    }

    private static Microsoft.AspNetCore.Http.DefaultHttpContext PublishProposalContext(
        IReadOnlyDictionary<string, string> publishedIds,
        OperationProposalStatus status = OperationProposalStatus.Succeeded,
        ProposalContextOptions? options = null)
    {
        var operation = PublishOperation(publishedIds);
        var instances = Substitute.For<IOperationInstanceStore>();
        instances.GetAsync(operation.OperationInstanceId, Arg.Any<CancellationToken>()).Returns(operation);
        var store = Substitute.For<IOperationProposalStore>();
        var context = McpTestFactory.AuthenticatedHttpContextWithServices(services =>
        {
            services.AddSingleton(store);
            services.AddSingleton(instances);
            services.AddSingleton(PassThroughReviewView());
            services.AddSingleton(Substitute.For<IGeoprocessingJobService>());
            if (options?.Settlement is { } settlement)
            {
                services.AddSingleton(settlement);
            }
            if (options?.AuthorizeAdmin == true)
            {
                RegisterAdminAuthorization(services);
            }
        });
        store.GetAsync(PublishProposalId, Arg.Any<CancellationToken>())
            .Returns(BuildProposal(context, (operation.OperationInstanceId, status), options));
        return context;
    }

    private static IProposalReviewView PassThroughReviewView()
    {
        var reviewView = Substitute.For<IProposalReviewView>();
        reviewView.ForProposal(Arg.Any<OperationProposal>())
            .Returns(call =>
            {
                var plan = call.Arg<OperationProposal>().Plan;
                return new ProposalReviewContent
                {
                    Summary = plan.Summary,
                    Diff = plan.Diff,
                    DryRun = plan.DryRun,
                    ExecutionPayload = plan.ExecutionPayload,
                    Warnings = plan.Warnings,
                    BlockingReasons = plan.BlockingReasons,
                };
            });
        return reviewView;
    }

    private static void RegisterAdminAuthorization(IServiceCollection services)
    {
        var authorization = Substitute.For<Microsoft.AspNetCore.Authorization.IAuthorizationService>();
        authorization.AuthorizeAsync(
                Arg.Any<System.Security.Claims.ClaimsPrincipal>(),
                Arg.Any<object?>(),
                Arg.Any<string>())
            .Returns(Microsoft.AspNetCore.Authorization.AuthorizationResult.Success());
        services.AddSingleton(authorization);
    }

    private static OperationProposal BuildProposal(
        Microsoft.AspNetCore.Http.HttpContext context,
        (string OperationInstanceId, OperationProposalStatus Status) target,
        ProposalContextOptions? options) => new()
        {
            ProposalId = PublishProposalId,
            OperationId = PublishServiceTool.PublishOperationId,
            Kind = OperationClass.AdminConfigChange,
            Status = target.Status,
            RequestedBy = options?.RequestedBy ?? McpAuthorizationHelper.ResolveActorId(context.User),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Audit = new() { OperationInstanceId = target.OperationInstanceId },
            Plan = new OperationProposalPlan { ExecutionPayload = options?.ExecutionPayload },
        };

    private static OperationHandle PublishOperation(IReadOnlyDictionary<string, string> publishedIds) => new()
    {
        OperationInstanceId = "publish-instance",
        OperationId = PublishServiceTool.PublishOperationId,
        CorrelationId = "publish-correlation",
        Status = OperationHandleStatus.Completed,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        ResourceIds = publishedIds,
    };
}
