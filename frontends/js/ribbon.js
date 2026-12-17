// The ribbon (command bar) of a built-in screen, like the command bar of Dynamics 365: a strip of buttons above the
// list, in groups, each opening a dialog. Buttons come from GET /api/screens/{id}/anchors:
//  - ribbon [{kind: 'tile'|'form', tileId|formId, title, icon, selection, state, dialog, rows}]: the ribbon's own buttons
//  - bannerForms (create forms) under "New", rowForms (edit forms) under "Record" for one ticked row
// The selection rule enables a button: none (always), single (exactly one ticked row), multiple (one or more);
// rows, when given, are the screen rows the button applies to ("shows when", or rows the user may update).
// A tile button opens the tile dialog run for the ticked rows (POST .../ribbon/{id}/run); a form button the form dialog.
// In build mode the ribbon ends with ✨ "New dialog", which asks the copilot for a new button (anchors-wand.js).
// Server strings only enter the DOM as text (h() uses textContent).
import { h, session } from './core.js';
import { t } from './i18n.js';
import { icon } from './tiles-faces.js';
import { openTileDialog } from './tiles-dialog.js';
import { openForm } from './forms-anchors.js';
import {
  selectedIds, onSelection, reloadAnchors, openRibbonWand, ribbonSample, findSlot,
} from './anchors-wand.js';

const MAX_ROWS = 50; // the server binds at most 50 ticked rows

let mounted = null; // {screenId, el, count, buttons: [{btn, item}]}: the ribbon on show

onSelection(() => { if (mounted?.el.isConnected) paintState(); });

/** The ribbon of a screen, or null when it has nothing to offer (no buttons and no ribbon place for this user). */
export function ribbonNode(screenId, resp) {
  const items = itemsOf(resp);
  const canBuild = !!findSlot(resp.slots, 'screen.ribbon') && !!session.me?.canCompose;
  if (!items.length && !canBuild) return null;

  const groups = [
    ['ribbon.groupNew', items.filter((i) => i.selection === 'none' && i.kind === 'form')],
    ['ribbon.groupRecord', items.filter((i) => i.selection === 'single')],
    ['ribbon.groupSelected', items.filter((i) => i.selection === 'multiple')],
    ['ribbon.groupView', items.filter((i) => i.selection === 'none' && i.kind !== 'form')],
  ];
  const buttons = [];
  const el = h('div', { class: 'ribbon', role: 'toolbar', 'aria-label': t('ribbon.label') });
  for (const [label, list] of groups) {
    const extra = label === 'ribbon.groupView' ? [refreshButton(screenId)] : [];
    if (!list.length && !extra.length) continue;
    const group = h('div', { class: 'ribbon-group', role: 'group', 'aria-label': t(label) });
    for (const item of list) {
      const btn = buttonOf(item, screenId);
      buttons.push({ btn, item });
      group.append(btn);
    }
    group.append(...extra);
    el.append(h('div', { class: 'ribbon-section' }, group, h('div', { class: 'ribbon-caption' }, t(label))));
  }
  if (canBuild) {
    el.append(h('button', {
      type: 'button', class: 'ribbon-btn ribbon-wand', title: t('ribbon.addTitle'),
      onclick: () => openRibbonWand(screenId),
    }, h('span', { class: 'ribbon-icon', 'aria-hidden': 'true' }, '✨'), h('span', { class: 'ribbon-text' }, t('ribbon.add'))));
  }
  const count = h('span', { class: 'ribbon-count muted' });
  el.append(count);
  mounted = { screenId, el, count, buttons };
  paintState();
  return el;
}

/** The ribbon's buttons: its own, then the screen's create and edit forms (a form appears once). */
function itemsOf(resp) {
  const own = (Array.isArray(resp.ribbon) ? resp.ribbon : []).filter((b) => b && (b.tileId != null || b.formId != null))
    // A form draft lives in its form dialog until it is added; tile drafts show as dashed buttons.
    .filter((b) => b.kind !== 'form' || b.state === 'saved');
  const forms = (list, selection, iconName) => (Array.isArray(list) ? list : [])
    .filter((f) => f && f.formId != null)
    .map((f) => ({ kind: 'form', formId: f.formId, title: f.title, icon: f.icon || iconName, selection, rows: f.rows, state: 'saved' }));
  const all = [...forms(resp.bannerForms, 'none', 'edit'), ...forms(resp.rowForms, 'single', 'edit'), ...own];
  const seen = new Set();
  return all.map((i) => ({ ...i, selection: ['single', 'multiple'].includes(i.selection) ? i.selection : 'none' }))
    .filter((i) => {
      const key = i.kind === 'form' ? `f${i.formId}` : `t${i.tileId}`;
      if (seen.has(key)) return false;
      seen.add(key);
      return true;
    });
}

function buttonOf(item, screenId) {
  const draft = item.state === 'draft';
  const btn = h('button', {
    type: 'button', class: 'ribbon-btn' + (draft ? ' draft' : ''),
    onclick: () => open(item, screenId),
  },
  h('span', { class: 'ribbon-icon', 'aria-hidden': 'true' }, icon(item.icon)),
  h('span', { class: 'ribbon-text' }, String(item.title ?? '')),
  draft ? h('span', { class: 'anchor-draft-label' }, t('board.draft')) : null);
  return btn;
}

function refreshButton(screenId) {
  return h('button', {
    type: 'button', class: 'ribbon-btn',
    onclick: async () => {
      const { openScreen } = await import('./screens.js');
      openScreen(screenId); // rows and anchors are fetched again
    },
  }, h('span', { class: 'ribbon-icon', 'aria-hidden': 'true' }, '⟳'), h('span', { class: 'ribbon-text' }, t('common.refresh')));
}

/**
 * Whether a button can be used with the ticked rows, and on which rows. A draft that does not fit the ticks opens on
 * the rows it was built on, so it can be tried before it is added.
 */
function stateOf(item, ids) {
  if (item.selection === 'none') return { on: true, rows: [] };
  const sample = item.state === 'draft' && item.kind === 'tile' ? ribbonSample(item.tileId) : null;
  const fallback = (why) => (sample?.length ? { on: true, rows: sample, title: t('ribbon.draftHint') } : { on: false, why });
  if (item.selection === 'single' && ids.length !== 1) return fallback(t('ribbon.needOne'));
  if (item.selection === 'multiple' && ids.length === 0) return fallback(t('ribbon.needSome'));
  if (ids.length > MAX_ROWS) return { on: false, why: t('ribbon.tooMany', { n: MAX_ROWS }) };
  if (Array.isArray(item.rows) && !ids.every((id) => item.rows.some((r) => String(r) === String(id)))) {
    return fallback(t('ribbon.notForRows'));
  }
  return { on: true, rows: ids };
}

function paintState() {
  const ids = selectedIds(mounted.screenId);
  mounted.count.textContent = ids.length ? t('data.selected', { n: ids.length }) : '';
  for (const { btn, item } of mounted.buttons) {
    const s = stateOf(item, ids);
    btn.disabled = !s.on;
    btn.title = s.on ? (s.title ?? String(item.title ?? '')) : s.why;
  }
}

function open(item, screenId) {
  const s = stateOf(item, selectedIds(screenId));
  if (!s.on) return;
  const rows = s.rows.map(Number);
  if (item.kind === 'form') {
    openForm(item.formId, item.selection === 'single' ? rows[0] : null);
    return;
  }
  openTileDialog({
    id: item.tileId,
    ribbon: { screenId, selected: rows },
    onChanged: () => reloadAnchors(screenId),
  });
}
