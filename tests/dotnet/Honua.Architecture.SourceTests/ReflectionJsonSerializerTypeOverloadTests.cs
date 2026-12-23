// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Honua.Architecture.Tests;

public sealed class ReflectionJsonSerializerTypeOverloadTests
{
    private const string SampleSource = """
        #nullable enable
        using System;
        using System.IO;
        using System.Text.Json;
        using System.Text.Json.Serialization;
        using System.Text.Json.Serialization.Metadata;
        using System.Threading;
        using System.Threading.Tasks;

        public sealed class SampleDto
        {
            public string Name { get; set; } = string.Empty;
        }

        public static class NonGenericReflectionUsage
        {
            public static string SerializeByType(object value)
                => JsonSerializer.Serialize(value, typeof(SampleDto));

            public static byte[] SerializeUtf8ByType(object value)
                => JsonSerializer.SerializeToUtf8Bytes(value, value.GetType());

            public static Task SerializeStreamByTypeAsync(Stream stream, object value, CancellationToken ct)
                => JsonSerializer.SerializeAsync(stream, value, typeof(SampleDto), cancellationToken: ct);

            public static object? DeserializeByType(string json)
                => JsonSerializer.Deserialize(json, typeof(SampleDto));

            public static ValueTask<object?> DeserializeStreamByTypeAsync(Stream stream, CancellationToken ct)
                => JsonSerializer.DeserializeAsync(stream, typeof(SampleDto), cancellationToken: ct);

            public static string SerializeWithContext(object value, JsonSerializerContext context)
                => JsonSerializer.Serialize(value, typeof(SampleDto), context);

            public static object? DeserializeWithTypeInfo(string json, JsonTypeInfo typeInfo)
                => JsonSerializer.Deserialize(json, typeInfo);

            public static string SerializeWithTypeInfo(object value, JsonTypeInfo typeInfo)
                => JsonSerializer.Serialize(value, typeInfo);
        }
        """;

    [Fact]
    public async Task HN0005_FlagsNonGenericTypeReflectionOverloadsAndAllowsAotMetadataOverloads()
    {
        var diagnostics = await RunAnalyzerAsync(SampleSource);
        var hn0005 = diagnostics.Where(d => d.Id == ReflectionJsonSerializerAnalyzer.DiagnosticId).ToArray();

        var expectedMethods = new[]
        {
            "SerializeByType",
            "SerializeUtf8ByType",
            "SerializeStreamByTypeAsync",
            "DeserializeByType",
            "DeserializeStreamByTypeAsync",
        };
        var actualMethods = hn0005
            .Select(d => d.Location.SourceTree!.GetRoot().FindNode(d.Location.SourceSpan)
                .AncestorsAndSelf()
                .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
                .First().Identifier.ValueText)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expectedMethods.OrderBy(n => n, StringComparer.Ordinal).ToArray(), actualMethods);
        Assert.All(hn0005, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, path: "/repo/src/Sample.cs");
        var compilation = CSharpCompilation.Create(
            "Honua.Server",
            [tree],
            BuildCommonReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        return await compilation
            .WithAnalyzers([new ReflectionJsonSerializerAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
    }

    private static MetadataReference[] BuildCommonReferences()
    {
        var assemblies = new[]
        {
            typeof(object).Assembly,
            typeof(System.IO.Stream).Assembly,
            typeof(System.Text.Json.JsonSerializer).Assembly,
            typeof(System.Threading.Tasks.ValueTask).Assembly,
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
