// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoservicesImportServiceScanTests
{
    private static readonly GeoservicesDiscoveryRequest AnswersRequest = new()
    {
        ServiceUrl = "https://example.com/server/rest/services/Parcels/FeatureServer",
        TimeoutSeconds = 5
    };

    [Fact]
    public async Task ScanSourceAsync_NullLayerMembers_KeepsTheLayer()
    {
        var service = CreateService(new ScanAnswers(_ => """
            {"id":0,"name":"Parcels","extent":null,"spatialReference":null,"sourceSpatialReference":null,"drawingInfo":null}
            """));

        var artifact = await service.ScanSourceAsync(AnswersRequest);

        artifact.Resources.Should().HaveCount(2);
        artifact.ScanCompleteness.Warnings.Should().NotContain(warning => warning.StartsWith("Failed to scan", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ScanSourceAsync_OneLayerTimesOut_ReportsItAndKeepsTheOthers()
    {
        var service = CreateService(new ScanAnswers(id => id == 0
            ? throw new OperationCanceledException()
            : """{"id":1,"name":"Roads"}"""));

        var artifact = await service.ScanSourceAsync(AnswersRequest);

        artifact.Resources.Should().ContainSingle().Which.Name.Should().Be("Roads");
        artifact.ScanCompleteness.Warnings.Should().Contain("Failed to scan layer 0.");
    }

    [Fact]
    public async Task ScanSourceAsync_EmptyServiceDescription_UsesTheServiceNameAsTitle()
    {
        var service = CreateService(new ScanAnswers(id => $$"""{"id":{{id}},"name":"Layer {{id}}"}"""));

        var artifact = await service.ScanSourceAsync(AnswersRequest);

        artifact.Containers.Should().ContainSingle().Which.Title.Should().Be("Parcels");
    }

    private sealed class ScanAnswers(Func<int, string> layer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var name = request.RequestUri!.Segments[^1];
            var body = name switch
            {
                "query" => """{"count":1}""",
                _ when int.TryParse(name, out var id) => layer(id),
                _ => """{"serviceDescription":"","layers":[{"id":0,"name":"Parcels"},{"id":1,"name":"Roads"}]}"""
            };
            return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
