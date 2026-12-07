// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerDeleteFeaturesBatchTests : IAsyncLifetime
{
    private const int MatchingFeatures = 5;

    private readonly ThirdBatchFailureSwitch _thirdBatchFailure = new();
    private readonly WebAppFixture _fixture;

    public FeatureServerDeleteFeaturesBatchTests()
    {
        _fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureServices(services => services.PostConfigure<LimitsOptions>(options =>
                options.Edits.MaxFeaturesPerEdit = 2))
            .DecorateService<IFeatureWriter>(inner => new SwitchableFailureWriter(inner, _thirdBatchFailure));
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(
            WebAppFixture.TestServiceId,
            ["Create", "Update", "Delete"]);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_WhereMatchesMoreThanOneEditBatch_DeletesEveryMatch()
    {
        var ids = await InsertFeaturesAsync(MatchingFeatures);

        using var response = await PostDeleteByWhereAsync(ids);

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue(body);
        var deleteResults = document.RootElement.GetProperty("deleteResults").EnumerateArray().ToArray();
        deleteResults.Should().HaveCount(MatchingFeatures);
        deleteResults.Should().OnlyContain(result => result.GetProperty("success").GetBoolean());
        (await CountFeaturesAsync(ids)).Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_LastBatchFails_LeavesEveryMatchInPlace()
    {
        var ids = await InsertFeaturesAsync(MatchingFeatures);
        _thirdBatchFailure.Armed = true;

        using var response = await PostDeleteByWhereAsync(ids);

        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        var reportedSuccess = document.RootElement.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True;
        reportedSuccess.Should().BeFalse(body);
        (await CountFeaturesAsync(ids)).Should().Be(MatchingFeatures);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_BatchedWhereWithIdempotencyKey_RefusesAndDeletesNothing()
    {
        var ids = await InsertFeaturesAsync(MatchingFeatures);

        using var response = await PostDeleteByWhereAsync(ids, idempotencyKey: "batched-delete");

        (await response.Content.ReadAsStringAsync()).Should().Contain("Idempotency-Key is not supported");
        (await CountFeaturesAsync(ids)).Should().Be(MatchingFeatures);
    }

    private async Task<HttpResponseMessage> PostDeleteByWhereAsync(IReadOnlyList<long> ids, string? idempotencyKey = null)
    {
        using var form = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("where", $"objectid IN ({string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)))})"),
            new KeyValuePair<string, string>("f", "json"),
        });
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/deleteFeatures")
        {
            Content = form,
        };
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return await _fixture.Client.SendAsync(request);
    }

    private async Task<long[]> InsertFeaturesAsync(int count)
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            SELECT @layerId, NULL, jsonb_build_object('name', 'delete-batch-' || n)
            FROM generate_series(1, @count) AS n
            RETURNING objectid;
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("count", count);
        var ids = new List<long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }

        return [.. ids];
    }

    private async Task<long> CountFeaturesAsync(long[] ids)
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM features WHERE layer_id = @layerId AND objectid = ANY(@ids)";
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("ids", ids);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private sealed class ThirdBatchFailureSwitch
    {
        public volatile bool Armed;
    }

    private sealed class SwitchableFailureWriter(IFeatureWriter inner, ThirdBatchFailureSwitch failure) : IFeatureWriter
    {
        public async Task<IFeatureWriterTransaction> BeginTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var transaction = await inner.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false);
            if (!failure.Armed)
            {
                return transaction;
            }

            return new ThirdBatchFailingTransaction(transaction);
        }

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => inner.CreateAsync(layerId, feature, cancellationToken);

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => inner.UpdateAsync(layerId, feature, cancellationToken);

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => inner.DeleteAsync(layerId, featureId, cancellationToken);

        public Task<FeatureEditResult> ApplyEditsAsync(
            int layerId,
            FeatureEditBatch editBatch,
            CancellationToken cancellationToken = default)
            => inner.ApplyEditsAsync(layerId, editBatch, cancellationToken);
    }

    private sealed class ThirdBatchFailingTransaction(IFeatureWriterTransaction inner) : IFeatureWriterTransaction
    {
        private int _applies;

        public Task<FeatureEditResult> ApplyEditsAsync(
            int layerId,
            FeatureEditBatch editBatch,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _applies) == 3)
            {
                throw new InvalidOperationException("Injected delete batch failure.");
            }

            return inner.ApplyEditsAsync(layerId, editBatch, cancellationToken);
        }

        public Task<FeatureWriterTransactionCommitOutcome> CommitAsync(CancellationToken cancellationToken = default)
            => inner.CommitAsync(cancellationToken);

        public Task RollbackAsync(CancellationToken cancellationToken = default)
            => inner.RollbackAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
