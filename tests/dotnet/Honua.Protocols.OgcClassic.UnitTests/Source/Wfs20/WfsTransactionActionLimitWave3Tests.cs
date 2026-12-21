// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Query;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed class WfsTransactionActionLimitWave3Tests
{
    private static readonly XNamespace Ows = "http://www.opengis.net/ows/1.1";

    [UnitTest]
    public void ExceedsTransactionActionLimit_ZeroMatchDeleteElementsOverLimit_ReturnsTrue()
    {
        var limits = new EditLimits { MaxEditsPerTransaction = 3 };
        var atLimit = XElement.Parse(BuildZeroMatchDeleteTransaction(3));
        var overLimit = XElement.Parse(BuildZeroMatchDeleteTransaction(4));

        Wfs20Handler.ExceedsTransactionActionLimit(atLimit, limits).Should().BeFalse();
        Wfs20Handler.ExceedsTransactionActionLimit(overLimit, limits).Should().BeTrue();
    }

    [UnitTest]
    public Task HandleTransactionAsync_ZeroMatchDeleteActionsExceedingLimit_Returns400BeforeQueryingReader()
        => AssertEditCountRefusedBeforeQueryingAsync(
            new EditLimits { MaxEditsPerTransaction = 3, MaxFeaturesPerEdit = 2 },
            BuildZeroMatchDeleteTransaction(4));

    // The edit-count refusal proves the document was parsed instead of being refused for its XML size.
    [UnitTheory]
    [InlineData(0)]
    [InlineData(1_200_000)]
    public Task HandleTransactionAsync_AuthenticatedTransactionOverTheQueryXmlLimits_IsParsed(int paddingBytes)
    {
        var limits = new EditLimits();
        var xml = BuildZeroMatchDeleteTransaction(BoundedDepthXmlReader.DefaultMaxElementCount)
            .Replace("</wfs:Transaction>", $"<!--{new string('a', paddingBytes)}--></wfs:Transaction>", StringComparison.Ordinal);

        return AssertEditCountRefusedBeforeQueryingAsync(limits, xml);
    }

    private static async Task AssertEditCountRefusedBeforeQueryingAsync(EditLimits editLimits, string xml)
    {
        var reader = Substitute.For<IFeatureReader>();
        var writer = Substitute.For<IFeatureWriter>();
        var metadata = Substitute.For<IMetadataV2GraphProvider>();
        var limits = new LimitsOptions { Edits = editLimits };

        var queryServices = new Wfs20QueryServices(
            reader,
            metadata,
            Substitute.For<IFilterExpressionService>(),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            Substitute.For<IQueryProcessor>(),
            Options.Create(new Wfs20Options()),
            Substitute.For<IConfiguration>());
        var coordinateTransform = Substitute.For<ICoordinateTransformService>();
        var editServices = new Wfs20EditServices(
            writer,
            new Wfs20EditParameterAdapter(NullLogger<Wfs20EditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>()),
            Options.Create(limits));
        var spatialServices = new Wfs20SpatialServices(
            new OgcFeaturesGeometryServices(
                Substitute.For<IGeometryService>(),
                coordinateTransform,
                Options.Create(limits)),
            coordinateTransform,
            Substitute.For<ICrsRegistry>());
        var handler = new Wfs20Handler(NullLogger<Wfs20Handler>.Instance, queryServices, new Lazy<Wfs20EditServices>(editServices), spatialServices);

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Options.Create(limits))
            .BuildServiceProvider();
        var bytes = Encoding.UTF8.GetBytes(xml);
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity("Test")),
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/wfs";
        context.Request.ContentType = "application/xml";
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        context.Response.Body = new MemoryStream();

        var result = await handler.HandleTransactionAsync(context, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        context.Response.Body.Position = 0;
        using var responseReader = new StreamReader(context.Response.Body);
        var responseXml = await responseReader.ReadToEndAsync();
        var exception = XDocument.Parse(responseXml).Descendants(Ows + "Exception").Single();
        exception.Attribute("exceptionCode")!.Value.Should().Be("InvalidParameterValue");
        exception.Attribute("locator")!.Value.Should().Be("Transaction");
        exception.Element(Ows + "ExceptionText")!.Value.Should()
            .Contain($"Transaction exceeds the maximum of {editLimits.MaxEditsPerTransaction} edits.");

        await reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
        await metadata.DidNotReceiveWithAnyArgs().GetCurrentAsync(default);
    }

    private static string BuildZeroMatchDeleteTransaction(int actionCount)
    {
        var deletes = string.Concat(Enumerable.Range(0, actionCount)
            .Select(index =>
                $"<wfs:Delete typeName=\"test:Layer\"><fes:Filter><fes:ResourceId rid=\"test.Layer.{index}\" /></fes:Filter></wfs:Delete>"));
        return "<wfs:Transaction service=\"WFS\" version=\"2.0.0\" "
            + "xmlns:wfs=\"http://www.opengis.net/wfs/2.0\" "
            + "xmlns:fes=\"http://www.opengis.net/fes/2.0\" "
            + "xmlns:test=\"http://honua.io/wfs/test\">"
            + deletes
            + "</wfs:Transaction>";
    }
}
