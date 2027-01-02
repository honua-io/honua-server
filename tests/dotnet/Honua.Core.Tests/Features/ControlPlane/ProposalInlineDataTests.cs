// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.ControlPlane;

public sealed class ProposalInlineDataTests
{
    private const string RowValue = "row-value";

    [UnitTest]
    public void ArgumentsLine_LargeArguments_ShowsABoundedPreviewAndTheDigest()
    {
        var line = ProposalInlineData.ArgumentsLine($$"""{"data":"{{new string('a', 200 * 1024)}}"}""");

        line.Length.Should().BeLessThan(ProposalInlineData.ArgumentsPreviewChars + 256);
        line.Should().StartWith("arguments: {\"data\":\"aaa").And.Contain("204,811 bytes").And.Contain("sha256 ");
    }

    [UnitTest]
    public void ArgumentsLine_SmallArguments_ShowsThemWhole()
        => ProposalInlineData.ArgumentsLine("""{"jobId":"job-1"}""").Should().Be("""arguments: {"jobId":"job-1"}""");

    [UnitTest]
    public void ArgumentsLineFromPayload_ExtractsArgumentsOrReportsNotShown()
    {
        ProposalInlineData.ArgumentsLineFromPayload("""{"toolName":"honua_ingest_dataset","arguments":"{\"format\":\"csv\"}"}""")
            .Should().Be("""arguments: {"format":"csv"}""");
        ProposalInlineData.ArgumentsLineFromPayload(null).Should().Be("arguments: not shown");
        ProposalInlineData.ArgumentsLineFromPayload("{bad-json").Should().Be("arguments: not shown");
    }

    [UnitTest]
    public void WithoutInlineData_ToolCall_NamesTheDataBySizeAndDigestAndKeepsTheOtherArguments()
    {
        var plan = PlanWithArguments(new { format = "csv", data = $"name\n{RowValue}", datasetName = "inspections" });

        var described = plan.WithoutInlineData();

        foreach (var text in new[] { described.ExecutionPayload!, described.Diff[1] })
        {
            text.Should().Contain("14 bytes").And.Contain("sha256").And.Contain("inspections").And.NotContain(RowValue);
        }

        described.Diff[0].Should().Be(plan.Diff[0]);
        plan.ExecutionPayload.Should().Contain(RowValue);
    }

    [UnitTest]
    public void WithoutInlineData_NestedData_IsDescribed()
    {
        var plan = PlanWithArguments(new { document = new { sources = new[] { new { type = "geojson", data = new { name = RowValue } } } } });

        var described = plan.WithoutInlineData();

        described.ExecutionPayload.Should().Contain("geojson").And.NotContain(RowValue);
        described.Diff[1].Should().NotContain(RowValue);
    }

    [UnitTest]
    public void WithoutInlineData_UploadedFile_IsDescribed()
    {
        var plan = new OperationProposalPlan { ExecutionPayload = """{"parameters":{"file":"cm93LXZhbHVl","fileName":"parcels.csv"}}""" };

        plan.WithoutInlineData().ExecutionPayload.Should().Contain("parcels.csv").And.Contain("12 bytes").And.NotContain("cm93LXZhbHVl");
    }

    [UnitTest]
    public void WithoutInlineData_UnreadablePayload_ShowsNoArguments()
    {
        var plan = new OperationProposalPlan { Diff = [$"arguments: {RowValue}"], ExecutionPayload = $"{{{RowValue}" };

        var described = plan.WithoutInlineData();

        described.ExecutionPayload.Should().BeNull();
        described.Diff.Should().Equal("arguments: not shown");
    }

    [UnitTest]
    public void WithoutInlineData_RepeatedJsonPropertyNames_DoesNotThrowAndRedactsArguments()
    {
        const string duplicateArgs = """{"data":"secret-row","data":"benign"}""";
        var plan = new OperationProposalPlan
        {
            Diff = ["tool: honua_ingest_dataset", ProposalInlineData.ArgumentsLine(duplicateArgs)],
            ExecutionPayload = JsonSerializer.Serialize(new { toolName = "honua_ingest_dataset", arguments = duplicateArgs }),
        };

        var described = plan.WithoutInlineData();

        described.ExecutionPayload.Should().NotContain("secret-row");
        described.Diff[1].Should().NotContain("secret-row");
    }

    [UnitTest]
    public void WithoutInlineData_RepeatedOuterPayloadPropertyNames_DoesNotThrowAndShowsNoArguments()
    {
        var plan = new OperationProposalPlan
        {
            Diff = [$"arguments: {RowValue}"],
            ExecutionPayload = """{"toolName":"honua_ingest_dataset","arguments":"{\"data\":\"secret-row\"}","arguments":"{}"}""",
        };

        var described = plan.WithoutInlineData();

        described.ExecutionPayload.Should().BeNull();
        described.Diff.Should().Equal("arguments: not shown");
    }

    private static OperationProposalPlan PlanWithArguments(object arguments)
    {
        var json = JsonSerializer.Serialize(arguments);
        return new OperationProposalPlan
        {
            Diff = ["tool: honua_ingest_dataset", ProposalInlineData.ArgumentsLine(json)],
            ExecutionPayload = JsonSerializer.Serialize(new { toolName = "honua_ingest_dataset", arguments = json }),
        };
    }
}
