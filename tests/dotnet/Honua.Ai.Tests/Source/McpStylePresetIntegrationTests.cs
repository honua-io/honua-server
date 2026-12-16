// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.MapTools;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Styling;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkiaSharp;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Collection("Database")]
[Protocol(TestProtocols.Mcp)]
public sealed partial class McpStylePresetIntegrationTests : IAsyncLifetime
{

    // The Test host adds its real Postgres catalog after the production MCP
    // composition gate runs. Advertise the same concrete style tools once the
    // fixture supplies that catalog; keep authorization and persistence real.
    private readonly WebAppFixture _fixture = new WebAppFixture().WithProductionJobSubstrate().ConfigureServices(services =>
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, ApplyStylePresetTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, GetStyleTool>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IMcpTool, RenderMapTool>());
    }).ConfigureWebHost(builder =>
    {
        builder.UseSetting("HONUA_DEV_AUTH", "false");
        builder.UseSetting("Operations:Policy:Enabled", "true");
        builder.UseSetting("Operations:Policy:Rules:0:OperationId", "style.apply-preset");
        builder.UseSetting("Operations:Policy:Rules:0:Decision", "RequireApproval");
    });

    public async Task InitializeAsync()
    {
        _fixture.ConfigureWebHost(builder =>
        {
            builder.UseSetting("Public:BaseUrl", "http://localhost");
            builder.UseSetting("Licensing:DevGrantEdition", "Pro");
        });
        await _fixture.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ApplyingPreset_ReplacesPrimaryInCatalogGraphAndMcpReadback()
    {
        using var client = await HumanApprovedOperation.CreateProposerClientAsync(_fixture);
        await SeedTestLayerStyleAsync(client);
        using var scope = _fixture.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<IStyleCatalog>();
        var suffix = Guid.NewGuid().ToString("N");
        var oldStyle = $"a-old-{suffix}";
        var newStyle = $"z-new-{suffix}";
        (await catalog.CreateStyleAsync(oldStyle, BuildDefaultStyleJson(), title: "Old preset")).Should().NotBeNull();
        (await catalog.CreateStyleAsync(newStyle, BuildDefaultStyleJson(), title: "New preset")).Should().NotBeNull();
        using var initializeContent = new StringContent("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{
              "protocolVersion":"2025-03-26","capabilities":{},
              "clientInfo":{"name":"style-primary-test","version":"1.0"}}}
            """, Encoding.UTF8, "application/json");
        using var initialize = await client.PostAsync("/mcp", initializeContent);
        initialize.EnsureSuccessStatusCode();
        var session = initialize.Headers.GetValues("Mcp-Session-Id").Single();

        foreach (var styleId in new[] { oldStyle, newStyle, newStyle })
        {
            var applied = await ApplyApprovedPresetAsync(client, session, styleId);
            applied.GetProperty("status").GetString().Should().Be("Completed");

            var styles = await catalog.GetStylesForLayerAsync(WebAppFixture.TestLayerId);
            styles[0].StyleId.Should().Be(styleId, "a successful preset application must select the effective primary");
            var associations = (await catalog.ListAssociationsAsync())
                .Where(association => association.LayerId == WebAppFixture.TestLayerId).ToArray();
            associations.Count(association => association.Ordinal == 0).Should().Be(1);
            associations.Single(association => association.Ordinal == 0).StyleId.Should().Be(styleId);

            var readback = await CallMcpToolAsync(new McpSession(client, session), "honua_get_style", $$"""
                {"serviceId":"{{WebAppFixture.TestServiceId}}","serviceLayerIndex":{{WebAppFixture.TestLayerId}}}
                """);
            readback.GetProperty("styleId").GetString().Should().Be(styleId);
            var snapshot = _fixture.GetCurrentV2GraphSnapshot();
            var resource = snapshot.Index.ResourcesByStorageLayerId[WebAppFixture.TestLayerId];
            var primary = snapshot.Index.ResourcesById[resource.StyleResourceIds[0]];
            primary.Metadata.Name.Should().Be(styleId);
        }

        (await catalog.GetStylesForLayerAsync(WebAppFixture.TestLayerId))
            .Select(style => style.StyleId).Should().Contain(oldStyle).And.Contain(newStyle);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ConcurrentPrimaryPromotions_PreserveOnePrimaryAndMissingStyleLeavesOrderUnchanged()
    {
        using var client = await HumanApprovedOperation.CreateProposerClientAsync(_fixture);
        await SeedTestLayerStyleAsync(client);
        using var scope = _fixture.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<IStyleCatalog>();
        var first = $"primary-first-{Guid.NewGuid():N}";
        var second = $"primary-second-{Guid.NewGuid():N}";
        (await catalog.CreateStyleAsync(first, BuildDefaultStyleJson())).Should().NotBeNull();
        (await catalog.CreateStyleAsync(second, BuildDefaultStyleJson())).Should().NotBeNull();

        var promoted = await Task.WhenAll(
            catalog.AssociateLayerAsync(WebAppFixture.TestLayerId, first),
            catalog.AssociateLayerAsync(WebAppFixture.TestLayerId, second));
        promoted.Should().OnlyContain(applied => applied);
        var before = (await catalog.ListAssociationsAsync())
            .Where(association => association.LayerId == WebAppFixture.TestLayerId)
            .OrderBy(association => association.Ordinal).ToArray();
        before.Count(association => association.Ordinal == 0).Should().Be(1);
        before.Select(association => association.Ordinal).Should().OnlyHaveUniqueItems();
        before.Select(association => association.StyleId).Should().Contain(first).And.Contain(second);

        (await catalog.AssociateLayerAsync(WebAppFixture.TestLayerId, $"missing-{Guid.NewGuid():N}"))
            .Should().BeFalse();
        var after = (await catalog.ListAssociationsAsync())
            .Where(association => association.LayerId == WebAppFixture.TestLayerId)
            .OrderBy(association => association.Ordinal).ToArray();
        after.Should().BeEquivalentTo(before, options => options.WithStrictOrdering());
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp tools/call honua_apply_style_preset")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task PrimaryPromotion_PreservesExplicitAlternateOrdinalsForMigrationReplay()
    {
        using var client = await HumanApprovedOperation.CreateProposerClientAsync(_fixture);
        await SeedTestLayerStyleAsync(client);
        using var scope = _fixture.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<IStyleCatalog>();
        var alternate = $"alternate-{Guid.NewGuid():N}";
        var promoted = $"promoted-{Guid.NewGuid():N}";
        (await catalog.CreateStyleAsync(alternate, BuildDefaultStyleJson())).Should().NotBeNull();
        (await catalog.CreateStyleAsync(promoted, BuildDefaultStyleJson())).Should().NotBeNull();
        (await catalog.AssociateLayerAsync(WebAppFixture.TestLayerId, alternate, ordinal: 3)).Should().BeTrue();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            (await catalog.AssociateLayerAsync(WebAppFixture.TestLayerId, promoted)).Should().BeTrue();
            var associations = (await catalog.ListAssociationsAsync())
                .Where(association => association.LayerId == WebAppFixture.TestLayerId).ToArray();
            associations.Single(association => association.StyleId == alternate).Ordinal.Should().Be(3,
                "migration replay compares the explicit source ordinal, including gaps");
            associations.Single(association => association.Ordinal == 0).StyleId.Should().Be(promoted);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task AppliedSolidRedPreset_IsTheStyleRenderMapDraws_AndApplyReturnsOperationHandle()
    {
        // Apply a solid-red preset to a published layer with a blue stored default,
        // render it, and decode the centre pixel to verify the selected preset is drawn.
        using var client = await HumanApprovedOperation.CreateProposerClientAsync(_fixture);
        await SeedTestLayerStyleAsync(client);
        using var scope = _fixture.Services.CreateScope();
        var layerStyles = scope.ServiceProvider.GetRequiredService<ILayerStyleCatalog>();
        (await layerStyles.SetMapLibreStyleAsync(WebAppFixture.TestLayerId, CircleStyle("#0000ff"))).Should().NotBeNull();
        var catalog = scope.ServiceProvider.GetRequiredService<IStyleCatalog>();
        var presetId = $"journey-solid-red-{Guid.NewGuid():N}";
        (await catalog.CreateStyleAsync(presetId, CircleStyle("#ef2020"), title: "Solid red")).Should().NotBeNull();

        // A feature of the published layer alone at the centre of an otherwise empty window.
        await InsertPointFeatureAsync(WebAppFixture.TestLayerId, CentreX, CentreY);

        var session = await InitializeMcpSessionAsync(client);
        var applied = await ApplyApprovedPresetAsync(client, session, presetId);
        AssertCompletedPresetOperationHandle(applied);

        var renderResult = await RenderLayerMapAsync(new McpSession(client, session), CentreX, CentreY);
        var layer = renderResult.GetProperty("structuredContent").GetProperty("layers")[0];
        layer.GetProperty("styleId").GetString().Should().Be(presetId);
        layer.GetProperty("styleRendering").GetString().Should().Be("applied");

        var png = DecodeInlinedImagePng(renderResult);
        using var bitmap = SKBitmap.Decode(png);
        bitmap.Should().NotBeNull("render_map must return a decodable PNG");
        bitmap.GetPixel(64, 64).Should().Be(new SKColor(239, 32, 32, 255),
            "the centre pixel must carry the applied preset colour, not the layer's stored default style");
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("POST /mcp tools/call honua_render_map")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task AppliedZeroLayerPreset_DrawsNothingInsteadOfTheStoredDefault()
    {
        using var client = await HumanApprovedOperation.CreateProposerClientAsync(_fixture);
        await SeedTestLayerStyleAsync(client);
        using var scope = _fixture.Services.CreateScope();
        var layerStyles = scope.ServiceProvider.GetRequiredService<ILayerStyleCatalog>();
        (await layerStyles.SetMapLibreStyleAsync(WebAppFixture.TestLayerId, CircleStyle("#0000ff"))).Should().NotBeNull();
        var catalog = scope.ServiceProvider.GetRequiredService<IStyleCatalog>();
        var presetId = $"empty-preset-{Guid.NewGuid():N}";
        (await catalog.CreateStyleAsync(presetId, """{"version":8,"sources":{},"layers":[]}""")).Should().NotBeNull();
        await InsertPointFeatureAsync(WebAppFixture.TestLayerId, EmptyCentreX, EmptyCentreY);

        var session = await InitializeMcpSessionAsync(client);
        (await ApplyApprovedPresetAsync(client, session, presetId))
            .GetProperty("status").GetString().Should().Be("Completed");

        var renderResult = await RenderLayerMapAsync(new McpSession(client, session), EmptyCentreX, EmptyCentreY);
        var layer = renderResult.GetProperty("structuredContent").GetProperty("layers")[0];
        layer.GetProperty("styleRendering").GetString().Should().Be("unsupported-style-construct");
        layer.GetProperty("unsupportedStyleConstructs")[0].GetString().Should().Contain("nothing was drawn");

        var png = DecodeInlinedImagePng(renderResult);
        using var bitmap = SKBitmap.Decode(png);
        bitmap.Should().NotBeNull();
        bitmap.GetPixel(64, 64).Alpha.Should().Be(0,
            "an applied style with nothing drawable must not fall back to the stored default or generic paints");
    }

    private const int EmptyCentreX = -40;
    private const int EmptyCentreY = 30;

    private const int CentreX = 40;
    private const int CentreY = -30;

    private async Task InsertPointFeatureAsync(int serviceLayerIndex, int x, int y)
    {
        var schema = _fixture.CurrentSchema ?? throw new InvalidOperationException("Schema was not initialized.");
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            VALUES (@serviceLayerIndex, ST_SetSRID(ST_MakePoint(@x, @y), 4326), jsonb_build_object('name', 'style-render-centre'))
            """;
        command.Parameters.AddWithValue("serviceLayerIndex", serviceLayerIndex);
        command.Parameters.AddWithValue("x", (double)x);
        command.Parameters.AddWithValue("y", (double)y);
        await command.ExecuteNonQueryAsync();
    }

    private static string CircleStyle(string hexColor) => $$$"""
        {"version":8,"sources":{},"layers":[{"id":"points","type":"circle","source":"features",
          "paint":{"circle-radius":8,"circle-color":"{{{hexColor}}}","circle-opacity":1,"circle-stroke-width":0}}]}
        """;

    private static async Task<string> InitializeMcpSessionAsync(HttpClient client)
    {
        using var initializeContent = new StringContent("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{
              "protocolVersion":"2025-03-26","capabilities":{},
              "clientInfo":{"name":"style-render-test","version":"1.0"}}}
            """, Encoding.UTF8, "application/json");
        using var initialize = await client.PostAsync("/mcp", initializeContent);
        initialize.EnsureSuccessStatusCode();
        return initialize.Headers.GetValues("Mcp-Session-Id").Single();
    }

    private readonly record struct McpSession(HttpClient Client, string SessionId);

    private static void AssertCompletedPresetOperationHandle(JsonElement applied)
    {
        applied.GetProperty("status").GetString().Should().Be("Completed");
        applied.GetProperty("operationId").GetString().Should().Be("style.apply-preset");
        applied.GetProperty("operationInstanceId").GetString().Should().NotBeNullOrWhiteSpace();
        applied.GetProperty("correlationId").GetString().Should().NotBeNullOrWhiteSpace();
        applied.GetProperty("auditId").GetString().Should().NotBeNullOrWhiteSpace(
            "the canonical operation runtime writes a durable audit record for the style change");
    }

    private static Task<JsonElement> RenderLayerMapAsync(McpSession session, int centreX, int centreY)
        => CallMcpToolResultAsync(session, "honua_render_map", $$"""
            {"layers":[{"serviceId":"{{WebAppFixture.TestServiceId}}","serviceLayerIndex":{{WebAppFixture.TestLayerId}}}],
             "bbox":[{{centreX - 2}},{{centreY - 2}},{{centreX + 2}},{{centreY + 2}}],"bboxSrid":4326,
             "width":128,"height":128,"transparent":true,"maxInlineBytes":1048576}
            """);

    private static async Task<JsonElement> CallMcpToolAsync(McpSession session, string toolName, string argumentsJson)
        => (await CallMcpToolResultAsync(session, toolName, argumentsJson))
            .GetProperty("structuredContent")
            .Clone();

    private static async Task<JsonElement> CallMcpToolResultAsync(McpSession session, string toolName, string argumentsJson)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent($$$"""
                {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"{{{toolName}}}","arguments":{{{argumentsJson}}}}}
                """, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Mcp-Session-Id", session.SessionId);
        using var response = await session.Client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.TryGetProperty("error", out _).Should().BeFalse(root.ToString());
        var result = root.GetProperty("result");
        result.GetProperty("isError").GetBoolean().Should().BeFalse(result.ToString());
        return result.Clone();
    }

    private static byte[] DecodeInlinedImagePng(JsonElement toolResult)
    {
        var imageMetadata = toolResult.GetProperty("structuredContent").GetProperty("image");
        imageMetadata.GetProperty("inlined").GetBoolean().Should().BeTrue();
        imageMetadata.TryGetProperty("base64", out _).Should().BeFalse(
            "render_map carries inline bytes once in the MCP image content block rather than duplicating base64 in structuredContent");
        var imageBlock = toolResult.GetProperty("content").EnumerateArray()
            .Should().ContainSingle(block => block.GetProperty("type").GetString() == "image")
            .Subject;
        return Convert.FromBase64String(imageBlock.GetProperty("data").GetString()!);
    }

    private static async Task<JsonElement> ProposePresetAsync(HttpClient client, string session, string styleId)
    {
        var styleArgument = $",\"styleId\":\"{styleId}\"";
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent($$"""
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{
                  "name":"honua_apply_style_preset","arguments":{"serviceId":"{{WebAppFixture.TestServiceId}}",
                  "serviceLayerIndex":{{WebAppFixture.TestLayerId}}{{styleArgument}}
                }
                }
                }
                """, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Mcp-Session-Id", session);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.TryGetProperty("error", out _).Should().BeFalse(root.ToString());
        var result = root.GetProperty("result");
        result.GetProperty("isError").GetBoolean().Should().BeTrue(result.ToString());
        return result.GetProperty("structuredContent").Clone();
    }

    private async Task<JsonElement> ApplyApprovedPresetAsync(HttpClient client, string session, string styleId)
    {
        using var scope = _fixture.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<IStyleCatalog>();
        var before = await catalog.GetStylesForLayerAsync(WebAppFixture.TestLayerId);
        var proposal = await ProposePresetAsync(client, session, styleId);
        proposal.GetProperty("code").GetString().Should().Be("failed_precondition");
        proposal.GetProperty("approvalRequired").GetBoolean().Should().BeTrue();
        proposal.GetProperty("proposalId").GetString().Should().NotBeNullOrWhiteSpace();
        (await catalog.GetStylesForLayerAsync(WebAppFixture.TestLayerId))
            .Should().BeEquivalentTo(before, options => options.WithStrictOrdering(),
                "the MCP proposal must not apply the preset before human approval");
        return await HumanApprovedOperation.ApproveAndReadHandleAsync(_fixture, proposal.GetProperty("proposalId").GetString()!);
    }

    private static async Task SeedTestLayerStyleAsync(HttpClient adminClient)
    {
        var request = new LayerStyleUpdateRequest
        {
            MapLibreStyle = JsonSerializer.Deserialize<JsonElement>(BuildDefaultStyleJson())
        };

        using var content = JsonContent.Create(request, LayerStyleJsonContext.Default.LayerStyleUpdateRequest);
        using var response = await adminClient.PutAsync(
            $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/style",
            content);
        response.Be200Ok();
    }

    private static string BuildDefaultStyleJson()
    {
        var layer = new StyleLayerDescriptor(
            WebAppFixture.TestLayerId,
            "Test Layer",
            MetadataV2GeometryType.Point);
        var style = StyleDefaults.BuildDefaultMapLibreStyle(layer);
        return JsonSerializer.Serialize(style);
    }
}
