// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Analyzers;
using Xunit;
using static Honua.Architecture.Tests.RefusedLayerAnalyzerTestHarness;

namespace Honua.Architecture.Tests;

public sealed class RefusedLayerAssemblyGatingTests
{
    private const string BroadCatchSampleSource = """
        using System;
        using System.Threading.Tasks;

        public sealed class SampleHandler
        {
            private readonly IFieldMaskSource _mask = null!;

            public async Task<IResult> HandleAsync()
            {
                try
                {
                    await _mask.ResolveAsync();
                    return Results.StatusCode(200);
                }
                catch (Exception)
                {
                    return Results.StatusCode(500);
                }
            }
        }
        """;

    [Theory]
    [InlineData("Honua.Import")]
    [InlineData("Honua.Scene")]
    public async Task HN0006a_AdditionalAssemblies_ReportsBroadCatchDiagnostic(string assemblyName)
    {
        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest
        {
            Source = BroadCatchSampleSource,
            AssemblyName = assemblyName,
        });

        Assert.Single(diagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.BroadCatchDiagnosticId));
    }
}
