// Form dialog (N7 of docs/FORMS-PLAN.md): one native <dialog> over an aggregate, the FormSpec from
// GET /api/forms/{id}/load. Live rules run here through forms-expr.js for instant feedback; the server recomputes
// everything and is the only authority on submit. Flow: edit -> (paste and fill) -> Save -> preview (diff) -> confirm ->
// submit. 422 marks fields; 409 opens the conflict screen (mine vs theirs per field, then Save again).
// Steps: form.steps is not used yet; every section is one page (extension point: pageSections, N10u adds forms-steps.js).
import { api, h, ApiError, friendlyError, toast } from './core.js';
import { t, pick, getLang } from './i18n.js';
import { icon } from './tiles-faces.js';
import {
  pathOf, splitPath, isEmptyValue, fieldShell, makeInput, typeOf, fromInput, toInput, setMsg,
  lockInput, suggestionStrip,
} from './forms-fields.js';

const MAX_ROWS = 50;     // FormLimits.SubListRows
const EVAL_MS = 150;     // live rules, debounced
const COMMAND_MS = 400;  // on-change commands, debounced

// forms-expr.js is agent A's module (same semantics as the server). Until it loads, every rule takes its default:
// visible, not required, not read-only, computed values keep what the user typed, every value is valid.
const STUB = {
  parse: (...args) => ({ expr: null, errors: [] }),
  evaluate: (...args) => null,
  evaluateBool: (...args) => false,
  checkRule: (...args) => true,
  ruleMessage: (...args) => '',
};
let X = STUB;
let exprLoad = null;
// (the stub takes any arguments, as the real module does)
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

let active = null; // the one open form dialog

/**
 * Opens the form for a saved root row (rowId) or an empty create form (rowId omitted).
 * onSaved(result) runs after a successful submit, once the dialog is closed.
 * @param {{id: string, rowId?: any, onSaved?: (result: any) => void}} opts
 */
export async function openFormDialog({ id, rowId = null, onSaved = () => {} }) {
  closeFormDialog();
  const head = h('div', { class: 'dlg-head' },
    h('span', { class: 'tile-icon', 'aria-hidden': 'true' }),
    h('h2', {}, ''),
    h('button', { type: 'button', class: 'icon-btn', 'aria-label': t('common.close'), title: t('common.close'), onclick: () => dlg.close() }, '✕'));
  const body = h('div', { class: 'dlg-body fm-body' }, h('div', { class: 'notice busy' }, t('app.loading')));
  const inner = h('div', { class: 'dlg-inner' }, head, body);
  const dlg = h('dialog', { class: 'tile-dialog form-dialog' }, inner);
  dlg.addEventListener('close', () => {
    dlg.remove();
    if (active?.dlg === dlg) active = null;
  });
  document.body.append(dlg);
  const ctx = {
    id, rowId, onSaved, dlg, inner, head, body, foot: null, mode: 'edit',
    form: null, today: null, fieldStates: {}, values: {}, partByName: new Map(),
    fields: new Map(), sections: [], subs: new Map(), changeCmds: new Map(),
    serverErrors: new Map(), suggestions: new Map(), cmdSeq: new Map(), cmdTimers: new Map(),
    cmdOut: null, checksBox: null, notices: null, fillMsg: null, pasteText: '',
    blocking: false, evalTimer: null, busy: false, diff: null, conflicts: null, mineValues: null, choices: new Map(),
  };
  active = ctx;
  dlg.showModal();
  try {
    await loadExpr();
    if (!dlg.isConnected) return;
    const data = await api('GET', loadUrl(ctx));
    if (!dlg.isConnected) return;
    adopt(ctx, data);
    setTitle(ctx);
    render(ctx);
  } catch (e) {
    console.error('forms: could not open the form', e);
    if (!dlg.isConnected) return;
    body.replaceChildren(h('div', { class: 'notice error' }, t('form.loadFailed'), ' ', friendlyError(e)));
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

/** Takes a load answer {form, values, fieldStates, today}. Values are copied and every part gets its container. */
function adopt(ctx, data) {
  ctx.form = data.form || {};
  ctx.today = data.today || null;
  ctx.fieldStates = data.fieldStates || {};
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
  const icons = ctx.head.querySelector('.tile-icon');
  icons.replaceChildren(icon(ctx.form.icon));
  ctx.head.querySelector('h2').textContent = pick(ctx.form, 'title') || '';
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

/** Builds the whole dialog body from the model (after load, a fill, a sub-list change, or a return from confirm). */
function render(ctx) {
  if (ctx.mode === 'confirm') return renderConfirm(ctx);
  if (ctx.mode === 'conflict') return renderConflict(ctx);
  ctx.fields = new Map();
  ctx.sections = [];
  ctx.subs = new Map();
  ctx.notices = h('div', { class: 'fm-notices' }, ...(ctx.serverNotices || []).map((m) => h('div', { class: 'notice error' }, String(m))));
  ctx.checksBox = h('div', { class: 'fm-checks' });
  ctx.cmdOut = h('div', { class: 'fm-cmd-out' });
  const sections = h('div', { class: 'fm-sections' }, pageSections(ctx).map((sec) => sectionNode(ctx, sec)).filter(Boolean));
  const commands = buttonCommands(ctx);
  const body = h('div', { class: 'dlg-body fm-body' }, ctx.notices, pasteBox(ctx), sections, ctx.checksBox, commands, ctx.cmdOut);
  const foot = h('div', { class: 'dlg-foot fm-foot' },
    h('span', { class: 'muted fm-status', 'aria-live': 'polite' }),
    h('span', { class: 'grow' }),
    h('button', { type: 'button', onclick: () => ctx.dlg.close() }, t('common.cancel')),
    h('button', { type: 'button', class: 'primary', onclick: () => onSave(ctx) }, t('form.save')));
  paint(ctx, body, foot);
  evaluate(ctx);
}

function paint(ctx, body, foot) {
  ctx.body = body;
  ctx.foot = foot;
  ctx.inner.replaceChildren(ctx.head, body, foot);
}

/** Steps extension point (N10u): until forms-steps.js exists, every section is on one page. */
function pageSections(ctx) {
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
  if (compact) entry.input.setAttribute('aria-label', label);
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
      onclick: () => removeRow(ctx, sub, i),
    }, '✕'))));
  sub.box.replaceChildren(h('table', {}, h('thead', {}, headRow), h('tbody', {}, bodyRows)));
  if (!rows.length) sub.box.append(h('div', { class: 'muted small fm-sub-empty' }, t('form.rowsEmpty')));
  sub.count.textContent = `${rows.length}/${MAX_ROWS}`;
  sub.add.disabled = rows.length >= MAX_ROWS;
}

function addRow(ctx, sub) {
  const rows = Array.isArray(ctx.values[sub.part.name]) ? ctx.values[sub.part.name] : (ctx.values[sub.part.name] = []);
  if (visibleRows(ctx, sub.part.name).length >= MAX_ROWS) return;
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
  if (!Array.isArray(rows) || !rows[index]) return;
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
    type: 'button', class: 'small', onclick: () => runCommand(ctx, c, null),
  }, pick(c, 'label') || c.name));
  return buttons.length ? h('div', { class: 'row fm-cmds' }, buttons) : null;
}

// ---------- live rules ----------

function scheduleEval(ctx) {
  clearTimeout(ctx.evalTimer);
  ctx.evalTimer = setTimeout(() => evaluate(ctx), EVAL_MS);
}

/**
 * Computed values first (repeated until stable), then visibility, required, read-only and validation per field,
 * then the form-level checks. Writes only to the DOM state of each field; nothing is sent.
 */
function evaluate(ctx) {
  if (ctx.mode !== 'edit' || !ctx.dlg.isConnected || !ctx.fields) return;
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
  let blocking = false;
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
    const locked = !!(e.fstate.readOnly || masked || e.spec.readOnly || computed || ruleTrue(ctx, e.spec.readOnlyWhen, env, false));
    const reason = masked ? (e.fstate.reason || t('form.masked'))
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
      blocking = true;
    }
    setMsg(e.shell.err, visible ? message : null);
  }

  const checks = [];
  for (const c of ctx.form.checks || []) {
    const expr = compile(c.expr);
    if (expr && !X.evaluateBool(expr, ctx.values, envRoot(ctx))) checks.push(pick(c, 'message') || t('form.invalid'));
  }
  ctx.checksBox?.replaceChildren(...checks.map((m) => h('div', { class: 'notice error fm-check' }, m)));
  ctx.blocking = blocking || checks.length > 0;
  return errors;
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
  if (!text) return;
  btn.disabled = true;
  setMsg(ctx.fillMsg, t('form.filling'), 'busy');
  try {
    const r = await api('POST', `/api/forms/${enc(ctx.id)}/fill`, { text });
    if (!ctx.dlg.isConnected) return;
    let n = 0;
    for (const [path, value] of Object.entries(r?.suggestions || {})) {
      const p = splitPath(path);
      const e = p && ctx.fields.get(pathOf(p.part, p.field, p.index));
      if (!e || e.shell.wrap.hidden || e.input.disabled) continue;
      const prev = ctx.suggestions.has(e.key) ? ctx.suggestions.get(e.key).prev : readValue(ctx, e);
      const v = coerce(e.type, value);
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

const payload = (ctx) => (ctx.rowId == null ? { values: ctx.values } : { rowId: ctx.rowId, values: ctx.values });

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
  if (ctx.busy) return;
  ctx.notices?.replaceChildren();
  evaluate(ctx);
  if (ctx.suggestions.size) {
    showNotice(ctx, t('form.aiBlocked'));
    return;
  }
  if (ctx.blocking) {
    showNotice(ctx, t('form.clientErrors'));
    ctx.body.querySelector('.fm-err:not([hidden])')?.closest('.fm-field')?.querySelector('input,select')?.focus();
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
    toast(t('form.saved'));
    ctx.dlg.close();
    ctx.onSaved?.(r);
  } catch (e) {
    handleFailure(ctx, e);
  } finally {
    setBusy(ctx, false);
  }
}

/** 422 marks the fields; 409 opens the conflict screen; anything else is a notice. */
function handleFailure(ctx, e) {
  if (!(e instanceof ApiError)) {
    toast(friendlyError(e), true);
    return;
  }
  if (e.status === 422 && Array.isArray(e.body?.errors)) {
    ctx.mode = 'edit';
    applyServerErrors(ctx, e.body.errors);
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
  const rows = Array.isArray(ctx.diff?.rows) ? ctx.diff.rows : [];
  const body = h('div', { class: 'dlg-body fm-body' },
    h('div', { class: 'fm-confirm' },
      h('h3', {}, t('form.diffTitle')),
      rows.length
        ? rows.map((row) => diffRow(row))
        : h('div', { class: 'notice' }, t('form.diffNone'))));
  const foot = h('div', { class: 'dlg-foot fm-foot' },
    h('span', { class: 'muted fm-status' }),
    h('span', { class: 'grow' }),
    h('button', { type: 'button', onclick: () => { ctx.mode = 'edit'; render(ctx); } }, t('form.back')),
    h('button', { type: 'button', class: 'primary', onclick: () => submit(ctx) }, t('form.confirmSave')));
  paint(ctx, body, foot);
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
    const pick_ = (value) => h('label', { class: 'fm-choice' },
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
      h('td', {}, pick_('mine'), pick_('theirs')));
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
 * Save again: loads the current row, applies the fields the user chose as "mine" (from the values that were
 * submitted), and previews again. The version of the fresh load is used, so the next submit is not a conflict.
 */
async function saveAgain(ctx) {
  if (ctx.busy) return;
  setBusy(ctx, true, t('form.reloading'));
  try {
    const data = await api('GET', loadUrl(ctx));
    ctx.fieldStates = data.fieldStates || {};
    ctx.today = data.today || ctx.today;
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
    await preview(ctx);
  } catch (e) {
    ctx.mode = 'edit';
    render(ctx);
    showNotice(ctx, friendlyError(e));
  } finally {
    setBusy(ctx, false);
  }
}

/**
 * The part and row (index, null for one) holding the entity id of a conflict, in the given values.
 * The root is tried first when the entity is the root's. Parts carry no entity name yet: an id clash between two
 * parts resolves to the first match (open issue: the load should name each part's entity).
 */
function locate(ctx, values, c) {
  const names = [...ctx.partByName.keys()];
  if (c.entity === ctx.form.root?.entity) names.unshift('root');
  for (const name of names) {
    const v = values[name];
    if (Array.isArray(v)) {
      const index = v.findIndex((r) => r?._id === c.id);
      if (index >= 0) return { part: name, index };
    } else if (v?._id === c.id) return { part: name, index: null };
  }
  return null;
}
