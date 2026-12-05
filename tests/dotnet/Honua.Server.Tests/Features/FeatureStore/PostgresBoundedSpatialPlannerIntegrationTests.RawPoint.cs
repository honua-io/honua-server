// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Server.Tests.Features.FeatureStore;

// OGC items and GeoServices point pages read through the raw-point reader, which
// must take the same scoped serial plan as the ordinary feature page.
public sealed partial class PostgresBoundedSpatialPlannerIntegrationTests
{
    [IntegrationTheory]
    [InlineData("auto")]
    [InlineData("force_custom_plan")]
    public async Task RawPointPage_EligibleBbox_AppliesScopedPlannerSetting(string expectedMode)
    {
        var reader = CreateReader(new ReaderSettings { ForceCustomPlan = expectedMode == "force_custom_plan" });
        var page = await reader.QueryGeoServicesRawPointPageAsync(1, Bbox());
        page.Items.Select(feature => feature.Id).Should().Equal(1L, 2L);
        page.Items.Select(RawSetting).Should().OnlyContain(value => value == "0");
        page.Items.Select(RawPlanMode).Should().OnlyContain(mode => mode == expectedMode);
        page.Items[0].X.Should().Be(0);
        await AssertPoolSettingAsync();
    }

    [IntegrationTest]
    public async Task RawPointPage_OptedOutReader_RetainsOrdinaryPlannerSetting()
    {
        var page = await CreateReader(new ReaderSettings { Enabled = false, ForceCustomPlan = true })
            .QueryGeoServicesRawPointPageAsync(1, Bbox());
        page.Items.Select(feature => feature.Id).Should().Equal(1L, 2L);
        page.Items.Select(RawSetting).Should().OnlyContain(value => value == "2");
        page.Items.Select(RawPlanMode).Should().OnlyContain(mode => mode == "auto");
        await AssertPoolSettingAsync();
    }

    [IntegrationTest]
    public async Task RawPointPage_FirstPageProbe_PreservesHasMoreAndRequestedPageSize()
    {
        var query = Bbox() with { Limit = 1 };
        var ordinary = await CreateReader(new ReaderSettings { Enabled = false })
            .QueryGeoServicesRawPointPageAsync(1, query);
        var scoped = await CreateReader(new ReaderSettings { ForceCustomPlan = true })
            .QueryGeoServicesRawPointPageAsync(1, query);
        scoped.Items.Select(feature => feature.Id).Should().Equal(ordinary.Items.Select(feature => feature.Id));
        scoped.Items.Should().ContainSingle().Which.Id.Should().Be(1);
        scoped.HasMoreResults.Should().Be(ordinary.HasMoreResults).And.BeTrue();
        scoped.Items.Select(RawPlanMode).Should().OnlyContain(mode => mode == "auto");
        scoped.Items.Select(RawSetting).Should().OnlyContain(value => value == "0");
        await AssertPoolSettingAsync();
    }

    [IntegrationTest]
    public async Task RawPointPage_NoBbox_RetainsOrdinaryPlannerSetting()
    {
        var page = await CreateReader(new ReaderSettings { ForceCustomPlan = true })
            .QueryGeoServicesRawPointPageAsync(1, Bbox() with { SpatialFilter = null });
        page.Items.Should().HaveCount(3);
        page.Items.Select(RawSetting).Should().OnlyContain(value => value == "2");
        await AssertPoolSettingAsync();
    }

    [IntegrationTest]
    public async Task RawPointPage_BorrowedMutationTransaction_RetainsCallerPlannerSetting()
    {
        var provider = new SourceProvider(_source);
        var reader = CreateReader(new ReaderSettings { Provider = provider, ForceCustomPlan = true });
        var processId = await ReadPoolProcessIdAsync();
        await PostgresMutationTransaction.ExecuteAsync(provider, async () =>
        {
            await using var lease = await provider.OpenNpgsqlConnectionAsync();
            lease.Transaction.Should().NotBeNull();
            var page = await reader.QueryGeoServicesRawPointPageAsync(1, Bbox());
            page.Items.Select(RawSetting).Should().OnlyContain(value => value == "2");
            page.Items.Select(RawPlanMode).Should().OnlyContain(mode => mode == "auto");
            await using var command = new NpgsqlCommand("SHOW max_parallel_workers_per_gather", lease);
            (await command.ExecuteScalarAsync()).Should().Be("2");
            return true;
        }, _ => false, CancellationToken.None);
        await AssertPoolSettingAsync(processId);
    }

    [IntegrationTest]
    public async Task RawPointPage_ContinuationAndFilteredPage_KeepAutomaticPlanning()
    {
        var reader = CreateReader(new ReaderSettings { ForceCustomPlan = true });
        foreach (var query in new[] { Bbox() with { Offset = 1 }, Bbox() with { ObjectIds = [2] } })
        {
            var page = await reader.QueryGeoServicesRawPointPageAsync(1, query);
            page.Items.Select(feature => feature.Id).Should().Equal(2L);
            page.Items.Select(RawPlanMode).Should().OnlyContain(mode => mode == "auto");
        }

        await AssertPoolSettingAsync();
    }

    [IntegrationTheory]
    [InlineData("auto", 1)]
    [InlineData("force_custom_plan", 2)]
    public async Task RawPointPage_AlternatingPageLimits_SeparatesHistoryOnlyForForcedPlans(string expectedMode, int expectedStatements)
    {
        var reader = CreateReader(new ReaderSettings { ForceCustomPlan = expectedMode == "force_custom_plan" });
        for (var attempt = 0; attempt < 8; attempt++)
        {
            await reader.QueryGeoServicesRawPointPageAsync(1, Bbox());
            await reader.QueryGeoServicesRawPointPageAsync(1, Bbox() with { Limit = 50 });
        }

        await using var connection = await _source.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            "SELECT statement, generic_plans, custom_plans FROM pg_prepared_statements WHERE statement LIKE $1", connection);
        command.Parameters.AddWithValue($"%FROM \"{_schema}\".\"observed\"%");
        await using var results = await command.ExecuteReaderAsync();
        var statements = new List<string>();
        while (await results.ReadAsync())
        {
            var statement = results.GetString(0);
            statements.Add(statement);
            if (statement.StartsWith("SELECT ALL /* honua:custom-point-viewport */", StringComparison.Ordinal))
            {
                results.GetInt64(1).Should().Be(0);
                results.GetInt64(2).Should().BeGreaterThan(0);
            }
        }

        statements.Should().HaveCount(expectedStatements);
        statements.Count(sql => sql.StartsWith("SELECT ALL /* honua:custom-point-viewport */", StringComparison.Ordinal))
            .Should().Be(expectedStatements - 1);
    }

    private static string? RawPlanMode(RawGeoServicesFeature feature) => RawAttribute(feature, "plan_mode");

    private static string? RawSetting(RawGeoServicesFeature feature) => RawAttribute(feature, "planner_setting");

    private static string? RawAttribute(RawGeoServicesFeature feature, string name)
    {
        using var attributes = JsonDocument.Parse(feature.AttributesJson!);
        return attributes.RootElement.GetProperty(name).GetString();
    }
}
