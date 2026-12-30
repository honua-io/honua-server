// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed class FeatureServerAppendTests
{
    [UnitTest]
    public void TryReadAppendOptions_OmittedRollback_DefaultsTrue()
    {
        var read = FeatureServerEndpoints.TryReadAppendOptions(
            new Dictionary<string, StringValues>(),
            out var options,
            out var error);

        read.Should().BeTrue();
        error.Should().BeNull();
        options.RollbackOnFailure.Should().BeTrue();
        options.Upsert.Should().BeFalse();
        options.SkipInserts.Should().BeFalse();
    }

    [UnitTest]
    public void TryReadAppendOptions_SkipInsertsTrue_IsHonored()
    {
        var values = new Dictionary<string, StringValues> { ["skipInserts"] = "true" };

        var read = FeatureServerEndpoints.TryReadAppendOptions(values, out var options, out var error);

        read.Should().BeTrue();
        error.Should().BeNull();
        options.SkipInserts.Should().BeTrue();
    }

    [UnitTest]
    public async Task AppendWriter_SkipInsertsTrueWithoutUpsert_ReturnsEmptySuccessWithoutCallingEdits()
    {
        var feature = new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["name"] = "ignored" } };
        using var writer = new AppendWriter(new DefaultHttpContext(), new AppendWriteRequest("svc", 0, [feature])
        {
            RollbackOnFailure = true,
            SkipInserts = true,
        });

        var write = await writer.WriteAsync(CancellationToken.None);

        write.Partition.Adds.Should().BeEmpty();
        write.Partition.Updates.Should().BeEmpty();
        writer.Outcome.MayHaveCommitted.Should().BeFalse();
        var json = write.Result.Should().BeOfType<Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<ApplyEditsResponse>>().Subject;
        json.Value!.Success.Should().BeTrue();
        json.Value.AddResults.Should().BeEmpty();
        json.Value.UpdateResults.Should().BeEmpty();
    }

    [UnitTest]
    public void TryReadAppendOptions_ExplicitFalse_IsHonored()
    {
        var values = new Dictionary<string, StringValues> { ["rollbackOnFailure"] = "false" };

        var read = FeatureServerEndpoints.TryReadAppendOptions(values, out var options, out var error);

        read.Should().BeTrue();
        error.Should().BeNull();
        options.RollbackOnFailure.Should().BeFalse();
    }

    [UnitTest]
    public void CreateAppendApplyEditsRequest_ExplicitRollbackFalse_ReachesTheEditRequest()
    {
        var request = FeatureServerEndpoints.CreateAppendApplyEditsRequest([], [], rollbackOnFailure: false);

        request.RollbackOnFailure.Should().BeFalse();
        request.RollbackOnFailureExplicitlySet.Should().BeTrue();
        request.Adds.Should().NotBeNull();
        request.Adds!.Should().BeEmpty();
        request.Updates.Should().BeNull();
    }

    [UnitTest]
    public void CreateAppendApplyEditsRequest_GdbVersion_ReachesTheEditRequest()
    {
        // Append must target the named branch version, not DEFAULT.
        var request = FeatureServerEndpoints.CreateAppendApplyEditsRequest(
            [], [], rollbackOnFailure: true, gdbVersion: "admin.edit1");

        request.GdbVersion.Should().Be("admin.edit1");
    }

    [UnitTest]
    public async Task LoadAppendUpsertMatches_VersionContext_ReadsWithinTheVersion()
    {
        // Upsert matching must read the named version, not DEFAULT.
        var resource = MatchResource();
        var version = new VersionContext { VersionId = Guid.NewGuid(), VersionName = "admin.edit1" };
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(4, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(0, ImmutableArray<Feature>.Empty)));
        var filters = Substitute.For<IFilterExpressionService>();
        filters.Translate(Arg.Any<FilterExpression?>(), Arg.Any<MetadataV2Object>())
            .Returns(FilterTranslationResult.Success(null, new SqlFragment("code = @p", new object?[] { "a" })));

        var (_, error) = await FeatureServerEndpoints.LoadAppendUpsertMatchesAsync(
            reader,
            filters,
            resource,
            4,
            [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["code"] = "a" } }],
            "code",
            version,
            CancellationToken.None);

        error.Should().BeNull();
        await reader.Received(1).QueryAsync(
            4,
            Arg.Is<FeatureQuery>(query => query.VersionContext == version),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public void PartitionAppendFeatures_ExistingKeyBecomesUpdate_MissingKeyStaysAdd()
    {
        var existing = new GeoServicesFeature
        {
            Attributes = new Dictionary<string, object?> { ["code"] = "a", ["name"] = "kept" }
        };
        var missing = new GeoServicesFeature
        {
            Attributes = new Dictionary<string, object?> { ["code"] = "b" }
        };
        var matches = new Dictionary<string, long>(StringComparer.Ordinal) { ["a"] = 15L };

        var (adds, updates) = FeatureServerEndpoints.PartitionAppendFeatures(
            [existing, missing],
            matches,
            new AppendMatchField("code") { ObjectIdFieldName = "objectid" });

        adds.Should().ContainSingle();
        adds[0].Attributes["code"].Should().Be("b");
        updates.Should().ContainSingle();
        updates[0].Attributes["objectid"].Should().Be(15L);
        updates[0].Attributes["name"].Should().Be("kept");
    }

    [UnitTest]
    public void CreateAppendResponse_FailedAddsAndUpdates_ReportEachFeatureAtItsBatchPosition()
    {
        var partition = new AppendPartition([], [])
        {
            AddPositions = [0, 2],
            UpdatePositions = [1],
        };
        var edits = new ApplyEditsResponse
        {
            AddResults =
            [
                new EditResult { ObjectId = 7, Success = true },
                new EditResult { Success = false, Error = new EditError { Code = 1000, Description = "Geometry is required." } },
            ],
            UpdateResults = [new EditResult { ObjectId = 15, Success = false, Error = new EditError { Code = 1019, Description = "Update refused." } }],
        };

        var response = FeatureServerEndpoints.CreateAppendResponse(edits, partition);

        response.NumFeaturesAppended.Should().Be(1);
        response.NumFeaturesFailed.Should().Be(2);
        response.Errors!.Select(error => (error.Index, error.ObjectId, error.Description)).Should().Equal(
            (1, 15L, "Update refused."),
            (2, (long?)null, "Geometry is required."));
    }

    [UnitTest]
    public async Task LoadAppendUpsertMatches_CustomObjectId_StampsPublicIdNotStorageId()
    {
        var resource = MatchResource();
        var stored = Feature.Create(
            99,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("gid", 7L).Add("code", "a"));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(4, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, ImmutableArray.Create(stored))));
        var filters = Substitute.For<IFilterExpressionService>();
        filters.Translate(Arg.Any<FilterExpression?>(), Arg.Any<MetadataV2Object>())
            .Returns(FilterTranslationResult.Success(null, new SqlFragment("code = @p", new object?[] { "a" })));

        var (matches, error) = await FeatureServerEndpoints.LoadAppendUpsertMatchesAsync(
            reader,
            filters,
            resource,
            4,
            [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["code"] = "a" } }],
            "code",
            CancellationToken.None);

        error.Should().BeNull();
        matches.Should().NotBeNull();
        matches!["a"].Should().Be(7L);
    }

    [UnitTest]
    public async Task ResolveAppendUpsertMatches_KeyStoredOutsideTheLayer_IsRefused()
    {
        var (matches, error) = await ResolveKeyOutsideTheViewAsync(rowSecurity: null);

        matches.Should().BeNull();
        error.Should().Contain("outside this layer");
    }

    [UnitTest]
    public async Task ResolveAppendUpsertMatches_KeyWithheldByRowSecurity_IsNotDisclosed()
    {
        var (matches, error) = await ResolveKeyOutsideTheViewAsync(new SqlFragment("owner = @p", ["alice"]));

        matches.Should().BeEmpty();
        error.Should().BeNull();
    }

    [UnitTest]
    public async Task ResolveAppendUpsertMatches_RowAddedBetweenTheTwoLookups_IsMatched()
    {
        var stored = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("gid", 7L).Add("code", "a"));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(4, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(0, []), QueryResult<Feature>.Create(1, [stored]));

        var (matches, error) = await ResolveKeyAsync(reader, rowSecurity: null);

        error.Should().BeNull();
        matches!["a"].Should().Be(7L);
    }

    [UnitTest]
    public async Task ResolveAppendUpsertMatches_ResourceFilterAndRowSecurity_BothLimitTheSecondLookup()
    {
        var limits = new List<SqlFragment?>();
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(4, Arg.Do<FeatureQuery>(query => limits.Add(query.EnforcedSqlFilter)), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(0, []));
        var filters = Substitute.For<IFilterExpressionService>();
        filters.ParseAndNormalize(Arg.Any<FilterLanguage>(), Arg.Any<string?>(), Arg.Any<MetadataV2Object>())
            .Returns(FilterParseResult.Success(new PropertyReference("status")));
        filters.Translate(Arg.Any<FilterExpression?>(), Arg.Any<MetadataV2Object>())
            .Returns(call => FilterTranslationResult.Success(null, call.Arg<FilterExpression?>() is PropertyReference
                ? new SqlFragment("status = @p0", ["open"])
                : new SqlFragment("code = @p0", ["a"])));
        var security = Substitute.For<IRowLevelSecurityFilterSource>();
        security.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>()).Returns(new SqlFragment("owner = @p0", ["alice"]));
        await using var services = new ServiceCollection()
            .AddSingleton(reader).AddSingleton(filters).AddSingleton(security).BuildServiceProvider();
        var unmasked = MatchResource() with { PermanentFilter = new MetadataV2PermanentFilter { Expression = "status = 'open'" } };

        await FeatureServerEndpoints.ResolveAppendUpsertMatchesAsync(
            new DefaultHttpContext { RequestServices = services },
            new FeatureServerEndpoints.AppendUpsertTarget(unmasked with { SchemaFields = [.. unmasked.SchemaFields] }, 4, null)
            {
                Features = [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["code"] = "a" } }],
                MatchingField = "code",
                UnmaskedResource = unmasked,
            },
            CancellationToken.None);

        limits[^1]!.Sql.Should().Be("(status = @p0) AND (owner = @p1)");
        limits[^1]!.Parameters.Should().Equal("open", "alice");
        filters.Received(1).ParseAndNormalize(
            Arg.Any<FilterLanguage>(), Arg.Any<string?>(), Arg.Is<MetadataV2Object>(resource => ReferenceEquals(resource, unmasked)));
    }

    private static async Task<(IReadOnlyDictionary<string, long>? Matches, string? Error)> ResolveKeyOutsideTheViewAsync(SqlFragment? rowSecurity)
    {
        var stored = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("gid", 7L).Add("code", "a"));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(4, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<FeatureQuery>().EnforcedSqlFilter is { Sql: "1 = 1" }
                ? QueryResult<Feature>.Create(1, [stored])
                : QueryResult<Feature>.Create(0, []));

        return await ResolveKeyAsync(reader, rowSecurity);
    }

    private static async Task<(IReadOnlyDictionary<string, long>? Matches, string? Error)> ResolveKeyAsync(
        IFeatureReader reader, SqlFragment? rowSecurity)
    {
        var filters = Substitute.For<IFilterExpressionService>();
        filters.Translate(Arg.Any<FilterExpression?>(), Arg.Any<MetadataV2Object>())
            .Returns(FilterTranslationResult.Success(null, new SqlFragment("code = @p", new object?[] { "a" })));
        var security = Substitute.For<IRowLevelSecurityFilterSource>();
        security.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>()).Returns(rowSecurity);
        await using var services = new ServiceCollection()
            .AddSingleton(reader).AddSingleton(filters).AddSingleton(security).BuildServiceProvider();

        var (found, error) = await FeatureServerEndpoints.ResolveAppendUpsertMatchesAsync(
            new DefaultHttpContext { RequestServices = services },
            new FeatureServerEndpoints.AppendUpsertTarget(MatchResource(), 4, null)
            {
                Features = [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["code"] = "a" } }],
                MatchingField = "code",
                UnmaskedResource = MatchResource(),
            },
            CancellationToken.None);
        return (found?.ObjectIdByKey, error);
    }

    [UnitTest]
    public async Task LoadAppendUpsertMatches_DuplicateKeys_AreRejected()
    {
        var resource = MatchResource();
        var first = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("gid", 7L).Add("code", "a"));
        var second = Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("gid", 8L).Add("code", "a"));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(4, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(2, ImmutableArray.Create(first, second))));
        var filters = Substitute.For<IFilterExpressionService>();
        filters.Translate(Arg.Any<FilterExpression?>(), Arg.Any<MetadataV2Object>())
            .Returns(FilterTranslationResult.Success(null, new SqlFragment("code = @p", new object?[] { "a" })));

        var (_, error) = await FeatureServerEndpoints.LoadAppendUpsertMatchesAsync(
            reader,
            filters,
            resource,
            4,
            [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["code"] = "a" } }],
            "code",
            CancellationToken.None);

        error.Should().NotBeNullOrWhiteSpace();
        error.Should().Contain("more than one").And.Contain("'a'");
    }

    [UnitTest]
    public async Task LoadAppendUpsertMatches_KeyRepeatedInTheBatch_IsRefusedNamingTheKey()
    {
        var reader = Substitute.For<IFeatureReader>();
        var incoming = new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["code"] = "NEW" } };

        var (matches, error) = await FeatureServerEndpoints.LoadAppendUpsertMatchesAsync(
            reader,
            Substitute.For<IFilterExpressionService>(),
            MatchResource(),
            4,
            [incoming, incoming],
            "code",
            CancellationToken.None);

        matches.Should().BeNull();
        error.Should().Contain("'NEW'").And.Contain("more than once");
        await reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
    }

    [UnitTest]
    public async Task LoadAppendUpsertMatches_BooleanKeySpelledOneAndTrue_IsTheSameKey()
    {
        var reader = Substitute.For<IFeatureReader>();
        using var document = JsonDocument.Parse("""[{"flag":1},{"flag":true}]""");
        GeoServicesFeature[] incoming = [.. document.RootElement.EnumerateArray().Select(item => new GeoServicesFeature
        {
            Attributes = new Dictionary<string, object?> { ["flag"] = item.GetProperty("flag").Clone() }
        })];
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "gid", Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "flag", Type = MetadataV2FieldType.Boolean }
            ]
        };

        var (matches, error) = await FeatureServerEndpoints.LoadAppendUpsertMatchesAsync(
            reader, Substitute.For<IFilterExpressionService>(), resource, 4, incoming, "flag", CancellationToken.None);

        matches.Should().BeNull();
        error.Should().Contain("'true'").And.Contain("more than once");
    }

    [UnitTest]
    public async Task LoadAppendUpsertMatches_DateTimeEpoch_MatchesAStoredTimestamp()
    {
        const long epoch = 1_700_000_000_000;
        var resource = TemporalResource(MetadataV2FieldType.DateTime);
        using var document = JsonDocument.Parse($"{{\"observed\":{epoch.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}");
        var incoming = document.RootElement.GetProperty("observed").Clone();
        var storedInstant = DateTime.SpecifyKind(
            DateTimeOffset.FromUnixTimeMilliseconds(epoch).UtcDateTime,
            DateTimeKind.Utc);
        var stored = Feature.Create(
            99,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("gid", 15L).Add("observed", storedInstant));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(4, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, ImmutableArray.Create(stored))));
        var filters = AcceptingFilter(resource);

        var incomingFeature = new GeoServicesFeature
        {
            Attributes = new Dictionary<string, object?> { ["observed"] = incoming }
        };
        var (matches, error) = await FeatureServerEndpoints.LoadAppendUpsertMatchesAsync(
            reader,
            filters,
            resource,
            4,
            [incomingFeature],
            "observed",
            CancellationToken.None);

        error.Should().BeNull();
        var (adds, updates) = FeatureServerEndpoints.PartitionAppendFeatures(
            [incomingFeature],
            matches!,
            new AppendMatchField("observed", MetadataV2FieldType.DateTime) { ObjectIdFieldName = "gid" });

        adds.Should().BeEmpty();
        updates.Should().ContainSingle();
        updates[0].Attributes["gid"].Should().Be(15L);
    }

    [UnitTest]
    public async Task LoadAppendUpsertMatches_CalendarDate_MatchesAStoredDate()
    {
        var resource = TemporalResource(MetadataV2FieldType.Date);
        var stored = Feature.Create(
            99,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("gid", 15L).Add("observed", new DateOnly(2024, 3, 15)));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(4, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, ImmutableArray.Create(stored))));
        var filters = AcceptingFilter(resource);
        var incomingFeature = new GeoServicesFeature
        {
            Attributes = new Dictionary<string, object?> { ["observed"] = "2024-03-15" }
        };

        var (matches, error) = await FeatureServerEndpoints.LoadAppendUpsertMatchesAsync(
            reader,
            filters,
            resource,
            4,
            [incomingFeature],
            "observed",
            CancellationToken.None);

        error.Should().BeNull();
        var (_, updates) = FeatureServerEndpoints.PartitionAppendFeatures(
            [incomingFeature],
            matches!,
            new AppendMatchField("observed", MetadataV2FieldType.Date) { ObjectIdFieldName = "gid" });

        updates.Should().ContainSingle();
        updates[0].Attributes["gid"].Should().Be(15L);
    }

    [UnitTest]
    public async Task LoadAppendUpsertMatches_TimestampOffsetEpochKey_MatchesTheStoredInstant()
    {
        using var incoming = JsonDocument.Parse("1795285800000");

        var updates = await UpsertUpdatesAsync(
            MetadataV2FieldType.TimestampOffset, "2026-11-21T08:30:00.000-10:00", incoming.RootElement.Clone());

        updates.Should().ContainSingle();
        updates[0].Attributes["gid"].Should().Be(15L);
    }

    [UnitTheory]
    [InlineData("true", "1")]
    [InlineData("false", "0")]
    [InlineData("true", "\"TRUE\"")]
    public async Task LoadAppendUpsertMatches_BooleanKeyInAnotherSpelling_UpdatesTheStoredRow(string storedText, string incomingJson)
    {
        using var incoming = JsonDocument.Parse(incomingJson);

        var updates = await UpsertUpdatesAsync(MetadataV2FieldType.Boolean, bool.Parse(storedText), incoming.RootElement.Clone());

        updates.Should().ContainSingle();
        updates[0].Attributes["gid"].Should().Be(15L);
    }

    [UnitTest]
    public async Task LoadAppendUpsertMatches_DecimalNumberKey_MatchesStoredTextOfAnotherScale()
    {
        using var incoming = JsonDocument.Parse("12.5");

        var updates = await UpsertUpdatesAsync(MetadataV2FieldType.Decimal, "12.50", incoming.RootElement.Clone());

        updates.Should().ContainSingle();
        updates[0].Attributes["gid"].Should().Be(15L);
    }

    [UnitTest]
    public async Task LoadAppendUpsertMatches_DecimalTextKey_MatchesAStoredDecimal()
    {
        var updates = await UpsertUpdatesAsync(MetadataV2FieldType.Decimal, 12.500m, "12.5");

        updates.Should().ContainSingle();
    }

    [UnitTest]
    public async Task LoadAppendUpsertMatches_DecimalKey_DoesNotMatchANearbyValue()
    {
        var updates = await UpsertUpdatesAsync(MetadataV2FieldType.Decimal, "12.5000000000000000001", "12.5");

        updates.Should().BeEmpty();
    }

    [UnitTest]
    public async Task LoadAppendUpsertMatches_DecimalKeyThatWouldRound_DoesNotMatchZero()
    {
        using var incoming = JsonDocument.Parse("1e-40");

        var updates = await UpsertUpdatesAsync(MetadataV2FieldType.Decimal, "0", incoming.RootElement.Clone());

        updates.Should().BeEmpty();
    }

    [UnitTest]
    public async Task LoadAppendUpsertMatches_DecimalKey_MatchesAStoredDouble()
    {
        var updates = await UpsertUpdatesAsync(MetadataV2FieldType.Decimal, 12.5d, "12.50");

        updates.Should().ContainSingle();
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.Double, 0.1d, "0.1")]
    [InlineData(MetadataV2FieldType.Double, 0.1d, "0.10000000000000001")]
    [InlineData(MetadataV2FieldType.Double, 5d, "5.0")]
    [InlineData(MetadataV2FieldType.Double, 1500d, "1.5e3")]
    [InlineData(MetadataV2FieldType.Double, 0d, "-0.0")]
    [InlineData(MetadataV2FieldType.Double, 0.1d, "\"0.1\"")]
    [InlineData(MetadataV2FieldType.Float, 0.1f, "0.1")]
    [InlineData(MetadataV2FieldType.Integer, 5L, "5.0")]
    [InlineData(MetadataV2FieldType.Integer, 5L, "5.000000000000000000000000000000")]
    [InlineData(MetadataV2FieldType.Integer, 5L, "5e0")]
    [InlineData(MetadataV2FieldType.Integer, 5L, "5.000000000000000000000000000000e0")]
    [InlineData(MetadataV2FieldType.Integer, -50L, "-0.5e2")]
    [InlineData(MetadataV2FieldType.Integer, 0L, "0.0e5")]
    [InlineData(MetadataV2FieldType.BigInteger, long.MinValue, "-9223372036854775808.0")]
    [InlineData(MetadataV2FieldType.BigInteger, 9007199254740993L, "9007199254740993.0")]
    public async Task LoadAppendUpsertMatches_NumericKeyInAnotherSpelling_UpdatesTheStoredRow(
        MetadataV2FieldType fieldType, object storedValue, string incomingJson)
    {
        using var incoming = JsonDocument.Parse(incomingJson);

        var updates = await UpsertUpdatesAsync(fieldType, storedValue, incoming.RootElement.Clone());

        updates.Should().ContainSingle();
        updates[0].Attributes["gid"].Should().Be(15L);
    }

    [UnitTest]
    public async Task LoadAppendUpsertMatches_LargeIntegerKeyWithAFraction_IsWrittenWithoutRounding()
    {
        using var incoming = JsonDocument.Parse("9007199254740993.0");

        var updates = await UpsertUpdatesAsync(MetadataV2FieldType.BigInteger, 9007199254740993L, incoming.RootElement.Clone());

        updates.Should().ContainSingle().Which.Attributes.Values.Should().Contain(9007199254740993L);
    }

    [UnitTest]
    public void PartitionAppendFeatures_NewLargeIntegerKeyWithAFraction_IsAddedWithoutRounding()
    {
        using var incoming = JsonDocument.Parse("9007199254740993.0");
        var feature = new GeoServicesFeature
        {
            Attributes = new Dictionary<string, object?> { ["asset_id"] = incoming.RootElement.Clone() }
        };

        var partition = FeatureServerEndpoints.PartitionAppendFeatures(
            [feature],
            new Dictionary<string, long>(),
            new AppendMatchField("asset_id", MetadataV2FieldType.BigInteger) { ObjectIdFieldName = "objectid" });

        partition.Adds.Should().ContainSingle().Which.Attributes["asset_id"].Should().Be(9007199254740993L);
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.Double, 0.1d, "0.11")]
    [InlineData(MetadataV2FieldType.BigInteger, 9007199254740992L, "9007199254740993")]
    [InlineData(MetadataV2FieldType.Integer, 0L, "1e-30")]
    [InlineData(MetadataV2FieldType.Integer, 0L, "1e400")]
    public async Task LoadAppendUpsertMatches_NearbyNumericKey_IsNotTheStoredRow(
        MetadataV2FieldType fieldType, object storedValue, string incomingJson)
    {
        using var incoming = JsonDocument.Parse(incomingJson);

        (await UpsertUpdatesAsync(fieldType, storedValue, incoming.RootElement.Clone())).Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.BigInteger, 9007199254740992L, "9007199254740992.5")]
    [InlineData(MetadataV2FieldType.Integer, 5L, "5.00000000000000000000000000000001")]
    [InlineData(MetadataV2FieldType.Integer, 0L, "1e-400")]
    [InlineData(MetadataV2FieldType.BigInteger, long.MinValue, "-9223372036854775807.5")]
    [InlineData(MetadataV2FieldType.BigInteger, long.MinValue, "-9223372036854775809")]
    public async Task LoadAppendUpsertMatches_FractionThatADoubleRoundsToAWholeKey_IsRefused(
        MetadataV2FieldType fieldType, object storedValue, string incomingJson)
    {
        using var incoming = JsonDocument.Parse(incomingJson);

        var (matches, error) = await LoadUpsertMatchesAsync(fieldType, storedValue, UpsertFeature(incoming.RootElement.Clone()));

        matches.Should().BeNull();
        error.Should().Contain("not a whole number");
    }

    private static async Task<IReadOnlyList<GeoServicesFeature>> UpsertUpdatesAsync(
        MetadataV2FieldType fieldType, object storedValue, object incomingValue)
    {
        var incomingFeature = UpsertFeature(incomingValue);

        var (matches, error) = await LoadUpsertMatchesAsync(fieldType, storedValue, incomingFeature);

        error.Should().BeNull();
        return FeatureServerEndpoints.PartitionAppendFeatures([incomingFeature], matches!, new AppendMatchField("observed", fieldType) { ObjectIdFieldName = "gid" }).Updates;
    }

    private static GeoServicesFeature UpsertFeature(object key)
        => new() { Attributes = new Dictionary<string, object?> { ["observed"] = key } };

    private static async Task<(IReadOnlyDictionary<string, long>? Matches, string? Error)> LoadUpsertMatchesAsync(
        MetadataV2FieldType fieldType, object storedValue, GeoServicesFeature incomingFeature)
    {
        var resource = TemporalResource(fieldType);
        var stored = Feature.Create(
            99,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("gid", 15L).Add("observed", storedValue));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(4, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, ImmutableArray.Create(stored))));
        return await FeatureServerEndpoints.LoadAppendUpsertMatchesAsync(
            reader, AcceptingFilter(resource), resource, 4, [incomingFeature], "observed", CancellationToken.None);
    }

    [UnitTest]
    public void FindUnsupportedAppendControl_RejectsFieldMappingsAndAllowsExplicitFalse()
    {
        FeatureServerEndpoints.FindUnsupportedAppendControl(
                new Dictionary<string, StringValues> { ["fieldMappings"] = "[{\"name\":\"a\"}]" })
            .Should().Be("fieldMappings");
        FeatureServerEndpoints.FindUnsupportedAppendControl(
                new Dictionary<string, StringValues> { ["skipUpdates"] = "false" })
            .Should().BeNull();
        FeatureServerEndpoints.FindUnsupportedAppendControl(
                new Dictionary<string, StringValues> { ["skipInserts"] = "true" })
            .Should().Be("skipInserts");
        FeatureServerEndpoints.FindUnsupportedAppendControl(
                new Dictionary<string, StringValues> { ["skipInserts"] = "false" })
            .Should().BeNull();
    }

    [UnitTheory]
    [InlineData("updateGeometry", "false")]
    [InlineData("appendFields", "name,status")]
    [InlineData("truncateExisting", "true")]
    public void FindUnsupportedAppendControl_RefusesUnappliedSwitches(string key, string value)
    {
        var values = new Dictionary<string, StringValues> { [key] = value };

        FeatureServerEndpoints.FindUnsupportedAppendControl(values).Should().Be(key);
    }

    [UnitTheory]
    [InlineData("updateGeometry", "true")]
    [InlineData("truncateExisting", "false")]
    public void FindUnsupportedAppendControl_AllowsNoOpDefaultValues(string key, string value)
    {
        var values = new Dictionary<string, StringValues> { [key] = value };

        FeatureServerEndpoints.FindUnsupportedAppendControl(values).Should().BeNull();
    }

    private static IFilterExpressionService AcceptingFilter(MetadataV2Object resource)
    {
        var filters = Substitute.For<IFilterExpressionService>();
        filters.Translate(Arg.Any<FilterExpression?>(), Arg.Any<MetadataV2Object>())
            .Returns(call =>
            {
                var expression = call.ArgAt<FilterExpression?>(0);
                FilterExpressionNormalizer.Normalize(expression!, resource);
                return FilterTranslationResult.Success(null, new SqlFragment("observed IN (@p0)", new object?[] { 1L }));
            });
        return filters;
    }

    private static MetadataV2Object TemporalResource(MetadataV2FieldType observedType)
        => new()
        {
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "gid",
                    Type = MetadataV2FieldType.BigInteger,
                    SemanticRoles = ["id.primary"]
                },
                new MetadataV2Field { Name = "observed", Type = observedType }
            ]
        };

    private static MetadataV2Object MatchResource()
        => new()
        {
            SchemaFields =
            [
                new MetadataV2Field
                {
                    Name = "gid",
                    Type = MetadataV2FieldType.BigInteger,
                    SemanticRoles = ["id.primary"]
                },
                new MetadataV2Field { Name = "code", Type = MetadataV2FieldType.String }
            ]
        };
}
