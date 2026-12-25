#!/usr/bin/env python3
# Copyright (c) Honua Geo Inc. All rights reserved.
# Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
"""Generate the colour tables of the raster colormap catalogue.

Each table is 256 RGBA entries (1024 bytes). Reversed variants (`<name>_r`) are derived by the server.
Usage: python generate-colormaps.py <output-directory>
The server embeds src/Honua.Core/Core/Features/Raster/Rendering/Colormaps/*.bin.
Requires matplotlib 3.11.2, cmocean 4.0.3 and numpy.
Only add a table whose licence permits redistribution, and record it in THIRD-PARTY-NOTICES.md.
"""

import sys
from pathlib import Path

import cmocean
import matplotlib
import numpy

ENTRIES = 256
MATPLOTLIB_NAMES = """
Accent afmhot autumn binary Blues bone BrBG brg BuGn BuPu bwr cividis CMRmap cool coolwarm copper cubehelix Dark2
flag gist_earth gist_gray gist_heat gist_ncar gist_rainbow gist_stern gist_yarg GnBu gnuplot gnuplot2 gray Greens
Greys hot hsv inferno jet magma nipy_spectral ocean Oranges OrRd Paired Pastel1 Pastel2 pink PiYG plasma PRGn prism
PuBu PuBuGn PuOr PuRd Purples rainbow RdBu RdGy RdPu RdYlBu RdYlGn Reds seismic Set1 Set2 Set3 Spectral spring summer
tab10 tab20 tab20b tab20c terrain turbo twilight twilight_shifted viridis winter Wistia YlGn YlGnBu YlOrBr YlOrRd
""".split()
CMOCEAN_NAMES = """
algae amp balance curl deep delta dense diff haline ice matter oxy phase rain solar speed tarn tempo thermal topo turbid
""".split()


def sample(colormap):
    return colormap(numpy.linspace(0, 1, ENTRIES), bytes=True).astype("uint8")


def main():
    output = Path(sys.argv[1])
    output.mkdir(parents=True, exist_ok=True)
    tables = {name.lower(): sample(matplotlib.colormaps[name]) for name in MATPLOTLIB_NAMES}
    tables |= {name: sample(getattr(cmocean.cm, name)) for name in CMOCEAN_NAMES}
    for name, table in tables.items():
        (output / f"{name}.bin").write_bytes(table.tobytes())
    print(f"{len(tables)} tables from matplotlib {matplotlib.__version__} and cmocean {cmocean.__version__}")


if __name__ == "__main__":
    main()
