// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

// The approver reads the kind and concrete effect of each job tool's proposal.
[Protocol(TestProtocols.Mcp)]
public sealed class McpJobToolProposalDescriptionTests
{
    private static readonly IGeoprocessingJobService JobService = Substitute.For<IGeoprocessingJobService>();

    [UnitTest]
    public void CancelJob_NamesTheJob()
    {
        var description = new CancelJobTool(JobService, NullLogger<CancelJobTool>.Instance)
            .DescribeProposal(Arguments(new { jobId = "job-7" }));

        description.Should().Be(new McpProposalDescription(OperationClass.Geoprocess, "Cancel job \"job-7\"."));
    }

    [UnitTest]
    public void IngestJobArtifact_NullTargetSrid_StillDescribesTheTable()
    {
        var description = new IngestJobArtifactTool(NullLogger<IngestJobArtifactTool>.Instance)
            .DescribeProposal(Arguments(new { jobId = "job-7", artifactId = "result", table = "buffers", targetSrid = (int?)null }));

        description.Should().Be(new McpProposalDescription(
            OperationClass.DataImport, "Import into new table \"buffers\" from artifact \"result\" of job \"job-7\"."));
    }

    [UnitTest]
    public void IngestJobArtifact_TargetSrid_StatesTheStoredCrs()
    {
        var description = new IngestJobArtifactTool(NullLogger<IngestJobArtifactTool>.Instance)
            .DescribeProposal(Arguments(new { jobId = "job-7", artifactId = "result", table = "buffers", targetSrid = 3857 }));

        description.Summary.Should().EndWith(", stored as EPSG:3857.");
    }

    [UnitTest]
    public void PublishResult_CraftedLayerName_StaysOneQuotedValue()
    {
        var description = new PublishResultTool(JobService, NullLogger<PublishResultTool>.Instance)
            .DescribeProposal(Arguments(new { sourceId = "job-7", layerName = "x' in service 'y", serviceName = "parcels" }));

        description.Should().Be(new McpProposalDescription(
            OperationClass.ServicePublish,
            "Publish the result of job \"job-7\" as layer \"x' in service 'y\" in service \"parcels\". Reading the layer requires sign-in."));
    }

    [UnitTest]
    public void CancelJob_LongIdEndingInASurrogatePair_IsBoundedWithoutSplittingIt()
    {
        var jobId = new string('j', ApprovalSummaryText.MaxValueLength - 1) + "\U0001F600tail";

        var description = new CancelJobTool(JobService, NullLogger<CancelJobTool>.Instance)
            .DescribeProposal(Arguments(new { jobId }));

        description.Summary.Should().Be($"Cancel job \"{new string('j', ApprovalSummaryText.MaxValueLength - 1)}…\".");
    }

    private static JsonElement Arguments(object value) => JsonSerializer.SerializeToElement(value);
}
