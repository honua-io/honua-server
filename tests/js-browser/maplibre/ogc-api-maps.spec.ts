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

    await createMap(page, {
      styleUrl: await getStyleUrl(request, POINT_LAYER_ID),
      center: POINT_CENTER,
      zoom: 12,
    });

    await resetToBlankStyle(page);

    const beforePixels = await countCanvasNonBackgroundPixels(page, { r: 255, g: 255, b: 255 });
    expect(beforePixels).toBe(0);
    const mapResponsePromise = page.waitForResponse((res) =>
      res.url().includes(`/ogc/maps/collections/${POINT_LAYER_ID}/map`)
    );
    await mountOgcImageSource(page, ogcMapUrl());
    const mapResponse = await mapResponsePromise;
    assertPngBytes(mapResponse.status(), mapResponse.headers()['content-type'] ?? '', await mapResponse.body());

    const afterPixels = await countCanvasNonBackgroundPixels(page, { r: 255, g: 255, b: 255 });
    expect(afterPixels).toBeGreaterThan(0);
  });
});

async function countCanvasNonBackgroundPixels(
  page: import('@playwright/test').Page,
  bgColor: { r: number; g: number; b: number },
): Promise<number> {
  return page.evaluate((bg) => {
    const maplibreMap = (window as any).__map;
    if (!maplibreMap) {
      throw new Error('MapLibre map not initialized');
    }
    const canvas = maplibreMap.getCanvas() as HTMLCanvasElement;
    const gl = canvas.getContext('webgl2') || canvas.getContext('webgl');
    if (!gl) {
      throw new Error('MapLibre WebGL context unavailable');
    }
    if (!gl.getContextAttributes()?.preserveDrawingBuffer) {
      throw new Error('WebGL drawing buffer is not preserved');
    }
    if (canvas.width === 0 || canvas.height === 0) {
      throw new Error('MapLibre canvas has zero dimensions');
    }
    const pixels = new Uint8Array(canvas.width * canvas.height * 4);
    gl.readPixels(0, 0, canvas.width, canvas.height, gl.RGBA, gl.UNSIGNED_BYTE, pixels);
    let count = 0;
    let opaqueCount = 0;
    for (let i = 0; i < pixels.length; i += 4) {
      if (pixels[i + 3] === 0) continue;
      opaqueCount++;
      if (pixels[i] === bg.r && pixels[i + 1] === bg.g && pixels[i + 2] === bg.b) continue;
      count++;
    }
    if (opaqueCount === 0) {
      throw new Error('MapLibre WebGL drawing buffer is fully transparent');
    }
    return count;
  }, bgColor);
}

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
