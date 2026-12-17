// ✨ wand: the build layer of the built-in screens. It decorates a shown screen with anchor points (row end,
// column header, screen title, selection bar, menu section) taken from GET /api/screens/{id}/anchors, and opens the
// wand dialog, which asks the copilot for an anchored item (POST /api/copilot/anchor). Rendering anchored items in
// place (badges, row panels, drafts) is N7's job (anchors-render.js) and plugs in through registerAnchorRenderers().
//
// Hook API for N7 (anchors-render.js):
//   registerAnchorRenderers({
//     onScreenLoaded(screenId, anchorsResponse, tableEl, root), // after each decoration of a built screen (also on re-render)
//     anchorDraft(response, anchor),  // on 200 from POST /api/copilot/anchor; true = drawn in place (the dialog closes),
//                                     // false = the dialog shows its own draft summary (Add / Discard)
//     onMenuLoaded(menuAnchors),      // {key, slots, items} from GET /api/menu/anchors, after each load
//     onSelectionBar(bar, info),      // the selection bar of the screen on show, after each change of the ticks
//                                     // info = {screenId, rowIds, selectionActions}
//   })
//   lastAnchors(screenId)  -> last GET /api/screens/{id}/anchors answer for this user and language, or null
//   findSlot(slots, target, field?) -> slot of a response, or null
//   reloadAnchors(screenId)   -> fetches the screen's anchors again and re-renders the screen on show
//   repaintScreen(screenId)   -> re-renders the screen on show from memory (no request), if it is that screen
//   shownScreen()             -> {screenId, root} of the screen on show, or null
//
// DOM left for N7: table[data-row] on each tbody tr (value = row _id); th/td[data-field] on columns;
// td.anchor-cell at the end of each row; h2.panel-title (the screen title); div.selection-bar above .table-wrap.
// Server strings only ever enter the DOM as text (h() uses textContent).
import { api, h, friendlyError, toast, session, ApiError } from './core.js';
import { t, getLang } from './i18n.js';
import { openFormDialog } from './forms-dialog.js';
import { openTileDialog } from './tiles-dialog.js';

const BUILD_KEY = 'alive.build';
const WAND = '✨';
const ROW_TARGETS = ['screen.row.detail', 'screen.row.action'];

const renderers = { onScreenLoaded: null, anchorDraft: null, onMenuLoaded: null, onSelectionBar: null };
const cache = new Map();   // screenId -> { key, data }; key = login|lang, so a user or language switch refetches
let menuCache = null;      // { key, slots, items }: GET /api/menu/anchors (the menu target's slots and the anchored menu items)
let probing = null;        // key of a menu probe in flight
let attached = null;       // the screen on show: { screenId, title, root, columns, rowsById, slots, rerender }
let selBar = null;         // the selection toolbar of the screen on show
let selection = { screenId: null, ids: new Set() }; // ticked rows of one screen (kept while the screen is shown)
const buildListeners = new Set();
const selectionListeners = new Set();
const ribbonSamples = new Map(); // login|lang|tile id -> the rows a ribbon draft was built on (its dialog opens with them)
let build = localStorage.getItem(BUILD_KEY) === '1';

// ---------- public API ----------

export function registerAnchorRenderers({ onScreenLoaded, anchorDraft, onMenuLoaded, onSelectionBar } = {}) {
  if (onScreenLoaded) renderers.onScreenLoaded = onScreenLoaded;
  if (anchorDraft) renderers.anchorDraft = anchorDraft;
  if (onMenuLoaded) renderers.onMenuLoaded = onMenuLoaded;
  if (onSelectionBar) renderers.onSelectionBar = onSelectionBar;
}

export function lastAnchors(screenId) {
  const hit = cache.get(screenId);
  return hit && hit.key === contextKey() ? hit.data : null;
}

export function findSlot(slots, target, field) {
  return (slots || []).find((s) => s.target === target && (field === undefined || s.field === field)) || null;
}

export function isBuildMode() { return build; }

/** The screen on show (its panel is in the page), or null. */
export function shownScreen() {
  return attached && attached.root.isConnected ? { screenId: attached.screenId, root: attached.root } : null;
}

/** Re-renders the screen on show from memory (its anchors are the last answer). */
export function repaintScreen(screenId) {
  if (attached?.screenId === screenId && attached.root.isConnected) attached.rerender?.();
}

/** Fetches the anchors of a screen again (after an add, a discard, a run or a remove), then re-renders it. */
export async function reloadAnchors(screenId) {
  await loadAnchors(screenId, true);
  repaintScreen(screenId);
}

/** Calls fn(on) after the "Build here" switch changes. Returns an unsubscribe function. */
export function onBuildModeChange(fn) {
  buildListeners.add(fn);
  return () => buildListeners.delete(fn);
}

/** The ticked rows of the screen on show (ids, in ticking order). */
export function selectedIds(screenId) {
  return selection.screenId === screenId ? [...selection.ids] : [];
}

/** Calls fn() after each change of the ticked rows and after each decoration of a screen. Returns an unsubscribe. */
export function onSelection(fn) {
  selectionListeners.add(fn);
  return () => selectionListeners.delete(fn);
}

/** The rows a ribbon draft was built on (null when unknown, e.g. after a reload). */
export function ribbonSample(tileId) {
  return ribbonSamples.get(`${contextKey()}|${Number(tileId)}`) ?? null;
}

/** The ribbon's ✨: the wand for a new ribbon button on the screen on show. */
export function openRibbonWand(screenId) {
  if (attached?.screenId !== screenId || !attached.root.isConnected) return;
  openWandDialog(placeOf(attached, 'ribbon'));
}

function fireSelection() {
  for (const fn of selectionListeners) {
    try { fn(); } catch (e) { console.error('anchors: selection listener failed', e); }
  }
}

/** A screen whose ribbon has commands for ticked rows always shows its checkboxes (like a Dynamics grid). */
function needsTicks(screenId) {
  const data = lastAnchors(screenId);
  if (!data) return false;
  const ribbon = Array.isArray(data.ribbon) ? data.ribbon : [];
  return ribbon.some((b) => b.selection && b.selection !== 'none')
    || (Array.isArray(data.rowForms) && data.rowForms.length > 0);
}

/**
 * The ticked rows of a screen, for table.js checkboxes. Checkboxes show in build mode or while rows are ticked;
 * null means no checkboxes. Ticks of another screen are dropped, ticks of rows no longer in the result are pruned.
 */
export function selectionFor(screenId, rows) {
  if (selection.screenId !== screenId) selection = { screenId, ids: new Set() };
  const live = new Set(rows.map((r) => r._id));
  for (const id of [...selection.ids]) if (!live.has(id)) selection.ids.delete(id);
  if (!build && selection.ids.size === 0 && !needsTicks(screenId)) return null;
  return { ids: selection.ids, onChange: onSelectionChange };
}

/**
 * Decorates a built screen after its panel is in the DOM. root: the panel; result: the screen run (rows, columns).
 * refresh: fetch the anchors again (on open); otherwise the last answer is reused (re-render after a toggle).
 * rerender(): re-renders the panel from memory (the checkboxes change with build mode and with the selection).
 */
export async function attachScreen({ screenId, title, root, result, refresh = false, rerender = null }) {
  const view = {
    screenId,
    title: title ?? '',
    root,
    columns: result.columns || [],
    rowsById: new Map(result.rows.map((r) => [String(r._id), r])),
    rerender,
    slots: [],
    selectionActions: [],
  };
  attached = view;
  selBar = null;
  try {
    const resp = await loadAnchors(screenId, refresh);
    if (attached !== view || !root.isConnected || !resp) return;
    view.slots = Array.isArray(resp.slots) ? resp.slots : [];
    view.selectionActions = Array.isArray(resp.selectionActions) ? resp.selectionActions : [];
    // The first answer may show that the ribbon needs ticks: draw the checkboxes (once; the next pass has them).
    if (rerender && needsTicks(screenId) && root.querySelector('table') && !root.querySelector('td.check')) {
      rerender();
      return;
    }
    decorate(view);
    decorateMenu();
    updateSelectionBar();
    fireSelection();
    try {
      renderers.onScreenLoaded?.(screenId, resp, root.querySelector('table'), root);
    } catch (e) { console.error('anchors: onScreenLoaded failed', e); }
  } catch (e) {
    console.error('anchors: decoration failed', e);
  }
}

// ---------- build switch ----------

function paintBuildMode() {
  document.body.classList.toggle('build-mode', build);
  const btn = document.getElementById('build-toggle');
  if (btn) {
    btn.classList.toggle('on', build);
    btn.setAttribute('aria-pressed', String(build));
  }
}

function setBuildMode(on) {
  build = on;
  localStorage.setItem(BUILD_KEY, on ? '1' : '0');
  paintBuildMode();
  for (const fn of buildListeners) fn(build);
}

// ---------- anchors answer ----------

function contextKey() {
  return `${session.login}|${getLang()}`;
}

async function loadAnchors(screenId, refresh) {
  const key = contextKey();
  const hit = cache.get(screenId);
  if (!refresh && hit?.key === key) return hit.data;
  try {
    const data = await api('GET', `/api/screens/${encodeURIComponent(screenId)}/anchors`);
    cache.set(screenId, { key, data });
    return data;
  } catch {
    // Endpoint missing or failing: the screen shows no wands and nothing breaks.
    cache.delete(screenId);
    return null;
  }
}

// ---------- decoration of a built screen ----------

function pointButton(onClick) {
  return h('button', {
    type: 'button',
    class: 'anchor-point',
    title: t('wand.open'),
    'aria-label': t('wand.open'),
    onclick: (ev) => { ev.stopPropagation(); onClick(); },
  }, WAND);
}

function decorate(view) {
  const { root, slots } = view;
  if (findSlot(slots, 'screen.banner')) {
    root.querySelector('.panel-title')?.append(pointButton(() => openWandDialog(placeOf(view, 'banner'))));
  }
  const table = root.querySelector('table');
  if (!table) return;

  for (const th of table.querySelectorAll('thead th[data-field]')) {
    const field = th.dataset.field;
    if (!findSlot(slots, 'screen.column', field)) continue;
    th.classList.add('anchorable');
    th.append(pointButton(() => openWandDialog(placeOf(view, 'column', { field }))));
  }

  if (slots.some((s) => ROW_TARGETS.includes(s.target))) {
    table.querySelector('thead tr')?.append(h('th', { class: 'anchor-head' }));
    for (const tr of table.querySelectorAll('tbody tr[data-row]')) {
      const row = view.rowsById.get(tr.dataset.row);
      if (!row) continue;
      tr.append(h('td', { class: 'anchor-cell anchorable' }, pointButton(() => openWandDialog(placeOf(view, 'row', { row })))));
    }
  }
}

function rowLabelOf(row, columns) {
  const col = columns.find((c) => c.type === 'text') ?? columns[0];
  const v = col ? row[col.field] : undefined;
  return v == null || v === '' ? `#${row._id}` : String(v);
}

function placeOf(view, kind, extra = {}) {
  const base = { screenId: view.screenId, screenTitle: view.title, slots: view.slots };
  switch (kind) {
    case 'row':
      return { ...base, kind, rowId: extra.row._id, rowLabel: rowLabelOf(extra.row, view.columns) };
    case 'column': {
      const col = view.columns.find((c) => c.field === extra.field);
      return { ...base, kind, field: extra.field, fieldLabel: col?.label ?? extra.field };
    }
    case 'selection':
      return { ...base, kind, rowIds: [...selection.ids] };
    case 'ribbon': {
      // The selection rule starts from the ticks: none, one row, or several.
      const rowIds = [...selection.ids];
      const allowed = (findSlot(view.slots, 'screen.ribbon', 'single') ? ['none', 'single', 'multiple'] : ['none']);
      const wanted = rowIds.length === 0 ? 'none' : rowIds.length === 1 ? 'single' : 'multiple';
      return { ...base, kind, rowIds, selection: allowed.includes(wanted) ? wanted : 'none', selections: allowed };
    }
    default:
      return { ...base, kind: 'banner' };
  }
}

// ---------- selection bar ----------

function onSelectionChange() {
  updateSelectionBar();
  fireSelection();
  // Unticking the last row outside build mode removes the checkboxes again.
  if (!build && selection.ids.size === 0 && !needsTicks(attached?.screenId)) attached?.rerender?.();
}

function updateSelectionBar() {
  const view = attached;
  const n = selection.ids.size;
  const slot = view && selection.screenId === view.screenId ? findSlot(view.slots, 'screen.selection') : null;
  if (!view || !slot || n === 0 || !view.root.isConnected) {
    selBar?.remove();
    selBar = null;
    return;
  }
  if (!selBar) {
    const wrap = view.root.querySelector('.table-wrap');
    if (!wrap) return;
    selBar = h('div', { class: 'selection-bar' },
      h('span', { class: 'sel-count' }),
      pointButton(() => openWandDialog(placeOf(view, 'selection'))));
    wrap.before(selBar);
  }
  selBar.querySelector('.sel-count').textContent = t('data.selected', { n });
  try {
    renderers.onSelectionBar?.(selBar, { screenId: view.screenId, rowIds: [...selection.ids], selectionActions: view.selectionActions });
  } catch (e) { console.error('anchors: onSelectionBar failed', e); }
}

// ---------- menu section headers ----------

function textOf(el) {
  return [...el.childNodes].filter((n) => n.nodeType === Node.TEXT_NODE).map((n) => n.textContent).join('').trim();
}

function decorateMenu() {
  const menu = document.getElementById('menu');
  if (!menu) return;
  const slots = menuCache?.key === contextKey() ? menuCache.slots : null;
  if (!findSlot(slots, 'menu')) return;
  for (const head of menu.querySelectorAll('h3')) {
    if (head.querySelector('.anchor-point')) continue;
    const section = head.dataset.section ?? textOf(head);
    const sectionLabel = textOf(head);
    head.append(pointButton(() => openWandDialog({ kind: 'menu', screenId: null, screenTitle: '', slots, section, sectionLabel })));
  }
}

/**
 * The menu target is not screen-bound: GET /api/menu/anchors gives its slots (the section buttons here) and the
 * anchored menu items (drawn by anchors-render.js through onMenuLoaded). Kept per user and language.
 */
async function loadMenu(refresh) {
  const key = contextKey();
  if (!refresh) {
    if (menuCache?.key === key) return menuCache;
    if (probing === key) return null;
  }
  probing = key;
  let data = null;
  try {
    data = await api('GET', '/api/menu/anchors');
  } catch {
    data = null;
  }
  if (probing === key) probing = null;
  if (!data) return null;
  menuCache = {
    key,
    slots: Array.isArray(data.slots) ? data.slots : [],
    items: Array.isArray(data.items) ? data.items : [],
  };
  decorateMenu();
  try {
    renderers.onMenuLoaded?.(menuCache);
  } catch (e) { console.error('anchors: onMenuLoaded failed', e); }
  return menuCache;
}

function probeMenu() {
  loadMenu(false);
}

/** After a menu item was added, discarded or removed: the menu items are fetched again and repainted. */
export function reloadMenu() {
  return loadMenu(true);
}

function installMenu() {
  const menu = document.getElementById('menu');
  if (!menu) return;
  new MutationObserver(() => { decorateMenu(); probeMenu(); }).observe(menu, { childList: true });
}

// ---------- copilot calls: cancelable, with a progress box ----------

/**
 * POST with an AbortController. Same headers and errors as api() in core.js (which takes no signal): the call can be
 * cancelled, and after a cancel its late answer is never read.
 */
function postCancelable(path, body) {
  const ctl = new AbortController();
  const promise = (async () => {
    const headers = { 'X-Lang': getLang(), 'Content-Type': 'application/json' };
    if (session.login) headers['X-User'] = session.login;
    let res;
    try {
      res = await fetch(path, { method: 'POST', headers, body: JSON.stringify(body), signal: ctl.signal });
    } catch (e) {
      if (ctl.signal.aborted) throw e;
      throw new ApiError(0, { message: t('err.network') });
    }
    const text = await res.text();
    const isJson = (res.headers.get('content-type') || '').includes('json');
    let data = null;
    if (text && isJson) {
      try { data = JSON.parse(text); } catch { data = null; }
    }
    if (!res.ok) throw new ApiError(res.status, data || { message: text });
    return data;
  })();
  return { promise, signal: ctl.signal, cancel: () => ctl.abort() };
}

/** Spinner, the elapsed seconds, a hint after 10 s and a Cancel button. stop() ends the counter. */
function progressBox(kind, onCancel) {
  const started = Date.now();
  const label = h('span', { class: 'wand-elapsed' });
  const hint = h('div', { class: 'muted wand-slow' }, t('wand.slowHint'));
  const tick = () => {
    const s = Math.floor((Date.now() - started) / 1000);
    label.textContent = t(kind === 'form' ? 'wand.progressForm' : 'wand.progressTile', { s });
    hint.hidden = s < 10;
  };
  tick();
  const timer = setInterval(tick, 1000);
  const node = h('div', { class: 'compose-progress wand-progress', role: 'status' },
    h('div', { class: 'row' },
      h('span', { class: 'spinner', 'aria-hidden': 'true' }),
      label,
      h('button', { type: 'button', class: 'small', onclick: onCancel }, t('common.cancel'))),
    hint);
  return { node, stop: () => clearInterval(timer) };
}

function cancelledNote() {
  return h('div', { class: 'notice' }, t('wand.cancelled'));
}

// ---------- form copilot (POST /api/copilot/form) ----------

/** The form choice is offered where the server builds forms: a row ⋯ menu, the banner above a list, the menu. */
function formCapable(place) {
  if (place.kind === 'ribbon') return place.selection !== 'multiple';
  return place.kind === 'banner' || place.kind === 'menu'
    || (place.kind === 'row' && !!findSlot(place.slots, 'screen.row.action'));
}

/** The anchor of POST /api/copilot/form: the place and, for a row, the row the user opened. */
function formAnchorOf(place) {
  switch (place.kind) {
    case 'row': return { target: 'screen.row.action', screen: place.screenId, rowId: place.rowId };
    case 'banner': return { target: 'screen.banner', screen: place.screenId };
    case 'ribbon': return { target: 'screen.ribbon', screen: place.screenId, selection: place.selection, rowIds: place.rowIds };
    // The menu has no screen of its own; the server takes the root entity from the screen on show.
    case 'menu': return { target: 'menu', screen: shownScreen()?.screenId ?? null, section: place.section };
    default: return { target: 'board', screen: null };
  }
}

function formSuggestionKeys(place) {
  if (place.kind === 'ribbon') return place.selection === 'single' ? ['wand.fsRow1', 'wand.fsRow2'] : ['wand.fsBanner1', 'wand.fsBanner2'];
  switch (place.kind) {
    case 'row': return ['wand.fsRow1', 'wand.fsRow2'];
    case 'banner': return ['wand.fsBanner1', 'wand.fsBanner2'];
    default: return ['wand.fsMenu1', 'wand.fsMenu2'];
  }
}

/** After a form was added: its place is fetched again and repainted (row menu and banner, or the menu forms). */
function afterFormSaved(meta) {
  const anchor = meta?.anchor ?? {};
  if (anchor.target === 'menu') reloadMenu();
  else if (anchor.screen) reloadAnchors(anchor.screen);
  window.dispatchEvent(new Event('forms:changed'));
}

// ---------- the wand dialog ----------

const pickRowTarget = (place) => (place.kind === 'row'
  ? (findSlot(place.slots, 'screen.row.detail') ? 'screen.row.detail' : 'screen.row.action')
  : null);

function currentSlot(place, rowTarget) {
  switch (place.kind) {
    case 'row': return findSlot(place.slots, rowTarget);
    case 'column': return findSlot(place.slots, 'screen.column', place.field);
    case 'banner': return findSlot(place.slots, 'screen.banner');
    case 'selection': return findSlot(place.slots, 'screen.selection');
    case 'ribbon': return findSlot(place.slots, 'screen.ribbon', place.selection);
    case 'menu': return findSlot(place.slots, 'menu');
    default: return null;
  }
}

/** The context chip's removal: row, column and selection fall back to the screen, the screen to the board. */
function fallbackPlace(place) {
  if (['row', 'column', 'selection', 'ribbon'].includes(place.kind) && findSlot(place.slots, 'screen.banner')) {
    return { ...place, kind: 'banner' };
  }
  return { kind: 'board', slots: [] };
}

function chipText(place) {
  switch (place.kind) {
    case 'row': return `${t('wand.list', { title: place.screenTitle })} › ${t('wand.row', { label: place.rowLabel })}`;
    case 'column': return t('wand.column', { label: place.fieldLabel });
    case 'banner': return t('wand.screen', { title: place.screenTitle });
    case 'selection': return t('wand.selectedChip', { n: place.rowIds.length });
    case 'ribbon': return t('wand.ribbon', { title: place.screenTitle });
    case 'menu': return t('wand.menu', { section: place.sectionLabel ?? place.section });
    default: return t('wand.board');
  }
}

/** The anchor object of POST /api/copilot/anchor (the server re-binds rows and checks the screen itself). */
function anchorOf(place, rowTarget) {
  switch (place.kind) {
    case 'row': return { target: rowTarget, screen: place.screenId, rowId: place.rowId };
    case 'column': return { target: 'screen.column', screen: place.screenId, field: place.field };
    case 'banner': return { target: 'screen.banner', screen: place.screenId };
    case 'selection': return { target: 'screen.selection', screen: place.screenId, rowIds: place.rowIds };
    case 'ribbon': return { target: 'screen.ribbon', screen: place.screenId, selection: place.selection, rowIds: place.rowIds };
    case 'menu': return { target: 'menu', screen: null, section: place.section };
    default: return { target: 'board', screen: null };
  }
}

function errorBox(e) {
  // 403, 404 and 409 carry the server's sentence (a place that refuses, a full place, a missing screen).
  if (e instanceof ApiError && [403, 404, 409].includes(e.status) && e.body?.message) {
    return h('div', { class: 'notice error' }, String(e.body.message));
  }
  if (e instanceof ApiError && e.status === 422 && e.reasons.length) {
    return h('div', { class: 'reasons' },
      h('div', { class: 'reasons-title' }, t('wand.reasonsTitle')),
      h('ul', {}, e.reasons.map((r) => h('li', {}, String(r)))),
      h('div', { class: 'muted' }, t('wand.reasonsHint')));
  }
  if (e instanceof ApiError && e.status === 502) {
    return h('div', { class: 'notice warn' }, t('err.502'), ' ', t('wand.retryHint'));
  }
  return h('div', { class: 'notice error' }, friendlyError(e));
}

// Words that ask to change data (add, create, edit, request): the ribbon's "let the copilot decide" tries a form first.
const WRITE_WORDS = /(dodaj|dodawan|utw[oó]rz|now[yaeiy]|zmie[nń]|edytuj|popraw|zg[lł]o[sś]|wpisz|zapisz|uzupe[lł]n|\badd|creat|\bnew\b|edit|chang|updat|request|register|fill)/i;

/** "Here you can": what the role may read, add, change and do around the screen (GET .../anchors capabilities). */
function capabilitiesBox(screenId) {
  const caps = lastAnchors(screenId)?.capabilities;
  if (!caps) return null;
  const line = (key, list) => (Array.isArray(list) && list.length
    ? h('li', {}, t(key, { list: list.map(String).join(', ') })) : null);
  const items = [line('wand.canRead', caps.read), line('wand.canCreate', caps.create),
    line('wand.canUpdate', caps.update), line('wand.canActions', caps.actions)].filter(Boolean);
  if (!items.length) return null;
  return h('details', { class: 'wand-caps' }, h('summary', {}, t('wand.canHere')), h('ul', {}, items));
}

function openWandDialog(place) {
  // kind: tile | form | auto (ribbon only: the copilot picks a form for words that change data, else a dialog)
  const state = { place, rowTarget: pickRowTarget(place), kind: place.kind === 'ribbon' ? 'auto' : 'tile', busy: false };

  const textarea = h('textarea', { rows: 3, maxlength: '500', placeholder: t('wand.placeholder') });
  const ctxBox = h('div', { class: 'wand-ctx' });
  const kindBox = h('div', { class: 'wand-choice wand-kind' });
  const choiceBox = h('div', { class: 'wand-choice' });
  const suggBox = h('div', { class: 'wand-sugg' });
  const button = h('button', { class: 'primary', type: 'button' }, t('wand.build'));
  const closeBtn = h('button', { class: 'icon-btn', type: 'button', 'aria-label': t('common.close'), title: t('common.close') }, '✕');
  const form = h('div', { class: 'wand-form' }, kindBox, choiceBox, suggBox, textarea, h('div', { class: 'row' }, button));
  const out = h('div', { class: 'wand-out' });
  const dlg = h('dialog', { class: 'wand-dialog' },
    h('div', { class: 'dlg-inner' },
      h('div', { class: 'dlg-head' },
        h('span', { class: 'wand-icon', 'aria-hidden': 'true' }, WAND),
        h('h2', {}, t('wand.open')),
        closeBtn),
      h('div', { class: 'dlg-body' },
        ctxBox,
        h('p', { class: 'muted wand-hint' }, t(place.kind === 'ribbon' ? 'wand.whatFirst' : 'wand.hint')),
        place.kind === 'ribbon' ? capabilitiesBox(place.screenId) : null,
        form,
        out)));

  function setPlace(next) {
    state.place = next;
    state.rowTarget = pickRowTarget(next);
    if (!formCapable(next) && state.kind === 'form') state.kind = next.kind === 'ribbon' ? 'auto' : 'tile';
    renderAll();
  }

  function labelFor() {
    return state.kind === 'form' && formCapable(state.place) ? t('wand.buildForm') : t('wand.build');
  }

  /** The kinds to try, in order: one for a chosen kind; for "auto", a form first when the words change data. */
  function kindsToTry(intent) {
    if (state.kind !== 'auto') return [state.kind === 'form' && formCapable(state.place) ? 'form' : 'tile'];
    if (!formCapable(state.place)) return ['tile'];
    return WRITE_WORDS.test(intent) ? ['form', 'tile'] : ['tile', 'form'];
  }

  function renderKind() {
    const ribbon = state.place.kind === 'ribbon';
    if (!formCapable(state.place) && !ribbon) { kindBox.replaceChildren(); return; }
    const option = (kind, label) => h('button', {
      type: 'button',
      'aria-pressed': String(state.kind === kind),
      onclick: () => { state.kind = kind; renderAll(); },
    }, label);
    kindBox.replaceChildren(
      h('span', { class: 'muted' }, t('wand.kindLabel')),
      ribbon ? option('auto', t('wand.kindAuto')) : null,
      option('tile', t(ribbon ? 'wand.kindDialog' : 'wand.kindTile')),
      formCapable(state.place) ? option('form', t('wand.kindForm')) : null);
  }

  function renderCtx() {
    const place = state.place;
    const chip = h('span', { class: 'wand-chip' }, chipText(place));
    if (place.kind !== 'board') {
      const fallback = fallbackPlace(place);
      chip.append(h('button', {
        type: 'button', 'aria-label': t('wand.removeContext'), title: t('wand.removeContext'),
        onclick: () => setPlace(fallback),
      }, '✕'));
    }
    ctxBox.replaceChildren(chip);
  }

  function renderChoice() {
    const place = state.place;
    if (place.kind === 'ribbon') {
      // The enable rule of the button: always, for one ticked row, for the ticked rows.
      const option = (sel, label) => h('button', {
        type: 'button',
        'aria-pressed': String(place.selection === sel),
        onclick: () => setPlace({ ...place, selection: sel }),
      }, label);
      const labels = { none: t('wand.selNone'), single: t('wand.selSingle'), multiple: t('wand.selMultiple') };
      choiceBox.replaceChildren(h('span', { class: 'muted' }, t('wand.selLabel')),
        ...(place.selections || ['none']).map((s) => option(s, labels[s])));
      return;
    }
    const both = place.kind === 'row'
      && findSlot(place.slots, 'screen.row.detail') && findSlot(place.slots, 'screen.row.action');
    // A form always goes to the row menu, so the panel-or-action choice is for tiles only.
    if (!both || state.kind === 'form') { choiceBox.replaceChildren(); return; }
    const option = (target, label) => h('button', {
      type: 'button',
      'aria-pressed': String(state.rowTarget === target),
      onclick: () => { state.rowTarget = target; renderChoice(); renderSuggestions(); },
    }, label);
    choiceBox.replaceChildren(
      h('span', { class: 'muted' }, t('wand.rowChoice')),
      option('screen.row.detail', t('wand.rowDetail')),
      option('screen.row.action', t('wand.rowAction')));
  }

  function renderSuggestions() {
    if (state.kind === 'form' && formCapable(state.place) && state.place.kind !== 'ribbon') {
      const forms = formSuggestionKeys(state.place).map((k) => t(k));
      suggBox.replaceChildren(
        h('div', { class: 'muted' }, t('wand.suggestions')),
        h('div', { class: 'row chips' }, forms.map((s) => h('button', {
          type: 'button', class: 'chip',
          onclick: () => { textarea.value = s; textarea.focus(); },
        }, s))));
      return;
    }
    const slot = currentSlot(state.place, state.rowTarget);
    const list = (Array.isArray(slot?.suggestions) ? slot.suggestions : []).filter((s) => typeof s === 'string');
    if (!list.length) { suggBox.replaceChildren(); return; }
    suggBox.replaceChildren(
      h('div', { class: 'muted' }, t('wand.suggestions')),
      h('div', { class: 'row chips' }, list.map((s) => h('button', {
        type: 'button', class: 'chip',
        onclick: () => { textarea.value = s; textarea.focus(); },
      }, s))));
  }

  function renderAll() {
    renderCtx();
    renderKind();
    renderChoice();
    renderSuggestions();
    if (!state.busy) button.textContent = labelFor();
  }

  function setBusy(on) {
    state.busy = on;
    button.disabled = on;
    textarea.disabled = on;
    closeBtn.disabled = on;
    // Every choice is frozen while the copilot works: the reasons and retries must match the place that was tried.
    for (const b of [...kindBox.querySelectorAll('button'), ...choiceBox.querySelectorAll('button'), ...ctxBox.querySelectorAll('button')]) b.disabled = on;
    button.textContent = on ? t('wand.building') : labelFor();
  }

  /** No renderer registered for drafts: the draft summary with Add (save) and Discard (delete) in the dialog. */
  function showDraft(resp) {
    const tile = resp?.tile ?? {};
    const add = h('button', { class: 'primary', type: 'button', onclick: async () => {
      try {
        await api('POST', `/api/tiles/${tile.id}/save`, {});
        toast(t('wand.added'));
        dlg.close();
      } catch (e) { toast(friendlyError(e), true); }
    } }, t('wand.add'));
    const discard = h('button', { class: 'danger', type: 'button', onclick: async () => {
      try {
        await api('DELETE', `/api/tiles/${tile.id}`);
        toast(t('wand.discarded'));
        form.hidden = false;
        out.replaceChildren();
        textarea.focus();
      } catch (e) { toast(friendlyError(e), true); }
    } }, t('wand.discard'));
    form.hidden = true;
    out.replaceChildren(h('div', { class: 'wand-draft' },
      h('div', { class: 'notice ok' }, t('wand.draftReady')),
      h('div', { class: 'wand-draft-title' },
        h('strong', {}, String(tile.title ?? '')),
        h('span', { class: 'badge' }, t(tile.state === 'draft' ? 'board.draft' : 'board.saved'))),
      h('div', { class: 'muted' }, t('wand.draftNotice')),
      h('div', { class: 'row' }, add, discard)));
  }

  /** One copilot call with the progress box and Cancel. Resolves to {value}, {failure} or {cancelled}. */
  async function runBuild(kind, path, body) {
    const call = postCancelable(path, body);
    const prog = progressBox(kind, () => call.cancel());
    out.replaceChildren(prog.node);
    setBusy(true);
    try {
      return { value: await call.promise };
    } catch (e) {
      // A cancelled call is dropped: its late answer is never read.
      return call.signal.aborted ? { cancelled: true } : { failure: e };
    } finally {
      prog.stop();
      setBusy(false);
    }
  }

  async function build() {
    if (state.busy) return;
    const intent = textarea.value.trim();
    if (!intent) {
      out.replaceChildren(h('div', { class: 'notice' }, t('compose.empty')));
      return;
    }
    const kinds = kindsToTry(intent);
    const failures = [];
    for (const kind of kinds) {
      let r;
      // A failure after the copilot answered (opening the draft) is reported like a refusal, never left unhandled.
      try { r = kind === 'form' ? await buildForm(intent) : await buildTile(intent); } catch (e) { r = e; }
      if (r === 'done') return;
      if (r === 'cancelled') { out.replaceChildren(cancelledNote()); return; }
      failures.push(r);
    }
    showFailures(failures, kinds);
  }

  /**
   * Every try failed: the reasons of each (the first is the most relevant) and, on the ribbon, buttons that try again
   * with another kind or another selection rule.
   */
  function showFailures(failures, kinds) {
    const boxes = failures.map((f, i) => h('div', {},
      failures.length > 1 && i > 0 ? h('div', { class: 'muted' }, t('wand.triedOther')) : null,
      errorBox(f)));
    const place = state.place;
    const alts = [];
    if (place.kind === 'ribbon') {
      const retry = (label, change) => h('button', {
        type: 'button', class: 'chip',
        onclick: () => { change(); renderAll(); build(); },
      }, label);
      if (!kinds.includes('form') && formCapable(place)) alts.push(retry(t('wand.altForm'), () => { state.kind = 'form'; }));
      if (!kinds.includes('tile')) alts.push(retry(t('wand.altDialog'), () => { state.kind = 'tile'; }));
      const labels = { none: 'wand.altNone', single: 'wand.altSingle', multiple: 'wand.altMultiple' };
      for (const sel of place.selections || []) {
        if (sel === place.selection) continue;
        alts.push(retry(t(labels[sel]), () => { state.place = { ...state.place, selection: sel }; state.kind = 'auto'; }));
      }
    }
    out.replaceChildren(...boxes, alts.length
      ? h('div', { class: 'wand-alts' }, h('div', { class: 'muted' }, t('wand.tryInstead')), h('div', { class: 'row chips' }, alts))
      : null);
  }

  /** A tile (or ribbon dialog). Resolves 'done', 'cancelled' or the failure (an error) for the caller to report. */
  async function buildTile(intent) {
    const anchor = anchorOf(state.place, state.rowTarget);
    const r = await runBuild('tile', '/api/copilot/anchor', { intent, anchor });
    if (r.cancelled) return 'cancelled';
    if (r.failure) return r.failure;
    const resp = r.value;
    out.replaceChildren();
    if (anchor.target === 'screen.ribbon' && resp?.tile?.id != null) {
      // A ribbon draft: its button appears on the ribbon, and its dialog opens at once on the rows it was built on.
      const screenId = anchor.screen;
      const selected = Array.isArray(resp.selected) ? resp.selected : [];
      ribbonSamples.set(`${contextKey()}|${Number(resp.tile.id)}`, selected);
      dlg.close();
      reloadAnchors(screenId);
      openTileDialog({ id: resp.tile.id, ribbon: { screenId, selected }, onChanged: () => reloadAnchors(screenId) });
      return 'done';
    }
    if (renderers.anchorDraft) {
      try {
        // true = the renderer drew the draft in place; false = the dialog shows its own summary.
        if (renderers.anchorDraft(resp, anchor) !== false) {
          dlg.close();
          return 'done';
        }
      } catch (e) {
        toast(friendlyError(e), true);
      }
    }
    showDraft(resp);
    return 'done';
  }

  /** A form: the draft opens in the form dialog (its preview); without a preview the dialog shows the summary. */
  async function buildForm(intent) {
    const r = await runBuild('form', '/api/copilot/form', { intent, anchor: formAnchorOf(state.place) });
    if (r.cancelled) return 'cancelled';
    if (r.failure) return r.failure;
    const resp = r.value;
    out.replaceChildren();
    if (resp?.preview) {
      dlg.close();
      openFormDialog({
        id: resp.form.id, draft: resp.preview, notes: resp.notes, onSaved: () => afterFormSaved(resp.form),
      });
      return 'done';
    }
    showFormSummary(resp);
    return 'done';
  }

  function showFormSummary(resp) {
    const meta = resp?.form ?? {};
    const add = h('button', { class: 'primary', type: 'button', onclick: async () => {
      try {
        await api('POST', `/api/forms/${Number(meta.id)}/save`, {});
        toast(t('wand.added'));
        dlg.close();
        afterFormSaved(meta);
      } catch (e) { toast(friendlyError(e), true); }
    } }, t('wand.add'));
    const discard = h('button', { class: 'danger', type: 'button', onclick: async () => {
      try {
        await api('DELETE', `/api/forms/${Number(meta.id)}`);
        toast(t('wand.discarded'));
        form.hidden = false;
        out.replaceChildren();
        textarea.focus();
      } catch (e) { toast(friendlyError(e), true); }
    } }, t('wand.discard'));
    form.hidden = true;
    out.replaceChildren(h('div', { class: 'wand-draft' },
      h('div', { class: 'notice ok' }, t('wand.draftReady')),
      h('div', { class: 'wand-draft-title' },
        h('strong', {}, String(meta.title ?? '')),
        h('span', { class: 'badge' }, t('board.draft'))),
      h('div', { class: 'muted' }, t('wand.draftNotice')),
      h('div', { class: 'row' }, add, discard)));
  }

  closeBtn.addEventListener('click', () => dlg.close());
  button.addEventListener('click', build);
  textarea.addEventListener('keydown', (ev) => { if (ev.key === 'Enter' && (ev.ctrlKey || ev.metaKey)) build(); });
  dlg.addEventListener('close', () => dlg.remove());
  dlg.addEventListener('cancel', (ev) => { if (state.busy) ev.preventDefault(); });
  dlg.addEventListener('click', (ev) => { if (ev.target === dlg && !state.busy) dlg.close(); });

  document.body.append(dlg);
  renderAll();
  dlg.showModal();
  textarea.focus();
}

// ---------- module start ----------

document.getElementById('build-toggle')?.addEventListener('click', () => setBuildMode(!build));
paintBuildMode();
installMenu();
