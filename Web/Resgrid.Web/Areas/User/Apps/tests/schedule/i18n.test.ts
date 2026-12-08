// The workspace pages' English fallback text must match ShiftWorkspace.en.resx (the page sends the member's language; a missing key falls
// back to this English), and the translator must fill {0}… in order.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { ENGLISH, makeT } from '../../src/components/shifts/schedule/i18n';

const here = dirname(fileURLToPath(import.meta.url));
const resx = resolve(here, '../../../../../../../Core/Resgrid.Localization/Areas/User/ShiftWorkspace/ShiftWorkspace.en.resx');

function readResx(path: string): Map<string, string> {
  const text = readFileSync(path, 'utf8');
  const entries = new Map<string, string>();
  const pattern = /<data name="([^"]+)"[^>]*>\s*<value>([\s\S]*?)<\/value>/g;
  for (let match = pattern.exec(text); match; match = pattern.exec(text)) {
    const value = match[2].replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&#39;/g, "'").replace(/&amp;/g, '&');
    entries.set(match[1], value);
  }
  return entries;
}

test('every React fallback string is in ShiftWorkspace.en.resx with the same English', () => {
  const english = readResx(resx);
  const missing = Object.keys(ENGLISH).filter((key) => !english.has(key));
  assert.deepEqual(missing, [], 'keys missing from ShiftWorkspace.en.resx');
  const different = Object.entries(ENGLISH).filter(([key, value]) => english.get(key) !== value).map(([key]) => key);
  assert.deepEqual(different, [], 'React English differs from the resx English');
});

test('the page strings win, English fills the gaps, the key shows last', () => {
  const t = makeT({ 'Schedule.Retry': 'Erneut versuchen' });
  assert.equal(t('Schedule.Retry'), 'Erneut versuchen');
  assert.equal(t('Schedule.Cancel'), 'Cancel');
  assert.equal(t('No.Such.Key'), 'No.Such.Key');
});

test('placeholders fill in order and a missing argument stays visible', () => {
  const t = makeT(null);
  assert.equal(t('Coverage.Summary', 1, 2, 3, 4), '1 filled · 2 short · 3 open · 4 people needed');
  assert.equal(t('Approvals.TradeTo', 'Ana'), 'Ana to {1}');
  const arabic = makeT({ 'Schedule.Needed': 'مطلوب {0}' });
  assert.equal(arabic('Schedule.Needed', 3), 'مطلوب 3');
});
