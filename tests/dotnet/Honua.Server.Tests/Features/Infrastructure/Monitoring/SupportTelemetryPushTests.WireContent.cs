// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Hosting;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class SupportTelemetryPushTests
{
    private const string LayerName = "Confidential_Parcels";
    private const string ClientAddress = "10.20.30.40";
    private const string RequestCorrelationId = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";
    private const string LayerRouteTemplate = "/rest/services/{serviceId}/FeatureServer/{layerId}/query";

    private static readonly string PlantedPassword = string.Concat("planted", "-pass", "-value");
    private static readonly string PlantedAdminKey = string.Concat("hnua", "_", "planted-admin-key");
    private static readonly string LayerPath = $"/rest/services/{LayerName}/FeatureServer/{ClientAddress}/{PlantedAdminKey}/query";

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_ErrorWithPrivateMessageAndPath_SendsOnlyCodesAndRouteTemplate()
    {
        var failure = new InvalidOperationException(
            $"postgres://honua:{PlantedPassword}@{ClientAddress}/gis refused layer {LayerName} for key {PlantedAdminKey}");
        var context = CreateRequest(LayerPath, LayerRouteTemplate, RequestCorrelationId);

        var body = await PushRecordedErrorAsync(buffer =>
            buffer.Record(context, StandardErrorResponse.FromException(failure) with { Detail = failure.Message }));

        AssertHoldsNoPlantedValue(body);
        var error = ReadOnlyError(body);
        PropertyNames(error).Should().BeEquivalentTo("timestamp", "errorType", "routeTemplate", "statusCode", "correlationId");
        error.GetProperty("errorType").GetString().Should().Be(nameof(InvalidOperationException));
        error.GetProperty("routeTemplate").GetString().Should().Be(LayerRouteTemplate);
        error.GetProperty("correlationId").GetString().Should().Be(RequestCorrelationId);
    }

    [UnitTheory]
    [InlineData("InvalidParameterValue", StatusCodes.Status400BadRequest, "InvalidParameterValue")]
    [InlineData(LayerName, StatusCodes.Status400BadRequest, "BadRequest")]
    [InlineData(LayerName, 499, "HttpError")]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_ErrorWithoutException_SendsOnlyKnownErrorTypes(string title, int statusCode, string expected)
    {
        var context = CreateRequest(LayerPath, LayerRouteTemplate, RequestCorrelationId);

        var body = await PushRecordedErrorAsync(buffer =>
            buffer.RecordOgcException(context, new StandardErrorResponse(statusCode, title, LayerName)));

        AssertHoldsNoPlantedValue(body);
        ReadOnlyError(body).GetProperty("errorType").GetString().Should().Be(expected);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_ErrorOutsideEveryRoute_SendsUnmatchedAndNotThePath()
    {
        var context = CreateRequest(LayerPath, routeTemplate: null, RequestCorrelationId);

        var body = await PushRecordedErrorAsync(buffer =>
            buffer.Record(context, StandardErrorResponse.InternalServerError(LayerName)));

        AssertHoldsNoPlantedValue(body);
        var error = ReadOnlyError(body);
        error.GetProperty("routeTemplate").GetString().Should().Be("unmatched");
        error.GetProperty("errorType").GetString().Should().Be("InternalServerError");
    }

    [UnitTheory]
    [InlineData(RequestCorrelationId, RequestCorrelationId)]
    [InlineData(RequestCorrelationId + ":" + LayerName, RequestCorrelationId)]
    [InlineData("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01")]
    [InlineData(LayerName, null)]
    [InlineData(ClientAddress, null)]
    [InlineData(RequestCorrelationId + LayerName, null)]
    [InlineData(RequestCorrelationId + "\n", null)]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_CorrelationId_SendsOnlyGeneratedIdFormats(string recorded, string? expected)
    {
        var context = CreateRequest("/healthz/ready", "/healthz/ready", recorded);

        var body = await PushRecordedErrorAsync(buffer =>
            buffer.Record(context, StandardErrorResponse.InternalServerError("Failure")));

        AssertHoldsNoPlantedValue(body);
        ReadOnlyError(body).GetProperty("correlationId").GetString().Should().Be(expected);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_FindingNamingALayer_SendsOnlyCodeDefinedFields()
    {
        var findingId = OpsFindingId.Create("layer-source-drift", LayerName);

        var body = await PushFindingAsync(CreatePrivateFinding(findingId));

        AssertHoldsNoPlantedValue(body);
        var finding = ReadOnlyItem(body, "opsFindings");
        PropertyNames(finding).Should().BeEquivalentTo("findingId", "rule", "severity", "recommendedAction", "detectedAt");
        finding.GetProperty("findingId").GetString().Should().Be(findingId);
        finding.GetProperty("rule").GetString().Should().Be("layer-source-drift");
        finding.GetProperty("severity").GetString().Should().Be("Warning");
        finding.GetProperty("recommendedAction").GetString().Should().Be("AdminConfigChange");
    }

    [UnitTheory]
    [InlineData(LayerName)]
    [InlineData("layer-source-drift-" + LayerName)]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_FindingIdThatIsNotADigest_IsNotSent(string findingId)
    {
        var body = await PushFindingAsync(CreatePrivateFinding(findingId));

        AssertHoldsNoPlantedValue(body);
        ReadOnlyItem(body, "opsFindings").GetProperty("findingId").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [UnitTheory]
    [InlineData("https://gis.example.com/honua", "https://gis.example.com/honua")]
    [InlineData("https://operator:planted@gis.example.com:8443/honua/?token=planted#planted", "https://gis.example.com:8443/honua")]
    [InlineData("operator:planted@gis.example.com", null)]
    [InlineData("gis.example.com?token=planted", null)]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_InstanceUrl_SendsNoUserInfoOrQuery(string configured, string? expected)
    {
        var body = await PushAsync(services =>
            services.PostConfigure<SupportTelemetryPushOptions>(options => options.InstanceUrl = configured));

        body.Should().NotContain("planted");
        using var document = JsonDocument.Parse(body);
        var sent = document.RootElement.TryGetProperty("instanceUrl", out var url) ? url.GetString() : null;
        sent.Should().Be(expected);
    }

    [UnitTheory]
    [InlineData(ServerInstanceIdentitySources.Hostname)]
    [InlineData(ServerInstanceIdentitySources.MachineName)]
    [InlineData(ServerInstanceIdentitySources.AwsLambda)]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_InstanceIdTakenFromTheHost_SendsAStableDigest(string source)
    {
        const string hostName = "ip-10-0-1-5";

        var first = await PushFromInstanceAsync(hostName, source);
        var second = await PushFromInstanceAsync(hostName, source);
        var otherHost = await PushFromInstanceAsync("ip-10-0-1-6", source);

        first.Should().NotContain(hostName);
        ReadInstanceId(first).Should().MatchRegex("^instance-[0-9a-f]{32}$");
        ReadInstanceId(second).Should().Be(ReadInstanceId(first));
        ReadInstanceId(otherHost).Should().NotBe(ReadInstanceId(first));
    }

    [UnitTheory]
    [InlineData("county-gis-prod", ServerInstanceIdentitySources.Configuration)]
    [InlineData("0af7651916cd43dd8448eb211c80319c", ServerInstanceIdentitySources.AwsEcsTask)]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_ConfiguredOrEcsTaskInstanceId_IsSentUnchanged(string instanceId, string source)
        => ReadInstanceId(await PushFromInstanceAsync(instanceId, source)).Should().Be(instanceId);

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_TelemetryInstanceIdSet_IsSentInPlaceOfTheHostName()
    {
        var body = await PushAsync(services =>
        {
            services.AddSingleton<IServerInstanceIdentity>(
                new FakeInstanceIdentity("ip-10-0-1-5", ServerInstanceIdentitySources.Hostname));
            services.PostConfigure<SupportTelemetryPushOptions>(options => options.InstanceId = "county-gis-prod");
        });

        ReadInstanceId(body).Should().Be("county-gis-prod");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PushIngestAsync_Body_NamesItsContractVersion()
    {
        using var document = JsonDocument.Parse(await PushAsync(static _ => { }));

        document.RootElement.TryGetProperty("contractVersion", out var version).Should().BeTrue();
        version.GetString().Should().Be("support-telemetry.v1");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void RecentErrorsResponse_ForOperators_KeepsItsFields()
    {
        var buffer = new RecentErrorBuffer(Options.Create(new RecentErrorBufferOptions { Capacity = 1 }));
        buffer.Record(
            CreateRequest("/rest/services/Roads/FeatureServer/0/query", LayerRouteTemplate, "client-id"),
            StandardErrorResponse.InternalServerError("Layer Roads could not be read"));

        var response = JsonSerializer.SerializeToElement(
            new RecentErrorsResponse { Errors = buffer.Snapshot() },
            MetricsJsonContext.Default.RecentErrorsResponse);

        var error = response.GetProperty("errors")[0];
        PropertyNames(error).Should().BeEquivalentTo(
            "timestamp", "correlationId", "path", "statusCode", "message", "instanceId");
        error.GetProperty("path").GetString().Should().Be("/rest/services/Roads/FeatureServer/0/query");
        error.GetProperty("message").GetString().Should().Be("Layer Roads could not be read");
        error.GetProperty("correlationId").GetString().Should().Be("client-id");
    }

    private static DefaultHttpContext CreateRequest(string path, string? routeTemplate, string correlationId)
    {
        var context = new DefaultHttpContext { TraceIdentifier = correlationId };
        context.Request.Path = path;
        if (routeTemplate is not null)
        {
            context.SetEndpoint(new RouteEndpoint(
                static _ => Task.CompletedTask, RoutePatternFactory.Parse(routeTemplate), 0, EndpointMetadataCollection.Empty, null));
        }

        return context;
    }

    private static OpsFinding CreatePrivateFinding(string findingId) => new()
    {
        Id = findingId,
        Rule = "layer-source-drift",
        Severity = OpsFindingSeverity.Warning,
        Title = $"Source schema drift detected on layer '{LayerName}'",
        Explanation = $"{LayerName} at {ClientAddress}",
        DetectedAt = DateTimeOffset.UtcNow,
        Subject = new OpsFindingSubject { TargetId = LayerName },
        EvidenceRefs = [LayerName],
        RecommendedAction = new OpsFindingRecommendedAction
        {
            Kind = OperationClass.AdminConfigChange,
            Summary = $"Republish {LayerName}",
            ExecutionPayload = $"{{\"key\":\"{PlantedAdminKey}\"}}",
            Reason = $"{ClientAddress} changed",
            AutoSafe = false,
        },
    };

    private static Task<string> PushRecordedErrorAsync(Action<RecentErrorBuffer> record)
    {
        var buffer = new RecentErrorBuffer(Options.Create(new RecentErrorBufferOptions { Capacity = 5 }));
        record(buffer);
        return PushAsync(services => services.AddSingleton(buffer));
    }

    private static Task<string> PushFindingAsync(OpsFinding finding) =>
        PushAsync(services => services.AddScoped<IOpsFindingsService>(_ => new FakeOpsFindingsService([finding])));

    private static Task<string> PushFromInstanceAsync(string instanceId, string source) =>
        PushAsync(services => services.AddSingleton<IServerInstanceIdentity>(new FakeInstanceIdentity(instanceId, source)));

    private static async Task<string> PushAsync(Action<IServiceCollection> configure)
    {
        using var handler = new RecordingHandler(HttpStatusCode.Accepted);
        await using var provider = BuildFullTelemetryProvider(handler, configure: configure);

        await provider.GetRequiredService<SupportTelemetryPushClient>().PushIngestAsync(CancellationToken.None);

        return handler.Requests.Should().ContainSingle().Subject.Body;
    }

    private static void AssertHoldsNoPlantedValue(string body)
    {
        foreach (var planted in new[] { LayerName, ClientAddress, PlantedPassword, PlantedAdminKey })
        {
            body.Should().NotContain(planted);
        }
    }

    private static string? ReadInstanceId(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("instanceId").GetString();
    }

    private static JsonElement ReadOnlyError(string body) => ReadOnlyItem(body, "recentErrors");

    private static JsonElement ReadOnlyItem(string body, string list)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty(list).EnumerateArray().Should().ContainSingle().Subject.Clone();
    }

    private static string[] PropertyNames(JsonElement element) =>
        element.EnumerateObject().Select(property => property.Name).ToArray();
}
