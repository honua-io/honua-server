// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Coverages.Multidimensional;

public sealed partial class MultidimensionalScanContractTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/datacubes/{layerId}/scan")]
    [Endpoint("GET /api/v1/admin/multidim-coverages/jobs/{jobId}")]
    public async Task UnsupportedConventionAndFailedScan_ReturnStableProblemCodesWithoutLeaks()
    {
        const string ugridEnvelope =
            """{"mdiminfo":{"type":"group","name":"/","attributes":{"Conventions":"CF-1.8 UGRID-1.0"},"arrays":{"mesh":{"datatype":"Float32","dimensions":["/node"],"dimension_size":[8]}}}}""";
        var (ugridId, ugridJob) = await RegisterAndCompleteScanAsync("ugrid-bad", "fixtures/ugrid-bad.nc", ugridEnvelope);
        try
        {
            ugridJob.RootElement.GetProperty("status").GetString().Should().Be("failed");
            ugridJob.RootElement.GetProperty("problemCode").GetString()
                .Should().Be(MultidimensionalCoverageProblemCodes.UnsupportedConvention);

            using var publicResp = await _publicClient.GetAsync($"/api/v1/datacubes/1/scan?coverageId={ugridId}");
            publicResp.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            var body = await publicResp.Content.ReadAsStringAsync();
            body.Should().NotContain(FixtureBucket).And.NotContain("ugrid-bad.nc");
            using var problem = JsonDocument.Parse(body);
            problem.RootElement.GetProperty("code").GetString()
                .Should().Be(MultidimensionalCoverageProblemCodes.UnsupportedConvention);
        }
        finally
        {
            ugridJob.Dispose();
            await _adminClient.DeleteAsync($"{AdminRoute}/{ugridId}");
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/datacubes/{layerId}/scan")]
    [Endpoint("GET /api/v1/admin/multidim-coverages/jobs/{jobId}")]
    public async Task WorkerScanFailure_ExposesStableProblemCodeOnJobAndPublicScan()
    {
        var id = await RegisterCoverageAsync("corrupt-nc", "fixtures/corrupt-nc.nc");
        try
        {
            var jobId = await DispatchRefreshAsync(id);
            var job = (await _jobStore.GetAsync(jobId))!;
            await _jobStore.SetAsync(job with
            {
                Status = ExecutionJobStatus.Failed,
                CompletedAt = DateTimeOffset.UtcNow,
                ErrorCode = MultidimensionalCoverageProblemCodes.ScanUnrecognizedFormat,
                ErrorMessage = "gdalmdiminfo failed on /vsis3/secret-bucket/internal/corrupt-nc.nc",
            });

            using var statusResp = await _adminClient.GetAsync($"{AdminRoute}/jobs/{jobId}");
            var statusBody = await statusResp.Content.ReadAsStringAsync();
            statusBody.Should().NotContain("secret-bucket").And.NotContain("/vsis3/");
            using var statusDoc = JsonDocument.Parse(statusBody);
            statusDoc.RootElement.GetProperty("problemCode").GetString()
                .Should().Be(MultidimensionalCoverageProblemCodes.ScanUnrecognizedFormat);

            using var publicResp = await _publicClient.GetAsync($"/api/v1/datacubes/1/scan?coverageId={id}");
            publicResp.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            using var problemDoc = JsonDocument.Parse(await publicResp.Content.ReadAsStringAsync());
            problemDoc.RootElement.GetProperty("code").GetString()
                .Should().Be(MultidimensionalCoverageProblemCodes.ScanUnrecognizedFormat);
        }
        finally
        {
            await _adminClient.DeleteAsync($"{AdminRoute}/{id}");
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/datacubes/{layerId}/scan")]
    [Endpoint("GET /api/v1/admin/multidim-coverages/jobs/{jobId}")]
    public async Task DerivedZarrWithUnsupportedCodec_ExposesZarrSupportMatrixReasonCode()
    {
        const string badZarrRoot = "fixtures/bad-blosc.zarr";
        _zarrObjects[badZarrRoot + "/.zmetadata"] = Encoding.UTF8.GetBytes("""
            {"zarr_consolidated_format":1,"metadata":{
              ".zgroup":{"zarr_format":2},
              "sea_surface_temperature/.zarray":{"zarr_format":2,"shape":[2,4,4],"chunks":[1,4,4],"dtype":"<f4","compressor":{"id":"blosc"},"fill_value":-9999.0,"order":"C","filters":null},
              "sea_surface_temperature/.zattrs":{"_ARRAY_DIMENSIONS":["time","latitude","longitude"]}
            }}
            """);
        var envelope = LoadPinnedEnvelopeJson().Replace(DerivedZarrRoot, badZarrRoot, StringComparison.Ordinal);
        var (id, jobDoc) = await RegisterAndCompleteScanAsync("blosc-zarr", "fixtures/bad-blosc.nc", envelope);
        try
        {
            jobDoc.RootElement.GetProperty("problemCode").GetString().Should().Be(ZarrSupportMatrix.UnsupportedCodec);
            jobDoc.RootElement.GetProperty("problem").GetProperty("zarrReasonCode").GetString()
                .Should().Be(ZarrSupportMatrix.UnsupportedCodec);

            using var scanDoc = await FetchPublicScanDocumentAsync($"/api/v1/datacubes/1/scan?coverageId={id}");
            scanDoc.RootElement.GetProperty("omissions").EnumerateArray()
                .Should().Contain(o => o.GetProperty("code").GetString() == ZarrSupportMatrix.UnsupportedCodec
                    && o.GetProperty("category").GetString() == "zarr");
            scanDoc.RootElement.GetProperty("derivedZarrProblem").GetProperty("code").GetString()
                .Should().Be(ZarrSupportMatrix.UnsupportedCodec);
        }
        finally
        {
            jobDoc.Dispose();
            _zarrObjects.Remove(badZarrRoot + "/.zmetadata");
            await _adminClient.DeleteAsync($"{AdminRoute}/{id}");
        }
    }
}
