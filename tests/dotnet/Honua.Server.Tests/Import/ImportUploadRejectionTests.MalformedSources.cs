// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Import;

public sealed partial class ImportUploadRejectionTests
{
    [IntegrationTheory]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [InlineData("parcels.esrijson", """{"geometryType":"esriGeometryPoint","features":[{"geometry":{"x":1,""", "not valid JSON")]
    [InlineData("track.gpx", """<?xml version="1.0"?><gpx version="1.1" xmlns="http://www.topografix.com/GPX/1/1"><trk><trkseg><trkpt lat="1" lon="2">""", "not valid XML")]
    [InlineData("parcels.gml", """<?xml version="1.0"?><gml:FeatureCollection xmlns:gml="http://www.opengis.net/gml"><gml:featureMember><parcel>""", "not valid XML")]
    public async Task Upload_MalformedSourceWithSourceSrid_IsUnimportableData(string fileName, string content, string expectedReason)
    {
        using var upload = Upload(fileName, Encoding.UTF8.GetBytes(content), ("SourceSrid", "4326"));
        using var response = await PostAsync(new WebAppFixture(), upload);

        var failure = await ImportFailureBody.ReadAsync(response, HttpStatusCode.UnprocessableEntity);
        failure.Detail.Should().Contain(expectedReason);
        failure.Code.Should().NotBe(ImportFailureCodes.ServerFault);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_TruncatedShapefileZip_IsUnimportableData()
    {
        var zip = ShapefileZip();
        using var upload = Upload("parcels.zip", zip[..(zip.Length / 2)]);
        using var response = await PostAsync(new WebAppFixture(), upload);

        var failure = await ImportFailureBody.ReadAsync(response, HttpStatusCode.UnprocessableEntity);
        failure.Detail.Should().NotBeNullOrWhiteSpace();
        failure.Code.Should().NotBe(ImportFailureCodes.ServerFault);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_SpatialReferenceStoreFailure_IsAServerFault()
    {
        var fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<ICrsDetectionService>();
            services.AddScoped<ICrsDetectionService, UnavailableSpatialReferenceStore>();
        });

        using var upload = Upload("points.geojson", GeoJson(1), ("SourceSrid", "4326"));
        using var response = await PostAsync(fixture, upload);

        var failure = await ImportFailureBody.ReadAsync(response, HttpStatusCode.InternalServerError);
        failure.Code.Should().Be(ImportFailureCodes.ServerFault);
    }

    private static byte[] ShapefileZip()
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in new[] { "parcels.shp", "parcels.shx", "parcels.dbf" })
            {
                using var entry = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(Enumerable.Repeat((byte)0x20, 512).ToArray());
            }
        }

        return buffer.ToArray();
    }

    private sealed class UnavailableSpatialReferenceStore : ICrsDetectionService
    {
        public Task<int?> DetectFromPrjAsync(string prjContent, CancellationToken cancellationToken = default) => throw Unavailable();

        public Task<int?> DetectFromWktAsync(string wktContent, CancellationToken cancellationToken = default) => throw Unavailable();

        public int? DetectFromEpsgCode(string epsgCode) => throw Unavailable();

        public Task<int?> DetectFromGeoJsonCrsAsync(string crsObject, CancellationToken cancellationToken = default) => throw Unavailable();

        public Task<int?> DetectFromShapefilePrjAsync(string shapefilePath, CancellationToken cancellationToken = default) => throw Unavailable();

        public Task<bool> ValidateSridAsync(int srid, CancellationToken cancellationToken = default) => throw Unavailable();

        private static InvalidOperationException Unavailable() => new("The spatial reference store is unavailable.");
    }
}
