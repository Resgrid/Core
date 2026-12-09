let webGl2Supported: boolean | undefined;

/**
 * Whether this browser can create a WebGL2 context. maplibre-gl 6 and mapbox-gl 3 both need one: without it their Map
 * constructor throws ("WebGL2 is required to display this map..."). WebGL2 is missing on old or blocklisted GPUs and
 * drivers, with the browser's hardware acceleration turned off, and in some remote-desktop and virtual-machine
 * sessions, which dispatch consoles often are, so every GL map asks here first and draws the Leaflet raster map
 * instead. Probed once per page; the probe's context is released straight away so it does not count against the
 * browser's limit on live WebGL contexts.
 */
export function supportsWebGl2(): boolean {
  webGl2Supported ??= probeWebGl2();
  return webGl2Supported;
}

function probeWebGl2(): boolean {
  if (typeof document === 'undefined') {
    return false;
  }

  try {
    const gl = document.createElement('canvas').getContext('webgl2');
    if (!gl) {
      return false;
    }

    gl.getExtension('WEBGL_lose_context')?.loseContext();
    return true;
  } catch {
    return false;
  }
}

/** The message shown when a map can only be drawn with WebGL2 and there is no raster map to fall back to. */
export const WEBGL2_UNAVAILABLE_MESSAGE =
  'This map needs WebGL2, which this browser is not providing. Turning on hardware acceleration in the browser settings or updating the graphics driver usually fixes this.';
