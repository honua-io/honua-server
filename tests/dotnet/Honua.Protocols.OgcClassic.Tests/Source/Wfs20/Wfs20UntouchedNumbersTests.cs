// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed class Wfs20UntouchedNumbersFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new();

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

[Collection("Database")]
[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20UntouchedNumbersTests(Wfs20UntouchedNumbersFixture fixture)
    : IClassFixture<Wfs20UntouchedNumbersFixture>
{
    private readonly WebAppFixture _fixture = fixture.App;

    [IntegrationTheory]
    [InlineData("<wfs:Value>updated</wfs:Value>", "updated")]
    [InlineData("", null)]
    [Operation(Operations.Update)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Transaction_UpdateOneProperty_KeepsEveryDigitOfTheOthers(string valueXml, string? expectedName)
    {
        const string stored = """{"pin":123456789012345678901234,"beyond_i64":9223372036854775808,"ratio":0.12345678901234567890,"name":"before"}""";
        var objectId = await InsertStoredAttributesAsync(stored);
        var body = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Update typeName="Test_Layer">
                <wfs:Property>
                  <wfs:ValueReference>name</wfs:ValueReference>
                  {{valueXml}}
                </wfs:Property>
                <fes:Filter><fes:ResourceId rid="test.Test_Layer.{{objectId}}" /></fes:Filter>
              </wfs:Update>
            </wfs:Transaction>
            """;

        using var content = new StringContent(body, Encoding.UTF8, "application/xml");
        var response = await _fixture.Client.PostAsync("/wfs", content);
        var payload = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        payload.Should().Contain("<wfs:totalUpdated>1</wfs:totalUpdated>");
        (await ReadStoredAttributeAsync(objectId, "pin")).Should().Be("123456789012345678901234");
        (await ReadStoredAttributeAsync(objectId, "beyond_i64")).Should().Be("9223372036854775808");
        (await ReadStoredAttributeAsync(objectId, "ratio")).Should().Be("0.12345678901234567890");
        (await ReadStoredAttributeAsync(objectId, "name")).Should().Be(expectedName);
    }

    private async Task<long> InsertStoredAttributesAsync(string attributes)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO features (layer_id, attributes) VALUES (0, @attributes::jsonb) RETURNING objectid";
        command.Parameters.AddWithValue("attributes", attributes);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<string?> ReadStoredAttributeAsync(long objectId, string name)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT attributes->>@name FROM features WHERE layer_id = 0 AND objectid = @objectId";
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("objectId", objectId);
        return await command.ExecuteScalarAsync() as string;
    }
}
