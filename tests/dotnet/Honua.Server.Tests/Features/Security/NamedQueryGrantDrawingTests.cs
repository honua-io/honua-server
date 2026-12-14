// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Tests.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Security;

// The caller's only grant is `query` on one named layer of a service whose role list excludes them. They draw that
// layer through every map surface, without the row their filter removes and without the field their mask withholds.
[Collection("Database")]
[Protocol(TestProtocols.MapServer, TestProtocols.Wms13, TestProtocols.Mvt)]
public sealed class NamedQueryGrantDrawingTests(NamedQueryGrantDrawingFixture fixture)
    : IClassFixture<NamedQueryGrantDrawingFixture>
{
    private const string Map = $"/rest/services/{WebAppFixture.TestServiceId}/MapServer";
    private const string Extent = "-123,37,-122,38";

    [IntegrationTheory]
    [Operation(Operations.Export)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    [InlineData($"{Map}/export?bbox={Extent}&bboxSR=4326&size=64,64&format=png&transparent=false&layers=show:0&f=image")]
    [InlineData($"{Map}/WMS?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&CRS=CRS:84&BBOX={Extent}"
        + $"&WIDTH=64&HEIGHT=64&LAYERS={WebAppFixture.TestOgcLayerName}&STYLES=&FORMAT=image/png")]
    public async Task MapImage_DrawsTheGrantedRowOnly(string url)
    {
        using var image = await GetImageAsync(url);

        DrawnPixels(image, 0, image.Width / 2).Should().BeGreaterThan(0, "the readable row is drawn");
        DrawnPixels(image, image.Width / 2, image.Width).Should().Be(0, "the filtered row is not drawn");
    }

    [IntegrationTest]
    [Operation(Operations.Tile)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/tile/{z}/{y}/{x}")]
    public async Task MapTile_DrawsTheGrantedRowOnly()
    {
        using var readable = await GetImageAsync($"{Map}/tile/8/99/40");
        using var filtered = await GetImageAsync($"{Map}/tile/8/99/41");

        DrawnPixels(readable, 0, readable.Width).Should().BeGreaterThan(0, "the readable row is drawn");
        DrawnPixels(filtered, 0, filtered.Width).Should().Be(0, "the filtered row is not drawn");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/legend")]
    public async Task Legend_ListsTheGrantedLayer()
    {
        using var response = await fixture.CreateReaderClient().GetAsync($"{Map}/legend?f=json");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        using var json = JsonDocument.Parse(body);
        var layer = json.RootElement.GetProperty("layers").EnumerateArray()
            .Single(entry => entry.GetProperty("layerId").GetInt32() == WebAppFixture.TestLayerId);
        layer.GetProperty("legend").GetArrayLength().Should().BeGreaterThan(0);
        body.Should().NotContain(NamedQueryGrantDrawingFixture.MaskedField);
    }

    [IntegrationTest]
    [Operation(Operations.GetTile)]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public async Task VectorTile_CarriesTheGrantedRowWithoutTheMaskedField()
    {
        using var response = await fixture.CreateReaderClient().GetAsync("/tiles/0/4/2/6.mvt");
        var bytes = await response.Content.ReadAsByteArrayAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(bytes));
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/vnd.mapbox-vector-tile");
        var text = Encoding.UTF8.GetString(bytes);
        text.Should().Contain(NamedQueryGrantDrawingFixture.ReadableName)
            .And.NotContain(NamedQueryGrantDrawingFixture.FilteredName)
            .And.NotContain(NamedQueryGrantDrawingFixture.MaskedValue)
            .And.NotContain(NamedQueryGrantDrawingFixture.MaskedField);
    }

    [IntegrationTheory]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    [InlineData($"{Map}/export?bbox={Extent}&bboxSR=4326&size=64,64&format=png&layers=show:1&f=image")]
    [InlineData($"{Map}/WMS?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&CRS=CRS:84&BBOX={Extent}"
        + $"&WIDTH=64&HEIGHT=64&LAYERS={WebAppFixture.TestServiceId}:Related_Test_Layer_1&STYLES=&FORMAT=image/png")]
    [InlineData("/tiles/1/4/2/6.mvt")]
    public async Task OtherLayer_IsRefused(string url)
    {
        using var response = await fixture.CreateReaderClient().GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();

        new[] { HttpStatusCode.BadRequest, HttpStatusCode.Forbidden, HttpStatusCode.NotFound }
            .Should().Contain(response.StatusCode, body);
        response.Content.Headers.ContentType?.MediaType.Should().NotStartWith("image/")
            .And.NotBe("application/vnd.mapbox-vector-tile");
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer)]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/layers")]
    [InlineData($"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/0?f=json")]
    [InlineData($"{Map}/0?f=json")]
    [InlineData($"{Map}/layers?f=json")]
    public async Task LayerMetadata_ListsNoRelationshipToALayerTheCallerCannotRead(string url)
    {
        using var response = await fixture.CreateReaderClient().GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain(NamedQueryGrantDrawingFixture.GrantedLayer).And.NotContain("relatedTableId");
    }

    private async Task<SKBitmap> GetImageAsync(string url)
    {
        using var response = await fixture.CreateReaderClient().GetAsync(url);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(bytes));
        response.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        return SKBitmap.Decode(bytes)!;
    }

    private static int DrawnPixels(SKBitmap image, int fromColumn, int toColumn)
        => Enumerable.Range(0, image.Height)
            .SelectMany(y => Enumerable.Range(fromColumn, toColumn - fromColumn).Select(x => image.GetPixel(x, y)))
            .Count(pixel => pixel.Alpha > 0 && (pixel.Red < 250 || pixel.Green < 250 || pixel.Blue < 250));
}

public sealed class NamedQueryGrantDrawingFixture : IAsyncLifetime
{
    public const string MaskedField = "notes";
    public const string MaskedValue = "withheld-drawing-note";
    public const string ReadableName = "readable-row";
    public const string FilteredName = "filtered-row";
    public const string GrantedLayer = "Test Layer";
    private const string ReadableCategory = "open";

    // The policy stores live in the shared system schema, so policies left on the seeded layer
    // would fail closed every later non-admin read of it in the same database.
    // Deleted roles keep their name reserved, so each fixture takes a name of its own.
    private readonly string _readerRole = $"named-layer-reader-{Guid.NewGuid():N}";
    private readonly Guid _readerRoleId = Guid.NewGuid();
    private readonly Guid _rowPolicyId = Guid.NewGuid();
    private readonly Guid _fieldMaskPolicyId = Guid.NewGuid();

    public WebAppFixture App { get; } = new WebAppFixture()
        .ConfigureWebHost(builder => builder.UseSetting("HONUA_DEV_AUTH", "false"))
        .ConfigureServices(services =>
        {
            services.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, RlsClaimsTestAuthHandler>(RlsClaimsTestAuthHandler.SchemeName, _ => { });
            services.PostConfigureAll<AuthenticationOptions>(options =>
            {
                options.DefaultAuthenticateScheme = RlsClaimsTestAuthHandler.SchemeName;
                options.DefaultChallengeScheme = RlsClaimsTestAuthHandler.SchemeName;
                options.DefaultScheme = RlsClaimsTestAuthHandler.SchemeName;
            });
        });

    public HttpClient CreateReaderClient() => App.CreateClient(client =>
    {
        client.DefaultRequestHeaders.Add(RlsClaimsTestAuthHandler.UserHeader, "named-layer-user");
        client.DefaultRequestHeaders.Add(RlsClaimsTestAuthHandler.RolesHeader, _readerRole);
        client.DefaultRequestHeaders.Add(RlsClaimsTestAuthHandler.CategoryHeader, ReadableCategory);
    });

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        App.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, clearTemporal: true);
        App.UpdateV2ServiceMetadata(WebAppFixture.TestServiceId,
            accessPolicy: new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["another-team"] });
        await using var scope = App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IRoleStore>().CreateRoleAsync(new RoleDefinition
        {
            RoleId = _readerRoleId,
            Name = _readerRole,
            Permissions = [new PermissionGrant { Service = WebAppFixture.TestServiceId, Layer = GrantedLayer, Operation = "query" }],
        });
        await scope.ServiceProvider.GetRequiredService<IRlsPolicyStore>().CreatePolicyAsync(new RlsPolicy
        {
            PolicyId = _rowPolicyId,
            Role = _readerRole,
            Service = "*",
            Layer = GrantedLayer,
            Attribute = "category",
            ClaimType = "category",
        });
        await scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().CreatePolicyAsync(new FieldMaskPolicy
        {
            PolicyId = _fieldMaskPolicyId,
            Role = _readerRole,
            Service = "*",
            Layer = GrantedLayer,
            Attribute = MaskedField,
        });
        await InsertAsync(-122.75, $$"""{"name":"{{ReadableName}}","category":"{{ReadableCategory}}","notes":"{{MaskedValue}}"}""");
        await InsertAsync(-122.25, $$"""{"name":"{{FilteredName}}","category":"closed","notes":"{{MaskedValue}}"}""");
    }

    public async Task DisposeAsync()
    {
        try
        {
            await RemoveSharedSecurityStateAsync();
        }
        finally
        {
            await App.DisposeAsync();
        }
    }

    // Every removal is attempted even when an earlier one fails, so no policy outlives the fixture.
    private async Task RemoveSharedSecurityStateAsync()
    {
        await using var scope = App.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        Func<Task>[] removals =
        [
            () => services.GetRequiredService<IRlsPolicyStore>().DeletePolicyAsync(_rowPolicyId),
            () => services.GetRequiredService<IFieldMaskPolicyStore>().DeletePolicyAsync(_fieldMaskPolicyId),
            () => services.GetRequiredService<IRoleStore>().DeleteRoleAsync(_readerRoleId),
        ];
        var failures = new List<Exception>();
        foreach (var remove in removals)
        {
            try
            {
                await remove();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failures.Add(ex);
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException(failures);
        }
    }

    private async Task InsertAsync(double longitude, string attributes)
    {
        var schema = App.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await App.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (@layerId, ST_SetSRID(ST_MakePoint(@longitude, 37.5), 4326), @attributes::jsonb);
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("longitude", longitude);
        command.Parameters.AddWithValue("attributes", attributes);
        await command.ExecuteNonQueryAsync();
    }
}
