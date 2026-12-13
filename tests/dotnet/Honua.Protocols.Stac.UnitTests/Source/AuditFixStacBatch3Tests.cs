// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Stac;
using Honua.Protocols.Stac.Models;
using Honua.Protocols.Stac.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Stac;

/// <summary>
/// Regression tests for STAC Batch 3 audit fixes (OGC-02).
/// </summary>
public sealed class AuditFixStacBatch3Tests
{
    [UnitTest]
    public async Task UnboundSearchIds_HonorsDeclaredStacIdField_AndRejectsFalseNumericObjectIdMatches_OGC02()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-scenes",
                "scenes",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "scene_id", Type = MetadataV2FieldType.String, Nullable = false },
                    new MetadataV2Field { Name = "acq_time", Type = MetadataV2FieldType.DateTime, Nullable = false }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true },
                temporal: new MetadataV2ObjectTemporal { StartTimeField = "acq_time" },
                extensions: new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
                {
                    ["stac"] = JsonElement.Parse("""{"idField":"scene_id"}""")
                })
            .AddService("svc-stac", "stac-svc", protocols: [ServiceProtocols.Stac], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication(
                "pub-scenes",
                "svc-stac",
                "res-scenes",
                layerIndex: 7,
                serviceLocalId: "scenes",
                publicationType: MetadataV2LayerType.StacCollection)
            .BuildProvider();

        var sceneFeature = Feature.Create(
            1,
            null,
            ImmutableDictionary<string, object?>.Empty
                .Add("scene_id", "SCENE-42")
                .Add("acq_time", new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero)));

        var capturedSql = new List<string>();
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var q = call.ArgAt<FeatureQuery>(1);
                var sql = q.SqlFilter?.Sql ?? string.Empty;
                capturedSql.Add(sql);
                var parameters = q.SqlFilter?.Parameters ?? [];
                var matched = new List<Feature>();
                if (sql.Contains("scene_id", StringComparison.OrdinalIgnoreCase) &&
                    parameters.Count > 0 &&
                    parameters[0] is string[] idArr &&
                    idArr.Contains("SCENE-42", StringComparer.Ordinal))
                {
                    matched.Add(sceneFeature);
                }
                else if (sql.Contains("objectid = ANY", StringComparison.OrdinalIgnoreCase) &&
                         parameters.Count > 1 &&
                         parameters[1] is long[] objIds &&
                         objIds.Contains(1L))
                {
                    // Simulate DB returning objectid=1 even though its published STAC ID is "SCENE-42".
                    matched.Add(sceneFeature);
                }

                return Task.FromResult(QueryResult<Feature>.Create(matched.Count, matched.ToImmutableArray()));
            });

        var executeSearch = typeof(SearchEndpoints).GetMethod("ExecuteSearchAsync", BindingFlags.Static | BindingFlags.NonPublic);
        executeSearch.Should().NotBeNull();

        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.RequireTenantId(out Arg.Any<string?>(), out Arg.Any<string?>())
            .Returns(call => { call[0] = "default"; call[1] = null; return true; });

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(tenantContext);
        services.AddSingleton(Options.Create(new LimitsOptions()));
        services.AddSingleton(Options.Create(new StacOptions()));
        services.AddValidationServices();
        var sp = services.BuildServiceProvider();

        var filterProcessor = new Cql2FilterProcessor(
            Substitute.For<IFilterExpressionService>(),
            Substitute.For<ICrsRegistry>());
        var geomService = Substitute.For<IGeometryService>();

        // Case 1: Searching by declared scene_id="SCENE-42" must emit scene_id predicate and return 1 item.
        var capturingLogger = new CapturingLogger();
        var ctx1 = CreateContext(sp);
        var req1 = new StacSearchRequest
        {
            Collections = ImmutableArray.Create("scenes"),
            Ids = ImmutableArray.Create("SCENE-42"),
            Limit = 10
        };
        var res1 = await (Task<IResult>)executeSearch!.Invoke(
            null,
            [req1, 0, ctx1, reader, geomService, filterProcessor, false, capturingLogger, true, null])!;
        await res1.ExecuteAsync(ctx1);
        ctx1.Response.StatusCode.Should().Be(200, string.Join(" | ", capturingLogger.Entries));
        ctx1.Response.Body.Position = 0;
        using (var doc1 = await JsonDocument.ParseAsync(ctx1.Response.Body))
        {
            var features = doc1.RootElement.GetProperty("features").EnumerateArray().ToArray();
            features.Should().ContainSingle();
            features[0].GetProperty("id").GetString().Should().Be("SCENE-42");
        }
        capturedSql.Last().Should().Contain("scene_id");

        // Case 2: Searching by numeric objectid "1" must NOT false-match the feature whose published STAC ID is "SCENE-42".
        var ctx2 = CreateContext(sp);
        var req2 = new StacSearchRequest
        {
            Collections = ImmutableArray.Create("scenes"),
            Ids = ImmutableArray.Create("1"),
            Limit = 10
        };
        var res2 = await (Task<IResult>)executeSearch.Invoke(
            null,
            [req2, 0, ctx2, reader, geomService, filterProcessor, false, NullLogger.Instance, true, null])!;
        await res2.ExecuteAsync(ctx2);
        ctx2.Response.StatusCode.Should().Be(200);
        ctx2.Response.Body.Position = 0;
        using (var doc2 = await JsonDocument.ParseAsync(ctx2.Response.Body))
        {
            doc2.RootElement.GetProperty("features").GetArrayLength().Should().Be(0);
            doc2.RootElement.GetProperty("numberMatched").GetInt64().Should().Be(0);
        }
    }

    private static DefaultHttpContext CreateContext(IServiceProvider sp)
    {
        var ctx = new DefaultHttpContext { RequestServices = sp };
        ctx.Request.Scheme = "https";
        ctx.Request.Host = new HostString("example.test");
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/stac/search";
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add($"{logLevel}: {formatter(state, exception)} {exception}");
    }
}
