// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class StreamingFileImportStagingTableTests
{
    [IntegrationTest]
    public async Task ImportFileAsync_CreateOnlyGpxWithSkippedWaypoint_DiscardsDatasetWithoutReceipt()
    {
        const string input = """
            <gpx version="1.1" creator="test" xmlns="http://www.topografix.com/GPX/1/1">
              <wpt lat="1" lon="2"/><wpt lat="bad" lon="3"/>
            </gpx>
            """;
        var schema = await fixture.CreateIsolatedSchemaAsync("create_only_parser");
        try
        {
            await EnsureImportFunctionsAsync();
            var receiptWritten = false;
            await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input));
            var result = await CreateOnlyService(schema).ImportFileAsync(new ImportRequest
            {
                FileStream = stream,
                FileName = "points.gpx",
                TableName = OverwriteGuardLogicalTable,
                TargetSchema = schema,
                SourceSrid = 4326,
                TargetSrid = 4326,
                LoadMode = ImportLoadMode.CreateOnly,
                CommitParticipant = (_, _) => { receiptWritten = true; return ValueTask.CompletedTask; },
            });

            result.Success.Should().BeFalse();
            receiptWritten.Should().BeFalse();
            (await TableExistsAsync(schema, OverwriteGuardPhysicalTable)).Should().BeFalse();
            (await StagingRelationsAsync(schema)).Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }
}
