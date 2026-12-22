// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Core.Queries.Filters.OData;

namespace Honua.Server.Tests.Security;

internal static class AdversarialProbeRunner
{
    internal const int FuzzIterations = 250;
    private static readonly TimeSpan MaxSingleCallDuration = TimeSpan.FromMilliseconds(500);

    internal readonly record struct ProbeCase
    {
        public required string Label { get; init; }
        public required string Input { get; init; }
        public required Action Act { get; init; }
        public required Func<Exception, bool> IsExpected { get; init; }
        public bool RequireThrow { get; init; }
    }

    internal readonly record struct AsyncProbeCase
    {
        public required string Label { get; init; }
        public required string Input { get; init; }
        public required Func<Task> Act { get; init; }
        public required Func<Exception, bool> IsExpected { get; init; }
        public bool RequireThrow { get; init; }
    }

    internal readonly record struct NonFiniteCase
    {
        public required string Label { get; init; }
        public required string Input { get; init; }
        public required Func<FilterExpression> Parse { get; init; }
    }

    internal static void RunProbe(ProbeCase probe, List<string> findings)
    {
        var sw = Stopwatch.StartNew();
        var threw = false;
        try
        {
            probe.Act();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            threw = true;
            if (!probe.IsExpected(ex))
            {
                findings.Add($"[{probe.Label}] Unexpected {ex.GetType().Name}: {ex.Message} | input={Clip(probe.Input)}");
            }
        }
        finally
        {
            sw.Stop();
            if (probe.RequireThrow && !threw)
            {
                findings.Add($"[{probe.Label}] ACCEPTED invalid input without throwing | input={Clip(probe.Input)}");
            }

            if (sw.Elapsed > MaxSingleCallDuration)
            {
                findings.Add($"[{probe.Label}] Slow ({sw.ElapsedMilliseconds}ms) | input={Clip(probe.Input)}");
            }
        }
    }

    internal static async Task RunAsyncProbe(AsyncProbeCase probe, List<string> findings)
    {
        var sw = Stopwatch.StartNew();
        var threw = false;
        try
        {
            await probe.Act();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            threw = true;
            if (!probe.IsExpected(ex))
            {
                findings.Add($"[{probe.Label}] Unexpected {ex.GetType().Name}: {ex.Message} | input={Clip(probe.Input)}");
            }
        }
        finally
        {
            sw.Stop();
            if (probe.RequireThrow && !threw)
            {
                findings.Add($"[{probe.Label}] ACCEPTED invalid input without throwing | input={Clip(probe.Input)}");
            }

            if (sw.Elapsed > MaxSingleCallDuration)
            {
                findings.Add($"[{probe.Label}] Slow ({sw.ElapsedMilliseconds}ms) | input={Clip(probe.Input)}");
            }
        }
    }

    internal static void CheckRejectsNonFinite(NonFiniteCase probe, List<string> findings)
    {
        try
        {
            if (HasNonFiniteNumber(probe.Parse()))
            {
                findings.Add($"[{probe.Label}] ACCEPTED non-finite literal | input={Clip(probe.Input)}");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or Fes20ParseException or ODataFilterParseException)
        {
            // Expected rejection.
        }
        catch (Exception ex)
        {
            findings.Add($"[{probe.Label}] Unexpected {ex.GetType().Name}: {ex.Message} | input={Clip(probe.Input)}");
        }
    }

    private static bool HasNonFiniteNumber(FilterExpression expr)
    {
        var stack = new Stack<FilterExpression>();
        stack.Push(expr);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is Literal { Type: LiteralType.Number, Value: double d } && !double.IsFinite(d))
            {
                return true;
            }

            foreach (var child in FilterExpressionNormalizer.EnumerateChildren(current))
            {
                stack.Push(child);
            }
        }

        return false;
    }

    private static string Clip(string text)
        => text.Length <= 100 ? text.Replace("\0", "\\0") : text[..100].Replace("\0", "\\0") + "...";
}
