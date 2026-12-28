// CesiumJS loads the seeded 3D Tiles scene directly from /scenes/{sceneId}/tileset.json.
// The surface is experimental, so this spec carries no frozen certification ids.

import { expect, test, type Page } from '@playwright/test';
import { createViewer } from './support/cesium-harness.js';

const SCENE_ID = 'cert-browser-polygons';
const TILESET_LOAD_TIMEOUT_MS = 30_000;

interface DirectTilesetSummary {
  assetVersion: string | null;
  allLoaded: boolean;
  tileFailures: string[];
  tilesWithContent: number;
}

function createBlankSceneViewer(page: Page): Promise<void> {
  return page.evaluate(() => {
    const Cesium = (window as any).Cesium;
    const viewer = new Cesium.Viewer('cesiumContainer', {
      baseLayer: false,
      baseLayerPicker: false,
      timeline: false,
      animation: false,
      geocoder: false,
      homeButton: false,
      sceneModePicker: false,
      navigationHelpButton: false,
      fullscreenButton: false,
      infoBox: false,
      selectionIndicator: false,
      contextOptions: { webgl: { preserveDrawingBuffer: true } },
    });
    const scene = viewer.scene;
    scene.backgroundColor = Cesium.Color.BLACK;
    for (const decoration of [scene.skyBox, scene.skyAtmosphere, scene.sun, scene.moon]) {
      if (decoration) decoration.show = false;
    }
    scene.globe.show = false;
    (window as any).__cesiumViewer = viewer;
  });
}

function loadDirectTileset(page: Page, tilesetUrl: string): Promise<DirectTilesetSummary> {
  return page.evaluate(async ({ url, timeoutMs }) => {
    const Cesium = (window as any).Cesium;
    const viewer = (window as any).__cesiumViewer;
    const doc = await Cesium.Resource.fetchJson({ url });
    const tileset = await Cesium.Cesium3DTileset.fromUrl(url);
    const tileFailures: string[] = [];
    tileset.tileFailed.addEventListener((error: { url?: string; message?: string }) => {
      tileFailures.push(`${error.url ?? 'unknown tile'}: ${error.message ?? 'load failed'}`);
    });
    const allLoaded = new Promise<boolean>((resolve) => {
      const timer = setTimeout(() => resolve(false), timeoutMs);
      tileset.allTilesLoaded.addEventListener(() => {
        clearTimeout(timer);
        resolve(true);
      });
    });
    viewer.scene.primitives.add(tileset);
    await viewer.zoomTo(tileset);
    return {
      assetVersion: doc?.asset?.version ?? null,
      allLoaded: await allLoaded,
      tileFailures,
      tilesWithContent: tileset.statistics.numberOfTilesWithContentReady as number,
    };
  }, { url: tilesetUrl, timeoutMs: TILESET_LOAD_TIMEOUT_MS });
}

test.describe('Cesium 3D Tiles direct scene serving', () => {
  test('Cesium3DTileset loads and renders /scenes/cert-browser-polygons/tileset.json directly', async ({ page }) => {
    const viewer = await createViewer(page);
    await createBlankSceneViewer(page);
    const tilesetUrl = `${viewer.proxyOrigin}/scenes/${SCENE_ID}/tileset.json`;
    const summary = await loadDirectTileset(page, tilesetUrl);
    expect(summary.assetVersion, '3D Tiles asset version').toMatch(/^1\.\d+/);
    expect(summary.allLoaded, 'every visible tile loaded').toBe(true);
    expect(summary.tileFailures, 'no tile failed to load').toEqual([]);
    expect(summary.tilesWithContent, 'tiles with ready content').toBeGreaterThan(0);
    expect(await viewer.countNonBackgroundPixels({ r: 0, g: 0, b: 0 }), 'tileset rendered pixels').toBeGreaterThan(0);
  });
});
