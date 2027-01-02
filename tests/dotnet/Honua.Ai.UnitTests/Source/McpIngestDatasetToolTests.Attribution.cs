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
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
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

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /mcp tools/call honua_ingest_dataset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_CallerOfATenant_ImportsForThatTenant()
    {
        var importService = Substitute.For<IFileImportService>();
        ImportRequest? captured = null;
        importService.ImportFileAsync(Arg.Do<ImportRequest>(r => captured = r), Arg.Any<CancellationToken>())
            .Returns(new ImportResult { Success = true, TableName = "landmarks", Format = SupportedFileFormat.GeoJson, FeatureCount = 1 });
        var context = McpTestFactory.AuthenticatedHttpContext("operator");
        await using var services = BuildServices(importService);
        context.RequestServices = WithTenant(services, "tenant-a");

        await DispatchAsync(
            context,
            $$"""{"format":"geojson","data":{{JsonSerializer.Serialize(GeoJsonData)}},"datasetName":"landmarks"}""",
            CancellationToken.None);

        captured!.TenantId.Should().Be("tenant-a", "the import report belongs to the caller's tenant");
    }

    private static IServiceProvider WithTenant(ServiceProvider services, string tenantId)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(tenantId);
        var provider = Substitute.For<IServiceProvider>();
        provider.GetService(Arg.Any<Type>())
            .Returns(call => call.Arg<Type>() == typeof(ITenantContext) ? tenant : services.GetService(call.Arg<Type>()));
        return provider;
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
