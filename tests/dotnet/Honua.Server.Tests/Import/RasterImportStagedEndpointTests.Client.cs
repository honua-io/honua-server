// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Import.RasterImport;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Tests.Features.StagedUploads;

namespace Honua.Server.Tests.Import;

public sealed partial class RasterImportStagedEndpointTests
{
    private sealed record UploadPartSpec(string FilePath, string FileName);

    private sealed class RasterRowCounts
    {
        public required long DataRows { get; init; }
        public required long BlockRows { get; init; }
        public required long StatRows { get; init; }
        public required long FootprintRows { get; init; }
    }

    private static async Task<StagedArtifactReference> UploadFileInPartsAsync(
        UploadSessionClient uploads,
        UploadPartSpec spec)
    {
        var info = new FileInfo(spec.FilePath);
        string totalHash;
        await using (var hashStream = File.OpenRead(spec.FilePath))
        {
            totalHash = Convert.ToHexStringLower(await SHA256.HashDataAsync(hashStream));
        }

        using var createResp = await uploads.CreateAsync(new CreateUploadSessionRequest
        {
            FileName = spec.FileName,
            MediaType = "image/tiff",
            SizeBytes = info.Length,
            Sha256 = totalHash,
        }, Guid.NewGuid().ToString("N"));
        var session = await UploadSessionClient.ReadSessionAsync(createResp);

        var chunk = new byte[session.PartSizeBytes];
        await using (var fs = File.OpenRead(spec.FilePath))
        {
            var partNumber = 1;
            while (true)
            {
                var read = await ReadFullChunkAsync(fs, chunk);
                if (read == 0) break;
                var slice = read == chunk.Length ? chunk : chunk[..read];
                using var putResp = await uploads.PutPartAsync(session.SessionId, partNumber++, slice);
                await UploadSessionClient.ShouldSucceedAsync(putResp);
            }
        }

        return await uploads.CompleteSessionAsync(session.SessionId);
    }

    private static async Task<int> ReadFullChunkAsync(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total));
            if (n == 0) break;
            total += n;
        }

        return total;
    }

    private static async Task<StagedRasterImportJobStatus> SubmitStagedImportAsync(
        HttpClient client,
        RasterImportEndpoints.SubmitStagedRasterImportRequest request)
    {
        using var resp = await client.PostAsJsonAsync(
            "/api/v1/admin/import/raster/staged",
            request,
            RasterImportJsonContext.Default.SubmitStagedRasterImportRequest);
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.Accepted, body);
        return System.Text.Json.JsonSerializer.Deserialize(body, RasterImportJsonContext.Default.StagedRasterImportJobStatus)!;
    }

    private static async Task<StagedRasterImportJobStatus> ReadJobStatusAsync(HttpResponseMessage resp)
    {
        var body = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return System.Text.Json.JsonSerializer.Deserialize(body, RasterImportJsonContext.Default.StagedRasterImportJobStatus)!;
    }
}
