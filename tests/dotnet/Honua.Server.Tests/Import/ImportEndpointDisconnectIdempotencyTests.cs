// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Edit.Receipts;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.ObjectStore;
using Honua.Core.Features.ObjectStorage;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using static Honua.Server.Tests.Import.UploadRequestTestHost;

namespace Honua.Server.Tests.Import;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class ImportEndpointDisconnectIdempotencyTests
{
    private static readonly TimeSpan AbortGrace = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryBudget = TimeSpan.FromSeconds(60);
    private static readonly Guid ConnectionId = Guid.Parse("6f1f7e86-6a7b-4bb0-8f0e-3cb7d4c4f001");

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload-object")]
    public async Task UploadObject_ClientDisconnectsAfterTheRowsCommit_RetryReplaysTheFirstAnswer()
    {
        using var disconnect = new CancellationTokenSource();
        var publishing = Substitute.For<ILayerPublishingService>();
        publishing.RefreshMaterializedFeaturesForSourceTableAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => DisconnectThenRefreshAsync(disconnect, call.Arg<CancellationToken>()));
        var fixture = await StartAsync(services =>
        {
            services.RemoveAll<ILayerPublishingService>();
            services.AddSingleton(publishing);
            services.RemoveAll<IObjectStorageConnectionResolver>();
            services.AddSingleton(StoredObjectResolver());
            services.RemoveAll<IImportObjectStoreReader>();
            services.AddSingleton<IImportObjectStoreReader>(new GeoJsonObject(GeoJson(3)));
        });
        try
        {
            var key = Guid.NewGuid().ToString("N");
            var table = $"idem_obj_{key[..12]}";

            var interrupted = () => PostObjectAsync(fixture.Client, (key, table), disconnect.Token);
            await interrupted.Should().ThrowAsync<OperationCanceledException>();
            using var retry = await RetryUntilAnsweredAsync(token => PostObjectAsync(fixture.Client, (key, table), token));

            var body = await retry.Content.ReadAsStringAsync();
            retry.StatusCode.Should().Be(HttpStatusCode.OK, body);
            using var answer = JsonDocument.Parse(body);
            answer.RootElement.GetProperty("featureCount").GetInt32().Should().Be(3);
            body.Should().NotContain("already added", "the retry gets the stored answer, not a second import");
            (await DurableImportTestData.CountImportedRowsAsync(fixture, table)).Should().Be(3);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload-object")]
    public async Task UploadObject_SameKeyAfterTheObjectWasReplaced_AppendsTheNewContent()
    {
        var source = new GeoJsonObject(GeoJson(3));
        var fixture = await StartAsync(services =>
        {
            services.RemoveAll<IIdempotencyReservationStore>();
            services.AddSingleton<IIdempotencyReservationStore>(new ForgetfulStore());
            services.RemoveAll<IObjectStorageConnectionResolver>();
            services.AddSingleton(StoredObjectResolver());
            services.RemoveAll<IImportObjectStoreReader>();
            services.AddSingleton<IImportObjectStoreReader>(source);
        });
        try
        {
            var key = Guid.NewGuid().ToString("N");
            var table = $"idem_new_{key[..12]}";
            using var first = await PostObjectAsync(fixture.Client, (key, table), CancellationToken.None);
            using var repeated = await PostObjectAsync(fixture.Client, (key, table), CancellationToken.None);
            (await DurableImportTestData.CountImportedRowsAsync(fixture, table)).Should().Be(3);

            source.Replace(GeoJson(2));
            using var replaced = await PostObjectAsync(fixture.Client, (key, table), CancellationToken.None);

            replaced.StatusCode.Should().Be(HttpStatusCode.OK, await replaced.Content.ReadAsStringAsync());
            (await DurableImportTestData.CountImportedRowsAsync(fixture, table)).Should().Be(5);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/raster")]
    public async Task Raster_ClientDisconnectsAfterTheImportCommits_RetryReplaysTheFirstAnswer()
    {
        using var disconnect = new CancellationTokenSource();
        var importer = Substitute.For<IRasterImportService>();
        importer.DetectFormat("test.tif").Returns(SupportedRasterFormat.GeoTiff);
        importer.ImportAsync(Arg.Any<RasterImportRequest>(), Arg.Any<IProgress<RasterImportProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(call => DisconnectThenCommitAsync(disconnect, call.Arg<CancellationToken>()));
        var fixture = await StartAsync(services =>
        {
            services.RemoveAll<IRasterImportService>();
            services.AddSingleton(importer);
        });
        try
        {
            var client = new ImportClient(fixture.Client, Guid.NewGuid().ToString("N"));

            var interrupted = () => client.PostAsync(Raster, ImportUploadIdempotencyTests.RasterForm("idem-raster"), disconnect.Token);
            await interrupted.Should().ThrowAsync<OperationCanceledException>();
            using var retry = await RetryUntilAnsweredAsync(
                token => client.PostAsync(Raster, ImportUploadIdempotencyTests.RasterForm("idem-raster"), token));

            retry.StatusCode.Should().Be(HttpStatusCode.OK);
            (await retry.Content.ReadAsStringAsync()).Should().Contain("idem-raster");
            await importer.Received(1).ImportAsync(
                Arg.Any<RasterImportRequest>(), Arg.Any<IProgress<RasterImportProgress>?>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    public async Task Upload_AnswerLostAfterTheRowsCommitted_RetryWithTheSameKeyDoesNotAppendAgain()
    {
        var fixture = await StartAsync(services =>
        {
            services.RemoveAll<IIdempotencyReservationStore>();
            services.AddSingleton<IIdempotencyReservationStore>(new ForgetfulStore());
        });
        try
        {
            var key = Guid.NewGuid().ToString("N");
            var table = $"idem_lost_{key[..12]}";
            foreach (var _ in Enumerable.Range(0, 2))
            {
                using var form = Form("data.geojson", GeoJson(3), ("TableName", table), ("LoadMode", "Append"));
                using var response = await new ImportClient(fixture.Client, key).PostAsync(Upload, form);
                response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            }

            (await DurableImportTestData.CountImportedRowsAsync(fixture, table)).Should().Be(3);

            using var second = Form("data.geojson", GeoJson(3), ("TableName", table), ("LoadMode", "Append"));
            using var newKey = await new ImportClient(fixture.Client, key + "-next").PostAsync(Upload, second);
            newKey.StatusCode.Should().Be(HttpStatusCode.OK);
            (await DurableImportTestData.CountImportedRowsAsync(fixture, table)).Should().Be(6);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload")]
    [Endpoint("GET /api/v1/admin/import/jobs/{jobId}")]
    public async Task Upload_BackgroundAnswerLostAfterTheRowsCommitted_RetryWithTheSameKeyDoesNotAppendAgain()
    {
        var fixture = await StartAsync(services =>
        {
            services.RemoveAll<IIdempotencyReservationStore>();
            services.AddSingleton<IIdempotencyReservationStore>(new ForgetfulStore());
        });
        try
        {
            var key = Guid.NewGuid().ToString("N");
            var table = $"idem_bg_{key[..12]}";
            foreach (var _ in Enumerable.Range(0, 2))
            {
                await QueueAndWaitBackgroundAppendAsync(fixture.Client, (key, table));
            }

            (await DurableImportTestData.CountImportedRowsAsync(fixture, table)).Should().Be(3);

            await QueueAndWaitBackgroundAppendAsync(fixture.Client, (key + "-next", table));
            (await DurableImportTestData.CountImportedRowsAsync(fixture, table)).Should().Be(6);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/upload-object")]
    public async Task UploadObject_WhenSnapshotRefreshFails_UpdatesSavedImportReportWithFailureCode()
    {
        var publishing = Substitute.For<ILayerPublishingService>();
        publishing.RefreshMaterializedFeaturesForSourceTableAsync(
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<MaterializedFeatureRefreshResult>>>(
                _ => Task.FromException<IReadOnlyList<MaterializedFeatureRefreshResult>>(
                    new InvalidOperationException("snapshot refresh failed")));
        var fixture = await StartAsync(services =>
        {
            services.RemoveAll<ILayerPublishingService>();
            services.AddSingleton(publishing);
            services.RemoveAll<IObjectStorageConnectionResolver>();
            services.AddSingleton(StoredObjectResolver());
            services.RemoveAll<IImportObjectStoreReader>();
            services.AddSingleton<IImportObjectStoreReader>(new GeoJsonObject(GeoJson(2)));
        });
        try
        {
            var key = Guid.NewGuid().ToString("N");
            var table = $"rpt_obj_{key[..12]}";

            using var response = await PostObjectAsync(fixture.Client, (key, table), CancellationToken.None);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.InternalServerError, body);
            body.Should().Contain(ImportFailureCodes.PublishedLayerNotRefreshed);

            var reports = fixture.Services.GetRequiredService<IImportReportStore>();
            var listed = await reports.ListForDatasetAsync(
                new ImportReportDatasetQuery { Scope = new ImportReportScope { AllTenants = true }, Table = table },
                CancellationToken.None);
            var saved = listed.Should().ContainSingle().Subject;
            saved.Outcome.Should().Be(ImportReportOutcomes.SucceededWithIssues);
            saved.ErrorCode.Should().Be(ImportFailureCodes.PublishedLayerNotRefreshed);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task<IReadOnlyList<MaterializedFeatureRefreshResult>> DisconnectThenRefreshAsync(
        CancellationTokenSource disconnect, CancellationToken refreshToken)
    {
        if (!disconnect.IsCancellationRequested)
        {
            await disconnect.CancelAsync();
            await Task.Delay(AbortGrace, refreshToken);
        }

        return [];
    }

    private static async Task<RasterImportResult> DisconnectThenCommitAsync(CancellationTokenSource disconnect, CancellationToken requestToken)
    {
        if (!disconnect.IsCancellationRequested)
        {
            var aborted = Task.Delay(AbortGrace, requestToken);
            await disconnect.CancelAsync();
            await aborted.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        return RasterImportResult.CreateSuccess(
            rasterId: 42, layerId: 1, name: "idem-raster", format: SupportedRasterFormat.GeoTiff, srid: 4326,
            width: 1, height: 1, bandCount: 1, statisticsBands: 1, tilesGenerated: 0, duration: TimeSpan.Zero);
    }

    private static async Task<HttpResponseMessage> RetryUntilAnsweredAsync(Func<CancellationToken, Task<HttpResponseMessage>> post)
    {
        using var budget = new CancellationTokenSource(RetryBudget);
        while (true)
        {
            var response = await post(budget.Token);
            if (response.StatusCode != HttpStatusCode.Conflict)
            {
                return response;
            }

            response.Dispose();
            await Task.Delay(TimeSpan.FromMilliseconds(250), budget.Token);
        }
    }

    private static readonly JsonSerializerOptions JobJsonOptions = new(JsonSerializerDefaults.Web);

    private static async Task QueueAndWaitBackgroundAppendAsync(HttpClient client, (string Key, string Table) import)
    {
        using var form = Form("data.geojson", GeoJson(3), ("TableName", import.Table), ("LoadMode", "Append"), ("ForceBackground", "true"));
        using var queued = await new ImportClient(client, import.Key).PostAsync(Upload, form);
        var queuedBody = await queued.Content.ReadAsStringAsync();
        queued.StatusCode.Should().Be(HttpStatusCode.Accepted, queuedBody);
        using var accepted = JsonDocument.Parse(queuedBody);
        var jobId = accepted.RootElement.GetProperty("jobId").GetString()!;

        using var budget = new CancellationTokenSource(RetryBudget);
        while (true)
        {
            using var statusResponse = await client.GetAsync($"/api/v1/admin/import/jobs/{jobId}", budget.Token);
            var statusBody = await statusResponse.Content.ReadAsStringAsync(budget.Token);
            statusResponse.StatusCode.Should().Be(HttpStatusCode.OK, statusBody);
            var progress = JsonSerializer.Deserialize<ImportProgress>(statusBody, JobJsonOptions)!;
            if (progress.Status == ImportStatus.Completed)
            {
                return;
            }

            if (progress.Status is ImportStatus.Failed or ImportStatus.Cancelled)
            {
                throw new InvalidOperationException($"Background import job {jobId} ended with status {progress.Status}: {statusBody}");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), budget.Token);
        }
    }

    private static async Task<HttpResponseMessage> PostObjectAsync(
        HttpClient client, (string Key, string Table) import, CancellationToken cancellationToken)
    {
        using var content = new StringContent(
            $$"""{"connectionId":"{{ConnectionId}}","key":"data.geojson","tableName":"{{import.Table}}","loadMode":"Append"}""",
            Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, UploadObject) { Content = content };
        request.Headers.Add("Idempotency-Key", import.Key);
        return await client.SendAsync(request, cancellationToken);
    }

    private static IObjectStorageConnectionResolver StoredObjectResolver()
    {
        var resolver = Substitute.For<IObjectStorageConnectionResolver>();
        resolver.ResolveObjectAsync(ConnectionId, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new ObjectStorageResolution
            {
                Key = "data.geojson",
                Connection = new ObjectStorageConnection { Id = ConnectionId, Name = "Test", Bucket = "test-bucket", Region = "us-east-1" },
            });
        return resolver;
    }

    private sealed class GeoJsonObject(string geoJson) : IImportObjectStoreReader
    {
        private byte[] _bytes = Encoding.UTF8.GetBytes(geoJson);
        private int _version = 1;

        public void Replace(string content)
        {
            _bytes = Encoding.UTF8.GetBytes(content);
            _version++;
        }

        public Task<ImportObjectHead> HeadAsync(ImportObjectLocation location, CancellationToken cancellationToken)
            => Task.FromResult(new ImportObjectHead { SizeBytes = _bytes.Length, ETag = $"\"v{_version}\"", ContentType = "application/geo+json" });

        public Task<Stream> OpenReadAsync(ImportObjectLocation location, string etag, CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new MemoryStream(_bytes, writable: false));
    }

    // Reserves keys but loses every stored answer, as a server that stops right after its commit does.
    private sealed class ForgetfulStore : IIdempotencyReservationStore
    {
        public Task<byte[]?> FindReceiptAsync(string scopeKey, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);

        public Task<IdempotencyReservation?> TryReserveAsync(string scopeKey, TimeSpan reservationWindow, CancellationToken cancellationToken)
            => Task.FromResult<IdempotencyReservation?>(new IdempotencyReservation(scopeKey, "reserved"));

        public Task<bool> CompleteAsync(IdempotencyReceiptWrite write, TimeSpan receiptRetention, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task<bool> ExtendAsync(
            IdempotencyReservation reservation, TimeSpan reservationWindow, CancellationToken cancellationToken)
            => Task.FromResult(true);

        public Task ReleaseAsync(IdempotencyReservation reservation, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
