// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Security.Claims;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class McpOpsObservabilityReaderRecentErrorsTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListRecentErrors_Authorized_ReturnsFailingLayerExceptionAndSlowQuery()
    {
        var principal = CreatePrincipal();
        var authorization = CreateAuthorization(AuthorizationResult.Success());
        var buffer = new RecentErrorBuffer(Options.Create(new RecentErrorBufferOptions { Capacity = 20 }));
        RecordBufferError(buffer, ("parcels", "0", "corr-1"), ("password=super-secret failed", typeof(InvalidOperationException)));
        var store = Substitute.For<IRecentServerObservabilityStore>();
        store.ListRecentErrorsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        store.ListSlowQueriesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([CreateSampleSlowQuery()]);

        using var services = new ServiceCollection()
            .AddSingleton(buffer)
            .AddSingleton(store)
            .BuildServiceProvider();
        var reader = CreateReader(authorization, services);

        var result = await reader.ListRecentErrorsAsync(principal, new McpOpsRecentErrorsArgument(), CancellationToken.None);

        var error = result.GetProperty("errors").EnumerateArray().Single();
        error.GetProperty("exceptionType").GetString().Should().Be("System.InvalidOperationException");
        error.GetProperty("layerIds").EnumerateArray().Select(e => e.GetString()).Should().Equal("0");
        error.GetProperty("message").GetString().Should().NotContain("super-secret");
        var slow = result.GetProperty("slowQueries").EnumerateArray().Single();
        slow.GetProperty("queryType").GetString().Should().Be("FeatureQuery");
        slow.GetProperty("durationMs").GetDouble().Should().Be(1520.5);
        await authorization.Received(1).AuthorizeAsync(
            principal,
            Arg.Any<object>(),
            AuthenticationExtensions.OpsReadPolicy);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListRecentErrors_Unauthorized_ThrowsBeforeReadingStore()
    {
        var store = Substitute.For<IRecentServerObservabilityStore>();
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var reader = CreateReader(CreateAuthorization(AuthorizationResult.Failed()), services);

        var act = () => reader.ListRecentErrorsAsync(
            CreatePrincipal(), new McpOpsRecentErrorsArgument(), CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        await store.DidNotReceive().ListRecentErrorsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
        await store.DidNotReceive().ListSlowQueriesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListRecentErrors_FiltersByServiceLayerAndKindAndDegradesOnStoreError()
    {
        var buffer = new RecentErrorBuffer(Options.Create(new RecentErrorBufferOptions { Capacity = 20 }));
        RecordBufferError(buffer, ("parcels", "2", "c-a"), ("boom", typeof(InvalidOperationException)));
        RecordBufferError(buffer, ("roads", "0", "c-b"), ("other", null));
        var store = Substitute.For<IRecentServerObservabilityStore>();
        store.ListRecentErrorsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        store.ListSlowQueriesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("db down"));
        using var services = new ServiceCollection()
            .AddSingleton(buffer)
            .AddSingleton(store)
            .BuildServiceProvider();
        var reader = CreateReader(CreateAuthorization(AuthorizationResult.Success()), services);

        var result = await reader.ListRecentErrorsAsync(
            CreatePrincipal(),
            new McpOpsRecentErrorsArgument { Service = "parcels", LayerId = "2", PageSize = 5 },
            CancellationToken.None);

        result.GetProperty("partialResult").GetBoolean().Should().BeTrue();
        result.GetProperty("sourceErrors").GetProperty("slowQueries").GetString().Should().Be("InvalidOperationException");
        result.GetProperty("errors").EnumerateArray().Single()
            .GetProperty("correlationId").GetString().Should().Be("c-a");
        await store.Received(1).ListRecentErrorsAsync(200, Arg.Any<CancellationToken>());
        await store.Received(1).ListSlowQueriesAsync(200, Arg.Any<CancellationToken>());

        var invalid = () => reader.ListRecentErrorsAsync(
            CreatePrincipal(),
            new McpOpsRecentErrorsArgument { Kind = "bogus" },
            CancellationToken.None);
        await invalid.Should().ThrowAsync<GeoprocessingValidationException>();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListRecentErrors_EventsOlderThanFiveMinutes_ReportsCompletePostureWithReturnedWindow()
    {
        var recordedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var beforeCall = DateTimeOffset.UtcNow.AddSeconds(-1);
        var store = Substitute.For<IRecentServerObservabilityStore>();
        store.ListRecentErrorsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        store.ListSlowQueriesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(
        [
            new SlowDatabaseQueryRecord
            {
                RecordedAt = recordedAt,
                QueryType = "FeatureQuery",
                DurationMs = 1520.5,
                RowCount = 5000,
                Service = "parcels",
                LayerIds = ["0"],
            },
        ]);
        using var services = new ServiceCollection()
            .AddSingleton(store)
            .BuildServiceProvider();
        var reader = CreateReader(CreateAuthorization(AuthorizationResult.Success()), services);

        var result = await reader.ListRecentErrorsAsync(
            CreatePrincipal(),
            new McpOpsRecentErrorsArgument(),
            CancellationToken.None);

        var posture = result.GetProperty("evidencePosture");
        posture.GetProperty("status").GetString().Should().Be(EvidencePostureVocabulary.Completeness.Complete);
        var source = posture.GetProperty("sources").EnumerateArray().Single();
        source.GetProperty("completeness").GetString().Should().Be(EvidencePostureVocabulary.Completeness.Complete);
        source.GetProperty("reasonCodes").EnumerateArray().Select(e => e.GetString())
            .Should().NotContain(EvidencePostureVocabulary.ReasonCodes.Stale);
        source.GetProperty("lastSuccessfulAt").GetDateTimeOffset().Should().BeOnOrAfter(beforeCall);
        source.GetProperty("coverage").GetProperty("returnedTo").GetDateTimeOffset().Should().Be(recordedAt);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListRecentErrors_FilteredWhenStoreHitsFetchLimit_ReportsTruncatedPartialPosture()
    {
        var store = Substitute.For<IRecentServerObservabilityStore>();
        store.ListRecentErrorsAsync(200, Arg.Any<CancellationToken>())
            .Returns(CreatePersistedErrors("parcels", 200));
        store.ListSlowQueriesAsync(200, Arg.Any<CancellationToken>()).Returns([]);
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var reader = CreateReader(CreateAuthorization(AuthorizationResult.Success()), services);

        var result = await reader.ListRecentErrorsAsync(
            CreatePrincipal(),
            new McpOpsRecentErrorsArgument { Service = "roads", PageSize = 10 },
            CancellationToken.None);

        result.GetProperty("errors").GetArrayLength().Should().Be(0);
        result.GetProperty("partialResult").GetBoolean().Should().BeFalse();
        result.GetProperty("evidencePosture").GetProperty("status").GetString().Should().Be("partial");
        var source = result.GetProperty("evidencePosture").GetProperty("sources")[0];
        source.GetProperty("completeness").GetString().Should().Be("partial");
        source.GetProperty("coverage").GetProperty("hasMore").GetBoolean().Should().BeTrue();
        source.GetProperty("coverage").GetProperty("truncated").GetBoolean().Should().BeTrue();
        source.GetProperty("reasonCodes").EnumerateArray().Select(e => e.GetString()).Should().Contain("truncated");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListRecentErrors_SlowQueriesFilteredWhenStoreHitsFetchLimit_ReportsTruncatedPartialPosture()
    {
        var store = Substitute.For<IRecentServerObservabilityStore>();
        store.ListSlowQueriesAsync(200, Arg.Any<CancellationToken>())
            .Returns(CreatePersistedSlowQueries("parcels", 200));
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var reader = CreateReader(CreateAuthorization(AuthorizationResult.Success()), services);

        var result = await reader.ListRecentErrorsAsync(
            CreatePrincipal(),
            new McpOpsRecentErrorsArgument { Kind = "slowQueries", Service = "roads", PageSize = 10 },
            CancellationToken.None);

        result.GetProperty("slowQueries").GetArrayLength().Should().Be(0);
        result.GetProperty("partialResult").GetBoolean().Should().BeFalse();
        result.GetProperty("evidencePosture").GetProperty("status").GetString().Should().Be("partial");
        var source = result.GetProperty("evidencePosture").GetProperty("sources")[0];
        source.GetProperty("coverage").GetProperty("hasMore").GetBoolean().Should().BeTrue();
        source.GetProperty("coverage").GetProperty("truncated").GetBoolean().Should().BeTrue();
        source.GetProperty("reasonCodes").EnumerateArray().Select(e => e.GetString()).Should().Contain("truncated");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListRecentErrors_WhenFilteredMatchesExceedPageSize_ReportsTruncatedPartialPosture()
    {
        var store = Substitute.For<IRecentServerObservabilityStore>();
        store.ListRecentErrorsAsync(200, Arg.Any<CancellationToken>())
            .Returns(CreatePersistedErrors("roads", 6));
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var reader = CreateReader(CreateAuthorization(AuthorizationResult.Success()), services);

        var result = await reader.ListRecentErrorsAsync(
            CreatePrincipal(),
            new McpOpsRecentErrorsArgument { Kind = "errors", Service = "roads", PageSize = 2 },
            CancellationToken.None);

        result.GetProperty("errors").GetArrayLength().Should().Be(2);
        result.GetProperty("partialResult").GetBoolean().Should().BeFalse();
        result.GetProperty("evidencePosture").GetProperty("status").GetString().Should().Be("partial");
        var source = result.GetProperty("evidencePosture").GetProperty("sources")[0];
        source.GetProperty("coverage").GetProperty("hasMore").GetBoolean().Should().BeTrue();
        source.GetProperty("coverage").GetProperty("truncated").GetBoolean().Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListRecentErrors_WhenFilteredMatchesAreBelowFetchLimit_RemainsComplete()
    {
        var store = Substitute.For<IRecentServerObservabilityStore>();
        store.ListRecentErrorsAsync(200, Arg.Any<CancellationToken>())
            .Returns([.. CreatePersistedErrors("parcels", 2), .. CreatePersistedErrors("roads", 1)]);
        using var services = new ServiceCollection().AddSingleton(store).BuildServiceProvider();
        var reader = CreateReader(CreateAuthorization(AuthorizationResult.Success()), services);

        var result = await reader.ListRecentErrorsAsync(
            CreatePrincipal(),
            new McpOpsRecentErrorsArgument { Kind = "errors", Service = "roads", PageSize = 10 },
            CancellationToken.None);

        result.GetProperty("errors").GetArrayLength().Should().Be(1);
        result.GetProperty("partialResult").GetBoolean().Should().BeFalse();
        result.GetProperty("evidencePosture").GetProperty("status").GetString().Should().Be("complete");
        var source = result.GetProperty("evidencePosture").GetProperty("sources")[0];
        source.GetProperty("coverage").GetProperty("hasMore").GetBoolean().Should().BeFalse();
        source.GetProperty("coverage").GetProperty("truncated").GetBoolean().Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListRecentErrors_FilteredWithUnflushedBufferAndSubLimitStore_PreservesOldestStoredMatch()
    {
        var buffer = new RecentErrorBuffer(Options.Create(new RecentErrorBufferOptions { Capacity = 50 }));
        for (var i = 0; i < 50; i++)
        {
            RecordBufferError(buffer, ("parcels", "0", $"local-{i}"), ("unflushed error", null));
        }

        var now = DateTimeOffset.UtcNow;
        var persisted = CreatePersistedErrors("parcels", 189, now.AddMinutes(-1))
            .Concat(CreatePersistedErrors("roads", 1, now.AddMinutes(-2)))
            .ToArray();
        var store = Substitute.For<IRecentServerObservabilityStore>();
        store.ListRecentErrorsAsync(200, Arg.Any<CancellationToken>()).Returns(persisted);
        using var services = new ServiceCollection().AddSingleton(buffer).AddSingleton(store).BuildServiceProvider();
        var reader = CreateReader(CreateAuthorization(AuthorizationResult.Success()), services);

        var result = await reader.ListRecentErrorsAsync(
            CreatePrincipal(),
            new McpOpsRecentErrorsArgument { Kind = "errors", Service = "roads", PageSize = 10 },
            CancellationToken.None);

        result.GetProperty("errors").EnumerateArray().Single()
            .GetProperty("service").GetString().Should().Be("roads");
        result.GetProperty("partialResult").GetBoolean().Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListRecentErrors_UnfilteredWithUnflushedBufferExceedingPageSize_ReportsTruncatedPartialPosture()
    {
        var buffer = new RecentErrorBuffer(Options.Create(new RecentErrorBufferOptions { Capacity = 50 }));
        for (var i = 0; i < 10; i++)
        {
            RecordBufferError(buffer, ("parcels", "0", $"local-{i}"), ("unflushed error", null));
        }

        var store = Substitute.For<IRecentServerObservabilityStore>();
        store.ListRecentErrorsAsync(50, Arg.Any<CancellationToken>())
            .Returns(CreatePersistedErrors("parcels", 45, DateTimeOffset.UtcNow.AddMinutes(-1)));
        using var services = new ServiceCollection().AddSingleton(buffer).AddSingleton(store).BuildServiceProvider();
        var reader = CreateReader(CreateAuthorization(AuthorizationResult.Success()), services);

        var result = await reader.ListRecentErrorsAsync(
            CreatePrincipal(),
            new McpOpsRecentErrorsArgument { Kind = "errors", PageSize = 50 },
            CancellationToken.None);

        result.GetProperty("errors").GetArrayLength().Should().Be(50);
        result.GetProperty("partialResult").GetBoolean().Should().BeFalse();
        result.GetProperty("evidencePosture").GetProperty("status").GetString().Should().Be("partial");
        var source = result.GetProperty("evidencePosture").GetProperty("sources")[0];
        source.GetProperty("coverage").GetProperty("hasMore").GetBoolean().Should().BeTrue();
        source.GetProperty("coverage").GetProperty("truncated").GetBoolean().Should().BeTrue();
        source.GetProperty("reasonCodes").EnumerateArray().Select(e => e.GetString()).Should().Contain("truncated");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListRecentErrors_WithDisabledBufferAndNoStore_RemainsComplete()
    {
        var buffer = new RecentErrorBuffer(Options.Create(new RecentErrorBufferOptions { Capacity = 0 }));
        using var services = new ServiceCollection().AddSingleton(buffer).BuildServiceProvider();
        var reader = CreateReader(CreateAuthorization(AuthorizationResult.Success()), services);

        var result = await reader.ListRecentErrorsAsync(
            CreatePrincipal(),
            new McpOpsRecentErrorsArgument { Kind = "errors" },
            CancellationToken.None);

        result.GetProperty("errors").GetArrayLength().Should().Be(0);
        result.GetProperty("partialResult").GetBoolean().Should().BeFalse();
        result.GetProperty("evidencePosture").GetProperty("status").GetString().Should().Be("complete");
        var source = result.GetProperty("evidencePosture").GetProperty("sources")[0];
        source.GetProperty("coverage").GetProperty("hasMore").GetBoolean().Should().BeFalse();
        source.GetProperty("coverage").GetProperty("truncated").GetBoolean().Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListRecentErrors_WithFullBufferAndNoStore_ReportsTruncatedPartialPosture()
    {
        var buffer = new RecentErrorBuffer(Options.Create(new RecentErrorBufferOptions { Capacity = 2 }));
        RecordBufferError(buffer, ("parcels", "0", "local-1"), ("err-1", null));
        RecordBufferError(buffer, ("parcels", "0", "local-2"), ("err-2", null));
        using var services = new ServiceCollection().AddSingleton(buffer).BuildServiceProvider();
        var reader = CreateReader(CreateAuthorization(AuthorizationResult.Success()), services);

        var result = await reader.ListRecentErrorsAsync(
            CreatePrincipal(),
            new McpOpsRecentErrorsArgument { Kind = "errors" },
            CancellationToken.None);

        result.GetProperty("errors").GetArrayLength().Should().Be(2);
        result.GetProperty("partialResult").GetBoolean().Should().BeFalse();
        result.GetProperty("evidencePosture").GetProperty("status").GetString().Should().Be("partial");
        var source = result.GetProperty("evidencePosture").GetProperty("sources")[0];
        source.GetProperty("coverage").GetProperty("hasMore").GetBoolean().Should().BeTrue();
        source.GetProperty("coverage").GetProperty("truncated").GetBoolean().Should().BeTrue();
    }

    private static RecentServerErrorRecord[] CreatePersistedErrors(string service, int count, DateTimeOffset? newestAt = null)
    {
        var now = newestAt ?? DateTimeOffset.UtcNow;
        return Enumerable.Range(0, count)
            .Select(index => new RecentServerErrorRecord
            {
                RecordedAt = now.AddMilliseconds(-index),
                CorrelationId = $"{service}-{index}",
                Path = $"/rest/services/{service}/FeatureServer/0/query",
                RouteTemplate = "/rest/services/{serviceId}/FeatureServer/{layerId}/query",
                StatusCode = 500,
                Message = "query failed",
                ErrorType = "InternalServerError",
                Service = service,
                LayerIds = ["0"],
            })
            .ToArray();
    }

    private static SlowDatabaseQueryRecord[] CreatePersistedSlowQueries(string service, int count)
    {
        var now = DateTimeOffset.UtcNow;
        return Enumerable.Range(0, count)
            .Select(index => new SlowDatabaseQueryRecord
            {
                RecordedAt = now.AddMilliseconds(-index),
                QueryType = "FeatureQuery",
                DurationMs = 1250,
                RowCount = 100,
                Service = service,
                LayerIds = ["0"],
            })
            .ToArray();
    }

    private static void RecordBufferError(
        RecentErrorBuffer buffer,
        (string Service, string LayerId, string CorrelationId) meta,
        (string Message, Type? ExceptionType) detail)
    {
        using var activity = new Activity("test-request").Start();
        activity.SetTag("honua.service.id", meta.Service);
        activity.SetTag("honua.layer.id", meta.LayerId);
        var context = new DefaultHttpContext { TraceIdentifier = meta.CorrelationId };
        context.Request.Path = $"/rest/services/{meta.Service}/FeatureServer/{meta.LayerId}/query";
        buffer.Record(context, new StandardErrorResponse(500, "Internal Server Error", detail.Message)
        {
            ExceptionType = detail.ExceptionType,
        });
    }

    private static McpOpsObservabilityReader CreateReader(IAuthorizationService authorization, IServiceProvider services)
        => new(
            Substitute.For<IOpsHealthSnapshotService>(),
            Substitute.For<IOpsFindingsEvidenceSource>(),
            Substitute.For<IOperateEventFeed>(),
            authorization,
            services);

    private static IAuthorizationService CreateAuthorization(AuthorizationResult result)
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<object?>(), Arg.Any<string>())
            .Returns(result);
        return authorization;
    }

    private static ClaimsPrincipal CreatePrincipal()
        => new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ops-reader"), new Claim(ClaimTypes.Role, "admin")], "Test"));

    private static SlowDatabaseQueryRecord CreateSampleSlowQuery()
        => new()
        {
            RecordedAt = new DateTimeOffset(2026, 12, 26, 10, 0, 1, TimeSpan.Zero),
            QueryType = "FeatureQuery",
            DurationMs = 1520.5,
            RowCount = 5000,
            Service = "parcels",
            LayerIds = ["0"],
        };
}
