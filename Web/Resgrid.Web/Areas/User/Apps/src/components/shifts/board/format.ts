/*
 * Department-zone formatting for the board, day view and crews. Departments store a Windows or an IANA zone id; Intl needs IANA, so the
 * common Windows ids are mapped and anything unknown falls back to the browser's zone (the day view says which zone it shows).
 */

const WINDOWS_TO_IANA: Record<string, string> = {
  'Dateline Standard Time': 'Etc/GMT+12',
  'Hawaiian Standard Time': 'Pacific/Honolulu',
  'Alaskan Standard Time': 'America/Anchorage',
  'Pacific Standard Time': 'America/Los_Angeles',
  'US Mountain Standard Time': 'America/Phoenix',
  'Mountain Standard Time': 'America/Denver',
  'Central Standard Time': 'America/Chicago',
  'Canada Central Standard Time': 'America/Regina',
  'Eastern Standard Time': 'America/New_York',
  'US Eastern Standard Time': 'America/Indianapolis',
  'Atlantic Standard Time': 'America/Halifax',
  'Newfoundland Standard Time': 'America/St_Johns',
  'SA Pacific Standard Time': 'America/Bogota',
  'E. South America Standard Time': 'America/Sao_Paulo',
  'GMT Standard Time': 'Europe/London',
  'Greenwich Standard Time': 'Atlantic/Reykjavik',
  'W. Europe Standard Time': 'Europe/Berlin',
  'Central Europe Standard Time': 'Europe/Budapest',
  'Central European Standard Time': 'Europe/Warsaw',
  'Romance Standard Time': 'Europe/Paris',
  'GTB Standard Time': 'Europe/Bucharest',
  'E. Europe Standard Time': 'Europe/Chisinau',
  'FLE Standard Time': 'Europe/Kiev',
  'Israel Standard Time': 'Asia/Jerusalem',
  'South Africa Standard Time': 'Africa/Johannesburg',
  'Russian Standard Time': 'Europe/Moscow',
  'Arabian Standard Time': 'Asia/Dubai',
  'Arab Standard Time': 'Asia/Riyadh',
  'India Standard Time': 'Asia/Calcutta',
  'China Standard Time': 'Asia/Shanghai',
  'Singapore Standard Time': 'Asia/Singapore',
  'Tokyo Standard Time': 'Asia/Tokyo',
  'AUS Eastern Standard Time': 'Australia/Sydney',
  'E. Australia Standard Time': 'Australia/Brisbane',
  'Cen. Australia Standard Time': 'Australia/Adelaide',
  'W. Australia Standard Time': 'Australia/Perth',
  'New Zealand Standard Time': 'Pacific/Auckland',
  UTC: 'UTC',
};

const validZones = new Map<string, boolean>();

function isValidZone(zone: string): boolean {
  const known = validZones.get(zone);
  if (known !== undefined) {
    return known;
  }
  let valid = false;
  try {
    new Intl.DateTimeFormat('en-US', { timeZone: zone }).format(0);
    valid = true;
  } catch {
    valid = false;
  }
  validZones.set(zone, valid);
  return valid;
}

/** An IANA zone for Intl, or undefined (the browser's zone). */
export function ianaZone(zone: string | null | undefined): string | undefined {
  if (!zone) {
    return undefined;
  }
  const mapped = WINDOWS_TO_IANA[zone] ?? zone;
  return isValidZone(mapped) ? mapped : undefined;
}

function locale(culture: string | undefined): string | undefined {
  if (!culture) {
    return undefined;
  }
  try {
    return Intl.DateTimeFormat.supportedLocalesOf([culture]).length > 0 ? culture : undefined;
  } catch {
    return undefined;
  }
}

/** yyyy-MM-dd (department-local, no zone) as a short date. */
export function formatLocalDate(day: string, culture?: string, style: 'short' | 'long' = 'short'): string {
  const [y, m, d] = day.split('-').map((x) => Number(x));
  if (!y || !m || !d) {
    return day;
  }
  const date = new Date(Date.UTC(y, m - 1, d, 12));
  const options: Intl.DateTimeFormatOptions =
    style === 'long'
      ? { weekday: 'long', year: 'numeric', month: 'long', day: 'numeric', timeZone: 'UTC' }
      : { weekday: 'short', month: 'short', day: 'numeric', timeZone: 'UTC' };
  return new Intl.DateTimeFormat(locale(culture), options).format(date);
}

/** A UTC instant as a time of day in the department's zone. */
export function formatTime(iso: string, zone: string | null | undefined, culture?: string): string {
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) {
    return '';
  }
  return new Intl.DateTimeFormat(locale(culture), { hour: '2-digit', minute: '2-digit', timeZone: ianaZone(zone) }).format(date);
}

/** A UTC instant as a short date and time in the department's zone. */
export function formatDateTime(iso: string, zone: string | null | undefined, culture?: string): string {
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) {
    return '';
  }
  return new Intl.DateTimeFormat(locale(culture), {
    month: 'short',
    day: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
    timeZone: ianaZone(zone),
  }).format(date);
}

/** Minutes of the day as a time (for the editor preview), e.g. 420 → 07:00. */
export function formatMinute(minute: number, culture?: string): string {
  const date = new Date(Date.UTC(2000, 0, 1, Math.floor(minute / 60), minute % 60));
  return new Intl.DateTimeFormat(locale(culture), { hour: '2-digit', minute: '2-digit', timeZone: 'UTC' }).format(date);
}

/** Black or white text, whichever reads better on a #rrggbb background; and whether the better one passes 4.5:1. */
export function contrastOn(hex: string | null | undefined): { text: string; ok: boolean } {
  const match = /^#?([0-9a-f]{6})$/i.exec((hex ?? '').trim());
  if (!match) {
    return { text: '#2f4050', ok: true };
  }
  const value = parseInt(match[1], 16);
  const channels = [(value >> 16) & 255, (value >> 8) & 255, value & 255].map((c) => {
    const s = c / 255;
    return s <= 0.03928 ? s / 12.92 : Math.pow((s + 0.055) / 1.055, 2.4);
  });
  const luminance = 0.2126 * channels[0] + 0.7152 * channels[1] + 0.0722 * channels[2];
  const onWhite = (luminance + 0.05) / 0.05;
  const onBlack = 1.05 / (luminance + 0.05);
  return onWhite >= onBlack ? { text: '#000000', ok: onWhite >= 4.5 } : { text: '#ffffff', ok: onBlack >= 4.5 };
}
