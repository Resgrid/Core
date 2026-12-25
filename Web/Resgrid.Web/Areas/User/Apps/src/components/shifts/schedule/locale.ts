// date-fns locales for the calendar (react-big-calendar's date-fns localizer): the languages Resgrid ships. The week start comes from
// the locale (Sunday in en-US, Monday in most of Europe, Saturday in Arabic), so the month grid, the week view and the feed range agree.

import type { Locale } from 'date-fns';
import ar from 'date-fns/locale/ar';
import de from 'date-fns/locale/de';
import el from 'date-fns/locale/el';
import enGB from 'date-fns/locale/en-GB';
import enUS from 'date-fns/locale/en-US';
import es from 'date-fns/locale/es';
import fr from 'date-fns/locale/fr';
import it from 'date-fns/locale/it';
import nl from 'date-fns/locale/nl-BE';
import pl from 'date-fns/locale/pl';
import sv from 'date-fns/locale/sv';
import uk from 'date-fns/locale/uk';

export const DATE_FNS_LOCALES: Record<string, Locale> = {
  'en-US': enUS,
  'en-GB': enGB,
  es,
  sv,
  de,
  fr,
  it,
  nl,
  pl,
  uk,
  ar,
  el,
};

/** The localizer key for a .NET culture name ("es-ES" → "es", "en" → "en-US"); English (US) when unknown. */
export function cultureKey(culture: string | null | undefined): string {
  const name = (culture ?? '').trim();
  if (!name) {
    return 'en-US';
  }
  if (DATE_FNS_LOCALES[name]) {
    return name;
  }
  const language = name.split('-')[0].toLowerCase();
  if (language === 'en') {
    return 'en-US';
  }
  return DATE_FNS_LOCALES[language] ? language : 'en-US';
}

/** 0 Sunday … 6 Saturday. */
export function weekStartFor(culture: string | null | undefined): number {
  const locale = DATE_FNS_LOCALES[cultureKey(culture)];
  const start = locale?.options?.weekStartsOn;
  return typeof start === 'number' ? start : 0;
}

/** The BCP 47 tag for Intl formatting (the page culture when the browser knows it). */
export function intlLocale(culture: string | null | undefined): string {
  const name = (culture ?? '').trim() || 'en-US';
  try {
    return Intl.DateTimeFormat.supportedLocalesOf([name]).length > 0 ? name : 'en-US';
  } catch {
    return 'en-US';
  }
}
