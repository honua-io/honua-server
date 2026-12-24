// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class FeatureServerWhereConditionFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        App.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Create", "Update", "Delete"]);
    }

    public Task DisposeAsync() => App.DisposeAsync();
}

// A where value has to be a condition; an operand or a function that returns text is refused before it reaches the database.
[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerWhereConditionTests(FeatureServerWhereConditionFixture fixture)
    : IClassFixture<FeatureServerWhereConditionFixture>
{
    private const string LayerPath = "/rest/services/test/FeatureServer/0";
    private const string NotACondition = "name = 'x' AND name";

    [IntegrationTheory]
    [InlineData("name = 'x' AND name")]
    [InlineData("COALESCE(name, 'x')")]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public Task Query_WhereIsNotACondition_Returns400(string where)
        => AssertRefusedAsync($"query?returnCountOnly=true&where={Uri.EscapeDataString(where)}");

    [IntegrationTest]
    [Operation(Operations.QueryRelatedRecords)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryRelatedRecords")]
    public Task QueryRelatedRecords_WhereIsNotACondition_Returns400()
        => AssertRefusedAsync($"queryRelatedRecords?objectIds=1&relationshipId=1&where={Uri.EscapeDataString(NotACondition)}");

    [IntegrationTest]
    [Operation(Operations.QueryAttachments)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/queryAttachments")]
    public async Task QueryAttachments_DefinitionExpressionIsNotACondition_IsRefusedAsInvalid()
    {
        using var response = await fixture.App.Client.GetAsync(
            $"{LayerPath}/queryAttachments?objectIds=1&definitionExpression={Uri.EscapeDataString(NotACondition)}&f=json");

        (await response.Content.ReadAsStringAsync()).Should().Contain("definitionExpression is not a valid WHERE clause");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/generateRenderer")]
    public Task GenerateRenderer_WhereIsNotACondition_Returns400()
        => AssertRefusedAsync(
            $"generateRenderer?classificationDef={Uri.EscapeDataString("""{"type":"uniqueValueDef","uniqueValueFields":["name"]}""")}&where={Uri.EscapeDataString(NotACondition)}");

    [IntegrationTest]
    [Operation(Operations.Calculate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    public Task Calculate_WhereIsNotACondition_Returns400()
        => AssertPostRefusedAsync("calculate", new() { ["calcExpression"] = """[{"field":"name","value":"changed"}]""" });

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public Task DeleteFeatures_WhereIsNotACondition_Returns400()
        => AssertPostRefusedAsync("deleteFeatures", []);

    [IntegrationTest]
    [Operation(Operations.ValidateSql)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/validateSQL")]
    public async Task ValidateSql_TextFieldAsAWhere_IsInvalid()
        => (await IsValidSqlAsync("where")).Should().BeFalse();

    [IntegrationTest]
    [Operation(Operations.ValidateSql)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/validateSQL")]
    public async Task ValidateSql_TextFieldAsAnExpression_IsValid()
        => (await IsValidSqlAsync("expression")).Should().BeTrue();

    private async Task<bool> IsValidSqlAsync(string sqlType)
    {
        using var response = await fixture.App.Client.GetAsync($"{LayerPath}/validateSQL?sqlType={sqlType}&sql=name&f=json");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("isValidSQL").GetBoolean();
    }

    private async Task AssertRefusedAsync(string operationAndQuery)
    {
        using var response = await fixture.App.Client.GetAsync($"{LayerPath}/{operationAndQuery}&f=json");
        await response.AssertGeoServicesErrorAsync(400);
    }

    private async Task AssertPostRefusedAsync(string operation, Dictionary<string, string> form)
    {
        form["where"] = NotACondition;
        form["f"] = "json";
        using var content = new FormUrlEncodedContent(form);
        using var response = await fixture.App.Client.PostAsync($"{LayerPath}/{operation}", content);
        await response.AssertGeoServicesErrorAsync(400);
    }
}
