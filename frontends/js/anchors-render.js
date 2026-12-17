// ✨ in place (N7): anchored items drawn where they live.
//  - badges: a pill after the value in each cell of an anchored column (max 3; build mode: ⋯ removes the item)
//  - row panels: a chevron on the rows a row-detail item applies to; the run is lazy, cached per row and tile
//  - row ⋯ menu: the row actions that apply to the row -> preview -> confirm -> execute -> undo toast
//  - banner: a strip of mini tile cards above the table; a click opens the tile dialog
//  - selection bar: saved selection actions over the ticked rows (selection/preview -> confirm -> execute)
//  - ribbon: the command bar under the title (ribbon.js), with the create forms
//  - menu: anchored items under their section in the left menu (GET /api/menu/anchors, via anchors-wand.js)
//  - drafts (anchorDraft): a dashed outline, "szkic / draft", Add (save) and Discard (delete)
// Hooks come from anchors-wand.js. Server strings only enter the DOM as text (h() uses textContent).
import { api, h, svg, friendlyError, toast, session, ApiError } from './core.js';
import { t, getLang } from './i18n.js';
import { faceNode, icon, tileCard } from './tiles-faces.js';
import { showUndoToast } from './tiles-actions.js';
import { tableView } from './table.js';
import { openTileDialog } from './tiles-dialog.js';
import { formRowItems, formPopItems, formRowCells } from './forms-anchors.js'; // N7 forms (plain calls: the hooks below are taken)
import { ribbonNode } from './ribbon.js';
import {
  registerAnchorRenderers, reloadAnchors, reloadMenu, repaintScreen, shownScreen, isBuildMode,
} from './anchors-wand.js';

const TONES = ['ok', 'warn', 'bad', 'info'];
const MAX_PILLS = 3;   // per cell: the server allows 3 items per column
const SHOWN_ROWS = 8;  // rows of a row panel's mini table (the action still runs on all of them)
const BANNER = 'screen.banner';
const COLUMN = 'screen.column';
const ROW_DETAIL = 'screen.row.detail';
const ROW_ACTION = 'screen.row.action';
const SELECTION = 'screen.selection';
const MENU = 'menu';

const pending = new Map();  // tile id -> draft {tileId, screenId|null, target, field, rowId, rowIds, section, lang, login, resp, announce}
const openRows = new Set(); // rowKey() of the expanded row panels
const runs = new Map();     // runKey() -> promise of a row run (tile detail), cached per row and tile
let current = null;         // {screenId, root, resp}: the screen as last painted
let pop = null;             // {el, anchorEl}: the one open popover
let menuMemo = null;        // {key, slots, items}: GET /api/menu/anchors as the wand loaded it

registerAnchorRenderers({
  onScreenLoaded: (screenId, resp, _table, root) => { if (root) paintScreen(screenId, resp, root); },
  anchorDraft: onDraft,
  onMenuLoaded: (menu) => { menuMemo = menu; paintMenu(); },
  onSelectionBar: (bar, info) => fillSelectionBar(bar, info),
});

// The menu is re-rendered by the app on every navigation and language switch: its items follow.
const menuEl = document.getElementById('menu');
if (menuEl) new MutationObserver(() => paintMenu()).observe(menuEl, { childList: true });

// Popovers close on an outside click, Escape, resize and scroll of the page.
document.addEventListener('pointerdown', (ev) => {
  if (pop && !pop.el.contains(ev.target) && !pop.anchorEl?.contains(ev.target)) closePop();
}, true);
document.addEventListener('keydown', (ev) => { if (ev.key === 'Escape') closePop(); }, true);
window.addEventListener('resize', closePop);
document.addEventListener('scroll', (ev) => { if (pop && !pop.el.contains(ev.target)) closePop(); }, true);

// ---------- keys and small helpers ----------

const ctxKey = () => `${session.login}|${getLang()}`;
const rowKey = (screenId, rowId) => `${session.login}|${screenId}|${rowId}`;
const runKey = (screenId, rowId, tileId) => `${session.login}|${getLang()}|${screenId}|${rowId}|${tileId}`;
const enc = (id) => encodeURIComponent(id);
const apiBase = (screenId, rowId, tileId) => `/api/screens/${enc(screenId)}/rows/${Number(rowId)}/anchors/${Number(tileId)}`;
const isOpen = (screenId, rowId) => openRows.has(rowKey(screenId, rowId));

/** rows: the row ids an item applies to (showWhen, from the server); a missing list means every row. */
const appliesTo = (item, rowId) => !Array.isArray(item.rows) || item.rows.some((r) => String(r) === rowId);
const detailsOn = (resp, rowId) => (resp.rowDetails || []).filter((d) => appliesTo(d, rowId));
const actionsOn = (resp, rowId) => (resp.rowActions || []).filter((a) => appliesTo(a, rowId));

const textOf = (el) => (el
  ? [...el.childNodes].filter((n) => n.nodeType === Node.TEXT_NODE).map((n) => n.textContent).join('').trim()
  : '');

const bodyRows = (table) => [...(table.tBodies[0]?.rows ?? [])].filter((tr) => tr.dataset.row != null);
const headCell = (table, field) => [...(table.tHead?.rows[0]?.cells ?? [])].find((c) => c.dataset.field === field) ?? null;
const cellOf = (tr, field) => [...tr.cells].find((c) => c.dataset.field === field) ?? null;
const trailingCell = (tr) => [...tr.cells].find((c) => c.classList.contains('anchor-cell')) ?? null;

function draftsFor(screenId) {
  const lang = getLang();
  const login = session.login;
  return [...pending.values()].filter((d) => d.screenId === screenId && d.lang === lang && d.login === login);
}

function menuDraftsNow() {
  const lang = getLang();
  const login = session.login;
  return [...pending.values()].filter((d) => d.target === MENU && d.lang === lang && d.login === login);
}

function fieldsOf(resp, drafts) {
  const set = new Set(Object.keys(resp.columns || {}));
  for (const d of drafts) if (d.target === COLUMN && d.field) set.add(d.field);
  set.delete('');
  return [...set];
}

function columnWhere(table, field) {
  const head = table ? headCell(table, field) : null;
  return t('wand.column', { label: textOf(head) || field });
}

const draftLabel = () => h('span', { class: 'anchor-draft-label' }, t('board.draft'));

/** A draft that was just made opens its popover once, right after the paint that shows it. */
function announceOn(el, d, list) {
  if (d.announce) {
    d.announce = false;
    list.push({ el, d });
  }
}

/** Reloads the anchors of a screen, or the menu items when the screen is null (menu drafts and items). */
const refreshOf = (screenId) => (screenId == null ? reloadMenu() : reloadAnchors(screenId));
const repaintOf = (screenId) => (screenId == null ? paintMenu() : repaintScreen(screenId));

// ---------- popovers ----------

function openPop(anchorEl, build) {
  closePop();
  const el = h('div', { class: 'anchor-pop', role: 'dialog' });
  document.body.append(el);
  pop = { el, anchorEl };
  el.append(...[].concat(build(el)).filter(Boolean));
  placePop(el, anchorEl);
  return el;
}

function placePop(el, anchorEl) {
  if (!anchorEl?.isConnected) return;
  const r = anchorEl.getBoundingClientRect();
  const w = el.offsetWidth;
  const height = el.offsetHeight;
  const left = Math.min(Math.max(8, r.right - w), window.innerWidth - w - 8);
  let top = r.bottom + 6;
  if (top + height > window.innerHeight - 8) top = Math.max(8, r.top - height - 6);
  el.style.left = `${left}px`;
  el.style.top = `${top}px`;
}

function closePop() {
  if (pop) pop.el.remove();
  pop = null;
}

function togglePop(anchorEl, build) {
  if (pop?.anchorEl === anchorEl) closePop();
  else openPop(anchorEl, build);
}

// ---------- paint of a built screen ----------

function paintScreen(screenId, resp, root) {
  closePop();
  current = { screenId, root, resp };
  const drafts = draftsFor(screenId);
  const announce = [];
  const table = root.querySelector('table');
  const fields = fieldsOf(resp, drafts);

  // Under the title: the ribbon (command bar; the create forms live there). Above the table: the banner strip, the
  // column draft bars, and the selection drafts without a bar.
  const ribbon = ribbonNode(screenId, resp);
  const zone = h('div', { class: 'anchor-zone' });
  if ((resp.banner || []).length || drafts.some((d) => d.target === BANNER)) {
    zone.append(bannerStrip(screenId, resp, drafts));
  }
  for (const d of drafts) {
    if (d.target === COLUMN) {
      zone.append(draftBar(d, columnWhere(table, d.field)));
    } else if (d.target === SELECTION) {
      // The chip lives in the selection bar (fillSelectionBar); without a bar the draft gets its own bar.
      const chip = root.querySelector(`.selection-bar [data-draft-id="${Number(d.tileId)}"]`);
      if (chip) {
        announceOn(chip, d, announce);
      } else {
        const bar = draftBar(d, t('wand.selectedChip', { n: (d.rowIds || []).length }));
        zone.append(bar);
        announceOn(bar, d, announce);
      }
    }
  }
  const title = root.querySelector('.panel-title');
  if (zone.childElementCount) {
    if (title) title.after(zone);
    else root.prepend(zone);
  }
  if (ribbon) {
    if (title) title.after(ribbon);
    else root.prepend(ribbon);
  }

  if (table) {
    formRowCells(table, resp);
    for (const field of fields) {
      if (drafts.some((d) => d.target === COLUMN && d.field === field)) headCell(table, field)?.classList.add('anchor-col-draft');
    }
    for (const tr of bodyRows(table)) {
      const rowId = tr.dataset.row;
      for (const field of fields) {
        const cell = cellOf(tr, field);
        if (!cell) continue;
        for (const item of pillItems(resp, drafts, field, rowId)) {
          cell.append(pillNode(item, screenId));
          if (item.draft) cell.classList.add('anchor-draft-cell');
        }
      }
      const ctl = trailingCell(tr);
      if (ctl) rowControls(ctl, screenId, rowId, resp, drafts, announce);
      const panel = rowPanelRow(screenId, rowId, tr.cells.length, resp, drafts);
      if (panel) tr.after(panel);
    }
  }
  for (const { el, d } of announce) openPop(el, () => popBodyFor(d));
}

// ---------- badges ----------

/** The pills of one cell: saved badge tiles first, then drafts; at most MAX_PILLS. */
function pillItems(resp, drafts, field, rowId) {
  const items = [];
  for (const col of resp.columns?.[field] ?? []) {
    for (const b of col.badges ?? []) {
      if (String(b.rowId) === rowId) items.push({ draft: false, tileId: col.tileId, title: col.title, tone: b.tone, text: b.text });
    }
  }
  for (const d of drafts) {
    if (d.target !== COLUMN || d.field !== field) continue;
    for (const b of d.resp.preview?.badges ?? []) {
      if (String(b.rowId) === rowId) items.push({ draft: true, tileId: d.tileId, title: String(d.resp.tile?.title ?? ''), tone: b.tone, text: b.text });
    }
  }
  return items.slice(0, MAX_PILLS);
}

function pillNode(item, screenId) {
  const tone = TONES.includes(item.tone) ? item.tone : 'info';
  const node = h('span', { class: `anchor-pill tone-${tone}${item.draft ? ' draft' : ''}`, title: item.title || null }, String(item.text ?? ''));
  if (!item.draft && isBuildMode()) {
    node.append(h('button', {
      type: 'button', class: 'pill-more', 'aria-label': t('pill.menu'), title: t('pill.menu'),
      onclick: (ev) => { ev.stopPropagation(); togglePop(ev.currentTarget, () => [pillRemoveItem(item, screenId)]); },
    }, '⋯'));
  }
  return node;
}

function pillRemoveItem(item, screenId) {
  return h('button', { type: 'button', class: 'pop-item danger', onclick: async () => {
    if (!confirm(t('tile.deleteConfirm'))) return;
    try {
      await api('DELETE', `/api/tiles/${Number(item.tileId)}`);
      toast(t('tile.deleted'));
      await reloadAnchors(screenId);
    } catch (e) { toast(friendlyError(e), true); }
  } }, t('pill.remove'));
}

// ---------- row controls: chevron, ⋯ menu, draft chip ----------

function rowControls(cell, screenId, rowId, resp, drafts, announce) {
  if (detailsOn(resp, rowId).length) cell.append(expandBtn(screenId, rowId));
  const actions = actionsOn(resp, rowId);
  const forms = formRowItems(resp, rowId);
  if (actions.length || forms.length) cell.append(menuBtn(screenId, rowId, actions, forms));
  for (const d of drafts) {
    if (d.target !== ROW_ACTION || String(d.rowId) !== rowId) continue;
    const chip = draftChip(d);
    cell.append(chip);
    announceOn(chip, d, announce);
  }
}

function chevron() {
  const el = svg('svg', {
    viewBox: '0 0 24 24', width: 14, height: 14, fill: 'none', stroke: 'currentColor',
    'stroke-width': 2.2, 'stroke-linecap': 'round', 'stroke-linejoin': 'round', 'aria-hidden': 'true',
  });
  el.append(svg('path', { d: 'M9 6l6 6-6 6' }));
  return el;
}

function expandBtn(screenId, rowId) {
  const open = isOpen(screenId, rowId);
  const label = t(open ? 'row.collapse' : 'row.expand');
  return h('button', {
    type: 'button', class: 'anchor-row-btn anchor-expand', 'aria-expanded': String(open),
    'aria-label': label, title: label,
    onclick: (ev) => { ev.stopPropagation(); toggleRow(screenId, rowId); },
  }, chevron());
}

function menuBtn(screenId, rowId, actions, forms = []) {
  return h('button', {
    type: 'button', class: 'anchor-row-btn anchor-menu-btn', 'aria-label': t('row.menu'), title: t('row.menu'),
    'aria-haspopup': 'true',
    onclick: (ev) => {
      ev.stopPropagation();
      togglePop(ev.currentTarget, (el) => [
        ...actions.map((a) => h('button', {
          type: 'button', class: 'pop-item',
          onclick: (e2) => { e2.stopPropagation(); runRowAction(el, screenId, rowId, a); },
        }, a.label || a.title || '')),
        ...formPopItems(screenId, rowId, forms, closePop),
      ]);
    },
  }, '⋯');
}

function draftChip(d) {
  const chip = h('button', {
    type: 'button', class: 'anchor-draft-chip', 'data-draft-id': String(d.tileId), title: t('wand.draftNotice'),
    onclick: (ev) => { ev.stopPropagation(); togglePop(chip, () => popBodyFor(d)); },
  }, t('board.draft'));
  return chip;
}

function toggleRow(screenId, rowId) {
  const key = rowKey(screenId, rowId);
  if (openRows.has(key)) openRows.delete(key);
  else openRows.add(key);
  refreshRow(rowId);
}

/** Redraws one row's panel and chevron from memory (no re-render of the screen). */
function refreshRow(rowId) {
  if (!current?.root.isConnected) return;
  const { screenId, root, resp } = current;
  const table = root.querySelector('table');
  const tr = table && bodyRows(table).find((r) => r.dataset.row === rowId);
  if (!tr) return;
  const open = isOpen(screenId, rowId);
  const btn = trailingCell(tr)?.querySelector('.anchor-expand');
  if (btn) {
    btn.setAttribute('aria-expanded', String(open));
    btn.setAttribute('aria-label', t(open ? 'row.collapse' : 'row.expand'));
    btn.title = t(open ? 'row.collapse' : 'row.expand');
  }
  const next = rowPanelRow(screenId, rowId, tr.cells.length, resp, draftsFor(screenId));
  const old = tr.nextElementSibling;
  if (old?.dataset.panelFor === rowId) {
    if (next) old.replaceWith(next);
    else old.remove();
  } else if (next) {
    tr.after(next);
  }
}

// ---------- row panels ----------

function rowPanelRow(screenId, rowId, colCount, resp, drafts) {
  const blocks = [];
  for (const d of drafts) {
    if (d.target === ROW_DETAIL && String(d.rowId) === rowId) blocks.push(draftRowBlock(d));
  }
  if (isOpen(screenId, rowId)) {
    for (const item of detailsOn(resp, rowId)) blocks.push(savedRowBlock(screenId, rowId, item));
  }
  if (!blocks.length) return null;
  return h('tr', { class: 'anchor-panel-row', 'data-panel-for': rowId },
    h('td', { colspan: String(colCount) }, h('div', { class: 'anchor-panel' }, blocks)));
}

/** GET of the tile run for one row (POST .../run binds the row on the server; 404 when not visible). */
function loadRun(screenId, rowId, tileId) {
  const key = runKey(screenId, rowId, tileId);
  let p = runs.get(key);
  if (!p) {
    p = api('POST', `${apiBase(screenId, rowId, tileId)}/run`, {});
    runs.set(key, p);
    p.catch(() => { if (runs.get(key) === p) runs.delete(key); });
  }
  return p;
}

function dropRuns(screenId, rowId) {
  const prefix = `${session.login}|${getLang()}|${screenId}|${rowId}|`;
  for (const key of [...runs.keys()]) if (key.startsWith(prefix)) runs.delete(key);
}

function tileHead(iconName, title, draft) {
  return h('div', { class: 'anchor-tile-head' },
    h('span', { class: 'tile-icon', 'aria-hidden': 'true' }, icon(iconName)),
    h('span', { class: 'anchor-tile-title' }, String(title ?? '')),
    draft ? draftLabel() : null);
}

function savedRowBlock(screenId, rowId, item) {
  const body = h('div', { class: 'anchor-tile-body' }, h('div', { class: 'notice busy' }, t('app.loading')));
  const block = h('div', { class: 'anchor-tile', 'data-tile': item.tileId }, tileHead(item.icon, item.title, false), body);
  loadRun(screenId, rowId, item.tileId).then((d) => {
    if (!block.isConnected) return;
    body.replaceChildren(...detailNodes(d));
    const actions = Array.isArray(d?.spec?.actions) ? d.spec.actions : [];
    if (actions.length) block.append(actionsNode(screenId, rowId, item.tileId, actions));
  }).catch((e) => {
    if (block.isConnected) body.replaceChildren(h('div', { class: 'notice error' }, friendlyError(e)));
  });
  return block;
}

/** Face and a mini table of the run's rows (the first SHOWN_ROWS). */
function detailNodes(d) {
  const result = d?.result || {};
  const rows = Array.isArray(result.rows) ? result.rows : [];
  const shown = rows.slice(0, SHOWN_ROWS);
  return [
    d?.face ? faceNode(d.face) : null,
    tableView({ entity: d?.spec?.view?.entity }, { columns: result.columns || [], rows: shown }),
    rows.length > shown.length ? h('div', { class: 'muted small' }, t('row.more', { shown: shown.length, total: rows.length })) : null,
  ];
}

function actionsNode(screenId, rowId, tileId, actions) {
  const flow = h('div', { class: 'anchor-flow' });
  const base = apiBase(screenId, rowId, tileId);
  return h('div', { class: 'anchor-tile-foot' },
    h('div', { class: 'anchor-tile-actions' }, actions.map((a, index) => h('button', {
      type: 'button', class: 'small',
      onclick: () => flowInto(flow, {
        previewPath: `${base}/actions/${index}/preview`,
        executePath: `${base}/actions/${index}/execute`,
        body: {},
        onDone: () => afterRowChange(screenId, rowId),
      }),
    }, a.label || a.action))),
    flow);
}

function draftRowBlock(d) {
  const det = d.resp.preview || {};
  return h('div', { class: 'anchor-tile draft' },
    tileHead(det.tile?.icon, det.tile?.title ?? d.resp.tile?.title, true),
    detailNodes(det),
    draftButtons(d));
}

// ---------- row ⋯ actions, selection actions: preview -> confirm -> execute ----------

function runRowAction(el, screenId, rowId, action) {
  const box = h('div', { class: 'anchor-flow' });
  el.replaceChildren(box);
  const base = apiBase(screenId, rowId, action.tileId);
  flowInto(box, {
    previewPath: `${base}/actions/0/preview`,
    executePath: `${base}/actions/0/execute`,
    body: { rowIds: [Number(rowId)] },
    onDone: () => afterRowChange(screenId, rowId),
    onCancel: () => closePop(),
  });
}

async function afterRowChange(screenId, rowId) {
  dropRuns(screenId, rowId);
  await reloadAnchors(screenId);
}

/**
 * Preview of one action in `box`, then the confirm button ("Wyślij N" for mail, else "Wykonaj N"),
 * then execute and the undo toast. The preview is only valid for the body it was made for.
 */
function flowInto(box, { previewPath, executePath, body, onDone, onCancel }) {
  const cancel = () => (onCancel ? onCancel() : box.replaceChildren());
  box.replaceChildren(h('div', { class: 'notice busy' }, t('act.previewing')));
  api('POST', previewPath, body).then((data) => {
    if (!box.isConnected) return;
    const effects = Array.isArray(data?.effects) ? data.effects : [];
    const cancelBtn = h('button', { type: 'button', class: 'small', onclick: cancel }, t('act.cancel'));
    if (!effects.length) {
      box.replaceChildren(h('div', { class: 'notice' }, t('act.noEffects')), h('div', { class: 'row' }, cancelBtn));
      return;
    }
    const n = effects.length;
    const isMail = effects.every((e) => /mail/i.test(e.kind || ''));
    const go = h('button', { type: 'button', class: 'primary' }, isMail ? t('act.confirmSend', { n }) : t('act.confirmRun', { n }));
    go.addEventListener('click', () => execute(go, n));
    box.replaceChildren(
      h('div', { class: 'effects-head' }, h('strong', {}, t('act.effects', { n }))),
      effectsList(effects),
      notesNode(data?.notes),
      h('div', { class: 'row' }, go, cancelBtn));
  }).catch((e) => {
    if (box.isConnected) box.replaceChildren(h('div', { class: 'notice error' }, friendlyError(e)));
  });

  async function execute(button, n) {
    const label = button.textContent;
    button.disabled = true;
    button.textContent = t('act.executing');
    try {
      const r = await api('POST', executePath, body);
      if (r?.outboxIds?.length) showUndoToast(r.outboxIds, r.undoUntil);
      const messages = Array.isArray(r?.messages) ? r.messages : [];
      toast(messages.length ? messages.join(' ') : t('act.executed', { n: r?.executed ?? n }));
      onDone?.(r);
    } catch (e) {
      button.disabled = false;
      button.textContent = label;
      toast(friendlyError(e), true);
    }
  }
}

/** The saved selection action (or a selection draft) over the ticked rows: selection/preview, then selection/execute. */
function selectionFlow(screenId, rowIds, tileId, onDone) {
  const box = h('div', { class: 'anchor-flow' });
  const base = `/api/screens/${enc(screenId)}/selection`;
  flowInto(box, {
    previewPath: `${base}/preview`,
    executePath: `${base}/execute`,
    body: { tileId: Number(tileId), rowIds: [...rowIds].map(Number) },
    onDone,
    onCancel: () => closePop(),
  });
  return box;
}

function effectsList(effects) {
  return h('ul', { class: 'effects' }, effects.map((e) => h('li', { class: 'effect' },
    h('div', { class: 'effect-summary' }, e.summary || e.kind || ''),
    detailsOf(e.details))));
}

function detailsOf(details) {
  if (!details || typeof details !== 'object' || !Object.keys(details).length) return null;
  return h('details', {},
    h('summary', {}, t('act.details')),
    h('div', { class: 'kv-list' }, Object.entries(details).map(([k, v]) => h('div', { class: 'kv' },
      h('div', { class: 'kv-key' }, k),
      h('pre', { class: 'effect-body' }, typeof v === 'object' ? JSON.stringify(v, null, 2) : String(v))))));
}

function notesNode(notes) {
  return (Array.isArray(notes) ? notes : []).map((n) => h('div', { class: 'muted small' }, String(n)));
}

// ---------- selection bar ----------

/** Called by the wand on each change of the selection bar: saved selection actions and selection drafts. */
function fillSelectionBar(bar, { screenId, rowIds, selectionActions }) {
  for (const n of bar.querySelectorAll('.sel-action, .sel-draft')) n.remove();
  const point = bar.querySelector('.anchor-point');
  const place = (node) => (point ? bar.insertBefore(node, point) : bar.append(node));
  for (const a of Array.isArray(selectionActions) ? selectionActions : []) {
    place(h('button', {
      type: 'button', class: 'small sel-action', title: a.title || null,
      onclick: (ev) => {
        ev.stopPropagation();
        togglePop(ev.currentTarget, () => selectionFlow(screenId, rowIds, a.tileId, () => reloadAnchors(screenId)));
      },
    }, a.label || a.title || ''));
  }
  for (const d of draftsFor(screenId)) {
    if (d.target !== SELECTION) continue;
    place(draftChip(d));
    bar.querySelector(`[data-draft-id="${Number(d.tileId)}"]`)?.classList.add('sel-draft');
  }
}

// ---------- banner strip ----------

function bannerStrip(screenId, resp, drafts) {
  const items = (resp.banner || []).map((tile) => h('div', { class: 'anchor-strip-item' },
    tileCard(tile, {
      onOpen: () => openTile(screenId, tile.id),
      onAction: (tl, index) => openTile(screenId, tl.id, index),
    })));
  for (const d of drafts) if (d.target === BANNER) items.push(draftStripItem(d));
  return h('div', { class: 'anchor-strip' }, items);
}

function draftStripItem(d) {
  const p = d.resp.preview;
  const card = p && p.id != null ? p : { ...(d.resp.tile || {}), face: null, actions: [] };
  const open = () => openTile(d.screenId, d.tileId);
  return h('div', { class: 'anchor-strip-item anchor-draft-item' },
    tileCard(card, { onOpen: open, onAction: open }),
    draftButtons(d));
}

/** The tile dialog of an anchored tile; a change inside it refreshes the screen (or the menu). */
function openTile(screenId, id, actionIndex = null) {
  openTileDialog({ id, actionIndex, onChanged: () => tileChanged(screenId, id) });
}

async function tileChanged(screenId, id) {
  try {
    const d = await api('GET', `/api/tiles/${Number(id)}`);
    if (d?.tile?.state !== 'draft') pending.delete(id); // added: the saved list is authoritative now
  } catch (e) {
    if (e instanceof ApiError && e.status === 404) pending.delete(id); // deleted
  }
  await refreshOf(screenId);
}

// ---------- menu items ----------

/** The menu items of the user's language, then the menu drafts; each under its section. */
function paintMenu() {
  const menu = document.getElementById('menu');
  if (!menu) return;
  const saved = menuMemo?.key === ctxKey() ? menuMemo.items || [] : [];
  const drafts = menuDraftsNow();
  const sig = [...saved.map((i) => `s${i.tileId}`), ...drafts.map((d) => `d${d.tileId}`)].join(',');
  const count = saved.length + drafts.length;
  // Nothing to do when the items are in place (the app re-renders the menu and wipes them; that is caught here).
  if (menu.querySelectorAll('.menu-anchor-item').length === count && menu.dataset.anchorSig === sig) return;
  for (const n of menu.querySelectorAll('.menu-anchor-item, .menu-anchor-head')) n.remove();
  menu.dataset.anchorSig = sig;
  for (const item of saved) placeMenuNode(menu, item.section, menuItemNode(item));
  for (const d of drafts) placeMenuNode(menu, d.section, menuDraftNode(d));
}

/** Inserts a node at the end of its section (before the next section heading); a new heading when there is none. */
function placeMenuNode(menu, section, node) {
  const name = section ?? '';
  let head = [...menu.querySelectorAll(':scope > h3')].find((hd) => (hd.dataset.section ?? textOf(hd)) === name);
  if (!head) {
    head = h('h3', { class: 'menu-anchor-head', 'data-section': name }, name);
    menu.append(head);
  }
  let next = head.nextElementSibling;
  while (next && next.tagName !== 'H3') next = next.nextElementSibling;
  menu.insertBefore(node, next);
}

function menuItemNode(item) {
  return h('button', {
    type: 'button', class: 'menu-item menu-anchor-item', 'data-tile': item.tileId, title: item.title || null,
    onclick: () => openTileDialog({ id: item.tileId, onChanged: () => tileChanged(null, item.tileId) }),
  },
  h('span', { class: 'menu-anchor-name' },
    h('span', { class: 'menu-anchor-icon', 'aria-hidden': 'true' }, icon(item.icon)),
    ' ',
    String(item.title ?? '')));
}

function menuDraftNode(d) {
  return h('div', { class: 'menu-anchor-item draft' },
    h('button', {
      type: 'button', class: 'menu-item',
      onclick: () => openTileDialog({ id: d.tileId, onChanged: () => tileChanged(null, d.tileId) }),
    },
    h('span', { class: 'menu-anchor-name' }, String(d.resp.tile?.title ?? '')),
    ' ',
    draftLabel()),
    draftButtons(d));
}

// ---------- drafts in place ----------

/** anchorDraft hook: the draft is kept in memory and painted where it will live. False = the dialog shows it. */
function onDraft(resp, anchor) {
  const tileId = resp?.tile?.id;
  if (tileId == null) return false;
  const base = {
    tileId, target: anchor.target, field: anchor.field ?? null, rowId: anchor.rowId ?? null,
    rowIds: anchor.rowIds ?? null, section: anchor.section ?? null,
    lang: getLang(), login: session.login, resp, announce: true,
  };
  if (anchor.target === MENU) {
    if (!document.getElementById('menu')) return false;
    pending.set(tileId, { ...base, screenId: null });
    paintMenu();
    return true;
  }
  const shown = shownScreen();
  if (!shown || shown.screenId !== anchor.screen) return false;
  pending.set(tileId, { ...base, screenId: anchor.screen });
  repaintScreen(anchor.screen);
  return true;
}

/** Add: save the draft and reload its place. Discard: delete it and repaint (a 404 means it is gone already). */
function draftButtons(d) {
  const add = h('button', { type: 'button', class: 'primary small' }, t('wand.add'));
  const discard = h('button', { type: 'button', class: 'danger small' }, t('wand.discard'));
  const busy = (on) => { add.disabled = on; discard.disabled = on; };
  add.addEventListener('click', async () => {
    busy(true);
    try {
      await api('POST', `/api/tiles/${Number(d.tileId)}/save`, {});
      toast(t('wand.added'));
      pending.delete(d.tileId);
      if (d.target === ROW_DETAIL && d.rowId != null) openRows.add(rowKey(d.screenId, d.rowId));
      await refreshOf(d.screenId);
    } catch (e) {
      busy(false);
      toast(friendlyError(e), true);
    }
  });
  discard.addEventListener('click', async () => {
    busy(true);
    try {
      await api('DELETE', `/api/tiles/${Number(d.tileId)}`);
    } catch (e) {
      if (!(e instanceof ApiError && e.status === 404)) {
        busy(false);
        toast(friendlyError(e), true);
        return;
      }
    }
    pending.delete(d.tileId);
    toast(t('wand.discarded'));
    repaintOf(d.screenId);
  });
  return h('div', { class: 'anchor-draft-actions' }, add, discard);
}

function draftBar(d, where) {
  return h('div', { class: 'anchor-draft-bar' },
    draftLabel(),
    h('strong', {}, String(d.resp.tile?.title ?? '')),
    h('span', { class: 'muted small' }, where),
    draftButtons(d));
}

/** The popover of a draft: the selection draft runs its own preview; the others show the copilot's preview. */
function popBodyFor(d) {
  return d.target === SELECTION ? selDraftBody(d) : draftPopBody(d);
}

function selDraftBody(d) {
  const box = selectionFlow(d.screenId, d.rowIds || [], d.tileId, () => {
    pending.delete(d.tileId); // executing a draft deletes it on the server
    closePop();
    return reloadAnchors(d.screenId);
  });
  return h('div', { class: 'anchor-draft-pop' },
    h('div', { class: 'anchor-draft-head' }, draftLabel(), h('strong', {}, String(d.resp.tile?.title ?? ''))),
    h('div', { class: 'muted small' }, t('wand.draftNotice')),
    box,
    draftButtons(d));
}

function draftPopBody(d) {
  const preview = d.resp.preview || {};
  const effects = Array.isArray(preview.effects) ? preview.effects : [];
  return h('div', { class: 'anchor-draft-pop' },
    h('div', { class: 'anchor-draft-head' }, draftLabel(), h('strong', {}, String(d.resp.tile?.title ?? ''))),
    h('div', { class: 'muted small' }, t('wand.draftNotice')),
    effects.length
      ? [h('strong', {}, t('act.effects', { n: effects.length })), effectsList(effects)]
      : h('div', { class: 'notice' }, t('act.noEffects')),
    notesNode(preview.notes),
    draftButtons(d));
}
