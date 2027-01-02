// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Honua.Core.Features.Migration.Services;
using Honua.TestKit;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ServiceCollectionExtensionsGeoServicesClientTests
{
    private const string ServiceUrl = "https://gis.example.com/gis/rest/services/Parcels/FeatureServer";

    [Fact]
    public async Task AddPostgreSqlServices_GeoServicesRestClient_On503_SendsExactOuterRetryCountWithoutHandlerRetries()
    {
        var handler = new CountingStubHandler(_ => JsonResponse("""{"error":{"code":503,"message":"busy"}}""", HttpStatusCode.ServiceUnavailable));
        var logger = new RecordingLogger<GeoServicesRestClient>();
        await using var provider = BuildProvider(handler);
        var client = CreateComposedClient(provider, logger);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.QueryFeatureCountAsync(ServiceUrl, 0, null, timeoutSeconds: 5, maxRetries: 0, CancellationToken.None));

        exception.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        handler.RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task AddPostgreSqlServices_GeoServicesRestClient_On429WithRetryAfter_HonorsRetryAfterWithExactAttemptCount()
    {
        var handler = new CountingStubHandler(attempt =>
        {
            if (attempt > 1)
            {
                return JsonResponse("""{"count":7}""");
            }

            var response = JsonResponse("""{"error":{"code":429,"message":"rate limited"}}""", HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            return response;
        });
        var logger = new RecordingLogger<GeoServicesRestClient>();
        await using var provider = BuildProvider(handler);
        var client = CreateComposedClient(provider, logger);

        var count = await client.QueryFeatureCountAsync(ServiceUrl, 0, null, timeoutSeconds: 10, maxRetries: 1, CancellationToken.None);

        count.Should().Be(7);
        handler.RequestCount.Should().Be(2);
        var retryEntry = logger.Entries.Should().ContainSingle(static e => e.EventId.Id == 7504).Subject;
        var delaySeconds = ((IEnumerable<KeyValuePair<string, object?>>)retryEntry.State!)
            .Single(static p => p.Key == "DelaySeconds").Value.Should().BeOfType<double>().Subject;
        delaySeconds.Should().BeApproximately(3.0, 0.01);
    }

    private static ServiceProvider BuildProvider(HttpMessageHandler primaryHandler)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=honua_test;Username=honua;Password=test"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgreSqlServices(configuration, TestCoreSchemaMigrations.Manifest);
        services.AddHttpClient<GeoServicesRestClient>()
            .ConfigurePrimaryHttpMessageHandler(() => primaryHandler);
        return services.BuildServiceProvider();
    }

    private static GeoServicesRestClient CreateComposedClient(ServiceProvider provider, ILogger<GeoServicesRestClient> logger)
    {
        var httpClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(GeoServicesRestClient));
        return new GeoServicesRestClient(
            httpClient,
            logger,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
    }

    private static CallerOwnedHttpResponseMessage JsonResponse(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class CountingStubHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _requestCount;

        public int RequestCount => Volatile.Read(ref _requestCount);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref _requestCount);
            return Task.FromResult(respond(attempt));
        }
    }
}
