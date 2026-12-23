// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Admin;

public sealed class AdminLayerConfigurationHost() : SeededMetadataHost(new WebAppFixture()
    .ConfigureWebHost(builder => builder.UseEnvironment("Test")
        .UseSetting("HONUA_DEV_AUTH", "false")
        .UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword)))
{
    public void UpdateGraph(Func<MetadataV2Graph, MetadataV2Graph> update)
    {
        var graph = Application.GetCurrentV2GraphSnapshot().Graph;
        Application.GetService<TestMetadataV2GraphProvider>().SetGraph(
            update(graph) with { Revision = graph.Revision + 1 }, schema: Application.MetadataGraphSchema);
    }

    public async Task<HttpClient> CreateReaderClientAsync()
    {
        var key = await Application.GetService<IAdminApiKeyStore>().CreateAsync(
            $"metadata-reader-{Guid.NewGuid():N}", ["studio:enduser"], null, null, default);
        return Application.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", key.Key));
    }
}

internal static class AdminLayerConfigurationClientExtensions
{
    public static async Task<JsonElement> ReadDataAsync(this HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("data").Clone();
    }

    public static async Task<HttpResponseMessage> PutJsonAsync(this HttpClient client, string path, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await client.PutAsync(path, content);
    }
}
