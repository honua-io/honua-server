// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.Licensing.Domain;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed class ServedAnswerHost : IAsyncLifetime
{
    internal WebAppFixture App { get; }

    internal LogEventCapture Logs { get; } = new();

    public ServedAnswerHost()
        => App = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .ConfigureServices(services => services.AddSingleton<ILoggerProvider>(Logs));

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        App.EnableV2ServiceEditingCapabilities("test", ["Create", "Update", "Delete"]);
    }

    public Task DisposeAsync() => App.DisposeAsync();
}

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class ServedAnswerLogTests(ServedAnswerHost host) : IClassFixture<ServedAnswerHost>
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/applyEdits")]
    public async Task ServiceEditThatAppliesOneLayerOfTwo_HasNoErrorCodeInItsRequestLine()
    {
        const string path = "/rest/services/test/FeatureServer/applyEdits";
        const string addToALayerAndToAMissingOne = """
            [
              {"id": 0, "adds": [{"attributes": {"name": "applied"}, "geometry": {"x": -157.8, "y": 21.3}}]},
              {"id": 99, "adds": [{"attributes": {"name": "not applied"}, "geometry": {"x": -157.8, "y": 21.3}}]}
            ]
            """;
        host.Logs.Events.Clear();
        using var content = new StringContent(addToALayerAndToAMissingOne, Encoding.UTF8, "application/json");

        using var response = await host.App.Client.PostAsync($"{path}?rollbackOnFailure=false", content);

        var payload = await response.Content.ReadAsStringAsync();
        using var body = JsonDocument.Parse(payload);
        Assert.True(body.RootElement.ValueKind == JsonValueKind.Array, payload);
        Assert.True(body.RootElement[0].GetProperty("addResults")[0].GetProperty("success").GetBoolean(), payload);
        Assert.False(body.RootElement[1].GetProperty("addResults")[0].GetProperty("success").GetBoolean(), payload);
        Assert.DoesNotContain("ErrorCode", (await RequestLineAsync(path)).Properties.Keys);
    }

    private async Task<CapturedLogEvent> RequestLineAsync(string path)
    {
        CapturedLogEvent? line = null;
        await WaitUntilAsync(() =>
        {
            line = host.Logs.Events.LastOrDefault(entry =>
                entry.Properties.ContainsKey("HonuaProtocol") && entry.Properties["RequestPath"]?.ToString()?.Trim('"') == path);
            return Task.FromResult(line is not null);
        });
        return line!;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var limit = new CancellationTokenSource(WaitLimit);
        while (!await condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), limit.Token);
        }
    }
}
