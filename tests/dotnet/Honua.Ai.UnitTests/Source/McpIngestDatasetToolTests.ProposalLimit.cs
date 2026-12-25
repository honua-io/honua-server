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
}
