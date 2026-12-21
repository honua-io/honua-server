// CesiumJS follows an OGC API - 3D GeoVolumes collection to its 3D Tiles tileset.
// The surface is experimental, so this spec carries no certification ids and
// adds nothing to the certification evidence.

import { expect, test } from '@playwright/test';
import { createViewer } from './support/cesium-harness.js';

// Published by docker/client-compat/seed/publish-scene.py from the seeded polygon layer.
const SCENE_ID = 'cert-browser-polygons';
const GEOVOLUMES_ACCESS_RELATION = 'https://www.opengis.net/def/rel/ogc/1.0/3d-geovolumes';

test.describe('Cesium OGC API - 3D GeoVolumes', () => {
  test('Cesium3DTileset loads the tileset linked from a 3D GeoVolumes collection', async ({ page }) => {
    const viewer = await createViewer(page);
    const loaded = await page.evaluate(async ({ proxyOrigin, sceneId, accessRelation }) => {
      const Cesium = (window as any).Cesium;
      const collection = await Cesium.Resource.fetchJson({
        url: `${proxyOrigin}/ogc/geovolumes/collections/${encodeURIComponent(sceneId)}`,
        queryParameters: { f: 'json' },
      });
      const threeDTiles = collection.links.find(
        (link: { rel: string; type?: string }) => link.rel === accessRelation && link.type === 'application/json',
      );
      if (!threeDTiles) {
        return { bbox: collection.extent.spatial.bbox[0], tilesetUrl: null, rendered: false };
      }

      const cesiumViewer = new Cesium.Viewer('cesiumContainer', {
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
      });
      const tileset = await Cesium.Cesium3DTileset.fromUrl(threeDTiles.href);
      cesiumViewer.scene.primitives.add(tileset);
      await cesiumViewer.zoomTo(tileset);
      const rendered = await new Promise<boolean>((resolve) => {
        const timeout = setTimeout(() => resolve(false), 30_000);
        tileset.allTilesLoaded.addEventListener(() => {
          clearTimeout(timeout);
          resolve(true);
        });
      });

      return {
        bbox: collection.extent.spatial.bbox[0],
        tilesetUrl: threeDTiles.href,
        rendered,
      };
    }, { proxyOrigin: viewer.proxyOrigin, sceneId: SCENE_ID, accessRelation: GEOVOLUMES_ACCESS_RELATION });

    expect(loaded.bbox, 'a GeoVolume extent is three-dimensional').toHaveLength(6);
    expect(loaded.tilesetUrl, '3D Tiles access link').toContain(`/scenes/${SCENE_ID}/tileset.json`);
    expect(loaded.rendered, 'every visible tile of the linked tileset loaded').toBe(true);
  });
});
