// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Import;

public sealed partial class ImportReportEndpointTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}")]
    public async Task ImportFile_UpsertFailsAfterEarlierBatchesWereWritten_ReportsTheRowsKeptAndWarns()
    {
        var table = NewTable();
        var seed = await ImportThroughServiceAsync(
            new ImportReportUpload("seed.csv", "name,n,wkt\nseed,9007199254740993,\"POINT (1 2)\"\n", table), ImportLoadMode.Replace);
        seed.Success.Should().BeTrue(seed.ErrorMessage);
        var rows = new StringBuilder("name,n,wkt\n");
        for (var row = 1; row <= 6_000; row++)
        {
            rows.Append(FormattableString.Invariant($"p{row},{row},\"POINT (1 2)\"\n"));
        }
        rows.Append("late,1.5,\"POINT (1 2)\"\n");

        var upsert = await ImportThroughServiceAsync(
            new ImportReportUpload("rows.csv", rows.ToString(), table), ImportLoadMode.Upsert);

        upsert.Success.Should().BeFalse("widening column 'n' to double precision would round existing whole number 9007199254740993");
        var kept = (await ImportReportTestFiles.StoredNamesAsync(_fixture, seed.PhysicalTableName!)).Count - 1;
        kept.Should().BePositive("the upsert writes each batch straight to the table");
        var report = await GetJsonAsync(upsert.ReportUrl!);
        report.GetProperty("outcome").GetString().Should().Be(ImportReportOutcomes.Failed);
        report.GetProperty("rowsStored").GetInt32().Should().Be(kept, report.ToString());
        report.GetProperty("warnings").EnumerateArray().Select(static warning => warning.GetString())
            .Should().Contain(warning => warning!.Contains("were kept", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/import/reports/{reportId}")]
    [Endpoint("GET /api/v1/admin/import/attention")]
    public async Task ImportFile_UpsertIntoNewTableFailsAfterBatchWritten_ClearsKeptRowsWhenTableDropped()
    {
        var table = NewTable();
        var rows = new StringBuilder("name,wkt\n");
        for (var row = 1; row <= 6_000; row++)
        {
            rows.Append(FormattableString.Invariant($"p{row},\"POINT (1 2)\"\n"));
        }

        var payload = Encoding.UTF8.GetBytes(rows.ToString());
        await using var failingStream = new FailAfterBytesStream(payload, failAfterBytes: payload.Length - 2_000);
        await using var scope = _fixture.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IFileImportService>().ImportFileAsync(new ImportRequest
        {
            FileStream = failingStream,
            FileName = "rows.csv",
            TableName = table,
            LoadMode = ImportLoadMode.Upsert,
            KeyColumns = ["name"],
            SourceSrid = 4326,
            CsvOptions = new CsvImportOptions { Encoding = "utf-8" },
        });

        result.Success.Should().BeFalse();
        result.ReportUrl.Should().NotBeNullOrEmpty();
        var report = await GetJsonAsync(result.ReportUrl!);
        report.GetProperty("outcome").GetString().Should().Be(ImportReportOutcomes.Failed);
        report.GetProperty("rowsStored").GetInt32().Should().Be(0, report.ToString());
        report.GetProperty("warnings").EnumerateArray().Select(static warning => warning.GetString())
            .Should().NotContain(warning => warning!.Contains("were kept", StringComparison.Ordinal));
        (await AttentionReportIdsAsync()).Should().Contain(report.GetProperty("reportId").GetString());
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("GET /api/v1/admin/import/reports")]
    [Endpoint("GET /api/v1/admin/import/attention")]
    public async Task ImportFile_RefusedExistingTable_LeavesNoFailedReportOnHistoryOrAttention()
    {
        var first = await RunImportAsync(
            new ImportReportUpload("seed.csv", $"name,wkt\nalpha,\"{ImportReportTestFiles.Square(60)}\"\n", NewTable())
            {
                LoadMode = "Replace",
            });
        var table = first.GetProperty("dataset").GetProperty("table").GetString()!;

        using var response = await PostUploadAsync(
            _admin,
            new ImportReportUpload("duplicate.csv", $"name,wkt\nbravo,\"{ImportReportTestFiles.Square(60)}\"\n", table)
            {
                LoadMode = "CreateOnly",
            });
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain(ImportValidationErrorCodes.TargetExists);

        var listed = await GetJsonAsync($"{ReportsRoute}?table={table}");
        listed.GetProperty("reports").EnumerateArray().Select(static item => item.GetProperty("outcome").GetString())
            .Should().ContainSingle().Which.Should().Be(ImportReportOutcomes.Succeeded);
        var attention = await GetJsonAsync("/api/v1/admin/import/attention");
        attention.GetProperty("items").EnumerateArray()
            .Select(static item => item.GetProperty("dataset").GetProperty("table").GetString())
            .Should().NotContain(table);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("GET /api/v1/admin/import/reports")]
    [Endpoint("GET /api/v1/admin/import/attention")]
    public async Task ImportFile_PublishedLayerRefreshFails_SavesReportAsSucceededWithIssuesAndSurfacesInAttention()
    {
        await using var host = await CreateFailingRefreshHostAsync();
        using var admin = host.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", WebAppFixture.SharedAdminPassword));

        var table = NewTable();
        using var response = await PostUploadAsync(
            admin,
            new ImportReportUpload("refresh.csv", $"name,wkt\nalpha,\"{ImportReportTestFiles.Square(60)}\"\n", table)
            {
                LoadMode = "Replace",
            });
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError, body);
        body.Should().Contain(ImportFailureCodes.PublishedLayerNotRefreshed);

        using var listedResponse = await admin.GetAsync($"{ReportsRoute}?table={table}");
        listedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var listedDoc = JsonDocument.Parse(await listedResponse.Content.ReadAsStringAsync());
        var report = listedDoc.RootElement.GetProperty("reports").EnumerateArray().Should().ContainSingle().Subject;
        report.GetProperty("outcome").GetString().Should().Be(ImportReportOutcomes.SucceededWithIssues);
        report.GetProperty("rowsStored").GetInt32().Should().Be(1);
        report.GetProperty("errorCode").GetString().Should().Be(ImportFailureCodes.PublishedLayerNotRefreshed);

        var reportId = report.GetProperty("reportId").GetString();
        using var attentionResponse = await admin.GetAsync("/api/v1/admin/import/attention");
        attentionResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var attentionDoc = JsonDocument.Parse(await attentionResponse.Content.ReadAsStringAsync());
        var attentionItem = attentionDoc.RootElement.GetProperty("items").EnumerateArray()
            .Should().ContainSingle(item => item.GetProperty("reportId").GetString() == reportId).Subject;
        attentionItem.GetProperty("summary").GetString().Should().Contain("could not be refreshed");
    }

    private static async Task<WebAppFixture> CreateFailingRefreshHostAsync()
    {
        var publisher = Substitute.For<ILayerPublishingService>();
        publisher.RefreshMaterializedFeaturesForSourceTableAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("snapshot refresh failed"));
        var host = new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            })
            .ReplaceService<ILayerPublishingService>(publisher);
        await host.InitializeAsync();
        return host;
    }

    private static async Task<HttpResponseMessage> PostUploadAsync(HttpClient client, ImportReportUpload upload)
    {
        using var file = new StringContent(upload.Body, Encoding.UTF8, "application/octet-stream");
        using var table = new StringContent(upload.Table);
        using var background = new StringContent(upload.Background ? "true" : "false");
        using var loadMode = new StringContent(upload.LoadMode);
        using var content = new MultipartFormDataContent();
        content.Add(file, "File", upload.FileName);
        content.Add(table, "TableName");
        content.Add(background, "ForceBackground");
        content.Add(loadMode, "LoadMode");
        return await client.PostAsync("/api/v1/admin/import/upload", content);
    }

    private sealed class FailAfterBytesStream(byte[] data, int failAfterBytes) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => data.Length;

        public override long Position
        {
            get => _position;
            set => _position = (int)value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= failAfterBytes)
            {
                throw new IOException("Simulated stream interruption after first batch.");
            }

            var remainingBeforeFail = failAfterBytes - _position;
            var toCopy = Math.Min(Math.Min(count, data.Length - _position), remainingBeforeFail);
            if (toCopy <= 0)
            {
                return 0;
            }

            Array.Copy(data, _position, buffer, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= failAfterBytes)
            {
                throw new IOException("Simulated stream interruption after first batch.");
            }

            var remainingBeforeFail = failAfterBytes - _position;
            var toCopy = Math.Min(Math.Min(buffer.Length, data.Length - _position), remainingBeforeFail);
            if (toCopy <= 0)
            {
                return ValueTask.FromResult(0);
            }

            data.AsSpan(_position, toCopy).CopyTo(buffer.Span);
            _position += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            _position = origin switch
            {
                SeekOrigin.Begin => (int)offset,
                SeekOrigin.Current => _position + (int)offset,
                SeekOrigin.End => data.Length + (int)offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            return _position;
        }

        public override void Flush()
        {
            // Read-only test stream; nothing to flush.
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
