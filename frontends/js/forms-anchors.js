// Forms in place (N7): the entry points of a form on the built-in screens and in the menu.
//  - row ⋯ menu: rowForms [{formId, title, icon, rows}] of GET /api/screens/{id}/anchors, on the listed rows only
//  - banner: bannerForms [{formId, title, icon}] (create forms) above the table
//  - menu: forms of GET /api/menu/anchors, under a "Forms" heading at the end of the sidebar
// anchors-render.js calls the row and banner functions (its hooks are taken by the tiles, so this is a plain call);
// the menu entries are kept in sync here with their own MutationObserver. Server strings only enter the DOM as text.
import { api, h, session } from './core.js';
import { t, getLang } from './i18n.js';
import { icon } from './tiles-faces.js';
import { openFormDialog } from './forms-dialog.js';
import { shownScreen } from './anchors-wand.js';

const bodyRows = (table) => [...(table.tBodies[0]?.rows ?? [])].filter((tr) => tr.dataset.row != null);

/** The row forms that apply to one row (rows missing = every row, as for the tile anchors). */
export function formRowItems(resp, rowId) {
  return (Array.isArray(resp?.rowForms) ? resp.rowForms : [])
    .filter((f) => f && f.formId != null && (!Array.isArray(f.rows) || f.rows.some((r) => String(r) === rowId)));
}

/** Items for the row ⋯ popover, after its row actions. closePop closes the popover before the dialog opens. */
export function formPopItems(screenId, rowId, forms, closePop) {
  return forms.map((f) => h('button', {
    type: 'button', class: 'pop-item fm-pop-item',
    onclick: (ev) => {
      ev.stopPropagation();
      closePop?.();
      openForm(f.formId, Number(rowId));
    },
  }, h('span', { class: 'fm-pop-icon', 'aria-hidden': 'true' }, icon(f.icon)), String(f.title ?? '')));
}

/** Every body row needs the trailing cell when row forms exist (the ⋯ lives there), so the columns line up. */
export function formRowCells(table, resp) {
  if (!table || !(Array.isArray(resp?.rowForms) && resp.rowForms.length)) return;
  const head = table.tHead?.rows[0];
  if (head && !head.querySelector('.anchor-head')) head.append(h('th', { class: 'anchor-head' }));
  for (const tr of bodyRows(table)) {
    if (!tr.querySelector('.anchor-cell')) tr.append(h('td', { class: 'anchor-cell' }));
  }
}

/** The banner strip of create forms: a row of buttons above the table; null when there are none. */
export function formBannerBar(resp) {
  const forms = (Array.isArray(resp?.bannerForms) ? resp.bannerForms : []).filter((f) => f && f.formId != null);
  if (!forms.length) return null;
  return h('div', { class: 'fm-banner-forms' }, forms.map((f) => h('button', {
    type: 'button', class: 'small fm-form-btn', onclick: () => openForm(f.formId, null),
  }, h('span', { class: 'fm-pop-icon', 'aria-hidden': 'true' }, icon(f.icon)), String(f.title ?? ''))));
}

/** Opens a form; after a save the shown screen reloads its rows (a form can change any row on it). */
export function openForm(formId, rowId = null) {
  openFormDialog({ id: formId, rowId, onSaved: () => refreshShown() });
}

async function refreshShown() {
  const shown = shownScreen();
  if (!shown) return;
  const { openScreen } = await import('./screens.js');
  openScreen(shown.screenId);
}

// ---------- menu ----------

let menuForms = [];       // the forms of GET /api/menu/anchors for the key below
let menuKey = null;       // login|lang the menu forms were loaded for
let fetching = null;
const menuEl = () => document.getElementById('menu');

async function loadMenuForms() {
  const key = `${session.login}|${getLang()}`;
  if (menuKey === key || fetching === key) return;
  fetching = key;
  let forms = [];
  try {
    const data = await api('GET', '/api/menu/anchors');
    forms = Array.isArray(data?.forms) ? data.forms.filter((f) => f && f.formId != null) : [];
  } catch {
    forms = []; // endpoint missing or failing: the menu shows no forms
  }
  if (fetching === key) fetching = null;
  menuKey = key;
  menuForms = forms;
  syncMenu();
}

/** Puts the menu forms at the end of the sidebar; the app re-renders the menu on every navigation, so this runs again. */
function syncMenu() {
  const menu = menuEl();
  if (!menu) return;
  const count = menuForms.length ? menuForms.length + 1 : 0; // + heading
  const present = menu.querySelectorAll('.menu-form-item').length + menu.querySelectorAll('.menu-form-head').length;
  if (present === count) return;
  for (const n of menu.querySelectorAll('.menu-form-item, .menu-form-head')) n.remove();
  if (!menuForms.length) return;
  menu.append(h('h3', { class: 'menu-form-head' }, t('form.menuHead')));
  for (const f of menuForms) {
    menu.append(h('button', {
      type: 'button', class: 'menu-item menu-form-item',
      onclick: () => openForm(f.formId, null),
    }, h('span', { class: 'menu-anchor-name' },
      h('span', { class: 'menu-anchor-icon', 'aria-hidden': 'true' }, icon(f.icon)), ' ', String(f.title ?? ''))));
  }
}

// A form was added (from the wand's draft or the popup): the menu forms are fetched again.
window.addEventListener('forms:changed', () => {
  menuKey = null;
  loadMenuForms();
});

const menuWatch = menuEl();
if (menuWatch) {
  new MutationObserver(() => {
    const key = `${session.login}|${getLang()}`;
    if (menuKey !== key) loadMenuForms();
    else syncMenu();
  }).observe(menuWatch, { childList: true });
}
