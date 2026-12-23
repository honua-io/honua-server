// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.Discovery;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.SceneTools;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Geoprocessing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

internal static class McpToolRoster
{
    internal static IMcpTool[] MapDiscovery(IGeoprocessingJobService jobService) =>
    [
        new ListLayersTool(NullLogger<ListLayersTool>.Instance),
        new DescribeLayerTool(NullLogger<DescribeLayerTool>.Instance),
        new ListJobsTool(jobService, NullLogger<ListJobsTool>.Instance),
        new GetJobResultsTool(jobService, NullLogger<GetJobResultsTool>.Instance),
        new DiagnoseJobTool(NullLogger<DiagnoseJobTool>.Instance),
        new JobEvidenceTool(NullLogger<JobEvidenceTool>.Instance),
        new ListImportsTool(NullLogger<ListImportsTool>.Instance),
        new GetImportReportTool(NullLogger<GetImportReportTool>.Instance),
        new ListProposalsTool(NullLogger<ListProposalsTool>.Instance),
        new QueryFeaturesTool(NullLogger<QueryFeaturesTool>.Instance),
        new RenderMapTool(NullLogger<RenderMapTool>.Instance),
        new GetStyleTool(jobService, NullLogger<GetStyleTool>.Instance),
        new ApplyStylePresetTool(jobService, NullLogger<ApplyStylePresetTool>.Instance),
        new ResolveEntityTool(jobService, NullLogger<ResolveEntityTool>.Instance),
        new ListCapabilitiesTool(jobService, NullLogger<ListCapabilitiesTool>.Instance),
        new SceneListTool(jobService, NullLogger<SceneListTool>.Instance),
        new SceneGetTool(jobService, NullLogger<SceneGetTool>.Instance),
        new SceneResolveTool(jobService, NullLogger<SceneResolveTool>.Instance),
    ];
}
