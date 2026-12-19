// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Streaming;

[Collection("Database")]
[Protocol(TestProtocols.Streaming)]
[Operation(Operations.Streaming)]
public sealed class FeatureStreamSnapshotSecurityTests
{
    private const string SnapshotPath = "/api/v1/streaming/features?serviceId=test&layers=0&mode=snapshot";

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_SnapshotMode_RowPolicyAddedDuringPageRead_FailsClosed()
    {
        var gate = new MidSnapshotPolicySwitch();
        var fixture = new WebAppFixture()
            .ReplaceService<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Pro))
            .ReplaceService<IRowLevelSecurityFilterSource>(gate)
            .ConfigureServices(services => WrapFeatureReader(services, gate));
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateAdminClient();
            await SeedFeatureAsync(fixture, client);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var events = await ReadSseSnapshotEventsAsync(client, SnapshotPath, cts.Token);

            events.Should().NotContain(e => e.Name == "snapshot-feature");
            events.Should().NotContain(e => e.Name == "snapshot-end");
            events.Should().Contain(e => e.Name == "status" && e.Data.GetProperty("status").GetString() == "error");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task SeedFeatureAsync(WebAppFixture fixture, HttpClient client)
    {
        fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Query", "Create", "Update", "Delete"]);
        const string payload = """
            [
                {
                    "id": 0,
                    "adds": [
                        {
                            "attributes": { "name": "visible-point", "description": "secret-value" },
                            "geometry": { "x": -157.85, "y": 21.30 }
                        }
                    ]
                }
            ]
            """;
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["adds"] = payload
        });
        using var response = await client.PostAsync("/rest/services/test/FeatureServer/0/applyEdits", content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
    }

    private static async Task<List<(string Name, JsonElement Data)>> ReadSseSnapshotEventsAsync(
        HttpClient client, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await DrainSseSnapshotAsync(reader, cancellationToken);
    }

    private static async Task<List<(string Name, JsonElement Data)>> DrainSseSnapshotAsync(
        StreamReader reader, CancellationToken cancellationToken)
    {
        var events = new List<(string Name, JsonElement Data)>();
        string? eventName = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                break;
            }

            if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                eventName = line["event: ".Length..];
                continue;
            }

            if (!line.StartsWith("data: ", StringComparison.Ordinal))
            {
                continue;
            }

            using var doc = JsonDocument.Parse(line["data: ".Length..]);
            var data = doc.RootElement.Clone();
            var name = eventName ?? "message";
            eventName = null;
            events.Add((name, data));
            if (name is "snapshot-end" or "snapshot"
                || (name == "status" && data.TryGetProperty("status", out var status) && status.GetString() == "error"))
            {
                break;
            }
        }

        return events;
    }

    private sealed class MidSnapshotPolicySwitch : IRowLevelSecurityFilterSource
    {
        private static readonly FilterExpression Policy =
            new BinaryExpression(new PropertyReference("name"), BinaryOperator.Equal, new Literal("allowed-only", LiteralType.Text));

        private int _armed;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public Task<SqlFragment?> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
            => Task.FromResult<SqlFragment?>(null);

        public Task<IReadOnlyList<FilterExpression>> ResolveExpressionsAsync(
            MetadataV2Object resource,
            CancellationToken cancellationToken = default)
            => Volatile.Read(ref _armed) == 0
                ? Task.FromResult<IReadOnlyList<FilterExpression>>([])
                : Task.FromResult<IReadOnlyList<FilterExpression>>([Policy]);
    }

    private static void WrapFeatureReader(IServiceCollection services, MidSnapshotPolicySwitch gate)
    {
        var original = services.Last(d => d.ServiceType == typeof(IFeatureReader));
        services.Replace(ServiceDescriptor.Describe(
            typeof(IFeatureReader),
            sp => TriggeringFeatureReaderProxy.Create(ResolveOriginalReader(sp, original), gate),
            original.Lifetime));
    }

    private static IFeatureReader ResolveOriginalReader(IServiceProvider sp, ServiceDescriptor descriptor)
        => (IFeatureReader)(descriptor.ImplementationInstance
            ?? descriptor.ImplementationFactory?.Invoke(sp)
            ?? ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!));

#pragma warning disable CA1852 // DispatchProxy subclasses this proxy type at runtime.
    private class TriggeringFeatureReaderProxy : DispatchProxy
#pragma warning restore CA1852
    {
        private IFeatureReader _inner = null!;
        private MidSnapshotPolicySwitch _gate = null!;
        private int _queries;

        public static IFeatureReader Create(IFeatureReader inner, MidSnapshotPolicySwitch gate)
        {
            var proxy = Create<IFeatureReader, TriggeringFeatureReaderProxy>();
            var typed = (TriggeringFeatureReaderProxy)(object)proxy;
            typed._inner = inner;
            typed._gate = gate;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IFeatureReader.QueryAsync)
                && Interlocked.Increment(ref _queries) >= 2)
            {
                _gate.Arm();
            }

            return targetMethod!.Invoke(_inner, args);
        }
    }
}
