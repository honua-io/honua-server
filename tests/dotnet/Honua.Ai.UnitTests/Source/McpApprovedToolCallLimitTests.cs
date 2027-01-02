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
    public void ProposedArguments_WithQuotesAndNonAsciiAtTheLimit_AreAccepted()
    {
        const string prefix = "{\"data\":\"";
        const string suffix = "\"}";
        const string chunk = "\"café<'東京'>\""; // 16 UTF-8 bytes unescaped; expands dramatically under default JSON escaping
        var chunkBytes = System.Text.Encoding.UTF8.GetByteCount(chunk);
        var budgetForValue = McpApprovedToolCall.MaxProposedArgumentsBytes - prefix.Length - suffix.Length;
        var repeats = budgetForValue / chunkBytes;
        var remainder = budgetForValue - (repeats * chunkBytes);
        var value = string.Concat(Enumerable.Repeat(chunk, repeats)) + new string('a', remainder);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string> { ["data"] = value }));

        var canonical = McpApprovedToolCall.CanonicalArguments(document.RootElement);
        var check = () => McpApprovedToolCall.EnsureWithinProposalLimit(canonical);

        check.Should().NotThrow();
        canonical.Should().NotContain("\\u00E9").And.NotContain("\\u003C");
    }

    [UnitTest]
    public void ProposedArguments_WithQuotesAndNonAsciiOneByteOverTheLimit_AreRefused()
    {
        const string prefix = "{\"data\":\"";
        const string suffix = "\"}";
        const string chunk = "\"café<'東京'>\"";
        var chunkBytes = System.Text.Encoding.UTF8.GetByteCount(chunk);
        var budgetForValue = McpApprovedToolCall.MaxProposedArgumentsBytes - prefix.Length - suffix.Length + 1;
        var repeats = budgetForValue / chunkBytes;
        var remainder = budgetForValue - (repeats * chunkBytes);
        var value = string.Concat(Enumerable.Repeat(chunk, repeats)) + new string('a', remainder);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string> { ["data"] = value }));

        var canonical = McpApprovedToolCall.CanonicalArguments(document.RootElement);
        var check = () => McpApprovedToolCall.EnsureWithinProposalLimit(canonical);

        check.Should().Throw<GeoprocessingValidationException>()
            .WithMessage("*honua_admin_import_upload_url*");
    }

    [UnitTheory]
    [InlineData("""{"data":"a","data":"b"}""")]
    [InlineData("""{"nested":{"x":1,"x":2}}""")]
    public void CanonicalArguments_RepeatedPropertyNames_ThrowsValidationException(string rawJson)
    {
        using var document = JsonDocument.Parse(rawJson);

        var act = () => McpApprovedToolCall.CanonicalArguments(document.RootElement);

        act.Should().Throw<GeoprocessingValidationException>()
            .WithMessage("*duplicate*");
    }

    private static string ArgumentsOfSize(int byteCount)
    {
        const string prefix = "{\"data\":\"";
        const string suffix = "\"}";
        return prefix + new string('a', byteCount - prefix.Length - suffix.Length) + suffix;
    }
}
