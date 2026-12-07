// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GpxTrackOnly_ImportsTheTrack()
    {
        const string gpx = """
            <?xml version="1.0" encoding="UTF-8"?>
            <gpx version="1.1" creator="test" xmlns="http://www.topografix.com/GPX/1/1">
              <trk><name>Bay Trail</name><trkseg>
                <trkpt lat="37.7749" lon="-122.4194"/><trkpt lat="37.8044" lon="-122.2711"/><trkpt lat="37.8716" lon="-122.2727"/>
              </trkseg></trk>
            </gpx>
            """;

        var imported = await ImportAsync("gpx_track", "track.gpx", Encoding.UTF8.GetBytes(gpx));

        imported.Result.FeatureCount.Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_GpxWaypointAndTrack_ImportsBothIntoAMixedGeometryColumn()
    {
        const string gpx = """
            <?xml version="1.0" encoding="UTF-8"?>
            <gpx version="1.1" creator="test" xmlns="http://www.topografix.com/GPX/1/1">
              <wpt lat="37.7749" lon="-122.4194"><name>Start</name></wpt>
              <trk><name>Bay Trail</name><trkseg>
                <trkpt lat="37.7749" lon="-122.4194"/><trkpt lat="37.8044" lon="-122.2711"/><trkpt lat="37.8716" lon="-122.2727"/>
              </trkseg></trk>
            </gpx>
            """;

        var imported = await ImportAsync("gpx_mixed", "mixed.gpx", Encoding.UTF8.GetBytes(gpx));

        imported.Result.FeatureCount.Should().Be(2);
        (await ImportedGeometryTypeAsync(imported.Schema, imported.Table)).Should().Be("GEOMETRY");
    }

    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_ReplacePointDatasetWithGpxTrack_RefusesWithTheGeometryKindsNotASqlState()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(ImportTypedColumnTests));
        try
        {
            await InstallImportFunctionsAsync();
            var provider = new TestConnectionProvider(fixture.DataSource, schema);
            var service = new StreamingFileImportService(
                provider,
                new CrsDetectionService(provider, NullLogger<CrsDetectionService>.Instance),
                new FileFormatDetectionService(NullLogger<FileFormatDetectionService>.Instance),
                new NoopPerformanceMonitor(), NullLogger<StreamingFileImportService>.Instance,
                schemaConfiguration: ImportTestSchemaConfiguration.WithOperational(schema));
            const string waypoints = """
                <?xml version="1.0"?><gpx version="1.1" xmlns="http://www.topografix.com/GPX/1/1">
                <wpt lat="20.8" lon="-156.3"><name>a</name></wpt><wpt lat="20.9" lon="-156.4"><name>b</name></wpt></gpx>
                """;
            const string track = """
                <?xml version="1.0"?><gpx version="1.1" xmlns="http://www.topografix.com/GPX/1/1">
                <trk><name>Bay Trail</name><trkseg>
                <trkpt lat="37.7749" lon="-122.4194"/><trkpt lat="37.8044" lon="-122.2711"/><trkpt lat="37.8716" lon="-122.2727"/>
                </trkseg></trk></gpx>
                """;
            (await ReplaceWithGpxAsync(service, schema, waypoints)).Success.Should().BeTrue();

            var replaced = await ReplaceWithGpxAsync(service, schema, track);

            replaced.Success.Should().BeFalse();
            replaced.ErrorMessage.Should().Contain("the file holds lines, but the dataset holds points")
                .And.NotContain("SQL state");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static async Task<ImportResult> ReplaceWithGpxAsync(StreamingFileImportService service, string schema, string gpx)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(gpx));
        return await service.ImportFileAsync(new ImportRequest
        {
            FileStream = stream,
            FileName = "sample.gpx",
            TableName = "gpx_import_table",
            TargetSchema = schema,
            LoadMode = ImportLoadMode.Replace
        });
    }
}
