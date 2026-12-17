// Record card (D6, contract D4 in docs/DIALOGS-PLAN.md): a side panel with one record, the records it belongs to and
// its related records. Opened from a row of a built-in screen (screens.js); the card's own links open further cards,
// with a back button. Server strings only enter the DOM as text (h() uses textContent).
import { api, h, fmtNum, friendlyError, toast } from './core.js';
import { t, onLangChange } from './i18n.js';
import { openFormDialog } from './forms-dialog.js';
import { refreshShown } from './forms-anchors.js';

const enc = encodeURIComponent;

let panel = null;    // the open <aside>, or null
let head = null;     // its heading row (back, title, close)
let body = null;     // its content, replaced on every load
let current = null;  // {entity, id} of the card on show
let stack = [];      // the cards behind it, for the back button
let seq = 0;         // a newer load makes an older answer ignored

/** Opens the card of one record. A card opened from outside (a row of a screen) starts a new back stack. */
export function openRecord(entity, id) {
  stack = [];
  show(entity, id);
}

/** Closes the side panel and forgets the back stack. */
export function closeRecord() {
  seq++;
  current = null;
  stack = [];
  panel?.remove();
  panel = head = body = null;
}

function navigate(entity, id) {
  if (current) stack.push(current);
  show(entity, id);
}

function back() {
  const prev = stack.pop();
  if (prev) show(prev.entity, prev.id);
}

async function show(entity, id) {
  // Only a card that loaded becomes the current one (a failed one never goes on the back stack).
  ensurePanel();
  const mine = ++seq;
  paintHead('', '');
  body.replaceChildren(h('div', { class: 'notice busy' }, t('record.loading')));
  try {
    const data = await api('GET', `/api/records/${enc(entity)}/${enc(id)}`);
    if (mine === seq && panel) { current = { entity, id }; paint(data); }
  } catch (e) {
    if (mine !== seq || !panel) return;
    toast(friendlyError(e), true);
    body.replaceChildren(h('div', { class: 'notice error' }, friendlyError(e)));
  }
}

function ensurePanel() {
  if (panel) return;
  head = h('div', { class: 'rc-head' });
  body = h('div', { class: 'rc-body' });
  panel = h('aside', { class: 'rc-panel', role: 'complementary', 'aria-label': t('record.open'), tabindex: '-1' }, head, body);
  // Before the toasts in the DOM, so that they stay readable over the panel.
  document.body.insertBefore(panel, document.getElementById('toasts'));
  panel.focus({ preventScroll: true });
}

function paintHead(entityLabel, title) {
  const nodes = [
    stack.length ? h('button', { type: 'button', class: 'rc-back', 'aria-label': t('record.back'), title: t('record.back'), onclick: back }, '←') : null,
    h('div', { class: 'rc-heading' },
      h('div', { class: 'rc-entity' }, entityLabel || ''),
      h('h2', { class: 'rc-title' }, title || '')),
    h('button', { type: 'button', class: 'rc-close', 'aria-label': t('record.close'), title: t('record.close'), onclick: closeRecord }, '✕'),
  ];
  head.replaceChildren(...nodes.filter(Boolean));
}

function paint(data) {
  paintHead(data.entityLabel, data.title || `#${data.id}`);
  const nodes = [
    parentsSection(data.parents),
    section(t('record.details'), fieldList(data.fields)),
    section(t('record.related'), relatedList(data.related)),
  ];
  body.replaceChildren(...nodes.filter(Boolean));
}

function section(title, ...children) {
  return h('section', { class: 'rc-section' }, h('h3', {}, title), ...children);
}

function parentsSection(parents) {
  if (!parents?.length) return null;
  return section(t('record.parent'), h('ul', { class: 'rc-parents' }, parents.map((p) => {
    const name = titleOf(p);
    return h('li', {}, h('span', { class: 'rc-muted' }, p.label), ' ', h('button', {
      type: 'button', class: 'rc-link', 'aria-label': t('record.openRelated', { title: name }),
      onclick: () => navigate(p.entity, p.id),
    }, name));
  })));
}

function fieldList(fields) {
  return h('dl', { class: 'rc-fields' }, (fields || []).flatMap((f) => [
    h('dt', {}, f.label),
    h('dd', {}, formatValue(f.value)),
  ]));
}

function relatedList(related) {
  if (!related?.length) return h('div', { class: 'rc-empty' }, t('record.empty'));
  return related.map(relatedItem);
}

function relatedItem(item) {
  const total = Number(item.total) || 0;
  const rows = item.rows || [];
  const more = total - rows.length;
  return h('details', { class: 'rc-related', open: total > 0 || null },
    h('summary', {}, h('span', {}, item.label), h('span', { class: 'rc-count' }, fmtNum(total))),
    item.canAdd ? addButton(item) : null,
    rows.length ? relatedTable(item) : h('div', { class: 'rc-empty' }, t('record.empty')),
    more > 0 ? h('div', { class: 'rc-more' }, t('record.more', { n: more })) : null);
}

function addButton(item) {
  const label = t('record.addTitle', { entity: item.label });
  return h('div', { class: 'rc-actions' },
    h('button', { type: 'button', class: 'rc-add', title: label, 'aria-label': label, onclick: () => addRelated(item) }, t('record.add')));
}

function relatedTable(item) {
  const cols = item.columns || [];
  const rows = (item.rows || []).map((r) => {
    const open = () => navigate(item.entity, r.id);
    const first = cols.length ? formatValue(r.values?.[cols[0].name]) : `#${r.id}`;
    return h('tr', {
      class: 'rc-row', tabindex: '0', title: t('record.openRelated', { title: first }),
      onclick: open, onkeydown: (ev) => { if (ev.key === 'Enter') open(); },
    }, cols.map((c) => h('td', {}, formatValue(r.values?.[c.name]))));
  });
  return h('div', { class: 'rc-table-wrap' },
    h('table', { class: 'rc-table' },
      h('thead', {}, h('tr', {}, cols.map((c) => h('th', {}, c.label)))),
      h('tbody', {}, rows)));
}

/** A quick-create form for a related entity (server D4), opened in the form dialog; the card reloads after a save. */
async function addRelated(item) {
  const card = current;
  if (!card) return;
  try {
    const res = await api('POST', `/api/records/${enc(card.entity)}/${enc(card.id)}/related/${enc(item.name)}/form`, {});
    openFormDialog({ id: res.formId, rowId: null, onSaved: () => { if (panel) show(card.entity, card.id); refreshShown(); } });
  } catch (e) {
    toast(friendlyError(e), true);
  }
}

function titleOf(x) {
  return x.title == null || x.title === '' ? `#${x.id}` : String(x.title);
}

function formatValue(v) {
  if (v == null || v === '') return '—';
  if (typeof v === 'boolean') return v ? t('common.yes') : t('common.no');
  if (typeof v === 'number') return fmtNum(v);
  return String(v);
}

// Escape closes the card unless a dialog (a form, the wand) is open over it: that one closes first.
document.addEventListener('keydown', (ev) => {
  if (ev.key !== 'Escape' || !panel) return;
  if (document.querySelector('dialog[open]')) return;
  closeRecord();
});

// Switching the language reloads the card (its labels come from the server in the current language).
onLangChange(() => { if (panel && current) show(current.entity, current.id); });
