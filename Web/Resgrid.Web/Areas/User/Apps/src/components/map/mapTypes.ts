import type { FeatureCollection, GeoJsonProperties } from 'geojson';

export const mapMarkerTypes = {
  call: 0,
  unit: 1,
  station: 2,
  personnel: 3,
  poi: 4,
  hydrant: 5,
} as const;

export interface MapMarkerInfo {
  Id: string;
  Longitude: number;
  Latitude: number;
  Title: string;
  zIndex: number;
  ImagePath: string;
  PoiImage?: string;
  InfoWindowContent: string;
  Color: string;
  Type: number | string;
  Marker?: string;
  PoiTypeId?: number | null;
  PoiTypeName?: string;
  Address?: string;
  Note?: string;
  LayerId?: string;
  LayerName?: string;
  /** The department's uploaded unit, call or POI type icon for the marker (absolute URL, 128 px square PNG). */
  IconUrl?: string | null;
  /** The built-in 32 x 37 pin recoloured to the call's priority or the unit's or person's status (absolute API URL). */
  PinIconUrl?: string | null;
  /** The priority or status style of a call, unit or person marker ("responding", "high"), when it has one. */
  IconStyle?: string | null;
}

export interface PoiLayerInfo {
  PoiTypeId: number;
  Name: string;
  Color: string;
  ImagePath: string;
  PoiImage?: string;
  Marker: string;
  IsDestination: boolean;
}

export interface GetMapDataResult {
  Data: {
    HydrantsAvailable?: boolean;
    HydrantsError?: string;
    CenterLat: number;
    CenterLon: number;
    ZoomLevel: number;
    MapMakerInfos: MapMarkerInfo[];
    PoiLayers?: PoiLayerInfo[];
  };
}

export interface MapLayerInfo {
  Id: string;
  Name: string;
  Color: string;
  IsOnByDefault: boolean;
  Data?: {
    Features?: FeatureCollection;
  };
}

export interface GetMapLayersResult {
  Data: {
    Layers?: MapLayerInfo[];
  };
}

export interface MapConfigPayload {
  MapRenderer?: string;
  MapLibreStyleUrl?: string;
  mapRenderer?: string;
  mapLibreStyleUrl?: string;
  MapProvider?: string;
  TileUrl?: string;
  StyleUrl?: string;
  AccessToken?: string;
  Attribution?: string;
  IsDepartmentOverride?: boolean;
  mapProvider?: string;
  tileUrl?: string;
  styleUrl?: string;
  accessToken?: string;
  attribution?: string;
  isDepartmentOverride?: boolean;
}

export interface ResolvedMapConfig {
  /** "maplibre" when the department renders web maps with MapLibre GL (flag Maps.MapLibreWeb); else empty. */
  renderer: string;
  /** Signed MapLibre style URL (API Mapping/GetStyle) used by the MapLibre renderer. */
  mapLibreStyleUrl: string;
  mapProvider: string;
  tileUrl: string;
  styleUrl: string;
  accessToken: string;
  attribution: string;
  isDepartmentOverride: boolean;
  /** "on" or "off": a live traffic toggle starting in that state (MapLibre maps, §11.1); empty for none. */
  traffic: string;
}

export interface NormalizedMapLayer {
  id: string;
  name: string;
  color: string;
  isOnByDefault: boolean;
  featureCollection: FeatureCollection;
}

export interface MapElementProps {
  showButtons?: boolean;
  mapHeight?: string;
  departmentId?: number;
  leafletOsmUrl?: string;
  mapAttribution?: string;
  mapProvider?: string;
  mapStyleUrl?: string;
  mapAccessToken?: string;
  mapRenderer?: string;
  mapLibreStyleUrl?: string;
  /** "on" or "off" adds the live traffic toggle (MapLibre maps); empty for none. */
  traffic?: string;
  mapConfig?: MapConfigPayload | null;
  hostElement?: HTMLElement;
}

export interface MapRendererProps {
  mapData: GetMapDataResult['Data'] | null;
  markers: MapMarkerInfo[];
  layers: NormalizedMapLayer[];
  layerVisibility: Record<string, boolean>;
  poiLayers: PoiLayerInfo[];
  poiLayerVisibility: Record<string, boolean>;
  hideLabels: boolean;
  resolvedMapConfig: ResolvedMapConfig;
  fitBoundsKey: string;
  /** Closest zoom a fit to the markers may reach; the renderer's own default when unset. */
  fitMaxZoom?: number;
  /** Re-fit to every marker when one moves outside the visible map, so a moving crew never drifts off screen. */
  keepMarkersInView?: boolean;
  /** Custom / indoor map layers switched on in the Layers panel, drawn under the department layers and markers. */
  customOverlays?: CustomMapOverlay[];
  /** Move the camera to these bounds ([west, south, east, north]) once per new key, e.g. "Zoom to" a custom map. */
  focusRequest?: { key: number; bounds: [number, number, number, number] } | null;
  /**
   * GL renderers only: the GL map could not be created (no usable WebGL2 context). The element then switches to the
   * Leaflet raster map; without a handler the renderer shows the error instead.
   */
  onGlUnavailable?: (error: unknown) => void;
}

const defaultPoiMarkerShape = 'MAP_PIN';
const poiIconClassPrefix = 'map-icon-';
const defaultPoiIconClass = 'map-icon-map-pin';

const poiMarkerPaths: Record<string, string> = {
  MAP_PIN: 'M0-48c-9.8 0-17.7 7.8-17.7 17.4 0 15.5 17.7 30.6 17.7 30.6s17.7-15.4 17.7-30.6c0-9.6-7.9-17.4-17.7-17.4z',
  SHIELD: 'M18.8-31.8c.3-3.4 1.3-6.6 3.2-9.5l-7-6.7c-2.2 1.8-4.8 2.8-7.6 3-2.6.2-5.1-.2-7.5-1.4-2.4 1.1-4.9 1.6-7.5 1.4-2.7-.2-5.1-1.1-7.3-2.7l-7.1 6.7c1.7 2.9 2.7 6 2.9 9.2.1 1.5-.3 3.5-1.3 6.1-.5 1.5-.9 2.7-1.2 3.8-.2 1-.4 1.9-.5 2.5 0 2.8.8 5.3 2.5 7.5 1.3 1.6 3.5 3.4 6.5 5.4 3.3 1.6 5.8 2.6 7.6 3.1.5.2 1 .4 1.5.7l1.5.6c1.2.7 2 1.4 2.4 2.1.5-.8 1.3-1.5 2.4-2.1.7-.3 1.3-.5 1.9-.8.5-.2.9-.4 1.1-.5.4-.1.9-.3 1.5-.6.6-.2 1.3-.5 2.2-.8 1.7-.6 3-1.1 3.8-1.6 2.9-2 5.1-3.8 6.4-5.3 1.7-2.2 2.6-4.8 2.5-7.6-.1-1.3-.7-3.3-1.7-6.1-.9-2.8-1.3-4.9-1.2-6.4z',
  ROUTE: 'M24-28.3c-.2-13.3-7.9-18.5-8.3-18.7l-1.2-.8-1.2.8c-2 1.4-4.1 2-6.1 2-3.4 0-5.8-1.9-5.9-1.9l-1.3-1.1-1.3 1.1c-.1.1-2.5 1.9-5.9 1.9-2.1 0-4.1-.7-6.1-2l-1.2-.8-1.2.8c-.8.6-8 5.9-8.2 18.7-.2 1.1 2.9 22.2 23.9 28.3 22.9-6.7 24.1-26.9 24-28.3z',
  SQUARE: 'M-24-48h48v48h-48z',
  SQUARE_ROUNDED: 'M24-8c0 4.4-3.6 8-8 8h-32c-4.4 0-8-3.6-8-8v-32c0-4.4 3.6-8 8-8h32c4.4 0 8 3.6 8 8v32z',
};

function getStringValue(...candidates: unknown[]): string {
  for (const candidate of candidates) {
    if (typeof candidate === 'string' && candidate.trim().length > 0) {
      return candidate.trim();
    }
  }

  return '';
}

function getBooleanValue(candidate: unknown, fallbackValue = false): boolean {
  if (typeof candidate === 'boolean') {
    return candidate;
  }

  if (typeof candidate === 'string') {
    const normalizedCandidate = candidate.trim().toLowerCase();

    if (normalizedCandidate === 'true' || normalizedCandidate === '1') {
      return true;
    }

    if (normalizedCandidate === 'false' || normalizedCandidate === '0') {
      return false;
    }
  }

  return fallbackValue;
}

export function resolveMapConfig(props: MapElementProps): ResolvedMapConfig {
  const config = props.mapConfig ?? {};

  return {
    renderer: getStringValue(config.MapRenderer, config.mapRenderer, props.mapRenderer).toLowerCase(),
    mapLibreStyleUrl: getStringValue(config.MapLibreStyleUrl, config.mapLibreStyleUrl, props.mapLibreStyleUrl),
    mapProvider: getStringValue(config.MapProvider, config.mapProvider, props.mapProvider, 'leaflet')
      .toLowerCase(),
    tileUrl: getStringValue(config.TileUrl, config.tileUrl, props.leafletOsmUrl),
    styleUrl: getStringValue(config.StyleUrl, config.styleUrl, props.mapStyleUrl),
    accessToken: getStringValue(config.AccessToken, config.accessToken, props.mapAccessToken),
    attribution: getStringValue(config.Attribution, config.attribution, props.mapAttribution),
    isDepartmentOverride: getBooleanValue(
      config.IsDepartmentOverride ?? config.isDepartmentOverride,
      false,
    ),
    traffic: getStringValue(props.traffic).toLowerCase(),
  };
}

export function normalizeMapLayers(result: GetMapLayersResult | null): NormalizedMapLayer[] {
  const rawLayers = result?.Data?.Layers ?? [];

  return rawLayers
    .filter((layer) => layer.Data?.Features)
    .map((layer) => ({
      id: layer.Id,
      name: layer.Name,
      color: layer.Color,
      isOnByDefault: layer.IsOnByDefault,
      featureCollection: layer.Data?.Features as FeatureCollection,
    }));
}

function getMarkerTypeValue(marker: Pick<MapMarkerInfo, 'Type'>): number | null {
  if (typeof marker.Type === 'number') {
    return marker.Type;
  }

  if (typeof marker.Type === 'string') {
    const parsedType = Number.parseInt(marker.Type, 10);
    return Number.isNaN(parsedType) ? null : parsedType;
  }

  return null;
}

export function isPoiMarker(
  marker: Pick<MapMarkerInfo, 'Type' | 'PoiTypeId' | 'LayerId' | 'ImagePath' | 'PoiImage'>,
): boolean {
  if (getMarkerTypeValue(marker) === mapMarkerTypes.poi) {
    return true;
  }

  if (typeof marker.PoiTypeId === 'number' && marker.PoiTypeId > 0) {
    return true;
  }

  if (typeof marker.LayerId === 'string' && marker.LayerId.startsWith('poi-type-')) {
    return true;
  }

  return isPoiIconClass(getStringValue(marker.PoiImage, marker.ImagePath));
}

function isPoiIconClass(candidate: string): boolean {
  return candidate.toLowerCase().startsWith(poiIconClassPrefix);
}

/**
 * POI glyphs come from the map-icons web font, so the marker needs a "map-icon-*" class. The API
 * carries that class in PoiImage; ImagePath holds a short PNG name ("hospital", "firstaid") for the
 * apps that ship bitmap assets and is not a valid font class. Older API responses put the class in
 * ImagePath, so that is still accepted when it looks like one.
 */
export function getPoiIconClass(marker: Pick<MapMarkerInfo, 'ImagePath' | 'PoiImage'>): string {
  const candidate = getStringValue(marker.PoiImage, marker.ImagePath);

  return isPoiIconClass(candidate) ? candidate : defaultPoiIconClass;
}

export function getPoiLayerId(layer: Pick<PoiLayerInfo, 'PoiTypeId'> | Pick<MapMarkerInfo, 'PoiTypeId' | 'LayerId'>): string {
  if ('LayerId' in layer && typeof layer.LayerId === 'string' && layer.LayerId.length > 0) {
    return layer.LayerId;
  }

  return `poi-type-${layer.PoiTypeId ?? 0}`;
}

export function getPoiMarkerShapePath(markerShape?: string): string {
  const normalizedShape = typeof markerShape === 'string' && markerShape.trim().length > 0
    ? markerShape.trim().toUpperCase()
    : defaultPoiMarkerShape;

  return poiMarkerPaths[normalizedShape] ?? poiMarkerPaths[defaultPoiMarkerShape];
}

export function getLayerColor(layer: NormalizedMapLayer): string {
  const feature = layer.featureCollection.features[0];
  const properties = feature?.properties as GeoJsonProperties | null | undefined;

  if (typeof properties?.color === 'string' && properties.color.length > 0) {
    return properties.color;
  }

  return layer.color || '#2563eb';
}

const hexColorPattern = /^#([0-9a-f]{3}|[0-9a-f]{6})$/i;

/**
 * The color for a layer shape that has no usable color of its own: the layer's color. getLayerColor (the first shape's
 * color) is only the fallback for a layer saved without one -- an imported layer's first shape has its own color, which
 * is not the layer's default.
 */
export function getLayerDefaultColor(layer: NormalizedMapLayer): string {
  return typeof layer.color === 'string' && hexColorPattern.test(layer.color) ? layer.color : getLayerColor(layer);
}

/**
 * A shape's own color when it has one: a layer imported from KML, KMZ or GeoJSON keeps the file's colors per shape (the
 * route red, the first-aid posts green). Otherwise the layer's color.
 */
export function getFeatureColor(properties: GeoJsonProperties | null | undefined, fallback: string): string {
  const color = properties?.color;
  return typeof color === 'string' && hexColorPattern.test(color) ? color : fallback;
}

function escapePopupText(value: string): string {
  return value
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}

/**
 * Popup content for a layer shape that has a name or description (an event layer's vendors, stages, aid posts), as
 * escaped text: names and descriptions come from uploaded files and are never trusted as HTML. Null for a shape with
 * neither, which then opens no popup.
 */
export function getFeaturePopupHtml(layerName: string, properties: GeoJsonProperties | null | undefined): string | null {
  const name = typeof properties?.name === 'string' ? properties.name.trim() : '';
  const description = typeof properties?.description === 'string' ? properties.description.trim() : '';
  const category = typeof properties?.category === 'string' && properties.category !== 'default' ? properties.category.trim() : '';

  // A drawn layer's shapes all carry the layer's own name: nothing to tell beyond the layer itself.
  if (!description && (!name || name === layerName)) {
    return null;
  }

  // Sizes set here, not inherited: the map element's toolbar styles shrink inherited text in some renderers.
  const parts: string[] = [];
  if (name) {
    parts.push(`<div style="font-size: 14px; font-weight: 600; line-height: 1.3;">${escapePopupText(name)}</div>`);
  }
  if (category) {
    parts.push(`<div style="font-size: 12px; color: #6b7280; margin-top: 1px;">${escapePopupText(category)}</div>`);
  }
  if (description) {
    parts.push(`<div style="font-size: 13px; line-height: 1.4; white-space: pre-line; max-width: 280px; margin-top: 6px;">${escapePopupText(description)}</div>`);
  }
  if (layerName && layerName !== name) {
    parts.push(`<div style="font-size: 11px; color: #6b7280; margin-top: 6px;">${escapePopupText(layerName)}</div>`);
  }

  return `<div style="font-size: 13px;">${parts.join('')}</div>`;
}

function extractMapboxStyleId(stylePath: string): string {
  const normalizedPath = stylePath.trim().replace(/^\/+|\/+$/g, '');

  if (!normalizedPath) {
    return '';
  }

  const pathSegments = normalizedPath.split('/').filter((segment) => segment.length > 0);

  if (pathSegments.length < 2) {
    return '';
  }

  return `${pathSegments[0]}/${pathSegments[1]}`;
}

function getMapboxStyleId(styleUrl: string): string {
  const trimmedStyleUrl = styleUrl.trim();

  if (!trimmedStyleUrl) {
    return '';
  }

  const mapboxStylePrefix = 'mapbox://styles/';

  if (trimmedStyleUrl.toLowerCase().startsWith(mapboxStylePrefix)) {
    return extractMapboxStyleId(trimmedStyleUrl.substring(mapboxStylePrefix.length));
  }

  try {
    const mapboxStyleUri = new URL(trimmedStyleUrl);
    const path = mapboxStyleUri.pathname.replace(/^\/+|\/+$/g, '');
    const normalizedPath = path.toLowerCase();
    const stylesPrefix = 'styles/v1/';
    const stylesIndex = normalizedPath.indexOf(stylesPrefix);

    if (stylesIndex >= 0) {
      return extractMapboxStyleId(path.substring(stylesIndex + stylesPrefix.length));
    }
  } catch {
    return '';
  }

  return '';
}

/** MapLibre GL renders when the page asked for it and gave a style; it takes precedence over Mapbox and Leaflet. */
export function isMapLibreRendererEnabled(mapConfig: ResolvedMapConfig): boolean {
  return mapConfig.renderer === 'maplibre' && mapConfig.mapLibreStyleUrl.length > 0;
}

export function isMapboxRendererEnabled(mapConfig: ResolvedMapConfig): boolean {
  return (
    mapConfig.mapProvider === 'mapbox' &&
    getMapboxStyleId(mapConfig.styleUrl).length > 0 &&
    mapConfig.accessToken.length > 0
  );
}

export function hasUploadedMarkerIcon(marker: Pick<MapMarkerInfo, 'IconUrl'>): boolean {
  return typeof marker.IconUrl === 'string' && marker.IconUrl.length > 0;
}

const apiPinPath = '/api/v4/TypeIcons/Pins/';
const webPinPath = '/TypeIcons/Pins/';

/**
 * The styled built-in pin of a call, unit or person, loaded from this site's own copy of the API's pin endpoint so the
 * map does not depend on reaching the API host for it; null when the marker has none.
 */
export function getPinIconUrl(marker: Pick<MapMarkerInfo, 'PinIconUrl'>): string | null {
  const url = typeof marker.PinIconUrl === 'string' ? marker.PinIconUrl.trim() : '';

  if (url.length === 0) {
    return null;
  }

  const index = url.indexOf(apiPinPath);
  return index >= 0 ? `${webPinPath}${url.substring(index + apiPinPath.length)}` : url;
}

export function getMarkerIconUrl(marker: Pick<MapMarkerInfo, 'ImagePath' | 'IconUrl' | 'PinIconUrl'>): string {
  // A type's uploaded icon wins over the styled built-in pin, which wins over the plain pin named by ImagePath.
  if (hasUploadedMarkerIcon(marker)) {
    return marker.IconUrl as string;
  }

  const pinIconUrl = getPinIconUrl(marker);

  if (pinIconUrl) {
    return pinIconUrl;
  }

  const imagePath = typeof marker.ImagePath === 'string' && marker.ImagePath.length > 0
    ? marker.ImagePath
    : 'pin';

  return `/images/Mapping/${imagePath}.png`;
}

// ---------------------------------------------------------------------------------------------------------------
// Custom maps (site plans, campus maps) and indoor maps (building floors) drawn over the department map.

/** A custom or indoor map as GetCustomMaps lists it (CustomMapType: 0 indoor, 1 outdoor, 2 event, 3 custom). */
export interface CustomMapSummary {
  IndoorMapId: string;
  Name: string;
  Description?: string | null;
  MapType: number;
  DefaultFloorId?: string | null;
  BoundsNELat?: number | null;
  BoundsNELon?: number | null;
  BoundsSWLat?: number | null;
  BoundsSWLon?: number | null;
}

/** One layer (floor) of a custom map, from GetCustomMap/{id}. */
export interface CustomMapLayerInfo {
  IndoorMapFloorId: string;
  IndoorMapId: string;
  Name: string;
  FloorOrder: number;
  HasImage: boolean;
  Opacity?: number | null;
  BoundsNELat?: number | null;
  BoundsNELon?: number | null;
  BoundsSWLat?: number | null;
  BoundsSWLon?: number | null;
  MercatorTileUrl?: string | null;
}

/** What a renderer draws for one switched-on custom map: its chosen layer as tiles plus the layer's regions. */
export interface CustomMapOverlay {
  /** The layer (floor) id. */
  id: string;
  mapId: string;
  /** "Map name - layer name", shown in region popups. */
  name: string;
  /** XYZ tile template ({z}/{x}/{y}), same-origin through the web API facade; null when the layer has no image. */
  tileUrl: string | null;
  /** [west, south, east, north], or null when the layer and its map have no usable bounds. */
  bounds: [number, number, number, number] | null;
  opacity: number;
  /** GeoJSON of the layer's regions (rooms, zones, muster areas); null until loaded. */
  regions: FeatureCollection | null;
}

export const customMapTypeLabels: Record<number, string> = { 0: 'Indoor', 1: 'Outdoor', 2: 'Event', 3: 'Custom' };

/**
 * The API returns an absolute, signed tile template on the API host. The website reaches the API through its
 * same-origin facade (cookie session, no CORS, which WebGL textures would need), so keep the path and query and
 * put them under the facade base. Braces stay unencoded for the renderer to fill in.
 */
export function toSameOriginApiUrl(absoluteApiUrl: string | null | undefined, apiBaseUrl: string): string | null {
  if (!absoluteApiUrl) {
    return null;
  }

  const at = absoluteApiUrl.toLowerCase().indexOf('/api/v4/');
  if (at < 0) {
    return null;
  }

  return `${apiBaseUrl.replace(/\/+$/, '')}${absoluteApiUrl.slice(at)}`;
}

/** A bound as a number; a missing one (null, undefined, blank) is not 0, which Number() would make it. */
function boundValue(value: number | string | null | undefined): number {
  return value === null || value === undefined || (typeof value === 'string' && value.trim() === '') ? Number.NaN : Number(value);
}

/**
 * [west, south, east, north] of a custom map or layer, or null unless all four bounds are there and enclose an area. A missing
 * bound never reads as 0 (south -34, west 150, east 151 and no north would otherwise pass as a box up to the equator).
 */
export function customMapBounds(source: Pick<CustomMapLayerInfo, 'BoundsNELat' | 'BoundsNELon' | 'BoundsSWLat' | 'BoundsSWLon'> | null | undefined) {
  const n = boundValue(source?.BoundsNELat);
  const e = boundValue(source?.BoundsNELon);
  const s = boundValue(source?.BoundsSWLat);
  const w = boundValue(source?.BoundsSWLon);
  // Zero bounds mean "not set"; the server will not render tiles for them either.
  if (![n, e, s, w].every(Number.isFinite) || n <= s || e <= w) {
    return null;
  }
  return [w, s, e, n] as [number, number, number, number];
}

/** The layer to show: the one asked for, else the map's default floor, else the lowest floor. */
export function chooseCustomMapLayer(
  layers: CustomMapLayerInfo[],
  requestedLayerId: string | null | undefined,
  defaultFloorId: string | null | undefined,
): CustomMapLayerInfo | null {
  if (!layers.length) {
    return null;
  }
  const byId = (id: string | null | undefined) => (id ? layers.find((layer) => layer.IndoorMapFloorId === id) : undefined);
  return byId(requestedLayerId) ?? byId(defaultFloorId) ?? [...layers].sort((a, b) => a.FloorOrder - b.FloorOrder)[0];
}

export function buildCustomMapOverlay(
  map: CustomMapSummary,
  layer: CustomMapLayerInfo,
  apiBaseUrl: string,
  regions: FeatureCollection | null,
): CustomMapOverlay {
  const opacity = Number(layer.Opacity);
  return {
    id: layer.IndoorMapFloorId,
    mapId: map.IndoorMapId,
    name: layer.Name && layer.Name !== map.Name ? `${map.Name} - ${layer.Name}` : map.Name,
    tileUrl: layer.HasImage ? toSameOriginApiUrl(layer.MercatorTileUrl, apiBaseUrl) : null,
    // A layer without bounds of its own is drawn over its map's bounds (the tile renderer does the same).
    bounds: customMapBounds(layer) ?? customMapBounds(map),
    opacity: Number.isFinite(opacity) && opacity > 0 ? Math.min(opacity, 1) : 0.85,
    regions,
  };
}

/**
 * Where the camera fits on load: the operational markers (calls, units, personnel, stations) when there are at
 * least two of them, otherwise every marker. Reference points (POIs such as hospitals in the next city, hydrant
 * sets) still show, but must not pull the first view away from where the department works.
 */
export function selectFitPositions<T extends { latitude: number; longitude: number; isPoi: boolean }>(markers: Iterable<T>): T[] {
  const all = Array.from(markers);
  const operational = all.filter((marker) => !marker.isPoi);
  return operational.length >= 2 ? operational : all;
}
