// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.Query)]
public sealed class RequestLineCallerTests : IAsyncLifetime
{
    private const string Path = "/rest/services/test/FeatureServer/0/query";
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(20);

    private readonly LogEventCapture _logs = new();
    private readonly WebAppFixture _app;

    public RequestLineCallerTests()
        => _app = new WebAppFixture()
            .WithTestAuthorization()
            .ConfigureServices(services => services.AddSingleton<ILoggerProvider>(_logs));

    public Task InitializeAsync() => _app.InitializeAsync();

    public Task DisposeAsync() => _app.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task SignedInRequest_IsLoggedWithItsCallerAndTheNamesOfItsParameters()
    {
        using var client = _app.CreateAdminClient();

        using var response = await client.GetAsync($"{Path}?where=name%3D%27private-filter%27&outFields=name&f=json");

        var line = await RequestLineAsync();
        Assert.False(string.IsNullOrWhiteSpace(Text(line, "CallerId")), "the request line names no caller");
        Assert.Equal(["f", "outFields", "where"], Text(line, "QueryParameters").Split(',').Order(StringComparer.Ordinal));
        Assert.DoesNotContain(line.Properties.Values, value => value?.ToString()?.Contains("private-filter", StringComparison.Ordinal) == true);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task AnonymousRequestWithoutParameters_IsLoggedWithoutEither()
    {
        using var client = _app.CreateClient();

        using var response = await client.GetAsync(Path);

        var line = await RequestLineAsync();
        Assert.DoesNotContain("CallerId", line.Properties.Keys);
        Assert.DoesNotContain("QueryParameters", line.Properties.Keys);
    }

    private static string Text(CapturedLogEvent line, string property)
        => line.Properties.GetValueOrDefault(property)?.ToString()?.Trim('"') ?? string.Empty;

    // The line is written after the response has been sent.
    private async Task<CapturedLogEvent> RequestLineAsync()
    {
        using var limit = new CancellationTokenSource(WaitLimit);
        while (true)
        {
            if (_logs.Events.LastOrDefault(entry => entry.Properties.ContainsKey("HonuaProtocol") && Text(entry, "RequestPath") == Path) is { } line)
            {
                return line;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), limit.Token);
        }
    }
}
