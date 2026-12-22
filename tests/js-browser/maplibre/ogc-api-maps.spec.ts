// OGC API Maps image source compatibility for MapLibre GL JS.

import { test, expect } from '@playwright/test';
import { createMap } from './support/map-harness.js';
import { getStyleUrl } from './support/style-discovery.js';
import { BASE_URL, POINT_CENTER, POINT_LAYER_ID } from './support/constants.js';

const MAP_BBOX = '-122.44,37.76,-122.40,37.79';
const IMAGE_COORDINATES: [number, number][] = [
  [-122.44, 37.79],
  [-122.40, 37.79],
  [-122.40, 37.76],
  [-122.44, 37.76],
];

function ogcMapUrl(): string {
  const params = new URLSearchParams({
    bbox: MAP_BBOX,
    width: '256',
    height: '256',
    f: 'png',
  });
  return `${BASE_URL}/ogc/maps/collections/${POINT_LAYER_ID}/map?${params}`;
}

test.describe('OGC API Maps Image Source', () => {
  test('collection map endpoint returns image bytes', async ({ request }) => {
    const response = await request.get(ogcMapUrl());
    expect(response.status()).toBe(200);
    expect(response.headers()['content-type'] ?? '').toContain('image/png');
    const body = await response.body();
    expect([...body.subarray(0, 8)]).toEqual([137, 80, 78, 71, 13, 10, 26, 10]);
  });

  test('MapLibre can mount /ogc/maps output as an image source', async ({ page, request }) => {
    const response = await request.get(ogcMapUrl());
    expect(response.status()).toBe(200);

    const map = await createMap(page, {
      styleUrl: await getStyleUrl(request, POINT_LAYER_ID),
      center: POINT_CENTER,
      zoom: 12,
    });

    const beforePixels = await map.countNonBackgroundPixels();
    const mapResponsePromise = page.waitForResponse((res) =>
      res.url().includes(`/ogc/maps/collections/${POINT_LAYER_ID}/map`)
    );
    await page.evaluate(
      ({ coordinates, url }) =>
        new Promise<void>((resolve, reject) => {
          const maplibreMap = (window as any).__map;
          if (!maplibreMap) {
            reject(new Error('MapLibre map not initialized'));
            return;
          }

          const timeoutId = setTimeout(() => reject(new Error('OGC API Maps image source idle timeout')), 15_000);
          maplibreMap.once('idle', () => {
            clearTimeout(timeoutId);
            if (!maplibreMap.isSourceLoaded('ogc-api-map')) {
              reject(new Error('OGC API Maps image source did not finish loading'));
              return;
            }
            resolve();
          });
          maplibreMap.addSource('ogc-api-map', {
            type: 'image',
            url,
            coordinates,
          });
          maplibreMap.addLayer({
            id: 'ogc-api-map',
            type: 'raster',
            source: 'ogc-api-map',
          });
        }),
      { coordinates: IMAGE_COORDINATES, url: ogcMapUrl() },
    );

    const mapResponse = await mapResponsePromise;
    expect(mapResponse.status()).toBe(200);
    expect(mapResponse.headers()['content-type'] ?? '').toContain('image/png');
    const mapBody = await mapResponse.body();
    expect([...mapBody.subarray(0, 8)]).toEqual([137, 80, 78, 71, 13, 10, 26, 10]);

    const afterPixels = await map.countNonBackgroundPixels();
    expect(afterPixels).toBeGreaterThan(0);
    expect(afterPixels).toBeGreaterThanOrEqual(beforePixels);
  });
});
