// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const string NumericCodes = """
        {"name":"size","type":"codedValue","codedValues":[{"code":100,"name":"Standard"},{"code":200,"name":"Large"}],"mergePolicy":"defaultValue","splitPolicy":"duplicate"}
        """;

    private const string TextCodes = """
        {"name":"zone","type":"codedValue","codedValues":[{"code":"06","name":"Residential"},{"code":"R-1","name":"Single family"}]}
        """;

    private const string NumericRange = """
        {"name":"limits","type":"range","range":[0.0,100000]}
        """;

    private const string TextRange = """
        {"name":"limits","type":"range","range":["0","100000"]}
        """;

    private const string OpenEndedRange = """
        {"name":"limits","type":"range","range":[0,null]}
        """;

    // The admin console reads a field, changes its alias or visibility and sends the rest back, nulls included.
    private static readonly JsonSerializerOptions _consoleJsonOptions = new(JsonSerializerDefaults.Web);

    [IntegrationTheory]
    [InlineData("population", NumericCodes)]
    [InlineData("name", TextCodes)]
    [InlineData("population", NumericRange)]
    [InlineData("population", TextRange)]
    [InlineData("population", OpenEndedRange)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    public async Task FieldSettings_PublishedDomainSentBackUnchanged_KeepsEveryServedField(string fieldName, string domain)
    {
        var storageLayerId = await PublishWithDomainAsync(fieldName, domain);
        var servedBefore = await ReadServedFieldsAsync();
        var fields = await ReadConsoleFieldsAsync(storageLayerId);
        fields.Single(field => field.Name == fieldName).Domain.Should().NotBeNull("the layer serves a domain for this field");
        fields.Select(field => field.Alias).Should().NotContainNulls("every published field serves an alias");

        var saved = await SaveConsoleFieldsAsync(storageLayerId, fields);

        saved.Should().BeEquivalentTo(fields, options => options.Excluding(field => field.Domain));
        saved.Single(field => field.Name == fieldName).Domain.Should().NotBeNull();
        (await ReadServedFieldsAsync()).Should().Equal(servedBefore);
    }

    [IntegrationTheory]
    [InlineData("population", NumericCodes)]
    [InlineData("name", TextCodes)]
    [InlineData("population", NumericRange)]
    [InlineData("population", TextRange)]
    [InlineData("population", OpenEndedRange)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    public async Task FieldSettings_AliasEditedInConsole_KeepsThePublishedDomainUntilItIsCleared(string fieldName, string domain)
    {
        var storageLayerId = await PublishWithDomainAsync(fieldName, domain);
        var servedDomain = (await ReadServedFieldAsync(fieldName)).GetProperty("domain").GetRawText();
        var field = (await ReadConsoleFieldsAsync(storageLayerId)).Single(candidate => candidate.Name == fieldName);

        await SaveConsoleFieldsAsync(storageLayerId, [field with { Alias = "Edited alias" }]);

        var edited = await ReadServedFieldAsync(fieldName);
        edited.GetProperty("alias").GetString().Should().Be("Edited alias");
        edited.GetProperty("domain").GetRawText().Should().Be(servedDomain);

        var cleared = await SaveConsoleFieldsAsync(storageLayerId, [field with { Name = fieldName.ToUpperInvariant(), Alias = null, Domain = null }]);

        cleared.Single(candidate => candidate.Name == fieldName).Domain.Should().BeNull();
        (await ReadConsoleFieldsAsync(storageLayerId)).Single(candidate => candidate.Name == fieldName).Domain.Should().BeNull();
        var served = await ReadServedFieldAsync(fieldName);
        (served.TryGetProperty("domain", out var remaining) && remaining.ValueKind != JsonValueKind.Null).Should().BeFalse();
    }

    private async Task<int> PublishWithDomainAsync(string fieldName, string domain)
    {
        var published = await PublishLayerAsync(new()
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = $"Settings {_tableName}",
            GeometryColumn = "geom",
            GeometryType = "Point",
            Srid = 4326,
            PrimaryKey = "id",
            Fields = _idNamePopulationFields,
            ServiceName = _serviceName,
            FieldDomains = new Dictionary<string, MetadataV2FieldDomain>
            {
                [fieldName] = JsonSerializer.Deserialize(domain, MetadataV2JsonContext.Default.MetadataV2FieldDomain)!
            }
        });
        TrackPublishedLayer(published);
        return published.StorageLayerId;
    }

    private async Task<IReadOnlyList<ConsoleField>> ReadConsoleFieldsAsync(int storageLayerId)
    {
        using var response = await _client.GetAsync($"/api/v1/admin/metadata/layers/{storageLayerId}/fields");
        return await ReadConsoleFieldsAsync(response);
    }

    private async Task<IReadOnlyList<ConsoleField>> SaveConsoleFieldsAsync(int storageLayerId, IReadOnlyList<ConsoleField> fields)
    {
        var update = new
        {
            fields = fields.Select(field => new { field.Name, field.Alias, field.Domain, field.Hidden })
        };
        using var response = await _client.PutAsync(
            $"/api/v1/admin/metadata/layers/{storageLayerId}/fields",
            JsonContent.Create(update, options: _consoleJsonOptions));
        return await ReadConsoleFieldsAsync(response);
    }

    private static async Task<IReadOnlyList<ConsoleField>> ReadConsoleFieldsAsync(HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.GetProperty("data").GetProperty("fields").Deserialize<ConsoleField[]>(_consoleJsonOptions)!;
    }

    private async Task<IReadOnlyList<string>> ReadServedFieldsAsync()
    {
        var payload = await _client.GetStringAsync($"/rest/services/{_serviceName}/FeatureServer/{_layerIndex}?f=json");
        using var document = JsonDocument.Parse(payload);
        return [.. document.RootElement.GetProperty("fields").EnumerateArray().Select(field => field.GetRawText())];
    }

    private async Task<JsonElement> ReadServedFieldAsync(string fieldName)
        => (await ReadServedFieldsAsync()).Select(field => JsonElement.Parse(field))
            .Single(field => field.GetProperty("name").GetString() == fieldName);

    private sealed record ConsoleField
    {
        public required string Name { get; init; }

        public required string Type { get; init; }

        public string? Alias { get; init; }

        public ConsoleDomain? Domain { get; init; }

        public bool Hidden { get; init; }
    }

    private sealed record ConsoleDomain
    {
        public string? Name { get; init; }

        public string? Type { get; init; }

        public IReadOnlyList<ConsoleCode> CodedValues { get; init; } = [];

        public IReadOnlyList<double>? Range { get; init; }

        public string? MergePolicy { get; init; }

        public string? SplitPolicy { get; init; }
    }

    private sealed record ConsoleCode(JsonElement Code, string? Name);
}
