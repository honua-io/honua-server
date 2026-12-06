// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Infrastructure.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed partial class PublishServiceToolTests
{
    private static DefaultHttpContext ContextWithInvoker(IOperationInvoker? invoker)
    {
        var services = new ServiceCollection();
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(AuthorizationResult.Success());
        var approval = Substitute.For<IOperatorApprovalEvaluator>();
        approval.Evaluate(
                Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.NotRequired());
        services.AddSingleton(authorization);
        services.AddSingleton(new OperatorApprovalGate(
            Substitute.For<IOperatorAuthorizationEvaluator>(), approval, NullLogger<OperatorApprovalGate>.Instance));
        if (invoker is not null)
        {
            services.AddSingleton(invoker);
        }

        return new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "agent-x"), new Claim(ClaimTypes.NameIdentifier, "actor-123")],
                "Test"))
        };
    }

    private static PublishServiceTool CreateTool()
        => new(NullLogger<PublishServiceTool>.Instance);

    private static System.Text.Json.JsonElement Arguments(McpPublishServiceArgument argument)
        => McpTestFactory.ToArguments(argument, McpJsonContext.Default.McpPublishServiceArgument);

    [UnitTest]
    public void Describe_AdvertisesWriteAnnotationsAndOutputSchema()
    {
        var descriptor = CreateTool().Describe();

        descriptor.Name.Should().Be("honua_publish_service");
        descriptor.Title.Should().NotBeNullOrWhiteSpace();
        descriptor.Annotations.Should().NotBeNull();
        descriptor.Annotations!.ReadOnlyHint.Should().BeFalse("publishing mutates the catalog");
        descriptor.Annotations.DestructiveHint.Should().BeFalse("publish creates a layer rather than destroying state");
        descriptor.Annotations.IdempotentHint.Should().BeFalse("service.publish does not honor an idempotency key");

        var inputs = descriptor.InputSchema.GetProperty("properties");
        inputs.GetProperty("folderId").GetProperty("type").EnumerateArray().Select(value => value.GetString())
            .Should().ContainInOrder("string", "null");
        inputs.GetProperty("publicName").GetProperty("type").GetString().Should().Be("string");
        inputs.GetProperty("namespace").GetProperty("type").GetString().Should().Be("string");

        descriptor.OutputSchema.Should().NotBeNull();
        var schema = descriptor.OutputSchema!.Value;
        schema.GetProperty("type").GetString().Should().Be("object");
        schema.GetProperty("properties").TryGetProperty("status", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("serviceUri", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("metadataRevision", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("storageLayerId", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("serviceLayerIndex", out _).Should().BeTrue();
        schema.GetProperty("properties").TryGetProperty("layerId", out _).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    [Endpoint("POST /mcp tools/call honua_publish_service")]
    public async Task PublishService_WhenCompleted_RoutesToInvoker_AndReturnsServiceUriAndRevision()
    {
        OperationRequest? captured = null;
        OperationPolicyContext? capturedContext = null;
        var invoker = new FakeInvoker((request, context) =>
        {
            captured = request;
            capturedContext = context;
            return new OperationHandle
            {
                OperationId = PublishServiceTool.PublishOperationId,
                OperationInstanceId = "op-abc",
                CorrelationId = "corr-abc",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Status = OperationHandleStatus.Completed,
                MetadataRevision = 42,
                Result = new OperationResultSummary
                {
                    Summary = "Published layer 'Parcels' (id 7) to service 'cadastre'.",
                    Details = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["storageLayerId"] = "741",
                        ["serviceLayerIndex"] = "7",
                        ["serviceName"] = "cadastre",
                    }
                }
            };
        });

        var tool = CreateTool();
        var arguments = Arguments(new McpPublishServiceArgument
        {
            ConnectionId = "11111111-1111-1111-1111-111111111111",
            Schema = "public",
            Table = "parcels",
            LayerName = "Parcels",
            ServiceName = "cadastre",
            Srid = 4326,
            Fields = ["objectid", "owner"]
        });

        var result = await tool.InvokeAsync(ContextWithInvoker(invoker), arguments, CancellationToken.None);

        result.IsError.Should().BeFalse();
        var content = result.StructuredContent!.Value;
        content.GetProperty("status").GetString().Should().Be("Completed");
        content.GetProperty("requiresApproval").GetBoolean().Should().BeFalse();
        content.GetProperty("serviceUri").GetString().Should().Be("honua://published-services/cadastre");
        content.GetProperty("storageLayerId").GetString().Should().Be("741");
        content.GetProperty("serviceLayerIndex").GetString().Should().Be("7");
        content.TryGetProperty("layerId", out _).Should().BeFalse();
        content.GetProperty("metadataRevision").GetInt64().Should().Be(42);

        // The tool adapts onto the canonical service.publish operation rather than
        // reimplementing publishing.
        captured.Should().NotBeNull();
        captured!.OperationId.Should().Be("service.publish");
        captured.ConnectionId.Should().Be("11111111-1111-1111-1111-111111111111");
        captured.ServiceName.Should().Be("cadastre");
        captured.Parameters["schema"].Should().Be("public");
        captured.Parameters["table"].Should().Be("parcels");
        captured.Parameters["layerName"].Should().Be("Parcels");
        captured.Parameters["srid"].Should().Be("4326");
        captured.Fields.Should().BeEquivalentTo("objectid", "owner");
        capturedContext!.PrincipalId.Should().Be("test:subject:-:actor-123");
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    [Endpoint("POST /mcp tools/call honua_publish_service")]
    public async Task PublishService_WhenRequiresApproval_ReturnsApprovalLane()
    {
        var invoker = new FakeInvoker((_, _) => new OperationHandle
        {
            OperationId = PublishServiceTool.PublishOperationId,
            OperationInstanceId = "op-pending",
            CorrelationId = "corr-pending",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Status = OperationHandleStatus.RequiresApproval,
            ProposalId = "proposal-pending",
            AuditId = "audit-pending",
            ApprovalLane = "operator-gate",
            Reason = "Publishing requires operator approval on this tier."
        });

        var tool = CreateTool();
        var arguments = Arguments(new McpPublishServiceArgument
        {
            ConnectionId = "conn-1",
            Schema = "public",
            Table = "parcels",
            LayerName = "Parcels"
        });

        var result = await tool.InvokeAsync(ContextWithInvoker(invoker), arguments, CancellationToken.None);

        var content = result.StructuredContent!.Value;
        content.GetProperty("status").GetString().Should().Be("RequiresApproval");
        content.GetProperty("requiresApproval").GetBoolean().Should().BeTrue();
        content.GetProperty("approvalLane").GetString().Should().Be("operator-gate");
        content.GetProperty("message").GetString().Should().Be("Publishing requires operator approval on this tier.");
        content.GetProperty("proposalUri").GetString().Should().Be("honua://proposals/proposal-pending");
        content.GetProperty("nextStep").GetString().Should()
            .Contain("honua://proposals/proposal-pending").And.Contain("Succeeded").And.Contain("resourceIds");
    }

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    [Endpoint("POST /mcp tools/call honua_publish_service")]
    public async Task PublishService_WhenInvokerUnavailable_ReturnsProtocolErrorWithoutSyntheticEnvelope()
    {
        var tool = CreateTool();
        var arguments = Arguments(new McpPublishServiceArgument
        {
            ConnectionId = "conn-1",
            Schema = "public",
            Table = "parcels",
            LayerName = "Parcels"
        });

        var result = await tool.InvokeAsync(ContextWithInvoker(invoker: null), arguments, CancellationToken.None);

        result.IsError.Should().BeTrue();
        var content = result.StructuredContent!.Value;
        content.GetProperty("status").GetString().Should().Be("error");
        content.TryGetProperty("operationInstanceId", out _).Should().BeFalse();
        content.GetProperty("message").GetString().Should().Be("An internal MCP operation failed.");
    }

    [UnitTheory]
    [InlineData(OperationHandleStatus.Failed)]
    [InlineData(OperationHandleStatus.Denied)]
    [Operation(Operations.StudioLifecycle)]
    [Endpoint("POST /mcp tools/call honua_publish_service")]
    public async Task PublishService_WhenFailedOrDenied_SetsIsErrorTrue(OperationHandleStatus status)
    {
        var invoker = new FakeInvoker((_, _) => new OperationHandle
        {
            OperationId = PublishServiceTool.PublishOperationId,
            OperationInstanceId = "op-err",
            CorrelationId = "corr-err",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Status = status,
            Reason = "Operation was not permitted."
        });

        var result = await CreateTool().InvokeAsync(
            ContextWithInvoker(invoker),
            Arguments(new McpPublishServiceArgument
            {
                ConnectionId = "conn-1",
                Schema = "public",
                Table = "parcels",
                LayerName = "Parcels"
            }),
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.StructuredContent!.Value.GetProperty("status").GetString().Should().Be(status.ToString());
    }

    private sealed class FakeInvoker(Func<OperationRequest, OperationPolicyContext, OperationHandle> handler)
        : IOperationInvoker
    {
        public Task<OperationValidation> ValidateAsync(OperationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new OperationValidation { IsValid = true, Status = "valid" });

        public Task<OperationHandle> SubmitAsync(
            OperationRequest request,
            OperationPolicyContext context,
            CancellationToken cancellationToken = default)
            => Task.FromResult(handler(request, context));
    }
}
