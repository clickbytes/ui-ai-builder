// Form field widgets (N7): one input per field type, the field shell (label, required mark, ƒ marker for computed
// fields, inline errors, command warnings, AI suggestion strip) and the value conversions. Server strings only enter
// the DOM as text (h() uses textContent). Used by forms-dialog.js.
import { h } from './core.js';
import { t } from './i18n.js';
import { lookupInput } from './lookup.js';

export const TYPES = ['text', 'number', 'date', 'enum', 'bool'];

let seq = 0;
const lookups = new WeakMap(); // the wrapper element of a lookup field -> its lookupInput control

/** Whether an input made by makeInput is a lookup (its value is a row id: an integer). */
export const isLookup = (input) => lookups.has(input);

/** The key of a field in errors, suggestions and warnings: "contact.email" or "addresses[1].city". */
export function pathOf(part, field, index = null) {
  return index == null ? `${part}.${field}` : `${part}[${index}].${field}`;
}

/** Splits "contact.email" or "addresses[1].city" into {part, index, field}; null when it does not match. */
export function splitPath(path) {
  const m = /^([A-Za-z_]\w*)(?:\[(\d+)\])?\.([A-Za-z_]\w*)$/.exec(String(path ?? ''));
  if (!m) return null;
  return { part: m[1], index: m[2] == null ? null : Number(m[2]), field: m[3] };
}

export const isEmptyValue = (v) => v == null || v === '' || (Array.isArray(v) && v.length === 0);

/** The JSON value an input holds (null for an empty text, date, enum or number; the chosen id for a lookup). */
export function fromInput(type, input) {
  const ctl = lookups.get(input);
  if (ctl) return ctl.getValue();
  if (type === 'bool') return input.checked;
  const raw = input.value;
  if (raw === '') return null;
  if (type === 'number') {
    const n = Number(raw);
    return Number.isFinite(n) ? n : null;
  }
  return raw;
}

/** Writes a JSON value into an input (null = empty). A lookup shows the label of the id (one request). */
export function toInput(type, input, value) {
  const ctl = lookups.get(input);
  if (ctl) {
    ctl.setValue(value ?? null);
    return;
  }
  if (type === 'bool') {
    input.checked = value === true;
    return;
  }
  input.value = value == null ? '' : String(value);
}

/** Field type from the load response (fieldStates[path].type), text when missing or unknown. */
export function typeOf(fstate) {
  return TYPES.includes(fstate?.type) ? fstate.type : 'text';
}

/**
 * The input element for a field. onInput() runs on every user change. Enum options come from
 * fstate.values [{value, label}]. A foreign key (fstate.lookup = entity) is a lookup box holding the int id.
 * Returns the element; read and write it with fromInput / toInput, lock it with lockInput, focus it with focusInput.
 */
export function makeInput(type, fstate, id, onInput) {
  if (type === 'number' && fstate?.lookup) {
    const ctl = lookupInput({ entity: String(fstate.lookup), id, onChange: () => onInput() });
    lookups.set(ctl.el, ctl);
    return ctl.el;
  }
  if (type === 'bool') return h('input', { type: 'checkbox', id, onchange: onInput });
  if (type === 'enum') {
    const options = (Array.isArray(fstate?.values) ? fstate.values : []).map((o) =>
      h('option', { value: String(o.value) }, String(o.label ?? o.value)));
    return h('select', { id, onchange: onInput }, h('option', { value: '' }, t('common.dash')), options);
  }
  if (type === 'number') return h('input', { type: 'number', step: 'any', id, oninput: onInput });
  if (type === 'date') return h('input', { type: 'date', id, oninput: onInput, onchange: onInput });
  return h('input', { type: 'text', id, oninput: onInput });
}

/**
 * The shell of one field: label (with the required mark and the ƒ marker), the input slot, an error line,
 * a warning line (command messages) and the AI suggestion strip. Methods are plain DOM updates, no re-render.
 */
export function fieldShell(path, label) {
  const id = `fm-${++seq}`;
  const req = h('span', { class: 'fm-req', 'aria-hidden': 'true', hidden: true }, '*');
  const fx = h('span', { class: 'fm-fx', title: t('form.computed'), 'aria-label': t('form.computed'), hidden: true }, 'ƒ');
  const err = h('div', { class: 'fm-msg fm-err', role: 'alert', hidden: true });
  const warn = h('div', { class: 'fm-msg fm-warn', hidden: true });
  const ai = h('div', { class: 'fm-ai', hidden: true });
  const slot = h('div', { class: 'fm-input' });
  const labelEl = h('label', { class: 'fm-label', for: id }, h('span', { class: 'fm-label-text' }, String(label ?? '')), req, fx);
  const wrap = h('div', { class: 'fm-field', 'data-path': path }, labelEl, slot, err, warn, ai);
  return { id, wrap, slot, req, fx, err, warn, ai, labelEl };
}

/** Sets a message line: text empty hides it. */
export function setMsg(el, text, tone) {
  el.textContent = text ? String(text) : '';
  el.hidden = !text;
  if (tone) el.dataset.tone = tone;
}

/**
 * Enables or locks an input. reason (server text) becomes the tooltip; the input keeps its value.
 * locked = readOnly, masked or computed: the input is disabled and shows why.
 */
export function lockInput(input, locked, reason) {
  const ctl = lookups.get(input);
  if (ctl) ctl.setDisabled(!!locked);
  else input.disabled = !!locked;
  if (locked && reason) input.title = String(reason);
  else input.removeAttribute('title');
}

/** True when the field is disabled (locked); a lookup's text box carries the state. */
export function isDisabled(input) {
  const ctl = lookups.get(input);
  return !!(ctl ? ctl.input?.disabled : input.disabled);
}

/** Focuses an input (a lookup opens its list too). */
export function focusInput(input) {
  const ctl = lookups.get(input);
  if (ctl) ctl.focus();
  else input.focus?.();
}

/** Sets the accessible name of an input (on the text box of a lookup). */
export function setAriaLabel(input, text) {
  const ctl = lookups.get(input);
  (ctl ? ctl.input : input)?.setAttribute('aria-label', text);
}

/** The suggestion strip of one field: "sugestia AI" with accept (✓) and reject (✕). */
export function suggestionStrip(onAccept, onReject) {
  return h('div', { class: 'fm-ai-row' },
    h('span', { class: 'fm-ai-tag' }, t('form.aiSuggestion')),
    h('button', { type: 'button', class: 'small primary', title: t('form.aiAccept'), 'aria-label': t('form.aiAccept'), onclick: onAccept }, '✓'),
    h('button', { type: 'button', class: 'small danger', title: t('form.aiReject'), 'aria-label': t('form.aiReject'), onclick: onReject }, '✕'));
}
