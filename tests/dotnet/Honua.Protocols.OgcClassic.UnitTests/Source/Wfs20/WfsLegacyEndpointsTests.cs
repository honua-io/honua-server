// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed class WfsLegacyEndpointsTests
{
    [UnitTheory]
    [InlineData("DuckDB")]
    [InlineData("MySQL")]
    [InlineData("MariaDB")]
    public void Wfs11_GetCapabilities_ReadOnlyProvider_AdvertisesQueryOnly(string provider)
    {
        // These are the exact capability contracts returned by the shipping
        // DuckDB and MySQL/MariaDB feature readers registered in the WFS runtime.
        var capabilities = provider == "DuckDB"
            ? FeatureProviderCapabilities.ReadOnlyAnalytical
            : FeatureProviderCapabilities.ReadOnlyMySql;
        var reader = Substitute.For<IFeatureReader, IFeatureDataProvider>();
        ((IFeatureDataProvider)reader).Capabilities.Returns(capabilities);
        var content = Wfs20HandlerTestFactory.Create(reader, Substitute.For<IFeatureWriter>()).BuildWfs11Capabilities(
            "https://owned.example/wfs", Array.Empty<FeatureType>(), new MetadataV2ObjectMetadata());
        XNamespace wfs = "http://www.opengis.net/wfs";
        var featureTypeList = XElement.Parse(content).Element(wfs + "FeatureTypeList")!;
        var operations = featureTypeList.Element(wfs + "Operations")!;
        operations.Elements(wfs + "Operation").Select(element => element.Value)
            .Should().Equal("Query");
    }

    [UnitTest]
    public void Wfs11_GetCapabilities_UnknownReader_DoesNotAssumeWriteSupport()
    {
        var reader = Substitute.For<IFeatureReader>();
        var content = Wfs20HandlerTestFactory.Create(reader, Substitute.For<IFeatureWriter>()).BuildWfs11Capabilities(
            "https://owned.example/wfs", Array.Empty<FeatureType>(), new MetadataV2ObjectMetadata());
        XNamespace wfs = "http://www.opengis.net/wfs";
        XElement.Parse(content).Element(wfs + "FeatureTypeList")!
            .Element(wfs + "Operations")!.Elements(wfs + "Operation").Select(element => element.Value)
            .Should().Equal("Query");
    }

    [UnitTest]
    public void Wfs11_GetCapabilities_UpdateOnlyProvider_DoesNotAdvertiseInsertOrDelete()
    {
        var reader = Substitute.For<IFeatureReader, IFeatureDataProvider>();
        ((IFeatureDataProvider)reader).Capabilities.Returns(new FeatureProviderCapabilities
        {
            Edits = new FeatureProviderEditCapabilities { SupportsUpdate = true }
        });
        var content = Wfs20HandlerTestFactory.Create(reader, Substitute.For<IFeatureWriter>()).BuildWfs11Capabilities(
            "https://owned.example/wfs", Array.Empty<FeatureType>(), new MetadataV2ObjectMetadata());
        XNamespace wfs = "http://www.opengis.net/wfs";
        XElement.Parse(content).Element(wfs + "FeatureTypeList")!
            .Element(wfs + "Operations")!.Elements(wfs + "Operation").Select(element => element.Value)
            .Should().Equal("Query", "Update");
    }

    [UnitTheory]
    [InlineData("DuckDB")]
    [InlineData("MySQL")]
    [InlineData("MariaDB")]
    public async Task Wfs10_GetCapabilities_ReadOnlyProvider_AdvertisesQueryOnly(string provider)
    {
        var capabilities = provider == "DuckDB"
            ? FeatureProviderCapabilities.ReadOnlyAnalytical
            : FeatureProviderCapabilities.ReadOnlyMySql;
        var reader = Substitute.For<IFeatureReader, IFeatureDataProvider>();
        ((IFeatureDataProvider)reader).Capabilities.Returns(capabilities);

        var content = await CreateWfs10CapabilitiesAsync(reader);

        ReadWfs10OperationNames(content).Should().Equal("Query");
    }

    [UnitTest]
    public async Task Wfs10_GetCapabilities_UnknownReader_DoesNotAssumeWriteSupport()
    {
        var reader = Substitute.For<IFeatureReader>();

        var content = await CreateWfs10CapabilitiesAsync(reader);

        ReadWfs10OperationNames(content).Should().Equal("Query");
    }

    [UnitTest]
    public async Task Wfs10_GetCapabilities_UpdateOnlyProvider_DoesNotAdvertiseInsertOrDelete()
    {
        var reader = Substitute.For<IFeatureReader, IFeatureDataProvider>();
        ((IFeatureDataProvider)reader).Capabilities.Returns(new FeatureProviderCapabilities
        {
            Edits = new FeatureProviderEditCapabilities { SupportsUpdate = true }
        });

        var content = await CreateWfs10CapabilitiesAsync(reader);

        ReadWfs10OperationNames(content).Should().Equal("Query", "Update");
    }

    [UnitTheory]
    [InlineData("1.0.0")]
    [InlineData("1.1.0")]
    public async Task CreateLegacyWfsFailure_ServiceUnavailable_Returns503WithRetryAfter(string version)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        var result = Wfs20Handler.CreateLegacyWfsFailure(
            version,
            new ServiceUnavailableException("Database query slot timed out.", retryAfterSeconds: 4),
            "Failed to process GetFeature request.");
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().Be("4");
        context.Response.Body.Position = 0;
        var xml = await new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEndAsync();
        xml.Should().Contain("NoApplicableCode").And.NotContain("query slot");
    }

    private static string[] ReadWfs10OperationNames(string xml)
    {
        XNamespace wfs = "http://www.opengis.net/wfs";
        return XElement.Parse(xml).Element(wfs + "FeatureTypeList")!
            .Element(wfs + "Operations")!.Elements()
            .Select(element => element.Name.LocalName)
            .ToArray();
    }

    private static async Task<string> CreateWfs10CapabilitiesAsync(IFeatureReader reader)
    {
        var graphProvider = new StaticGraphProvider(
            new MetadataV2GraphSnapshot(new MetadataV2Graph(), "\"test\"", DateTimeOffset.UtcNow));
        var queryServices = new Wfs20QueryServices(
            reader,
            graphProvider,
            Substitute.For<IFilterExpressionService>(),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            Substitute.For<IQueryProcessor>(),
            Options.Create(new Wfs20Options()),
            Substitute.For<IConfiguration>());
        var handler = Wfs20HandlerTestFactory.Create(queryServices, Substitute.For<IFeatureWriter>());
        return await handler.HandleLegacyGetCapabilitiesAsync(new DefaultHttpContext(), "1.0.0", "https://owned.example/wfs");
    }

    private sealed class StaticGraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(snapshot);
    }
}
