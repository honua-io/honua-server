// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresRowSecurityWriteCheckIntegrationTests
{
    private const long PreciseRowId = 7;
    private const string LongInteger = "123456789012345678901234";
    private const string LongDecimal = "0.123456789012345678901";
    private const string BeyondInt64 = "9223372036854775808";
    private const string UntouchedNumbers = $"{LongInteger}|{LongDecimal}|{BeyondInt64}|12.50";

    [IntegrationTest]
    public async Task Update_NamedAttributeOnly_LeavesUntouchedNumbersAsStored()
    {
        await InsertPreciseRowAsync();

        await _store.UpdateAsync(LayerId, RenameOnly());

        (await ReadUntouchedNumbersAsync()).Should().Be(UntouchedNumbers);
        (await ReadNameAsync()).Should().Be("renamed");
    }

    [IntegrationTest]
    public async Task Update_PartialEditWithRemovalAndNull_WritesBothAndKeepsTheRest()
    {
        await InsertPreciseRowAsync();
        var update = RenameOnly();

        await _store.UpdateAsync(LayerId, update with
        {
            Attributes = update.Attributes.Add("price", null),
            ExplicitAttributeRemovals = ["note", "SERIAL"]
        });

        (await ReadPreciseRowAsync("(attributes - 'pin' - 'rate')::text")).Should().Be(
            """{"name": "renamed", "price": null, "region": "north"}""");
        (await ReadPreciseRowAsync("attributes->>'pin'")).Should().Be(LongInteger);
    }

    [IntegrationTest]
    public async Task Update_FullReplacement_KeepsOnlyTheNamedStoredAttributes()
    {
        await InsertPreciseRowAsync();
        var replacement = Row(PreciseRowId, "north", "replaced") with { PreservedAttributeNames = ["PIN"] };

        await _store.UpdateAsync(LayerId, replacement);

        (await ReadPreciseRowAsync("attributes::text")).Should().Be(
            $$"""{"pin": {{LongInteger}}, "name": "replaced", "region": "north"}""");
    }

    [IntegrationTest]
    public async Task ApplyEdits_ConditionalPartialUpdatesOfOneRow_KeepNumbersAndTheCondition()
    {
        await InsertPreciseRowAsync();
        var read = (await _store.GetAsync(LayerId, PreciseRowId))!.Value;
        var token = FeatureStateToken.FromReadSnapshot(read);

        var result = await _store.ApplyEditsAsync(LayerId, FeatureEditBatch.Create(
            updates: [RenameOnly(), RenameOnly()],
            preconditions: [new FeatureEditPrecondition { ObjectId = PreciseRowId, ExpectedStateToken = token }]));

        result.UpdateResults.Should().HaveCount(2).And.OnlyContain(static row => row.IsSuccess);
        (await ReadUntouchedNumbersAsync()).Should().Be(UntouchedNumbers);
    }

    [IntegrationTest]
    public async Task Update_NamedAttributeOnly_ReturnsTheUntouchedNumbersAsStored()
    {
        await InsertPreciseRowAsync();

        var written = await _store.UpdateAsync(LayerId, RenameOnly());

        written.Attributes["pin"]!.ToString().Should().Be(LongInteger);
        written.Attributes["rate"]!.ToString().Should().Be(LongDecimal);
        written.Attributes["price"].Should().Be(12.5);
    }

    [IntegrationTest]
    public async Task Update_NameInAnotherCasing_LeavesOneKeyForTheAttribute()
    {
        await InsertPreciseRowAsync();
        var update = RenameOnly();

        await _store.UpdateAsync(LayerId, update with { Attributes = update.Attributes.Remove("name").Add("NAME", "renamed") });

        (await ReadPreciseRowAsync("(SELECT string_agg(key, ',' ORDER BY key) FROM jsonb_object_keys(attributes) AS key WHERE lower(key) = 'name')"))
            .Should().Be("NAME");
        (await ReadUntouchedNumbersAsync()).Should().Be(UntouchedNumbers);
    }

    [IntegrationTest]
    public async Task Update_RowPolicyOnALongNumber_ChecksTheNumberAsStored()
    {
        await InsertPreciseRowAsync();
        _rowPolicies.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(new SqlFragment("(\"attributes\" ->> 'pin') IN (@p0)", [LongInteger]));

        var written = await _store.UpdateAsync(LayerId, RenameOnly());
        var moved = async () => await _store.UpdateAsync(LayerId,
            RenameOnly() with { Attributes = ImmutableDictionary<string, object?>.Empty.Add("pin", 1L) });

        written.Attributes["name"].Should().Be("renamed");
        await moved.Should().ThrowAsync<Exception>();
        (await ReadUntouchedNumbersAsync()).Should().Be(UntouchedNumbers);
    }

    private static Feature RenameOnly()
        => Feature.Create(PreciseRowId, geometry: null, ImmutableDictionary<string, object?>.Empty.Add("name", "renamed")) with
        {
            PreserveOmittedMaskedAttributes = true,
            PreserveOmittedGeometry = true
        };

    private Task InsertPreciseRowAsync()
        => fixture.ExecuteAsync($$"""
            INSERT INTO "{{_schema}}".features (objectid, layer_id, attributes)
            VALUES ({{PreciseRowId}}, {{LayerId}},
                '{"region":"north","name":"before","note":"kept","pin":{{LongInteger}},"rate":{{LongDecimal}},"serial":{{BeyondInt64}},"price":12.50}');
            """);

    private Task<string> ReadUntouchedNumbersAsync()
        => ReadPreciseRowAsync("concat_ws('|', attributes->>'pin', attributes->>'rate', attributes->>'serial', attributes->>'price')");

    private Task<string> ReadNameAsync() => ReadPreciseRowAsync("attributes->>'name'");

    private async Task<string> ReadPreciseRowAsync(string expression)
    {
        await using var command = fixture.DataSource.CreateCommand(
            $"SELECT {expression} FROM \"{_schema}\".features WHERE objectid = {PreciseRowId}");
        return (string)(await command.ExecuteScalarAsync())!;
    }
}
