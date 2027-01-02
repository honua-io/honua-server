// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Features;

namespace Honua.Core.Tests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ImportColumnNamesTests
{
    [UnitTest]
    [Operation(Operations.Import)]
    public async Task Publish_OrdinaryHeaders_RenamesInPlaceKeepingOrderAndValues()
    {
        var names = new ImportColumnNames();

        var feature = await PublishOneAsync(names, ("Site Address", "1 Main St"), ("Zip-Code", "96813"), ("2020_POP", 350000), ("name", "a"));

        feature.Attributes.GetNames().Should().Equal("site_address", "zip_code", "_2020_pop", "name");
        feature.Attributes["site_address"].Should().Be("1 Main St");
        names.Warnings().Should().HaveCount(3).And.Contain(warning => warning.Contains("'Zip-Code' was published as 'zip_code'", StringComparison.Ordinal));
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task Publish_DerivedNameAlreadyUsed_TakesANumberedSuffixTheSameInEveryFeature()
    {
        var names = new ImportColumnNames();

        var first = await PublishOneAsync(names, ("site_address", "a"), ("Site Address", "b"), ("SITE-ADDRESS", "c"));
        var second = await PublishOneAsync(names, ("Site Address", "d"));

        first.Attributes.GetNames().Should().Equal("site_address", "site_address_2", "site_address_3");
        second.Attributes.GetNames().Should().Equal("site_address_2");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task Warnings_CaseCollisionRename_NamesTheCollisionNotTheCharacterRule()
    {
        var names = new ImportColumnNames();

        var feature = await PublishOneAsync(names, ("Name", "a"), ("name", "b"));

        feature.Attributes.GetNames().Should().Equal("Name", "name_2");
        names.Warnings().Should().ContainSingle().Which.Should().Be(
            "Source property 'name' was published as 'name_2', because column names ignore case and another source property already takes 'name'.");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task Warnings_DerivedNameTaken_GivesTheCharacterRuleAndTheCollision()
    {
        var names = new ImportColumnNames();

        await PublishOneAsync(names, ("site_address", "a"), ("Site Address", "b"));

        names.Warnings().Should().ContainSingle().Which.Should()
            .Contain("start with a letter or underscore and have at most 63 characters, and another source property already takes 'site_address'.");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task Publish_LaterFeatureUsesTheDerivedNameLiterally_KeepsBothFieldsApart()
    {
        var names = new ImportColumnNames();

        var first = await PublishOneAsync(names, ("Zip-Code", "96813"));
        var second = await PublishOneAsync(names, ("zip_code", "96720"));

        first.Attributes.GetNames().Should().Equal("zip_code");
        second.Attributes.GetNames().Should().Equal("zip_code_2");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task Publish_LaterFeatureHasBothRenamedSourceAndDerivedLiteral_KeepsOriginalMapping()
    {
        var names = new ImportColumnNames();

        var first = await PublishOneAsync(names, ("Zip-Code", "A"));
        var second = await PublishOneAsync(names, ("Zip-Code", "B"), ("zip_code", "C"));
        var third = await PublishOneAsync(names, ("zip_code", "D"), ("Zip-Code", "E"));

        first.Attributes.GetNames().Should().Equal("zip_code");
        second.Attributes.GetNames().Should().Equal("zip_code", "zip_code_2");
        second.Attributes["zip_code"].Should().Be("B");
        second.Attributes["zip_code_2"].Should().Be("C");
        third.Attributes.GetNames().Should().Equal("zip_code_2", "zip_code");
        third.Attributes["zip_code"].Should().Be("E");
        third.Attributes["zip_code_2"].Should().Be("D");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task Publish_LongNameAndUpsertKey_CutTo63AndKeyKeptAsIs()
    {
        var names = new ImportColumnNames(["Parcel ID"]);

        var feature = await PublishOneAsync(names, (new string('a', 70), 1), ("Parcel ID", "P-1"));

        feature.Attributes.GetNames().Should().Equal(new string('a', 63), "Parcel ID");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task Publish_CrossFeatureCollisionBeyond1000Columns_AssignsDistinctPublishedNames()
    {
        var names = new ImportColumnNames();
        var sharedColumns = Enumerable.Range(0, 1_000).Select(i => ($"c_{i}", (object)i)).ToArray();

        var first = await PublishOneAsync(names, [.. sharedColumns, ("Site Address", "1 Main St")]);
        var second = await PublishOneAsync(names, [.. sharedColumns, ("Site-Address", "2 Oak Ave")]);

        first.Attributes.GetNames()[^1].Should().Be("site_address");
        second.Attributes.GetNames()[^1].Should().Be("site_address_2");
        names.PublishedNameOf("Site Address").Should().Be("site_address");
        names.PublishedNameOf("Site-Address").Should().Be("site_address_2");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task Publish_SingleFeatureBeyond1000AttributesSharingStem_DisambiguatesEveryColumn()
    {
        const int count = 1_005;
        var names = new ImportColumnNames();
        var prefix = new string('a', 63);
        var attributes = Enumerable.Range(0, count).Select(i => ($"{prefix}!{i}", (object)i)).ToArray();

        var feature = await PublishOneAsync(names, attributes);
        var published = feature.Attributes.GetNames();

        published.Should().HaveCount(count).And.OnlyHaveUniqueItems();
        published.Should().OnlyContain(name => name.Length <= 63 && !name.Contains('!'));
    }

    private static async Task<IFeature> PublishOneAsync(ImportColumnNames names, params (string Name, object Value)[] attributes)
    {
        var table = new AttributesTable();
        foreach (var (name, value) in attributes)
        {
            table.Add(name, value);
        }

        return await names.Publish(new[] { (IFeature)new Feature(null, table) }.ToAsyncEnumerable()).SingleAsync();
    }
}
