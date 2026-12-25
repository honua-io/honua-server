// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;

namespace Honua.Db.Postgres.Tests.Features.Import;

// Calls back with the text of each database command that the code awaited by its creator finishes. The callback runs
// before that code continues.
internal sealed class DatabaseCommandObserver : IDisposable
{
    private readonly AsyncLocal<bool> _isObserved = new();
    private readonly ActivityListener _listener;

    public DatabaseCommandObserver(Action<string> afterCommand)
    {
        _isObserved.Value = true;
        _listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "Npgsql",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (_isObserved.Value && activity.GetTagItem("db.query.text") is string text)
                {
                    afterCommand(text);
                }
            }
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose() => _listener.Dispose();
}
