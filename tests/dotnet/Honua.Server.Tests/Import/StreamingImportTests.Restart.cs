// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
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
            var logical = $"restart_{Guid.NewGuid():N}"[..24];
            using var upload = new MultipartFormDataContent
            {
                { new StringContent(LargePointCollection(80_000), Encoding.UTF8, "application/json"), "File", "large.geojson" },
                { new StringContent(logical), "TableName" },
                { new StringContent("4326"), "TargetSrid" },
                { new StringContent("true"), "ForceBackground" },
                { new StringContent("true"), "OverwriteExisting" },
            };
            using var accepted = await host.Client.PostAsync("/api/v1/admin/import/upload", upload);
            var acceptedBody = await accepted.Content.ReadAsStringAsync();
            accepted.StatusCode.Should().Be(HttpStatusCode.Accepted, acceptedBody);
            var jobId = JsonDocument.Parse(acceptedBody).RootElement.GetProperty("jobId").GetString()!;
            await WaitForImportStatusAsync(host.Client, jobId, static status => status == ImportStatus.Processing);

            await host.RestartHostAsync();

            var progress = await WaitForImportStatusAsync(host.Client, jobId, IsFinished);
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
