// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Honua.Server.Tests.Features.Admin.LayerSettingsTestHost;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class LayerForeignKeyEndpointTests
{
    private static readonly IntrospectedForeignKey InspectionsReferenceParcels = new()
    {
        ConstraintName = "fk_inspections_parcel_id",
        Direction = ForeignKeyDirection.Incoming,
        OriginField = "objectid",
        DestinationField = "parcel_id",
        RelatedSchemaName = "public",
        RelatedTableName = "inspections",
    };

    private static readonly IntrospectedForeignKey ParcelsReferenceDistricts = new()
    {
        ConstraintName = "fk_parcels_district_id",
        Direction = ForeignKeyDirection.Outgoing,
        OriginField = "district_id",
        DestinationField = "id",
        RelatedSchemaName = "public",
        RelatedTableName = "districts",
    };

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/foreign-keys")]
    public async Task ForeignKeys_MatchRelatedTablesToPublishedLayers_AndMarkConfiguredRelationships()
    {
        var introspection = new StubIntrospection(InspectionsReferenceParcels, ParcelsReferenceDistricts);
        await using var fixture = await StartAsync(GraphWithInspectionsRelationship(), introspection.Register);
        using var client = CreateAdminClient(fixture);

        using var response = await client.GetAsync($"/api/v1/admin/metadata/layers/{ParcelsLayerId}/foreign-keys");

        response.Be200Ok();
        var data = await ReadDataAsync(response);
        data.GetProperty("tableName").GetString().Should().Be("parcels");
        introspection.Targets.Should().ContainSingle().Which.ConnectionId.Should().BeNull();
        var keys = data.GetProperty("foreignKeys").EnumerateArray()
            .ToDictionary(key => key.GetProperty("constraintName").GetString()!);
        var incoming = keys["fk_inspections_parcel_id"];
        incoming.GetProperty("direction").GetString().Should().Be("incoming");
        incoming.GetProperty("relatedStorageLayerId").GetInt32().Should().Be(InspectionsLayerId);
        incoming.GetProperty("suggestedRole").GetString().Should().Be("origin");
        incoming.GetProperty("alreadyConfigured").GetBoolean().Should().BeTrue();
        var outgoing = keys["fk_parcels_district_id"];
        outgoing.GetProperty("direction").GetString().Should().Be("outgoing");
        outgoing.TryGetProperty("relatedStorageLayerId", out _).Should().BeFalse();
        outgoing.GetProperty("alreadyConfigured").GetBoolean().Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/foreign-keys")]
    public async Task ForeignKeys_ManagedFeatureStoreLayer_ListsNoneWithoutReadingTheDatabase()
    {
        var introspection = new StubIntrospection(InspectionsReferenceParcels);
        await using var fixture = await StartAsync(Graph(), introspection.Register);
        using var client = CreateAdminClient(fixture);

        using var response = await client.GetAsync($"/api/v1/admin/metadata/layers/{ManagedLayerId}/foreign-keys");

        response.Be200Ok();
        (await ReadDataAsync(response)).GetProperty("foreignKeys").GetArrayLength().Should().Be(0);
        introspection.Targets.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/foreign-keys")]
    public async Task ForeignKeys_DatabaseUnreadable_AnswersServiceUnavailableWithoutDetail()
    {
        var introspection = new StubIntrospection { Failure = new InvalidOperationException("connection refused by db-host-7") };
        await using var fixture = await StartAsync(Graph(), introspection.Register);
        using var client = CreateAdminClient(fixture);

        using var response = await client.GetAsync($"/api/v1/admin/metadata/layers/{ParcelsLayerId}/foreign-keys");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("db-host-7");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/foreign-keys")]
    public async Task ForeignKeys_UnknownLayer_AnswersNotFound()
    {
        await using var fixture = await StartAsync(Graph(), new StubIntrospection().Register);
        using var client = CreateAdminClient(fixture);

        using var response = await client.GetAsync("/api/v1/admin/metadata/layers/9999/foreign-keys");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private sealed class StubIntrospection(params IntrospectedForeignKey[] foreignKeys) : ILayerTableIntrospectionService
    {
        public Exception? Failure { get; init; }

        public List<LayerTableIntrospectionTarget> Targets { get; } = [];

        public void Register(IServiceCollection services)
        {
            services.RemoveAll<ILayerTableIntrospectionService>();
            services.AddSingleton<ILayerTableIntrospectionService>(this);
        }

        public Task<IReadOnlyList<IntrospectedForeignKey>> GetForeignKeysAsync(
            LayerTableIntrospectionTarget target, CancellationToken cancellationToken = default)
        {
            Targets.Add(target);
            return Failure is null ? Task.FromResult<IReadOnlyList<IntrospectedForeignKey>>(foreignKeys) : Task.FromException<IReadOnlyList<IntrospectedForeignKey>>(Failure);
        }
    }
}
