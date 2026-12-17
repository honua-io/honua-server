// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.Realtime;
using Honua.Server.Features.Collaboration.FeatureLocks;
using Honua.Server.Features.Realtime;
using Honua.Server.Tests.Features.Streaming;
using Honua.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Honua.Server.Tests.Realtime;

public enum TaskStopMode
{
    Graceful,
    MidStream
}

internal enum TwoHostProfile
{
    Standard,
    SensorThings,
    SecurityTriggers,
    SharedFeatureLocks
}

internal sealed record TwoHostSetup(
    TwoHostProfile Profile = TwoHostProfile.Standard,
    IReadOnlyDictionary<string, string?>? Overrides = null);

internal sealed record PortalTokenSpec(
    string Subject,
    IReadOnlyList<string> Roles,
    string? Tenant = null);

internal sealed record SseEventFrame
{
    public required string EventName { get; init; }
    public string? Id { get; init; }
    public required string Data { get; init; }
    public required long ReceivedAt { get; init; }
}

internal sealed record SseRequestSpec
{
    public required string Path { get; init; }
    public string? BearerToken { get; init; }
    public string? LastEventId { get; init; }
    public string? Referer { get; init; }
}

// Shared two-host lifecycle helper for cross-node realtime acceptance suites.
internal sealed class TwoHostPair : IAsyncDisposable
{
    private const string SecurityMigration = "Honua.Server.Migrations.224_CreateRealtimeSecurityTriggers.sql";
    private const string FeatureLocksMigration = "Honua.Server.Migrations.180_CreateFeatureLocks.sql";

    private TwoHostPair(WebAppFixture taskA, WebAppFixture taskB, string? leaseSchema)
    {
        TaskA = taskA;
        TaskB = taskB;
        _leaseSchema = leaseSchema;
    }

    private readonly string? _leaseSchema;
    private bool _taskBDisposed;

    public WebAppFixture TaskA { get; }

    public WebAppFixture TaskB { get; }

    private enum HostRole
    {
        Primary,
        Secondary
    }

    public static async Task<TwoHostPair> StartAsync(TwoHostSetup setup, CancellationToken ct)
    {
        var leaseSchema = setup.Profile == TwoHostProfile.SharedFeatureLocks
            ? "rt_locks_" + Guid.NewGuid().ToString("N")
            : null;
        var taskA = BuildHost(setup, HostRole.Primary, leaseSchema);
        await taskA.InitializeAsync();
        await PrepareSharedSchemaAsync(taskA, setup.Profile, leaseSchema);
        var taskB = BuildHost(setup, HostRole.Secondary, leaseSchema);
        if (setup.Profile == TwoHostProfile.SensorThings)
        {
            taskB = taskB.UseDatabaseOf(taskA.Postgres);
        }

        taskB = taskB.ShareSchemaWith(taskA);
        await taskB.InitializeAsync();
        AssertIndependentCrossNodeHosts(taskA, taskB);
        await WaitForListenersAsync(taskA, taskB, ct);
        return new TwoHostPair(taskA, taskB, leaseSchema);
    }

    public async Task StopTaskBAsync()
    {
        if (!_taskBDisposed)
        {
            _taskBDisposed = true;
            await TaskB.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopTaskBAsync();
        if (_leaseSchema is not null)
        {
            await TaskA.Postgres.DropSchemaAsync(_leaseSchema);
        }

        await TaskA.DisposeAsync();
    }

    private static WebAppFixture BuildHost(TwoHostSetup setup, HostRole role, string? leaseSchema)
    {
        var overrides = BuildOverrides(setup);
        var host = TwoHostFeatureHarness.NewHost(overrides);
        if (setup.Profile == TwoHostProfile.SensorThings)
        {
            host = host.UseInstalledSchema();
            if (role == HostRole.Primary)
            {
                host = host.UseSeed("tests/seed/sensorthings.yaml");
            }
        }
        else if (setup.Profile == TwoHostProfile.SecurityTriggers)
        {
            host = host.WithPostgresStreamCredentials();
        }
        else if (leaseSchema is not null)
        {
            host = ConfigureSharedLocks(host, leaseSchema);
        }

        return host;
    }

    private static Dictionary<string, string?> BuildOverrides(TwoHostSetup setup)
    {
        var merged = new Dictionary<string, string?>
        {
            ["HONUA_ADMIN_PASSWORD"] = WebAppFixture.SharedAdminPassword
        };
        if (setup.Profile == TwoHostProfile.SecurityTriggers)
        {
            merged["HONUA_DEV_AUTH"] = "false";
            merged["Realtime:SecurityBackstopInterval"] = "00:00:30";
            merged["FeatureStreaming:SubscriberPolicyRefreshInterval"] = "00:00:30";
        }
        else if (setup.Profile == TwoHostProfile.SensorThings)
        {
            merged["HONUA_DEV_AUTH"] = "false";
        }

        foreach (var (key, value) in setup.Overrides ?? new Dictionary<string, string?>())
        {
            merged[key] = value;
        }

        return merged;
    }

    private static WebAppFixture ConfigureSharedLocks(WebAppFixture host, string leaseSchema)
        => host.ConfigureServices(services =>
        {
            services.RemoveAll<IFeatureLockService>();
            services.AddSingleton<IFeatureLockService>(sp => new PostgresFeatureLockService(
                new JobStoreDatabase(sp.GetRequiredService<NpgsqlDataSource>(), leaseSchema)));
        });

    private static async Task PrepareSharedSchemaAsync(
        WebAppFixture taskA, TwoHostProfile profile, string? leaseSchema)
    {
        if (profile == TwoHostProfile.SecurityTriggers)
        {
            await ApplyMigrationAsync(taskA, SecurityMigration, "honua");
        }

        if (leaseSchema is not null)
        {
            await taskA.Postgres.CreateSchemaUnderLockAsync(leaseSchema);
            await ApplyMigrationAsync(taskA, FeatureLocksMigration, JobStoreDatabase.QuoteIdentifier(leaseSchema));
        }
    }

    private static async Task ApplyMigrationAsync(WebAppFixture host, string resourceName, string targetSchema)
    {
        await using var stream = typeof(PostgresRealtimeEventLog).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Migration '{resourceName}' was not found.");
        using var reader = new StreamReader(stream);
        var sql = (await reader.ReadToEndAsync()).Replace("$HonuaSchema$", targetSchema, StringComparison.Ordinal);
        await host.Postgres.ExecuteDdlUnderLockAsync(sql);
    }

    private static void AssertIndependentCrossNodeHosts(WebAppFixture taskA, WebAppFixture taskB)
    {
        taskA.Client.BaseAddress.Should().NotBe(taskB.Client.BaseAddress);
        taskA.CurrentSchema.Should().Be(taskB.CurrentSchema);
        var providerA = taskA.GetService<IRealtimeFanoutProvider>();
        var providerB = taskB.GetService<IRealtimeFanoutProvider>();
        providerA.Should().NotBeSameAs(providerB);
        providerA.Capabilities.CrossNode.Should().BeTrue();
        providerB.Capabilities.CrossNode.Should().BeTrue();
    }

    private static async Task WaitForListenersAsync(WebAppFixture taskA, WebAppFixture taskB, CancellationToken ct)
    {
        var listenerA = taskA.GetService<RealtimeListener>();
        var listenerB = taskB.GetService<RealtimeListener>();
        while (!listenerA.IsConnected || !listenerB.IsConnected)
        {
            await Task.Delay(20, ct);
        }
    }
}

internal static class TwoHostPortalAuth
{
    public const string DefaultReferer = "https://twohost-realtime.example/";

    public static async Task<string> IssueTokenAsync(
        WebAppFixture host, PortalTokenSpec spec, CancellationToken ct)
    {
        var issuer = host.GetService<IPortalTokenIssuer>();
        var issued = await issuer.IssueAsync(
            new PortalTokenIssueRequest(
                spec.Subject,
                spec.Subject,
                spec.Tenant,
                spec.Roles,
                PortalTokenClientType.Referer,
                DefaultReferer,
                DateTimeOffset.UtcNow.AddMinutes(10)),
            ct);
        return issued.Token;
    }

    public static async Task<HttpResponseMessage> OpenSseAsync(
        HttpClient client, SseRequestSpec spec, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, spec.Path);
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (spec.BearerToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", spec.BearerToken);
            request.Headers.Referrer = new Uri(spec.Referer ?? DefaultReferer);
        }

        if (spec.LastEventId is not null)
        {
            request.Headers.Add("Last-Event-ID", spec.LastEventId);
        }

        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        try
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Content.Headers.ContentType?.MediaType.Should().Be("text/event-stream");
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}

internal static class SseEventReader
{
    public static async Task<SseEventFrame?> ReadNextAsync(StreamReader reader, CancellationToken ct)
    {
        var builder = new SseFrameBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0)
            {
                if (builder.TryBuild() is { } frame)
                {
                    return frame;
                }

                continue;
            }

            builder.Consume(line);
        }

        return null;
    }

    public static async Task<SseEventFrame> WaitForEventAsync(
        StreamReader reader, string eventName, CancellationToken ct)
    {
        while (await ReadNextAsync(reader, ct) is { } frame)
        {
            if (frame.EventName == eventName)
            {
                return frame;
            }
        }

        throw new EndOfStreamException($"SSE stream closed before delivering event '{eventName}'.");
    }

    private sealed class SseFrameBuilder
    {
        private string? _eventName;
        private string? _id;
        private readonly StringBuilder _data = new();

        public void Consume(string line)
        {
            if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                _eventName = line[7..];
            }
            else if (line.StartsWith("id: ", StringComparison.Ordinal))
            {
                _id = line[4..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                if (_data.Length > 0)
                {
                    _data.Append('\n');
                }

                _data.Append(line[6..]);
            }
        }

        public SseEventFrame? TryBuild()
        {
            if (_eventName is null && _data.Length == 0)
            {
                return null;
            }

            return new SseEventFrame
            {
                EventName = _eventName ?? "message",
                Id = _id,
                Data = _data.ToString(),
                ReceivedAt = Stopwatch.GetTimestamp()
            };
        }
    }
}
