// CesiumJS exercises Honua's I3S SceneServer facade against the seeded polygon scene.
// The surface is experimental, so this spec carries no frozen certification ids.

import { expect, test, type Page } from '@playwright/test';
import { createViewer } from './support/cesium-harness.js';

const SCENE_ID = 'cert-browser-polygons';

interface I3sDescriptorProbe {
  serviceLayerCount: number;
  layerId: number | null;
  layerType: string | null;
  hasSpatialReference: boolean;
  providerLayerCount: number;
}

function probeI3sSceneServer(page: Page, serviceUrl: string): Promise<I3sDescriptorProbe> {
  return page.evaluate(async ({ url }) => {
    const Cesium = (window as any).Cesium;
    const serviceDoc = await Cesium.Resource.fetchJson({ url, queryParameters: { f: 'json' } });
    const layerDoc = await Cesium.Resource.fetchJson({
      url: `${url}/layers/0`,
      queryParameters: { f: 'json' },
    });
    const provider = await Cesium.I3SDataProvider.fromUrl(url, { show: true });
    return {
      serviceLayerCount: Array.isArray(serviceDoc?.layers) ? serviceDoc.layers.length : 0,
      layerId: typeof layerDoc?.id === 'number' ? layerDoc.id : null,
      layerType: typeof layerDoc?.layerType === 'string' ? layerDoc.layerType : null,
      hasSpatialReference: Boolean(layerDoc?.spatialReference?.wkid || layerDoc?.spatialReference?.latestWkid),
      providerLayerCount: Array.isArray(provider?.layers) ? provider.layers.length : 0,
    };
  }, { url: serviceUrl });
}

test.describe('Cesium I3S SceneServer interop', () => {
  test('Cesium I3SDataProvider reads SceneServer descriptors and layer 0 for cert-browser-polygons', async ({ page }) => {
    const viewer = await createViewer(page);
    const serviceUrl = `${viewer.proxyOrigin}/rest/services/${SCENE_ID}/SceneServer`;
    const probe = await probeI3sSceneServer(page, serviceUrl);
    expect(probe.serviceLayerCount, 'SceneServer advertises at least one layer').toBeGreaterThan(0);
    expect(probe.layerId, 'primary I3S layer id').toBe(0);
    expect(probe.layerType, 'I3S layerType is declared').toBeTruthy();
    expect(probe.hasSpatialReference, 'I3S layer advertises spatialReference').toBe(true);
    expect(probe.providerLayerCount, 'Cesium I3SDataProvider parsed layer descriptors').toBeGreaterThan(0);
  });
});
