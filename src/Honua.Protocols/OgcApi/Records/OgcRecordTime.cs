// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Xml;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Api.Records.Models;

namespace Honua.Protocols.Ogc.Api.Records;

// A record's time is the span its data covers, the same temporal extent the ISO and DCAT encodings carry,
// so the datetime filter selects datasets by the period they describe rather than by when they were published.
internal static class OgcRecordTime
{
    private const string OpenBound = "..";

    public static OgcRecordTemporal? ToRecordTime(MetadataV2TimeRange? span)
        => IsKnown(span)
            ? new OgcRecordTemporal { Interval = ImmutableArray.Create(Format(span!.Start), Format(span.End)) }
            : null;

    // A service covers the union of its datasets' spans. A dataset with no known span leaves the service's time
    // unknown, and one with an open bound leaves that bound open.
    public static MetadataV2TimeRange? Union(IEnumerable<MetadataV2TimeRange?> spans)
    {
        var all = spans.ToArray();
        if (all.Length == 0 || !all.All(IsKnown))
        {
            return null;
        }

        var known = all.Select(span => span!).ToArray();

        return new MetadataV2TimeRange
        {
            Start = known.All(span => span.Start is not null) ? known.Min(span => span.Start) : null,
            End = known.All(span => span.End is not null) ? known.Max(span => span.End) : null,
        };
    }

    public static bool IsKnown(MetadataV2TimeRange? span) => span is { Start: not null } or { End: not null };

    private static string Format(DateTimeOffset? instant)
        => instant is { } value ? XmlConvert.ToString(value.UtcDateTime, XmlDateTimeSerializationMode.Utc) : OpenBound;
}
