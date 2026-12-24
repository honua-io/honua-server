// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections.Immutable;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Services;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

public sealed class OgcFeatureStreamWriterTests
{
    public enum FeatureLinks
    {
        Omit,
        Include
    }

    [UnitTheory]
    [InlineData("application/geo+json", FeatureLinks.Omit)]
    [InlineData("application/json", FeatureLinks.Omit)]
    [InlineData("application/geo+json", FeatureLinks.Include)]
    public async Task ExecuteAsync_ProbeRow_PreservesFeatureContractAndReleasesBeforeFinalFlush(
        string format, FeatureLinks links)
    {
        using var services = CreateServices();
        using var body = new TrackingBody();
        var context = CreateContext(body, services);

        await CreateResult(new StreamPage(body), format, links).ExecuteAsync(context);

        body.ReleasedAtFirstWrite.Should().BeTrue();
        using var document = JsonDocument.Parse(body.ToArray());
        var root = document.RootElement;
        root.GetProperty("numberMatched").GetInt32().Should().Be(2);
        root.GetProperty("numberReturned").GetInt32().Should().Be(2);
        root.GetProperty("links").EnumerateArray().Single(link => link.GetProperty("rel").GetString() == "next")
            .GetProperty("href").GetString().Should().Contain("offset=2");
        var features = root.GetProperty("features");
        features.GetArrayLength().Should().Be(2);
        var first = features[0];
        first.GetProperty("id").GetString().Should().Be("part/1");
        first.GetProperty("properties").EnumerateObject().Select(property => property.Name).Should().Equal("name");
        first.GetProperty("properties").GetProperty("name").GetString().Should().Be("Å");
        first.GetProperty("geometry").GetProperty("coordinates").EnumerateArray()
            .Select(value => value.GetDouble()).Should().Equal(20d, 10d);
        first.TryGetProperty("links", out var featureLinks).Should().Be(links == FeatureLinks.Include);
        if (links == FeatureLinks.Include)
        {
            featureLinks[0].GetProperty("href").GetString().Should().Contain("/items/part%2F1");
        }
        features[1].TryGetProperty("id", out _).Should().BeFalse();
        features[1].GetProperty("geometry").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [UnitTest]
    public async Task ExecuteAsync_LimitAtFlushInterval_ReleasesSourceBeforeFinalDrain()
    {
        const int limit = 256;
        using var services = CreateServices();
        using var body = new TrackingBody();
        var context = CreateContext(body, services);
        var result = CreateResult(new StreamPage(body, limit), "application/geo+json", FeatureLinks.Omit);

        await result.ExecuteAsync(context);

        body.ReleasedAtFlush.Should().Equal(false, true);
        using var document = JsonDocument.Parse(body.ToArray());
        var root = document.RootElement;
        root.GetProperty("numberReturned").GetInt32().Should().Be(limit);
        root.GetProperty("features").GetArrayLength().Should().Be(limit);
        root.GetProperty("links").EnumerateArray().Single(link => link.GetProperty("rel").GetString() == "next")
            .GetProperty("href").GetString().Should().Contain("offset=256");
    }

    [UnitTest]
    public async Task ExecuteAsync_RequestAbortedDuringPeriodicFlush_ReleasesSourceWithoutReadingAhead()
    {
        const int limit = 256;
        using var services = CreateServices();
        using var abort = new CancellationTokenSource();
        using var body = new TrackingBody { OnFlush = abort.Cancel };
        var context = CreateContext(body, services);
        context.RequestAborted = abort.Token;
        var result = CreateResult(new StreamPage(body, limit), "application/geo+json", FeatureLinks.Omit);

        Func<Task> execute = () => result.ExecuteAsync(context);
        await execute.Should().ThrowAsync<OperationCanceledException>();

        body.ReleasedAtFlush.Should().Equal(false);
        body.Released.Should().BeTrue();
        body.LastYieldedId.Should().Be(128);
        body.Length.Should().BePositive();
        System.Text.Encoding.UTF8.GetString(body.ToArray()).Should().NotContain("\"numberReturned\"");
    }

    [UnitTest]
    public async Task ExecuteAsync_CompletedResponsePipe_ReleasesCountedPageWithoutReadingAheadOrWritingTrailer()
    {
        using var services = CreateServices();
        using var body = new TrackingBody();
        var context = CreateContext(body, services);
        var writer = SetResponseWriter(context, new FlushResult(isCanceled: false, isCompleted: true));
        var page = new StreamPage(body, 256);
        var source = new CountedSource(page);

        await CreateResult(page with { Counted = source }, "application/geo+json", FeatureLinks.Omit).ExecuteAsync(context);

        context.RequestAborted.IsCancellationRequested.Should().BeFalse();
        body.LastYieldedId.Should().Be(128);
        body.Released.Should().BeTrue();
        source.DisposeCount.Should().Be(1);
        writer.FlushCount.Should().Be(1);
        System.Text.Encoding.UTF8.GetString(writer.Written.Span).Should().NotContain("\"numberReturned\"");
    }

    [UnitTest]
    public async Task ExecuteAsync_CanceledFlushWithOpenPipe_PreservesPageAndProbe()
    {
        using var services = CreateServices();
        using var body = new TrackingBody();
        var context = CreateContext(body, services);
        var writer = SetResponseWriter(context, new FlushResult(isCanceled: true, isCompleted: false));

        await CreateResult(new StreamPage(body, 256), "application/geo+json", FeatureLinks.Omit).ExecuteAsync(context);

        body.LastYieldedId.Should().Be(257);
        body.Released.Should().BeTrue();
        using var document = JsonDocument.Parse(writer.Written);
        document.RootElement.GetProperty("numberMatched").GetInt32().Should().Be(256);
        document.RootElement.GetProperty("numberReturned").GetInt32().Should().Be(256);
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(256);
    }

    [UnitTest]
    public async Task ExecuteAsync_CanceledBeforeFirstRow_DisposesWithoutWritingCollectionPrefix()
    {
        using var body = new TrackingBody();
        var context = new DefaultHttpContext { RequestAborted = new CancellationToken(canceled: true) };
        context.Response.Body = body;
        var result = CreateResult(new StreamPage(body), "application/geo+json", FeatureLinks.Omit);

        Func<Task> execute = () => result.ExecuteAsync(context);
        await execute.Should().ThrowAsync<OperationCanceledException>();
        await context.Response.BodyWriter.FlushAsync();

        body.Released.Should().BeTrue();
        body.Length.Should().Be(0);
    }

    [UnitTheory]
    [InlineData(FeatureLinks.Omit, double.NaN)]
    [InlineData(FeatureLinks.Omit, float.PositiveInfinity)]
    [InlineData(FeatureLinks.Include, double.NaN)]
    public async Task ExecuteAsync_NonFiniteProperty_PreservesSerializerErrorAndReleases(
        FeatureLinks links, object invalidNumber)
    {
        using var services = CreateServices();
        using var body = new TrackingBody();
        var context = CreateContext(body, services);
        var result = CreateResult(new StreamPage(body, Value: invalidNumber), "application/geo+json", links);

        Func<Task> execute = () => result.ExecuteAsync(context);
        await execute.Should().ThrowAsync<ArgumentException>();
        body.Released.Should().BeTrue();
    }

    [UnitTest]
    public async Task ExecuteAsync_CountedStream_UsesProbeAndReleasesAdmissionBeforeFinalDrain()
    {
        using var services = CreateServices();
        using var body = new TrackingBody();
        var context = CreateContext(body, services);
        var source = new CountedSource(new StreamPage(body, Value: "counted"));
        body.OnFlush = () => source.Disposed.Should().BeTrue();
        var page = new StreamPage(body) { Counted = source };

        await CreateResult(page, "application/geo+json", FeatureLinks.Omit).ExecuteAsync(context);

        source.Disposed.Should().BeTrue();
        body.ReleasedAtFirstWrite.Should().BeTrue();
        using var doc = JsonDocument.Parse(body.ToArray());
        var response = doc.RootElement;
        response.GetProperty("numberReturned").GetInt32().Should().Be(2);
        response.GetProperty("features")[0].GetProperty("properties").GetProperty("name").GetString().Should().Be("counted");
        response.GetProperty("links").EnumerateArray().Should().Contain(link => link.GetProperty("rel").GetString() == "next");
    }

    [UnitTest]
    public async Task ExecuteAsync_AbortedCountedStream_ReleasesAdmissionWithoutWritingPrefix()
    {
        using var body = new TrackingBody();
        var context = new DefaultHttpContext { RequestAborted = new CancellationToken(canceled: true) };
        context.Response.Body = body;
        var source = new CountedSource(new StreamPage(body));
        var page = new StreamPage(body) { Counted = source };
        var result = CreateResult(page, "application/geo+json", FeatureLinks.Omit);

        Func<Task> execute = () => result.ExecuteAsync(context);
        await execute.Should().ThrowAsync<OperationCanceledException>();

        source.Disposed.Should().BeTrue();
        body.Released.Should().BeTrue();
        body.Length.Should().Be(0);
    }

    [UnitTest]
    public async Task AttachCountedPageAsync_SmallPage_ReleasesBeforeBufferedFallback()
    {
        using var body = new TrackingBody();
        await using var page = new CountedSource(new StreamPage(body, 200));
        var response = Substitute.For<HttpResponse>();

        await OgcFeaturesQueryHandler.AttachCountedPageAsync(response, page);

        page.Disposed.Should().BeTrue();
        response.DidNotReceive().RegisterForDisposeAsync(page);
    }

    [UnitTest]
    public async Task AttachCountedPageAsync_StreamReplacedBeforeExecution_RegistersCleanup()
    {
        using var body = new TrackingBody();
        await using var page = new CountedSource(new StreamPage(body, 201));
        var response = Substitute.For<HttpResponse>();

        await OgcFeaturesQueryHandler.AttachCountedPageAsync(response, page);

        page.Disposed.Should().BeFalse();
        response.Received(1).RegisterForDisposeAsync(page);
    }

    [UnitTest]
    public async Task AttachCountedPageAsync_RegistrationFails_ReleasesAdmission()
    {
        using var body = new TrackingBody();
        await using var page = new CountedSource(new StreamPage(body, 201));
        var response = Substitute.For<HttpResponse>();
        response.When(r => r.RegisterForDisposeAsync(page)).Do(_ => throw new InvalidOperationException());

        Func<Task> attach = () => OgcFeaturesQueryHandler.AttachCountedPageAsync(response, page).AsTask();

        await attach.Should().ThrowAsync<InvalidOperationException>();
        page.Disposed.Should().BeTrue();
    }

    private sealed class CountedSource(StreamPage page) : ICountedFeaturePage
    {
        public long TotalCount => page.Limit;
        public bool Disposed => DisposeCount != 0;
        public int DisposeCount { get; private set; }
        public IAsyncEnumerable<Feature> StreamWithProbeAsync(CancellationToken cancellationToken = default) =>
            Rows(page, cancellationToken);

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    private static ServiceProvider CreateServices() => new ServiceCollection()
        .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build()).BuildServiceProvider();

    private static DefaultHttpContext CreateContext(Stream body, IServiceProvider services)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.org");
        context.Response.Body = body;
        return context;
    }

    private sealed record StreamPage(TrackingBody Body, int Limit = 2, object? Value = null)
    {
        internal ICountedFeaturePage? Counted { get; init; }
    }

    private static OgcFeaturesQueryHandler.StreamingItemsResult CreateResult(
        StreamPage page, string format, FeatureLinks links)
    {
        var limit = page.Limit;
        var store = Substitute.For<IStreamingFeatureStore>();
        store.StreamFeaturesAsync(0, Arg.Is<FeatureQuery>(query => query.Limit == limit + 1), Arg.Any<CancellationToken>())
            .Returns(Rows(page));
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new() { Name = "code", Type = MetadataV2FieldType.String, SemanticRoles = ["id.primary"], Hidden = true },
                new() { Name = "name", Type = MetadataV2FieldType.String },
                new() { Name = "secret", Type = MetadataV2FieldType.String, Hidden = true }
            ]
        };
        var limits = Options.Create(new LimitsOptions());
        var geometry = new OgcFeaturesGeometryServices(
            new GeometryService(limits), Substitute.For<ICoordinateTransformService>(), limits);
        return new OgcFeaturesQueryHandler.StreamingItemsResult(
            store, resource, 0, new FeatureQuery(), "places", AxisOrder.NorthEast, geometry,
            projectedProperties: null, outputFormat: format, streamBasePath: "/ogc/features/collections/places/items",
            effectiveLimit: limit, effectiveOffset: 0, maxOffset: Math.Max(100, limit),
            includeFeatureLinks: links == FeatureLinks.Include,
            numberMatched: limit, crsUri: "http://www.opengis.net/def/crs/EPSG/0/4326", requestCancellationToken: default)
        {
            CountedPage = page.Counted
        };
    }

    private static async IAsyncEnumerable<Feature> Rows(
        StreamPage page,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (body, limit, value) = page;
        try
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            yield return Feature.Create(1, new WKBWriter().Write(new Point(10, 20)),
                ImmutableDictionary<string, object?>.Empty.Add("code", "part/1").Add("name", value ?? "Å").Add("secret", "private"));
            yield return Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("code", 1.5));
            for (var id = 3; id <= limit + 1; id++)
            {
                body.LastYieldedId = id;
                yield return Feature.Create(id, null, ImmutableDictionary<string, object?>.Empty);
            }

            throw new InvalidOperationException("Read past the next-page probe.");
        }
        finally
        {
            body.Released = true;
        }
    }

    private static TrackingWriter SetResponseWriter(HttpContext context, FlushResult firstFlush)
    {
        var writer = new TrackingWriter(firstFlush);
        var feature = Substitute.For<IHttpResponseBodyFeature>();
        feature.Writer.Returns(writer);
        context.Features.Set(feature);
        return writer;
    }

    private sealed class TrackingWriter(FlushResult firstFlush) : PipeWriter
    {
        private readonly ArrayBufferWriter<byte> _buffer = new();
        public ReadOnlyMemory<byte> Written => _buffer.WrittenMemory;
        public int FlushCount { get; private set; }
        public override Memory<byte> GetMemory(int sizeHint = 0) => _buffer.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => _buffer.GetSpan(sizeHint);
        public override void Advance(int bytes) => _buffer.Advance(bytes);
        public override void CancelPendingFlush() => throw new NotSupportedException();
        public override void Complete(Exception? exception = null) => throw new NotSupportedException();
        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(++FlushCount == 1 ? firstFlush : default);
    }

    private sealed class TrackingBody : MemoryStream
    {
        public Action? OnFlush { get; set; }
        public int LastYieldedId { get; set; }
        public bool Released { get; set; }
        public bool? ReleasedAtFirstWrite { get; private set; }

        public List<bool> ReleasedAtFlush { get; } = [];

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            ReleasedAtFlush.Add(Released);
            OnFlush?.Invoke();
            return base.FlushAsync(cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReleasedAtFirstWrite ??= Released;
            return base.WriteAsync(buffer, cancellationToken);
        }
    }
}
