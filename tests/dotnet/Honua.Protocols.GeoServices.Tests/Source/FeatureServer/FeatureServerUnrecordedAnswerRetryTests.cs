// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Edit.Receipts;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerUnrecordedAnswerRetryTests : IAsyncLifetime
{
    private const int LayerId = WebAppFixture.TestLayerId;
    private const string ServicePath = "/rest/services/" + WebAppFixture.TestServiceId + "/FeatureServer";

    private readonly ForgetfulReservationStore _reservations = new();
    private readonly WebAppFixture _fixture;
    private readonly string _name = $"retry-{Guid.NewGuid():n}";

    public FeatureServerUnrecordedAnswerRetryTests()
        => _fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureServices(services => services.PostConfigure<LimitsOptions>(options => options.Edits.MaxFeaturesPerEdit = 2))
            .DecorateService<IIdempotencyReservationStore>(_ => _reservations);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        string[] capabilities = ["Query", "Create", "Update", "Delete", "Sync"];
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, capabilities);
        _fixture.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId, capabilities: capabilities);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_RetryAfterTheAnswerWasNotRecorded_ReturnsTheFirstAnswer()
    {
        var edits = Json(new { adds = new[] { Named(_name) } });

        var first = await PostAsync("0/applyEdits", edits);
        var retry = await PostAsync("0/applyEdits", edits);

        retry.Should().Be(first);
        (await CountAsync(0)).Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_RetryOfARequestThatChangedNothing_IsApplied()
    {
        var objectId = await InsertAsync(10);
        await ScalarAsync("DELETE FROM features WHERE layer_id = @layer AND objectid = @id", ("id", objectId));
        var edits = Json(new { updates = new[] { new { attributes = new Dictionary<string, object> { ["objectid"] = objectId, ["population"] = 11 } } } });

        var refused = await PostAsync("0/applyEdits", edits);
        await InsertAsync(10, objectId);
        await PostAsync("0/applyEdits", edits);

        refused.Should().NotContain("\"success\":true");
        (await PopulationAsync(objectId)).Should().Be(11);
    }

    [IntegrationTheory]
    [InlineData("true")]
    [InlineData("false")]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/applyEdits")]
    public async Task ServiceApplyEdits_RetryAfterTheAnswerWasNotRecorded_ReturnsTheFirstAnswer(string rollbackOnFailure)
    {
        var added = new { attributes = new { name = _name } };
        var edits = Json(new[] { new { id = 0, adds = new[] { added } }, new { id = 1, adds = new[] { added } } });
        var operation = $"applyEdits?rollbackOnFailure={rollbackOnFailure}";

        var first = await PostAsync(operation, edits);
        var retry = await PostAsync(operation, edits);

        retry.Should().Be(first);
        (await CountAsync(0)).Should().Be(1);
        (await CountAsync(1)).Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_RetryAfterTheAnswerWasNotRecorded_ReturnsTheFirstAnswer()
    {
        using var first = Form(("edits", JsonSerializer.Serialize(new[] { Named(_name) })));
        using var again = Form(("edits", JsonSerializer.Serialize(new[] { Named(_name) })));

        var firstAnswer = await PostAsync("0/append", first);
        var retryAnswer = await PostAsync("0/append", again);

        retryAnswer.Should().Be(firstAnswer);
        (await CountAsync(0)).Should().Be(1);
    }

    [IntegrationTheory]
    [InlineData(1)]
    [InlineData(3)]
    [Operation(Operations.Calculate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    public async Task Calculate_RetryAfterTheAnswerWasNotRecorded_AddsOnce(int rowCount)
    {
        var objectIds = new List<long>();
        for (var row = 0; row < rowCount; row++)
        {
            objectIds.Add(await InsertAsync(10));
        }

        FormUrlEncodedContent Increment() => Form(
            ("where", $"name = '{_name}'"),
            ("calcExpression", """[{"field":"population","sqlExpression":"population + 1"}]"""));

        var first = await PostAsync("0/calculate", Increment());
        var retry = await PostAsync("0/calculate", Increment());

        first.Should().Contain($"\"updatedFeatureCount\":{rowCount}");
        retry.Should().Be(first);
        foreach (var objectId in objectIds)
        {
            (await PopulationAsync(objectId)).Should().Be(11);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_RetryAfterTheAnswerWasNotRecorded_KeepsRowsAddedSince()
    {
        await InsertAsync(10);
        var first = await PostAsync("0/deleteFeatures", Form(("where", $"name = '{_name}'")));
        await InsertAsync(20);

        var retry = await PostAsync("0/deleteFeatures", Form(("where", $"name = '{_name}'")));

        retry.Should().Be(first);
        (await CountAsync(0)).Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_RetryAfterTheUploadWasNotRecorded_AppliesItOnce()
    {
        var created = await PostAsync("createReplica", Json(new { replicaName = _name, layers = "0", syncModel = "perReplica", f = "json" }));
        using var replica = JsonDocument.Parse(created);
        var upload = new
        {
            replicaID = replica.RootElement.GetProperty("replicaID").GetString(),
            syncDirection = "upload",
            edits = JsonSerializer.Serialize(new[] { new { id = 0, adds = new[] { Named(_name) } } }),
            f = "json"
        };

        await PostAsync("synchronizeReplica", Json(upload));
        _reservations.RecordsAnswers = true;
        var retry = await PostAsync("synchronizeReplica", Json(upload));

        retry.Should().Contain("\"appliedAdds\":1");
        (await CountAsync(0)).Should().Be(1);
    }

    private static object Named(string name)
        => new { attributes = new { name }, geometry = new { x = -122.4194, y = 37.7749, spatialReference = new { wkid = 4326 } } };

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static FormUrlEncodedContent Form(params (string Name, string Value)[] fields)
        => new(fields.Append(("f", "json")).Select(field => KeyValuePair.Create(field.Item1, field.Item2)));

    private async Task<string> PostAsync(string operation, HttpContent content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ServicePath}/{operation}")
        {
            Content = new ByteArrayContent(await content.ReadAsByteArrayAsync())
        };
        request.Content.Headers.ContentType = content.Headers.ContentType;
        request.Headers.Add("Idempotency-Key", _name);
        using var response = await _fixture.Client.SendAsync(request);
        return await response.Content.ReadAsStringAsync();
    }

    private Task<long> CountAsync(int layerId) => _fixture.CountStoredFeaturesByNameAsync(layerId, _name);

    private Task<long> InsertAsync(int population) => InsertAsync(population, DBNull.Value);

    private async Task<long> InsertAsync(int population, object objectId)
        => Convert.ToInt64(await ScalarAsync(
            """
            INSERT INTO features (layer_id, objectid, geometry, attributes)
            VALUES (@layer, COALESCE(@id::bigint, nextval(pg_get_serial_sequence('features', 'objectid'))), NULL,
                    jsonb_build_object('name', @name::text, 'population', @population::int))
            RETURNING objectid
            """,
            ("id", objectId), ("name", _name), ("population", population)), CultureInfo.InvariantCulture);

    private async Task<int> PopulationAsync(long objectId)
        => int.Parse((string)(await ScalarAsync(
            "SELECT attributes->>'population' FROM features WHERE layer_id = @layer AND objectid = @id", ("id", objectId)))!, CultureInfo.InvariantCulture);

    private async Task<object?> ScalarAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("layer", LayerId);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return await command.ExecuteScalarAsync();
    }
}
