// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Import;

public partial class StreamingImportTests
{
    private const string ImportDataSchema = "honua_data";

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Import_AppendIntoACustomerTableNamedLikeAnImport_IsRefusedAsNotOwned()
    {
        var logical = $"customer_{Guid.NewGuid():N}"[..24];
        await ExecuteImportSchemaSqlAsync($"""
            CREATE TABLE {ImportDataSchema}.imported_{logical} (id serial PRIMARY KEY, name text, pop integer, geometry geometry(Point, 4326));
            INSERT INTO {ImportDataSchema}.imported_{logical} (name, pop) VALUES ('customer-row', 1);
            """);

        var failure = await UploadRefusedPointsAsync(logical, ["a", "b", "c"], HttpStatusCode.Conflict);

        failure.Code.Should().Be(ImportTableOwnershipException.Code, failure.Detail);
        failure.Detail.Should().Contain("not owned by the importer");
        (await CountImportedRowsAsync(logical)).Should().Be(1, "the customer's table is left as it was");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Import_AppendAfterTheIdSequenceReachedItsLimit_ExplainsTheLimitAndWritesNothing()
    {
        var logical = $"seq_limit_{Guid.NewGuid():N}"[..24];
        (await UploadPointsAsync(logical, ["a", "b"])).Success.Should().BeTrue();
        await ExecuteImportSchemaSqlAsync(
            $"SELECT setval(pg_get_serial_sequence('{ImportDataSchema}.imported_{logical}', 'id'), 2147483646);");

        var failure = await UploadRefusedPointsAsync(logical, ["c", "d", "e"], HttpStatusCode.Conflict);

        failure.Code.Should().Be(ImportFailureCodes.TargetIdsExhausted);
        failure.Detail.Should().Contain("2147483647").And.NotContain("unexpected database error");
        (await CountImportedRowsAsync(logical)).Should().Be(2);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("GET /api/v1/admin/import/jobs/{jobId}")]
    public async Task BackgroundImport_AfterTheIdSequenceReachedItsLimit_ShowsTheLimitOnTheJob()
    {
        var logical = $"seq_job_{Guid.NewGuid():N}"[..24];
        (await UploadPointsAsync(logical, ["a"])).Success.Should().BeTrue();
        await ExecuteImportSchemaSqlAsync(
            $"SELECT setval(pg_get_serial_sequence('{ImportDataSchema}.imported_{logical}', 'id'), 2147483646);");
        using var upload = PointsUpload(logical, ["b", "c"], ("ForceBackground", "true"), ("LoadMode", "Append"));
        var jobId = await QueueBackgroundImportAsync(_client, upload);
        try
        {
            var progress = await WaitForImportStatusAsync(_client, jobId, IsFinished);

            progress.Status.Should().Be(ImportStatus.Failed);
            progress.ErrorCode.Should().Be(ImportFailureCodes.TargetIdsExhausted);
            progress.ErrorMessage.Should().Contain("2147483647");
        }
        finally
        {
            await ForgetImportJobAsync(_fixture, jobId);
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/jobs/{jobId}/cancel")]
    public async Task CancelImportJob_AfterTheJobFinished_AnswersConflictWithItsFinalStatus()
    {
        var logical = $"cancel_done_{Guid.NewGuid():N}"[..24];
        using var upload = PointsUpload(logical, ["a"], ("ForceBackground", "true"));
        var jobId = await QueueBackgroundImportAsync(_client, upload);
        try
        {
            (await WaitForImportStatusAsync(_client, jobId, IsFinished)).Status.Should().Be(ImportStatus.Completed);

            using var cancel = await _client.PostAsync($"/api/v1/admin/import/jobs/{jobId}/cancel", content: null);

            var body = await cancel.Content.ReadAsStringAsync();
            cancel.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            body.Should().Contain(nameof(ImportStatus.Completed));
        }
        finally
        {
            await ForgetImportJobAsync(_fixture, jobId);
        }
    }

    private static async Task<string> QueueBackgroundImportAsync(HttpClient client, MultipartFormDataContent upload)
    {
        using var accepted = await client.PostAsync("/api/v1/admin/import/upload", upload);
        var acceptedBody = await accepted.Content.ReadAsStringAsync();
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted, acceptedBody);
        return JsonElement.Parse(acceptedBody).GetProperty("jobId").GetString()!;
    }

    // The job record outlives the test in the shared job store; other tests list every job there.
    private static Task ForgetImportJobAsync(WebAppFixture host, string jobId)
        => host.Services.GetRequiredService<IUniversalProgressStore>().DeleteProgressAsync(jobId);

    private async Task<ImportResult> UploadPointsAsync(string logicalTable, IReadOnlyList<string> names)
    {
        using var upload = PointsUpload(logicalTable, names);
        using var response = await _client.PostAsync("/api/v1/admin/import/upload", upload);
        return DeserializeImportResult(await response.Content.ReadAsStringAsync());
    }

    private async Task<ImportFailureBody> UploadRefusedPointsAsync(string logicalTable, IReadOnlyList<string> names, HttpStatusCode expectedStatus)
    {
        using var upload = PointsUpload(logicalTable, names, ("LoadMode", "Append"));
        using var response = await _client.PostAsync("/api/v1/admin/import/upload", upload);
        return await ImportFailureBody.ReadAsync(response, expectedStatus);
    }

    private static MultipartFormDataContent PointsUpload(string logicalTable, IReadOnlyList<string> names, params (string Name, string Value)[] extraFields)
    {
        var features = string.Join(",", names.Select((name, index) =>
            $$$"""{"type":"Feature","geometry":{"type":"Point","coordinates":[{{{-157 - index}}},21]},"properties":{"name":"{{{name}}}"}}"""));
        return UploadRequestTestHost.Form(
            "points.geojson",
            $$"""{"type":"FeatureCollection","features":[{{features}}]}""",
            [("TableName", logicalTable), ("TargetSrid", "4326"), .. extraFields]);
    }

    private static bool IsFinished(ImportStatus status)
        => status is ImportStatus.Completed or ImportStatus.Failed or ImportStatus.Cancelled;

    private static async Task<ImportProgress> WaitForImportStatusAsync(HttpClient client, string jobId, Func<ImportStatus, bool> reached)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (true)
        {
            using var response = await client.GetAsync($"/api/v1/admin/import/jobs/{jobId}", timeout.Token);
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var progress = JsonSerializer.Deserialize<ImportProgress>(body, JsonOptions)!;
            if (reached(progress.Status))
            {
                return progress;
            }

            await Task.Delay(100, timeout.Token);
        }
    }

    private async Task ExecuteImportSchemaSqlAsync(string sql)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> CountImportedRowsAsync(string logicalTable)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {ImportDataSchema}.imported_{logicalTable}";
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
