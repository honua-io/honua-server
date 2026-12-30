// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Server.Tests.Features.Protocols.GeoServices.NAServer;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GPServer;

[Collection("Database.GeoServicesCatalog")]
[Protocol(TestProtocols.GPServer)]
public sealed class FindRoutesExecuteTests(FindRoutesExecuteTestsFixture fixture)
    : IClassFixture<FindRoutesExecuteTestsFixture>
{
    private const string Stops = "-157.858333,21.306944;-157.862,21.31";

    [IntegrationTheory]
    [InlineData("GPServer", false, false)]
    [InlineData("GPServer", true, false)]
    [InlineData("NAServer", false, false)]
    [InlineData("NAServer", true, false)]
    [InlineData("GPServer", false, true)]
    [InlineData("GPServer", true, true)]
    [InlineData("NAServer", false, true)]
    [InlineData("NAServer", true, true)]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    [Endpoint("GET /rest/services/{serviceId}/NAServer/FindRoutes/execute")]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/FindRoutes/execute")]
    public async Task Execute_DefaultOrSupportedOptions_MatchesCanonicalRouteSolve(string service, bool post, bool explicitOptions)
    {
        var parameters = new Dictionary<string, string> { ["f"] = "json", ["Stops"] = Stops };
        if (explicitOptions)
        {
            parameters["Measurement_Units"] = "Minutes";
            parameters["Reorder_Stops_to_Find_Optimal_Routes"] = "false";
            parameters["Travel_Mode"] = "walking";
        }

        fixture.Requests.Clear();
        using var actual = await ExecuteAsync(service, post, parameters);
        var findRoutesRequest = fixture.Requests.Single();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["stops"] = Stops,
            ["travelMode"] = explicitOptions ? "walking" : "",
        });
        using var response = await fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/NAServer/Route/solve", content);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var canonical = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        fixture.Requests.Should().HaveCount(2);
        findRoutesRequest.Should().BeEquivalentTo(fixture.Requests.Last());
        findRoutesRequest.Stops.Should().Equal(new RoutePoint(-157.858333, 21.306944), new RoutePoint(-157.862, 21.31));
        findRoutesRequest.TravelMode.Should().Be(explicitOptions ? "walking" : null);
        var results = actual.RootElement.GetProperty("results");
        results[0].GetProperty("paramName").GetString().Should().Be("Output_Routes");
        var routeValue = results[0].GetProperty("value");
        var canonicalRoutes = canonical.RootElement.GetProperty("routes");
        // GP record sets carry field schema that the NAServer route feature set does not.
        foreach (var name in new[] { "geometryType", "spatialReference", "features" })
        {
            routeValue.GetProperty(name).GetRawText().Should().Be(canonicalRoutes.GetProperty(name).GetRawText());
        }

        var fields = routeValue.GetProperty("fields");
        fields.GetArrayLength().Should().Be(3);
        fields[0].GetProperty("name").GetString().Should().Be("Name");
        fields[1].GetProperty("name").GetString().Should().Be("Total_Length");
        fields[2].GetProperty("name").GetString().Should().Be("Total_TravelTime");
        results[1].GetProperty("value").GetBoolean().Should().BeTrue();
    }

    [IntegrationTheory]
    [InlineData("GPServer")]
    [InlineData("NAServer")]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/FindRoutes/execute")]
    public async Task Execute_UnsupportedOptionsOrAliases_RejectsBeforeSolving(string service)
    {
        var rejected = new (string Key, string Value, string Error)[]
        {
            ("Measurement_Units", "Kilometers", "Minutes"),
            ("measurementUnits", "Hours", "Minutes"),
            ("impedanceAttributeName", "Kilometers", "TravelTime"),
            ("Reorder_Stops_to_Find_Optimal_Routes", "true", "input order"),
            ("Reorder_Stops_to_Find_Optimal_Route", "true", "input order"),
            ("findBestSequence", "true", "input order"),
            ("Reorder_Stops_to_Find_Optimal_Routes", "invalid", "input order"),
            ("Travel_Mode", "flying", "not supported"),
            ("travelMode", "flying", "conflict"),
            ("f", "xml", "Unsupported output format"),
            ("Point_Barriers", """{"features":[{"geometry":{"x":-157.86,"y":21.31}}]}""", "Point barriers"),
            ("barriers", """{"features":[{"geometry":{"x":-157.86,"y":21.31}}]}""", "Point barriers"),
            ("Return_to_Start", "true", "not supported"),
            ("Stops", "-157.858333,21.306944", "At least two"),
        };
        fixture.Requests.Clear();
        foreach (var (key, value, error) in rejected)
        {
            var parameters = new Dictionary<string, string>
            {
                ["f"] = "json",
                ["Stops"] = Stops,
                ["Travel_Mode"] = "driving",
                ["Measurement_Units"] = "Minutes",
                ["Reorder_Stops_to_Find_Optimal_Routes"] = "false",
            };
            parameters[key] = value;
            using var document = await ExecuteAsync(service, true, parameters);
            document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
            document.RootElement.GetProperty("error").GetRawText().Should().Contain(error);
            document.RootElement.TryGetProperty("results", out _).Should().BeFalse();
        }
        fixture.Requests.Should().BeEmpty("unsupported inputs must never reach the provider");
    }

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("GET /rest/services/{serviceId}/NAServer/FindRoutes/execute")]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/FindRoutes/execute")]
    public async Task Execute_PublishedDefaults_WorkOnBothAnonymousNaServerMethods()
    {
        using var metadataResponse = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/NAServer/FindRoutes?f=json");
        metadataResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        using var metadata = JsonDocument.Parse(await metadataResponse.Content.ReadAsStringAsync());
        var parameters = new Dictionary<string, string> { ["f"] = "json", ["Stops"] = Stops };
        foreach (var parameter in metadata.RootElement.GetProperty("parameters").EnumerateArray())
        {
            var defaultValue = parameter.GetProperty("defaultValue");
            if (parameter.GetProperty("direction").GetString() == "esriGPParameterDirectionInput" &&
                defaultValue.ValueKind != JsonValueKind.Null)
            {
                parameters[parameter.GetProperty("name").GetString()!] = defaultValue.ValueKind == JsonValueKind.String
                    ? defaultValue.GetString()!
                    : defaultValue.GetRawText();
            }
        }

        fixture.Requests.Clear();
        using var content = new FormUrlEncodedContent(parameters);
        using var get = await fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/NAServer/FindRoutes/execute?" + await content.ReadAsStringAsync());
        using var post = await fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/NAServer/FindRoutes/execute", content);
        get.StatusCode.Should().Be(HttpStatusCode.OK);
        post.StatusCode.Should().Be(HttpStatusCode.OK);
        var getBody = await get.Content.ReadAsStringAsync();
        (await post.Content.ReadAsStringAsync()).Should().Be(getBody);
        using var document = JsonDocument.Parse(getBody);
        document.RootElement.GetProperty("results")[1].GetProperty("value").GetBoolean().Should().BeTrue();
        fixture.Requests.Should().HaveCount(2);
        fixture.Requests.Should().OnlyContain(request => request.TravelMode == null);
    }

    [IntegrationTheory]
    [InlineData("GPServer")]
    [InlineData("NAServer")]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    [Endpoint("POST /rest/services/{serviceId}/NAServer/FindRoutes/execute")]
    public async Task Execute_ProviderCannotFindSridInSpatialRefSys_ReturnsSanitized400(string service)
    {
        fixture.ExceptionFactory = _ => new InvalidOperationException("XX000: Cannot find SRID (999999) in spatial_ref_sys");
        try
        {
            var parameters = new Dictionary<string, string>
            {
                ["f"] = "json",
                ["Stops"] = Stops,
                ["outSR"] = "999999",
            };
            using var document = await ExecuteAsync(service, true, parameters);
            var raw = document.RootElement.GetRawText();
            raw.Should().NotContain("spatial_ref_sys");
            raw.Should().NotContain("XX000");
            document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
            document.RootElement.TryGetProperty("results", out _).Should().BeFalse();
        }
        finally
        {
            fixture.ExceptionFactory = null;
        }
    }

    private async Task<JsonDocument> ExecuteAsync(string service, bool post, Dictionary<string, string> parameters)
    {
        var url = $"/rest/services/{WebAppFixture.TestServiceId}/{service}/FindRoutes/execute";
        using var content = new FormUrlEncodedContent(parameters);
        using var response = post
            ? await fixture.Client.PostAsync(url, content)
            : await fixture.Client.GetAsync(url + "?" + await content.ReadAsStringAsync());
        response.StatusCode.Should().Be(HttpStatusCode.OK, "GeoServices uses an HTTP 200 envelope for errors too");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
}

public sealed class FindRoutesExecuteTestsFixture : IAsyncLifetime
{
    public ConcurrentQueue<RouteSolveRequest> Requests { get; } = new();

    public Func<RouteSolveRequest, Exception?>? ExceptionFactory { get; set; }

    public WebAppFixture App { get; }

    public FindRoutesExecuteTestsFixture()
    {
        var provider = new TestRoutingProvider(
            new RoutingProviderCapabilities(SupportsRoute: true) { SupportedTravelModes = ["driving", "walking"] },
            request =>
            {
                Requests.Enqueue(request);
                return ExceptionFactory?.Invoke(request);
            });
        App = new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<IRoutingProvider>();
                services.AddSingleton<IRoutingProvider>(provider);
            });
    }

    public HttpClient Client { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        Client = App.CreateClient();
    }

    public async Task DisposeAsync()
    {
        Client.Dispose();
        await App.DisposeAsync();
    }
}
