// Classic screens: built-in screens, copilot views (drafts and saved views) and the small forms.
import { api, h, friendlyError, toast, session, hooks, ApiError } from './core.js';
import { t } from './i18n.js';
import { catalogValues } from './catalog.js';
import { tableView, summaryView } from './table.js';
import { attachScreen, selectionFor, onBuildModeChange } from './anchors-wand.js';
import { openRecord } from './record.js';
import './anchors-render.js'; // registers the in-place renderers (badges, row panels, banner, drafts)

const main = () => document.getElementById('main');

export function showError(e) {
  main().replaceChildren(h('div', { class: 'notice error' }, friendlyError(e)));
}

// The built-in screen on show, with its last run: build-mode and selection changes re-render it from memory.
let screen = null; // {id, data, panel}

export async function openScreen(id, args) {
  hooks.markCurrent('screen', id);
  try {
    const data = await api('POST', `/api/screens/${encodeURIComponent(id)}/run`, args ? { args } : {});
    screen = { id, data, panel: null };
    showScreen(true);
  } catch (e) { showError(e); }
}

function showScreen(refresh) {
  const { id, data } = screen;
  const panel = viewPanel({
    spec: data.spec, result: data.result, actions: data.screen.actions,
    runAgain: (a) => openScreen(id, a),
    selection: selectionFor(id, data.result.rows),
  });
  screen.panel = panel;
  main().replaceChildren(panel);
  if (data.spec.component !== 'summary') recordLinks(panel, data.spec.entity);
  attachScreen({
    screenId: id, title: data.spec.title, root: panel, result: data.result, refresh,
    rerender: () => showScreen(false),
  });
}

// Each row of a built-in table opens its record card: a link at the end of the first data cell, and a double-click.
// Clicks on controls (checkbox, pills, row menu, buttons) keep their own meaning.
function recordLinks(root, entity) {
  if (!entity) return;
  for (const tr of root.querySelectorAll('tbody tr[data-row]')) {
    const id = tr.dataset.row;
    const cell = [...tr.cells].find((td) => !td.classList.contains('check'));
    if (cell) {
      cell.append(h('button', {
        type: 'button', class: 'record-link', 'aria-label': t('record.open'), title: t('record.open'),
        onclick: (ev) => { ev.stopPropagation(); openRecord(entity, id); },
      }, '↗'));
    }
    tr.addEventListener('dblclick', (ev) => {
      if (ev.target.closest('button, input, select, textarea, a, .anchor-cell, .anchor-pill')) return;
      openRecord(entity, id);
    });
  }
}

// The "Build here" switch changes the checkboxes of the shown table: re-render it from memory.
onBuildModeChange(() => { if (screen?.panel?.isConnected) showScreen(false); });

export async function openView(id, args) {
  hooks.markCurrent('view', id);
  try {
    const data = await api('POST', `/api/views/${id}/run`, args ? { args } : {});
    main().replaceChildren(viewPanel({
      spec: data.spec, result: data.result, view: data.view,
      runAgain: (a) => openView(id, a),
    }));
    hooks.reloadMe(); // refreshes the "uses x" counters
  } catch (e) { showError(e); }
}

// ---------- copilot ----------

export function copilotBox() {
  const box = h('div', { class: 'card' });
  const input = h('input', { class: 'copilot-input', type: 'text', maxlength: '500', placeholder: t('view.copilotPlaceholder') });
  const out = h('div');
  const button = h('button', { class: 'primary' }, t('view.copilotBuild'));
  async function submit() {
    const intent = input.value.trim();
    if (!intent) return;
    button.disabled = true;
    out.replaceChildren(h('div', { class: 'notice busy' }, t('view.copilotBusy')));
    try {
      const data = await api('POST', '/api/copilot', { intent });
      out.replaceChildren(draftPanel(data, out));
      hooks.reloadMe();
    } catch (e) {
      if (e instanceof ApiError && e.status === 422) {
        out.replaceChildren(h('div', { class: 'notice error' }, t('view.copilotRefused'),
          h('ul', {}, e.reasons.map((r) => h('li', {}, String(r))))));
      } else if (e instanceof ApiError && e.status === 502) {
        out.replaceChildren(h('div', { class: 'notice error' }, `${t('view.copilotFailed')} ${t('err.502')}`));
      } else {
        out.replaceChildren(h('div', { class: 'notice error' }, friendlyError(e)));
      }
    } finally { button.disabled = false; }
  }
  button.addEventListener('click', submit);
  input.addEventListener('keydown', (ev) => { if (ev.key === 'Enter') submit(); });
  box.append(h('h3', {}, t('view.copilotTitle')), h('div', { class: 'row' }, input, button), out);
  return box;
}

function draftPanel(data, container) {
  const wrap = h('div');
  const exportOut = h('div');
  const view = data.view;
  const toolbar = h('div', { class: 'row' },
    h('button', { class: 'primary', onclick: async () => {
      const title = prompt(t('view.titlePrompt'), data.spec.title);
      if (title === null) return;
      try {
        await api('POST', `/api/views/${view.id}/save`, title.trim() ? { title: title.trim() } : {});
        toast(t('view.saveDone'));
        await hooks.reloadMe();
        hooks.openView(view.id);
      } catch (e) { toast(friendlyError(e), true); }
    } }, t('view.save')),
    h('button', { class: 'danger', onclick: async () => {
      try { await api('DELETE', `/api/views/${view.id}`); container.replaceChildren(); hooks.reloadMe(); }
      catch (e) { toast(friendlyError(e), true); }
    } }, t('view.discard')),
    exportButton(view.id, exportOut));
  wrap.append(h('div', { class: 'notice ok' }, t('view.draftNotice')), toolbar, exportOut,
    viewPanel({
      spec: data.spec, result: data.result, view,
      runAgain: async (args) => {
        try {
          const r = await api('POST', `/api/views/${view.id}/run`, args ? { args } : {});
          wrap.replaceWith(draftPanel({ view: r.view, spec: r.spec, result: r.result }, container));
        } catch (e) { toast(friendlyError(e), true); }
      },
      bare: true,
    }));
  return wrap;
}

function exportButton(viewId, outEl) {
  return h('button', { onclick: async () => {
    try { outEl.replaceChildren(h('pre', {}, await api('GET', `/api/views/${viewId}/export`))); }
    catch (e) { toast(friendlyError(e), true); }
  } }, t('view.exportPr'));
}

// ---------- view panel ----------

export function viewPanel({ spec, result, view, actions = [], runAgain, bare, selection }) {
  const panel = h('div', { class: bare ? '' : 'stack' });
  if (!bare && session.me?.canCompose) panel.append(copilotBox());

  const card = h('div', { class: 'card' });
  const exportOut = h('div');
  const head = h('h2', { class: 'panel-title' }, spec.title);
  if (view?.state) head.append(h('span', { class: 'badge' }, view.state === 'saved' ? t('view.saved') : t('view.draft')));
  card.append(head);

  // Date-range parameters, prefilled with the range the server resolved for this run.
  const rangeParams = Object.entries(spec.parameters || {}).filter(([, p]) => p.type === 'dateRange');
  if (rangeParams.length) {
    const resolved = result.ranges || {};
    const inputs = rangeParams.map(([name, p]) => ({
      name, label: p.label || name,
      from: h('input', { type: 'date', value: resolved[name]?.from || '' }),
      to: h('input', { type: 'date', value: resolved[name]?.to || '' }),
    }));
    const row = h('div', { class: 'row' });
    for (const i of inputs) row.append(h('span', {}, `${i.label}: ${t('common.from')}`), i.from, h('span', {}, t('common.to')), i.to);
    row.append(h('button', { onclick: () => {
      const args = {};
      for (const i of inputs) if (i.from.value && i.to.value) args[i.name] = { from: i.from.value, to: i.to.value };
      runAgain(Object.keys(args).length ? args : undefined);
    } }, t('common.refresh')));
    card.append(row);
  }

  if (view?.id != null && !bare) {
    card.append(h('div', { class: 'row' },
      h('button', { class: 'danger', onclick: async () => {
        if (!confirm(t('view.deleteConfirm'))) return;
        try {
          await api('DELETE', `/api/views/${view.id}`);
          await hooks.reloadMe();
          hooks.showBoard();
        } catch (e) { toast(friendlyError(e), true); }
      } }, t('view.delete')),
      exportButton(view.id, exportOut)), exportOut);
  }

  if (actions.includes('requestAbsence')) card.append(absenceForm(() => runAgain()));
  if (actions.includes('createCustomer')) card.append(customerForm(() => runAgain()));

  if (spec.component === 'summary') {
    card.append(summaryView(spec, result));
  } else {
    const rowActions = actions.includes('decideAbsence') || actions.includes('changeDealStage');
    card.append(tableView(spec, result, {
      ...(rowActions ? { rowExtra: (r) => actionCells(r, actions, () => runAgain()), extraHeader: t('view.actionsHeader') } : {}),
      selection,
    }));
  }
  card.append(h('details', {}, h('summary', {}, t('view.spec')), h('pre', {}, JSON.stringify(spec, null, 2))));
  panel.append(card);
  return panel;
}

/** Row-level actions of the classic screens: approve/reject absences, change a deal's stage. */
function actionCells(r, actions, refresh) {
  const nodes = [];
  if (actions.includes('decideAbsence') && r.status === 'requested') {
    const act = (approve) => async () => {
      try {
        await api('POST', `/api/absences/${r._id}/decision`, { approve });
        toast(approve ? t('view.approved') : t('view.rejected'));
        refresh();
      } catch (e) { toast(friendlyError(e), true); }
    };
    nodes.push(h('button', { class: 'small primary', onclick: act(true) }, t('view.approve')), ' ',
      h('button', { class: 'small danger', onclick: act(false) }, t('view.reject')));
  }
  if (actions.includes('changeDealStage')) {
    const sel = h('select', { class: 'small' }, catalogValues('deals', 'stage').map((v) => h('option', { value: v.value }, v.label)));
    if (r.stage != null) sel.value = r.stage;
    sel.addEventListener('change', async () => {
      try {
        await api('POST', `/api/deals/${r._id}/stage`, { stage: sel.value });
        toast(t('view.stageChanged'));
        refresh();
      } catch (e) { toast(friendlyError(e), true); refresh(); }
    });
    nodes.push(sel);
  }
  return nodes;
}

// ---------- forms for built-in actions ----------

function absenceForm(done) {
  const types = catalogValues('absences', 'type').filter((v) => v.value !== 'absence');
  const type = h('select', {}, types.map((v) => h('option', { value: v.value }, v.label)));
  const from = h('input', { type: 'date' });
  const to = h('input', { type: 'date' });
  const msg = h('div');
  return h('div', { class: 'card' }, h('h3', {}, t('view.absenceTitle')),
    h('div', { class: 'row' }, type, h('span', {}, t('common.from')), from, h('span', {}, t('common.to')), to,
      h('button', { class: 'primary', onclick: async () => {
        try {
          await api('POST', '/api/absences', { type: type.value, from: from.value, to: to.value });
          toast(t('view.absenceDone')); done();
        } catch (e) { msg.replaceChildren(h('div', { class: 'notice error' }, friendlyError(e))); }
      } }, t('view.absenceSubmit'))), msg);
}

function customerForm(done) {
  const name = h('input', { type: 'text', placeholder: t('view.customerName') });
  const city = h('input', { type: 'text', placeholder: t('view.customerCity') });
  const industry = h('input', { type: 'text', placeholder: t('view.customerIndustry') });
  const msg = h('div');
  return h('div', { class: 'card' }, h('h3', {}, t('view.customerTitle')),
    h('div', { class: 'row' }, name, city, industry,
      h('button', { class: 'primary', onclick: async () => {
        try {
          await api('POST', '/api/customers', { name: name.value, city: city.value, industry: industry.value });
          toast(t('view.customerDone')); done();
        } catch (e) { msg.replaceChildren(h('div', { class: 'notice error' }, friendlyError(e))); }
      } }, t('view.customerAdd'))), msg);
}
