// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using Honua.Core.Features.Admin.Domain;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Tests.Admin;
using Honua.TestKit;
using Npgsql;

namespace Honua.Server.Tests.Features.ProtocolParity;

public sealed record PublishedParityLayer(ParityLayer Layer, int StorageLayerId)
{
    public required string ServiceName { get; init; }

    public required int ServiceLayerIndex { get; init; }

    public required string WfsTypeName { get; init; }

    public string? StacCollectionId { get; init; }

    // The object id field; an editable copy adds its own beside the source's id column.
    public string IdField { get; init; } = ParityLayer.IdField;
}

// Seeds every parity layer into real PostGIS tables once and publishes each through the admin API, so
// every protocol reads the same rows through its production path.
public sealed class ProtocolParityFixture : IAsyncLifetime
{
    private const string SourceSchema = "public";
    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    private readonly LayerPublishingIntegrationTests.PublishingFixture _publishing = new();
    private readonly string _runId = Guid.NewGuid().ToString("N")[..8];
    private readonly Dictionary<string, PublishedParityLayer> _published = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PublishedParityLayer> _editable = new(StringComparer.Ordinal);

    public WebAppFixture Host => _publishing.Host;

    public HttpClient Client { get; private set; } = null!;

    public HttpClient McpClient { get; private set; } = null!;

    public PublishedParityLayer this[string key] => _published[key];

    // The editable copy each write shape is written to and read back from.
    public PublishedParityLayer Editable(ParityWriteShape shape) => _editable[shape.Key];

    public async Task InitializeAsync()
    {
        await _publishing.InitializeAsync();
        await _publishing.ResetAsync();
        Client = Host.CreateAdminClient();
        McpClient = Host.CreateClient();
        await McpPublicationFixtureSetup.UseManagedPublicationKeyAsync(Host.Services, McpClient);
        var connectionId = await Host.GetTestSecureConnectionIdAsync()
            ?? throw new InvalidOperationException("The test host has no secure connection to publish from.");

        foreach (var layer in ParityLayers.All)
        {
            await SeedAsync(layer);
            _published[layer.Key] = await PublishAsync(layer, connectionId);
        }

        foreach (var shape in ParityWriteShapes.All)
        {
            _editable[shape.Key] = await PublishAsync(shape.Source, connectionId, shape);
        }
    }

    public async Task DisposeAsync()
    {
        McpClient?.Dispose();
        Client?.Dispose();
        await _publishing.DisposeAsync();
    }

    private string TableName(ParityLayer layer) => $"parity_{_runId}_{layer.Key}";

    private async Task SeedAsync(ParityLayer layer)
    {
        var columns = string.Join(", ", layer.Fields.Select(static field => $"\"{field.Column}\" {field.SqlType}"));
        await Host.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE EXTENSION IF NOT EXISTS postgis;
            CREATE TABLE {SourceSchema}.{TableName(layer)} (id integer PRIMARY KEY, {columns}, geom {layer.ColumnType} NOT NULL);
            """);

        await using var connection = new NpgsqlConnection(Host.Postgres.ConnectionString);
        await connection.OpenAsync();
        var columnList = string.Join(", ", layer.Fields.Select(static field => $"\"{field.Column}\""));
        var parameters = string.Join(", ", layer.Fields.Select(static (_, index) => $"@p{index}"));
        foreach (var feature in layer.Features)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                INSERT INTO {SourceSchema}.{TableName(layer)} (id, {columnList}, geom)
                VALUES (@id, {parameters}, ST_Transform(ST_GeomFromText(@wkt, {ParityNormalizer.Wgs84}), {layer.StorageSrid}));
                """;
            command.Parameters.AddWithValue("id", (int)feature.Id);
            command.Parameters.AddWithValue("wkt", layer.ToWkt(feature));
            for (var index = 0; index < layer.Fields.Count; index++)
            {
                command.Parameters.AddWithValue($"p{index}", ToDatabaseValue(feature.Attributes[layer.Fields[index].Name]));
            }

            await command.ExecuteNonQueryAsync();
        }
    }

    private static object ToDatabaseValue(object? value) => value switch
    {
        null => DBNull.Value,
        DateTimeOffset instant => instant.UtcDateTime,
        _ => value,
    };

    private async Task<PublishedParityLayer> PublishAsync(ParityLayer layer, Guid connectionId, ParityWriteShape? editable = null)
    {
        var serviceName = editable is null
            ? layer.SharesServiceWith is { } owner ? _published[owner].ServiceName : $"parity_{_runId}_{layer.Key}"
            : editable.SharesServiceWith is { } editableOwner ? _editable[editableOwner].ServiceName : $"parity_{_runId}_write_{editable.Key}";
        var request = new PublishLayerRequest
        {
            Schema = SourceSchema,
            Table = TableName(layer),
            LayerName = editable is null ? $"Parity {layer.Key} {_runId}" : $"Parity write {editable.Key} {_runId}",
            GeometryColumn = "geom",
            GeometryType = layer.GeometryType,
            HasZ = layer.HasZ,
            Srid = layer.StorageSrid,
            PrimaryKey = ParityLayer.IdField,
            Fields = layer.SourceColumnNames.ToArray(),
            ServiceName = serviceName,
            Enabled = true,
            CreateEditableCopy = editable is not null,
            Capabilities = editable is null ? null : ["Query", "Create", "Update", "Delete"],
        };
        using var response = await Client.PostAsJsonAsync($"/api/v1/admin/connections/{connectionId}/layers", request, _jsonOptions);
        var payload = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != HttpStatusCode.Created)
        {
            throw new InvalidOperationException($"Publishing parity layer {layer.Key} answered {(int)response.StatusCode}: {payload}");
        }

        var summary = JsonSerializer.Deserialize<ApiResponse<PublishedLayerSummary>>(payload, _jsonOptions)!.Data!;
        var sharesServiceWith = editable is null ? layer.SharesServiceWith : editable.SharesServiceWith;
        var serviceLayerIndex = DistinctServiceLayerIndex(editable?.Key ?? layer.Key, summary, sharesServiceWith);
        return new(layer, summary.StorageLayerId)
        {
            ServiceName = serviceName,
            ServiceLayerIndex = serviceLayerIndex,
            WfsTypeName = await FindWfsTypeNameAsync(summary.StorageLayerId),
            StacCollectionId = await FindStacCollectionIdAsync(request.LayerName),
            IdField = editable is null ? ParityLayer.IdField : await FindObjectIdFieldAsync(serviceName, serviceLayerIndex),
        };
    }

    // A layer published as a further layer of another's service must not answer index 0, and no layer's
    // service index may equal its catalog id, or a protocol that confuses them would still pass.
    private static int DistinctServiceLayerIndex(string key, PublishedLayerSummary summary, string? sharesServiceWith)
    {
        var serviceLayerIndex = summary.ServiceLayerIndex
            ?? throw new InvalidOperationException($"Parity layer {key} has no service layer index (catalog id {summary.StorageLayerId}).");
        if (serviceLayerIndex == summary.StorageLayerId || (sharesServiceWith is not null && serviceLayerIndex == 0))
        {
            throw new InvalidOperationException(
                $"Parity layer {key} has service layer index {serviceLayerIndex} and catalog id {summary.StorageLayerId}; a protocol that confuses them would still pass.");
        }

        return serviceLayerIndex;
    }

    internal async Task<string> FindObjectIdFieldAsync(string serviceName, int serviceLayerIndex)
    {
        using var layerInfo = JsonDocument.Parse(await Client.GetStringAsync(
            $"/rest/services/{serviceName}/FeatureServer/{serviceLayerIndex}?f=json"));
        return layerInfo.RootElement.GetProperty("objectIdField").GetString()!;
    }

    internal async Task<string> FindWfsTypeNameAsync(int storageLayerId)
    {
        using var collection = JsonDocument.Parse(await Client.GetStringAsync($"/ogc/features/collections/{storageLayerId}?f=json"));
        var title = collection.RootElement.GetProperty("title").GetString();
        var capabilities = XDocument.Parse(await Client.GetStringAsync("/wfs?service=WFS&version=2.0.0&request=GetCapabilities"));
        return capabilities.Descendants()
            .Where(static element => element.Name.LocalName == "FeatureType")
            .Where(featureType => featureType.Elements().Any(child => child.Name.LocalName == "Title" && child.Value == title))
            .Select(static featureType => featureType.Elements().First(static child => child.Name.LocalName == "Name").Value)
            .Single();
    }

    private async Task<string?> FindStacCollectionIdAsync(string layerName)
    {
        using var collections = JsonDocument.Parse(await Client.GetStringAsync("/stac/collections"));
        return collections.RootElement.GetProperty("collections").EnumerateArray()
            .Where(collection => collection.TryGetProperty("title", out var title) && title.GetString() == layerName)
            .Select(static collection => collection.GetProperty("id").GetString())
            .FirstOrDefault();
    }
}
