// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Honua.Architecture.Tests;

// HN0008 stops the build when a shared read or edit does not say which published layer it is for.
public sealed class PublishedLayerScopeAnalyzerTests
{
    private const string Contracts = """
        using System;
        using System.Collections.Generic;
        using System.Threading.Tasks;

        [AttributeUsage(AttributeTargets.All)]
        public sealed class RequiresPublishedLayerScopeAttribute : Attribute;

        [RequiresPublishedLayerScope]
        public interface IFeatureReader
        {
            Task<int> CountAsync(int layerId);
            IAsyncEnumerable<int> StreamAsync(int layerId);
        }

        public interface IUnmarkedStatistics { Task<int> CountAsync(int layerId); }

        public interface IMethodScopedWriter
        {
            [RequiresPublishedLayerScope]
            Task<int> ApplyAsync(int layerId);
            Task FlushAsync();
        }

        public sealed class PublishedLayer;

        public static class LayerDefinitionFilterScope
        {
            public static PublishedLayer? Current => null;
            public static IDisposable Push(PublishedLayer? layer) => throw new NotSupportedException();
            public static IDisposable PushOnlyLayerOf(object? catalog, int layerId) => throw new NotSupportedException();
            public static IDisposable PushUnlessNamed(object? resource, PublishedLayer? boundLayer) => throw new NotSupportedException();
            public static IDisposable PushWholeResource() => throw new NotSupportedException();
            public static IAsyncEnumerable<T> PushForStream<T>(PublishedLayer? layer, Func<IAsyncEnumerable<T>> open) => throw new NotSupportedException();
        }

        """;

    [Theory]
    [InlineData("a call in no scope", "public Task<int> Read() => reader.CountAsync(1);")]
    [InlineData("a call before the scope", "public async Task Read() { await reader.CountAsync(1); using var scope = LayerDefinitionFilterScope.Push(layer); }")]
    [InlineData("a call after the scope closed", "public async Task Read() { using (LayerDefinitionFilterScope.Push(layer)) { } await reader.CountAsync(1); }")]
    [InlineData("a scope in a sibling block", "public async Task Read(bool a) { if (a) { using var scope = LayerDefinitionFilterScope.Push(layer); } await reader.CountAsync(1); }")]
    [InlineData("a literal null layer", "public async Task Read() { using var scope = LayerDefinitionFilterScope.Push(null); await reader.CountAsync(1); }")]
    [InlineData("a scope that is not held", "public async Task Read() { LayerDefinitionFilterScope.Push(layer); await reader.CountAsync(1); }")]
    [InlineData("a method reference", "public Func<int, Task<int>> Read() => reader.CountAsync;")]
    [InlineData("a lambda in no scope", "public Func<Task<int>> Read() => () => reader.CountAsync(1);")]
    [InlineData("a helper that passes the duty on", "[RequiresPublishedLayerScope] private Task<int> Helper() => reader.CountAsync(1); public Task<int> Read() => Helper();")]
    [InlineData("an iterator that holds one scope across its pages",
        "public async IAsyncEnumerable<int> Read() { using var scope = LayerDefinitionFilterScope.Push(layer); while (true) { yield return await reader.CountAsync(1); } }")]
    [InlineData("a call on the store itself", "public Task<int> Read() => new Store().CountAsync(1);")]
    [InlineData("a stream opened for no layer",
        "public IAsyncEnumerable<int> Read() => LayerDefinitionFilterScope.PushForStream(null, () => reader.StreamAsync(1));")]
    [InlineData("a stream whose factory clears the scope",
        "public IAsyncEnumerable<int> Read() => LayerDefinitionFilterScope.PushForStream(layer, () => { using var none = LayerDefinitionFilterScope.Push(null); return reader.StreamAsync(1); });")]
    [InlineData("a stream whose factory clears the scope in a block",
        "public IAsyncEnumerable<int> Read() => LayerDefinitionFilterScope.PushForStream(layer, () => { using (LayerDefinitionFilterScope.Push(null)) { return reader.StreamAsync(1); } });")]
    [InlineData("a stream whose factory clears the scope around a local function",
        "public IAsyncEnumerable<int> Read() => LayerDefinitionFilterScope.PushForStream(layer, () => { using var none = LayerDefinitionFilterScope.Push(null); return Rows(); IAsyncEnumerable<int> Rows() { return reader.StreamAsync(1); } });")]
    [InlineData("a contract that hides the duty of its implementation",
        "private sealed class Statistics(IFeatureReader rows) : IUnmarkedStatistics { [RequiresPublishedLayerScope] public Task<int> CountAsync(int layerId) => rows.CountAsync(layerId); }")]
    [InlineData("a scope that a later one clears",
        "public async Task Read() { using var scope = LayerDefinitionFilterScope.Push(layer); using var none = LayerDefinitionFilterScope.Push(null); await reader.CountAsync(1); }")]
    [InlineData("a scope that an inner block clears",
        "public async Task Read() { using var scope = LayerDefinitionFilterScope.Push(layer); { using var none = LayerDefinitionFilterScope.Push(null); await reader.CountAsync(1); } }")]
    [InlineData("a stream that is returned inside a call",
        "public IAsyncEnumerable<int> Read() { using var scope = LayerDefinitionFilterScope.Push(layer); var rows = reader.StreamAsync(1); return Wrap(rows); } private static IAsyncEnumerable<int> Wrap(IAsyncEnumerable<int> rows) => rows;")]
    [InlineData("a stream that is assigned and then returned",
        "public IAsyncEnumerable<int> Read() { using var scope = LayerDefinitionFilterScope.Push(layer); IAsyncEnumerable<int> rows; rows = reader.StreamAsync(1); return rows; }")]
    [InlineData("a typed null layer", "public async Task Read() { using var scope = LayerDefinitionFilterScope.Push((PublishedLayer?)null); await reader.CountAsync(1); }")]
    [InlineData("a default layer", "public async Task Read() { using var scope = LayerDefinitionFilterScope.Push(default); await reader.CountAsync(1); }")]
    [InlineData("a choice with one side in no scope",
        "public async Task Read(bool a) { using var scope = a ? LayerDefinitionFilterScope.Push(layer) : null; await reader.CountAsync(1); }")]
    [InlineData("a returned lambda that outlives the scope",
        "public Func<Task<int>> Read() { using var scope = LayerDefinitionFilterScope.Push(layer); return () => reader.CountAsync(1); }")]
    [InlineData("a local function that outlives the scope",
        "public Func<Task<int>> Read() { using var scope = LayerDefinitionFilterScope.Push(layer); return Count; Task<int> Count() => reader.CountAsync(1); }")]
    [InlineData("a returned stream that outlives the scope",
        "public IAsyncEnumerable<int> Read() { using var scope = LayerDefinitionFilterScope.Push(layer); return reader.StreamAsync(1); }")]
    [InlineData("a named stream that outlives the scope",
        "public IAsyncEnumerable<int> Read() { using var scope = LayerDefinitionFilterScope.Push(layer); var rows = reader.StreamAsync(1); return rows; }")]
    [InlineData("another way into a store",
        "private sealed class Decorator(IFeatureReader rows) : IFeatureReader { public Task<int> CountAsync(int layerId) => rows.CountAsync(layerId); public IAsyncEnumerable<int> StreamAsync(int layerId) => rows.StreamAsync(layerId); public Task<int> Warm() => rows.CountAsync(1); }")]
    [InlineData("a scoped class behind a contract that hides the duty",
        "[RequiresPublishedLayerScope] private sealed class Statistics(IFeatureReader rows) : IUnmarkedStatistics { public Task<int> CountAsync(int layerId) => rows.CountAsync(layerId); }")]
    [InlineData("a one-hop private helper called from an unscoped public method",
        "private sealed class Decorator(IFeatureReader rows) : IFeatureReader { public Task<int> CountAsync(int layerId) => rows.CountAsync(layerId); public IAsyncEnumerable<int> StreamAsync(int layerId) => rows.StreamAsync(layerId); public Task<int> Warm() => Helper(1); private Task<int> Helper(int layerId) => rows.CountAsync(layerId); }")]
    [InlineData("a private helper escaping as a method group from an unscoped public method",
        "private sealed class Decorator(IFeatureReader rows) : IFeatureReader { public Task<int> CountAsync(int layerId) => rows.CountAsync(layerId); public IAsyncEnumerable<int> StreamAsync(int layerId) => rows.StreamAsync(layerId); public Func<int, Task<int>> Warm() => Helper; private Task<int> Helper(int layerId) => rows.CountAsync(layerId); }")]
    [InlineData("PushUnlessNamed with a literal null boundLayer",
        "public async Task Read() { using var scope = LayerDefinitionFilterScope.PushUnlessNamed(null, boundLayer: null); await reader.CountAsync(1); }")]
    [InlineData("PushUnlessNamed with a default boundLayer",
        "public async Task Read() { using var scope = LayerDefinitionFilterScope.PushUnlessNamed(null, default); await reader.CountAsync(1); }")]
    [InlineData("a method-level scoped interface whose unscoped member calls a private helper",
        "private sealed class Writer(IFeatureReader rows) : IMethodScopedWriter { public Task<int> ApplyAsync(int layerId) => Helper(layerId); public Task FlushAsync() => Helper(1); private Task<int> Helper(int layerId) => rows.CountAsync(layerId); }")]
    [InlineData("an unawaited Task.Run lambda outliving the scope",
        "public Task Read() { using var scope = LayerDefinitionFilterScope.Push(layer); _ = Task.Run(() => reader.CountAsync(1)); return Task.CompletedTask; }")]
    [InlineData("an enqueued lambda outliving the scope",
        "public void Read() { using var scope = LayerDefinitionFilterScope.Push(layer); Enqueue(() => reader.CountAsync(1)); } private static void Enqueue(Func<Task<int>> work) { }")]
    public async Task UnscopedCall_IsABuildError(string reason, string member)
    {
        var diagnostics = await AnalyzeAsync(member);

        diagnostics.Should().ContainSingle(reason);
        diagnostics[0].Id.Should().Be("HN0008");
        diagnostics[0].Severity.Should().Be(DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("a call in a scope", "public async Task Read() { using var scope = LayerDefinitionFilterScope.Push(layer); await reader.CountAsync(1); }")]
    [InlineData("a call in an outer block's scope", "public async Task Read(bool a) { using var scope = LayerDefinitionFilterScope.Push(layer); if (a) { await reader.CountAsync(1); } }")]
    [InlineData("a call in a using statement", "public async Task Read() { using (LayerDefinitionFilterScope.Push(layer)) { await reader.CountAsync(1); } }")]
    [InlineData("a read of the whole dataset", "public async Task Read() { using var scope = LayerDefinitionFilterScope.PushWholeResource(); await reader.CountAsync(1); }")]
    [InlineData("a lambda that enters the scope", "public Func<Task<int>> Read() => async () => { using var scope = LayerDefinitionFilterScope.Push(layer); return await reader.CountAsync(1); };")]
    [InlineData("a helper that carries the duty", "[RequiresPublishedLayerScope] private Task<int> Helper() => reader.CountAsync(1);")]
    [InlineData("an iterator that enters the scope for each page",
        "public async IAsyncEnumerable<int> Read() { while (true) { int page; using (LayerDefinitionFilterScope.Push(layer)) { page = await reader.CountAsync(1); } yield return page; } }")]
    [InlineData("a stream that enters the scope for each step",
        "public IAsyncEnumerable<int> Read() => LayerDefinitionFilterScope.PushForStream(layer, () => reader.StreamAsync(1));")]
    [InlineData("a stream whose factory clears the scope and enters another",
        "public IAsyncEnumerable<int> Read() => LayerDefinitionFilterScope.PushForStream(layer, () => { using var none = LayerDefinitionFilterScope.Push(null); { using var other = LayerDefinitionFilterScope.Push(layer); return reader.StreamAsync(1); } });")]
    [InlineData("a lambda that runs inside the scope",
        "public async Task<int> Read() { using var scope = LayerDefinitionFilterScope.Push(layer); return await Task.Run(() => reader.CountAsync(1)); }")]
    [InlineData("a stream enumerated inside the scope",
        "public async Task Read() { using var scope = LayerDefinitionFilterScope.Push(layer); await foreach (var row in reader.StreamAsync(1)) { } }")]
    [InlineData("a storage number without a catalog",
        "public async Task Read() { using var scope = LayerDefinitionFilterScope.PushOnlyLayerOf(null, 1); await reader.CountAsync(1); }")]
    [InlineData("a choice between two scopes",
        "public async Task Read(bool a) { using var scope = a ? LayerDefinitionFilterScope.PushWholeResource() : LayerDefinitionFilterScope.Push(layer); await reader.CountAsync(1); }")]
    [InlineData("a private helper of a store",
        "private sealed class Decorator(IFeatureReader rows) : IFeatureReader { public Task<int> CountAsync(int layerId) => Helper(layerId); public IAsyncEnumerable<int> StreamAsync(int layerId) => rows.StreamAsync(layerId); private Task<int> Helper(int layerId) => rows.CountAsync(layerId); }")]
    [InlineData("PushUnlessNamed with a non-null boundLayer",
        "public async Task Read() { using var scope = LayerDefinitionFilterScope.PushUnlessNamed(null, layer); await reader.CountAsync(1); }")]
    [InlineData("an awaited Task.Run with ConfigureAwait inside the scope",
        "public async Task<int> Read() { using var scope = LayerDefinitionFilterScope.Push(layer); return await Task.Run(() => reader.CountAsync(1)).ConfigureAwait(false); }")]
    [InlineData("a private helper whose unscoped caller enters a scope",
        "private sealed class Decorator(IFeatureReader rows, PublishedLayer bound) : IFeatureReader { public Task<int> CountAsync(int layerId) => Helper(layerId); public IAsyncEnumerable<int> StreamAsync(int layerId) => rows.StreamAsync(layerId); public async Task<int> Warm() { using var scope = LayerDefinitionFilterScope.Push(bound); return await Helper(1); } private Task<int> Helper(int layerId) => rows.CountAsync(layerId); }")]
    [InlineData("mutually recursive private helpers rooted in a scoped member",
        "private sealed class Decorator(IFeatureReader rows) : IFeatureReader { public Task<int> CountAsync(int layerId) => A(layerId); public IAsyncEnumerable<int> StreamAsync(int layerId) => rows.StreamAsync(layerId); private Task<int> A(int layerId) => layerId == 0 ? B(1) : rows.CountAsync(layerId); private Task<int> B(int layerId) => A(layerId); }")]
    [InlineData("a private helper on a method-level scoped interface called only by the scoped method",
        "private sealed class Writer(IFeatureReader rows) : IMethodScopedWriter { public Task<int> ApplyAsync(int layerId) => Helper(layerId); public Task FlushAsync() => Task.CompletedTask; private Task<int> Helper(int layerId) => rows.CountAsync(layerId); }")]
    [InlineData("nameof reference to a private helper from an unscoped method",
        "private sealed class Decorator(IFeatureReader rows) : IFeatureReader { public Task<int> CountAsync(int layerId) => Helper(layerId); public IAsyncEnumerable<int> StreamAsync(int layerId) => rows.StreamAsync(layerId); public string Describe() => nameof(Helper); private Task<int> Helper(int layerId) => rows.CountAsync(layerId); }")]
    public async Task ScopedCall_IsAccepted(string reason, string member)
        => (await AnalyzeAsync(member)).Should().BeEmpty(reason);

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string member)
    {
        var source = Contracts + $$"""
            public sealed class Store : IFeatureReader { public Task<int> CountAsync(int layerId) => Task.FromResult(layerId); public IAsyncEnumerable<int> StreamAsync(int layerId) => throw new NotSupportedException(); }

            public sealed class Endpoint(IFeatureReader reader, PublishedLayer layer) { {{member}} }
            """;
        var compilation = CSharpCompilation.Create(
            "Honua.Server",
            [CSharpSyntaxTree.ParseText(source)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Where(static path => Path.GetFileName(path).StartsWith("System.", StringComparison.Ordinal))
                .Select(static path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        compilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Should().BeEmpty("the sample must compile");

        return await compilation.WithAnalyzers([new PublishedLayerScopeAnalyzer()]).GetAnalyzerDiagnosticsAsync();
    }
}
