// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Configuration;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Deployment.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Grounding.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Reporting.Abstractions;
using Honua.Core.Features.Studio.Drafts;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Schema;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpTaxonomyAlignmentTests
{
    internal static IMcpTool[] BuildTools()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        var processCatalog = Substitute.For<IProcessCatalog>();
        var gpuPacksOptions = Substitute.For<IOptionsMonitor<GpuPacksOptions>>();
        gpuPacksOptions.CurrentValue.Returns(new GpuPacksOptions());
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        var groundingService = Substitute.For<IGroundingService>();
        var reviewService = Substitute.For<Honua.Core.Features.PackageReview.Abstractions.IPackageReviewService>();
        return
        [
            new ValidatePlanTool(jobService, NullLogger<ValidatePlanTool>.Instance),
            new DryRunPlanTool(jobService, NullLogger<DryRunPlanTool>.Instance),
            new ValidatePackageTool(reviewService, jobService, NullLogger<ValidatePackageTool>.Instance),
            new PreviewPackageTool(reviewService, jobService, NullLogger<PreviewPackageTool>.Instance),
            new ExecutePlanTool(jobService, NullLogger<ExecutePlanTool>.Instance),
            new StartProcessTool(jobService, processCatalog, NullLogger<StartProcessTool>.Instance),
            new SearchStacCatalogTool(jobService, gpuPacksOptions, httpClientFactory, NullLogger<SearchStacCatalogTool>.Instance),
            new CancelJobTool(jobService, NullLogger<CancelJobTool>.Instance),
            new PublishServiceTool(NullLogger<PublishServiceTool>.Instance),
            new PublishResultTool(jobService, NullLogger<PublishResultTool>.Instance),
            new CreateMapTool(
                jobService,
                new MapDraftFactory(new GuidDraftIdentifierGenerator(), TimeProvider.System),
                new InMemoryPackageDraftStore(new PackageDraftRetentionOptions(), TimeProvider.System),
                NullLogger<CreateMapTool>.Instance),
            new CreateAppTool(
                jobService,
                new AppDraftFactory(new GuidDraftIdentifierGenerator(), TimeProvider.System),
                new InMemoryPackageDraftStore(new PackageDraftRetentionOptions(), TimeProvider.System),
                NullLogger<CreateAppTool>.Instance),
            new PlanAnalysisTool(
                Substitute.For<Honua.Ai.AiBuilder.Planning.IPlanAnalysisService>(),
                jobService,
                NullLogger<PlanAnalysisTool>.Instance),
            new GroundCandidatesTool(groundingService, jobService, NullLogger<GroundCandidatesTool>.Instance),
            new ClarifyIntentTool(groundingService, jobService, NullLogger<ClarifyIntentTool>.Instance),
            new GeocodeTool(jobService, NullLogger<GeocodeTool>.Instance),
            new GeocodeAddressesTool(jobService, NullLogger<GeocodeAddressesTool>.Instance),
            new IngestDatasetTool(NullLogger<IngestDatasetTool>.Instance),
            new IngestJobArtifactTool(NullLogger<IngestJobArtifactTool>.Instance),
            new RouteTool(jobService, NullLogger<RouteTool>.Instance),
            new OpsHealthTool(NullLogger<OpsHealthTool>.Instance),
            new OpsFindingsTool(NullLogger<OpsFindingsTool>.Instance),
            new AlertEventsTool(NullLogger<AlertEventsTool>.Instance),
            new OperateEventsTool(NullLogger<OperateEventsTool>.Instance),
            new PlatformReleaseStatusTool(NullLogger<PlatformReleaseStatusTool>.Instance),
            new DeployOperationsTool(NullLogger<DeployOperationsTool>.Instance),
            new SupportedOperationKindsTool(NullLogger<SupportedOperationKindsTool>.Instance),
            new ProposeRollbackTool(NullLogger<ProposeRollbackTool>.Instance),
            new ProposeFindingTool(NullLogger<ProposeFindingTool>.Instance),
            new ProposeDeployPlanTool(NullLogger<ProposeDeployPlanTool>.Instance),
            new ProposeDeployOperationTool(NullLogger<ProposeDeployOperationTool>.Instance),
            new ProposeMetadataReleaseTool(NullLogger<ProposeMetadataReleaseTool>.Instance),
            new ProposePlatformReleaseConvergenceTool(NullLogger<ProposePlatformReleaseConvergenceTool>.Instance),
            ..McpToolRoster.MapDiscoveryAndStudio(jobService),
        ];
    }

}
