// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpApprovedToolCallLimitTests
{
    [UnitTest]
    public void ProposedArguments_AtTheLimit_AreAccepted()
    {
        var arguments = ArgumentsOfSize(McpApprovedToolCall.MaxProposedArgumentsBytes);

        var check = () => McpApprovedToolCall.EnsureWithinProposalLimit(arguments);

        check.Should().NotThrow();
    }

    [UnitTest]
    public void ProposedArguments_OneByteOverTheLimit_AreRefusedWithUrlImportGuidance()
    {
        var arguments = ArgumentsOfSize(McpApprovedToolCall.MaxProposedArgumentsBytes + 1);

        var check = () => McpApprovedToolCall.EnsureWithinProposalLimit(arguments);

        check.Should().Throw<GeoprocessingValidationException>()
            .WithMessage("*honua_admin_import_upload_url*");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task Propose_ArgumentsOverTheLimit_FilesNoProposal()
    {
        var invoker = Substitute.For<IOperationInvoker>();
        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(invoker).BuildServiceProvider(),
        };
        var tool = Substitute.For<IMcpApprovedReplayTool>();
        tool.Name.Returns(IngestDatasetTool.ToolName);
        using var document = JsonDocument.Parse(ArgumentsOfSize(McpApprovedToolCall.MaxProposedArgumentsBytes + 1));

        var propose = () => McpApprovedToolCall.ProposeAsync(
            httpContext,
            new McpToolCallProposal { Tool = tool, Arguments = document.RootElement.Clone(), NextStep = "Read the proposal." },
            CancellationToken.None);

        await propose.Should().ThrowAsync<GeoprocessingValidationException>();
        await invoker.DidNotReceiveWithAnyArgs().SubmitAsync(default!, default!, default);
    }

    [UnitTest]
    public void Describe_LargeArguments_ShowsBoundedPreviewAndDigest()
    {
        var arguments = ArgumentsOfSize(200 * 1024);

        var summary = McpApprovedToolCall.Describe(IngestDatasetTool.ToolName, arguments);

        summary.Length.Should().BeLessThan(McpApprovedToolCall.ArgumentsPreviewChars + 256);
        summary.Should().Contain("204,800 bytes").And.Contain("sha256 ");
        summary.Should().StartWith($"Run {IngestDatasetTool.ToolName} with arguments {{\"data\":\"aaa");
    }

    [UnitTest]
    public void Describe_SmallArguments_ShowsThemWhole()
    {
        const string arguments = "{\"jobId\":\"job-1\"}";

        McpApprovedToolCall.Describe(CancelJobTool.ToolName, arguments)
            .Should().Be($"Run {CancelJobTool.ToolName} with arguments {arguments}.");
    }

    private static string ArgumentsOfSize(int byteCount)
    {
        const string prefix = "{\"data\":\"";
        const string suffix = "\"}";
        return prefix + new string('a', byteCount - prefix.Length - suffix.Length) + suffix;
    }
}
