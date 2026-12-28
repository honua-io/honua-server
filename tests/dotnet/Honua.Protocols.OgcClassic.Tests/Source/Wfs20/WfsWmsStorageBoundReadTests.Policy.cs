// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class WfsWmsStorageBoundReadTests
{
    private const string WindowQuery =
        $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={QualifiedLayerName}" +
        "&COUNT=100&BBOX=19,9,21,11&OUTPUTFORMAT=application/json";

    [IntegrationTheory]
    [InlineData("test")]
    [InlineData("unregistered")]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public Task GetFeature_RegisteredSource_BatchesSchemaAndRegistrationAndRechecksMasks(string connectionId)
        => AssertFieldMasksAsync(connectionId, Wfs20NumberMatchedPolicy.UnknownWhenExpensive);

    [IntegrationTheory]
    [InlineData("test")]
    [InlineData("unregistered")]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public Task GetFeature_ExactFirstPage_RechecksFieldMasks(string connectionId)
        => AssertFieldMasksAsync(connectionId, Wfs20NumberMatchedPolicy.Exact);

    private async Task AssertFieldMasksAsync(string connectionId, Wfs20NumberMatchedPolicy countPolicy)
    {
        BindConnection(connectionId, countPolicy);
        using var client = _fixture.CreateClient();
        using var original = JsonDocument.Parse(await ReadAsync(WindowQuery, client));
        var feature = original.RootElement.GetProperty("features")[0];
        feature.GetProperty("properties").GetProperty("name").GetString().Should().Be(Marker);

        await using var scope = _fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>();
        var policy = await store.CreatePolicyAsync(new FieldMaskPolicy
        {
            Role = "*",
            Service = ServiceName,
            Layer = TypeName,
            Attribute = "name"
        });
        try
        {
            using var listener = CaptureCommands();
            var body = await ReadAsync(WindowQuery, client);
            body.Should().NotContain(Marker);
            using var masked = JsonDocument.Parse(body);
            var result = masked.RootElement.GetProperty("features")[0];
            result.GetProperty("properties").TryGetProperty("name", out _).Should().BeFalse();
            result.GetProperty("id").GetRawText().Should().Be(feature.GetProperty("id").GetRawText());
            result.GetProperty("geometry").GetRawText().Should().Be(feature.GetProperty("geometry").GetRawText());
            AssertMaskedQuery(connectionId, countPolicy, masked.RootElement);
        }
        finally
        {
            await store.DeletePolicyAsync(policy.PolicyId);
        }
    }

    private void AssertMaskedQuery(string connectionId, Wfs20NumberMatchedPolicy countPolicy, JsonElement masked)
    {
        AssertLiveLookups();
        if (countPolicy == Wfs20NumberMatchedPolicy.Exact)
        {
            masked.GetProperty("numberMatched").GetInt64().Should().Be(1);
        }

        // Only the metadata fallback uses the fixture's traced data source for feature reads.
        if (connectionId == "unregistered")
        {
            var query = _commands.Where(sql => sql.Contains(SourceTable, StringComparison.Ordinal))
                .Should().ContainSingle().Which;
            if (countPolicy == Wfs20NumberMatchedPolicy.Exact)
            {
                query.Should().Contain("COUNT(*) FROM matched");
            }
        }
    }

    [IntegrationTheory]
    [InlineData(nameof(Wfs20NumberMatchedPolicy.UnknownWhenExpensive))]
    [InlineData(nameof(Wfs20NumberMatchedPolicy.Exact))]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_RegisteredSourceWithMaskedIdentifier_RefusesBeforeReadingRows(
        string policyName)
    {
        BindConnection("unregistered", Enum.Parse<Wfs20NumberMatchedPolicy>(policyName));
        using var client = _fixture.CreateClient();
        await using var scope = _fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>();
        var policy = await store.CreatePolicyAsync(new FieldMaskPolicy
        {
            Role = "*",
            Service = ServiceName,
            Layer = TypeName,
            Attribute = "objectid"
        });
        try
        {
            using var listener = CaptureCommands();
            using var response = await client.GetAsync(WindowQuery);
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
            body.Should().NotContain(Marker).And.NotContain("objectid");
            _commands.Should().NotContain(sql => sql.Contains(SourceTable, StringComparison.Ordinal));
        }
        finally
        {
            await store.DeletePolicyAsync(policy.PolicyId);
        }
    }

    [IntegrationTheory]
    [InlineData(nameof(Wfs20NumberMatchedPolicy.UnknownWhenExpensive))]
    [InlineData(nameof(Wfs20NumberMatchedPolicy.Exact))]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_CallerWithReaderRole_ResolvesMasksSeparatelyFromRegistration(
        string policyName)
    {
        BindConnection("test", Enum.Parse<Wfs20NumberMatchedPolicy>(policyName));
        using var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "wfs-reader");
        client.DefaultRequestHeaders.Add(TestAuthHandler.RolesHeader, "reader");
        using var listener = CaptureCommands();
        var body = await ReadAsync(WindowQuery, client);
        body.Should().Contain(Marker);
        _commands.Should().ContainSingle(sql => sql.Contains("data_connections", StringComparison.Ordinal));
        _batches.Should().NotContain(sql => sql.Contains("data_connections", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_ExactFirstPageWithUnknownProperty_ValidatesBeforeBindingProvider()
    {
        BindConnection("unregistered", Wfs20NumberMatchedPolicy.Exact, "unavailable-provider");
        using var client = _fixture.CreateClient();
        using var listener = CaptureCommands();
        using var response = await client.GetAsync(WindowQuery + "&PROPERTYNAME=missing_field");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("InvalidParameterValue").And.NotContain("unavailable-provider");
        _commands.Should().NotContain(sql => sql.Contains(SourceTable, StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_RegisteredGmlPage_UsesOneRegistrationAndOneCount()
    {
        BindConnection("unregistered", Wfs20NumberMatchedPolicy.UnknownWhenExpensive);
        using var client = _fixture.CreateClient();
        using var listener = CaptureCommands();
        var body = await ReadAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={QualifiedLayerName}&COUNT=1&SORTBY=objectid",
            client);

        var collection = XDocument.Parse(body).Root!;
        collection.Attribute("numberMatched")!.Value.Should().Be("2");
        collection.Attribute("numberReturned")!.Value.Should().Be("1");
        collection.Attribute("next")!.Value.Should().ContainEquivalentOf("startIndex=1");
        body.Should().Contain(Marker).And.NotContain("outside");
        _commands.Should().ContainSingle(sql => sql.Contains(SourceTable, StringComparison.Ordinal) &&
            sql.Contains("COUNT(", StringComparison.OrdinalIgnoreCase));
        _commands.Should().ContainSingle(sql => sql.Contains("data_connections", StringComparison.Ordinal));
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_ShadowedSortKeyWithFieldMaskPolicy_SortsByPublishedColumnAndReportsExactTotalsAtPageBoundaries()
    {
        await SeedShadowedPrioritySourceAsync();
        await using var scope = _fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>();
        var policy = await store.CreatePolicyAsync(new FieldMaskPolicy
        {
            Role = "*",
            Service = ServiceName,
            Layer = TypeName,
            Attribute = "staff_priority"
        });
        try
        {
            using var client = _fixture.CreateClient();
            await AssertShadowedWfsPageBoundariesAsync(client);
            using var maskedSort = await client.GetAsync(
                $"{ExactFeatureRequest}&OUTPUTFORMAT=application/json&SORTBY=staff_priority%20A&COUNT=1");
            maskedSort.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        finally
        {
            await store.DeletePolicyAsync(policy.PolicyId);
        }
    }

    private async Task SeedShadowedPrioritySourceAsync()
    {
        var schema = _fixture.CurrentSchema!;
        await _fixture.Postgres.ExecuteAsync($"""
            ALTER TABLE {SourceTable} ADD COLUMN priority integer, ADD COLUMN display_priority integer;
            UPDATE {SourceTable} SET priority = objectid, display_priority = 3 - objectid;
            """, schema);
        var graph = BuildSourceTableGraph(schema);
        var resource = graph.Resources.Single();
        var updated = resource with
        {
            SchemaFields =
            [
                .. resource.SchemaFields,
                new MetadataV2Field { Name = "staff_priority", SourceColumn = "priority", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "priority", SourceColumn = "display_priority", Type = MetadataV2FieldType.Integer }
            ]
        };
        _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>()
            .SetGraph(graph with { Resources = [updated] }, schema: schema);
        _fixture.Services.GetRequiredService<IOptions<Wfs20Options>>().Value.NumberMatchedPolicy =
            Wfs20NumberMatchedPolicy.Exact;
    }

    private async Task AssertShadowedWfsPageBoundariesAsync(HttpClient client)
    {
        const string baseQuery = $"{ExactFeatureRequest}&OUTPUTFORMAT=application/json&SORTBY=priority%20A";

        using var firstPage = JsonDocument.Parse(await ReadAsync($"{baseQuery}&COUNT=1&STARTINDEX=0", client));
        firstPage.RootElement.GetProperty("numberMatched").GetInt64().Should().Be(2);
        firstPage.RootElement.GetProperty("numberReturned").GetInt32().Should().Be(1);
        var firstFeature = firstPage.RootElement.GetProperty("features")[0];
        firstFeature.GetProperty("id").GetString().Should().Be($"{ServiceName}.{TypeName}.2");
        firstFeature.GetProperty("properties").GetProperty("priority").GetInt32().Should().Be(1);
        firstFeature.GetProperty("properties").TryGetProperty("staff_priority", out _).Should().BeFalse();

        using var lastPage = JsonDocument.Parse(await ReadAsync($"{baseQuery}&COUNT=1&STARTINDEX=1", client));
        lastPage.RootElement.GetProperty("numberMatched").GetInt64().Should().Be(2);
        lastPage.RootElement.GetProperty("numberReturned").GetInt32().Should().Be(1);
        lastPage.RootElement.GetProperty("features")[0].GetProperty("id").GetString()
            .Should().Be($"{ServiceName}.{TypeName}.1");

        using var pastEnd = JsonDocument.Parse(await ReadAsync($"{baseQuery}&COUNT=1&STARTINDEX=2", client));
        pastEnd.RootElement.GetProperty("numberMatched").GetInt64().Should().Be(2);
        pastEnd.RootElement.GetProperty("numberReturned").GetInt32().Should().Be(0);
    }

    private void ConfigureCallerAuthentication()
    {
        _fixture.ConfigureWebHost(builder => builder.UseSetting("HONUA_DEV_AUTH", "false")
            .UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false"))
            .ConfigureServices(services =>
            {
                services.AddAuthentication()
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
                services.PostConfigureAll<AuthenticationOptions>(options =>
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName);
            });
    }

    private void AssertLiveLookups()
    {
        var masks = _batches.Where(sql => sql.Contains("rbac_field_mask_policies", StringComparison.Ordinal));
        masks.Should().ContainSingle(sql => sql.Contains("data_connections", StringComparison.Ordinal));
        masks.Should().ContainSingle(sql => sql.Contains("rbac_rls_policies", StringComparison.Ordinal));
        _commands.Count(sql => sql.Contains("rbac_field_mask_policies", StringComparison.Ordinal)).Should().Be(2);
        _commands.Count(sql => sql.Contains("rbac_rls_policies", StringComparison.Ordinal)).Should().Be(1);
        _commands.Count(sql => sql.Contains("data_connections", StringComparison.Ordinal)).Should().Be(1);
    }

    private void BindConnection(
        string connectionId, Wfs20NumberMatchedPolicy countPolicy, string provider = "postgis")
    {
        var schema = _fixture.CurrentSchema!;
        var graph = BuildSourceTableGraph(schema);
        var binding = graph.StorageBindings.Single() with { ConnectionId = connectionId };
        var connection = new MetadataV2Connection
        {
            Metadata = new MetadataV2ObjectMetadata { Id = connectionId, Name = connectionId },
            Type = MetadataV2ConnectionType.Managed,
            Provider = provider
        };
        _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>()
            .SetGraph(graph with { StorageBindings = [binding], Connections = [connection] }, schema: schema);
        _fixture.Services.GetRequiredService<IOptions<Wfs20Options>>().Value.NumberMatchedPolicy = countPolicy;
    }
}
