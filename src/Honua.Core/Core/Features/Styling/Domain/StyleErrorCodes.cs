// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Styling.Domain;

// These codes are part of the public style contract and must not be renamed.
public static class StyleErrorCodes
{
    public const string RendererTypeUnsupported = "RENDERER_TYPE_UNSUPPORTED";

    public const string SymbolTypeUnsupported = "SYMBOL_TYPE_UNSUPPORTED";

    public const string PictureMarkerPartial = "PICTURE_MARKER_PARTIAL";

    public const string PictureMarkerServerFallback = "PICTURE_MARKER_SERVER_FALLBACK";

    public const string RendererPayloadIncomplete = "RENDERER_PAYLOAD_INCOMPLETE";

    public const string DrawingInfoDowngraded = "DRAWING_INFO_DOWNGRADED";
}
