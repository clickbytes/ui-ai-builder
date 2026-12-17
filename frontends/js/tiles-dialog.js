// Tile dialog: one native <dialog> per open tile (or copilot draft). Tabs: data, permissions, recipe, history.
// ESC and the close button close it (native). Every (re)render rebuilds the whole content from state, so a
// language switch only needs a reload of the server data (refreshOpenTileDialog).
import { api, h, friendlyError, toast } from './core.js';
import { t } from './i18n.js';
import { icon } from './tiles-faces.js';
import { dataPanel } from './tiles-actions.js';
import { permissionsPanel, recipePanel, logTable } from './tiles-panels.js';

const TABS = [
  ['data', 'tile.tabData'],
  ['perms', 'tile.tabPermissions'],
  ['recipe', 'tile.tabRecipe'],
  ['history', 'tile.tabHistory'],
];

let active = null; // {dlg, state, onChanged} for the one open tile dialog

/**
 * Opens the dialog for a saved tile (id) or for a draft (detail = the POST /api/copilot/tile answer).
 * actionIndex preselects an action and runs its preview at once. onChanged() runs after rename/delete/add.
 * ribbon {screenId, selected}: a ribbon dialog, run for the ticked rows of the screen (POST .../ribbon/{id}/run).
 */
export function openTileDialog({ id, detail, actionIndex = null, onChanged = () => {}, ribbon = null } = {}) {
  closeTileDialog();
  const dlg = h('dialog', { class: 'tile-dialog' });
  dlg.addEventListener('close', () => {
    dlg.remove();
    if (active?.dlg === dlg) active = null;
  });
  // A click on the backdrop targets the dialog itself (content lives in .dlg-inner).
  dlg.addEventListener('click', (ev) => { if (ev.target === dlg) dlg.close(); });
  document.body.append(dlg);

  const ctx = {
    dlg, onChanged, ribbon,
    state: {
      id: id ?? detail?.tile?.id,
      detail: detail || null,
      tab: 'data',
      actionIndex,
      notice: null,
      error: null,
    },
  };
  active = ctx;
  dlg.showModal();
  render(ctx);
  if (!detail) load(ctx);
  return dlg;
}

export function closeTileDialog() {
  if (active) active.dlg.close();
  active = null;
}

/** Re-fetches the open tile so server strings (manifest, recipe, labels) follow the language. */
export function refreshOpenTileDialog() {
  if (active?.dlg.isConnected) {
    active.state.notice = null;
    load(active);
  }
}

async function load(ctx, args) {
  const { state, dlg } = ctx;
  try {
    const d = ctx.ribbon
      ? await api('POST', `${ribbonBase(ctx)}/run`, { selected: ctx.ribbon.selected ?? [], args })
      : args === undefined
      ? await api('GET', `/api/tiles/${state.id}`)
      : await api('POST', `/api/tiles/${state.id}/run`, { args });
    if (!dlg.isConnected) return;
    state.detail = d;
    state.error = null;
  } catch (e) {
    if (!dlg.isConnected) return;
    state.error = friendlyError(e);
  }
  render(ctx);
}

const ribbonBase = (ctx) => `/api/screens/${encodeURIComponent(ctx.ribbon.screenId)}/ribbon/${Number(ctx.state.id)}`;

function render(ctx) {
  const { dlg, state } = ctx;
  const d = state.detail;
  const tile = d?.tile;

  const head = h('div', { class: 'dlg-head' },
    h('span', { class: 'tile-icon' }, icon(tile?.icon)),
    h('h2', {}, tile?.title || ''),
    tile?.state ? h('span', { class: 'badge' }, t(tile.state === 'draft' ? 'board.draft' : 'board.saved')) : null,
    h('button', { class: 'icon-btn', 'aria-label': t('common.close'), title: t('common.close'), onclick: () => dlg.close() }, '✕'));

  if (!d) {
    const body = state.error
      ? h('div', { class: 'notice error' }, state.error)
      : h('div', { class: 'notice busy' }, t('app.loading'));
    dlg.replaceChildren(h('div', { class: 'dlg-inner' }, head, h('div', { class: 'dlg-body' }, body)));
    return;
  }

  const tabs = h('div', { class: 'dlg-tabs', role: 'tablist' }, TABS.map(([key, label]) => h('button', {
    class: 'tab' + (state.tab === key ? ' active' : ''),
    role: 'tab',
    'aria-selected': String(state.tab === key),
    onclick: () => { state.tab = key; render(ctx); },
  }, t(label))));

  const messages = state.notice;
  state.notice = null;
  const notice = messages?.length
    ? h('div', { class: 'notice ok' }, messages.map((m) => h('div', {}, String(m))))
    : null;

  // A ribbon dialog says which ticked rows it is for (the server's label of the bound rows).
  const selected = ctx.ribbon?.selected ?? [];
  const forRows = !ctx.ribbon || !selected.length ? null : h('div', { class: 'wand-ctx' }, h('span', { class: 'wand-chip' },
    selected.length === 1 && d.row ? t('ribbon.for', { label: d.row }) : t('ribbon.forRows', { n: selected.length })));
  const body = h('div', { class: 'dlg-body' }, forRows, notice, panelFor(ctx, d));
  dlg.replaceChildren(h('div', { class: 'dlg-inner' }, head, tabs, body, footer(ctx, d)));
}

function panelFor(ctx, d) {
  const { state } = ctx;
  switch (state.tab) {
    case 'perms': return permissionsPanel(d.manifest);
    case 'recipe': return recipePanel(d.face, d.recipe);
    case 'history': return logTable(d.log);
    default: {
      const initialAction = state.actionIndex;
      state.actionIndex = null; // preselect only once, on the first render
      return dataPanel({
        tile: d.tile,
        spec: d.spec,
        result: d.result,
        actionIndex: initialAction,
        refresh: (args) => load(ctx, args),
        ...(ctx.ribbon ? {
          actionPath: (index, step) => `${ribbonBase(ctx)}/actions/${index}/${step}`,
          actionBody: { selected: ctx.ribbon.selected ?? [] },
        } : {}),
        onExecuted: async (messages) => {
          state.notice = messages;
          await load(ctx);
        },
      });
    }
  }
}

function footer(ctx, d) {
  const { state, dlg, onChanged } = ctx;
  const tile = d.tile;
  const isDraft = tile.state === 'draft';

  const rename = h('button', { onclick: async () => {
    const next = (prompt(t('tile.renamePrompt'), tile.title) || '').trim();
    if (!next || next === tile.title) return;
    try {
      const r = await api('POST', `/api/tiles/${tile.id}/save`, { title: next });
      state.detail.tile = { ...state.detail.tile, ...(r?.tile || {}), title: r?.tile?.title || next };
      toast(t('tile.renamed'));
      render(ctx);
      onChanged();
    } catch (e) { toast(friendlyError(e), true); }
  } }, t('tile.rename'));

  const remove = h('button', { class: 'danger', onclick: async () => {
    if (!confirm(t('tile.deleteConfirm'))) return;
    try {
      await api('DELETE', `/api/tiles/${tile.id}`);
      toast(t('tile.deleted'));
      dlg.close();
      onChanged();
    } catch (e) { toast(friendlyError(e), true); }
  } }, t('tile.delete'));

  const add = isDraft ? h('button', { class: 'primary', onclick: async () => {
    try {
      await api('POST', `/api/tiles/${tile.id}/save`, {});
      toast(t('tile.added'));
      dlg.close();
      onChanged();
    } catch (e) { toast(friendlyError(e), true); }
  } }, t('tile.add')) : null;

  return h('div', { class: 'dlg-foot' },
    isDraft ? h('span', { class: 'muted draft-note' }, t('tile.draftNotice')) : h('span', { class: 'grow' }),
    add, rename, remove);
}
