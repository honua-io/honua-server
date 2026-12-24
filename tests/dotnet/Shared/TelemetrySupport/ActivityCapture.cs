// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using Xunit;

namespace Honua.Tests.Telemetry;

// An activity source is shared by the whole process, so only spans of the capturing test's own trace count.
public sealed class ActivityCapture : IDisposable
{
    private readonly Activity _parent = StartIndependentParent();
    private readonly ActivityListener _listener;

    public ActivityCapture(string sourceName)
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == sourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == _parent.TraceId)
                {
                    Activities.Enqueue(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public ConcurrentQueue<Activity> Activities { get; } = new();

    public Activity SingleActivity(string operationName) =>
        Assert.Single(Activities, activity => activity.OperationName == operationName);

    public static Activity StartIndependentParent() => new Activity("telemetry-test")
        .SetIdFormat(ActivityIdFormat.W3C)
        .SetParentId(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None)
        .Start();

    public void Dispose()
    {
        _listener.Dispose();
        _parent.Dispose();
    }
}
