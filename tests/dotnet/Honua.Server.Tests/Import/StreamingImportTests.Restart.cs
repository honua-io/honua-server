// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Import;

public partial class StreamingImportTests
{
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("GET /api/v1/admin/import/jobs/{jobId}")]
    public async Task BackgroundImport_ServerStoppedMidImport_EndsFailedWithTheRestartReason()
    {
        // A restart needs a host of its own; any service configuration keeps it off the shared server.
        var host = new WebAppFixture().ConfigureServices(static _ => { });
        await host.InitializeAsync();
        try
        {
            using var upload = UploadRequestTestHost.Form(
                "large.geojson",
                LargePointCollection(80_000),
                ("TableName", $"restart_{Guid.NewGuid():N}"[..24]),
                ("TargetSrid", "4326"),
                ("OverwriteExisting", "true"),
                ("ForceBackground", "true"));
            var jobId = await QueueBackgroundImportAsync(host.Client, upload);
            await WaitForImportStatusAsync(host.Client, jobId, static status => status == ImportStatus.Processing);

            await host.RestartHostAsync();

            var progress = await WaitForImportStatusAsync(host.Client, jobId, IsFinished);
            await ForgetImportJobAsync(host, jobId);
            progress.Status.Should().Be(ImportStatus.Failed);
            progress.ErrorMessage.Should().Contain("server restart").And.Contain("no data was changed");
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    private static string LargePointCollection(int count)
    {
        var builder = new StringBuilder("""{"type":"FeatureCollection","features":[""");
        for (var index = 0; index < count; index++)
        {
            builder.Append(index == 0 ? string.Empty : ",")
                .Append(CultureInfo.InvariantCulture, $$$"""{"type":"Feature","geometry":{"type":"Point","coordinates":[{{{-157 + (index % 1000) * 0.0001}}},21]},"properties":{"name":"row {{{index}}}"}}""");
        }

        return builder.Append("]}").ToString();
    }
}
