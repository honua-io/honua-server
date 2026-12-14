// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Temporal.Abstractions;
using Honua.Core.Features.Temporal.Domain;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Cql2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.StaticMap;
using Honua.Server.Features.Streaming;
using Honua.Server.Features.Styling;
using Honua.Server.Features.Styling.Sld;
using Honua.Server.Features.Temporal;
using Honua.Server.Tests.Infrastructure.Telemetry;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests;

[Protocol(TestProtocols.Admin)]
public sealed class AuditFixServer_Batch2TemporalStreamingStylingTests
{
    [UnitTest]
    [Operation(Operations.Configuration)]
    public void SCN01_StreamSubscriptionFilter_OutOfRangeEpochMsDoesNotThrowOrPoisonBroadcast()
    {
        using var manager = new FeatureStreamSessionManager(
            Options.Create(new FeatureStreamOptions()),
            NullLogger<FeatureStreamSessionManager>.Instance,
            TestTelemetry.CreateFeatureStreamMetrics());

        var temporalFilter = new StreamSubscriptionFilter(
            temporalFilter: new StreamTemporalFilter(
                StartField: "observed_at",
                EndField: null,
                Start: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                End: null));
        using var s1 = manager.CreateSession("SSE", "temporal-sub", temporalFilter);
        using var s2 = manager.CreateSession("SSE", "unfiltered-sub", null);

        var envelope = new FeatureStreamEnvelope
        {
            EventId = "evt-poison-1",
            Cursor = 1,
            LayerId = 1,
            ServiceId = "svc-1",
            ObjectId = 10,
            Operation = "create",
            Protocol = "ogc-features",
            RequestId = "req-1",
            Timestamp = DateTimeOffset.UtcNow,
        };

        var message = FeatureStreamMessage.Data(
            envelope,
            geometryEnvelope: null,
            propertiesJson: "{\"observed_at\":1700000000000000}");

        var act = () => manager.Broadcast(message);

        act.Should().NotThrow();
        s1.Reader.TryRead(out _).Should().BeFalse("out-of-range epoch milliseconds must evaluate as non-matching");
        s2.Reader.TryRead(out var delivered).Should().BeTrue("subsequent subscriber must still receive broadcast");
        delivered.Envelope.EventId.Should().Be("evt-poison-1");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void SCN02_ControlSubscription_LiveSendDoesNotAdvanceLastPolledCursor()
    {
        using var manager = new FeatureStreamSessionManager(
            Options.Create(new FeatureStreamOptions()),
            NullLogger<FeatureStreamSessionManager>.Instance,
            TestTelemetry.CreateFeatureStreamMetrics());

        using var session = manager.TryCreateSession("WebSocket", "ws-client", filter: null, addDefaultSubscription: false)!;
        session.Should().NotBeNull();
        var added = manager.TryAddSubscription(session.SessionId, "ctrl-1", filter: null, paused: false);
        added.Result.Should().Be(AddSubscriptionResult.Added);

        // Set initial swept floor to 10.
        manager.TryAdvanceSubscriptionPollCursor(session.SessionId, "ctrl-1", added.Generation, 10).Should().BeTrue();

        // Live broadcast delivers out-of-order cursor 12 while cursor 11 has not yet been swept.
        manager.TryMarkSubscriptionLiveDelivered(session.SessionId, "ctrl-1", added.Generation, 12).Should().BeTrue();

        var pollable = manager.GetActivePollableSubscriptions(session.SessionId).Should().ContainSingle().Subject;
        pollable.LastPolledCursor.Should().Be(10, "live delivery of cursor 12 must not advance the durable poll floor past unswept cursor 11");
        pollable.DeliveredWindow.Should().NotBeNull();
        pollable.DeliveredWindow!.IsHandled(12).Should().BeTrue("cursor 12 was already delivered live");
        pollable.DeliveredWindow.IsHandled(11).Should().BeFalse("unswept cursor 11 must still be deliverable on next durable poll");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void SCN03_SldStyleConverter_RejectsNonFiniteDashArrayAndOverflowingTextOffset()
    {
        const string sld = """
            <?xml version="1.0" encoding="UTF-8"?>
            <StyledLayerDescriptor version="1.0.0"
                xmlns="http://www.opengis.net/sld"
                xmlns:ogc="http://www.opengis.net/ogc">
              <NamedLayer>
                <Name>roads</Name>
                <UserStyle>
                  <FeatureTypeStyle>
                    <Rule>
                      <Name>non-finite-rule</Name>
                      <LineSymbolizer>
                        <Stroke>
                          <CssParameter name="stroke">#000000</CssParameter>
                          <CssParameter name="stroke-dasharray">NaN 4</CssParameter>
                        </Stroke>
                      </LineSymbolizer>
                      <TextSymbolizer>
                        <Label><ogc:PropertyName>name</ogc:PropertyName></Label>
                        <Font>
                          <CssParameter name="font-size">1e-308</CssParameter>
                        </Font>
                        <LabelPlacement>
                          <PointPlacement>
                            <Displacement>
                              <DisplacementX>1e308</DisplacementX>
                              <DisplacementY>1e308</DisplacementY>
                            </Displacement>
                          </PointPlacement>
                        </LabelPlacement>
                      </TextSymbolizer>
                    </Rule>
                  </FeatureTypeStyle>
                </UserStyle>
              </NamedLayer>
            </StyledLayerDescriptor>
            """;

        var converter = new SldStyleConverter();
        var act = () => converter.Convert(sld);

        var result = act.Should().NotThrow().Subject;
        result.MapLibreLayersJson.Should().NotBeNullOrWhiteSpace();
        result.MapLibreLayersJson.Should().NotContain("NaN").And.NotContain("Infinity");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task SCN04_TemporalHistoryEndpoints_BlocksCrossTenantScopedAdminAcrossAll6Endpoints()
    {
        var tenantBService = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "svc-tenant-b",
                Name = "svc-tenant-b",
                Tenant = "tenant-b",
            },
            Protocols = [ServiceProtocols.FeatureServer],
        };
        var tenantBResource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "res-tenant-b",
                Name = "parcels",
                Tenant = "tenant-b",
            },
            SchemaFields = [new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer }],
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = "pub-tenant-b",
                Name = "parcels",
                Tenant = "tenant-b",
            },
            ServiceId = tenantBService.Metadata.Id,
            ResourceId = tenantBResource.Metadata.Id,
            LayerIndex = 10,
        };
        var graph = new MetadataV2Graph
        {
            Services = [tenantBService],
            Resources = [tenantBResource],
            Publications = [publication],
        };
        var snapshot = new MetadataV2GraphSnapshot(graph, "etag-1", DateTimeOffset.UtcNow);
        IMetadataV2GraphProvider graphProvider = new StubGraphProvider(snapshot);

        var temporalService = Substitute.For<ITemporalHistoryService>();
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns("tenant-a");
        tenantContext.Source.Returns(TenantContextSource.Claim);

        await using var sp = new ServiceCollection()
            .AddLogging()
            .AddSingleton(graphProvider)
            .AddSingleton(tenantContext)
            .AddSingleton<IOptions<TenantContextOptions>>(Options.Create(new TenantContextOptions { Enabled = true }))
            .BuildServiceProvider();

        HttpContext BuildContext() => new DefaultHttpContext
        {
            RequestServices = sp,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "tenant-a-admin"),
                new Claim(ClaimTypes.Role, "admin"),
                new Claim("tenant_id", "tenant-a"),
            ], "Bearer")),
        };

        var capResult = await TemporalHistoryEndpoints.HandleGetCapabilityAsync("svc-tenant-b", 10, temporalService, BuildContext());
        var asOfResult = await TemporalHistoryEndpoints.HandleReadAsOfAsync("svc-tenant-b", 10, "1", null, null, temporalService, BuildContext());
        var diffResult = await TemporalHistorySlicesEndpoints.HandleDiffAsync("svc-tenant-b", 10, "1", "2", temporalService, BuildContext());
        var timelineResult = await TemporalHistorySlicesEndpoints.HandleTimelineAsync("svc-tenant-b", 10, "42", temporalService, BuildContext());
        var planResult = await TemporalHistorySlicesEndpoints.HandleRollbackPlanAsync(
            "svc-tenant-b", 10,
            new TemporalRollbackPlanRequestBody { Checkpoint = new TemporalCheckpointBody { Kind = "generation", Generation = 1 } },
            temporalService, BuildContext());
        var execResult = await TemporalHistorySlicesEndpoints.HandleRollbackExecuteAsync(
            "svc-tenant-b", 10,
            new TemporalRollbackExecuteRequestBody { Checkpoint = new TemporalCheckpointBody { Kind = "generation", Generation = 1 }, Approved = true },
            temporalService, BuildContext());

        foreach (var result in new[] { capResult, asOfResult, diffResult, timelineResult, planResult, execResult })
        {
            var statusCode = (result as IStatusCodeHttpResult)?.StatusCode;
            statusCode.Should().BeOneOf(StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound);
        }

        await temporalService.DidNotReceive().GetCapabilityAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        await temporalService.DidNotReceive().ExecuteRollbackAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TemporalRollbackExecuteRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public async Task SCN05_StaticMapBuildFilterSql_RejectsHiddenAndCallerMaskedFields()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "internal_code", Type = MetadataV2FieldType.String, Hidden = true },
                new MetadataV2Field { Name = "ssn", Type = MetadataV2FieldType.String },
            ],
        };
        var service = new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "svc-1" } };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "parcels" },
            ServiceId = "svc-1",
            ResourceId = "res-1",
            LayerIndex = 0,
        };
        var layer = new StaticMapEndpoints.StaticMapRenderLayer(resource, 0, 1, MetadataV2GeometryType.Point)
        {
            Source = new(service, publication, resource),
        };

        var fieldMaskSource = Substitute.For<IFieldMaskSource>();
        fieldMaskSource.ResolveAsync(resource, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(ImmutableArray.Create("ssn")));

        var sqlTranslator = Substitute.For<ISqlFilterTranslator>();
        sqlTranslator.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(new SqlFragment("name = @p0", ["Alice"]));

        await using var sp = new ServiceCollection()
            .AddSingleton<IFilterExpressionService>(new FilterExpressionService(new FilterExpressionTranslator(sqlTranslator)))
            .AddSingleton(fieldMaskSource)
            .BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = sp };

        var hiddenResult = await StaticMapEndpoints.BuildFilterSqlAsync("internal_code = 'secret'", layer, context);
        hiddenResult.Error.Should().NotBeNullOrWhiteSpace("hidden schema field must be rejected");
        hiddenResult.Filter.Should().BeNull();

        var maskedResult = await StaticMapEndpoints.BuildFilterSqlAsync("ssn = '123-45-6789'", layer, context);
        maskedResult.Error.Should().NotBeNullOrWhiteSpace("caller-masked field must be rejected");
        maskedResult.Filter.Should().BeNull();

        var visibleResult = await StaticMapEndpoints.BuildFilterSqlAsync("name = 'Alice'", layer, context);
        visibleResult.Error.Should().BeNull();
        visibleResult.Filter.Should().NotBeNull();
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void SCN06_SldFilterParser_LiteralBeforePropertyNameReversesInequalityOperator()
    {
        const string sld = """
            <?xml version="1.0" encoding="UTF-8"?>
            <StyledLayerDescriptor version="1.0.0"
                xmlns="http://www.opengis.net/sld"
                xmlns:ogc="http://www.opengis.net/ogc">
              <NamedLayer>
                <Name>terrain</Name>
                <UserStyle>
                  <FeatureTypeStyle>
                    <Rule>
                      <Name>literal-first</Name>
                      <ogc:Filter>
                        <ogc:PropertyIsLessThan>
                          <ogc:Literal>100</ogc:Literal>
                          <ogc:PropertyName>elevation</ogc:PropertyName>
                        </ogc:PropertyIsLessThan>
                      </ogc:Filter>
                      <PointSymbolizer />
                    </Rule>
                  </FeatureTypeStyle>
                </UserStyle>
              </NamedLayer>
            </StyledLayerDescriptor>
            """;

        var parsed = SldParser.Parse(sld);
        var rules = parsed.NamedLayers.SelectMany(l => l.UserStyles).SelectMany(s => s.FeatureTypeStyles).SelectMany(f => f.Rules).ToList();
        var comparison = rules.Should().ContainSingle().Subject.Filter
            .Should().BeOfType<SldFilterComparison>().Subject;

        comparison.Operator.Should().Be(SldFilterComparisonOperator.GreaterThan,
            "100 < elevation must normalize to elevation > 100");
        comparison.PropertyName.Should().Be("elevation");
        comparison.Literal.Should().Be("100");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void SCN07_FeatureStreamAdminSessions_BlocksTenantBoundAdmin()
    {
        using var manager = new FeatureStreamSessionManager(
            Options.Create(new FeatureStreamOptions()),
            NullLogger<FeatureStreamSessionManager>.Instance,
            TestTelemetry.CreateFeatureStreamMetrics());
        using var victimSession = manager.CreateSession("SSE", "tenant-b-client", null);

        using var sp = new ServiceCollection()
            .AddSingleton<IOptions<TenantContextOptions>>(Options.Create(new TenantContextOptions { Enabled = true }))
            .BuildServiceProvider();

        var tenantAContext = new DefaultHttpContext
        {
            RequestServices = sp,
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "tenant-a-admin"),
                new Claim(ClaimTypes.Role, "admin"),
                new Claim("tenant_id", "tenant-a"),
            ], "Bearer")),
        };

        var listResult = FeatureStreamEndpoints.HandleListSessions(manager, tenantAContext, NullLogger<FeatureStreamEndpointsLog>.Instance);
        ((IStatusCodeHttpResult)listResult).StatusCode.Should().Be(StatusCodes.Status403Forbidden);

        var disconnectResult = FeatureStreamEndpoints.HandleDisconnectSession(
            victimSession.SessionId, manager, tenantAContext, NullLogger<FeatureStreamEndpointsLog>.Instance);
        ((IStatusCodeHttpResult)disconnectResult).StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        manager.SessionCount.Should().Be(1, "tenant-a admin must not disconnect tenant-b session");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void SCN08_FeatureStream_RejectsHiddenSchemaFieldsInSubscriptionFilter()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "status", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "internal_secret", Type = MetadataV2FieldType.String, Hidden = true },
            ],
        };
        var descriptor = new FeatureStreamEndpoints.StreamLayerDescriptor(resource, null, null, 1, 0);
        var expr = new Cql2Parser().Parse("internal_secret = 'abc'");

        var allowed = FeatureStreamEndpoints.TryValidateAttributeFilterFields(expr, descriptor, out var error);

        allowed.Should().BeFalse("Hidden=true schema fields must not be accepted in streaming filters");
        error.Should().Contain("internal_secret");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void SCN10_MapLibreStyleNormalizer_AcceptsBackgroundPaintProperties()
    {
        const string styleJson = """
            {
              "version": 8,
              "layers": [
                {
                  "id": "bg",
                  "type": "background",
                  "paint": {
                    "background-color": "#ffffff",
                    "background-opacity": 0.85
                  }
                }
              ]
            }
            """;

        using var doc = JsonDocument.Parse(styleJson);
        var valid = MapLibreStyleNormalizer.TryValidateStandalone(doc.RootElement, out var error);

        valid.Should().BeTrue($"valid background paint properties must be accepted, got error: {error}");
    }

    [UnitTest]
    [Operation(Operations.Configuration)]
    public void SCN11_StaticMapParsers_RejectNaNAndInfinityInCenterMarkersAndPath()
    {
        StaticMapEndpoints.TryParseCenterZoom("NaN,NaN,5", out _, out _, out _).Should().BeFalse();
        StaticMapEndpoints.TryParseCenterZoom("Infinity,0,5", out _, out _, out _).Should().BeFalse();
        StaticMapEndpoints.TryParseCenterZoom("-122.4,37.8,10", out _, out _, out _).Should().BeTrue();

        StaticMapEndpoints.TryParseMarkers("NaN,Infinity", 10, out _, out _).Should().BeFalse();
        StaticMapEndpoints.TryParseMarkers("0,Infinity", 10, out _, out _).Should().BeFalse();
        StaticMapEndpoints.TryParseMarkers("-122.4,37.8", 10, out _, out _).Should().BeTrue();

        StaticMapEndpoints.TryParsePath("#FF0000:Infinity|0,0|1,1", 10, out _, out _).Should().BeFalse();
        StaticMapEndpoints.TryParsePath("#FF0000:NaN|0,0|1,1", 10, out _, out _).Should().BeFalse();
        StaticMapEndpoints.TryParsePath("#FF0000:2|NaN,0|1,1", 10, out _, out _).Should().BeFalse();
        StaticMapEndpoints.TryParsePath("#FF0000:2|0,0|1,1", 10, out _, out _).Should().BeTrue();
    }

    private sealed class StubGraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(snapshot);
    }
}
