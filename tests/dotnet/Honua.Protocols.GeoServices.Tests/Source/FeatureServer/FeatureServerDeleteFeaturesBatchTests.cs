// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Globalization;
using System.Net;
using System.Text;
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
    private readonly WriteInterceptionHook _beforeWrite = new();
    private readonly WebAppFixture _fixture;

    public FeatureServerDeleteFeaturesBatchTests()
    {
        _fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureServices(services => services.PostConfigure<LimitsOptions>(options =>
                options.Edits.MaxFeaturesPerEdit = 2))
            .DecorateService<IFeatureWriter>(inner => new SwitchableFailureWriter(inner, _thirdBatchFailure, _beforeWrite));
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

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_FormBodyWithUnknownParameter_Returns400AndDeletesNothing()
    {
        var ids = await InsertFeaturesAsync(2);
        using var form = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("where", $"objectid IN ({string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)))})"),
            new KeyValuePair<string, string>("time", "1700000000000"),
            new KeyValuePair<string, string>("f", "json"),
        });

        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/deleteFeatures",
            form);

        await response.AssertGeoServicesErrorAsync(400);
        (await CountFeaturesAsync(ids)).Should().Be(2);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_JsonBodyWithUnknownParameter_Returns400AndDeletesNothing()
    {
        var ids = await InsertFeaturesAsync(2);
        var payload = $$"""
            {
              "where": "objectid IN ({{string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)))}})",
              "time": "1700000000000",
              "f": "json"
            }
            """;

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/deleteFeatures",
            content);

        await response.AssertGeoServicesErrorAsync(400);
        (await CountFeaturesAsync(ids)).Should().Be(2);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_RowMutatedOutOfWhereBeforeSingleBatchDelete_PreservesMutatedRow()
    {
        var expiredCategory = $"expired-{Guid.NewGuid():N}";
        var ids = await InsertCategorizedFeaturesAsync(2, expiredCategory);
        var mutatedId = ids[0];
        var remainingId = ids[1];
        _beforeWrite.ArmOnce(ct => UpdateFeatureAttributeAsync(mutatedId, ("category", "active"), ct));

        using var response = await PostDeleteByWhereClauseAsync($"category = '{expiredCategory}'");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue(body);
        var deletedIds = document.RootElement.GetProperty("deleteResults")
            .EnumerateArray()
            .Select(item => item.GetProperty("objectId").GetInt64())
            .ToArray();
        deletedIds.Should().Equal(remainingId);
        (await CountFeaturesAsync([mutatedId])).Should().Be(1);
        (await CountFeaturesAsync([remainingId])).Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_RowMutatedOutOfWhereBeforeBatchedDelete_PreservesMutatedRow()
    {
        var expiredCategory = $"expired-batch-{Guid.NewGuid():N}";
        var ids = await InsertCategorizedFeaturesAsync(3, expiredCategory);
        var mutatedId = ids[2];
        var expectedDeleted = new[] { ids[0], ids[1] };
        _beforeWrite.ArmOnce(ct => UpdateFeatureAttributeAsync(mutatedId, ("category", "active"), ct));

        using var response = await PostDeleteByWhereClauseAsync($"category = '{expiredCategory}'");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue(body);
        var deletedIds = document.RootElement.GetProperty("deleteResults")
            .EnumerateArray()
            .Select(item => item.GetProperty("objectId").GetInt64())
            .ToArray();
        deletedIds.Should().BeEquivalentTo(expectedDeleted);
        (await CountFeaturesAsync([mutatedId])).Should().Be(1);
        (await CountFeaturesAsync(expectedDeleted)).Should().Be(0);
    }

    [IntegrationTheory]
    [InlineData("\"objectids\": [<first>]", 1)]
    [InlineData("\"Geometry\": {\"xmin\":0,\"ymin\":0,\"xmax\":1,\"ymax\":1}, \"geometryType\": \"esriGeometryEnvelope\"", 2)]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_JsonBodyWithMiscasedNarrowingKey_KeepsRowsOutsideTheSelection(string narrowing, int expectedRemaining)
    {
        var category = $"miscased-{Guid.NewGuid():N}";
        var ids = await InsertCategorizedFeaturesAsync(2, category);
        var member = narrowing.Replace("<first>", ids[0].ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        using var response = await PostDeleteJsonAsync($$"""{ "where": "category = '{{category}}'", {{member}}, "f": "json" }""");

        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue(body);
        (await CountFeaturesAsync(ids)).Should().Be(expectedRemaining);
        (await CountFeaturesAsync([ids[1]])).Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_JsonBodyRepeatingAParameterInAnotherCase_Returns400AndDeletesNothing()
    {
        var ids = await InsertFeaturesAsync(2);

        using var response = await PostDeleteJsonAsync($$"""{ "objectIds": [{{ids[0]}}], "objectids": [{{ids[1]}}], "f": "json" }""");

        await response.AssertGeoServicesErrorAsync(400);
        (await CountFeaturesAsync(ids)).Should().Be(2);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_MatchingRowChangesOnEveryAttempt_Returns409AndDeletesNothing()
    {
        var category = $"contended-{Guid.NewGuid():N}";
        var ids = await InsertCategorizedFeaturesAsync(1, category);
        _beforeWrite.ArmEveryTime(ct => UpdateFeatureAttributeAsync(ids[0], ("name", Guid.NewGuid().ToString("N")), ct));

        using var response = await PostDeleteByWhereClauseAsync($"category = '{category}'");

        await response.AssertGeoServicesErrorAsync(409);
        (await CountFeaturesAsync(ids)).Should().Be(1);
    }

    private async Task<HttpResponseMessage> PostDeleteJsonAsync(string payload)
    {
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        return await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/deleteFeatures",
            content);
    }

    private async Task<HttpResponseMessage> PostDeleteByWhereAsync(IReadOnlyList<long> ids, string? idempotencyKey = null)
        => await PostDeleteByWhereClauseAsync(
            $"objectid IN ({string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture)))})",
            idempotencyKey);

    private async Task<HttpResponseMessage> PostDeleteByWhereClauseAsync(string where, string? idempotencyKey = null)
    {
        using var form = new FormUrlEncodedContent(new[]
        {
            new KeyValuePair<string, string>("where", where),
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

    private async Task<long[]> InsertCategorizedFeaturesAsync(int count, string category)
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            SELECT @layerId, NULL, jsonb_build_object('name', 'delete-race-' || n, 'category', @category)
            FROM generate_series(1, @count) AS n
            RETURNING objectid;
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("count", count);
        command.Parameters.AddWithValue("category", category);
        var ids = new List<long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }

        return [.. ids];
    }

    private async Task UpdateFeatureAttributeAsync(long objectId, (string Name, string Value) attribute, CancellationToken cancellationToken)
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE features
            SET attributes = jsonb_set(attributes, ARRAY[@name], to_jsonb(@value::text)),
                updated_at = NOW()
            WHERE layer_id = @layerId AND objectid = @objectId;
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("objectId", objectId);
        command.Parameters.AddWithValue("name", attribute.Name);
        command.Parameters.AddWithValue("value", attribute.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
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

    private sealed class WriteInterceptionHook
    {
        private Func<CancellationToken, Task>? _callback;
        private Func<CancellationToken, Task>? _repeatingCallback;

        public void ArmOnce(Func<CancellationToken, Task> callback)
            => Interlocked.Exchange(ref _callback, callback);

        public void ArmEveryTime(Func<CancellationToken, Task> callback)
            => Volatile.Write(ref _repeatingCallback, callback);

        public Task RunIfArmedAsync(CancellationToken cancellationToken)
            => (Interlocked.Exchange(ref _callback, null) ?? Volatile.Read(ref _repeatingCallback))?.Invoke(cancellationToken)
                ?? Task.CompletedTask;
    }

    private sealed class SwitchableFailureWriter(
        IFeatureWriter inner,
        ThirdBatchFailureSwitch failure,
        WriteInterceptionHook beforeWrite) : IFeatureWriter
    {
        public async Task<IFeatureWriterTransaction> BeginTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            await beforeWrite.RunIfArmedAsync(cancellationToken).ConfigureAwait(false);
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

        public async Task<FeatureEditResult> ApplyEditsAsync(
            int layerId,
            FeatureEditBatch editBatch,
            CancellationToken cancellationToken = default)
        {
            await beforeWrite.RunIfArmedAsync(cancellationToken).ConfigureAwait(false);
            return await inner.ApplyEditsAsync(layerId, editBatch, cancellationToken).ConfigureAwait(false);
        }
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
