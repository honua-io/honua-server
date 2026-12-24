// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Scene.Generation;

// The sRGB transfer function between authored or displayed colors and the linear light glTF stores, on 0 to 1.
internal static class SrgbTransfer
{
    public static double ToLinear(double encoded)
        => encoded <= 0.04045 ? encoded / 12.92 : Math.Pow((encoded + 0.055) / 1.055, 2.4);

    // Black and white stay exact; the nonlinear branch would introduce a rounding error at white.
    public static double FromLinear(double linear) => linear is 0 or 1 ? linear
        : linear <= 0.0031308 ? linear * 12.92 : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;
}
