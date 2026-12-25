// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Reports;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_PolygonThatCrossesItselfOverTheLimit_IsListedAndTheOtherRowsAreStored()
    {
        const int strokes = 150;
        var rows = $$$"""
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Polygon","coordinates":[[{{{WovenRing(strokes)}}}]]},"properties":{"name":"woven"}},
              {"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,0]]]},"properties":{"name":"plain"}}]}
            """;

        var store = Substitute.For<IImportReportStore>();
        var recorder = new ImportReportRecorder(store, "report", NullLogger.Instance);

        var imported = await TryImportAsync(
            new ImportSource("woven", "woven.geojson", Encoding.UTF8.GetBytes(rows)) { SourceSrid = 3857, RowRecorder = recorder });
        await recorder.FlushAsync(CancellationToken.None);

        imported.Result.Success.Should().BeTrue(imported.Result.ErrorMessage);
        imported.Result.FeatureCount.Should().Be(1);
        var rejected = store.ReceivedCalls()
            .SelectMany(call => call.GetArguments().OfType<ImportReportRowBatch>())
            .SelectMany(batch => batch.Rows)
            .Should().ContainSingle(row => row.IsRejected).Subject;
        rejected.Category.Should().Be(ImportRowCategories.GeometryTooLarge);
        rejected.Reason.Should().Contain("10,000 crossings");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_LargeRows_AreStoredInBatchesOfLimitedSize()
    {
        const int rows = 50;
        const int verticesPerRow = 5_000;
        var line = string.Join(',', Enumerable.Range(0, verticesPerRow).Select(index => string.Create(CultureInfo.InvariantCulture, $"[{index},1]")));
        var features = Enumerable.Range(0, rows).Select(row =>
            $$$"""{"type":"Feature","geometry":{"type":"LineString","coordinates":[{{{line}}}]},"properties":{"row":{{{row}}}}}""");
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(ImportTypedColumnTests));
        await InstallImportFunctionsAsync();
        var provider = new TestConnectionProvider(fixture.DataSource, schema);
        var service = new StreamingFileImportService(
            provider,
            new CrsDetectionService(provider, NullLogger<CrsDetectionService>.Instance),
            new FileFormatDetectionService(NullLogger<FileFormatDetectionService>.Instance),
            new NoopPerformanceMonitor(),
            NullLogger<StreamingFileImportService>.Instance,
            new ImportLimits { MaxMemoryBytes = 1024 * 1024 },
            schemaConfiguration: ImportTestSchemaConfiguration.WithOperational(schema));
        var batches = 0;
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes($$"""{"type":"FeatureCollection","features":[{{string.Join(',', features)}}]}"""));

        var result = await service.ImportFileAsync(
            new ImportRequest
            {
                FileStream = stream,
                FileName = "lines.geojson",
                TableName = "lines",
                TargetSchema = schema,
                SourceSrid = 3857,
                TargetSrid = 3857
            },
            new InlineImportProgress(progress => batches = Math.Max(batches, progress.BatchesCommitted)));

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.FeatureCount.Should().Be(rows);
        batches.Should().BeGreaterThan(5);
    }

    // One ring whose vertical strokes cross all of its horizontal strokes.
    private static string WovenRing(int strokes)
    {
        var points = new List<(double X, double Y)>();
        for (var stroke = 0; stroke < strokes; stroke++)
        {
            var isUpward = stroke % 2 == 0;
            points.Add((stroke, isUpward ? -1 : strokes));
            points.Add((stroke + 0.4, isUpward ? strokes : -1));
        }

        for (var stroke = 0; stroke < strokes; stroke++)
        {
            var isLeftward = stroke % 2 == 0;
            points.Add((isLeftward ? strokes : -1, stroke + 0.3));
            points.Add((isLeftward ? -1 : strokes, stroke + 0.6));
        }

        points.Add(points[0]);
        return string.Join(',', points.Select(point => string.Create(CultureInfo.InvariantCulture, $"[{point.X},{point.Y}]")));
    }
}
