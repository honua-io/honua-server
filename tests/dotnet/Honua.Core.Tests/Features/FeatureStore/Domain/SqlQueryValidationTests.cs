// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.FeatureStore.Domain;

public sealed class SqlQueryValidationTests
{
    [UnitTest]
    public void Compile_ValidPercentAndColonPlaceholdersWithTypeCasts_CompilesCleanly()
    {
        var binding = new MetadataV2SqlQueryBinding
        {
            Sql = "SELECT id, name, geom::geometry FROM public.cities WHERE population >= %min_pop% AND region = :region AND name <> '%literal%' AND label <> ':literal'",
            Parameters =
            [
                new SqlQueryParameterDefinition { Name = "min_pop", DefaultValue = "1000", ValidationPattern = "[0-9]+", DataType = SqlQueryParameterType.Int },
                new SqlQueryParameterDefinition { Name = "region", DefaultValue = "pacific", ValidationPattern = "[a-z_]+", DataType = SqlQueryParameterType.Text }
            ]
        };

        var compiled = SqlQueryTemplateCompiler.Compile(binding);

        compiled.Parameters.Should().HaveCount(2);
        compiled.Segments.Count(static s => s.ParameterIndex.HasValue).Should().Be(2);
        compiled.Segments.Select(static s => s.LiteralSql).Should().Contain(sql => sql.Contains("geom::geometry", StringComparison.Ordinal));
        compiled.Segments.Select(static s => s.LiteralSql).Should().Contain(sql => sql.Contains("'%literal%'", StringComparison.Ordinal));
    }

    [UnitTheory]
    [InlineData("DELETE FROM public.cities")]
    [InlineData("INSERT INTO public.cities VALUES (1)")]
    [InlineData("UPDATE public.cities SET name = 'x'")]
    [InlineData("SELECT id FROM public.cities; DROP TABLE public.cities")]
    [InlineData("SELECT id FROM public.cities -- trailing comment")]
    [InlineData("SELECT /* comment */ id FROM public.cities")]
    [InlineData("SELECT id INTO public.evil FROM public.cities")]
    [InlineData("SELECT id FROM public.cities FOR UPDATE")]
    [InlineData("SELECT id FROM public.cities FOR SHARE")]
    [InlineData("SELECT id FROM public.cities FOR KEY SHARE")]
    [InlineData("COPY public.cities TO '/tmp/out'")]
    [InlineData("DO $$ BEGIN PERFORM 1; END $$")]
    [InlineData("CALL public.my_proc()")]
    [InlineData("SET search_path TO public")]
    [InlineData("EXPLAIN SELECT id FROM public.cities")]
    [InlineData("SELECT id FROM public.cities WHERE id = $1")]
    [InlineData("SELECT pg_read_file('/etc/passwd') AS id")]
    [InlineData("SELECT pg_catalog.pg_read_file('/etc/passwd') AS id")]
    [InlineData("SELECT \"pg_read_file\"('/etc/passwd') AS id")]
    [InlineData("SELECT pg_ls_dir('.') AS id")]
    [InlineData("SELECT dblink('host=evil', 'select 1') AS id")]
    [InlineData("SELECT lo_import('/etc/passwd') AS id")]
    [InlineData("SELECT lo_export(1, '/tmp/x') AS id")]
    [InlineData("SELECT set_config('search_path', 'evil', false) AS id")]
    [InlineData("SELECT current_setting('honua.secret', true) AS id")]
    [InlineData("SELECT pg_terminate_backend(1) AS id")]
    [InlineData("SELECT pg_sleep(10) AS id")]
    [InlineData("SELECT query_to_xml('select 1', true, false, '') AS id")]
    [InlineData("SELECT id FROM honua.data_connections")]
    [InlineData("SELECT id FROM \"honua\".\"operation_secrets\"")]
    [InlineData("SELECT id FROM data_protection_keys")]
    [InlineData("SELECT id FROM operation_secrets")]
    [InlineData("SELECT id FROM encryption_keys")]
    [InlineData("SELECT id FROM admin_api_keys")]
    [InlineData("SELECT rolname AS id FROM pg_authid")]
    [InlineData("SELECT usename AS id FROM pg_shadow")]
    [InlineData("SELECT name AS id FROM pg_settings")]
    [InlineData("SELECT pid AS id FROM pg_stat_activity")]
    [InlineData("SELECT id FROM public.cities WHERE name = :undeclared")]
    [InlineData("SELECT id FROM public.cities WHERE name = %undeclared%")]
    public void Validate_AdversarialOrUnsafeSql_ReturnsValidationErrors(string unsafeSql)
    {
        var binding = new MetadataV2SqlQueryBinding { Sql = unsafeSql };

        var errors = SqlQueryTemplateCompiler.Validate(binding);

        errors.Should().NotBeEmpty($"'{unsafeSql}' must be rejected");
    }

    [UnitTest]
    public void Validate_EvilRedosPattern_RefusesTheValueWithoutBacktracking()
    {
        var binding = new MetadataV2SqlQueryBinding
        {
            Sql = "SELECT id FROM public.cities WHERE name = :name",
            Parameters =
            [
                new SqlQueryParameterDefinition
                {
                    Name = "name",
                    DefaultValue = "aaa",
                    ValidationPattern = "(a+)+",
                    DataType = SqlQueryParameterType.Text
                }
            ]
        };

        var compiled = SqlQueryTemplateCompiler.Compile(binding);
        var payload = SqlQueryParameterValues.FromDictionary(new Dictionary<string, string>
        {
            ["name"] = new string('a', 64) + "X"
        });

        compiled.Parameters.Should().ContainSingle().Which.CompiledPattern!.Options
            .Should().HaveFlag(RegexOptions.NonBacktracking, "only that engine matches in time proportional to the value's length");
        var action = () => SqlQueryParameterValidator.ResolveBoundValues(compiled, payload);
        action.Should().Throw<SqlQueryParameterException>()
            .Where(ex => ex.ErrorCode == SqlQueryParameterException.InvalidViewParamCode);
    }

    [UnitTest]
    public void Validate_UnsupportedBacktrackingRegexFeature_IsRejectedAtCompileTime()
    {
        var binding = new MetadataV2SqlQueryBinding
        {
            Sql = "SELECT id FROM public.cities WHERE name = :name",
            Parameters =
            [
                new SqlQueryParameterDefinition
                {
                    Name = "name",
                    DefaultValue = "aa",
                    ValidationPattern = "([a-z])\\1",
                    DataType = SqlQueryParameterType.Text
                }
            ]
        };

        var errors = SqlQueryTemplateCompiler.Validate(binding);

        errors.Should().Contain(static error => error.Contains("non-backtracking", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public void ParseViewParams_EscapedSemicolonColonAndBackslash_RoundTripsCleanly()
    {
        var parsed = SqlQueryParameterValidator.ParseViewParams(@"region:west\;north\:1\\2;min_pop:5000");

        parsed.GetValueOrDefault("region").Should().Be(@"west;north:1\2");
        parsed.GetValueOrDefault("min_pop").Should().Be("5000");
    }

    [UnitTheory]
    [InlineData("min_pop")]
    [InlineData(":100")]
    [InlineData("a:1;a:2")]
    [InlineData("a:1;b")]
    [InlineData(@"a:trailing\")]
    [InlineData(@"a:bad\xescape")]
    public void ParseViewParams_MalformedOrDuplicateInput_ThrowsSqlQueryParameterException(string raw)
    {
        var action = () => SqlQueryParameterValidator.ParseViewParams(raw);

        action.Should().Throw<SqlQueryParameterException>()
            .Where(ex => ex.ErrorCode == SqlQueryParameterException.InvalidViewParamCode);
    }

    [UnitTest]
    public void ResolveBoundValues_PartialRegexBypassOrUnknownKey_IsRejected()
    {
        var compiled = SqlQueryTemplateCompiler.Compile(new MetadataV2SqlQueryBinding
        {
            Sql = "SELECT id FROM public.cities WHERE population >= :min_pop",
            Parameters =
            [
                new SqlQueryParameterDefinition
                {
                    Name = "min_pop",
                    DefaultValue = "10",
                    ValidationPattern = "[0-9]+",
                    DataType = SqlQueryParameterType.Int
                }
            ]
        });

        var injectionAttempt = SqlQueryParameterValues.FromDictionary(
            new Dictionary<string, string> { ["min_pop"] = "10 OR 1=1" });
        var unknownKey = SqlQueryParameterValues.FromDictionary(
            new Dictionary<string, string> { ["evil"] = "1" });

        var injectAction = () => SqlQueryParameterValidator.ResolveBoundValues(compiled, injectionAttempt);
        injectAction.Should().Throw<SqlQueryParameterException>().Which.ParameterName.Should().Be("min_pop");

        var unknownAction = () => SqlQueryParameterValidator.ResolveBoundValues(compiled, unknownKey);
        unknownAction.Should().Throw<SqlQueryParameterException>().Which.ParameterName.Should().Be("evil");
    }

    [UnitTest]
    public void ResolveBoundValues_AllSupportedDataTypes_CoerceStronglyTypedValues()
    {
        var uuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var compiled = SqlQueryTemplateCompiler.Compile(new MetadataV2SqlQueryBinding
        {
            Sql = "SELECT id FROM public.events WHERE a=:t AND b=:i AND c=:bi AND d=:dbl AND e=:flag AND f=:u AND g=:dt AND h=:ts",
            Parameters =
            [
                new SqlQueryParameterDefinition { Name = "t", DefaultValue = "ok", DataType = SqlQueryParameterType.Text },
                new SqlQueryParameterDefinition { Name = "i", DefaultValue = "42", DataType = SqlQueryParameterType.Int },
                new SqlQueryParameterDefinition { Name = "bi", DefaultValue = "9000000000", DataType = SqlQueryParameterType.BigInt },
                new SqlQueryParameterDefinition { Name = "dbl", DefaultValue = "12.5", DataType = SqlQueryParameterType.Double },
                new SqlQueryParameterDefinition { Name = "flag", DefaultValue = "true", DataType = SqlQueryParameterType.Boolean },
                new SqlQueryParameterDefinition { Name = "u", DefaultValue = uuid.ToString("D"), DataType = SqlQueryParameterType.Uuid },
                new SqlQueryParameterDefinition { Name = "dt", DefaultValue = "2026-12-26", DataType = SqlQueryParameterType.Date },
                new SqlQueryParameterDefinition { Name = "ts", DefaultValue = "2026-12-26T12:30:00Z", DataType = SqlQueryParameterType.TimestampTz }
            ]
        });

        var resolved = SqlQueryParameterValidator.ResolveBoundValues(compiled, supplied: null);

        resolved.TypedValues[0].Should().Be("ok");
        resolved.TypedValues[1].Should().Be(42);
        resolved.TypedValues[2].Should().Be(9_000_000_000L);
        resolved.TypedValues[3].Should().Be(12.5d);
        resolved.TypedValues[4].Should().Be(true);
        resolved.TypedValues[5].Should().Be(uuid);
        resolved.TypedValues[6].Should().Be(new DateOnly(2026, 12, 26));
        resolved.TypedValues[7].Should().Be(new DateTimeOffset(2026, 12, 26, 12, 30, 0, TimeSpan.Zero));
    }

    [UnitTest]
    public void ResolveBoundValues_NonFiniteDouble_IsRejected()
    {
        var compiled = SqlQueryTemplateCompiler.Compile(new MetadataV2SqlQueryBinding
        {
            Sql = "SELECT id FROM public.cities WHERE score >= :score",
            Parameters = [new SqlQueryParameterDefinition { Name = "score", DefaultValue = "1.0", DataType = SqlQueryParameterType.Double }]
        });

        var nan = SqlQueryParameterValues.FromDictionary(new Dictionary<string, string> { ["score"] = "NaN" });
        var inf = SqlQueryParameterValues.FromDictionary(new Dictionary<string, string> { ["score"] = "Infinity" });

        var nanAction = () => SqlQueryParameterValidator.ResolveBoundValues(compiled, nan);
        var infAction = () => SqlQueryParameterValidator.ResolveBoundValues(compiled, inf);

        nanAction.Should().Throw<SqlQueryParameterException>();
        infAction.Should().Throw<SqlQueryParameterException>();
    }

    [UnitTest]
    public void MetadataV2JsonContext_SqlQueryStorageBinding_RoundTripsWithAotSerialization()
    {
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-sqlq", Name = "bind-sqlq" },
            ResourceId = "res-sqlq",
            StorageType = MetadataV2StorageType.SqlQuery,
            StorageLayerId = 77,
            SqlQuery = new MetadataV2SqlQueryBinding
            {
                Sql = "SELECT id, name, geom FROM public.cities WHERE population >= :min_pop",
                StatementTimeoutMs = 4000,
                Parameters =
                [
                    new SqlQueryParameterDefinition
                    {
                        Name = "min_pop",
                        DefaultValue = "100",
                        ValidationPattern = "[0-9]+",
                        DataType = SqlQueryParameterType.Int
                    }
                ]
            }
        };

        var json = JsonSerializer.Serialize(binding, MetadataV2JsonContext.Default.MetadataV2StorageBinding);
        var roundTripped = JsonSerializer.Deserialize(json, MetadataV2JsonContext.Default.MetadataV2StorageBinding);

        roundTripped.Should().NotBeNull();
        roundTripped!.StorageType.Should().Be(MetadataV2StorageType.SqlQuery);
        roundTripped.SqlQuery.Should().NotBeNull();
        roundTripped.SqlQuery!.Sql.Should().Be(binding.SqlQuery.Sql);
        roundTripped.SqlQuery.StatementTimeoutMs.Should().Be(4000);
        roundTripped.SqlQuery.Parameters.Should().ContainSingle()
            .Which.DataType.Should().Be(SqlQueryParameterType.Int);
    }

    [UnitTest]
    public void ResolveOgcQueryParameters_SupportsViewParamsPrefixAndNonCollidingBareNames()
    {
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-ogc", Name = "bind-ogc" },
            StorageType = MetadataV2StorageType.SqlQuery,
            SqlQuery = new MetadataV2SqlQueryBinding
            {
                Sql = "SELECT id FROM public.cities WHERE population >= :min_pop AND status = :status",
                Parameters =
                [
                    new SqlQueryParameterDefinition { Name = "min_pop", DefaultValue = "0", DataType = SqlQueryParameterType.Int },
                    new SqlQueryParameterDefinition { Name = "status", DefaultValue = "active", DataType = SqlQueryParameterType.Text }
                ]
            }
        };

        var excludedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "status" };
        var query = new Dictionary<string, string?>
        {
            ["min_pop"] = "500",
            ["status"] = "ignored_as_bare_because_field",
            ["sqlParam.status"] = "archived"
        };

        var resolution = SqlQueryRequestParameters.ResolveOgcQueryParameters(binding, query, excludedFields);

        resolution.IsValid.Should().BeTrue();
        resolution.Parameters!.GetValueOrDefault("min_pop").Should().Be("500");
        resolution.Parameters.GetValueOrDefault("status").Should().Be("archived");
    }

    [UnitTest]
    public void Fingerprint_DelimiterInjection_NeverCollidesAcrossDistinctKeyValuePairs()
    {
        var first = SqlQueryParameterValues.FromDictionary(new Dictionary<string, string>
        {
            ["a"] = "1;b=2"
        });
        var second = SqlQueryParameterValues.FromDictionary(new Dictionary<string, string>
        {
            ["a"] = "1",
            ["b"] = "2"
        });

        first.ComputeFingerprint().Should().NotBe(second.ComputeFingerprint());
        first.Should().NotBe(second);
    }
}
