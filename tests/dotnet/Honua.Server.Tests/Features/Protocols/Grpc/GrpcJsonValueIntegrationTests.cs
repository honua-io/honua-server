// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Nodes;
using FluentAssertions;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

// A JSON field read over gRPC and written back unchanged stores the same jsonb value in PostGIS.
[Collection("Database")]
[Protocol(TestProtocols.Grpc)]
public sealed class GrpcJsonValueIntegrationTests : IAsyncLifetime
{
    private const string JsonField = "doc";

    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Community);
    private GrpcChannel? _channel;
    private Proto.FeatureService.FeatureServiceClient? _client;
    private readonly Metadata _headers = [];

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await _fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with
        {
            SchemaFields = [.. resource.SchemaFields, new MetadataV2Field { Name = JsonField, Type = MetadataV2FieldType.Json, Nullable = true }],
        });
        _channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, _fixture.CreateHandler()),
        });
        _client = new Proto.FeatureService.FeatureServiceClient(_channel);
        _headers.Add("X-Honua-Test-Schema", _fixture.CurrentSchema!);
    }

    public async Task DisposeAsync()
    {
        _channel?.Dispose();
        await _fixture.DisposeAsync();
    }

    [IntegrationTheory]
    [InlineData("{\"a\": 1, \"b\": [true, null]}")]
    [InlineData("[1, \"x\"]")]
    [InlineData("\"plain\"")]
    [InlineData("\"[]\"")]
    [InlineData("1.10")]
    [InlineData("12345678901234567890.5")]
    [InlineData("false")]
    [InlineData("null")]
    [Operation(Operations.ApplyEdits, Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/ApplyEdits")]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/ApplyEdits")]
    public async Task JsonValue_ReadAndWrittenBackUnchanged_IsStoredIdentically(string json)
    {
        var objectId = await AddAsync(new Proto.AttributeValue { JsonValue = json });
        var read = await ReadAsync(objectId);
        JsonNode.DeepEquals(JsonNode.Parse(JsonText(read)), JsonNode.Parse(json)).Should().BeTrue($"read {read}");
        var stored = await StoredTextAsync(objectId);

        await UpdateAsync(objectId, read);

        (await ReadAsync(objectId)).Should().Be(read);
        (await StoredEqualsAsync(objectId, stored)).Should().BeTrue($"stored {stored}");
        (await StoredTextAsync(objectId)).Should().Be(stored);
    }

    private static string JsonText(Proto.AttributeValue value)
        => value.ValueCase == Proto.AttributeValue.ValueOneofCase.NullValue ? "null" : value.JsonValue;

    private async Task<long> AddAsync(Proto.AttributeValue doc)
    {
        var request = new Proto.ApplyEditsRequest { ServiceId = WebAppFixture.TestServiceId, LayerId = WebAppFixture.TestLayerId, RollbackOnFailure = true };
        request.Adds.Add(new Proto.Feature
        {
            Attributes = { ["name"] = new Proto.AttributeValue { StringValue = "gRPC JSON value" }, [JsonField] = doc },
            Geometry = new Proto.Geometry { Point = new Proto.PointGeometry { X = -157.85, Y = 21.30 } },
        });
        var response = await _client!.ApplyEditsAsync(request, _headers);
        return response.AddResults.Should().ContainSingle(static result => result.Success).Subject.ObjectId;
    }

    private async Task UpdateAsync(long objectId, Proto.AttributeValue doc)
    {
        var request = new Proto.ApplyEditsRequest { ServiceId = WebAppFixture.TestServiceId, LayerId = WebAppFixture.TestLayerId, RollbackOnFailure = true };
        request.Updates.Add(new Proto.Feature { Id = objectId, Attributes = { [JsonField] = doc } });
        (await _client!.ApplyEditsAsync(request, _headers)).UpdateResults.Should().ContainSingle().Which.Success.Should().BeTrue();
    }

    private async Task<Proto.AttributeValue> ReadAsync(long objectId)
    {
        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = WebAppFixture.TestServiceId,
            LayerId = WebAppFixture.TestLayerId,
            OutFields = { JsonField },
            ReturnGeometry = false,
        };
        request.ObjectIds.Add(objectId);
        var feature = (await _client!.QueryFeaturesAsync(request, _headers)).Features.Should().ContainSingle().Subject;
        return feature.Attributes.TryGetValue(JsonField, out var value) ? value : new Proto.AttributeValue { NullValue = Proto.NullValue.NullValue };
    }

    private async Task<bool> StoredEqualsAsync(long objectId, string? stored)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT (attributes->'doc') IS NOT DISTINCT FROM @stored::jsonb FROM features WHERE layer_id = @layerId AND objectid = @objectId";
        command.Parameters.AddWithValue("stored", (object?)stored ?? DBNull.Value);
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("objectId", objectId);
        return await command.ExecuteScalarAsync() is true;
    }

    private async Task<string?> StoredTextAsync(long objectId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT (attributes->'doc')::text FROM features WHERE layer_id = @layerId AND objectid = @objectId";
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("objectId", objectId);
        return await command.ExecuteScalarAsync() as string;
    }
}
