// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Migration.Domain;

// Why one coverage of a coverage import failed: the source service, the data it sent, or this server.
public static class CoverageImportFailureKinds
{
    public const string SourceUnavailable = "source_unavailable";
    public const string SourceTimedOut = "source_timed_out";
    public const string UnimportableData = "unimportable_data";
    public const string ServerFault = "server_fault";
}
