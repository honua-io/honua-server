// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Collection("Database.GeoServicesMapServer")]
[Protocol(TestProtocols.MapServer)]
public sealed class MapServerExportValidationTests : MapServerEndpointTestBase
{
    private const string ExportPath = $"/rest/services/{WebAppFixture.TestServiceId}/MapServer/export";
    private readonly IResourceValidator _validator = Substitute.For<IResourceValidator>();

    public MapServerExportValidationTests() => Fixture.ReplaceService(_validator);

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task Export_Get_UsesValidatedSnapshotWhenCatalogChanges()
    {
        var snapshot = Fixture.GetCurrentV2GraphSnapshot();
        var service = snapshot.Graph.Services.Single(candidate => candidate.Metadata.Id == "svc-test-map");
        _validator.ValidateServiceV2Async(Arg.Any<string>(), ServiceProtocols.MapServer, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(service, snapshot));
        Fixture.MutateV2Graph(graph => graph with
        {
            Revision = graph.Revision + 1,
            Publications = graph.Publications
                .Where(layer => layer.ServiceId != service.Metadata.Id || layer.LayerIndex != 0).ToArray(),
        });

        await AssertSingleValidationExportAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task Export_Get_ResolvesLayersWithoutRevalidatingWhenSnapshotMissing()
    {
        var snapshot = Fixture.GetCurrentV2GraphSnapshot();
        var service = snapshot.Graph.Services.Single(candidate => candidate.Metadata.Id == "svc-test-map");
        _validator.ValidateServiceV2Async(Arg.Any<string>(), ServiceProtocols.MapServer, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(service));

        await AssertSingleValidationExportAsync();
    }

    private async Task AssertSingleValidationExportAsync()
    {
        using var response = await Fixture.Client.GetAsync(
            $"{ExportPath}?bbox=-180,-90,180,90&size=32,32&layers=show:0&format=png&f=image");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        await _validator.Received(1).ValidateServiceV2Async(
            Arg.Any<string>(), ServiceProtocols.MapServer, Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("POST /rest/services/{serviceId}/MapServer/export")]
    public async Task Export_Post_RevalidatesServiceLimitsAfterReadingForm()
    {
        var snapshot = Fixture.GetCurrentV2GraphSnapshot();
        var service = snapshot.Graph.Services.Single(candidate => candidate.Metadata.Id == "svc-test-map");
        var restricted = service with { Settings = new MetadataV2ServiceSettings { MaxImageWidth = 16 } };
        _validator.ValidateServiceV2Async(Arg.Any<string>(), ServiceProtocols.MapServer, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(service, snapshot), ResourceValidationResult.Success(restricted));
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["bbox"] = "-180,-90,180,90",
            ["size"] = "32,32",
            ["f"] = "image",
        });

        using var response = await Fixture.Client.PostAsync(ExportPath, form);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("exceeds the service maximum");
    }
}
