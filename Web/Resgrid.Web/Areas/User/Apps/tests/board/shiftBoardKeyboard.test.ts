// Roster board keyboard mapping (Shifts SM2). Run: node --test --experimental-strip-types tests/board/*.test.ts
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { keyToAction, type KeyContext } from '../../src/components/shifts/board/boardKeyboard.ts';

const idle: KeyContext = { picking: false, onMember: false, dialogOpen: false, canUndo: false };

test('arrows, Home and End move the cursor', () => {
  assert.deepEqual(keyToAction({ key: 'ArrowUp' }, idle), { type: 'moveCursor', direction: 'up' });
  assert.deepEqual(keyToAction({ key: 'ArrowDown' }, idle), { type: 'moveCursor', direction: 'down' });
  assert.deepEqual(keyToAction({ key: 'ArrowLeft' }, idle), { type: 'moveCursor', direction: 'left' });
  assert.deepEqual(keyToAction({ key: 'ArrowRight' }, { ...idle, picking: true }), { type: 'moveCursor', direction: 'right' });
  assert.deepEqual(keyToAction({ key: 'Home' }, idle), { type: 'moveCursor', direction: 'home' });
  assert.deepEqual(keyToAction({ key: 'End' }, idle), { type: 'moveCursor', direction: 'end' });
});

test('Enter and Space pick up a member, and drop while picking', () => {
  assert.deepEqual(keyToAction({ key: 'Enter' }, { ...idle, onMember: true }), { type: 'pickAtCursor' });
  assert.deepEqual(keyToAction({ key: ' ' }, { ...idle, onMember: true }), { type: 'pickAtCursor' });
  assert.equal(keyToAction({ key: 'Enter' }, idle), null);
  assert.deepEqual(keyToAction({ key: 'Enter' }, { ...idle, picking: true }), { type: 'drop' });
  assert.deepEqual(keyToAction({ key: ' ' }, { ...idle, picking: true, onMember: true }), { type: 'drop' });
});

test('Escape cancels only while picking', () => {
  assert.deepEqual(keyToAction({ key: 'Escape' }, { ...idle, picking: true }), { type: 'cancel' });
  assert.deepEqual(keyToAction({ key: 'Esc' }, { ...idle, picking: true }), { type: 'cancel' });
  assert.equal(keyToAction({ key: 'Escape' }, idle), null);
});

test('Delete and Backspace remove the focused member, not while picking', () => {
  assert.deepEqual(keyToAction({ key: 'Delete' }, { ...idle, onMember: true }), { type: 'requestRemove' });
  assert.deepEqual(keyToAction({ key: 'Backspace' }, { ...idle, onMember: true }), { type: 'requestRemove' });
  assert.equal(keyToAction({ key: 'Delete' }, idle), null);
  assert.equal(keyToAction({ key: 'Delete' }, { ...idle, onMember: true, picking: true }), null);
});

test('Ctrl/Cmd+Z undoes when there is something to undo', () => {
  assert.deepEqual(keyToAction({ key: 'z', ctrlKey: true }, { ...idle, canUndo: true }), { type: 'undo' });
  assert.deepEqual(keyToAction({ key: 'Z', metaKey: true }, { ...idle, canUndo: true }), { type: 'undo' });
  assert.equal(keyToAction({ key: 'z', ctrlKey: true }, idle), null);
  assert.equal(keyToAction({ key: 'z', ctrlKey: true }, { ...idle, canUndo: true, picking: true }), null);
  // other modified keys are left to the browser
  assert.equal(keyToAction({ key: 'ArrowRight', ctrlKey: true }, idle), null);
});

test('nothing while a dialog has the keyboard or Alt is held; unknown keys are ignored', () => {
  assert.equal(keyToAction({ key: 'ArrowDown' }, { ...idle, dialogOpen: true }), null);
  assert.equal(keyToAction({ key: 'Enter' }, { ...idle, onMember: true, dialogOpen: true }), null);
  assert.equal(keyToAction({ key: 'ArrowDown', altKey: true }, idle), null);
  assert.equal(keyToAction({ key: 'a' }, idle), null);
  assert.equal(keyToAction({ key: 'Tab' }, idle), null);
});
