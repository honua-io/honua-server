// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Honua.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Honua.Architecture.Tests;

public sealed class P0P1ClassLockAnalyzersTests
{
    private static readonly MetadataReference[] CommonReferences = BuildCommonReferences();

    private const string Hn0002SampleSource = """
        using System.Data;
        using System.Data.Common;

        namespace Honua.Core.Queries.Filters
        {
            public static class SqlIdentifier
            {
                public static string QuoteIdentifier(string name) => $"\"{name}\"";
            }
        }

        namespace Honua.ControlPlane
        {
            public static class JobStoreDatabase
            {
                public static string Table(string name) => $"\"honua\".\"{name}\"";
            }
        }

        namespace Honua.Db.Postgres.Features.Raster
        {
            public static class RasterBlockSql
            {
                public static string All(string alias) => $"{alias}.rast";
            }
        }

        namespace Sample
        {
            using Honua.ControlPlane;
            using Honua.Core.Queries.Filters;
            using Honua.Db.Postgres.Features.Raster;

            public static class SqlIdentifier
            {
                public static string QuoteIdentifier(string name) => name;
            }

            public static class RasterBlockSql
            {
                public static string All(string alias) => alias;
            }

            public sealed record TargetTable(string QualifiedTable);

            public sealed class FakeCommand : DbCommand
            {
                public FakeCommand() { }
                public FakeCommand(string commandText) { CommandText = commandText; }
                public FakeCommand(DbConnection? connection, string cmdText) { CommandText = cmdText; DbConnection = connection; }
                public override string CommandText { get; set; } = string.Empty;
                public override int CommandTimeout { get; set; }
                public override CommandType CommandType { get; set; }
                public override bool DesignTimeVisible { get; set; }
                public override UpdateRowSource UpdatedRowSource { get; set; }
                protected override DbConnection? DbConnection { get; set; }
                protected override DbParameterCollection DbParameterCollection => throw new System.NotImplementedException();
                protected override DbTransaction? DbTransaction { get; set; }
                public override void Cancel() { }
                public override int ExecuteNonQuery() => 0;
                public override object? ExecuteScalar() => null;
                public override void Prepare() { }
                protected override DbParameter CreateDbParameter() => throw new System.NotImplementedException();
                protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new System.NotImplementedException();
            }

            public sealed class FakeBatchCommand : DbBatchCommand
            {
                public FakeBatchCommand() { }
                public FakeBatchCommand(string commandText) { CommandText = commandText; }
                public override string CommandText { get; set; } = string.Empty;
                public override CommandType CommandType { get; set; }
                public override int RecordsAffected => 0;
                protected override DbParameterCollection DbParameterCollection => throw new System.NotImplementedException();
            }

            public sealed class QueryRunner
            {
                private const string FixedTable = "items";
                private readonly string _qualifiedTable = Honua.Core.Queries.Filters.SqlIdentifier.QuoteIdentifier("items");

                public void Run(FakeCommand cmd, string tableName, int limit, bool flag, TargetTable target, string rawWhere)
                {
                    // Unsafe: raw string hole, unparameterized LIMIT int, +=, ternary branch, DbCommand ctor, concatenation.
                    cmd.CommandText = $"SELECT * FROM {tableName} LIMIT {limit}";
                    cmd.CommandText += $" WHERE {rawWhere}";
                    cmd.CommandText = flag ? $"SELECT 1 FROM {tableName}" : "SELECT 1";
                    cmd.CommandText = $"SELECT 2 FROM {tableName}" + " ORDER BY 1";
                    _ = new FakeCommand($"SELECT * FROM {tableName}");
                    _ = new FakeCommand($"SELECT 3 FROM {tableName}" + " ORDER BY 1");

                    // Safe: const, canonical QuoteIdentifier, Table(const), canonical RasterBlockSql.
                    cmd.CommandText = $"SELECT {Honua.Db.Postgres.Features.Raster.RasterBlockSql.All("r")} FROM {FixedTable}";
                    cmd.CommandText = $"SELECT * FROM {Honua.Core.Queries.Filters.SqlIdentifier.QuoteIdentifier(tableName)}";
                    cmd.CommandText = $"SELECT * FROM {JobStoreDatabase.Table("jobs")}";
                }

                public void RunBatchAndDataSource(FakeBatchCommand batch, DbDataSource dataSource, string batchInput)
                {
                    batch.CommandText = $"SELECT * FROM {batchInput}";
                    _ = new FakeBatchCommand("SELECT * FROM " + batchInput);
                    _ = dataSource.CreateCommand($"SELECT * FROM {batchInput}");

                    _ = dataSource.CreateCommand();
                    _ = dataSource.CreateCommand($"SELECT * FROM {FixedTable}");
                    _ = new FakeBatchCommand($"SELECT * FROM {Honua.Core.Queries.Filters.SqlIdentifier.QuoteIdentifier(batchInput)}");
                }

                public void RunSelfConcatenation(FakeCommand cmd, string baseInput, bool flag)
                {
                    var paged = BuildBase(baseInput);
                    paged = paged + " LIMIT 10";
                    cmd.CommandText = paged;

                    var optional = BuildOptional(baseInput);
                    cmd.CommandText = flag ? optional : optional + " LIMIT 10";

                    var opaque = BuildUnchanged(baseInput);
                    cmd.CommandText = flag ? opaque : opaque;
                }

                private static string BuildBase(string value) => value;
                private static string BuildOptional(string value) => value;
                private static string BuildUnchanged(string value) => value;

                public void RunBypassCases(FakeCommand cmd, string userInput, TargetTable target)
                {
                    cmd.CommandText = "SELECT * FROM " + userInput;
                    cmd.CommandText += userInput;
                    cmd.CommandText = string.Format("SELECT * FROM {0}", userInput);
                    cmd.CommandText = string.Concat("SELECT * FROM ", userInput);
                    cmd.CommandText = System.FormattableString.Invariant($"SELECT * FROM {userInput}");
                    cmd.CommandText = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"SELECT * FROM {userInput}");

                    var deferred = $"SELECT * FROM {userInput}";
                    cmd.CommandText = deferred;
                    _ = new FakeCommand(null, deferred);

                    var formatted = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"SELECT * FROM {userInput}");
                    cmd.CommandText = formatted;

                    System.Span<char> scratch = stackalloc char[32];
                    cmd.CommandText = string.Create(System.Globalization.CultureInfo.InvariantCulture, scratch, $"SELECT * FROM {FixedTable}");

                    var built = "SELECT * FROM ";
                    built += userInput;
                    cmd.CommandText = built;

                    _ = new FakeCommand(cmdText: $"SELECT * FROM {userInput}", connection: null);

                    cmd.CommandText = $"SELECT * FROM {_qualifiedTable}";
                    cmd.CommandText = $"SELECT * FROM {target.QualifiedTable}";
                    cmd.CommandText = $"SELECT * FROM {Sample.SqlIdentifier.QuoteIdentifier(userInput)}";
                    cmd.CommandText = $"SELECT {Sample.RasterBlockSql.All("r")} FROM {FixedTable}";
                }
            }
        }
        """;

    private const string Hn0003SampleSource = """
        #nullable enable
        using System;
        using System.Collections.Generic;
        using System.Collections.Immutable;
        using System.Text.Json.Serialization;

        public sealed record Dto
        {
            // Flagged (8)
            public string[] Items { get; init; } = [];
            public List<string> Names { get; init; } = new();
            public IReadOnlyList<int> Ids { get; init; } = Array.Empty<int>();
            public Dictionary<string, string> Map { get; init; } = new(StringComparer.Ordinal);
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public HashSet<string> Tags { get; init; } = [];
            public ImmutableList<string> ImmList { get; init; } = ImmutableList<string>.Empty;
            public ImmutableHashSet<string> ImmSet { get; init; } = ImmutableHashSet<string>.Empty;
            public ImmutableDictionary<string, string> ImmMap { get; init; } = ImmutableDictionary<string, string>.Empty;

            // Safe (not flagged)
            public string[] SafeItems { get; init => field = value ?? []; } = [];
            public string[]? NullableItems { get; init; } = [];
            public ImmutableArray<string> ValueCollection { get; init; } = [];
            [JsonIgnore]
            public string[] IgnoredAlwaysImplicit { get; init; } = [];
            [JsonIgnore(Condition = JsonIgnoreCondition.Always)]
            public string[] IgnoredAlwaysExplicit { get; init; } = [];
            internal string[] InternalItems { get; init; } = [];
            public string[] MutableItems { get; set; } = [];
        }
        """;

    private const string Hn0004SampleSource = """
        using System.Data.Common;
        using System.Threading;
        using System.Threading.Tasks;

        public static class DbTransactionExtensions
        {
            public static Task CommitSafelyAsync(this DbTransaction tx, CancellationToken ct) => Task.CompletedTask;
        }

        public sealed class Repository
        {
            private static Task NotifyAsync(CancellationToken ct) => Task.CompletedTask;
            private static Task ReadBackAsync(CancellationToken ct) => Task.CompletedTask;

            public async Task UnsafeAfterCommitSafely(DbTransaction tx, CancellationToken ct)
            {
                await tx.CommitSafelyAsync(ct);
                await NotifyAsync(ct);
            }

            public async Task UnsafeAfterCommitAsync(DbTransaction tx, CancellationToken ct)
            {
                await tx.CommitAsync(ct);
                await ReadBackAsync(ct);
            }

            public async Task SafeWithNone(DbTransaction tx, CancellationToken ct)
            {
                await tx.CommitSafelyAsync(ct);
                await NotifyAsync(CancellationToken.None);
            }

            public async Task SafeEarlyReturn(DbTransaction tx, CancellationToken ct, bool early)
            {
                if (early)
                {
                    await tx.CommitSafelyAsync(ct);
                    return;
                }

                await ReadBackAsync(ct);
            }

            public Task SafeUnbracedEarlyReturn(DbTransaction tx, CancellationToken ct, bool early)
            {
                if (early)
                    return tx.CommitSafelyAsync(ct);

                return ReadBackAsync(ct);
            }

            public async Task SafeRollbackInCatch(DbTransaction tx, CancellationToken ct)
            {
                try
                {
                    await tx.CommitSafelyAsync(ct);
                }
                catch
                {
                    await tx.RollbackAsync(ct);
                }
            }
        }
        """;

    private const string Hn0005SampleSource = """
        using System.Text.Json;
        using System.Text.Json.Serialization.Metadata;
        using static System.Text.Json.JsonSerializer;

        public sealed record Payload(string Name);

        public sealed class SerializerUser
        {
            public void Run(string json, Payload value, JsonSerializerOptions options, JsonTypeInfo<Payload> typeInfo)
            {
                // Unsafe reflection generic overloads (3)
                _ = JsonSerializer.Deserialize<Payload>(json, options);
                _ = JsonSerializer.Serialize<Payload>(value, options);
                _ = Deserialize<Payload>(json, options);

                // Safe source-generated JsonTypeInfo<T> overloads (0)
                _ = JsonSerializer.Deserialize<Payload>(json, typeInfo);
                _ = JsonSerializer.Serialize<Payload>(value, typeInfo);
                _ = Deserialize<Payload>(json, typeInfo);
            }
        }
        """;

    [Fact]
    public async Task HN0002_UnsafeCommandTextInterpolationAnalyzer_FlagsUnsafeHolesAndAllowsSafeOnes()
    {
        var diagnostics = await RunAnalyzerOnCleanCompilationAsync(
            new AnalyzerRunRequest { Source = Hn0002SampleSource, Analyzer = new UnsafeCommandTextInterpolationAnalyzer() });
        var hn0002 = diagnostics.Where(d => d.Id == UnsafeCommandTextInterpolationAnalyzer.DiagnosticId).ToArray();

        Assert.Equal(26, hn0002.Length);
        Assert.All(hn0002, d => Assert.Equal(DiagnosticSeverity.Info, d.Severity));
        var messages = hn0002.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(5, messages.Count(m => m.Contains("'tableName'", StringComparison.Ordinal)));
        Assert.Single(messages, m => m.Contains("'limit'", StringComparison.Ordinal));
        Assert.Single(messages, m => m.Contains("'rawWhere'", StringComparison.Ordinal));
        Assert.Equal(10, messages.Count(m => m.Contains("'userInput'", StringComparison.Ordinal)));
        Assert.Equal(3, messages.Count(m => m.Contains("'batchInput'", StringComparison.Ordinal)));
        Assert.Single(messages, m => m.Contains("'BuildBase(baseInput)'", StringComparison.Ordinal));
        Assert.Single(messages, m => m.Contains("'BuildOptional(baseInput)'", StringComparison.Ordinal));
        Assert.Single(messages, m => m.Contains("'_qualifiedTable'", StringComparison.Ordinal));
        Assert.Single(messages, m => m.Contains("'target.QualifiedTable'", StringComparison.Ordinal));
        Assert.Single(messages, m => m.Contains("'Sample.SqlIdentifier.QuoteIdentifier(userInput)'", StringComparison.Ordinal));
        Assert.Single(messages, m => m.Contains("'Sample.RasterBlockSql.All(\"r\")'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HN0003_InitOnlyCollectionDefaultAnalyzer_FlagsUnsafeAutoInitCollectionsAndAllowsSafeOnes()
    {
        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = Hn0003SampleSource, Analyzer = new InitOnlyCollectionDefaultAnalyzer() });
        var hn0003 = diagnostics.Where(d => d.Id == InitOnlyCollectionDefaultAnalyzer.DiagnosticId).ToArray();

        Assert.Equal(8, hn0003.Length);
        Assert.All(hn0003, d => Assert.Equal(DiagnosticSeverity.Info, d.Severity));
        var messages = hn0003.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();
        Assert.Contains(messages, m => m.Contains("'Items'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'Names'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'Ids'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'Map'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'Tags'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'ImmList'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'ImmSet'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'ImmMap'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HN0004_PostCommitLiveTokenReuseAnalyzer_FlagsSequentialReuseAndIgnoresBranches()
    {
        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = Hn0004SampleSource, Analyzer = new PostCommitLiveTokenReuseAnalyzer() });
        var hn0004 = diagnostics.Where(d => d.Id == PostCommitLiveTokenReuseAnalyzer.DiagnosticId).ToArray();

        Assert.Equal(2, hn0004.Length);
        Assert.All(hn0004, d => Assert.Equal(DiagnosticSeverity.Info, d.Severity));
        var messages = hn0004.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();
        Assert.Contains(messages, m => m.Contains("'NotifyAsync'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'ReadBackAsync'", StringComparison.Ordinal));
    }

    private const string Hn0002BypassSampleSource = """
        #nullable enable
        using System.Data;
        using System.Data.Common;
        using System.Globalization;
        using System.Text;

        namespace Honua.Core.Queries.Filters
        {
            public static class SqlIdentifier
            {
                public static string QuoteIdentifier(string name) => $"\"{name}\"";
            }
        }

        public sealed class FakeCommand : DbCommand
        {
            public override string CommandText { get; set; } = string.Empty;
            public override int CommandTimeout { get; set; }
            public override CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override UpdateRowSource UpdatedRowSource { get; set; }
            protected override DbConnection? DbConnection { get; set; }
            protected override DbParameterCollection DbParameterCollection => throw new System.NotImplementedException();
            protected override DbTransaction? DbTransaction { get; set; }
            public override void Cancel() { }
            public override int ExecuteNonQuery() => 0;
            public override object? ExecuteScalar() => null;
            public override void Prepare() { }
            protected override DbParameter CreateDbParameter() => throw new System.NotImplementedException();
            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new System.NotImplementedException();
        }

        public sealed class BypassCases
        {
            public void Run(
                FakeCommand cmd,
                string? cached,
                string coalesceInput,
                string castInput,
                string bangInput,
                string coalesceAssignInput,
                string joinInput,
                string sbInterp,
                string sbVar,
                string sbChain,
                string sbFormat,
                string namedArg,
                int capacity)
            {
                cmd.CommandText = cached ?? $"SELECT * FROM {coalesceInput}";
                cmd.CommandText = (string)$"SELECT * FROM {castInput}";
                cmd.CommandText = ($"SELECT * FROM {bangInput}")!;
                cmd.CommandText ??= $"SELECT * FROM {coalesceAssignInput}";
                cmd.CommandText = string.Join(", ", $"col = {joinInput}", "id");

                var sb = new StringBuilder(capacity);
                sb.Append($"SELECT * FROM {sbInterp}");
                sb.Append(sbVar);
                cmd.CommandText = sb.ToString();

                cmd.CommandText = new StringBuilder("SELECT * FROM ").Append(sbChain).ToString();

                var sbFormatted = new StringBuilder();
                sbFormatted.AppendFormat(CultureInfo.InvariantCulture, "SELECT * FROM {0}", sbFormat);
                cmd.CommandText = sbFormatted.ToString();

                cmd.CommandText = string.Format(
                    arg0: namedArg,
                    format: "SELECT * FROM {0}",
                    provider: CultureInfo.InvariantCulture);

                cmd.CommandText = string.Join(", ", Honua.Core.Queries.Filters.SqlIdentifier.QuoteIdentifier(sbVar), "id");
                var safeBuilder = new StringBuilder(64);
                safeBuilder.Insert(0, "SELECT * FROM ");
                safeBuilder.Append(Honua.Core.Queries.Filters.SqlIdentifier.QuoteIdentifier(sbVar));
                cmd.CommandText = safeBuilder.ToString();
            }
        }
        """;

    private const string Hn0004BypassSampleSource = """
        using System.Data.Common;
        using System.Threading;
        using System.Threading.Tasks;

        public static class DbTransactionExtensions
        {
            public static Task CommitSafelyAsync(this DbTransaction tx, CancellationToken ct) => Task.CompletedTask;
        }

        public sealed class FakeHttpContext
        {
            public CancellationToken RequestAborted { get; set; }
        }

        public sealed class TryAndMemberTokenCases
        {
            private readonly CancellationToken _fieldToken;

            public TryAndMemberTokenCases(CancellationToken fieldToken)
            {
                _fieldToken = fieldToken;
            }

            private static Task NotifyAsync(CancellationToken ct) => Task.CompletedTask;

            public async Task UnsafeAfterTryCommit(DbTransaction tx, CancellationToken ct)
            {
                try
                {
                    await tx.CommitSafelyAsync(ct);
                }
                catch
                {
                    await tx.RollbackAsync(ct);
                }

                await NotifyAsync(ct);
            }

            public async Task UnsafeRequestAborted(DbTransaction tx, FakeHttpContext httpContext, FakeHttpContext otherContext)
            {
                await tx.CommitSafelyAsync(httpContext.RequestAborted);
                await NotifyAsync(otherContext.RequestAborted);
                await NotifyAsync(httpContext.RequestAborted);
            }

            public async Task UnsafeCtsToken(DbTransaction tx, CancellationTokenSource cts)
            {
                await tx.CommitAsync(cts.Token);
                await NotifyAsync(cts.Token);
            }

            public async Task UnsafeFieldAndNamedArg(DbTransaction tx)
            {
                await tx.CommitAsync(cancellationToken: _fieldToken);
                await NotifyAsync(_fieldToken);
            }

            public async Task SafeWhenTryReturns(DbTransaction tx, CancellationToken ct)
            {
                try
                {
                    await tx.CommitAsync(ct);
                    return;
                }
                catch
                {
                }

                await NotifyAsync(ct);
            }

            public async Task SafeCancellationTokenNone(DbTransaction tx)
            {
                await tx.CommitAsync(CancellationToken.None);
                await NotifyAsync(CancellationToken.None);
            }
        }
        """;

    [Fact]
    public async Task HN0002_UnsafeCommandTextInterpolationAnalyzer_DetectsBypassOperatorsJoinStringBuilderAndNamedArgs()
    {
        var diagnostics = await RunAnalyzerOnCleanCompilationAsync(
            new AnalyzerRunRequest { Source = Hn0002BypassSampleSource, Analyzer = new UnsafeCommandTextInterpolationAnalyzer() });
        var messages = diagnostics
            .Where(d => d.Id == UnsafeCommandTextInterpolationAnalyzer.DiagnosticId)
            .Select(d => d.GetMessage(CultureInfo.InvariantCulture))
            .ToArray();

        Assert.Equal(10, messages.Length);
        foreach (var expected in new[]
                 {
                     "coalesceInput",
                     "castInput",
                     "bangInput",
                     "coalesceAssignInput",
                     "joinInput",
                     "sbInterp",
                     "sbVar",
                     "sbChain",
                     "sbFormat",
                     "namedArg",
                 })
        {
            Assert.Contains(messages, m => m.Contains($"'{expected}'", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task HN0004_PostCommitLiveTokenReuseAnalyzer_DetectsTryBlockPropertyFieldAndNamedArgs()
    {
        var diagnostics = await RunAnalyzerOnCleanCompilationAsync(
            new AnalyzerRunRequest { Source = Hn0004BypassSampleSource, Analyzer = new PostCommitLiveTokenReuseAnalyzer() });
        var messages = diagnostics
            .Where(d => d.Id == PostCommitLiveTokenReuseAnalyzer.DiagnosticId)
            .Select(d => d.GetMessage(CultureInfo.InvariantCulture))
            .ToArray();

        Assert.Equal(4, messages.Length);
        Assert.Contains(messages, m => m.Contains("'ct'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'httpContext.RequestAborted'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'cts.Token'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'_fieldToken'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HN0005_ReflectionJsonSerializerAnalyzer_ErrorsOnReflectionGenericOverloadsAndAllowsTypeInfo()
    {
        var prodDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = Hn0005SampleSource, Analyzer = new ReflectionJsonSerializerAnalyzer(), AssemblyName = "Honua.Server" });
        var hn0005 = prodDiagnostics.Where(d => d.Id == ReflectionJsonSerializerAnalyzer.DiagnosticId).ToArray();
        Assert.Equal(3, hn0005.Length);
        Assert.All(hn0005, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));

        // Excluded test/CLI assemblies and /tests/ file paths must not fire.
        var testAsmDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = Hn0005SampleSource, Analyzer = new ReflectionJsonSerializerAnalyzer(), AssemblyName = "Honua.Server.Tests" });
        Assert.Empty(testAsmDiagnostics.Where(d => d.Id == ReflectionJsonSerializerAnalyzer.DiagnosticId));

        var cliAsmDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = Hn0005SampleSource, Analyzer = new ReflectionJsonSerializerAnalyzer(), AssemblyName = "honua-gp" });
        Assert.Empty(cliAsmDiagnostics.Where(d => d.Id == ReflectionJsonSerializerAnalyzer.DiagnosticId));

        var testPathDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = Hn0005SampleSource, Analyzer = new ReflectionJsonSerializerAnalyzer(), AssemblyName = "Honua.CustomHelper", FilePath = "/repo/tests/dotnet/Sample.cs" });
        Assert.Empty(testPathDiagnostics.Where(d => d.Id == ReflectionJsonSerializerAnalyzer.DiagnosticId));
    }

    private sealed record AnalyzerRunRequest
    {
        public required string Source { get; init; }
        public required DiagnosticAnalyzer Analyzer { get; init; }
        public string AssemblyName { get; init; } = "Honua.AnalyzerUnitTest";
        public string FilePath { get; init; } = "/repo/src/Sample.cs";
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerOnCleanCompilationAsync(AnalyzerRunRequest request)
    {
        var compilation = CreateCompilation(request);
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        return await compilation
            .WithAnalyzers([request.Analyzer])
            .GetAnalyzerDiagnosticsAsync();
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(AnalyzerRunRequest request)
    {
        var compilation = CreateCompilation(request);
        return await compilation
            .WithAnalyzers([request.Analyzer])
            .GetAnalyzerDiagnosticsAsync();
    }

    private static CSharpCompilation CreateCompilation(AnalyzerRunRequest request)
    {
        var tree = CSharpSyntaxTree.ParseText(request.Source, path: request.FilePath);
        return CSharpCompilation.Create(
            request.AssemblyName,
            [tree],
            CommonReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static MetadataReference[] BuildCommonReferences()
    {
        var assemblies = new[]
        {
            typeof(object).Assembly,
            typeof(Task).Assembly,
            typeof(System.ComponentModel.Component).Assembly,
            typeof(DbCommand).Assembly,
            typeof(IDbCommand).Assembly,
            typeof(JsonSerializer).Assembly,
            typeof(JsonIgnoreAttribute).Assembly,
            typeof(JsonTypeInfo<>).Assembly,
            typeof(ImmutableArray<>).Assembly,
            typeof(System.Runtime.AssemblyTargetedPatchBandAttribute).Assembly,
        };

        var paths = assemblies
            .Select(a => a.Location)
            .Append(AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "System.Runtime").Location)
            .Append(AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "System.Collections").Location)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        return paths.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray();
    }
}
