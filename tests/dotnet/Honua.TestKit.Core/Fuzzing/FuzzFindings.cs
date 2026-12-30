// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;

namespace Honua.TestKit.Fuzzing;

// A parser under test and the exceptions it may use to refuse an input.
public sealed record FuzzTarget(string Name, params Type[] Refusals);

// Collects the inputs that a parser handled wrongly. A target that accepted no input at all is a
// finding too, because its checks past the first refusal then never ran.
public sealed class FuzzFindings
{
    private const int MaxRecorded = 20;
    private const int MaxSampleLength = 120;
    private readonly Dictionary<string, string> _items = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _acceptedByTarget = new(StringComparer.Ordinal);
    private int _iteration;

    // Runs one probe for each iteration number.
    public void Repeat(int iterations, Action<int> probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        for (_iteration = 0; _iteration < iterations; _iteration++)
        {
            probe(_iteration);
        }
    }

    // Runs one asynchronous probe for each iteration number.
    public async Task RepeatAsync(int iterations, Func<int, Task> probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        for (_iteration = 0; _iteration < iterations; _iteration++)
        {
            await probe(_iteration);
        }
    }

    // Parses an input; parse returns whether the parser accepted it.
    public void Check(FuzzTarget target, string input, Func<bool> parse)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(parse);
        try
        {
            RecordOutcome(target, parse());
        }
        catch (Exception ex)
        {
            RecordFailure(target, input, ex);
        }
    }

    // Parses an input asynchronously; parse returns whether the parser accepted it.
    public async Task CheckAsync(FuzzTarget target, string input, Func<Task<bool>> parse)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(parse);
        try
        {
            RecordOutcome(target, await parse());
        }
        catch (Exception ex)
        {
            RecordFailure(target, input, ex);
        }
    }

    // Records a wrong result.
    public void Record(string label, string detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        if (_items.Count < MaxRecorded)
        {
            var sample = detail.Length <= MaxSampleLength ? detail : detail[..MaxSampleLength];
            _items.TryAdd(label, $"iteration {_iteration}: {sample}");
        }
    }

    // Asserts that no input was handled wrongly and that every target accepted at least one.
    public void AssertEmpty()
    {
        _items.Should().BeEmpty(string.Join("\n", _items.Select(item => $"{item.Key}: {item.Value}")));
        _acceptedByTarget.Where(target => !target.Value).Select(target => target.Key)
            .Should().BeEmpty("a target that accepts no input is not tested past its first refusal");
    }

    // Finds a programming error hidden inside an exception that refuses an input.
    public static Exception? FindHiddenBug(Exception refusal)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        for (var current = refusal.InnerException; current is not null; current = current.InnerException)
        {
            if (current is NullReferenceException or IndexOutOfRangeException or InvalidCastException
                or DivideByZeroException or KeyNotFoundException or ArgumentOutOfRangeException)
            {
                return current;
            }
        }

        return null;
    }

    private void RecordOutcome(FuzzTarget target, bool accepted)
        => _acceptedByTarget[target.Name] = accepted || _acceptedByTarget.GetValueOrDefault(target.Name);

    private void RecordFailure(FuzzTarget target, string input, Exception exception)
    {
        RecordOutcome(target, accepted: false);
        var bug = Array.Exists(target.Refusals, refusal => refusal.IsInstanceOfType(exception))
            ? FindHiddenBug(exception)
            : exception;
        if (bug is not null)
        {
            Record($"{target.Name}:{bug.GetType().Name}:{bug.TargetSite?.Name}", $"{bug.Message} | {input}");
        }
    }
}
