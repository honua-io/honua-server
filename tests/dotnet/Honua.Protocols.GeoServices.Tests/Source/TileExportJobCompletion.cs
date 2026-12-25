// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.TestKit;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices;

internal static class TileExportJobCompletion
{
    private static readonly byte[] Package = [0x50, 0x4B, 0x03, 0x04, 0x17, 0x2A];

    // Stands in for the worker: stores a package and marks the submitted job as succeeded with it.
    public static async Task ShouldDeliverTheStoredPackageAsync(this WebAppFixture fixture, string serverRoute, string jobId)
    {
        var storage = fixture.GetService<ICloudFileStorage>();
        var upload = await storage.UploadAsync(new ByteArrayUploadRequest
        {
            Content = Package,
            FileName = $"{jobId}.tpkx",
            ContentType = "application/octet-stream",
        });
        upload.Success.Should().BeTrue(upload.ErrorMessage);
        try
        {
            var jobs = fixture.GetService<IExecutionJobStore>();
            var submitted = await jobs.GetAsync(jobId);
            await jobs.SetAsync(submitted! with
            {
                Status = ExecutionJobStatus.Succeeded,
                ArtifactReferences = [upload.File!.FileId],
            });

            using var response = await fixture.Client.GetAsync($"{serverRoute}/jobs/{jobId}/results/out_service_url");
            var answer = await response.ReadGeoServicesSuccessAsync();

            answer.GetProperty("jobId").GetString().Should().Be(jobId);
            var link = new Uri(answer.GetProperty("results").GetProperty("out_service_url").GetProperty("value").GetString()!);
            link.IsFile.Should().BeTrue("the test host keeps packages in local storage");
            (await File.ReadAllBytesAsync(link.LocalPath)).Should().Equal(Package);
        }
        finally
        {
            await storage.DeleteAsync(upload.File!.FileId);
        }
    }
}
