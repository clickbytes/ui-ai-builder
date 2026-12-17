// Data tab of a tile: date ranges, the selectable result table, action preview/execute, undo toast.
import { api, h, friendlyError, toast, ApiError } from './core.js';
import { t } from './i18n.js';
import { tableView, emptyNotice } from './table.js';

const UNDO_MS = 60_000;

/**
 * ctx: { tile, spec, result, refresh(args), onExecuted(messages), actionPath?(index, step), actionBody? }
 * refresh re-runs the tile with args (range), onExecuted reloads the tile after an execute.
 * actionPath/actionBody: other endpoints for the actions (a ribbon dialog sends its ticked rows along).
 */
export function dataPanel(ctx) {
  const { tile, spec, result } = ctx;
  const pathOf = (index, step) => (ctx.actionPath ? ctx.actionPath(index, step) : `/api/tiles/${tile.id}/actions/${index}/${step}`);
  const wrap = h('div', { class: 'data-panel' });

  const rangeRow = rangeControls(spec, result, ctx.refresh);
  if (rangeRow) wrap.append(rangeRow);

  const selection = { ids: new Set(result.rows.map((r) => r._id)), onChange: () => {
    countEl.textContent = t('data.selected', { n: selection.ids.size });
    effectsBox.replaceChildren(); // a preview is only valid for the rows it was made for
  } };
  const countEl = h('span', { class: 'muted' }, t('data.selected', { n: selection.ids.size }));
  const effectsBox = h('div', { class: 'effects-box' });

  const selectAll = h('div', { class: 'row data-meta' },
    h('span', { class: 'muted' }, t('data.rows', { n: result.rows.length })), countEl);
  wrap.append(selectAll);
  wrap.append(result.rows.length ? tableView(spec, result, { selection }) : emptyNotice());

  const actions = spec.actions || [];
  if (actions.length && result.rows.length) {
    const bar = h('div', { class: 'row action-bar' }, actions.map((a, index) =>
      h('button', { class: 'primary' + (index === ctx.actionIndex ? ' selected' : ''), onclick: () => preview(index) },
        a.label || a.action)));
    wrap.append(bar, effectsBox);
    // Opened from a card's action button: show that action's preview straight away.
    if (ctx.actionIndex != null && actions[ctx.actionIndex]) queueMicrotask(() => preview(ctx.actionIndex));
  }

  async function preview(index) {
    const rowIds = [...selection.ids];
    if (!rowIds.length) {
      effectsBox.replaceChildren(h('div', { class: 'notice error' }, t('data.noRowSelected')));
      return;
    }
    effectsBox.replaceChildren(h('div', { class: 'notice busy' }, t('act.previewing')));
    try {
      const data = await api('POST', pathOf(index, 'preview'), { ...(ctx.actionBody || {}), rowIds });
      renderEffects(data.effects || [], rowIds, index);
    } catch (e) {
      effectsBox.replaceChildren(h('div', { class: 'notice error' }, friendlyError(e)));
    }
  }

  function renderEffects(effects, rowIds, index) {
    if (!effects.length) {
      effectsBox.replaceChildren(h('div', { class: 'notice' }, t('act.noEffects')));
      return;
    }
    const isMail = effects.every((e) => /mail/i.test(e.kind || ''));
    const n = effects.length;
    const confirm = h('button', { class: 'primary' }, isMail ? t('act.confirmSend', { n }) : t('act.confirmRun', { n }));
    confirm.addEventListener('click', () => execute(index, rowIds, confirm));
    effectsBox.replaceChildren(
      h('div', { class: 'effects-head' },
        h('strong', {}, t('act.effects', { n })),
        h('button', { class: 'small', onclick: () => effectsBox.replaceChildren() }, t('act.cancel'))),
      h('ul', { class: 'effects' }, effects.map(effectItem)),
      h('div', { class: 'row' }, confirm));
  }

  async function execute(index, rowIds, button) {
    button.disabled = true;
    const label = button.textContent;
    button.textContent = t('act.executing');
    try {
      const data = await api('POST', pathOf(index, 'execute'), { ...(ctx.actionBody || {}), rowIds });
      const outboxIds = data.outboxIds || [];
      if (outboxIds.length) showUndoToast(outboxIds, data.undoUntil);
      toast(t('act.executed', { n: data.executed ?? rowIds.length }));
      await ctx.onExecuted(data.messages || []);
    } catch (e) {
      button.disabled = false;
      button.textContent = label;
      toast(friendlyError(e), true);
    }
  }

  return wrap;
}

function rangeControls(spec, result, refresh) {
  const params = Object.entries(spec.parameters || {}).filter(([, p]) => p.type === 'dateRange');
  if (!params.length) return null;
  const resolved = result.ranges || {};
  const row = h('div', { class: 'row range-row' });
  const inputs = params.map(([name, p]) => {
    const from = h('input', { type: 'date', value: resolved[name]?.from || '' });
    const to = h('input', { type: 'date', value: resolved[name]?.to || '' });
    row.append(h('span', {}, `${p.label || name}: ${t('data.from')}`), from, h('span', {}, t('data.to')), to);
    return { name, from, to };
  });
  row.append(h('button', { onclick: () => {
    const args = {};
    for (const i of inputs) if (i.from.value && i.to.value) args[i.name] = { from: i.from.value, to: i.to.value };
    refresh(Object.keys(args).length ? args : undefined);
  } }, t('data.refresh')));
  return row;
}

function effectItem(e) {
  return h('li', { class: 'effect' },
    h('div', { class: 'effect-summary' }, e.summary || e.kind || ''),
    e.details ? h('details', {}, h('summary', {}, t('act.details')), detailsNode(e.details)) : null);
}

function detailsNode(details) {
  if (typeof details !== 'object') return h('pre', { class: 'effect-body' }, String(details));
  return h('div', { class: 'kv-list' }, Object.entries(details).map(([k, v]) =>
    h('div', { class: 'kv' },
      h('div', { class: 'kv-key' }, k),
      h('pre', { class: 'effect-body' }, typeof v === 'object' ? JSON.stringify(v, null, 2) : String(v)))));
}

/**
 * Shows the undo toast with a live countdown; "Cofnij" calls POST /api/outbox/{id}/undo for every id.
 * undoUntil is the server's deadline (ISO string); it falls back to now + 60 s.
 */
export function showUndoToast(outboxIds, undoUntil) {
  const end = (undoUntil && Date.parse(undoUntil)) || Date.now() + UNDO_MS;
  const label = h('span', {});
  const button = h('button', { class: 'small' }, t('undo.button'));
  const node = h('div', { class: 'toast undo' }, label, button);
  document.getElementById('toasts').append(node);

  let timer = null;
  const finish = () => { clearInterval(timer); node.remove(); };
  const tick = () => {
    const s = Math.max(0, Math.ceil((end - Date.now()) / 1000));
    label.textContent = `${t('undo.toast', { s })} · `;
    if (s <= 0) finish();
  };
  tick();
  timer = setInterval(tick, 250);

  button.addEventListener('click', async () => {
    clearInterval(timer);
    button.disabled = true;
    const results = await Promise.allSettled(outboxIds.map((id) => api('POST', `/api/outbox/${id}/undo`)));
    const failed = results.find((r) => r.status === 'rejected');
    if (!failed) {
      node.replaceChildren(t('undo.done'));
    } else {
      const conflict = failed.reason instanceof ApiError && failed.reason.status === 409;
      node.replaceChildren(conflict ? t('undo.tooLate') : friendlyError(failed.reason));
    }
    setTimeout(() => node.remove(), 3000);
  });
  return node;
}
