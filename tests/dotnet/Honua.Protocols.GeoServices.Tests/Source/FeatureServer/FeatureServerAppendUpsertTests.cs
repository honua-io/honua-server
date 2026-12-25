// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Npgsql;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerAppendUpsertTests : IAsyncLifetime
{
    private static readonly string AppendPath =
        $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/append";

    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Create", "Update", "Delete"]);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertWithANewKeyTwiceInOneBatch_IsRefusedNamingTheKeyAndAddsNothing()
    {
        const string key = "upsert-repeat-new";
        var body = await PostUpsertAsync(
            WithPoint(key),
            WithPoint(key));

        using (var errorDoc = JsonDocument.Parse(body))
        {
            errorDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
        }
        body.Should().Contain(key, "the refusal names the repeated key");
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, key)).Should().Be(0);

        var okBody = await PostUpsertAsync(WithPoint(key));
        using (var okDoc = JsonDocument.Parse(okBody))
        {
            okDoc.RootElement.TryGetProperty("error", out _).Should().BeFalse(okBody);
        }
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, key))
            .Should().Be(1, "a later upsert of the key adds exactly one feature");
    }

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertAgainstALayerHoldingTheKeyTwice_IsRefusedNamingTheKey()
    {
        const string key = "upsert-stored-duplicate";
        await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, key);
        await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, key);

        var body = await PostUpsertAsync(WithPoint(key));

        using (var errorDoc = JsonDocument.Parse(body))
        {
            errorDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
        }
        body.Should().Contain("more than one feature").And.Contain(key);
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, key)).Should().Be(2);
    }

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertOnAFloatField_UpdatesTheEqualKeyAndAddsTheNeighbouringOne()
    {
        await AddGaugeFieldAsync();
        await InsertGaugeAsync("tenth", "0.1");
        await InsertGaugeAsync("large", "16777216");

        AssertApplied(await PostUpsertOnAsync("gauge", WithGauge("tenth-renamed", 0.1), WithGauge("large-next", 16777217)));

        (await CountStoredAsync("tenth")).Should().Be(0);
        (await CountStoredAsync("tenth-renamed")).Should().Be(1);
        (await CountStoredAsync("large")).Should().Be(1, "16777217 is another stored key, although both round to one single");
        (await CountStoredAsync("large-next")).Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertOnALayerPublishedFromASourceTable_IsRefusedBeforeAnyKeyLookup()
    {
        await AddGaugeFieldAsync();
        // A lookup would report the repeated key instead of the refusal.
        await InsertGaugeAsync("source-stored", "0.1");
        await InsertGaugeAsync("source-stored", "0.1");
        BindTestLayerToASourceConnection();

        var body = await PostUpsertOnAsync("gauge", WithGauge("source-renamed", 0.1));

        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(405, body);
        (await CountStoredAsync("source-stored")).Should().Be(2);
        (await CountStoredAsync("source-renamed")).Should().Be(0);
    }

    [IntegrationTheory]
    [InlineData("true")]
    [InlineData("false")]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_TwoUpsertsOfOneNewKeyAtOnce_AddItOnceAndUpdateIt(string rollbackOnFailure)
    {
        var key = "upsert-race-" + rollbackOnFailure;

        await using (var heldInserts = await HeldTransaction.HoldInsertsAsync(_fixture, "features"))
        {
            var appends = Enumerable.Range(0, 2)
                .Select(_ => PostUpsertAsync(new UpsertOptions("name", rollbackOnFailure), WithPoint(key)))
                .ToArray();
            await heldInserts.ReleaseOnceBothWaitAsync();

            foreach (var body in await Task.WhenAll(appends))
            {
                AssertApplied(body);
            }
        }

        (await CountStoredAsync(key)).Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertWhileAnotherServerAddsTheKey_WaitsForItAndUpdatesThatRow()
    {
        const string key = "upsert-other-server";
        var upsertLock = await ReadUpsertLockAsync();
        await using var otherServer = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var otherUpsert = await otherServer.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", otherServer, otherUpsert))
        {
            command.Parameters.AddWithValue(upsertLock);
            await command.ExecuteNonQueryAsync();
        }

        var append = PostUpsertAsync(WithPoint(key));
        await append.Awaiting(static task => task.WaitAsync(TimeSpan.FromSeconds(2)))
            .Should().ThrowAsync<TimeoutException>("the other server has not finished");
        await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, key);
        await otherUpsert.CommitAsync();

        AssertApplied(await append);
        (await CountStoredAsync(key)).Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertOfARowRenamedMeanwhile_KeepsTheNewName()
    {
        var objectId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "upsert-old-name");

        await using (var rename = await HeldTransaction.BeginAsync(
            _fixture,
            "UPDATE features SET attributes = attributes || jsonb_build_object('name', 'upsert-new-name') WHERE objectid = $1",
            objectId))
        {
            var append = PostUpsertAsync(WithPoint("upsert-old-name"), WithPoint("upsert-beside-rename"));
            await rename.CommitOnceARequestWaitsAsync();
            AssertApplied(await append);
        }

        (await _fixture.ReadStoredFeatureNameAsync(WebAppFixture.TestLayerId, objectId)).Should().Be("upsert-new-name");
        (await CountStoredAsync("upsert-old-name")).Should().Be(1, "no row had this key any more, so it was added");
        (await CountStoredAsync("upsert-beside-rename")).Should().Be(1);
    }

    private async Task<long> ReadUpsertLockAsync()
    {
        await using var heldInserts = await HeldTransaction.HoldInsertsAsync(_fixture, "features");
        var append = PostUpsertAsync(WithPoint("upsert-lock-probe"));
        var upsertLock = await heldInserts.ReadAdvisoryLockOfTheWaiterAsync();
        await heldInserts.ReleaseOnceBothWaitAsync();
        AssertApplied(await append);
        return upsertLock;
    }

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_ManyUpsertsOfTheSameNewKeysAtOnce_AddEachKeyOnce()
    {
        string[] keys = ["upsert-many-a", "upsert-many-b", "upsert-many-c"];

        var bodies = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(_ => PostUpsertAsync([.. keys.Select(WithPoint)])));

        foreach (var body in bodies)
        {
            AssertApplied(body);
        }
        foreach (var key in keys)
        {
            (await CountStoredAsync(key)).Should().Be(1, key);
        }
    }

    private static void AssertApplied(string body)
    {
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
        document.RootElement.GetProperty("numFeaturesFailed").GetInt32().Should().Be(0, body);
    }

    private Task AddGaugeFieldAsync()
        => _fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, static resource => resource with
        {
            SchemaFields = [.. resource.SchemaFields, new MetadataV2Field { Name = "gauge", Type = MetadataV2FieldType.Float, Nullable = true }]
        });

    private async Task InsertGaugeAsync(string name, string gauge)
    {
        var objectId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, name);
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE features SET attributes = attributes || jsonb_build_object('gauge', @gauge::numeric) WHERE objectid = @objectId";
        command.Parameters.AddWithValue("gauge", gauge);
        command.Parameters.AddWithValue("objectId", objectId);
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private Task<long> CountStoredAsync(string name)
        => _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, name);

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/append")]
    public async Task ServiceAppend_NamedLayer_StoresTheFeatureOnce()
    {
        const string name = "service-append";
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["layerId"] = $"{WebAppFixture.TestLayerId}",
            ["edits"] = JsonSerializer.Serialize(new[] { WithPoint(name) }),
            ["f"] = "json",
        });

        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/append", form);

        var answer = await response.ReadGeoServicesSuccessAsync();
        answer.GetProperty("numFeaturesAppended").GetInt32().Should().Be(1);
        answer.GetProperty("numFeaturesFailed").GetInt32().Should().Be(0);
        (await CountStoredAsync(name)).Should().Be(1);
    }

    private void BindTestLayerToASourceConnection()
    {
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var resourceId = snapshot.Graph.Publications.First(static publication => publication.LayerIndex == WebAppFixture.TestLayerId).ResourceId;
        var provider = (TestMetadataV2GraphProvider)_fixture.GetService<IMetadataV2GraphProvider>();
        provider.SetGraph(snapshot.Graph with
        {
            Revision = snapshot.Graph.Revision + 1,
            StorageBindings = [.. snapshot.Graph.StorageBindings.Select(binding =>
                binding.ResourceId == resourceId ? binding with { ConnectionId = "source-connection" } : binding)]
        }, schema: _fixture.CurrentSchema);
    }

    private static object WithGauge(string name, double gauge)
        => new { attributes = new Dictionary<string, object?> { ["name"] = name, ["gauge"] = gauge }, geometry = new { x = -157.8, y = 21.3 } };

    private static object WithPoint(string name)
        => new { attributes = new Dictionary<string, object?> { ["name"] = name }, geometry = new { x = -157.8, y = 21.3 } };

    private Task<string> PostUpsertAsync(params object[] features) => PostUpsertOnAsync("name", features);

    private Task<string> PostUpsertOnAsync(string matchingField, params object[] features)
        => PostUpsertAsync(new UpsertOptions(matchingField, "false"), features);

    private sealed record UpsertOptions(string MatchingField, string RollbackOnFailure);

    private async Task<string> PostUpsertAsync(UpsertOptions options, params object[] features)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["edits"] = JsonSerializer.Serialize(features),
            ["upsert"] = "true",
            ["upsertMatchingField"] = options.MatchingField,
            ["rollbackOnFailure"] = options.RollbackOnFailure,
            ["f"] = "json",
        });
        using var response = await _fixture.Client.PostAsync(AppendPath, form);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }
}
