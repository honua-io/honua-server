// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Licensing.Domain;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Server.Features.Admin.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Honua.TestKit.Helpers;

// Published into a service of its own, so the service-local index differs from the catalog Layer id
// the way it does on a real install.
public sealed record PublishedEditableLayer(string ServiceName, int LayerIndex, int CatalogLayerId);

public sealed record FeatureChangeOutboxRow(int LayerId, string Operation, int? JoinedChangeLogLayerId);

public sealed class EditableLayerRoundTrip : IAsyncLifetime
{
    public const string LayerName = "Round trip points";

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _sourceTable = $"write_round_trip_{Guid.NewGuid():N}";

    public WebAppFixture Host { get; } = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).UsePrivateDatabase();

    public PublishedEditableLayer Layer { get; private set; } = null!;

    public EditableLayerRoundTrip()
    {
        // Admin-published Layers keep their attachments in the canonical honua schema, the one
        // attachment authority a real install has; the fixture's isolated schema must not be a second.
        Host.ConfigureServices(services =>
        {
            // The test host defaults to the no-op outbox; a PostgreSQL install writes every edit's
            // outbox row in the edit's transaction, which is the path these round trips must exercise.
            services.RemoveAll<IOutboxCapabilityProvider>();
            services.AddSingleton<IOutboxCapabilityProvider, TransactionalOutbox>();
            services.RemoveAll<PostgresAttachmentStore>();
            services.AddScoped(serviceProvider => new PostgresAttachmentStore(
                serviceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>(),
                serviceProvider.GetService<ICloudFileStorage>(),
                serviceProvider.GetRequiredService<ILogger<PostgresAttachmentStore>>(),
                schemaName: "honua",
                orphanLedger: serviceProvider.GetRequiredService<IAttachmentOrphanLedger>(),
                attachmentLimits: serviceProvider.GetService<IOptions<LimitsOptions>>()?.Value.Attachments
                    ?? new AttachmentLimits(),
                migrationContract: Honua.Server.Startup.ServerCoreSchemaMigrations.Manifest.Attachments!));
        });
    }

    public async Task InitializeAsync()
    {
        await Host.InitializeAsync();
        await MigrateMetadataDatabaseAsync();
        await Host.Postgres.ExecuteDdlUnderLockAsync($"""
            CREATE TABLE public.{_sourceTable} (
                id SERIAL PRIMARY KEY,
                name TEXT,
                geom geometry(Point, 4326) NOT NULL
            );
            INSERT INTO public.{_sourceTable} (name, geom) VALUES ('seed', ST_SetSRID(ST_Point(-157.85, 21.30), 4326));
            """);
        Layer = await PublishAsync();
    }

    // The server migrates its metadata database at startup, which the test host skips.
    private async Task MigrateMetadataDatabaseAsync()
    {
        var connectionString = Host.Services.GetRequiredService<IAdoNetDatabaseConnectionProvider>().GetConnectionString();
        var result = await Host.Services.GetRequiredService<IDatabaseMigrationRunner>()
            .RunMigrationsAsync(connectionString, typeof(Honua.Server.Startup.ServerCoreSchemaMigrations).Assembly);
        if (!result.Successful)
        {
            throw new InvalidOperationException($"Migrating the fixture metadata database failed: {result.ErrorMessage}", result.Error);
        }
    }

    public async Task DisposeAsync()
    {
        await Host.Postgres.ExecuteDdlUnderLockAsync($"DROP TABLE IF EXISTS public.{_sourceTable};");
        await Host.DisposeAsync();
    }

    public async Task<IReadOnlyList<FeatureChangeOutboxRow>> ReadOutboxAsync(long objectId)
    {
        await using var connection = await Host.Postgres.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT outbox.layer_id, outbox.operation, change_log.layer_id
            FROM honua.feature_change_outbox outbox
            LEFT JOIN honua.feature_changes change_log ON change_log.event_id = outbox.event_id
            WHERE outbox.object_id = @objectId AND outbox.layer_id IN (@catalogLayerId, @layerIndex)
            ORDER BY outbox.created_at, outbox.outbox_id
            """;
        command.Parameters.AddWithValue("objectId", objectId);
        command.Parameters.AddWithValue("catalogLayerId", Layer.CatalogLayerId);
        command.Parameters.AddWithValue("layerIndex", Layer.LayerIndex);
        var rows = new List<FeatureChangeOutboxRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new FeatureChangeOutboxRow(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2)));
        }

        return rows;
    }

    private async Task<PublishedEditableLayer> PublishAsync()
    {
        var connectionId = await Host.GetTestSecureConnectionIdAsync()
            ?? throw new InvalidOperationException("The fixture's secure connection was not created.");
        var serviceName = $"round_trip_{Guid.NewGuid():N}";
        using var admin = Host.CreateAdminClient();
        using var response = await admin.PostAsJsonAsync(
            $"/api/v1/admin/connections/{connectionId}/layers", EditableCopyRequest(serviceName), _jsonOptions);
        var payload = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != HttpStatusCode.Created)
        {
            throw new InvalidOperationException($"Publishing the editable Layer failed ({(int)response.StatusCode}): {payload}");
        }

        return DistinctIdentityLayer(serviceName, payload);
    }

    private PublishLayerRequest EditableCopyRequest(string serviceName) => new()
    {
        Schema = "public",
        Table = _sourceTable,
        LayerName = LayerName,
        ServiceName = serviceName,
        GeometryColumn = "geom",
        GeometryType = "Point",
        Srid = 4326,
        PrimaryKey = "id",
        Fields = ["id", "name"],
        CreateEditableCopy = true,
        Capabilities = ["Query", "Create", "Update", "Delete"],
    };

    private static PublishedEditableLayer DistinctIdentityLayer(string serviceName, string payload)
    {
        using var document = JsonDocument.Parse(payload);
        var data = document.RootElement.GetProperty("data");
        var layer = new PublishedEditableLayer(
            serviceName,
            data.GetProperty("serviceLayerIndex").GetInt32(),
            data.GetProperty("storageLayerId").GetInt32());
        return layer.CatalogLayerId != layer.LayerIndex
            ? layer
            : throw new InvalidOperationException(
                $"The published Layer's catalog id equals its service index ({layer.LayerIndex}); the round trip would not tell them apart.");
    }

    private sealed class TransactionalOutbox : IOutboxCapabilityProvider
    {
        public bool SupportsTransactionalOutbox => true;

        public string? CapabilityLimitationDescription => null;
    }
}
