// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Guardrails.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

// The approver reads what an agent's ingest will do, not the raw tool arguments.
[Protocol(TestProtocols.Mcp)]
public sealed class IngestDatasetProposalDescriptionTests
{
    [UnitTest]
    public void Describe_GeoJson_StatesTableRowsFieldsAndCrs()
    {
        var description = Describe(new
        {
            format = "geojson",
            datasetName = "parcels",
            data = """{"type":"FeatureCollection","features":[{"type":"Feature","properties":{"name":"A","area":1},"geometry":null},{"type":"Feature","properties":{"name":"B","zone":"R1"},"geometry":null}]}""",
        });

        description.Kind.Should().Be(OperationClass.DataImport);
        description.Summary.Should().Be("Import into new table \"parcels\" from inline GeoJSON data: 2 rows, 3 fields, source CRS as detected.");
    }

    [UnitTest]
    public void Describe_CsvReplace_StatesTheReplacementAndTargetCrs()
    {
        var description = Describe(new
        {
            format = "csv",
            datasetName = "stops",
            data = "name,lon,lat\nA,-97.7,30.2\nB,-97.8,30.3\n",
            loadMode = "replace",
            sourceSrid = 4326,
            targetSrid = 3857,
        });

        description.Summary.Should().Be(
            "Replace every row of table \"stops\" from inline CSV data: 2 rows, 3 fields, EPSG:4326, stored as EPSG:3857.");
    }

    [UnitTest]
    public void Describe_UnreadableGeoJson_StillNamesTheTable()
    {
        var description = Describe(new { format = "geojson", datasetName = "broken", data = "{not json" });

        description.Summary.Should().Be("Import into new table \"broken\" from inline GeoJSON data: source CRS as detected.");
    }

    [UnitTest]
    public void Describe_CraftedTableName_StaysOneQuotedValue()
    {
        var description = Describe(new { format = "csv", datasetName = "x\" now. No data changes", data = "a\n1\n" });

        description.Summary.Should().StartWith("Import into new table \"x\\\" now. No data changes\" from inline CSV data");
    }

    [UnitTest]
    public void Describe_QuotedCsv_DoesNotGuessCounts()
    {
        var description = Describe(new { format = "csv", datasetName = "notes", data = "id,text\n1,\"a,\nb\"\n" });

        description.Summary.Should().Be("Import into new table \"notes\" from inline CSV data: source CRS as detected.");
    }

    private static McpProposalDescription Describe(object arguments)
        => IngestDatasetProposalDescription.Describe(JsonSerializer.SerializeToElement(arguments));
}
