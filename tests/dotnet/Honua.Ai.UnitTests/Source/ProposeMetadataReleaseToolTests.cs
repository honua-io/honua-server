// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Authorization.Domain;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Ai.UnitTests.Source;

[Protocol(TestProtocols.Mcp)]
public sealed class ProposeMetadataReleaseToolTests
{
    [UnitTest]
    public void Describe_ReturnsExpectedMetadataAndClosedInputSchema()
    {
        var tool = CreateTool();

        var descriptor = tool.Describe();

        tool.Name.Should().Be(ProposeMetadataReleaseTool.ToolName);
        tool.WorkflowFamily.Should().Be(McpTelemetry.WorkflowFamily.Lifecycle);
        tool.SideEffectClass.Should().Be(McpToolSideEffectClass.ProposesChange);
        descriptor.Name.Should().Be("honua_propose_metadata_release");
        descriptor.InputSchema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        descriptor.InputSchema.GetProperty("required")
            .EnumerateArray()
            .Select(item => item.GetString())
            .Should()
            .BeEquivalentTo(["packageId", "targetEnvironment", "resourceSemanticId", "newFieldName"]);
        descriptor.OutputSchema.Should().NotBeNull();
    }

    [UnitTest]
    public async Task InvokeAsync_WithValidArguments_ForwardsPrincipalAndFieldsAndReturnsProposal()
    {
        var (reader, captured) = CreateCapturingReader();
        var context = BuildAuthenticatedContext(reader);
        var tool = CreateTool();

        var result = await tool.InvokeAsync(context, FullArguments(), CancellationToken.None);

        result.IsError.Should().BeFalse();
        captured.Principal.Should().BeSameAs(context.User);
        AssertFullArgumentForwarded(captured.Argument);
        AssertProposalOutput(result);
    }

    [UnitTest]
    [SecurityTest]
    public async Task InvokeAsync_WithUnauthenticatedPrincipal_ThrowsAuthorizationException()
    {
        var reader = Substitute.For<IMcpPlatformOpsReader>();
        var context = BuildAnonymousContext(reader);
        var tool = CreateTool();

        var act = () => tool.InvokeAsync(context, ValidArguments(), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        ex.Which.RequiresAuthentication.Should().BeTrue();
        await reader.DidNotReceiveWithAnyArgs().ProposeMetadataReleaseAsync(default!, default!, default);
    }

    [UnitTest]
    [SecurityTest]
    public async Task InvokeAsync_WithNullArguments_ThrowsValidationException()
    {
        var reader = Substitute.For<IMcpPlatformOpsReader>();
        var context = BuildAuthenticatedContext(reader);
        var tool = CreateTool();

        var act = () => tool.InvokeAsync(context, null, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingValidationException>();
        await reader.DidNotReceiveWithAnyArgs().ProposeMetadataReleaseAsync(default!, default!, default);
    }

    [UnitTest]
    [SecurityTest]
    public async Task InvokeAsync_WithInvalidFieldType_ThrowsValidationException()
    {
        var reader = Substitute.For<IMcpPlatformOpsReader>();
        var context = BuildAuthenticatedContext(reader);
        var tool = CreateTool();
        var arguments = Json(
            """
            {
              "packageId": 123,
              "targetEnvironment": "staging",
              "resourceSemanticId": "parcels",
              "newFieldName": "risk_band"
            }
            """);

        var act = () => tool.InvokeAsync(context, arguments, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingValidationException>();
        await reader.DidNotReceiveWithAnyArgs().ProposeMetadataReleaseAsync(default!, default!, default);
    }

    [UnitTest]
    [SecurityTest]
    public async Task InvokeAsync_WhenReaderDeniesAuthorization_PropagatesAuthorizationException()
    {
        var reader = Substitute.For<IMcpPlatformOpsReader>();
        reader.ProposeMetadataReleaseAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<McpMetadataReleaseMutationArgument>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<McpProposeOperationOutput>>(_ => throw new GeoprocessingAuthorizationException(
                requiresAuthentication: false,
                message: "Platform admin authority required.",
                resourceType: OperatorResourceType.Deployment,
                operation: OperatorOperation.Publish));
        var context = BuildAuthenticatedContext(reader);
        var tool = CreateTool();

        var act = () => tool.InvokeAsync(context, ValidArguments(), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        ex.Which.RequiresAuthentication.Should().BeFalse();
        ex.Which.Message.Should().Contain("Platform admin authority required.");
    }

    private static (IMcpPlatformOpsReader Reader, CapturedCall Captured) CreateCapturingReader()
    {
        var reader = Substitute.For<IMcpPlatformOpsReader>();
        var captured = new CapturedCall();
        var expected = new McpProposeOperationOutput
        {
            Outcome = "ProposalCreated",
            RequiresApproval = true,
            ProposalId = "proposal-meta-1",
            ResourceUri = "honua://proposals/proposal-meta-1",
        };
        reader.ProposeMetadataReleaseAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<McpMetadataReleaseMutationArgument>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured.Principal = call.Arg<ClaimsPrincipal>();
                captured.Argument = call.Arg<McpMetadataReleaseMutationArgument>();
                return Task.FromResult(expected);
            });
        return (reader, captured);
    }

    private static void AssertFullArgumentForwarded(McpMetadataReleaseMutationArgument? argument)
    {
        argument.Should().NotBeNull();
        argument!.PackageId.Should().Be("pkg-123");
        argument.TargetEnvironment.Should().Be("staging");
        argument.ResourceSemanticId.Should().Be("parcels");
        argument.NewFieldName.Should().Be("risk_band");
        argument.NewFieldType.Should().Be("string");
        argument.DataPopulateWorkloadId.Should().Be("wl-1");
        argument.ScriptId.Should().Be("scr-1");
        argument.Reason.Should().Be("Add risk band column");
        argument.IdempotencyKey.Should().Be("meta-123");
    }

    private static void AssertProposalOutput(McpToolsCallResult result)
    {
        var content = result.StructuredContent!.Value;
        content.GetProperty("outcome").GetString().Should().Be("ProposalCreated");
        content.GetProperty("requiresApproval").GetBoolean().Should().BeTrue();
        content.GetProperty("proposalId").GetString().Should().Be("proposal-meta-1");
        content.GetProperty("resourceUri").GetString().Should().Be("honua://proposals/proposal-meta-1");
    }

    private static ProposeMetadataReleaseTool CreateTool()
        => new(NullLogger<ProposeMetadataReleaseTool>.Instance);

    private static JsonElement ValidArguments() => Json(
        """
        {
          "packageId": "pkg-123",
          "targetEnvironment": "staging",
          "resourceSemanticId": "parcels",
          "newFieldName": "risk_band"
        }
        """);

    private static JsonElement FullArguments() => Json(
        """
        {
          "packageId": "pkg-123",
          "targetEnvironment": "staging",
          "resourceSemanticId": "parcels",
          "newFieldName": "risk_band",
          "newFieldType": "string",
          "dataPopulateWorkloadId": "wl-1",
          "scriptId": "scr-1",
          "reason": "Add risk band column",
          "idempotencyKey": "meta-123"
        }
        """);

    private static DefaultHttpContext BuildAuthenticatedContext(IMcpPlatformOpsReader reader)
        => BuildContextWithIdentity(reader, new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "admin-1")], "Test"));

    private static DefaultHttpContext BuildAnonymousContext(IMcpPlatformOpsReader reader)
        => BuildContextWithIdentity(reader, new ClaimsIdentity());

    private static DefaultHttpContext BuildContextWithIdentity(IMcpPlatformOpsReader reader, ClaimsIdentity identity)
    {
        var services = new ServiceCollection();
        services.AddSingleton(reader);
        return new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = new ClaimsPrincipal(identity),
        };
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class CapturedCall
    {
        public ClaimsPrincipal? Principal { get; set; }

        public McpMetadataReleaseMutationArgument? Argument { get; set; }
    }
}
