// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpIngestDatasetToolTests
{
    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_AgentDataAboveTheProposalLimit_IsRefusedBeforeItIsRead()
    {
        var importService = Substitute.For<IFileImportService>();
        var data = "lon,lat\n" + new string('1', McpApprovedToolCall.MaxProposedArgumentsBytes);

        var response = await DispatchAsAgentAsync(
            BuildServices(importService),
            $$"""{"format":"csv","data":{{JsonSerializer.Serialize(data)}},"datasetName":"stops"}""");

        response!.Result!.Value.GetRawText().Should().Contain("for a call filed for approval");
        await importService.DidNotReceiveWithAnyArgs().CheckImportAsync(null!, CancellationToken.None);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_AgentQuotedNonAsciiGeoJsonWithinLimit_IsAcceptedForPrecheck()
    {
        var importService = Substitute.For<IFileImportService>();
        importService.CheckImportAsync(Arg.Any<ImportRequest>(), Arg.Any<CancellationToken>())
            .Returns(new ImportResult
            {
                Success = false,
                TableName = "stops",
                Format = Honua.Core.Features.FileImport.Domain.SupportedFileFormat.GeoJson,
                ErrorMessage = "checked-ok",
            });
        var feature = """{"type":"Feature","properties":{"label":"café<'東京'>"},"geometry":{"type":"Point","coordinates":[0,0]}}""";
        var features = string.Join(",", Enumerable.Repeat(feature, 2100));
        var data = $"{{\"type\":\"FeatureCollection\",\"features\":[{features}]}}";
        System.Text.Encoding.UTF8.GetByteCount(data).Should().BeGreaterThan(200 * 1024).And.BeLessThan(250 * 1024);

        var response = await DispatchAsAgentAsync(
            BuildServices(importService),
            $$"""{"format":"geojson","data":{{JsonSerializer.Serialize(data)}},"datasetName":"stops"}""");

        response!.Result!.Value.GetRawText().Should().Contain("checked-ok");
        await importService.Received(1).CheckImportAsync(Arg.Any<ImportRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public void Describe_QuotesTheSameProposalLimitAsMcpApprovedToolCall()
    {
        var description = new IngestDatasetTool(Microsoft.Extensions.Logging.Abstractions.NullLogger<IngestDatasetTool>.Instance)
            .Describe().Description;

        description.Should().Contain($"{McpApprovedToolCall.MaxProposedArgumentsBytes / 1024} KB");
    }
}
