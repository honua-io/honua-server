// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data.Common;
using Honua.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Honua.Architecture.Tests;

public sealed class AuditWaveAnalyzersTests
{
    [Fact]
    public async Task AI03_CommitAsyncWithLiveTokenAnalyzer_DetectsNullConditionalAndUnqualifiedCalls()
    {
        const string source = """
            using System.Data.Common;
            using System.Threading;
            using System.Threading.Tasks;

            public sealed class Runner
            {
                public async Task RunAsync(DbTransaction? tx, CancellationToken ct)
                {
                    await (tx?.CommitAsync(ct) ?? Task.CompletedTask);
                    await (tx?.CommitAsync(CancellationToken.None) ?? Task.CompletedTask);
                }
            }

            public abstract class CustomTransaction : DbTransaction
            {
                public Task FinishAsync(CancellationToken ct)
                {
                    return CommitAsync(ct);
                }

                public Task FinishSafelyAsync()
                {
                    return CommitAsync(CancellationToken.None);
                }
            }
            """;

        var tree = CSharpSyntaxTree.ParseText(source);
        var references = new MetadataReference[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Task).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(DbTransaction).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Runtime.AssemblyTargetedPatchBandAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(AppDomain.CurrentDomain.GetAssemblies()
                .Single(a => a.GetName().Name == "System.Runtime").Location),
        };

        var compilation = CSharpCompilation.Create(
            "CommitAsyncAnalyzerTest",
            [tree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var analyzer = typeof(ReviewBaselineSuppressor).Assembly
            .GetTypes()
            .Where(t => !t.IsAbstract && typeof(DiagnosticAnalyzer).IsAssignableFrom(t))
            .Select(t => (DiagnosticAnalyzer)Activator.CreateInstance(t)!)
            .Single(a => a.SupportedDiagnostics.Any(d => d.Id == "HN0001"));

        var diagnostics = await compilation
            .WithAnalyzers([analyzer])
            .GetAnalyzerDiagnosticsAsync();

        var hn0001 = diagnostics.Where(d => d.Id == "HN0001").ToArray();
        Assert.Equal(2, hn0001.Length);
    }

    [Fact]
    public async Task AI09_ReviewBaselineSuppressor_EmptyTreeFilePathAndShallowBaselinePath_DoNotThrowAD0001()
    {
        var exceptions = new List<Exception>();
        var analyzerOptions = new CompilationWithAnalyzersOptions(
            new AnalyzerOptions([new CustomPathBaselineFile("/repo/scripts/ci/analyzer-baseline/AnalyzerBaseline.tsv", "")]),
            onAnalyzerException: (ex, _, _) => exceptions.Add(ex),
            concurrentAnalysis: false,
            logAnalyzerExecutionTime: false);

        // Case 1: in-memory/generated syntax tree with empty FilePath.
        var emptyPathTree = CSharpSyntaxTree.ParseText("class Generated { }", path: string.Empty);
        var compilation1 = CSharpCompilation.Create(
            "EmptyPathTest",
            [emptyPathTree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var analyzers = ImmutableArray.Create<DiagnosticAnalyzer>(
            new SingleFindingAnalyzer("CA2000"),
            new ReviewBaselineSuppressor());

        var result1 = await compilation1.WithAnalyzers(analyzers, analyzerOptions).GetAnalyzerDiagnosticsAsync();
        Assert.Empty(exceptions);
        Assert.Contains(result1, d => d.Id == "CA2000");

        // Case 2: shallow baseline path with fewer than 4 directory levels.
        var shallowOptions = new CompilationWithAnalyzersOptions(
            new AnalyzerOptions([new CustomPathBaselineFile("/AnalyzerBaseline.tsv", "")]),
            onAnalyzerException: (ex, _, _) => exceptions.Add(ex),
            concurrentAnalysis: false,
            logAnalyzerExecutionTime: false);

        var normalTree = CSharpSyntaxTree.ParseText("class Normal { }", path: "/repo/src/Normal.cs");
        var compilation2 = CSharpCompilation.Create(
            "ShallowBaselineTest",
            [normalTree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var result2 = await compilation2.WithAnalyzers(analyzers, shallowOptions).GetAnalyzerDiagnosticsAsync();
        Assert.Empty(exceptions);
        Assert.Contains(result2, d => d.Id == "CA2000");
    }

    private sealed class CustomPathBaselineFile(string path, string content) : AdditionalText
    {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(content);
    }

#pragma warning disable RS1017, RS1036, RS1041
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    private sealed class SingleFindingAnalyzer(string id) : DiagnosticAnalyzer
    {
        private readonly DiagnosticDescriptor _rule = new(
            id,
            "Test finding",
            "Test finding",
            "Test",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [_rule];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxTreeAction(treeContext =>
            {
                var root = treeContext.Tree.GetRoot(treeContext.CancellationToken);
                var start = root.DescendantTokens().First().SpanStart;
                treeContext.ReportDiagnostic(Diagnostic.Create(
                    _rule,
                    Location.Create(treeContext.Tree, new TextSpan(start, 1))));
            });
        }
    }
#pragma warning restore RS1017, RS1036, RS1041
}
