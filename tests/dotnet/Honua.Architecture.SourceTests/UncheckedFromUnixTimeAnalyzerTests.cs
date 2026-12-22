// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Honua.Architecture.Tests;

public sealed class UncheckedFromUnixTimeAnalyzerTests
{
    private static readonly MetadataReference[] CommonReferences = BuildCommonReferences();

    private const string FlaggedSampleSource = """
        #nullable enable
        using System;
        using System.Text.Json;

        public static class UnsafeUnixTimeParsers
        {
            public static DateTimeOffset FromRawLong(long epochMs)
                => DateTimeOffset.FromUnixTimeMilliseconds(epochMs);

            public static DateTimeOffset FromRawSeconds(long epochSec)
                => DateTimeOffset.FromUnixTimeSeconds(epochSec);

            public static DateTimeOffset FromJsonElement(JsonElement element)
                => DateTimeOffset.FromUnixTimeMilliseconds(element.GetInt64());

            public static DateTimeOffset FromLowerBoundOnly(long? expires)
                => expires is > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(expires.Value)
                    : DateTimeOffset.UtcNow;

            public static DateTimeOffset FromDoubleCast(double ms)
                => DateTimeOffset.FromUnixTimeMilliseconds((long)ms);

            public static DateTimeOffset FromConvertToInt64(double ms)
                => DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(ms, System.Globalization.CultureInfo.InvariantCulture));

            public static DateTimeOffset FromOutOfRangeConstant()
                => DateTimeOffset.FromUnixTimeSeconds(253_402_300_800L);

            public static DateTimeOffset FromUnrelatedCatch(long epochMs)
            {
                try
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }
                catch (FormatException)
                {
                    return DateTimeOffset.UnixEpoch;
                }
            }

            public static DateTimeOffset FromFilteredCatchWithoutArgumentOutOfRange(long epochMs)
            {
                try
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }
                catch (Exception ex) when (ex is FormatException)
                {
                    return DateTimeOffset.UnixEpoch;
                }
            }

            public static DateTimeOffset FromWideLongThresholds(long epochSec)
                => epochSec >= long.MinValue && epochSec <= long.MaxValue
                    ? DateTimeOffset.FromUnixTimeSeconds(epochSec)
                    : DateTimeOffset.UnixEpoch;

            public static DateTimeOffset FromMismatchedProducerUnit(DateTimeOffset value)
                => DateTimeOffset.FromUnixTimeSeconds(value.ToUnixTimeMilliseconds());

            public static DateTimeOffset FromWideClamp(long epochSec)
                => DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(epochSec, long.MinValue, long.MaxValue));

            public static DateTimeOffset FromReassignedAfterGuard(long epochMs)
            {
                const long minMs = -62_135_596_800_000L;
                const long maxMs = 253_402_300_799_999L;
                if (epochMs < minMs || epochMs > maxMs)
                {
                    return DateTimeOffset.UnixEpoch;
                }

                epochMs = long.MaxValue;
                return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
            }

            public static DateTimeOffset FromUnrelatedFilterVariable(long epochMs, object other)
            {
                try
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }
                catch (Exception ex) when (other is ArgumentOutOfRangeException)
                {
                    return DateTimeOffset.UnixEpoch;
                }
            }

            public static Func<DateTimeOffset> FromAnonymousMethodInsideTry(long epochSec)
            {
                try
                {
                    return delegate { return DateTimeOffset.FromUnixTimeSeconds(epochSec); };
                }
                catch (ArgumentOutOfRangeException)
                {
                    return () => DateTimeOffset.UnixEpoch;
                }
            }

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

    private const string GuardedSampleSource = """
        #nullable enable
        using System;
        using System.Text.Json;

        public static class SafeUnixTimeParsers
        {
            private const long MinMs = -62_135_596_800_000L;
            private const long MaxMs = 253_402_300_799_999L;

            public static DateTimeOffset? FromTryCatchSpecific(long epochMs)
            {
                try
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }
                catch (ArgumentOutOfRangeException)
                {
                    return null;
                }
            }

            public static DateTimeOffset? FromTryCatchArgument(long epochMs)
            {
                try
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }
                catch (ArgumentException)
                {
                    return null;
                }
            }

            public static DateTimeOffset? FromTryCatchBaseException(long epochMs)
            {
                try
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }
                catch (Exception)
                {
                    return null;
                }
            }

            public static DateTimeOffset? FromTryCatchBare(long epochMs)
            {
                try
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }
                catch
                {
                    return null;
                }
            }

            public static DateTimeOffset? FromTryCatchWhenFilter(long epochMs)
            {
                try
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }
                catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException)
                {
                    return null;
                }
            }

            public static DateTimeOffset? FromIfBinaryRange(long epochMs)
            {
                if (epochMs >= MinMs && epochMs <= MaxMs)
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }

                return null;
            }

            public static DateTimeOffset? FromIfPatternRange(long epochMs)
            {
                if (epochMs is >= MinMs and <= MaxMs)
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }

                return null;
            }

            public static DateTimeOffset? FromTernaryPatternGuard(long epochMs)
                => epochMs is < MinMs or > MaxMs
                    ? null
                    : DateTimeOffset.FromUnixTimeMilliseconds(epochMs);

            public static bool TryFromEarlyReturnBinary(long epochMs, out DateTimeOffset result)
            {
                if (epochMs < MinMs || epochMs > MaxMs)
                {
                    result = default;
                    return false;
                }

                result = DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                return true;
            }

            public static bool TryFromEarlyReturnPattern(long epochMs, out DateTimeOffset result)
            {
                if (epochMs is < MinMs or > MaxMs)
                {
                    result = default;
                    return false;
                }

                result = DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                return true;
            }

            public static DateTimeOffset? FromMultiVariableGuard(long issuedSec, long expiresSec)
            {
                var maxSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();
                if (issuedSec < 0 || expiresSec < 0 || issuedSec > maxSeconds || expiresSec > maxSeconds)
                {
                    return null;
                }

                var issued = DateTimeOffset.FromUnixTimeSeconds(issuedSec);
                var expires = DateTimeOffset.FromUnixTimeSeconds(expiresSec);
                return expires > issued ? issued : null;
            }

            public static DateTimeOffset? FromGuardedDoubleCast(double sampleUnixMs)
            {
                if (!double.IsFinite(sampleUnixMs)
                    || sampleUnixMs < DateTimeOffset.MinValue.ToUnixTimeMilliseconds()
                    || sampleUnixMs > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                {
                    return null;
                }

                return DateTimeOffset.FromUnixTimeMilliseconds((long)sampleUnixMs);
            }

            public static DateTimeOffset? FromShortCircuitJson(JsonElement element)
            {
                if (element.TryGetInt64(out var epochMs) && epochMs is >= MinMs and <= MaxMs)
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                }

                return null;
            }

            public static DateTimeOffset FromClampedValue(long epochMs)
                => DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(epochMs, MinMs, MaxMs));

            public static DateTimeOffset FromRoundTrip(DateTimeOffset value)
                => DateTimeOffset.FromUnixTimeSeconds(value.ToUnixTimeSeconds());

            public static DateTimeOffset FromRoundTripMs(DateTimeOffset value)
                => DateTimeOffset.FromUnixTimeMilliseconds(value.ToUnixTimeMilliseconds());

            public static DateTimeOffset FromNarrowTypes(byte b, sbyte sb, short s, ushort us, int i, uint ui)
            {
                _ = DateTimeOffset.FromUnixTimeMilliseconds(b);
                _ = DateTimeOffset.FromUnixTimeMilliseconds(sb);
                _ = DateTimeOffset.FromUnixTimeMilliseconds(s);
                _ = DateTimeOffset.FromUnixTimeMilliseconds(us);
                _ = DateTimeOffset.FromUnixTimeMilliseconds(i);
                return DateTimeOffset.FromUnixTimeSeconds(ui);
            }

            public static DateTimeOffset FromSafeConstants()
            {
                _ = DateTimeOffset.FromUnixTimeSeconds(0);
                _ = DateTimeOffset.FromUnixTimeSeconds(253_402_300_799L);
                return DateTimeOffset.FromUnixTimeMilliseconds(-62_135_596_800_000L);
            }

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
    public void Descriptor_ReportsExpectedMetadata()
    {
        var analyzer = new UncheckedFromUnixTimeAnalyzer();
        var rule = Assert.Single(analyzer.SupportedDiagnostics);

        Assert.Equal("HN0007", rule.Id);
        Assert.Equal("Honua.DataIntegrity", rule.Category);
        Assert.Equal(DiagnosticSeverity.Info, rule.DefaultSeverity);
        Assert.True(rule.IsEnabledByDefault);
    }

    [Fact]
    public async Task HN0007_UncheckedFromUnixTimeAnalyzer_FlagsAllUnguardedCalls()
    {
        var diagnostics = await RunAnalyzerAsync(FlaggedSampleSource);
        var hn0007 = diagnostics.Where(d => d.Id == UncheckedFromUnixTimeAnalyzer.DiagnosticId).ToArray();

        var expectedMethods = new[]
        {
            "FromRawLong",
            "FromRawSeconds",
            "FromJsonElement",
            "FromLowerBoundOnly",
            "FromDoubleCast",
            "FromConvertToInt64",
            "FromOutOfRangeConstant",
            "FromUnrelatedCatch",
            "FromFilteredCatchWithoutArgumentOutOfRange",
            "FromWideLongThresholds",
            "FromMismatchedProducerUnit",
            "FromWideClamp",
            "FromReassignedAfterGuard",
            "FromUnrelatedFilterVariable",
            "FromAnonymousMethodInsideTry",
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
        Assert.Contains(messages, m => m.Contains("FromUnixTimeMilliseconds", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("FromUnixTimeSeconds", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HN0007_UncheckedFromUnixTimeAnalyzer_IgnoresGuardedAndSafeCalls()
    {
        var diagnostics = await RunAnalyzerAsync(GuardedSampleSource);
        var hn0007 = diagnostics.Where(d => d.Id == UncheckedFromUnixTimeAnalyzer.DiagnosticId).ToArray();

        Assert.Empty(hn0007);
    }

    [Fact]
    public async Task HN0007_UncheckedFromUnixTimeAnalyzer_SkipsTestAssembliesAndTestPaths()
    {
        var testAssemblyDiagnostics = await RunAnalyzerAsync(FlaggedSampleSource, assemblyName: "Honua.Server.Tests");
        Assert.Empty(testAssemblyDiagnostics.Where(d => d.Id == UncheckedFromUnixTimeAnalyzer.DiagnosticId));

        var testPathDiagnostics = await RunAnalyzerAsync(
            FlaggedSampleSource,
            assemblyName: "Honua.CustomHelper",
            filePath: "/repo/tests/dotnet/Sample.cs");
        Assert.Empty(testPathDiagnostics.Where(d => d.Id == UncheckedFromUnixTimeAnalyzer.DiagnosticId));
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(
        string source,
        string assemblyName = "Honua.AnalyzerUnitTest",
        string filePath = "/repo/src/Sample.cs")
    {
        var tree = CSharpSyntaxTree.ParseText(source, path: filePath);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [tree],
            CommonReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        return await compilation
            .WithAnalyzers([new UncheckedFromUnixTimeAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
    }

    private static MetadataReference[] BuildCommonReferences()
    {
        var assemblies = new[]
        {
            typeof(object).Assembly,
            typeof(DateTimeOffset).Assembly,
            typeof(System.Text.Json.JsonElement).Assembly,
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
