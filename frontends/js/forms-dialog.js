// Form dialog (N7 of docs/FORMS-PLAN.md, N10u steps): one native <dialog> over an aggregate, the FormSpec from
// GET /api/forms/{id}/load. Live rules run here through forms-expr.js for instant feedback; the server recomputes
// everything and is the only authority on submit. Flow: edit -> (paste and fill) -> Save -> preview (diff) -> confirm ->
// submit. With form.steps: one step per page (forms-steps.js); Next checks the step on the server; the last visible
// step is the summary (its sections and the diff) and submits. 422 marks fields and jumps to their step; 409 opens the
// conflict screen. A read-only record (load: readOnly) opens with no Save and no paste-and-fill.
// Preview and submit send every loaded row with _original: its fields as the load returned them (for the server's
// field-level merge). _original is built from the snapshot of the load, never shown and never kept in the values.
// A lookup field (fieldStates[k].lookup) is a combobox over the rows of its entity (lookup.js); its value is the id.
// A picked root (form.root.pick) asks for its row first (pickRecord) and can be changed from the header.
import { api, h, ApiError, friendlyError, toast } from './core.js';
import { t, pick, getLang } from './i18n.js';
import { icon } from './tiles-faces.js';
import {
  pathOf, splitPath, isEmptyValue, fieldShell, makeInput, typeOf, fromInput, toInput, setMsg,
  lockInput, suggestionStrip, focusInput, setAriaLabel, isDisabled, isLookup,
} from './forms-fields.js';
import { pickRecord } from './lookup.js';
import {
  stepsOf, sectionsOfStep, stepOfSection, stepBar, checkStepOnServer, nextVisible, prevVisible,
} from './forms-steps.js';

const MAX_ROWS = 50;     // FormLimits.SubListRows
const EVAL_MS = 150;     // live rules, debounced
const COMMAND_MS = 400;  // on-change commands, debounced
const SYSTEM_KEYS = new Set(['_id', '_version', '_original', '_delete']);

// forms-expr.js is agent A's module (same semantics as the server). Until it loads, every rule takes its default:
// visible, not required, not read-only, computed values keep what the user typed, every value is valid.
const STUB = {
  parse: (...args) => ({ expr: null, errors: [] }),
  evaluate: (...args) => null,
  evaluateBool: (...args) => false,
  checkRule: (...args) => true,
  ruleMessage: (...args) => '',
};
let X = STUB; // (the stub takes any arguments, as the real module does)
let exprLoad = null;
const loadExpr = () => {
  if (!exprLoad) exprLoad = import('./forms-expr.js').then((m) => { X = m; return m; }).catch(() => STUB);
  return exprLoad;
};

const compiled = new WeakMap(); // spec expression object -> parsed expr (null = none or invalid: the default applies)
function compile(json) {
  if (json == null || typeof json !== 'object') return null;
  if (!compiled.has(json)) {
    let expr = null;
    try {
      const r = X.parse(json, { english: getLang() === 'en' });
      if (r?.errors?.length) console.warn('forms: expression rejected', r.errors);
      else expr = r?.expr ?? null;
    } catch (e) { console.warn('forms: expression failed', e); }
    compiled.set(json, expr);
  }
  return compiled.get(json);
}

const enc = (v) => encodeURIComponent(v);
const same = (a, b) => JSON.stringify(a ?? null) === JSON.stringify(b ?? null);
const clone = (v) => JSON.parse(JSON.stringify(v ?? null));
const isWizard = (ctx) => stepsOf(ctx.form).length > 0;
const isSummary = (ctx) => nextVisible(ctx.visibleSteps || [], ctx.wizard?.step ?? -1) == null;

let active = null; // the one open form dialog

/**
 * Opens the form for a saved root row (rowId) or an empty create form (rowId omitted).
 * onSaved(result) runs after a successful submit, once the dialog is closed.
 * A draft (the preview of POST /api/copilot/form) opens with draft = that preview: read-only, with Add and Discard.
 * @param {{id: string, rowId?: any, onSaved?: (result: any) => void, draft?: object|null, notes?: any[]}} opts
 */
export async function openFormDialog({ id, rowId = null, onSaved = () => {}, draft = null, notes = [] }) {
  closeFormDialog();
  const head = h('div', { class: 'dlg-head' },
    h('span', { class: 'tile-icon', 'aria-hidden': 'true' }),
    h('h2', {}, ''),
    h('button', { type: 'button', class: 'icon-btn', 'aria-label': t('common.close'), title: t('common.close'), onclick: () => dlg.close() }, '✕'));
  const loading = h('div', { class: 'dlg-body fm-body' }, h('div', { class: 'notice busy' }, t('app.loading')));
  const inner = h('div', { class: 'dlg-inner' }, head, loading);
  const dlg = h('dialog', { class: 'tile-dialog form-dialog' }, inner);
  dlg.addEventListener('close', () => {
    dlg.remove();
    if (active?.dlg === dlg) active = null;
  });
  document.body.append(dlg);
  const ctx = {
    id, rowId, onSaved, dlg, inner, head, body: loading, foot: null, mode: 'edit', readOnly: false,
    draft: draft ? { notes: noteList(notes) } : null, pickLabel: null,
    form: null, today: null, fieldStates: {}, values: {}, loaded: new Map(), partByName: new Map(),
    fields: new Map(), sections: [], subs: new Map(), changeCmds: new Map(),
    serverErrors: new Map(), serverNotices: [], suggestions: new Map(), cmdSeq: new Map(), cmdTimers: new Map(),
    cmdOut: null, checksBox: null, notices: null, fillMsg: null, pasteText: '',
    stepBox: null, summaryBox: null, wizard: null, visibleSteps: null,
    errors: new Map(), blocking: false, fieldBlocking: false,
    evalTimer: null, busy: false, diff: null, diffJson: null, conflicts: null, mineValues: null, choices: new Map(),
  };
  active = ctx;
  dlg.showModal();
  try {
    await loadExpr();
    if (!dlg.isConnected) return;
    // A draft (POST /api/copilot/form) comes with its preview: shown as the load would show it, read-only.
    let data = draft ? { ...draft, readOnly: true } : await api('GET', loadUrl(ctx));
    if (!dlg.isConnected) return;
    // A picked root (form.root.pick) opened without a row: the load answers with the entity to pick from, no values.
    if (!draft && data.pick && ctx.rowId == null) {
      const id = await pickRecord({ entity: data.pick.entity, title: data.pick.label });
      if (!dlg.isConnected) return;
      if (id == null) {
        dlg.close();
        return;
      }
      ctx.rowId = id;
      ctx.pickLabel = data.pick.label ?? null;
      data = await api('GET', loadUrl(ctx));
      if (!dlg.isConnected) return;
    }
    adopt(ctx, data);
    setTitle(ctx);
    render(ctx);
  } catch (e) {
    console.error('forms: could not open the form', e);
    if (!dlg.isConnected) return;
    loading.replaceChildren(h('div', { class: 'notice error' }, t('form.loadFailed'), ' ', friendlyError(e)));
  }
  return dlg;
}

export function closeFormDialog() {
  if (!active) return;
  clearTimeout(active.evalTimer);
  for (const timer of active.cmdTimers.values()) clearTimeout(timer);
  active.dlg.close();
  active = null;
}

// ---------- load and state ----------

function loadUrl(ctx) {
  return `/api/forms/${enc(ctx.id)}/load${ctx.rowId == null ? '' : `?rowId=${enc(ctx.rowId)}`}`;
}

/** Takes a load answer {form, values, fieldStates, today, readOnly}. Values are copied; _original comes from the snapshot. */
function adopt(ctx, data) {
  ctx.form = data.form || {};
  ctx.today = data.today || null;
  ctx.fieldStates = data.fieldStates || {};
  ctx.readOnly = data.readOnly === true;
  ctx.loaded = snapshotLoaded(data.values);
  ctx.values = normalizeValues(ctx.form, data.values);
  ctx.partByName = new Map([['root', { name: 'root', kind: 'one' }]]);
  for (const p of ctx.form.parts || []) ctx.partByName.set(p.name, p);
  ctx.changeCmds = new Map();
  for (const c of ctx.form.commands || []) {
    if (c.on !== 'change' || !c.field) continue;
    const key = c.field.includes('.') ? c.field : `root.${c.field}`;
    if (!ctx.changeCmds.has(key)) ctx.changeCmds.set(key, []);
    ctx.changeCmds.get(key).push(c);
  }
  ctx.wizard = null;
  ctx.visibleSteps = null;
}

/**
 * The load's field values per part and row id, as loaded (system keys left out). Sent back as _original with every
 * loaded row on preview and submit. Rebuilt from each fresh load (see saveAgain).
 */
function snapshotLoaded(values) {
  const out = new Map();
  for (const [part, v] of Object.entries(values || {})) {
    const byId = new Map();
    for (const row of Array.isArray(v) ? v : [v]) {
      if (!row || typeof row !== 'object' || row._id == null) continue;
      const fields = {};
      for (const [k, val] of Object.entries(row)) if (!SYSTEM_KEYS.has(k)) fields[k] = clone(val);
      byId.set(row._id, fields);
    }
    out.set(part, byId);
  }
  return out;
}

function normalizeValues(form, values) {
  const out = { root: { ...(values?.root || {}) } };
  for (const p of form.parts || []) {
    const v = values?.[p.name];
    if (p.kind === 'many') out[p.name] = Array.isArray(v) ? v.map((r) => ({ ...r })) : [];
    else out[p.name] = v && typeof v === 'object' && !Array.isArray(v) ? { ...v } : {};
  }
  return out;
}

function setTitle(ctx) {
  ctx.head.querySelector('.tile-icon').replaceChildren(icon(ctx.form.icon));
  const title = ctx.head.querySelector('h2');
  title.textContent = pick(ctx.form, 'title') || '';
  ctx.head.querySelector('.fm-draft-chip')?.remove();
  if (ctx.draft) title.after(h('span', { class: 'badge fm-draft-chip' }, t('board.draft')));
  ctx.head.querySelector('.fm-change-root')?.remove();
  if (ctx.form.root?.pick && !ctx.draft) {
    title.after(h('button', { type: 'button', class: 'small fm-change-root', onclick: () => changeRoot(ctx) }, t('lookup.change')));
  }
}

/**
 * "Change the choice" in the header of a picked root: picks another row and loads the form on it. Edits not saved
 * yet belong to the old row and are dropped with it. A failed load keeps the old row.
 */
async function changeRoot(ctx) {
  if (ctx.busy) return;
  const id = await pickRecord({ entity: ctx.form.root?.entity, title: ctx.pickLabel });
  if (id == null || id === ctx.rowId || !ctx.dlg.isConnected) return;
  const prev = ctx.rowId;
  ctx.rowId = id;
  try {
    const data = await api('GET', loadUrl(ctx));
    if (!ctx.dlg.isConnected) return;
    adopt(ctx, data);
    Object.assign(ctx, {
      mode: 'edit', diff: null, diffJson: null, conflicts: null, pasteText: '',
      serverErrors: new Map(), serverNotices: [], suggestions: new Map(),
    });
    setTitle(ctx);
    render(ctx);
  } catch (e) {
    ctx.rowId = prev;
    if (ctx.dlg.isConnected) toast(friendlyError(e), true);
  }
}

/** The notes of a draft as text lines (the server's strings, never HTML). */
function noteList(notes) {
  return (Array.isArray(notes) ? notes : [])
    .map((n) => (typeof n === 'string' ? n : String(n?.message ?? n?.text ?? '')))
    .filter(Boolean);
}

function readAt(values, part, index, field) {
  const p = values[part];
  if (index == null) return p && !Array.isArray(p) ? p[field] : undefined;
  return Array.isArray(p) && p[index] ? p[index][field] : undefined;
}

function writeAt(values, part, index, field, v) {
  if (index == null) {
    if (Array.isArray(values[part]) || !values[part]) return; // a sub-list needs an index
    values[part][field] = v;
  } else if (Array.isArray(values[part]) && values[part][index]) {
    values[part][index][field] = v;
  }
}

const readValue = (ctx, e) => readAt(ctx.values, e.part, e.index, e.field);

/** Writes a value into the model and its input (no event, no evaluation). */
function setAt(ctx, part, index, field, v) {
  writeAt(ctx.values, part, index, field, v);
  const e = ctx.fields.get(pathOf(part, field, index));
  if (e) toInput(e.type, e.input, v);
}

const envFor = (ctx, e) => ({ today: ctx.today, row: e && e.index != null ? { part: e.part, index: e.index } : null });
const envRoot = (ctx) => ({ today: ctx.today, row: null });

function ruleTrue(ctx, json, env, dflt) {
  if (json == null) return dflt;
  const expr = compile(json);
  return expr ? X.evaluateBool(expr, ctx.values, env) : dflt;
}

// ---------- rendering ----------

/** Builds the whole dialog body from the model (after load, a step change, a fill, a sub-list change, a conflict). */
function render(ctx) {
  if (ctx.mode === 'confirm') return renderConfirm(ctx);
  if (ctx.mode === 'conflict') return renderConflict(ctx);
  const wizard = isWizard(ctx);
  if (wizard) initWizard(ctx);
  const summary = wizard && isSummary(ctx);
  ctx.fields = new Map();
  ctx.sections = [];
  ctx.subs = new Map();
  ctx.notices = h('div', { class: 'fm-notices' },
    ...(ctx.draft?.notes || []).map((m) => h('div', { class: 'notice' }, m)),
    ...(ctx.serverNotices || []).map((m) => h('div', { class: 'notice error' }, String(m))));
  ctx.checksBox = h('div', { class: 'fm-checks' });
  ctx.cmdOut = h('div', { class: 'fm-cmd-out' });
  ctx.stepBox = wizard ? stepBar(ctx.form, ctx.visibleSteps, ctx.wizard.step) : null;
  ctx.summaryBox = summary && !ctx.readOnly
    ? h('div', { class: 'fm-summary' }, h('h3', {}, t('form.diffTitle')), h('div', { class: 'notice busy' }, t('form.previewing')))
    : null;
  const sections = h('div', { class: 'fm-sections' }, pageSections(ctx).map((sec) => sectionNode(ctx, sec)).filter(Boolean));
  const body = h('div', { class: 'dlg-body fm-body' },
    ctx.notices,
    ctx.stepBox,
    ctx.draft ? h('div', { class: 'notice fm-readonly' }, t('form.draftNote'))
      : ctx.readOnly ? h('div', { class: 'notice warn fm-readonly' }, t('form.readOnlyNote')) : null,
    !ctx.readOnly && !summary ? pasteBox(ctx) : null,
    sections,
    ctx.summaryBox,
    ctx.checksBox,
    buttonCommands(ctx),
    ctx.cmdOut);
  const extra = ctx.draft ? draftButtons(ctx) : [];
  paint(ctx, body, wizard ? wizardFoot(ctx, summary, extra) : ctx.draft ? footBase(ctx, extra) : defaultFoot(ctx));
  // Server errors on fields that are not on this page (a check of another step) are listed at the top.
  for (const [key, msg] of ctx.serverErrors) {
    if (!ctx.fields.has(key)) ctx.notices.append(h('div', { class: 'notice error' }, String(msg)));
  }
  evaluate(ctx);
  if (ctx.summaryBox) loadDiff(ctx);
}

function paint(ctx, body, foot) {
  ctx.body = body;
  ctx.foot = foot;
  ctx.inner.replaceChildren(ctx.head, body, foot);
}

/** The sections on the page: the current step's (a wizard), else all of them. */
function pageSections(ctx) {
  if (isWizard(ctx)) return sectionsOfStep(ctx.form, ctx.wizard.step);
  return Array.isArray(ctx.form.sections) ? ctx.form.sections : [];
}

function sectionNode(ctx, sec) {
  const part = ctx.partByName.get(sec.part || 'root');
  if (!part) return null;
  const title = pick(sec, 'title');
  const inner = part.kind === 'many'
    ? subList(ctx, sec, part)
    : h('div', { class: 'fm-grid' + (sec.columns === 2 ? ' cols-2' : '') },
      (sec.fields || []).map((f) => fieldNode(ctx, sec, f, part, null, { compact: false })));
  const node = h('section', { class: 'fm-section', 'data-section': sec.id }, title ? h('h3', {}, title) : null, inner);
  ctx.sections.push({ sec, node, part });
  return node;
}

/** One field: the input, its label and the state lines. Registers the entry under its path (addresses[1].city). */
function fieldNode(ctx, sec, f, part, index, { compact }) {
  const fkey = pathOf(part.name, f.field);
  const fstate = ctx.fieldStates[fkey] || {};
  const type = typeOf(fstate);
  const label = fstate.label || pick(f, 'label') || f.field;
  const shell = fieldShell(pathOf(part.name, f.field, index), label);
  if (compact) {
    shell.labelEl.hidden = true;
    shell.warn.hidden = true;
  }
  const entry = { key: pathOf(part.name, f.field, index), part: part.name, index, field: f.field, spec: f, fstate, type, shell, section: sec, input: null };
  entry.input = makeInput(type, fstate, shell.id, () => onFieldInput(ctx, entry));
  if (compact) setAriaLabel(entry.input, label);
  shell.slot.append(entry.input);
  toInput(type, entry.input, readValue(ctx, entry));
  entry.serverError = ctx.serverErrors.get(entry.key) ?? null;
  ctx.fields.set(entry.key, entry);
  if (ctx.suggestions.has(entry.key)) renderSuggestion(ctx, entry.key);
  return shell.wrap;
}

function subList(ctx, sec, part) {
  const sub = { sec, part, box: h('div', { class: 'table-wrap fm-sub-wrap' }), add: null, count: null };
  sub.add = h('button', { type: 'button', class: 'small', onclick: () => addRow(ctx, sub) }, t('form.addRow'));
  sub.count = h('span', { class: 'muted small' });
  ctx.subs.set(sec.id, sub);
  rebuildSub(ctx, sub);
  return h('div', { class: 'fm-sub' },
    h('div', { class: 'fm-sub-bar' }, h('span', { class: 'muted small' }, t('form.rowsLimit', { n: MAX_ROWS })), sub.count, sub.add),
    sub.box);
}

function visibleRows(ctx, part) {
  const rows = Array.isArray(ctx.values[part]) ? ctx.values[part] : [];
  return rows.map((r, i) => ({ r, i })).filter(({ r }) => !r?._delete);
}

/** Redraws a sub-list table and re-registers its cells. Rows keep their index in values (errors use it). */
function rebuildSub(ctx, sub) {
  const { sec, part } = sub;
  for (const key of [...ctx.fields.keys()]) if (key.startsWith(`${part.name}[`)) ctx.fields.delete(key);
  const rows = visibleRows(ctx, part.name);
  const fields = sec.fields || [];
  const headRow = h('tr', {}, fields.map((f) => {
    const fstate = ctx.fieldStates[pathOf(part.name, f.field)] || {};
    return h('th', {}, fstate.label || pick(f, 'label') || f.field);
  }), h('th', { class: 'fm-sub-actions' }));
  const bodyRows = rows.map(({ i }) => h('tr', { 'data-index': String(i) },
    fields.map((f) => h('td', {}, fieldNode(ctx, sec, f, part, i, { compact: true }))),
    h('td', { class: 'fm-sub-actions' }, h('button', {
      type: 'button', class: 'small danger', title: t('form.removeRow'), 'aria-label': t('form.removeRow'),
      disabled: ctx.readOnly,
      onclick: () => removeRow(ctx, sub, i),
    }, '✕'))));
  sub.box.replaceChildren(h('table', {}, h('thead', {}, headRow), h('tbody', {}, bodyRows)));
  if (!rows.length) sub.box.append(h('div', { class: 'muted small fm-sub-empty' }, t('form.rowsEmpty')));
  sub.count.textContent = `${rows.length}/${MAX_ROWS}`;
  sub.add.disabled = ctx.readOnly || rows.length >= MAX_ROWS;
}

function addRow(ctx, sub) {
  const rows = Array.isArray(ctx.values[sub.part.name]) ? ctx.values[sub.part.name] : (ctx.values[sub.part.name] = []);
  if (ctx.readOnly || visibleRows(ctx, sub.part.name).length >= MAX_ROWS) return;
  const row = {};
  const index = rows.length;
  rows.push(row);
  for (const f of sub.sec.fields || []) {
    if (f.default == null) continue;
    const expr = compile(f.default);
    const v = expr ? X.evaluate(expr, ctx.values, { today: ctx.today, row: { part: sub.part.name, index } }) : null;
    row[f.field] = v === undefined ? null : v;
  }
  rebuildSub(ctx, sub);
  evaluate(ctx);
}

/** An existing row is marked _delete (the server removes it); a new row is dropped. */
function removeRow(ctx, sub, index) {
  const rows = ctx.values[sub.part.name];
  if (ctx.readOnly || !Array.isArray(rows) || !rows[index]) return;
  if (rows[index]._id != null) rows[index]._delete = true;
  else {
    rows.splice(index, 1);
    for (const key of [...ctx.suggestions.keys()]) if (key.startsWith(`${sub.part.name}[`)) ctx.suggestions.delete(key);
  }
  rebuildSub(ctx, sub);
  evaluate(ctx);
}

function buttonCommands(ctx) {
  const buttons = (ctx.form.commands || []).filter((c) => c.on === 'button').map((c) => h('button', {
    type: 'button', class: 'small', disabled: ctx.readOnly, onclick: () => runCommand(ctx, c, null),
  }, pick(c, 'label') || c.name));
  return buttons.length ? h('div', { class: 'row fm-cmds' }, buttons) : null;
}

// ---------- footers ----------

function footBase(ctx, buttons) {
  return h('div', { class: 'dlg-foot fm-foot' },
    h('span', { class: 'muted fm-status', 'aria-live': 'polite' }),
    h('span', { class: 'grow' }),
    buttons,
    h('button', { type: 'button', onclick: () => ctx.dlg.close() }, ctx.readOnly ? t('common.close') : t('common.cancel')));
}

function defaultFoot(ctx) {
  return footBase(ctx, ctx.readOnly ? [] : [h('button', { type: 'button', class: 'primary', onclick: () => onSave(ctx) }, t('form.save'))]);
}

/** Back, then Next (or, on the summary, Submit; read-only has no Submit). */
function wizardFoot(ctx, summary, extra = []) {
  const back = h('button', {
    type: 'button', disabled: prevVisible(ctx.visibleSteps, ctx.wizard.step) == null, onclick: () => wizardBack(ctx),
  }, t('form.stepBack'));
  let main = null;
  if (!summary) main = h('button', { type: 'button', class: 'primary', onclick: () => wizardNext(ctx) }, t('form.stepNext'));
  else if (!ctx.readOnly) main = h('button', { type: 'button', class: 'primary', onclick: () => summarySave(ctx) }, t('form.confirmSave'));
  return footBase(ctx, [back, main, ...extra]);
}

/** A draft's own buttons: Discard (DELETE the draft) and Add (save it as a form). */
function draftButtons(ctx) {
  const add = h('button', { type: 'button', class: 'primary', onclick: () => draftAdd(ctx) }, t('form.draftAdd'));
  const discard = h('button', { type: 'button', class: 'danger', onclick: () => draftDiscard(ctx) }, t('wand.discard'));
  return [discard, add];
}

/** POST /api/forms/{id}/save: the draft becomes a form in its place; onSaved then refreshes that place. */
async function draftAdd(ctx) {
  if (ctx.busy) return;
  setBusy(ctx, true, t('form.saveBusy'));
  try {
    const r = await api('POST', `/api/forms/${enc(ctx.id)}/save`, {});
    if (!ctx.dlg.isConnected) return;
    toast(t('wand.added'));
    ctx.dlg.close();
    ctx.onSaved?.(r);
  } catch (e) {
    if (!ctx.dlg.isConnected) return;
    setBusy(ctx, false);
    toast(friendlyError(e), true);
  }
}

/** DELETE /api/forms/{id}: the draft is gone (a 404 means it is gone already). */
async function draftDiscard(ctx) {
  if (ctx.busy) return;
  setBusy(ctx, true, '');
  try {
    await api('DELETE', `/api/forms/${enc(ctx.id)}`);
  } catch (e) {
    if (!(e instanceof ApiError && e.status === 404)) {
      if (ctx.dlg.isConnected) {
        setBusy(ctx, false);
        toast(friendlyError(e), true);
      }
      return;
    }
  }
  if (!ctx.dlg.isConnected) return;
  toast(t('wand.discarded'));
  ctx.dlg.close();
}

// ---------- wizard steps (forms-steps.js holds the helpers and the check call) ----------

function initWizard(ctx) {
  if (!ctx.visibleSteps?.length) ctx.visibleSteps = localVisibleSteps(ctx);
  if (!ctx.wizard) ctx.wizard = { step: ctx.visibleSteps[0] ?? 0 };
  if (!ctx.visibleSteps.includes(ctx.wizard.step)) ctx.wizard.step = ctx.visibleSteps[0] ?? 0;
}

/** The steps whose visibleWhen holds for the values now (all of them when none does, so the form is never empty). */
function localVisibleSteps(ctx) {
  const steps = stepsOf(ctx.form);
  const vis = steps.map((_, i) => i).filter((i) => ruleTrue(ctx, steps[i].visibleWhen, envRoot(ctx), true));
  return vis.length ? vis : steps.map((_, i) => i);
}

/** Visibility changed while the user edits: the step bar follows; the page moves when its own step disappears. */
function syncSteps(ctx) {
  if (!isWizard(ctx) || !ctx.wizard) return false;
  const vis = localVisibleSteps(ctx);
  if (same(vis, ctx.visibleSteps)) return false;
  ctx.visibleSteps = vis;
  if (!vis.includes(ctx.wizard.step)) {
    ctx.wizard.step = nextVisible(vis, ctx.wizard.step) ?? vis[vis.length - 1];
    render(ctx);
    return true;
  }
  const bar = stepBar(ctx.form, vis, ctx.wizard.step);
  ctx.stepBox?.replaceWith(bar);
  ctx.stepBox = bar;
  return false;
}

/** Next: blocks on client errors, then asks the server about the step (or checks it locally when there is no endpoint). */
async function wizardNext(ctx) {
  if (ctx.busy) return;
  ctx.notices?.replaceChildren();
  evaluate(ctx);
  const cur = ctx.wizard.step;
  if (ctx.suggestions.size) {
    showNotice(ctx, t('form.aiBlocked'));
    return;
  }
  if (ctx.fieldBlocking) {
    focusFirstError(ctx);
    showNotice(ctx, t('form.clientErrors'));
    return;
  }
  if (ctx.readOnly) {
    goStep(ctx, nextVisible(ctx.visibleSteps, cur));
    return;
  }
  setBusy(ctx, true, t('form.stepChecking'));
  try {
    const body = ctx.rowId == null ? { values: ctx.values } : { rowId: ctx.rowId, values: ctx.values };
    const r = (await checkStepOnServer(ctx.id, cur, body)) ?? localStepCheck(ctx);
    if (!ctx.dlg.isConnected) return;
    if (Array.isArray(r.visibleSteps) && r.visibleSteps.length) ctx.visibleSteps = r.visibleSteps.map(Number);
    if (r.errors?.length) {
      applyServerErrors(ctx, r.errors);
      render(ctx);
      showNotice(ctx, t('form.clientErrors'));
      return;
    }
    goStep(ctx, nextVisible(ctx.visibleSteps, cur));
  } catch (e) {
    if (ctx.dlg.isConnected) handleFailure(ctx, e);
  } finally {
    setBusy(ctx, false);
  }
}

function wizardBack(ctx) {
  const prev = prevVisible(ctx.visibleSteps, ctx.wizard.step);
  if (prev != null) goStep(ctx, prev);
}

function goStep(ctx, index) {
  if (index == null) return;
  ctx.wizard.step = index;
  ctx.diff = null;
  ctx.diffJson = null;
  render(ctx);
}

/** Submit on the summary: validates again, refreshes the diff when the values changed since it, then submits. */
async function summarySave(ctx) {
  if (ctx.busy) return;
  ctx.notices?.replaceChildren();
  evaluate(ctx);
  if (ctx.suggestions.size) {
    showNotice(ctx, t('form.aiBlocked'));
    return;
  }
  if (ctx.blocking) {
    showNotice(ctx, t('form.clientErrors'));
    return;
  }
  if (ctx.diffJson !== JSON.stringify(ctx.values)) {
    await loadDiff(ctx);
    return;
  }
  await submit(ctx);
}

/** The summary's diff: POST /preview into the summary box. A 422 jumps to the step of the first error. */
async function loadDiff(ctx) {
  const box = ctx.summaryBox;
  if (!box) return;
  const json = JSON.stringify(ctx.values);
  try {
    const r = await api('POST', `/api/forms/${enc(ctx.id)}/preview`, payload(ctx));
    if (!ctx.dlg.isConnected || ctx.summaryBox !== box) return;
    ctx.diff = r?.diff || { rows: [] };
    ctx.diffJson = json;
    box.replaceChildren(h('h3', {}, t('form.diffTitle')), ...diffNodes(ctx.diff));
  } catch (e) {
    if (!ctx.dlg.isConnected || ctx.summaryBox !== box) return;
    const errors = e instanceof ApiError && e.status === 422 && Array.isArray(e.body?.errors) ? e.body.errors : null;
    if (errors) {
      applyServerErrors(ctx, errors);
      const step = firstErrorStep(ctx, errors);
      if (step != null && step !== ctx.wizard.step) {
        goStep(ctx, step); // the error is on another step: show it there (the render repeats the preview)
        return;
      }
    }
    // Same page or a failure: say so in the box, without rendering again (no loop on a persistent error).
    const messages = errors ? errors.map((x) => String(x.message ?? '')) : [friendlyError(e)];
    box.replaceChildren(h('h3', {}, t('form.diffTitle')), h('div', { class: 'notice error' }, ...messages.map((m) => h('div', {}, m))));
  }
}

/** The entries of a check for the current page (client rules); the server's answer has the same shape. */
function localStepCheck(ctx) {
  return {
    errors: [...ctx.errors].map(([path, message]) => ({ path, message })),
    visibleSteps: localVisibleSteps(ctx),
  };
}

/** The first visible step that holds a section of the errors' paths, or null. */
function firstErrorStep(ctx, errors) {
  const found = [];
  for (const err of errors) {
    const p = splitPath(err.path);
    if (!p) continue;
    const sec = (ctx.form.sections || []).find((s) => (s.part || 'root') === p.part
      && (s.fields || []).some((f) => f.field === p.field));
    const index = sec ? stepOfSection(ctx.form, sec.id) : -1;
    if (index >= 0 && (ctx.visibleSteps || []).includes(index)) found.push(index);
  }
  return found.length ? Math.min(...found) : null;
}

function focusFirstError(ctx) {
  for (const e of ctx.fields.values()) {
    if (ctx.errors.has(e.key) && !e.shell.wrap.hidden) {
      focusInput(e.input);
      return;
    }
  }
}

// ---------- live rules ----------

function scheduleEval(ctx) {
  clearTimeout(ctx.evalTimer);
  ctx.evalTimer = setTimeout(() => evaluate(ctx), EVAL_MS);
}

/**
 * Computed values first (repeated until stable), then the steps, then visibility, required, read-only and validation
 * per field, then the form-level checks. Writes only to the DOM state of each field; nothing is sent.
 * Sets ctx.errors (the page's field errors), ctx.fieldBlocking (any of them) and ctx.blocking (plus the checks).
 */
function evaluate(ctx) {
  if (ctx.mode !== 'edit' || !ctx.dlg.isConnected || !ctx.fields) return;
  if (syncSteps(ctx)) return;
  for (let pass = 0; pass < 4; pass++) {
    let changed = false;
    for (const e of ctx.fields.values()) {
      if (e.spec.compute == null) continue;
      const expr = compile(e.spec.compute);
      if (!expr) continue; // no usable expression: keep the value the user sees
      const v = X.evaluate(expr, ctx.values, envFor(ctx, e));
      if (v === undefined || same(readValue(ctx, e), v)) continue;
      writeAt(ctx.values, e.part, e.index, e.field, v);
      toInput(e.type, e.input, v);
      changed = true;
    }
    if (!changed) break;
  }

  const errors = new Map();
  let fieldBlocking = false;
  const sectionVisible = new Map();
  for (const { sec, node } of ctx.sections) {
    const vis = ruleTrue(ctx, sec.visibleWhen, envRoot(ctx), true);
    sectionVisible.set(sec.id, vis);
    node.hidden = !vis;
  }
  for (const e of ctx.fields.values()) {
    const env = envFor(ctx, e);
    const visible = sectionVisible.get(e.section.id) !== false && ruleTrue(ctx, e.spec.visibleWhen, env, true);
    const required = visible && ruleTrue(ctx, e.spec.requiredWhen, env, false);
    const masked = !!e.fstate.masked;
    const computed = e.spec.compute != null;
    const locked = !!(ctx.readOnly || e.fstate.readOnly || masked || e.spec.readOnly || computed
      || ruleTrue(ctx, e.spec.readOnlyWhen, env, false));
    const reason = ctx.readOnly ? (ctx.draft ? t('form.draftReason') : t('form.readOnly'))
      : masked ? (e.fstate.reason || t('form.masked'))
        : computed ? t('form.computed')
          : e.fstate.readOnly ? (e.fstate.reason || t('form.readOnly')) : null;

    e.shell.wrap.hidden = !visible;
    e.shell.req.hidden = !required;
    e.shell.fx.hidden = !computed;
    lockInput(e.input, locked, reason);

    let message = null;
    if (visible && !locked) message = fieldError(ctx, e, env, required);
    if (visible && !message && e.serverError) message = e.serverError;
    if (message) {
      errors.set(e.key, message);
      fieldBlocking = true;
    }
    setMsg(e.shell.err, visible ? message : null);
  }

  const checks = [];
  for (const c of ctx.form.checks || []) {
    const expr = compile(c.expr);
    if (expr && !X.evaluateBool(expr, ctx.values, envRoot(ctx))) checks.push(pick(c, 'message') || t('form.invalid'));
  }
  ctx.checksBox?.replaceChildren(...checks.map((m) => h('div', { class: 'notice error fm-check' }, m)));
  ctx.errors = errors;
  ctx.fieldBlocking = fieldBlocking;
  ctx.blocking = fieldBlocking || checks.length > 0;
}

/** The first failing rule of a visible, editable field: required, then named rules, then expressions. */
function fieldError(ctx, e, env, required) {
  const value = readValue(ctx, e);
  if (required && isEmptyValue(value)) return t('form.required');
  for (const v of e.spec.validate || []) {
    if (v.rule) {
      if (!X.checkRule(v.rule, value)) return pick(v, 'message') || X.ruleMessage(v.rule, getLang() === 'en') || t('form.invalid');
    } else if (v.expr) {
      const expr = compile(v.expr);
      if (expr && !X.evaluateBool(expr, ctx.values, env)) return pick(v, 'message') || t('form.invalid');
    }
  }
  return null;
}

// ---------- editing ----------

function onFieldInput(ctx, e) {
  if (ctx.readOnly) return;
  const v = fromInput(e.type, e.input);
  writeAt(ctx.values, e.part, e.index, e.field, v);
  e.serverError = null;
  ctx.serverErrors.delete(e.key);
  if (ctx.suggestions.has(e.key)) {
    ctx.suggestions.delete(e.key); // typing over a suggestion accepts it
    renderSuggestion(ctx, e.key);
  }
  scheduleEval(ctx);
  const cmds = ctx.changeCmds.get(`${e.part}.${e.field}`) || [];
  for (const c of cmds) scheduleCommand(ctx, c, e.index);
}

// ---------- commands ----------

function scheduleCommand(ctx, cmd, index) {
  const key = `${cmd.name}|${index ?? ''}`;
  clearTimeout(ctx.cmdTimers.get(key));
  ctx.cmdTimers.set(key, setTimeout(() => runCommand(ctx, cmd, index), COMMAND_MS));
}

/** POST /commands/{name}: {set, warnings, links}. Only the latest answer of a command is shown. */
async function runCommand(ctx, cmd, index) {
  const seq = (ctx.cmdSeq.get(cmd.name) ?? 0) + 1;
  ctx.cmdSeq.set(cmd.name, seq);
  const body = { values: ctx.values };
  if (ctx.rowId != null) body.rowId = ctx.rowId;
  if (index != null) body.index = index;
  let r;
  try {
    r = await api('POST', `/api/forms/${enc(ctx.id)}/commands/${enc(cmd.name)}`, body);
  } catch (e) {
    if (ctx.dlg.isConnected && ctx.cmdSeq.get(cmd.name) === seq) showCommandOutput(ctx, cmd, null, { warnings: [friendlyError(e)] });
    return;
  }
  if (!ctx.dlg.isConnected || ctx.cmdSeq.get(cmd.name) !== seq) return;
  for (const [path, value] of Object.entries(r?.set || {})) {
    const p = splitPath(path);
    if (!p || !ctx.partByName.has(p.part)) continue;
    const manyPart = ctx.partByName.get(p.part).kind === 'many';
    const at = p.index ?? (manyPart ? index : null);
    if (manyPart && at == null) continue; // a sub-list field needs its row
    setAt(ctx, p.part, at, p.field, value === undefined ? null : value);
  }
  showCommandOutput(ctx, cmd, commandKey(ctx, cmd, index), r || {});
  scheduleEval(ctx);
}

/** The entry key a command's field maps to: "contact.email", or the row of a sub-list field ("addresses[1].city"). */
function commandKey(ctx, cmd, index) {
  if (!cmd.field) return null;
  const p = splitPath(cmd.field.includes('.') ? cmd.field : `root.${cmd.field}`);
  if (!p) return null;
  const many = ctx.partByName.get(p.part)?.kind === 'many';
  return pathOf(p.part, p.field, p.index ?? (many ? index : null));
}

/** Warnings and links of a command: under its field when it has one, else in the command output box. */
function showCommandOutput(ctx, cmd, key, { warnings = [], links = [] }) {
  const entry = key ? ctx.fields.get(key) : null;
  const nodes = [
    ...(Array.isArray(warnings) ? warnings : []).map((m) => h('div', {}, String(m))),
    links.length ? h('div', { class: 'row fm-links' }, links.map((l) => h('button', {
      type: 'button', class: 'chip', onclick: () => openLink(ctx, l),
    }, String(l.label ?? l.screen ?? '')))) : null,
  ].filter(Boolean);
  if (entry) {
    entry.shell.warn.replaceChildren(...nodes);
    entry.shell.warn.hidden = nodes.length === 0;
  } else {
    ctx.cmdOut.replaceChildren(...nodes);
  }
}

/** A link from a command (a duplicate, a related row): opens its screen. The row focus is not supported yet. */
async function openLink(ctx, link) {
  if (!link?.screen) return;
  const { openScreen } = await import('./screens.js');
  ctx.dlg.close();
  openScreen(link.screen);
}

// ---------- paste and fill ----------

function pasteBox(ctx) {
  const ta = h('textarea', { rows: 4, maxlength: '4000', placeholder: t('form.pastePlaceholder'), 'aria-label': t('form.pasteTitle') });
  ta.value = ctx.pasteText || '';
  ta.addEventListener('input', () => { ctx.pasteText = ta.value; });
  const btn = h('button', { type: 'button', class: 'small', onclick: () => fill(ctx, ta, btn) }, t('form.fill'));
  ctx.fillMsg = h('div', { class: 'fm-fill-msg' });
  return h('details', { class: 'fm-paste' },
    h('summary', {}, t('form.pasteTitle')),
    h('p', { class: 'muted small' }, t('form.pasteHint')),
    ta,
    h('div', { class: 'row' }, btn),
    ctx.fillMsg);
}

/** POST /fill {text} -> {suggestions {path: value}}. Values are written but marked until accepted; nothing is saved. */
async function fill(ctx, ta, btn) {
  const text = ta.value.trim();
  if (!text || ctx.readOnly) return;
  btn.disabled = true;
  btn.replaceChildren(h('span', { class: 'spinner', 'aria-hidden': 'true' }), ' ', t('form.filling'));
  try {
    const r = await api('POST', `/api/forms/${enc(ctx.id)}/fill`, { text });
    if (!ctx.dlg.isConnected) return;
    let n = 0;
    for (const [path, value] of Object.entries(r?.suggestions || {})) {
      const p = splitPath(path);
      const e = p && ctx.fields.get(pathOf(p.part, p.field, p.index));
      if (!e || e.shell.wrap.hidden || isDisabled(e.input)) continue;
      const prev = ctx.suggestions.has(e.key) ? ctx.suggestions.get(e.key).prev : readValue(ctx, e);
      const v = coerce(e.type, value);
      if (isLookup(e.input) && !Number.isInteger(v)) continue; // a lookup takes a row id only
      ctx.suggestions.set(e.key, { prev, value: v });
      setAt(ctx, e.part, e.index, e.field, v);
      renderSuggestion(ctx, e.key);
      n += 1;
    }
    scheduleEval(ctx);
    setMsg(ctx.fillMsg, n ? t('form.fillDone', { n }) : t('form.fillNone'), n ? 'ok' : 'muted');
    if (n) ctx.fillMsg.append(h('button', { type: 'button', class: 'small primary', onclick: () => acceptAll(ctx) }, t('form.aiAcceptAll')));
  } catch (e) {
    if (ctx.dlg.isConnected) setMsg(ctx.fillMsg, friendlyError(e), 'error');
  } finally {
    btn.disabled = false;
    btn.textContent = t('form.fill');
  }
}

function coerce(type, v) {
  if (type === 'number' && typeof v === 'string' && v.trim() !== '' && Number.isFinite(Number(v))) return Number(v);
  if (type === 'bool' && typeof v === 'string') return v.trim().toLowerCase() === 'true';
  return v ?? null;
}

function renderSuggestion(ctx, key) {
  const e = ctx.fields.get(key);
  if (!e) return;
  const pending = ctx.suggestions.has(key);
  e.shell.ai.replaceChildren(...(pending ? [suggestionStrip(
    () => { ctx.suggestions.delete(key); renderSuggestion(ctx, key); },
    () => {
      const sug = ctx.suggestions.get(key);
      ctx.suggestions.delete(key);
      if (sug) setAt(ctx, e.part, e.index, e.field, sug.prev);
      renderSuggestion(ctx, key);
      scheduleEval(ctx);
    })] : []));
  e.shell.ai.hidden = !pending;
}

function acceptAll(ctx) {
  for (const key of [...ctx.suggestions.keys()]) {
    ctx.suggestions.delete(key);
    renderSuggestion(ctx, key);
  }
  setMsg(ctx.fillMsg, '', null);
}

// ---------- save: preview, confirm, submit ----------

/** The body of preview and submit: the values, every loaded row with its _original (as loaded). */
function payload(ctx) {
  const values = withOriginal(ctx);
  return ctx.rowId == null ? { values } : { rowId: ctx.rowId, values };
}

function withOriginal(ctx) {
  const out = {};
  for (const [name, v] of Object.entries(ctx.values)) {
    out[name] = Array.isArray(v) ? v.map((r) => attachOriginal(ctx, name, r)) : attachOriginal(ctx, name, v);
  }
  return out;
}

function attachOriginal(ctx, part, row) {
  const copy = clone(row);
  const orig = row?._id != null ? ctx.loaded.get(part)?.get(row._id) : null;
  if (orig) copy._original = clone(orig);
  return copy;
}

function setBusy(ctx, on, label = '') {
  ctx.busy = on;
  for (const b of ctx.foot?.querySelectorAll('button') || []) b.disabled = on;
  const status = ctx.foot?.querySelector('.fm-status');
  if (status) status.textContent = on ? label : '';
}

function showNotice(ctx, text) {
  ctx.notices?.replaceChildren(h('div', { class: 'notice error' }, text));
}

async function onSave(ctx) {
  if (ctx.busy || ctx.readOnly) return;
  ctx.notices?.replaceChildren();
  evaluate(ctx);
  if (ctx.suggestions.size) {
    showNotice(ctx, t('form.aiBlocked'));
    return;
  }
  if (ctx.blocking) {
    showNotice(ctx, t('form.clientErrors'));
    focusFirstError(ctx);
    return;
  }
  await preview(ctx);
}

async function preview(ctx) {
  setBusy(ctx, true, t('form.previewing'));
  try {
    const r = await api('POST', `/api/forms/${enc(ctx.id)}/preview`, payload(ctx));
    ctx.diff = r?.diff || { rows: [] };
    ctx.mode = 'confirm';
    render(ctx);
  } catch (e) {
    handleFailure(ctx, e);
  } finally {
    setBusy(ctx, false);
  }
}

async function submit(ctx) {
  if (ctx.busy) return;
  setBusy(ctx, true, t('form.saveBusy'));
  try {
    const r = await api('POST', `/api/forms/${enc(ctx.id)}/submit`, payload(ctx));
    const notes = (Array.isArray(r?.notes) ? r.notes : [])
      .map((n) => (typeof n === 'string' ? n : String(n?.message ?? ''))).filter(Boolean);
    toast(notes.length ? notes.join(' ') : t('form.saved'));
    ctx.dlg.close();
    ctx.onSaved?.(r);
  } catch (e) {
    if (ctx.dlg.isConnected) handleFailure(ctx, e);
  } finally {
    setBusy(ctx, false);
  }
}

/** 422 marks the fields (and jumps to their step); 409 opens the conflict screen; anything else is a notice. */
function handleFailure(ctx, e) {
  if (!(e instanceof ApiError)) {
    toast(friendlyError(e), true);
    return;
  }
  if (e.status === 422 && Array.isArray(e.body?.errors)) {
    ctx.mode = 'edit';
    applyServerErrors(ctx, e.body.errors);
    if (isWizard(ctx)) {
      const step = firstErrorStep(ctx, e.body.errors);
      if (step != null) ctx.wizard.step = step;
    }
    render(ctx);
    showNotice(ctx, t('form.clientErrors'));
    return;
  }
  if (e.status === 409 && e.body?.conflict) {
    const list = Array.isArray(e.body.conflict) ? e.body.conflict : [e.body.conflict];
    ctx.conflicts = list;
    ctx.mineValues = clone(ctx.values);
    ctx.choices = new Map();
    for (const c of list) for (const f of c.fields || []) ctx.choices.set(choiceKey(c, f.field), 'theirs');
    ctx.mode = 'conflict';
    render(ctx);
    return;
  }
  ctx.mode = 'edit';
  render(ctx);
  showNotice(ctx, friendlyError(e));
}

/**
 * Server errors: path "contact.email" or "addresses[1].city" marks that field (kept in ctx.serverErrors until the
 * user edits it, so a re-render keeps them); other paths go to the notices of the edit view.
 */
function applyServerErrors(ctx, errors) {
  ctx.serverErrors = new Map();
  ctx.serverNotices = [];
  for (const err of errors) {
    const p = splitPath(err.path);
    if (p && ctx.partByName.has(p.part)) ctx.serverErrors.set(pathOf(p.part, p.field, p.index), String(err.message ?? ''));
    else ctx.serverNotices.push(String(err.message ?? t('form.invalid')));
  }
}

function renderConfirm(ctx) {
  const body = h('div', { class: 'dlg-body fm-body' },
    h('div', { class: 'fm-confirm' }, h('h3', {}, t('form.diffTitle')), ...diffNodes(ctx.diff)));
  const foot = footBase(ctx, [
    h('button', { type: 'button', onclick: () => { ctx.mode = 'edit'; render(ctx); } }, t('form.back')),
    h('button', { type: 'button', class: 'primary', onclick: () => submit(ctx) }, t('form.confirmSave')),
  ]);
  paint(ctx, body, foot);
}

function diffNodes(diff) {
  const rows = Array.isArray(diff?.rows) ? diff.rows : [];
  return rows.length ? rows.map((row) => diffRow(row)) : [h('div', { class: 'notice' }, t('form.diffNone'))];
}

function diffRow(row) {
  const kind = ['create', 'update', 'delete'].includes(row.kind) ? row.kind : 'update';
  return h('div', { class: 'fm-diff-row' },
    h('div', { class: 'fm-diff-head' },
      h('strong', {}, String(row.label ?? row.entity ?? '')),
      h('span', { class: `badge fm-kind-${kind}` }, t(`form.kind.${kind}`))),
    Array.isArray(row.fields) && row.fields.length
      ? h('ul', { class: 'fm-diff-list' }, row.fields.map((f) => h('li', {},
        h('span', { class: 'fm-diff-field' }, String(f.label ?? f.field ?? '')), ' ',
        h('span', { class: 'fm-old' }, f.old == null || f.old === '' ? t('form.empty') : String(f.old)),
        ' → ',
        h('span', { class: 'fm-new' }, f.new == null || f.new === '' ? t('form.empty') : String(f.new)))))
      : null);
}

// ---------- conflict screen ----------

const choiceKey = (c, field) => `${c.entity}#${c.id}|${field}`;

function renderConflict(ctx) {
  const rows = (ctx.conflicts || []).flatMap((c) => (c.fields || []).map((f) => {
    const key = choiceKey(c, f.field);
    const name = `choice-${key}`;
    const choice = (value) => h('label', { class: 'fm-choice' },
      h('input', {
        type: 'radio', name, value,
        checked: ctx.choices.get(key) === value,
        onchange: () => ctx.choices.set(key, value),
      }),
      ' ', value === 'mine' ? t('form.mine') : t('form.theirs'));
    return h('tr', {},
      h('td', {}, String(f.label ?? f.field)),
      h('td', {}, f.mine == null ? t('form.empty') : String(f.mine)),
      h('td', {}, f.theirs == null ? t('form.empty') : String(f.theirs)),
      h('td', {}, choice('mine'), choice('theirs')));
  }));
  const body = h('div', { class: 'dlg-body fm-body' },
    h('div', { class: 'fm-conflict' },
      h('h3', {}, t('form.conflictTitle')),
      h('p', { class: 'muted' }, t('form.conflictHint')),
      h('div', { class: 'table-wrap' }, h('table', {},
        h('thead', {}, h('tr', {}, h('th', {}, ''), h('th', {}, t('form.mine')), h('th', {}, t('form.theirs')), h('th', {}, ''))),
        h('tbody', {}, rows)))));
  const foot = h('div', { class: 'dlg-foot fm-foot' },
    h('span', { class: 'muted fm-status' }),
    h('span', { class: 'grow' }),
    h('button', { type: 'button', onclick: () => { ctx.mode = 'edit'; ctx.conflicts = null; render(ctx); } }, t('form.back')),
    h('button', { type: 'button', class: 'primary', onclick: () => saveAgain(ctx) }, t('form.saveAgain')));
  paint(ctx, body, foot);
}

/**
 * Save again: loads the current row, rebuilds the loaded snapshot (_original) from that load, applies the fields the
 * user chose as "mine" (from the values that were submitted), and previews again. A wizard goes back to its summary.
 */
async function saveAgain(ctx) {
  if (ctx.busy) return;
  setBusy(ctx, true, t('form.reloading'));
  try {
    const data = await api('GET', loadUrl(ctx));
    ctx.fieldStates = data.fieldStates || {};
    ctx.today = data.today || ctx.today;
    ctx.readOnly = data.readOnly === true;
    ctx.loaded = snapshotLoaded(data.values);
    ctx.values = normalizeValues(ctx.form, data.values);
    for (const c of ctx.conflicts || []) {
      const target = locate(ctx, ctx.values, c);
      const source = locate(ctx, ctx.mineValues, c);
      if (!target || !source) continue;
      for (const f of c.fields || []) {
        if (ctx.choices.get(choiceKey(c, f.field)) !== 'mine') continue;
        writeAt(ctx.values, target.part, target.index, f.field, readAt(ctx.mineValues, source.part, source.index, f.field));
      }
    }
    ctx.conflicts = null;
    ctx.mode = 'edit';
    ctx.fields = new Map();
    ctx.serverErrors = new Map();
    ctx.serverNotices = [];
    if (isWizard(ctx)) render(ctx);
    else await preview(ctx);
  } catch (e) {
    ctx.mode = 'edit';
    render(ctx);
    showNotice(ctx, friendlyError(e));
  } finally {
    setBusy(ctx, false);
  }
}

/** The entity a part stores its rows in: the root's entity, or the part's "via" (contacts, addresses). */
const partEntity = (ctx, name) => (name === 'root' ? ctx.form.root?.entity : ctx.partByName.get(name)?.via);

/**
 * The part and row (index, null for one) holding the row of a conflict (entity and id), in the given values.
 * Only parts of the conflict's entity are tried: a root and a contact can share an id (both 1), so the id alone
 * would match the root.
 */
function locate(ctx, values, c) {
  for (const name of ctx.partByName.keys()) {
    if (partEntity(ctx, name) !== c.entity) continue;
    const v = values[name];
    if (Array.isArray(v)) {
      const index = v.findIndex((r) => r?._id === c.id);
      if (index >= 0) return { part: name, index };
    } else if (v?._id === c.id) return { part: name, index: null };
  }
  return null;
}
