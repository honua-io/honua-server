// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.IO;

namespace Honua.Core.Geometries;

internal static class WktGeometryReader
{
    // The library's tokenizer fails with an index error on a character outside Latin-1, so that text
    // is refused here in the same way as any other text that is not WKT.
    public static NetTopologySuite.Geometries.Geometry? ReadGeometry(this WKTReader reader, string wkt)
    {
        try
        {
            return reader.Read(wkt);
        }
        catch (IndexOutOfRangeException ex)
        {
            throw new ParseException("The text has a character that WKT does not allow.", ex);
        }
    }
}
