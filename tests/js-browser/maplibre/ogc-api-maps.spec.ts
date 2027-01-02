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

const PNG_MAGIC = [137, 80, 78, 71, 13, 10, 26, 10];

function assertPngBytes(status: number, contentType: string, body: Buffer): void {
  expect(status).toBe(200);
  expect(contentType).toContain('image/png');
  expect([...body.subarray(0, 8)]).toEqual(PNG_MAGIC);
}

test.describe('OGC API Maps Image Source', () => {
  test('collection map endpoint returns image bytes', async ({ request }) => {
    const response = await request.get(ogcMapUrl());
    assertPngBytes(response.status(), response.headers()['content-type'] ?? '', await response.body());
  });

  test('MapLibre can mount /ogc/maps output as an image source', async ({ page, request }) => {
    const response = await request.get(ogcMapUrl());
    expect(response.status()).toBe(200);

    const map = await createMap(page, {
      styleUrl: await getStyleUrl(request, POINT_LAYER_ID),
      center: POINT_CENTER,
      zoom: 12,
    });

    await resetToBlankStyle(page);

    const beforePixels = await map.countNonBackgroundPixels({ r: 255, g: 255, b: 255 });
    expect(beforePixels).toBe(0);
    const mapResponsePromise = page.waitForResponse((res) =>
      res.url().includes(`/ogc/maps/collections/${POINT_LAYER_ID}/map`)
    );
    await mountOgcImageSource(page, ogcMapUrl());
    const mapResponse = await mapResponsePromise;
    assertPngBytes(mapResponse.status(), mapResponse.headers()['content-type'] ?? '', await mapResponse.body());

    const afterPixels = await map.countNonBackgroundPixels({ r: 255, g: 255, b: 255 });
    expect(afterPixels).toBeGreaterThan(0);
  });
});

async function resetToBlankStyle(page: import('@playwright/test').Page): Promise<void> {
  await page.evaluate(
    () =>
      new Promise<void>((resolve, reject) => {
        const maplibreMap = (window as any).__map;
        if (!maplibreMap) {
          reject(new Error('MapLibre map not initialized'));
          return;
        }
        const timeoutId = setTimeout(() => reject(new Error('Blank style idle timeout')), 15_000);
        maplibreMap.once('idle', () => {
          clearTimeout(timeoutId);
          resolve();
        });
        maplibreMap.setStyle({
          version: 8,
          sources: {},
          layers: [{ id: 'bg', type: 'background', paint: { 'background-color': '#ffffff' } }],
        });
      }),
  );
}

async function mountOgcImageSource(page: import('@playwright/test').Page, url: string): Promise<void> {
  await page.evaluate(
    ({ coordinates, imageUrl }) =>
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
        maplibreMap.addSource('ogc-api-map', { type: 'image', url: imageUrl, coordinates });
        maplibreMap.addLayer({ id: 'ogc-api-map', type: 'raster', source: 'ogc-api-map' });
      }),
    { coordinates: IMAGE_COORDINATES, imageUrl: url },
  );
}
