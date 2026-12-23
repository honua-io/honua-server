// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Analyzers;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Honua.Architecture.Tests;

public sealed partial class UncheckedFromUnixTimeAnalyzerTests
{
    private const string FlaggedGuardInvalidationSampleSource = """
        #nullable enable
        using System;

        public static class UnsafeGuardInvalidationParsers
        {
            public static DateTimeOffset FromReassignedInsideIfBlock(long epochMs)
            {
                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                if (epochMs >= minMs && epochMs <= maxMs)
                {
                    epochMs = long.MaxValue;
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }

                return DateTimeOffset.UnixEpoch;
            }

            public static DateTimeOffset FromReassignedInsideNestedBlockAfterEarlyReturn(long epochMs)
            {
                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                if (epochMs < minMs || epochMs > maxMs)
                {
                    return DateTimeOffset.UnixEpoch;
                }

                {
                    epochMs = long.MaxValue;
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }
            }

            public static DateTimeOffset FromMutatedInForLoopAfterOuterGuard(long epochMs)
            {
                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                var last = DateTimeOffset.UnixEpoch;
                if (epochMs >= minMs && epochMs <= maxMs)
                {
                    for (var i = 0; i < 2; i++)
                    {
                        last = DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                        epochMs = long.MaxValue;
                    }
                }

                return last;
            }

            public static DateTimeOffset FromTupleDeconstructedAfterGuard(long epochMs)
            {
                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                if (epochMs < minMs || epochMs > maxMs)
                {
                    return DateTimeOffset.UnixEpoch;
                }

                (epochMs, _) = (long.MaxValue, 0);
                return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
            }

            public static DateTimeOffset FromLogicalChainWriteAfterBound(long epochMs)
            {
                static bool Reset(out long value)
                {
                    value = long.MaxValue;
                    return true;
                }

                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                return epochMs >= minMs && epochMs <= maxMs && Reset(out epochMs)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(epochMs)
                    : DateTimeOffset.UnixEpoch;
            }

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

            public static DateTimeOffset FromMutatedInForEachBodyAfterOuterGuard(long epochMs, long[] values)
            {
                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                var last = DateTimeOffset.UnixEpoch;
                if (epochMs >= minMs && epochMs <= maxMs)
                {
                    foreach (var item in values)
                    {
                        last = DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                        epochMs = item;
                    }
                }

                return last;
            }

            public static DateTimeOffset FromNestedIfConditionWrite(long epochMs, string raw)
            {
                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                if (epochMs >= minMs && epochMs <= maxMs)
                {
                    if (long.TryParse(raw, out epochMs))
                    {
                        return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                    }
                }

                return DateTimeOffset.UnixEpoch;
            }

            public static DateTimeOffset FromEarlyExitIfConditionWrite(long epochMs, string raw)
            {
                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                if (epochMs < minMs || epochMs > maxMs)
                {
                    return DateTimeOffset.UnixEpoch;
                }

                if (!long.TryParse(raw, out epochMs))
                {
                    return DateTimeOffset.UnixEpoch;
                }

                return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
            }

            public static DateTimeOffset FromElseExitIfConditionWrite(long epochMs, string raw)
            {
                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                if (epochMs < minMs || epochMs > maxMs)
                {
                    return DateTimeOffset.UnixEpoch;
                }

                if (long.TryParse(raw, out epochMs))
                {
                }
                else
                {
                    return DateTimeOffset.UnixEpoch;
                }

                return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
            }

            public static DateTimeOffset FromSwitchSectionWrite(long epochMs, int mode)
            {
                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                if (epochMs >= minMs && epochMs <= maxMs)
                {
                    switch (mode)
                    {
                        case 1:
                            epochMs = long.MaxValue;
                            return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                    }
                }

                return DateTimeOffset.UnixEpoch;
            }

            public static DateTimeOffset FromSwitchExpressionWrite(long epochMs)
            {
                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                if (epochMs >= minMs && epochMs <= maxMs)
                {
                    switch (epochMs = long.MaxValue)
                    {
                        default:
                            return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                    }
                }

                return DateTimeOffset.UnixEpoch;
            }

            public static DateTimeOffset FromForInitializerWrite(long epochMs)
            {
                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                if (epochMs >= minMs && epochMs <= maxMs)
                {
                    for (epochMs = long.MaxValue; ;)
                    {
                        return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                    }
                }

                return DateTimeOffset.UnixEpoch;
            }

            public static DateTimeOffset FromForEachCollectionWrite(long epochMs)
            {
                static int[] Fill(out long value)
                {
                    value = long.MaxValue;
                    return [1];
                }

                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                if (epochMs >= minMs && epochMs <= maxMs)
                {
                    foreach (var _ in Fill(out epochMs))
                    {
                        return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                    }
                }

                return DateTimeOffset.UnixEpoch;
            }

            public static DateTimeOffset FromUsingHeaderWrite(long epochMs)
            {
                static IDisposable? Make(out long value)
                {
                    value = long.MaxValue;
                    return null;
                }

                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                if (epochMs >= minMs && epochMs <= maxMs)
                {
                    using (Make(out epochMs))
                    {
                        return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                    }
                }

                return DateTimeOffset.UnixEpoch;
            }

            public static DateTimeOffset FromNestedTernaryWrite(long epochMs)
            {
                static bool Reset(out long value)
                {
                    value = long.MaxValue;
                    return true;
                }

                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                return epochMs >= minMs && epochMs <= maxMs
                    ? (Reset(out epochMs) ? DateTimeOffset.FromUnixTimeMilliseconds(epochMs) : DateTimeOffset.UnixEpoch)
                    : DateTimeOffset.UnixEpoch;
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
    public async Task HN0007_GuardInvalidation_FlagsAllBypassCases()
    {
        var diagnostics = await RunAnalyzerAsync(FlaggedGuardInvalidationSampleSource);
        var hn0007 = diagnostics.Where(d => d.Id == UncheckedFromUnixTimeAnalyzer.DiagnosticId).ToArray();

        var expectedMethods = new[]
        {
            "FromReassignedInsideIfBlock",
            "FromReassignedInsideNestedBlockAfterEarlyReturn",
            "FromMutatedInForLoopAfterOuterGuard",
            "FromTupleDeconstructedAfterGuard",
            "FromLogicalChainWriteAfterBound",
            "FromMutatedThresholdLocal",
            "FromRefMutatedThresholdLocal",
            "FromNarrowingCastGuard",
            "FromMutatedInForEachBodyAfterOuterGuard",
            "FromNestedIfConditionWrite",
            "FromEarlyExitIfConditionWrite",
            "FromElseExitIfConditionWrite",
            "FromSwitchSectionWrite",
            "FromSwitchExpressionWrite",
            "FromForInitializerWrite",
            "FromForEachCollectionWrite",
            "FromUsingHeaderWrite",
            "FromNestedTernaryWrite",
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
