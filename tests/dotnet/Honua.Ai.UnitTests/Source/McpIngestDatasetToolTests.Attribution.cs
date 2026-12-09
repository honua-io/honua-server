// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Reports;
using Honua.Core.Features.Operations.Domain;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpIngestDatasetToolTests
{
    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_ApprovedAgentIngest_AuditsTheAgentAsActorAndTheApprover()
    {
        const string AgentActor = "ApiKey:api-key:2b7c5a1e-0d4f-4c3a-9e8b-6f1d2c3b4a59";
        var importService = Substitute.For<IFileImportService>();
        ImportRequest? captured = null;
        importService.ImportFileAsync(Arg.Do<ImportRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(new ImportResult { Success = true, TableName = "landmarks", Format = SupportedFileFormat.GeoJson, FeatureCount = 1 });
        var approverContext = McpTestFactory.AuthenticatedHttpContext("approving-admin");
        approverContext.RequestServices = BuildServices(importService);

        using (McpApprovedToolCall.BeginApprovedReplay(
                   approverContext, new OperationApprovalCoverage("proposal-1", "opinst-1", "plan-hash"), AgentActor))
        {
            await new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance).InvokeAsync(
                approverContext,
                Json($$"""{"format":"geojson","data":{{JsonSerializer.Serialize(GeoJsonData)}},"datasetName":"landmarks"}"""),
                CancellationToken.None);
        }

        var audit = ImportAuditRecord.Finished(captured!, FinishedReport());
        audit.Actor.Should().Be(AgentActor);
        audit.ActorType.Should().Be(AuditActorType.ApiKey);
        var approver = CanonicalSecurityActor.Resolve(approverContext.User)!.ActorId;
        JsonNode.Parse(audit.Details)![ImportAuditRecord.ApprovedByDetail]!.GetValue<string>().Should().Be(approver);
        McpApprovedToolCall.ReplayedProposer(approverContext).Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_DirectIngest_AuditsTheCallerAsActor()
    {
        var importService = Substitute.For<IFileImportService>();
        ImportRequest? captured = null;
        importService.ImportFileAsync(Arg.Do<ImportRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(new ImportResult { Success = true, TableName = "landmarks", Format = SupportedFileFormat.GeoJson, FeatureCount = 1 });
        var context = McpTestFactory.AuthenticatedHttpContext("operator");
        context.RequestServices = BuildServices(importService);

        await DispatchAsync(
            context,
            $$"""{"format":"geojson","data":{{JsonSerializer.Serialize(GeoJsonData)}},"datasetName":"landmarks"}""",
            CancellationToken.None);

        var audit = ImportAuditRecord.Finished(captured!, FinishedReport());
        audit.Actor.Should().Be(CanonicalSecurityActor.Resolve(context.User)!.ActorId);
        audit.Actor.Should().NotBe(AuditEvent.AnonymousActor);
        JsonNode.Parse(audit.Details)![ImportAuditRecord.ApprovedByDetail].Should().BeNull();
    }

    private static ImportReport FinishedReport() => new()
    {
        ReportId = "report-1",
        Dataset = new ImportReportDataset { Table = "landmarks" },
        SourceName = "landmarks.geojson",
        SourceKind = "mcp-inline",
        LoadMode = "create-only",
        Outcome = ImportReportOutcomes.Succeeded,
        StartedAt = DateTimeOffset.UnixEpoch,
        FinishedAt = DateTimeOffset.UnixEpoch,
        RowsStored = 1,
    };
}
