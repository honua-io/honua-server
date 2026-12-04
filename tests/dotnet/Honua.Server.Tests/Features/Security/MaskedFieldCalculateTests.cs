// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Security;

// A calculation that writes or reads a masked field fails exactly as it does for a missing field.
[Collection("Database")]
public sealed class MaskedFieldCalculateTests(MaskedFieldCalculateTests.EditableHost host)
    : IClassFixture<MaskedFieldCalculateTests.EditableHost>
{
    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Calculate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    [InlineData("""[{"field":"{field}","sqlExpression":"name"}]""")]
    [InlineData("""[{"field":"name","sqlExpression":"{field}"}]""")]
    public Task Calculate_NamingAMaskedField_ReadsAsUnknownField(string calcExpression)
        => MaskedFieldWordingTests.ShouldReadAsUnknownAsync(
            expression => CalculateAsync(new("1=0", expression)), calcExpression);

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Calculate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    public Task Calculate_WhereNamingAMaskedField_ReadsAsUnknownField()
        => MaskedFieldWordingTests.ShouldReadAsUnknownAsync(
            where => CalculateAsync(new(where, """[{"field":"name","sqlExpression":"name"}]""")), "{field} IS NULL");

    private async Task<string> CalculateAsync(CalculateRequest request)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["where"] = request.Where,
            ["calcExpression"] = request.CalcExpression,
            ["f"] = "json",
        });
        using var response = await host.App.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/0/calculate", content);
        return await response.Content.ReadAsStringAsync();
    }

    private sealed record CalculateRequest(string Where, string CalcExpression);

    public sealed class EditableHost : IAsyncLifetime
    {
        public WebAppFixture App { get; } = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IFieldMaskSource>(new MaskedFieldDisclosureFixture.PerLayerFieldMasks());

        public async Task InitializeAsync()
        {
            await App.InitializeAsync();
            App.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Update"]);
        }

        public Task DisposeAsync() => App.DisposeAsync();
    }
}
