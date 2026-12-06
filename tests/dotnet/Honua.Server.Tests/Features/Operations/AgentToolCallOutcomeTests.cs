// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class AgentToolCallOutcomeTests
{
    [UnitTest]
    public void From_IngestWithDroppedRows_KeepsCountsWarningsAndFirstRowErrors()
    {
        var outcome = AgentToolCallOutcome.From(Result("""
            {
              "success": true,
              "rowCount": 2,
              "failedRowCount": 1,
              "warningCount": 1,
              "connectionId": null,
              "warnings": ["1 feature(s) were skipped."],
              "rowErrors": [{ "row": 3, "code": "INVALID_COORDINATE", "message": "Latitude 95 is out of range." }]
            }
            """));

        outcome.Values.Should().Contain("rowCount", "2")
            .And.Contain("failedRowCount", "1")
            .And.Contain("warningCount", "1")
            .And.Contain("rowErrorCount", "1")
            .And.Contain("warnings", "1 feature(s) were skipped.");
        outcome.Values["rowErrors"].Should().Contain("Latitude 95 is out of range.");
        outcome.CompletionSummary("honua_ingest_dataset")
            .Should().Be("Ran honua_ingest_dataset with 1 warning(s) and 1 row error(s).");
    }

    [UnitTest]
    public void From_ManyRowErrors_ReportsTheCountAndABoundedSample()
    {
        var rowErrors = string.Join(',', Enumerable.Range(1, 50).Select(row =>
            $$"""{ "row": {{row}}, "code": "INVALID_COORDINATE", "message": "{{new string('x', 600)}}" }"""));

        var outcome = AgentToolCallOutcome.From(Result($$"""{ "success": true, "rowErrors": [{{rowErrors}}] }"""));

        outcome.Values["rowErrorCount"].Should().Be("50");
        outcome.Values["rowErrors"].Length.Should().BeLessThanOrEqualTo(2000);
        outcome.Values["rowErrors"].Should().Contain("\"row\": 1,").And.NotContain("\"row\": 6,");
        using var sample = JsonDocument.Parse(outcome.Values["rowErrors"]);
        sample.RootElement.GetArrayLength().Should().BeInRange(1, 5);
    }

    [UnitTest]
    public void CompletionSummary_CleanRun_StaysPlain()
        => AgentToolCallOutcome.From(Result("""{ "success": true, "warnings": [], "rowErrors": [] }"""))
            .CompletionSummary("honua_ingest_dataset").Should().Be("Ran honua_ingest_dataset.");

    private static McpToolsCallResult Result(string structured)
    {
        using var document = JsonDocument.Parse(structured);
        return new McpToolsCallResult { StructuredContent = document.RootElement.Clone() };
    }
}
