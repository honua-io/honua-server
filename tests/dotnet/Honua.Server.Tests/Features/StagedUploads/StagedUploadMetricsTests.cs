// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using FluentAssertions;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Infrastructure.StagedUploads;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using static Honua.Server.Tests.Features.StagedUploads.UploadSessionClient;

namespace Honua.Server.Tests.Features.StagedUploads;

// Reads the metrics from the exporter's page after real uploads. The meter is shared by the test process, so
// counters are compared with their value before the upload. No other upload test runs beside this collection.
[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class StagedUploadMetricsTests : IAsyncLifetime
{
    private static readonly byte[] _content = "abcdefgh"u8.ToArray();
    private readonly StorageOutage _outage = new();
    private readonly WebAppFixture _fixture;

    public StagedUploadMetricsTests() => _fixture = new WebAppFixture()
        .UsePrivateDatabase()
        .DecorateService<IStagedContentStore>(store => new InterruptibleDeletes(store, _outage))
        .OverrideConfiguration(new Dictionary<string, string?>
        {
            ["StagedUploads:PartBytes"] = "4",
            ["StagedUploads:MaxFileBytes"] = "8",
            ["StagedUploads:MaxStagedBytes"] = "16",
        });

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /metrics")]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Exporter_AfterAnUploadARetryAndARefusal_ReportsEach()
    {
        using var client = new UploadSessionClient(_fixture.CreateAdminClient());
        var before = await ScrapeAsync();
        var id = (await client.CreateSessionAsync(_content)).SessionId;
        using var cutOff = new ByteArrayContent(_content[..3]) { Headers = { ContentLength = 4 } };
        await ShouldFailAsync(await client.PutPartAsync(id, 1, cutOff, new byte[32]), HttpStatusCode.UnprocessableEntity, "upload.size_mismatch");
        await ShouldSucceedAsync(await client.PutPartAsync(id, 1, _content[..4]));
        await ShouldSucceedAsync(await client.PutPartAsync(id, 1, _content[..4]));
        await ShouldSucceedAsync(await client.PutPartAsync(id, 2, _content[4..]));
        await client.CompleteSessionAsync(id);
        await client.CreateSessionAsync(_content);
        await ShouldFailAsync(await client.CreateAsync(Describe(_content), "refused"), HttpStatusCode.InsufficientStorage, "upload.staged_bytes_limit");

        await EventuallyAsync(after =>
            after.Increase(before, "honua_staged_upload_accepted_bytes_total") == 8
            && after.Increase(before, "honua_staged_upload_retried_bytes_total") == 3 + 4
            && after.Increase(before, "honua_staged_upload_completion_duration_ms_count", "outcome=\"published\"") == 1
            && after.Value("honua_staged_upload_completion_duration_ms_bucket", "outcome=\"published\"", "le=\"1800000\"") >= 1
            && after.Increase(before, "honua_staged_upload_limit_rejections_total", "limit=\"staged_bytes\"") == 1);
    }

    [IntegrationTest]
    [Endpoint("GET /metrics")]
    [Endpoint("DELETE /api/v1/admin/upload-sessions/{sessionId}")]
    public async Task Exporter_WhileStorageRefusesDeletes_ReportsTheOrphanUntilItIsRemoved()
    {
        using var client = new UploadSessionClient(_fixture.CreateAdminClient());
        var before = await ScrapeAsync();
        _outage.IsActive = true;
        var id = (await client.CreateSessionAsync(_content)).SessionId;
        await ShouldSucceedAsync(await client.PutPartAsync(id, 1, _content[..4]));
        await ShouldSucceedAsync(await client.AbortAsync(id));

        await EventuallyAsync(during =>
            during.Value("honua_staged_upload_oldest_orphan_age_seconds") > 0
            && during.Increase(before, "honua_staged_upload_cleanups_total", "kind=\"closed_session\"", "outcome=\"failed\"") >= 1);

        _outage.IsActive = false;
        await EventuallyAsync(after =>
            after.Value("honua_staged_upload_oldest_orphan_age_seconds") == 0
            && after.Increase(before, "honua_staged_upload_cleanups_total", "kind=\"closed_session\"", "outcome=\"removed\"") >= 1);
    }

    [IntegrationTest]
    [Endpoint("GET /metrics")]
    public async Task Exporter_AfterTheOrphanAgeBecomesUnknown_StopsReportingIt()
    {
        const string series = "honua_staged_upload_oldest_orphan_age_seconds";
        await EventuallyAsync(page => page.Value(series) is not null);

        await EventuallyAsync(ForgetOrphanAge, page => page.Value(series) is null);

        static Task ForgetOrphanAge()
        {
            StagedUploadMetrics.ReportOldestOrphanAge(null);
            return Task.CompletedTask;
        }
    }

    private Task EventuallyAsync(Func<Exposition, bool> isReported)
        => EventuallyAsync(() => _fixture.GetService<StagedUploadMaintenance>().RunOnceAsync(), isReported);

    // The exporter caches its page briefly, and a sweep of another host in this process can report in between.
    private async Task EventuallyAsync(Func<Task> act, Func<Exposition, bool> isReported)
    {
        var page = Exposition.Empty;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            await act();
            page = await ScrapeAsync();
            if (isReported(page))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }

        Assert.Fail($"The exporter never reported the expected values:\n{page}");
    }

    private async Task<Exposition> ScrapeAsync()
    {
        using var client = _fixture.CreateAdminClient();
        using var response = await client.GetAsync("/metrics");
        await ShouldSucceedAsync(response);
        return new Exposition(await response.Content.ReadAsStringAsync());
    }

    private sealed class Exposition(string text)
    {
        private readonly string[] _samples =
            [.. text.Split('\n').Where(line => line.StartsWith("honua_staged_upload_", StringComparison.Ordinal))];

        public static Exposition Empty { get; } = new(string.Empty);

        public decimal Increase(Exposition before, string series, params string[] labels)
            => (Value(series, labels) ?? 0) - (before.Value(series, labels) ?? 0);

        public decimal? Value(string series, params string[] labels)
        {
            var values = _samples
                .Where(sample => sample.StartsWith(series + "{", StringComparison.Ordinal) || sample.StartsWith(series + " ", StringComparison.Ordinal))
                .Where(sample => labels.All(label => sample.Contains(label, StringComparison.Ordinal)))
                .Select(ParseValue)
                .ToList();
            return values.Count == 0 ? null : values.Sum();
        }

        public override string ToString() => string.Join('\n', _samples);

        private static decimal ParseValue(string sample)
        {
            var afterLabels = sample[(sample.LastIndexOf('}') + 1)..];
            var fields = afterLabels.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return decimal.Parse(fields[sample.Contains('}') ? 0 : 1], NumberStyles.Float, CultureInfo.InvariantCulture);
        }
    }
}
