// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Analyzers;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Honua.Architecture.Tests;

public sealed partial class UncheckedFromUnixTimeAnalyzerTests
{
    private const string FlaggedThresholdAndCastSampleSource = """
        #nullable enable
        using System;

        public static class UnsafeThresholdAndCastParsers
        {
            public static DateTimeOffset FromMutatedThresholdLocal(long epochMs)
            {
                long maxMs = 1_000;
                maxMs = long.MaxValue;
                if (epochMs >= 0 && epochMs <= maxMs)
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }

                return DateTimeOffset.UnixEpoch;
            }

            public static DateTimeOffset FromRefMutatedThresholdLocal(long epochMs)
            {
                static void Widen(ref long value) => value = long.MaxValue;
                long maxMs = 1_000;
                Widen(ref maxMs);
                return DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(epochMs, 0, maxMs));
            }

            public static DateTimeOffset FromNarrowingCastGuard(long epochMs)
            {
                if ((int)epochMs >= 0 && (int)epochMs <= 1_000)
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }

                return DateTimeOffset.UnixEpoch;
            }

            public static DateTimeOffset FromSwitchSectionThresholdMutation(long epochMs, int mode)
            {
                switch (mode)
                {
                    case 1:
                        long maxMs = 1_000;
                        return epochMs >= 0 && epochMs <= maxMs
                            ? DateTimeOffset.FromUnixTimeMilliseconds(epochMs)
                            : DateTimeOffset.UnixEpoch;
                    default:
                        maxMs = long.MaxValue;
                        return DateTimeOffset.UnixEpoch;
                }
            }

            public static DateTimeOffset FromRefAliasThresholdMutation(long epochMs)
            {
                long maxMs = 1_000;
                ref long alias = ref maxMs;
                alias = long.MaxValue;
                return epochMs >= 0 && epochMs <= maxMs
                    ? DateTimeOffset.FromUnixTimeMilliseconds(epochMs)
                    : DateTimeOffset.UnixEpoch;
            }
        }
        """;

    private const string GuardedInvalidationSampleSource = """
        #nullable enable
        using System;

        public static class SafeGuardInvalidationParsers
        {
            private const long MinMs = -62_135_596_800_000L;
            private const long MaxMs = 253_402_300_799_999L;

            public static DateTimeOffset FromReGuardedAfterReassignment(long epochMs)
            {
                if (epochMs >= MinMs && epochMs <= MaxMs)
                {
                    epochMs = 42;
                    if (epochMs >= MinMs && epochMs <= MaxMs)
                    {
                        return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                    }
                }

                return DateTimeOffset.UnixEpoch;
            }

            public static DateTimeOffset FromLoopWithInnerGuard(long epochMs, long[] values)
            {
                var last = DateTimeOffset.UnixEpoch;
                foreach (var next in values)
                {
                    if (epochMs >= MinMs && epochMs <= MaxMs)
                    {
                        last = DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                    }

                    epochMs = next;
                }

                return last;
            }

            public static DateTimeOffset FromStableLocalThreshold(long epochMs)
            {
                var maxMs = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();
                if (epochMs >= 0 && epochMs <= maxMs)
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }

                return DateTimeOffset.UnixEpoch;
            }

            public static DateTimeOffset Safe_SplitGuardAfterWrite(long epochMs)
            {
                epochMs = epochMs + 1;
                if (epochMs < MinMs)
                {
                    return DateTimeOffset.UnixEpoch;
                }

                if (epochMs <= MaxMs)
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }

                return DateTimeOffset.UnixEpoch;
            }

            public static DateTimeOffset Safe_ForEachCollectionCallOnce(long epochMs)
            {
                static long[] One(DateTimeOffset dt) => [dt.ToUnixTimeMilliseconds()];

                var last = DateTimeOffset.UnixEpoch;
                if (epochMs >= MinMs && epochMs <= MaxMs)
                {
                    foreach (var next in One(DateTimeOffset.FromUnixTimeMilliseconds(epochMs)))
                    {
                        epochMs = next;
                        last = DateTimeOffset.UnixEpoch;
                    }
                }

                return last;
            }
        }
        """;

    [Fact]
    public async Task HN0007_ThresholdAndCast_FlagsAllBypassCases()
    {
        var diagnostics = await RunAnalyzerAsync(FlaggedThresholdAndCastSampleSource);
        var hn0007 = diagnostics.Where(d => d.Id == UncheckedFromUnixTimeAnalyzer.DiagnosticId).ToArray();

        var expectedMethods = new[]
        {
            "FromMutatedThresholdLocal",
            "FromRefMutatedThresholdLocal",
            "FromNarrowingCastGuard",
            "FromSwitchSectionThresholdMutation",
            "FromRefAliasThresholdMutation",
        };
        var actualMethods = hn0007
            .Select(d => d.Location.SourceTree!.GetRoot().FindNode(d.Location.SourceSpan)
                .AncestorsAndSelf()
                .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
                .First().Identifier.ValueText)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expectedMethods.OrderBy(n => n, StringComparer.Ordinal).ToArray(), actualMethods);
        Assert.All(hn0007, d => Assert.Equal(DiagnosticSeverity.Info, d.Severity));
        var messages = hn0007.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();
        Assert.All(messages, m => Assert.Contains("FromUnixTimeMilliseconds", m, StringComparison.Ordinal));
    }

    [Fact]
    public async Task HN0007_GuardInvalidation_IgnoresSafeReGuardedAndStableCases()
    {
        var diagnostics = await RunAnalyzerAsync(GuardedInvalidationSampleSource);
        var hn0007 = diagnostics.Where(d => d.Id == UncheckedFromUnixTimeAnalyzer.DiagnosticId).ToArray();

        Assert.Empty(hn0007);
    }
}
