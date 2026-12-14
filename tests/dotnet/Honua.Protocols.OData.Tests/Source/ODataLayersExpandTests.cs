// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class ODataLayersExpandTests : IClassFixture<ODataProHost>
{
    private const string FeaturesNotExpandable =
        "$expand=Features is not supported on Layers. Read a layer's features from Layers({id})/Features.";

    private readonly HttpClient _client;

    public ODataLayersExpandTests(ODataProHost host) => _client = host.Fixture.Client;

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Layers")]
    public async Task Layers_WithExpandFeatures_IsRefusedNamingTheNavigation()
    {
        var message = await GetRefusalAsync("/odata/Layers?$filter=Id eq 0&$expand=Features");

        message.Should().Be(FeaturesNotExpandable);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Layers({layerId})")]
    public async Task Layer_WithExpandFeatures_IsRefusedLikeTheCollection()
    {
        var message = await GetRefusalAsync("/odata/Layers(0)?$expand=Features($top=2)");

        message.Should().Be(FeaturesNotExpandable);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Layers")]
    public async Task Layers_WithUnknownExpand_IsRefusedNamingTheProperty()
    {
        var message = await GetRefusalAsync("/odata/Layers?$top=1&$expand=Nope");

        message.Should().StartWith("Unknown navigation property 'Nope' in $expand.");
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /odata/$metadata")]
    public async Task Metadata_DeclaresLayersNavigationAsNotExpandable()
    {
        var response = await _client.GetAsync("/odata/$metadata");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var document = XDocument.Parse(await response.Content.ReadAsStringAsync());
        var layersAnnotations = document.Descendants()
            .Single(element => element.Name.LocalName == "Annotations"
                && (string?)element.Attribute("Target") == "Honua.Container/Layers");
        var expandable = layersAnnotations.Descendants()
            .Where(element => element.Name.LocalName == "Annotation"
                && (string?)element.Attribute("Term") == "Capabilities.ExpandRestrictions")
            .Descendants()
            .Single(element => element.Name.LocalName == "PropertyValue"
                && (string?)element.Attribute("Property") == "Expandable");
        ((string?)expandable.Attribute("Bool")).Should().Be("false");
    }

    private async Task<string?> GetRefusalAsync(string path)
    {
        var response = await _client.GetAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        return JsonElement.Parse(text).GetProperty("error").GetProperty("message").GetString();
    }
}
