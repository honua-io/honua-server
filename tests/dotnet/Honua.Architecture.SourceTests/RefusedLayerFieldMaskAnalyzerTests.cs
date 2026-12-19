// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Analyzers;
using Microsoft.CodeAnalysis;
using Xunit;
using static Honua.Architecture.Tests.RefusedLayerAnalyzerTestHarness;

namespace Honua.Architecture.Tests;

public sealed class RefusedLayerFieldMaskAnalyzerTests
{
    private const string FieldMaskFlaggedSource = """
        using System;
        using System.Threading.Tasks;

        public sealed class UncheckedAccessService
        {
            public async Task EvaluateWithoutMask()
            {
                await AccessPolicyHelpers.EvaluateResourceAccessAsync();
            }

            public async Task<bool> IsAccessibleWithoutMask()
            {
                return await AccessPolicyHelpers.IsResourceAccessibleAsync();
            }

            public async Task UninvokedLocalFunctionMaskDoesNotProtect()
            {
                await AccessPolicyHelpers.EvaluateResourceAccessAsync();
                static Task UnusedAsync() => CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync();
                _ = (Func<Task>)UnusedAsync;
            }

            public async Task UninvokedLambdaMaskDoesNotProtect()
            {
                await AccessPolicyHelpers.IsResourceAccessibleAsync();
                Func<Task> unused = () => CallerVisibleSchema.HideMaskedFieldsAsync();
                _ = unused;
            }
        }
        """;

    private const string FieldMaskSafeSource = """
        using System.Threading.Tasks;

        public sealed class CheckedAccessService
        {
            private readonly IFieldMaskSource _mask = null!;

            public async Task UsesUnlessRefused()
            {
                await AccessPolicyHelpers.EvaluateResourceAccessAsync();
                await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync();
            }

            public async Task UsesHideMaskedFields()
            {
                await AccessPolicyHelpers.IsResourceAccessibleAsync();
                await CallerVisibleSchema.HideMaskedFieldsAsync();
            }

            public async Task UsesGeoServicesWithheld()
            {
                await AccessPolicyHelpers.IsResourceAccessibleAsync();
                await GeoServicesWithheldFields.HideMaskedFieldsAsync();
            }

            public async Task UsesFieldMaskSource()
            {
                await AccessPolicyHelpers.EvaluateResourceAccessAsync();
                await _mask.ResolveAsync();
            }

            [ChecksFieldMaskAtCaller]
            public async Task DelegatedToCaller()
            {
                await AccessPolicyHelpers.EvaluateResourceAccessAsync();
            }

            public async Task AllowedByComment()
            {
                // honua-allow: HN0006b raster metadata only
                await AccessPolicyHelpers.IsResourceAccessibleAsync();
            }
        }

        public sealed class Wcs20Handler
        {
            public Task EvaluateRaster() => AccessPolicyHelpers.EvaluateResourceAccessAsync();
        }
        """;

    [Fact]
    public async Task HN0006b_AccessCheckWithoutMask_FlagsMissingFieldMaskCalls()
    {
        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = FieldMaskFlaggedSource, AssemblyName = "Honua.Protocols.OData" });
        var hn0006b = diagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId).ToArray();

        Assert.Equal(4, hn0006b.Length);
        Assert.All(hn0006b, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
        var messages = hn0006b.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();
        Assert.Contains(messages, m => m.Contains("'EvaluateWithoutMask'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'IsAccessibleWithoutMask'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'UninvokedLocalFunctionMaskDoesNotProtect'", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'UninvokedLambdaMaskDoesNotProtect'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HN0006b_AccessCheckSafePatternsAndAllowlists_ProducesZeroDiagnostics()
    {
        var diagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = FieldMaskSafeSource, AssemblyName = "Honua.Hosting" });
        Assert.Empty(diagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId));

        var helperFileDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest
        {
            Source = FieldMaskFlaggedSource,
            AssemblyName = "Honua.Hosting",
            FilePath = "/repo/src/Honua.Hosting/Features/Authentication/AccessPolicyHelpers.cs",
        });
        Assert.Empty(helperFileDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId));

        var callerSchemaFileDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest
        {
            Source = FieldMaskFlaggedSource,
            AssemblyName = "Honua.Hosting",
            FilePath = "/repo/src/Honua.Hosting/Features/Authentication/CallerVisibleSchema.cs",
        });
        Assert.Empty(callerSchemaFileDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId));
    }

    [Fact]
    public async Task HN0006b_AssemblyAndPathGating_RestrictsToTargetAssemblies()
    {
        var hostingDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = FieldMaskFlaggedSource, AssemblyName = "Honua.Hosting" });
        Assert.Equal(4, hostingDiagnostics.Count(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId));

        var coreDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = FieldMaskFlaggedSource, AssemblyName = "Honua.Core" });
        Assert.Empty(coreDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId));

        var importDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = FieldMaskFlaggedSource, AssemblyName = "Honua.Import" });
        Assert.Empty(importDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId));

        var testPathDiagnostics = await RunAnalyzerAsync(new AnalyzerRunRequest { Source = FieldMaskFlaggedSource, AssemblyName = "Honua.Server", FilePath = "/repo/tests/Sample.cs" });
        Assert.Empty(testPathDiagnostics.Where(d => d.Id == RefusedLayerInvariantAnalyzer.MissingFieldMaskDiagnosticId));
    }
}
