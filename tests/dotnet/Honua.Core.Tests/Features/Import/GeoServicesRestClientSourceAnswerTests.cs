// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Import;

public sealed class GeoServicesRestClientSourceAnswerTests
{
    private const string ServiceUrl = "https://example.com/server/rest/services/Parcels/FeatureServer";

    private static readonly GeoservicesCredentialDescriptor GeneratedToken = new()
    {
        Mode = GeoservicesAuthenticationModes.GeneratedToken,
        Username = "gis-editor",
        Password = "secret-pass"
    };

    [UnitTest]
    public async Task GetLayerInfoAsync_CountQueryTimesOut_ReturnsTheLayerWithoutACount()
    {
        var client = CreateClient(request => IsCount(request)
            ? throw new OperationCanceledException()
            : Json("""{"id":0,"name":"Parcels"}"""));

        var layer = await client.GetLayerInfoAsync(ServiceUrl, 0, 5, 0, CancellationToken.None);

        layer.Name.Should().Be("Parcels");
        layer.FeatureCount.Should().BeNull();
    }

    [UnitTest]
    public async Task GetLayerInfoAsync_FeatureTypeCannotBeRepresented_NamesTheReason()
    {
        var client = CreateClient(request => Json(IsCount(request)
            ? """{"count":1}"""
            : """
              {"id":0,"name":"Parcels","typeIdField":"KIND","types":[
                {"id":1,"name":"House","domains":{},"templates":[{"name":"small"},{"name":"large"}]}]}
              """));

        var layer = await client.GetLayerInfoAsync(ServiceUrl, 0, 5, 0, CancellationToken.None);

        layer.Subtypes.Should().BeNull();
        layer.SubtypesUnsupportedDetail.Should().Contain("House").And.Contain("2 editing templates");
    }

    [UnitTheory]
    [InlineData("", "Parcels")]
    [InlineData("  ", "Parcels")]
    [InlineData("Parcel Viewer", "Parcel Viewer")]
    public async Task DiscoverServiceAsync_NamesTheServiceFromItsDescriptionOrItsUrl(string description, string expectedName)
    {
        var client = CreateClient(_ => Json($$"""{"serviceDescription":"{{description}}","layers":[]}"""));

        var service = await client.DiscoverServiceAsync(ServiceUrl, 5, 0, CancellationToken.None);

        service.ServiceName.Should().Be(expectedName);
    }

    [UnitTest]
    public async Task DiscoverServiceAsync_TokenServiceIsBrieflyUnavailable_RetriesTheTokenRequest()
    {
        var tokenRequests = 0;
        var client = CreateClient(request => IsToken(request)
            ? tokenRequests++ == 0 ? Status(HttpStatusCode.ServiceUnavailable) : Json("""{"token":"minted","expires":4102444800000}""")
            : Json("""{"serviceDescription":"Secured","layers":[]}"""));

        var service = await client.DiscoverServiceAsync(ServiceUrl, 5, 1, CancellationToken.None, GeneratedToken);

        service.ServiceName.Should().Be("Secured");
        tokenRequests.Should().Be(2);
    }

    [UnitTheory]
    [InlineData(HttpStatusCode.ServiceUnavailable, 2, typeof(HttpRequestException))]
    [InlineData(HttpStatusCode.Unauthorized, 1, typeof(GeoServicesAuthenticationException))]
    public async Task DiscoverServiceAsync_TokenRequestFails_ReportsDeniedCredentialsOnlyForARefusal(
        HttpStatusCode status, int expectedRequests, Type expectedFailure)
        => await AssertTokenFailureAsync(() => Status(status), expectedRequests, expectedFailure);

    private static async Task AssertTokenFailureAsync(
        Func<HttpResponseMessage> answer, int expectedRequests, Type expectedFailure)
    {
        var tokenRequests = 0;
        var client = CreateClient(_ =>
        {
            tokenRequests++;
            return answer();
        });

        var discover = () => client.DiscoverServiceAsync(ServiceUrl, 5, 1, CancellationToken.None, GeneratedToken);

        var failure = (await discover.Should().ThrowAsync<HttpRequestException>()).Which;
        failure.Should().BeOfType(expectedFailure);
        tokenRequests.Should().Be(expectedRequests);
    }

    [UnitTheory]
    [InlineData("""{"error":{"code":500,"message":"Try again"}}""", 2, typeof(HttpRequestException))]
    [InlineData("<html>Maintenance</html>", 2, typeof(HttpRequestException))]
    [InlineData("{}", 2, typeof(HttpRequestException))]
    [InlineData("""{"error":{"code":400,"message":"Invalid username or password"}}""", 1, typeof(GeoServicesAuthenticationException))]
    [InlineData("""{"error":{"message":"Refused"}}""", 1, typeof(GeoServicesAuthenticationException))]
    public async Task DiscoverServiceAsync_TokenAnswerHoldsNoToken_ReportsDeniedCredentialsOnlyForARefusal(
        string body, int expectedRequests, Type expectedFailure)
        => await AssertTokenFailureAsync(() => Json(body), expectedRequests, expectedFailure);

    [UnitTest]
    public void BasicAuthenticationHeader_NonAsciiPassword_KeepsEveryCharacter()
    {
        var header = BasicAuthenticationHeader.Create("jörg", "pässwörd");

        Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter!)).Should().Be("jörg:pässwörd");
    }

    [UnitTest]
    public async Task DiscoverServiceAsync_NonAsciiBasicCredentials_AreSentUnchanged()
    {
        string? sent = null;
        var client = CreateClient(request =>
        {
            sent = request.Headers.Authorization?.Parameter;
            return Json("""{"layers":[]}""");
        });

        await client.DiscoverServiceAsync(ServiceUrl, 5, 0, CancellationToken.None, new GeoservicesCredentialDescriptor
        {
            Mode = GeoservicesAuthenticationModes.Basic,
            Username = "jörg",
            Password = "pässwörd"
        });

        Encoding.UTF8.GetString(Convert.FromBase64String(sent!)).Should().Be("jörg:pässwörd");
    }

    private static bool IsCount(HttpRequestMessage request)
        => request.RequestUri!.AbsolutePath.EndsWith("/query", StringComparison.Ordinal);

    private static bool IsToken(HttpRequestMessage request)
        => request.RequestUri!.AbsolutePath.EndsWith("/generateToken", StringComparison.Ordinal);

    private static CallerOwnedHttpResponseMessage Json(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static CallerOwnedHttpResponseMessage Status(HttpStatusCode status) => new(status);

    private static GeoServicesRestClient CreateClient(Func<HttpRequestMessage, HttpResponseMessage> respond)
        => new(new HttpClient(new StubHandler(respond)), NullLogger<GeoServicesRestClient>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
