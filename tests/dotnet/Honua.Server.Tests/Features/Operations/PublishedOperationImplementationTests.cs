// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Server.Features.Operations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.OperationsToolset;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Update)]
public sealed partial class PublishedOperationImplementationTests : IAsyncLifetime
{
    private const string UnknownNumber = "987654321";
    private const string UnknownIdentifier = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";

    private readonly WebAppFixture _fixture = new();

    private static IEnumerable<IAdminHttpOperationDefinition> Definitions =>
        AdminApiOperationCatalog.Definitions.Cast<IAdminHttpOperationDefinition>()
            .Concat(AdminAccessOperationCatalog.Definitions)
            .Concat(AdminOperateOperationCatalog.Definitions)
            .Concat(AdminConnectImportOperationCatalog.Definitions);

    [GeneratedRegex(@"\{([^}]+)\}")]
    private static partial Regex RouteParameter();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/protocols")]
    public async Task PublishedOperation_AddressingAnUnknownResource_IsNeverAnsweredWithNotImplemented()
    {
        using var client = _fixture.CreateAdminClient();
        var notImplemented = new List<string>();
        foreach (var definition in Definitions.Where(static definition => RouteParameter().IsMatch(definition.Path)))
        {
            using var request = new HttpRequestMessage(definition.Method, "/api/v1/admin" + UnknownResourcePath(definition.Path));
            if (definition.Method != HttpMethod.Get)
            {
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            }

            using var response = await client.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.NotImplemented)
            {
                notImplemented.Add(definition.OperationId);
            }
        }

        notImplemented.Should().BeEmpty("agents are offered only operations that can succeed");
    }

    [UnitTest]
    public void PublishedOperation_ApiSpecification_DocumentsASuccessAnswer()
    {
        using var document = ReadAdminApi();
        Definitions.Where(definition => !HasSuccessAnswer(document.RootElement, definition.OpenApiOperationId))
            .Select(static definition => definition.OperationId).Should().BeEmpty();
    }

    [UnitTest]
    public void ServiceTimeInfo_ApiSpecification_DocumentsOnlyTheNotImplementedAnswer()
    {
        using var document = ReadAdminApi();
        var responses = AdminApiOperationCatalog.FindOperation(document.RootElement, "updateServiceTimeInfo").GetProperty("responses");

        responses.TryGetProperty("501", out _).Should().BeTrue();
        HasSuccessAnswer(document.RootElement, "updateServiceTimeInfo").Should().BeFalse();
    }

    private static string UnknownResourcePath(string path)
    {
        var numericIdRoute = path.StartsWith("/zarr-stores/", StringComparison.Ordinal)
            || path.StartsWith("/cloud-rasters/", StringComparison.Ordinal);
        return RouteParameter().Replace(path, parameter =>
            parameter.Groups[1].Value is "storageLayerId" or "serviceLayerIndex"
                || (numericIdRoute && parameter.Groups[1].Value == "id")
                ? UnknownNumber
                : UnknownIdentifier);
    }

    private static bool HasSuccessAnswer(JsonElement root, string openApiOperationId) =>
        AdminApiOperationCatalog.FindOperation(root, openApiOperationId).GetProperty("responses").EnumerateObject()
            .Any(static response => response.Name.StartsWith('2'));

    private static JsonDocument ReadAdminApi() =>
        JsonDocument.Parse(File.ReadAllText(RepositoryPaths.Resolve("docs", "developer", "api-specs", "admin-api.json")));
}
