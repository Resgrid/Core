import './styles/base.css';
import { defineReactElement, type PropDefinition } from './runtime/customElement';
import { rgMaps } from './maps/rgMaps';
import type { MapElementProps } from './components/map/MapElement';
import type { UnitMapElementProps } from './components/unitMap/UnitMapElement';
import type { ShiftsCalendarElementProps } from './components/shifts/ShiftsCalendarElement';
import type { ScheduleElementProps } from './components/shifts/schedule/parts';
import type { RosterBoardElementProps } from './components/shifts/board/RosterBoardElement';
import type { DayViewElementProps } from './components/shifts/board/DayViewElement';
import type { ShiftEditorElementProps } from './components/shifts/board/ShiftEditorElement';
import type { StaticCrewsElementProps } from './components/shifts/board/StaticCrewsElement';
import type { OmnibarElementProps } from './components/omnibar/OmnibarElement';
import type { ChatPanelElementProps } from './components/chat/ChatPanelElement';
import type { AssistantPanelElementProps } from './components/chat/AssistantPanelElement';
import type { ChatPageElementProps } from './components/chat/ChatPageElement';
import type { ChatbotElementProps } from './components/chat/ChatbotElement';
import type { ChatModerationElementProps } from './components/chat/ChatModerationElement';

const mapProps: readonly PropDefinition[] = [
  { attribute: 'showbuttons', property: 'showButtons', type: 'boolean', defaultValue: false },
  { attribute: 'mapheight', property: 'mapHeight', type: 'string', defaultValue: '600px' },
  { attribute: 'departmentid', property: 'departmentId', type: 'number' },
  { attribute: 'leafletosmurl', property: 'leafletOsmUrl', type: 'string' },
  { attribute: 'mapattribution', property: 'mapAttribution', type: 'string', defaultValue: '' },
  { attribute: 'mapprovider', property: 'mapProvider', type: 'string', defaultValue: '' },
  { attribute: 'mapstyleurl', property: 'mapStyleUrl', type: 'string', defaultValue: '' },
  { attribute: 'mapaccesstoken', property: 'mapAccessToken', type: 'string', defaultValue: '' },
  { attribute: 'maprenderer', property: 'mapRenderer', type: 'string', defaultValue: '' },
  { attribute: 'maplibrestyleurl', property: 'mapLibreStyleUrl', type: 'string', defaultValue: '' },
  { attribute: 'traffic', property: 'traffic', type: 'string', defaultValue: '' },
  { attribute: 'mapconfig', property: 'mapConfig', type: 'json' },
];

const omnibarProps: readonly PropDefinition[] = [
  { attribute: 'title', property: 'title', type: 'string', defaultValue: '' },
  { attribute: 'placeholder', property: 'placeholder', type: 'string', defaultValue: 'Search' },
  { attribute: 'items', property: 'items', type: 'json', defaultValue: [] },
  { attribute: 'showcount', property: 'showCount', type: 'boolean', defaultValue: true },
  { attribute: 'autofocus', property: 'autoFocus', type: 'boolean', defaultValue: false },
  { attribute: 'emptytext', property: 'emptyText', type: 'string', defaultValue: 'No matching results' },
  { attribute: 'maxitems', property: 'maxItems', type: 'number', defaultValue: 8 },
];

defineReactElement<MapElementProps>(
  'rg-map',
  () => import('./components/map/MapElement'),
  mapProps,
);

defineReactElement<UnitMapElementProps>(
  'rg-unit-map',
  () => import('./components/unitMap/UnitMapElement'),
  [
    { attribute: 'unitid', property: 'unitId', type: 'number' },
    { attribute: 'departmentid', property: 'departmentId', type: 'number' },
    { attribute: 'mapheight', property: 'mapHeight', type: 'string', defaultValue: '600px' },
    { attribute: 'strings', property: 'strings', type: 'json', defaultValue: {} },
    { attribute: 'leafletosmurl', property: 'leafletOsmUrl', type: 'string' },
    { attribute: 'mapattribution', property: 'mapAttribution', type: 'string', defaultValue: '' },
    { attribute: 'mapprovider', property: 'mapProvider', type: 'string', defaultValue: '' },
    { attribute: 'mapstyleurl', property: 'mapStyleUrl', type: 'string', defaultValue: '' },
    { attribute: 'mapaccesstoken', property: 'mapAccessToken', type: 'string', defaultValue: '' },
    { attribute: 'maprenderer', property: 'mapRenderer', type: 'string', defaultValue: '' },
    { attribute: 'maplibrestyleurl', property: 'mapLibreStyleUrl', type: 'string', defaultValue: '' },
    { attribute: 'traffic', property: 'traffic', type: 'string', defaultValue: '' },
    { attribute: 'mapconfig', property: 'mapConfig', type: 'json' },
  ],
);

// Shifts workspace (shifts plan SM2 §5.3): strings = the page's ShiftWorkspace resx keys, config = ShiftScheduleClientConfig.
const shiftScheduleProps: readonly PropDefinition[] = [
  { attribute: 'strings', property: 'strings', type: 'json', defaultValue: {} },
  { attribute: 'config', property: 'config', type: 'json', defaultValue: {} },
];

defineReactElement<ShiftsCalendarElementProps>(
  'rg-shifts-calendar',
  () => import('./components/shifts/ShiftsCalendarElement'),
  [...shiftScheduleProps, { attribute: 'shiftid', property: 'shiftId', type: 'number' }],
);

defineReactElement<ScheduleElementProps>('rg-shift-signup-board', () => import('./components/shifts/schedule/SignupBoardElement'), shiftScheduleProps);

defineReactElement<ScheduleElementProps>('rg-shift-my-schedule', () => import('./components/shifts/schedule/MyScheduleElement'), shiftScheduleProps);

defineReactElement<ScheduleElementProps>('rg-shift-approvals', () => import('./components/shifts/schedule/ApprovalsElement'), shiftScheduleProps);

// Shifts workspace W1 (SM2 §5.3): roster board, day view, shift editor, static crews. strings = ShiftWorkspace Board./Day./Editor./Crews. keys.
defineReactElement<RosterBoardElementProps>('rg-shift-roster-board', () => import('./components/shifts/board/RosterBoardElement'), [
  { attribute: 'strings', property: 'strings', type: 'json', defaultValue: {} },
  { attribute: 'date', property: 'date', type: 'string', defaultValue: '' },
  { attribute: 'view', property: 'view', type: 'string', defaultValue: 'day' },
  { attribute: 'shiftid', property: 'shiftId', type: 'number' },
  { attribute: 'groupid', property: 'groupId', type: 'number' },
  { attribute: 'departmentid', property: 'departmentId', type: 'number' },
  { attribute: 'dayurl', property: 'dayUrl', type: 'string', defaultValue: '' },
  { attribute: 'culture', property: 'culture', type: 'string', defaultValue: '' },
]);

defineReactElement<DayViewElementProps>('rg-shift-day-view', () => import('./components/shifts/board/DayViewElement'), [
  { attribute: 'strings', property: 'strings', type: 'json', defaultValue: {} },
  { attribute: 'shiftdayid', property: 'shiftDayId', type: 'number' },
  { attribute: 'departmentid', property: 'departmentId', type: 'number' },
  { attribute: 'boardurl', property: 'boardUrl', type: 'string', defaultValue: '' },
  { attribute: 'culture', property: 'culture', type: 'string', defaultValue: '' },
]);

defineReactElement<ShiftEditorElementProps>('rg-shift-editor', () => import('./components/shifts/board/ShiftEditorElement'), [
  { attribute: 'strings', property: 'strings', type: 'json', defaultValue: {} },
  { attribute: 'initial', property: 'initial', type: 'json', defaultValue: {} },
  { attribute: 'returnurl', property: 'returnUrl', type: 'string', defaultValue: '' },
  { attribute: 'culture', property: 'culture', type: 'string', defaultValue: '' },
]);

defineReactElement<StaticCrewsElementProps>('rg-shift-crews', () => import('./components/shifts/board/StaticCrewsElement'), [
  { attribute: 'strings', property: 'strings', type: 'json', defaultValue: {} },
  { attribute: 'date', property: 'date', type: 'string', defaultValue: '' },
  { attribute: 'departmentid', property: 'departmentId', type: 'number' },
  { attribute: 'culture', property: 'culture', type: 'string', defaultValue: '' },
  { attribute: 'canedit', property: 'canEdit', type: 'boolean', defaultValue: false },
  { attribute: 'editurl', property: 'editUrl', type: 'string', defaultValue: '' },
  { attribute: 'dayurl', property: 'dayUrl', type: 'string', defaultValue: '' },
]);

defineReactElement<OmnibarElementProps>(
  'rg-omnibar',
  () => import('./components/omnibar/OmnibarElement'),
  omnibarProps,
);

defineReactElement<ChatPanelElementProps>(
  'rg-chat',
  () => import('./components/chat/ChatPanelElement'),
  [{ attribute: 'label', property: 'label', type: 'string', defaultValue: 'Chat' }],
);

defineReactElement<AssistantPanelElementProps>(
  'rg-assistant',
  () => import('./components/chat/AssistantPanelElement'),
  [
    { attribute: 'label', property: 'label', type: 'string', defaultValue: 'Assistant' },
    { attribute: 'closelabel', property: 'closeLabel', type: 'string', defaultValue: 'Close' },
  ],
);

defineReactElement<ChatPageElementProps>(
  'rg-chat-page',
  () => import('./components/chat/ChatPageElement'),
  [],
);

defineReactElement<ChatbotElementProps>(
  'rg-chatbot',
  () => import('./components/chat/ChatbotElement'),
  [],
);

defineReactElement<ChatModerationElementProps>(
  'rg-chat-moderation',
  () => import('./components/chat/ChatModerationElement'),
  [{ attribute: 'departmentadmin', property: 'departmentAdmin', type: 'boolean', defaultValue: false }],
);


defineReactElement<import('./components/mapViz/MapVisualizerElement').MapVisualizerElementProps>(
  'rg-map-visualizer',
  () => import('./components/mapViz/MapVisualizerElement'),
  [
    { attribute: 'strings', property: 'strings', type: 'json', defaultValue: {} },
    { attribute: 'tileurl', property: 'tileUrl', type: 'string', defaultValue: '' },
    { attribute: 'attribution', property: 'attribution', type: 'string', defaultValue: '' },
    { attribute: 'maprenderer', property: 'mapRenderer', type: 'string', defaultValue: '' },
    { attribute: 'maplibrestyleurl', property: 'mapLibreStyleUrl', type: 'string', defaultValue: '' },
    { attribute: 'initialid', property: 'initialId', type: 'string', defaultValue: '' },
    { attribute: 'initialtemplate', property: 'initialTemplate', type: 'string', defaultValue: '' },
    { attribute: 'initialcallid', property: 'initialCallId', type: 'number', defaultValue: 0 },
    { attribute: 'mapheight', property: 'mapHeight', type: 'string', defaultValue: '' },
  ],
);

defineReactElement<import('./components/dashboard/DashboardElement').DashboardElementProps>(
  'rg-dashboard',
  () => import('./components/dashboard/DashboardElement'),
  [
    { attribute: 'mode', property: 'mode', type: 'string', defaultValue: 'board' },
    { attribute: 'templateid', property: 'templateId', type: 'string', defaultValue: '' },
    { attribute: 'firstrun', property: 'firstRun', type: 'boolean', defaultValue: false },
    { attribute: 'adpreveal', property: 'adpReveal', type: 'boolean', defaultValue: false },
    { attribute: 'strings', property: 'strings', type: 'json', defaultValue: {} },
    { attribute: 'culture', property: 'culture', type: 'string', defaultValue: '' },
  ],
);

defineReactElement<import('./components/adminAssist/AdminAssistElement').AdminAssistElementProps>(
  'rg-admin-assist',
  () => import('./components/adminAssist/AdminAssistElement'),
  [
    { attribute: 'page', property: 'page', type: 'string', defaultValue: 'wizard' },
    { attribute: 'setup', property: 'setup', type: 'boolean', defaultValue: false },
    { attribute: 'loadinglabel', property: 'loadingLabel', type: 'string' },
    { attribute: 'errorlabel', property: 'errorLabel', type: 'string' },
    { attribute: 'retrylabel', property: 'retryLabel', type: 'string' },
  ],
);

// Browser push, like the phone apps' push, has no setting of its own: every signed-in page keeps this browser
// registered while it has notification permission, and asks for that permission once. What is sent is decided by
// the profile's push preferences on the server, the same as for a phone. Only where the layout configured it.
if (window.rgWebPush) {
  void import('./runtime/webPush').then(({ installSignOutHook, refreshWebPush, askForPermissionOnce }) => {
    installSignOutHook();
    refreshWebPush().catch((error: unknown) => console.warn('Web push: refresh failed', error));
    askForPermissionOnce();
  });
}

// The map kit for server-rendered pages (window.resgrid.maps, maplibre plan section 7.1). This module runs before
// DOMContentLoaded, so page code in $(document).ready can use it; MapLibre itself loads on the first map.
{
  const host = window as unknown as { resgrid?: Record<string, unknown> };
  host.resgrid = host.resgrid ?? {};
  host.resgrid.maps = rgMaps;
}
