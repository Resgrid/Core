import { useEffect, useRef, useState } from 'react';
import { screenText } from '../../runtime/screenText';
import {
  getFeaturePopupHtml,
  getLayerDefaultColor,
  getMarkerIconUrl,
  hasUploadedMarkerIcon,
  getPoiIconClass,
  getPoiMarkerShapePath,
  isPoiMarker,
  selectFitPositions,
  type CustomMapOverlay,
  type MapMarkerInfo,
  type MapRendererProps,
  type ResolvedMapConfig,
} from './mapTypes';

type MapboxGl = typeof import('mapbox-gl')['default'];
type MapboxMap = import('mapbox-gl').Map;
type MapboxMarker = import('mapbox-gl').Marker;

interface MarkerState {
  marker: MapboxMarker;
  latitude: number;
  longitude: number;
  title: string;
  imagePath: string;
  iconUrl: string;
  poiImage: string;
  markerShape: string;
  color: string;
  markerType: MapMarkerInfo['Type'];
  infoWindowContent: string;
  hideLabels: boolean;
  /** POIs are reference points: they do not drive the camera fit while operational markers exist. */
  isPoi: boolean;
}

function createMarkerElement(markerInfo: MapMarkerInfo, hideLabels: boolean): HTMLDivElement {
  const wrapper = document.createElement('div');
  wrapper.className = 'rg-map__marker';
  wrapper.title = hideLabels ? '' : markerInfo.Title;

  if (Number(markerInfo.Type) === 5) {
    const dot = document.createElement('span');
    dot.className = 'rg-map__hydrant-dot';
    dot.style.backgroundColor = markerInfo.Color || '#999999';
    wrapper.appendChild(dot);
  } else if (isPoiMarker(markerInfo) && !hasUploadedMarkerIcon(markerInfo)) {
    wrapper.classList.add('rg-map__marker--poi');
    wrapper.style.setProperty('--rg-map-poi-color', markerInfo.Color || '#2563eb');

    const markerShape = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    markerShape.setAttribute('viewBox', '-24 -48 48 48');
    markerShape.setAttribute('class', 'rg-map__poi-marker-shape');

    const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
    path.setAttribute('d', getPoiMarkerShapePath(markerInfo.Marker));
    markerShape.appendChild(path);

    const icon = document.createElement('span');
    icon.className = `map-icon ${getPoiIconClass(markerInfo)} rg-map__poi-marker-icon`;
    icon.setAttribute('aria-hidden', 'true');

    wrapper.appendChild(markerShape);
    wrapper.appendChild(icon);
  } else {
    const icon = document.createElement('img');
    icon.className = 'rg-map__marker-icon';
    icon.src = getMarkerIconUrl(markerInfo);
    icon.alt = '';
    wrapper.appendChild(icon);
  }

  if (!hideLabels && markerInfo.Title) {
    const label = document.createElement('div');
    label.className = 'rg-map__marker-label';
    label.textContent = markerInfo.Title;
    wrapper.appendChild(label);
  }

  return wrapper;
}

function fitMapToMarkers(
  map: MapboxMap,
  mapboxgl: MapboxGl,
  markers: Map<string, MarkerState>,
  mapData: MapRendererProps['mapData'],
  maxZoom = 16,
) {
  if (!mapData) {
    return;
  }

  if (markers.size > 0) {
    const bounds = new mapboxgl.LngLatBounds();

    selectFitPositions(markers.values()).forEach(({ latitude, longitude }) => bounds.extend([longitude, latitude]));

    if (!bounds.isEmpty()) {
      map.fitBounds(bounds, {
        padding: 24,
        maxZoom,
      });
      return;
    }
  }

  map.easeTo({
    center: [mapData.CenterLon, mapData.CenterLat],
    zoom: mapData.ZoomLevel,
    duration: 0,
  });
}

function clearLayerArtifacts(map: MapboxMap, layerIds: string[], sourceIds: string[]) {
  for (const layerId of layerIds) {
    if (map.getLayer(layerId)) {
      map.removeLayer(layerId);
    }
  }

  for (const sourceId of sourceIds) {
    if (map.getSource(sourceId)) {
      map.removeSource(sourceId);
    }
  }
}

function addGeoJsonLayer(map: MapboxMap, layerId: string, layer: MapRendererProps['layers'][number]) {
  const sourceId = `rg-layer-source-${layerId}`;
  const fillLayerId = `rg-layer-fill-${layerId}`;
  const lineLayerId = `rg-layer-line-${layerId}`;
  const pointLayerId = `rg-layer-point-${layerId}`;
  const layerColor = getLayerDefaultColor(layer);
  // Shapes imported from a file keep their own colors; drawn shapes (and anything not a color) use the layer's.
  const color = ['to-color', ['get', 'color'], layerColor] as unknown as string;

  map.addSource(sourceId, {
    type: 'geojson',
    data: layer.featureCollection,
  });

  map.addLayer({
    id: fillLayerId,
    type: 'fill',
    source: sourceId,
    filter: ['==', '$type', 'Polygon'],
    paint: {
      'fill-color': color,
      'fill-opacity': 0.12,
    },
  });

  map.addLayer({
    id: lineLayerId,
    type: 'line',
    source: sourceId,
    paint: {
      'line-color': color,
      'line-width': 2,
      'line-opacity': 0.8,
    },
  });

  map.addLayer({
    id: pointLayerId,
    type: 'circle',
    source: sourceId,
    filter: ['==', '$type', 'Point'],
    paint: {
      'circle-radius': 6,
      'circle-color': color,
      'circle-opacity': 0.45,
      'circle-stroke-color': color,
      'circle-stroke-width': 2,
    },
  });

  return {
    sourceId,
    layerIds: [fillLayerId, lineLayerId, pointLayerId],
  };
}

const customOverlayPrefix = 'rg-custom-';

/** Removes every custom map source and layer this view added (ids start with rg-custom-). */
function clearCustomOverlays(map: MapboxMap) {
  const style = map.getStyle();
  for (const layer of style?.layers ?? []) {
    if (layer.id.startsWith(customOverlayPrefix) && map.getLayer(layer.id)) {
      map.removeLayer(layer.id);
    }
  }
  for (const sourceId of Object.keys(style?.sources ?? {})) {
    if (sourceId.startsWith(customOverlayPrefix) && map.getSource(sourceId)) {
      map.removeSource(sourceId);
    }
  }
}

/**
 * Draws one switched-on custom map layer: its image as XYZ tiles inside the layer bounds, then the regions (rooms,
 * zones) as outlines with labels. Inserted under the department layers so drawn shapes and markers stay on top.
 * Returns the region layer ids, which open a popup when clicked.
 */
function addCustomOverlay(map: MapboxMap, overlay: CustomMapOverlay): string[] {
  const key = `${customOverlayPrefix}${overlay.id}`;
  const style = map.getStyle();
  const beforeId = (style?.layers ?? []).find((layer) => layer.id.startsWith('rg-layer-'))?.id;

  if (overlay.tileUrl) {
    map.addSource(`${key}-raster`, {
      type: 'raster',
      tiles: [overlay.tileUrl],
      tileSize: 256,
      maxzoom: 22,
      ...(overlay.bounds ? { bounds: overlay.bounds } : {}),
    } as never);
    map.addLayer({ id: `${key}-raster`, type: 'raster', source: `${key}-raster`, paint: { 'raster-opacity': overlay.opacity } }, beforeId);
  }

  if (!overlay.regions || overlay.regions.features.length === 0) {
    return [];
  }

  const color = ['to-color', ['get', 'color'], '#1c7ed6'] as unknown as string;
  map.addSource(`${key}-regions`, { type: 'geojson', data: overlay.regions });
  map.addLayer({
    id: `${key}-region-fill`, type: 'fill', source: `${key}-regions`, filter: ['==', '$type', 'Polygon'],
    paint: { 'fill-color': color, 'fill-opacity': 0.08 },
  }, beforeId);
  map.addLayer({
    id: `${key}-region-line`, type: 'line', source: `${key}-regions`,
    paint: { 'line-color': color, 'line-width': 1.5, 'line-opacity': 0.9 },
  }, beforeId);
  // Labels need the style's glyphs; a raster-only style has none, and the popup still names the room.
  if (style?.glyphs) {
    map.addLayer({
      id: `${key}-region-label`, type: 'symbol', source: `${key}-regions`, minzoom: 16,
      layout: { 'text-field': ['get', 'name'], 'text-size': 11, 'text-max-width': 10, 'text-allow-overlap': false } as never,
      paint: { 'text-color': '#212529', 'text-halo-color': '#ffffff', 'text-halo-width': 1.5 },
    }, beforeId);
  }
  return [`${key}-region-fill`];
}

/**
 * The GL map library a view renders with. mapbox-gl and maplibre-gl share every call made here (Map, Marker, Popup,
 * LngLatBounds, NavigationControl, GeoJSON sources and layers), so one view serves both (maplibre plan §7.1).
 */
export interface GlMapLibrary {
  name: string;
  load(): Promise<MapboxGl>;
  styleUrl(config: ResolvedMapConfig): string;
  prepare?(library: MapboxGl, config: ResolvedMapConfig): void;
}

const mapboxLibrary: GlMapLibrary = {
  name: 'Mapbox',
  load: async () => {
    await import('mapbox-gl/dist/mapbox-gl.css');
    return (await import('mapbox-gl')).default;
  },
  styleUrl: (config) => config.styleUrl,
  prepare: (library, config) => {
    library.accessToken = config.accessToken;
  },
};

export default function MapboxMapView(props: MapRendererProps) {
  return <GlMapView {...props} library={mapboxLibrary} />;
}

export function GlMapView({
  library,
  mapData,
  markers,
  layers,
  layerVisibility,
  hideLabels,
  resolvedMapConfig,
  fitBoundsKey,
  fitMaxZoom,
  keepMarkersInView = false,
  customOverlays,
  focusRequest,
  onGlUnavailable,
}: MapRendererProps & { library: GlMapLibrary }) {
  const mapContainerRef = useRef<HTMLDivElement | null>(null);
  // Read when the map fails to start; a new handler from the element must not re-create the map.
  const onGlUnavailableRef = useRef(onGlUnavailable);
  onGlUnavailableRef.current = onGlUnavailable;
  const mapRef = useRef<MapboxMap | null>(null);
  const mapboxRef = useRef<MapboxGl | null>(null);
  const markerRefs = useRef<Map<string, MarkerState>>(new Map());
  // Read by the keep-in-view re-fit, which must not re-run when only the map data changes.
  const mapDataRef = useRef(mapData);
  mapDataRef.current = mapData;
  const layerIdsRef = useRef<string[]>([]);
  const sourceIdsRef = useRef<string[]>([]);
  // GL layer id -> the department layer's name, for the shape popup.
  const layerNamesRef = useRef<Map<string, string>>(new Map());
  // Region fill layers of the custom maps that are on, and the map/layer name each one shows in its popup.
  const customLayerIdsRef = useRef<string[]>([]);
  const [styleReady, setStyleReady] = useState(false);
  const [initError, setInitError] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;

    setInitError(null);

    const initializeMapAsync = async () => {
      if (!mapContainerRef.current) {
        return;
      }

      const mapboxgl = await library.load();

      if (cancelled) {
        return;
      }

      library.prepare?.(mapboxgl, resolvedMapConfig);
      mapboxRef.current = mapboxgl;

      let map: MapboxMap;
      try {
        map = new mapboxgl.Map({
          container: mapContainerRef.current,
          style: library.styleUrl(resolvedMapConfig),
          center: [mapData?.CenterLon ?? -98.5795, mapData?.CenterLat ?? 39.8283],
          zoom: mapData?.ZoomLevel ?? 4,
          doubleClickZoom: false,
          customAttribution: resolvedMapConfig.attribution || undefined,
        });
      } catch (constructError) {
        // The style loads after the constructor returns, so a throw here is the GL context itself (maplibre-gl 6
        // throws GPUInitializationError without WebGL2). The element swaps in the raster map when it can.
        const fallback = onGlUnavailableRef.current;
        if (!fallback) {
          throw constructError;
        }

        console.warn(`${library.name} map unavailable, using the raster map`, constructError);
        fallback(constructError);
        return;
      }

      map.addControl(new mapboxgl.NavigationControl(), 'top-left');
      mapRef.current = map;

      let styleLoaded = false;

      // mapbox-gl reports an unreachable style URL or a rejected access token on this event rather
      // than throwing, so without a listener a misconfigured department just gets a blank canvas.
      // Only pre-load failures are fatal: once the style is up, transient tile errors must not
      // replace a working map with an error overlay.
      const handleMapError = (event: { error?: { message?: string }; sourceId?: string }) => {
        console.error(`${library.name} map error`, event?.error ?? event);

        // A failing source or tile (a tileset the token may not read) leaves the rest of the map working.
        if (cancelled || styleLoaded || event?.sourceId) {
          return;
        }

        const message = event?.error?.message?.trim();
        setInitError(message && message.length > 0 ? message : screenText('Map.LoadError', 'Unable to load the map.'));
      };

      map.on('error', handleMapError);

      // A layer shape with a name or description (an imported event layer's vendors, stages, aid posts) opens a popup.
      const handleLayerClick = (event: import('mapbox-gl').MapMouseEvent) => {
        const ids = [...layerIdsRef.current, ...customLayerIdsRef.current].filter((id) => map.getLayer(id));
        if (ids.length === 0) {
          return;
        }

        // Hits come top-most first: a shape with nothing to show (a drawn area over an aid post) must not hide the one below.
        for (const hit of map.queryRenderedFeatures(event.point, { layers: ids })) {
          const html = getFeaturePopupHtml((hit.layer ? layerNamesRef.current.get(hit.layer.id) : undefined) ?? '', hit.properties);
          if (html) {
            new mapboxgl.Popup({ offset: 8 }).setLngLat(event.lngLat).setHTML(html).addTo(map);
            return;
          }
        }
      };

      map.on('click', handleLayerClick);

      const handleStyleReady = () => {
        styleLoaded = true;
        setStyleReady(true);
        map.resize();
      };

      map.on('load', handleStyleReady);
      map.on('style.load', handleStyleReady);

      // Live traffic toggle on MapLibre maps that ask for one (§11.1); the URL and label come from _MapKitConfig.
      const kitConfig = window.resgridMapConfig;
      if (library.name === 'MapLibre' && (resolvedMapConfig.traffic === 'on' || resolvedMapConfig.traffic === 'off') && kitConfig?.trafficUrl) {
        map.once('load', () => {
          if (cancelled) {
            return;
          }
          void import('../../maps/rgTraffic')
            .then(({ addTrafficToggle }) =>
              addTrafficToggle(map as unknown as import('maplibre-gl').Map, {
                url: kitConfig.trafficUrl!,
                type: kitConfig.trafficType,
                refreshSeconds: kitConfig.trafficRefreshSeconds,
                initial: resolvedMapConfig.traffic === 'on',
                label: kitConfig.trafficLabel,
              }),
            )
            // The toggle is optional: the map stays usable without it, so a failed chunk load is logged, not raised.
            .catch((trafficError: unknown) => console.error('Failed to add the live traffic toggle', trafficError));
        });
      }

      const resizeMap = () => map.resize();
      window.addEventListener('resize', resizeMap);
      requestAnimationFrame(() => map.resize());

      if (cancelled) {
        window.removeEventListener('resize', resizeMap);
        map.off('error', handleMapError);
        map.remove();
        mapRef.current = null;
        return;
      }

      return () => {
        window.removeEventListener('resize', resizeMap);
        map.off('error', handleMapError);
        map.off('click', handleLayerClick);
        clearLayerArtifacts(map, layerIdsRef.current, sourceIdsRef.current);
        layerIdsRef.current = [];
        sourceIdsRef.current = [];
        markerRefs.current.forEach((markerState) => markerState.marker.remove());
        markerRefs.current.clear();
        map.remove();
        mapRef.current = null;
      };
    };

    let cleanupMap: (() => void) | undefined;

    void initializeMapAsync()
      .then((cleanup) => {
        cleanupMap = cleanup;
      })
      .catch((mapInitError: unknown) => {
        // mapbox-gl is the largest chunk in the bundle, so its dynamic import is the one most
        // likely to be in flight when the user navigates away or when a deploy rotates the
        // hashed chunk names. Without this catch the rejection escapes as an unhandled promise
        // rejection with no stack and no URL instead of a visible map error.
        console.error(`Failed to initialize the ${library.name} map`, mapInitError);

        if (!cancelled) {
          setInitError(
            mapInitError instanceof Error && mapInitError.message.trim().length > 0
              ? mapInitError.message
              : screenText('Map.LoadError', 'Unable to load the map.'),
          );
        }
      });

    return () => {
      cancelled = true;
      setStyleReady(false);
      cleanupMap?.();
    };
  }, [
    mapData?.CenterLat,
    mapData?.CenterLon,
    mapData?.ZoomLevel,
    library,
    resolvedMapConfig.accessToken,
    resolvedMapConfig.attribution,
    resolvedMapConfig.styleUrl,
    resolvedMapConfig.mapLibreStyleUrl,
  ]);

  useEffect(() => {
    const map = mapRef.current;
    const mapboxgl = mapboxRef.current;

    if (!map || !mapboxgl || !styleReady) {
      return;
    }

    const activeMarkerIds = new Set(markers.map((marker) => marker.Id));
    let markerLeftView = false;

    markerRefs.current.forEach((markerState, markerId) => {
      if (!activeMarkerIds.has(markerId)) {
        markerState.marker.remove();
        markerRefs.current.delete(markerId);
      }
    });

    for (const markerInfo of markers) {
      const existingMarkerState = markerRefs.current.get(markerInfo.Id);
      const appearanceChanged =
        !existingMarkerState ||
          existingMarkerState.title !== markerInfo.Title ||
          existingMarkerState.imagePath !== markerInfo.ImagePath ||
          existingMarkerState.iconUrl !== getMarkerIconUrl(markerInfo) ||
          existingMarkerState.poiImage !== (markerInfo.PoiImage ?? '') ||
          existingMarkerState.markerShape !== (markerInfo.Marker ?? '') ||
          existingMarkerState.color !== (markerInfo.Color ?? '') ||
          existingMarkerState.markerType !== markerInfo.Type ||
          existingMarkerState.infoWindowContent !== markerInfo.InfoWindowContent ||
          existingMarkerState.hideLabels !== hideLabels;

      if (appearanceChanged) {
        existingMarkerState?.marker.remove();

        const nextMarker = new mapboxgl.Marker({
          element: createMarkerElement(markerInfo, hideLabels),
          // A hydrant is a dot on its point (as on Leaflet); every other marker is a pin whose tip is the point.
          anchor: Number(markerInfo.Type) === 5 ? 'center' : 'bottom',
        })
          .setLngLat([markerInfo.Longitude, markerInfo.Latitude])
          .addTo(map);

        if (markerInfo.InfoWindowContent) {
          nextMarker.setPopup(new mapboxgl.Popup({ offset: 20 }).setHTML(markerInfo.InfoWindowContent));
        }

        markerRefs.current.set(markerInfo.Id, {
          marker: nextMarker,
          latitude: markerInfo.Latitude,
          longitude: markerInfo.Longitude,
          title: markerInfo.Title,
          imagePath: markerInfo.ImagePath,
          iconUrl: getMarkerIconUrl(markerInfo),
          poiImage: markerInfo.PoiImage ?? '',
          markerShape: markerInfo.Marker ?? '',
          color: markerInfo.Color ?? '',
          markerType: markerInfo.Type,
          infoWindowContent: markerInfo.InfoWindowContent,
          hideLabels,
          isPoi: isPoiMarker(markerInfo),
        });

        continue;
      }

      if (
        existingMarkerState.latitude !== markerInfo.Latitude ||
        existingMarkerState.longitude !== markerInfo.Longitude
      ) {
        existingMarkerState.marker.setLngLat([markerInfo.Longitude, markerInfo.Latitude]);
        existingMarkerState.latitude = markerInfo.Latitude;
        existingMarkerState.longitude = markerInfo.Longitude;

        if (keepMarkersInView && !map.getBounds()?.contains([markerInfo.Longitude, markerInfo.Latitude])) {
          markerLeftView = true;
        }
      }
    }

    // Only a move that leaves the view re-fits, so a viewer who zoomed in on part of the crew keeps that view.
    if (markerLeftView) {
      fitMapToMarkers(map, mapboxgl, markerRefs.current, mapDataRef.current, fitMaxZoom);
    }
  }, [fitMaxZoom, hideLabels, keepMarkersInView, markers, styleReady]);

  useEffect(() => {
    const map = mapRef.current;
    const mapboxgl = mapboxRef.current;

    if (!map || !mapboxgl || !styleReady) {
      return;
    }

    // fitMaxZoom only shapes the next fit; changing it alone must not move the camera.
    fitMapToMarkers(map, mapboxgl, markerRefs.current, mapData, fitMaxZoom);
  }, [fitBoundsKey, mapData, styleReady]);

  useEffect(() => {
    const map = mapRef.current;

    if (!map || !styleReady) {
      return;
    }

    clearLayerArtifacts(map, layerIdsRef.current, sourceIdsRef.current);
    layerIdsRef.current = [];
    sourceIdsRef.current = [];
    layerNamesRef.current.clear();

    for (const layer of layers) {
      if (!layerVisibility[layer.id]) {
        continue;
      }

      const layerArtifacts = addGeoJsonLayer(map, layer.id, layer);
      sourceIdsRef.current.push(layerArtifacts.sourceId);
      layerIdsRef.current.push(...layerArtifacts.layerIds);
      for (const glLayerId of layerArtifacts.layerIds) {
        layerNamesRef.current.set(glLayerId, layer.name);
      }
    }
  }, [layerVisibility, layers, styleReady]);

  useEffect(() => {
    const map = mapRef.current;

    if (!map || !styleReady) {
      return;
    }

    clearCustomOverlays(map);
    customLayerIdsRef.current = [];

    for (const overlay of customOverlays ?? []) {
      try {
        for (const regionLayerId of addCustomOverlay(map, overlay)) {
          customLayerIdsRef.current.push(regionLayerId);
          layerNamesRef.current.set(regionLayerId, overlay.name);
        }
      } catch (overlayError) {
        // One bad layer (no tiles, broken region geometry) must not take the rest of the map with it.
        console.error(`Unable to draw the custom map ${overlay.name}`, overlayError);
      }
    }
  }, [customOverlays, layerVisibility, layers, styleReady]);

  useEffect(() => {
    const map = mapRef.current;

    if (!map || !styleReady || !focusRequest) {
      return;
    }

    const [west, south, east, north] = focusRequest.bounds;
    map.fitBounds([[west, south], [east, north]], { padding: 24, maxZoom: 19 });
  }, [focusRequest?.key, styleReady]);

  // The container has to stay mounted through a failure. Swapping it out for the error nulls
  // mapContainerRef, and the retry effect bails on its !mapContainerRef.current guard before
  // React has re-rendered the cleared error, leaving a blank map that never recovers.
  return (
    <>
      <div ref={mapContainerRef} className="rg-map__canvas" />
      {initError && (
        <div className="rg-map__overlay rg-map__overlay--message">
          <div className="rg-error">{initError}</div>
        </div>
      )}
    </>
  );
}
