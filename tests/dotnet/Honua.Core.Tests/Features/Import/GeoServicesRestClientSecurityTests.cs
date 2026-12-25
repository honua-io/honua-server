// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Import;

[Collection("SocketDescriptorMeasurement")]
public sealed class GeoServicesRestClientSecurityTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DiscoverServiceAsync_HttpScheme_ThrowsWithoutSendingRequest()
    {
        var handler = new CountingHandler();
        var client = CreateClient(handler, (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.DiscoverServiceAsync(
                "http://example.com/arcgis/rest/services/Test/FeatureServer",
                timeoutSeconds: 5,
                maxRetries: 0,
                CancellationToken.None));

        handler.RequestCount.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DiscoverServiceAsync_PrivateResolution_ThrowsWithoutSendingRequest()
    {
        var handler = new CountingHandler();
        var client = CreateClient(handler, (_, _) => Task.FromResult(new[] { IPAddress.Parse("127.0.0.1") }));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.DiscoverServiceAsync(
                "https://example.com/arcgis/rest/services/Test/FeatureServer",
                timeoutSeconds: 5,
                maxRetries: 0,
                CancellationToken.None));

        handler.RequestCount.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DiscoverServiceAsync_LayerUrl_ThrowsWithoutSendingRequest()
    {
        var handler = new CountingHandler();
        var client = CreateClient(handler, (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.DiscoverServiceAsync(
                "https://example.com/arcgis/rest/services/Test/FeatureServer/0",
                timeoutSeconds: 5,
                maxRetries: 0,
                CancellationToken.None));

        ex.Message.Should().Contain("service root");
        handler.RequestCount.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DiscoverServiceAsync_PublicResolution_SendsRequest()
    {
        var handler = new CountingHandler("""
            {
              "serviceDescription": "Test Service",
              "layers": []
            }
            """);
        var client = CreateClient(handler, (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var result = await client.DiscoverServiceAsync(
            "https://example.com/arcgis/rest/services/Test/FeatureServer",
            timeoutSeconds: 5,
            maxRetries: 0,
            CancellationToken.None);

        result.ServiceName.Should().Be("Test Service");
        handler.RequestCount.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DiscoverServiceAsync_WithGeneratedTokenCredentials_MintsTokenOnceAndSendsHeader()
    {
        var tokenRequests = 0;
        var seenHeaders = new List<(string? Auth, string? Referer)>();
        using var handler = CreateGeneratedTokenHandler(() => tokenRequests++, seenHeaders);
        var client = CreateClient(handler, (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var credentials = new GeoservicesCredentialDescriptor
        {
            Mode = GeoservicesAuthenticationModes.GeneratedToken,
            Username = "gis-editor",
            Password = "secret-pass",
            Referer = "https://console.example.com"
        };

        var first = await client.DiscoverServiceAsync(
            "https://example.com/arcgis/rest/services/Secured/FeatureServer", 5, 0, CancellationToken.None, credentials);
        var second = await client.DiscoverServiceAsync(
            "https://example.com/arcgis/rest/services/Secured/FeatureServer", 5, 0, CancellationToken.None, credentials);

        first.ServiceName.Should().Be("Secured Service");
        second.ServiceName.Should().Be("Secured Service");
        tokenRequests.Should().Be(1, "minted tokens should be cached across requests within their lifetime");
        seenHeaders.Should().HaveCount(2)
            .And.OnlyContain(h => h.Auth == "Bearer minted-arcgis-token" && h.Referer == "https://console.example.com/");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DiscoverServiceAsync_WithOutOfRangeGeneratedTokenExpiry_FallsBackWithoutThrowing()
    {
        using var handler = new DelegateHandler((request, _) =>
        {
            var body = request.RequestUri!.ToString().EndsWith("/gis/tokens/generateToken", StringComparison.Ordinal)
                ? """{"token":"minted-token","expires":99999999999999999}"""
                : """{"serviceDescription":"Secured Service","layers":[]}""";
            return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        });
        var client = CreateClient(handler, (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var credentials = new GeoservicesCredentialDescriptor
        {
            Mode = GeoservicesAuthenticationModes.GeneratedToken,
            Username = "gis-editor",
            Password = "secret-pass",
            Referer = "https://console.example.com"
        };

        var result = await client.DiscoverServiceAsync(
            "https://example.com/gis/rest/services/Secured/FeatureServer", 5, 0, CancellationToken.None, credentials);

        result.ServiceName.Should().Be("Secured Service");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(GeoservicesAuthenticationModes.Token, "https://other.example.com", null)]
    [InlineData(GeoservicesAuthenticationModes.Basic, "https://other.example.com", null)]
    [InlineData(GeoservicesAuthenticationModes.Token, null, null)]
    [InlineData(GeoservicesAuthenticationModes.GeneratedToken, "https://example.com", "https://tokens.example.net/generateToken")]
    public async Task DiscoverServiceAsync_WithReferencedSecretBoundElsewhere_SendsNoRequest(
        string mode, string? boundOrigin, string? tokenUrl)
    {
        using var handler = new DelegateHandler((_, _) => throw new InvalidOperationException("No request may be sent."));
        var client = CreateClient(handler, (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var usesToken = mode == GeoservicesAuthenticationModes.Token;
        var credentials = new GeoservicesCredentialDescriptor
        {
            Mode = mode,
            AccessToken = usesToken ? "resolved-token" : null,
            AccessTokenSecretReference = usesToken ? "env:SERVICE_TOKEN" : null,
            Username = usesToken ? null : "gis-editor",
            Password = usesToken ? null : "resolved-password",
            PasswordSecretReference = usesToken ? null : "env:SERVICE_PASSWORD",
            TokenUrl = tokenUrl,
            ResolvedSecretOrigins = boundOrigin is null ? [] : [new Uri(boundOrigin)]
        };

        var act = () => client.DiscoverServiceAsync(
            "https://example.com/server/rest/services/Secured/FeatureServer", 5, 0, CancellationToken.None, credentials);

        await act.Should().ThrowAsync<RequestSecretReferenceException>();
    }

    private static DelegateHandler CreateGeneratedTokenHandler(
        Action onTokenRequest,
        List<(string? Auth, string? Referer)> seenHeaders)
        => new((request, _) =>
        {
            var url = request.RequestUri!.ToString();
            if (url.EndsWith("/arcgis/tokens/generateToken", StringComparison.Ordinal))
            {
                onTokenRequest();
                request.Method.Should().Be(HttpMethod.Post);
                return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"token":"minted-arcgis-token","expires":4102444800000}""", Encoding.UTF8, "application/json")
                });
            }

            var auth = request.Headers.TryGetValues("X-Esri-Authorization", out var authValues) ? authValues.SingleOrDefault() : null;
            var referer = request.Headers.TryGetValues("Referer", out var refValues) ? refValues.SingleOrDefault() : null;
            seenHeaders.Add((auth, referer));
            url.Should().NotContain("minted-arcgis-token").And.NotContain("secret-pass");
            return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"serviceDescription":"Secured Service","layers":[]}""", Encoding.UTF8, "application/json")
            });
        });

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DiscoverServiceAsync_WithGeneratedTokenPointingAtPrivateTokenUrl_ThrowsBeforeSendingCredentials()
    {
        using var handler = new CountingHandler();
        var client = CreateClient(handler, (host, _) => Task.FromResult(
            host == "internal.example.com"
                ? new[] { IPAddress.Parse("10.0.0.5") }
                : new[] { IPAddress.Parse("93.184.216.34") }));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.DiscoverServiceAsync(
                "https://example.com/arcgis/rest/services/Secured/FeatureServer",
                timeoutSeconds: 5,
                maxRetries: 0,
                CancellationToken.None,
                new GeoservicesCredentialDescriptor
                {
                    Mode = GeoservicesAuthenticationModes.GeneratedToken,
                    Username = "gis-editor",
                    Password = "secret-pass",
                    TokenUrl = "https://internal.example.com/tokens/generateToken"
                }));

        handler.RequestCount.Should().Be(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task GetLayerInfoAsync_ParsesEditFieldsInfoAndTruncatedDomainFlags()
    {
        var layerJson = BuildTrackedLayerWithOversizedDomainJson();
        using var handler = new DelegateHandler((request, _) =>
        {
            var body = request.RequestUri!.ToString().Contains("/query", StringComparison.Ordinal) ? """{"count":5}""" : layerJson;
            return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        });

        var client = CreateClient(handler, (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        var info = await client.GetLayerInfoAsync(
            "https://example.com/arcgis/rest/services/Parcels/FeatureServer", 0, 5, 0, CancellationToken.None);

        info.EditFieldsInfo.Should().BeEquivalentTo(new GeoservicesEditFieldsInfo
        {
            CreatorField = "Created_User",
            CreationDateField = "Created_Date",
            EditorField = "Last_Edited_User",
            EditDateField = "Last_Edited_Date"
        });
        var bigCode = info.Fields.Single(f => f.Name == "BIG_CODE");
        bigCode.Domain.Should().BeNull();
        bigCode.DomainTruncated.Should().BeTrue();
        bigCode.TruncatedDomainName.Should().Be("HugeLookup");
    }

    private static string BuildTrackedLayerWithOversizedDomainJson()
    {
        var overCapEntries = string.Join(',',
            Enumerable.Range(1, GeoServicesFieldDomainParser.CodedValueDomainCap + 1)
                .Select(i => $"{{\"name\":\"V{i}\",\"code\":{i}}}"));
        return $$"""
            {
              "id": 0,
              "name": "Parcels",
              "geometryType": "esriGeometryPolygon",
              "editFieldsInfo": {
                "creationDateField": "Created_Date",
                "creatorField": "Created_User",
                "editDateField": "Last_Edited_Date",
                "editorField": "Last_Edited_User"
              },
              "fields": [
                { "name": "OBJECTID", "type": "esriFieldTypeOID" },
                { "name": "Created_User", "type": "esriFieldTypeString" },
                { "name": "Created_Date", "type": "esriFieldTypeDate" },
                { "name": "Last_Edited_User", "type": "esriFieldTypeString" },
                { "name": "Last_Edited_Date", "type": "esriFieldTypeDate" },
                {
                  "name": "BIG_CODE",
                  "type": "esriFieldTypeInteger",
                  "domain": { "type": "codedValue", "name": "HugeLookup", "codedValues": [{{overCapEntries}}] }
                }
              ]
            }
            """;
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task GetServiceMetadataAsync_WithBasicCredentials_SendsAuthorizationHeaderWithoutQuerySecret()
    {
        var handler = new RecordingHandler("{}");
        var client = CreateClient(handler, (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        using var document = await client.GetServiceMetadataAsync(
            "https://example.com/arcgis/rest/services/Test/FeatureServer?f=json",
            maxRetries: 0,
            timeoutSeconds: 5,
            new GeoservicesCredentialDescriptor
            {
                Mode = GeoservicesAuthenticationModes.Basic,
                Username = "scanner",
                Password = "private-password"
            },
            CancellationToken.None);

        handler.RequestCount.Should().Be(1);
        handler.LastRequestUri.Should().NotBeNull();
        handler.LastRequestUri!.Query.Should().NotContain("private-password");
        handler.LastAuthorizationHeader.Should().Be("Basic c2Nhbm5lcjpwcml2YXRlLXBhc3N3b3Jk");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task DiscoverServiceAsync_WhenRetryLogsTokenRequest_DoesNotLeakTokenValue()
    {
        const string accessToken = "retry-secret-token";
        var logger = new RecordingLogger<GeoServicesRestClient>();
        var handler = new TransientFailureHandler();
        var client = CreateClient(
            handler,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }),
            logger);

        var result = await client.DiscoverServiceAsync(
            "https://example.com/arcgis/rest/services/Test/FeatureServer",
            timeoutSeconds: 5,
            maxRetries: 1,
            CancellationToken.None,
            new GeoservicesCredentialDescriptor
            {
                Mode = GeoservicesAuthenticationModes.Token,
                AccessToken = accessToken
            });

        result.ServiceName.Should().Be("Retry Test");
        handler.RequestCount.Should().Be(2);
        logger.Messages.Should().NotContain(message => message.Contains(accessToken, StringComparison.Ordinal));
        logger.Messages.Should().NotContain(message => message.Contains("token=", StringComparison.OrdinalIgnoreCase));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ResolveAllowedAddressesAsync_MixedPublicAndPrivate_Throws()
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            GeoServicesRestClient.ResolveAllowedAddressesAsync(
                "example.com",
                (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.5") }),
                CancellationToken.None));

        ex.Message.Should().Contain("disallowed network address");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ResolveAllowedAddressesAsync_PublicIpLiteral_ReturnsAddress()
    {
        var addresses = await GeoServicesRestClient.ResolveAllowedAddressesAsync(
            "93.184.216.34",
            (_, _) => throw new InvalidOperationException("Resolver should not be called for literals."),
            CancellationToken.None);

        addresses.Should().ContainSingle();
        addresses[0].Should().Be(IPAddress.Parse("93.184.216.34"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void CreatePinnedDnsHttpMessageHandler_ConfiguresConnectCallback()
    {
        using var handler = Honua.Core.Features.Infrastructure.Validation.PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
            GeoServicesRestClient.PinnedDnsOptions);

        var socketsHandler = handler.Should().BeOfType<SocketsHttpHandler>().Subject;
        socketsHandler.ConnectCallback.Should().NotBeNull();
    }

    [Trait("Tier", "Fast")]
    [LinuxProcFdFact]
    public async Task CreatePinnedDnsHttpMessageHandler_CanceledConnect_DoesNotLeakSockets()
    {
        using var handler = Honua.Core.Features.Infrastructure.Validation.PinnedDnsConnector.CreatePinnedDnsHttpMessageHandler(
            GeoServicesRestClient.PinnedDnsOptions with
            {
                HostAddressResolver = (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") })
            });
        var socketsHandler = handler.Should().BeOfType<SocketsHttpHandler>().Subject;
        await SocketLeakAssertions.CanceledConnectDoesNotLeakAsync(socketsHandler);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task GetLayerInfoAsync_FeatureCountQueryCanceled_PropagatesCancellation()
    {
        // the feature-count query is best-effort enrichment and its failures are
        // swallowed into a null count — but a genuine cancellation must still propagate to
        // the caller instead of being reported as "count unavailable".
        using var cts = new CancellationTokenSource();
        var handler = new CancelingSecondRequestHandler(cts, """
            { "id": 0, "name": "Layer 0" }
            """);
        var client = CreateClient(handler, (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GetLayerInfoAsync(
                "https://example.com/arcgis/rest/services/Test/FeatureServer",
                layerId: 0,
                timeoutSeconds: 5,
                maxRetries: 0,
                cts.Token));
    }

    private static GeoServicesRestClient CreateClient(
        HttpMessageHandler handler,
        Func<string, CancellationToken, Task<IPAddress[]>> resolver,
        ILogger<GeoServicesRestClient>? logger = null)
    {
        var httpClient = new HttpClient(handler);
        return new GeoServicesRestClient(httpClient, logger ?? NullLogger<GeoServicesRestClient>.Instance, resolver);
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        private readonly string _jsonResponse;
        private int _requestCount;

        public CountingHandler(string jsonResponse = "{}")
        {
            _jsonResponse = jsonResponse;
        }

        public int RequestCount => _requestCount;

        // Response ownership transfers to the caller via the return value
        // (HttpClient's pipeline disposes it); nothing leaks here.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            return Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_jsonResponse, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly string _jsonResponse;
        private int _requestCount;

        public RecordingHandler(string jsonResponse)
        {
            _jsonResponse = jsonResponse;
        }

        public int RequestCount => _requestCount;

        public Uri? LastRequestUri { get; private set; }

        public string? LastAuthorizationHeader { get; private set; }

        // Response ownership transfers to the caller via the return value
        // (HttpClient's pipeline disposes it); nothing leaks here.
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            LastRequestUri = request.RequestUri;
            LastAuthorizationHeader = request.Headers.Authorization?.ToString();
            return Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_jsonResponse, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class TransientFailureHandler : HttpMessageHandler
    {
        private int _requestCount;

        public int RequestCount => _requestCount;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _requestCount) == 1)
            {
                throw new HttpRequestException($"Transient ArcGIS failure for {request.RequestUri}");
            }

            // Response ownership transfers to the caller via the return value
            // (HttpClient's pipeline disposes it); nothing leaks here.
            return Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "serviceDescription": "Retry Test",
                      "layers": []
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }

    private sealed class CancelingSecondRequestHandler : HttpMessageHandler
    {
        private readonly CancellationTokenSource _cancellation;
        private readonly string _firstResponse;
        private int _requestCount;

        public CancelingSecondRequestHandler(CancellationTokenSource cancellation, string firstResponse)
        {
            _cancellation = cancellation;
            _firstResponse = firstResponse;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _requestCount) == 1)
            {
                // Response ownership transfers to the caller via the return value
                // (HttpClient's pipeline disposes it); nothing leaks here.
                return Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_firstResponse, Encoding.UTF8, "application/json")
                });
            }

            // Simulate the feature-count query observing cancellation by the caller.
            _cancellation.Cancel();
            throw new OperationCanceledException("Simulated cancellation of the feature-count query.");
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
            if (exception != null)
            {
                Messages.Add(exception.ToString());
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }
}
