// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;

namespace Honua.Server.Tests.Import;

public sealed partial class ImportReportEndpointTests
{
    private static readonly TimeSpan JobDeadline = TimeSpan.FromSeconds(60);

    // Runs the import and returns its saved report: a synchronous import links it from the result, a
    // background import from the job status; a failed import is found by its Dataset.
    private async Task<JsonElement> RunImportAsync(ImportReportUpload upload)
    {
        using var file = new StringContent(upload.Body, Encoding.UTF8, "application/octet-stream");
        using var table = new StringContent(upload.Table);
        using var background = new StringContent(upload.Background ? "true" : "false");
        using var loadMode = new StringContent(upload.LoadMode);
        using var sourceSrid = new StringContent(upload.SourceSrid?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
        using var content = new MultipartFormDataContent();
        content.Add(file, "File", upload.FileName);
        content.Add(table, "TableName");
        content.Add(background, "ForceBackground");
        content.Add(loadMode, "LoadMode");
        if (upload.SourceSrid is not null)
        {
            content.Add(sourceSrid, "SourceSrid");
        }

        using var response = await _admin.PostAsync("/api/v1/admin/import/upload", content);
        if (upload.Background)
        {
            var accepted = await ImportReportTestFiles.ReadJsonAsync(response, HttpStatusCode.Accepted);
            var jobId = accepted.GetProperty("jobId").GetString()!;
            var status = await WaitForJobAsync(jobId);
            status.GetProperty("reportUrl").GetString().Should().Be($"{ReportsRoute}/{jobId}");
            return await GetJsonAsync(status.GetProperty("reportUrl").GetString()!);
        }

        var body = await response.Content.ReadAsStringAsync();
        if (response.StatusCode == HttpStatusCode.OK)
        {
            using var result = JsonDocument.Parse(body);
            return await GetJsonAsync(result.RootElement.GetProperty("reportUrl").GetString()!);
        }

        var reports = await GetJsonAsync($"{ReportsRoute}?table={upload.Table}");
        return reports.GetProperty("reports").EnumerateArray().First();
    }

    private async Task<JsonElement> WaitForJobAsync(string jobId)
    {
        var deadline = DateTimeOffset.UtcNow + JobDeadline;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var status = await GetJsonAsync($"/api/v1/admin/import/jobs/{jobId}");
            if (status.TryGetProperty("completedAt", out var completedAt) && completedAt.ValueKind == JsonValueKind.String)
            {
                return status;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }

        throw new TimeoutException($"Import job {jobId} did not finish within {JobDeadline}.");
    }
}
