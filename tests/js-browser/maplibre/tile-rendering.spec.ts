// MVT tile decode and render pipeline — proves tiles are fetched and canvas
// is not blank after rendering.
// CERT mapping: JS-EXT-01 (PBF/MVT decode), JS-EXT-02 (tile load pipeline).

import { test, expect } from '@playwright/test';
import { createMap } from './support/map-harness.js';
import { getStyleUrl } from './support/style-discovery.js';
import { POINT_LAYER_ID, POINT_CENTER } from './support/constants.js';

test.describe('Tile Rendering', () => {
  test('[JS-EXT-01][JS-EXT-02] MVT tiles are fetched and decoded successfully', async ({ page, request }) => {
    const tileRequests: { url: string; status: number; contentType: string }[] = [];

    // Intercept tile requests to verify they complete with correct content-type. Advertised tile URLs carry a
    // generation query, so match the path rather than the whole URL.
    await page.route((url) => url.pathname.includes('/tiles/') && url.pathname.endsWith('.mvt'), async (route) => {
      const response = await route.fetch();
      tileRequests.push({
        url: route.request().url(),
        status: response.status(),
        contentType: response.headers()['content-type'] ?? '',
      });
      await route.fulfill({ response });
    });

    const styleUrl = await getStyleUrl(request, POINT_LAYER_ID);
    await createMap(page, {
      styleUrl,
      center: POINT_CENTER,
      zoom: 14,
    });

    // Tiles may be 204 when a requested coordinate falls outside the data
    // extent. Require at least one 200 response to prove decode/render.
    expect(tileRequests.length).toBeGreaterThan(0);
    let okCount = 0;
    for (const req of tileRequests) {
      expect([200, 204]).toContain(req.status);
      if (req.status === 200) {
        okCount++;
        expect(
          req.contentType.includes('application/vnd.mapbox-vector-tile') ||
          req.contentType.includes('application/x-protobuf'),
        ).toBe(true);
      }
    }
    expect(okCount).toBeGreaterThan(0);
  });

  test('[JS-EXT-01] canvas is not blank after tile render', async ({ page, request }) => {
    const styleUrl = await getStyleUrl(request, POINT_LAYER_ID);
    const map = await createMap(page, {
      styleUrl,
      center: POINT_CENTER,
      zoom: 14,
    });

    // The canvas should have non-background pixels (features rendered).
    const pixelCount = await map.countNonBackgroundPixels();
    expect(pixelCount).toBeGreaterThan(0);
  });
});
