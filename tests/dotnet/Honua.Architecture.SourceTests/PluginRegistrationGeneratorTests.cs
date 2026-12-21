// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Linq;
using Honua.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Honua.Architecture.Tests;

public sealed class PluginRegistrationGeneratorTests
{
    private const string PluginContractsSource = """
        #nullable enable
        using System;

        namespace Honua.Plugins.Abstractions
        {
            [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
            public sealed class PluginAttribute : Attribute
            {
                public PluginAttribute(string id, string version) { }
            }
        }

        namespace Honua.Plugins
        {
            public interface IHonuaPluginBuilder
            {
                IHonuaPluginBuilder Add<TPlugin>() where TPlugin : class;
            }
        }
        """;

    private static readonly MetadataReference[] CommonReferences =
    [
        MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Attribute).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
    ];

    private const string SamplePluginsSource = """
        #nullable enable
        using Honua.Plugins.Abstractions;

        namespace SamplePlugins
        {
            [Plugin("zeta", "1.0.0")]
            public sealed class ZetaPlugin { }

            [Plugin("alpha", "1.0.0")]
            internal sealed class AlphaPlugin { }

            [Plugin("abstract", "1.0.0")]
            public abstract class AbstractPlugin { }

            [Plugin("generic", "1.0.0")]
            public sealed class GenericPlugin<T> { }

            public static class Container
            {
                [Plugin("private-nested", "1.0.0")]
                private sealed class PrivateNestedPlugin { }
            }

            public sealed class GenericContainer<T>
            {
                [Plugin("nested-in-generic", "1.0.0")]
                public sealed class NestedInGenericPlugin { }
            }
        }

        namespace SamplePlugins.FileLocal
        {
            [Plugin("file-local", "1.0.0")]
            file sealed class FileLocalPlugin { }
        }
        """;

    [Fact]
    public void PluginRegistrationGenerator_EmitsSortedRegistrationsForAccessibleConcretePluginsOnly()
    {
        var result = RunGenerator(PluginContractsSource, SamplePluginsSource);

        var generated = Assert.Single(result.GeneratedTrees);
        var text = generated.GetText().ToString();
        Assert.Contains("internal static partial class GeneratedHonuaPlugins", text, StringComparison.Ordinal);
        Assert.Contains("AddDiscoveredPlugins(", text, StringComparison.Ordinal);

        var alphaIndex = text.IndexOf("builder.Add<global::SamplePlugins.AlphaPlugin>();", StringComparison.Ordinal);
        var zetaIndex = text.IndexOf("builder.Add<global::SamplePlugins.ZetaPlugin>();", StringComparison.Ordinal);
        Assert.True(alphaIndex >= 0, "Expected AlphaPlugin registration.");
        Assert.True(zetaIndex > alphaIndex, "Expected registrations sorted ordinally by fully qualified type name.");

        Assert.DoesNotContain("AbstractPlugin", text, StringComparison.Ordinal);
        Assert.DoesNotContain("GenericPlugin", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PrivateNestedPlugin", text, StringComparison.Ordinal);
        Assert.DoesNotContain("NestedInGenericPlugin", text, StringComparison.Ordinal);
        Assert.DoesNotContain("FileLocalPlugin", text, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginRegistrationGenerator_IncludesRecordClassesAndExcludesRecordStructs()
    {
        const string source = """
            #nullable enable
            using Honua.Plugins.Abstractions;

            namespace SamplePlugins
            {
                [Plugin("record", "1.0.0")]
                public sealed record RecordPlugin;

                [Plugin("record-class", "1.0.0")]
                public sealed record class RecordClassPlugin;

                [Plugin("abstract-record", "1.0.0")]
                public abstract record AbstractRecordPlugin;

                [Plugin("record-struct", "1.0.0")]
                public record struct RecordStructPlugin;
            }
            """;

        var result = RunGenerator(PluginContractsSource, source);

        var generated = Assert.Single(result.GeneratedTrees);
        var text = generated.GetText().ToString();
        Assert.Contains("builder.Add<global::SamplePlugins.RecordClassPlugin>();", text, StringComparison.Ordinal);
        Assert.Contains("builder.Add<global::SamplePlugins.RecordPlugin>();", text, StringComparison.Ordinal);
        Assert.DoesNotContain("AbstractRecordPlugin", text, StringComparison.Ordinal);
        Assert.DoesNotContain("RecordStructPlugin", text, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginRegistrationGenerator_WithoutPluginBuilder_EmitsNothing()
    {
        const string source = """
            using System;

            namespace Honua.Plugins.Abstractions
            {
                [AttributeUsage(AttributeTargets.Class)]
                public sealed class PluginAttribute : Attribute
                {
                    public PluginAttribute(string id, string version) { }
                }
            }

            [Honua.Plugins.Abstractions.Plugin("solo", "1.0.0")]
            public sealed class SoloPlugin { }
            """;

        var result = RunGenerator(source);

        Assert.Empty(result.GeneratedTrees);
    }

    [Fact]
    public void PluginRegistrationGenerator_WithNoPlugins_EmitsNothing()
    {
        var result = RunGenerator(PluginContractsSource);

        Assert.Empty(result.GeneratedTrees);
    }

    private static GeneratorDriverRunResult RunGenerator(params string[] sources)
    {
        var syntaxTrees = sources
            .Select(static (source, index) => CSharpSyntaxTree.ParseText(source, path: $"Source{index}.cs"))
            .ToArray();

        var compilation = CSharpCompilation.Create(
            assemblyName: "PluginGeneratorTestAssembly",
            syntaxTrees: syntaxTrees,
            references: CommonReferences,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new PluginRegistrationGenerator());
        driver = driver.RunGenerators(compilation);
        return driver.GetRunResult();
    }
}
