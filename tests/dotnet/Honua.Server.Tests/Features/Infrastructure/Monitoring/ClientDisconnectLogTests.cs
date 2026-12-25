// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Server.Tests.Infrastructure;
using Honua.ServiceDefaults;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed class ClientDisconnectHost : IAsyncLifetime
{
    internal WebAppFixture App { get; }

    internal LogEventCapture Logs { get; } = new();

    internal UnansweredFieldMaskSource? FieldMasks { get; set; }

    public ClientDisconnectHost()
        => App = new WebAppFixture().ConfigureServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(Logs);
            services.AddScoped<IFieldMaskSource>(provider =>
                (IFieldMaskSource?)FieldMasks ?? ActivatorUtilities.CreateInstance<FieldMaskSource>(provider));
        });

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

internal sealed class UnansweredFieldMaskSource : IFieldMaskSource
{
    private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Asked => _asked.Task;

    public async Task<ImmutableArray<string>> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
    {
        _asked.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return [];
    }
}

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class ClientDisconnectLogTests(ClientDisconnectHost host) : IClassFixture<ClientDisconnectHost>
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    [IntegrationTheory]
    [InlineData("/rest/services/test/FeatureServer/query", "layerDefs=%7B%220%22%3A%221%3D1%22%7D&f=json")]
    [InlineData("/rest/services/test/FeatureServer/0", "f=json")]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/query")]
    public async Task ReadWhoseClientLeft_IsNotLoggedAsAnError(string path, string query)
    {
        await using var connection = await host.App.Postgres.GetConnectionAsync(host.App.CurrentSchema!);
        await using var transaction = await connection.BeginTransactionAsync();
        await using var blockReads = new NpgsqlCommand("LOCK TABLE features IN ACCESS EXCLUSIVE MODE", connection, transaction);
        await blockReads.ExecuteNonQueryAsync();

        await AssertLeavingIsNotLoggedAsAnErrorAsync(path, query, request => WaitForABlockedReadAsync(connection, request));
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    public async Task ServiceMetadataWhoseClientLeft_IsNotLoggedAsAnError()
    {
        var unanswered = new UnansweredFieldMaskSource();
        host.FieldMasks = unanswered;
        try
        {
            await AssertLeavingIsNotLoggedAsAnErrorAsync(
                "/rest/services/test/FeatureServer", "f=json", _ => unanswered.Asked.WaitAsync(WaitLimit));
        }
        finally
        {
            host.FieldMasks = null;
        }
    }

    private async Task AssertLeavingIsNotLoggedAsAnErrorAsync(
        string path, string query, Func<Task<HttpResponseMessage>, Task> waitUntilTheServerIsBusy)
    {
        host.Logs.Events.Clear();
        var errorsBefore = CountServerErrors();
        using var client = new CancellationTokenSource();

        var request = host.App.Client.GetAsync($"{path}?{query}", client.Token);
        await waitUntilTheServerIsBusy(request);
        await client.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        await WaitForTheRequestLineAsync(path);
        Assert.DoesNotContain(host.Logs.Events, entry =>
            entry.Level >= LogLevel.Error && entry.Exception is OperationCanceledException);
        Assert.DoesNotContain(host.Logs.Events, entry => IsRequestLine(entry, path) && entry.Properties.ContainsKey("ErrorCode"));
        Assert.Equal(errorsBefore, CountServerErrors());
    }

    private static long CountServerErrors()
        => HonuaTelemetry.GetServingLatencySnapshot().Protocols
            .SingleOrDefault(item => item.Protocol == HonuaTelemetry.Protocols.FeatureServer)?.ErrorCount ?? 0;

    private static async Task WaitForABlockedReadAsync(NpgsqlConnection connection, Task<HttpResponseMessage> request)
    {
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_locks WHERE NOT granted AND relation = 'features'::regclass", connection);
        await WaitUntilAsync(async () =>
        {
            Assert.False(request.IsCompleted, "The request finished without reading the locked table.");
            return (long)(await command.ExecuteScalarAsync())! > 0;
        });
    }

    private Task WaitForTheRequestLineAsync(string path)
        => WaitUntilAsync(() => Task.FromResult(host.Logs.Events.Any(entry => IsRequestLine(entry, path))));

    private static bool IsRequestLine(CapturedLogEvent entry, string path)
        => entry.Properties.ContainsKey("HonuaProtocol") && entry.Properties["RequestPath"]?.ToString()?.Trim('"') == path;

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var limit = new CancellationTokenSource(WaitLimit);
        while (!await condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), limit.Token);
        }
    }
}
