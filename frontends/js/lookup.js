// Lookup combobox (D5 of docs/DIALOGS-PLAN.md): a text box that searches the rows of one entity through
// GET /api/lookup/{entity} and keeps the id (an int) of the chosen row. pickRecord() wraps it in a small modal
// (a native <dialog>) and resolves with the picked id, or null. Server strings only enter the DOM as text.
import { api, h, friendlyError } from './core.js';
import { t } from './i18n.js';

const SEARCH_MS = 250; // debounce of the typed search
const LIMIT = 20;      // rows per answer (the server's limit)

let seq = 0;
const enc = (v) => encodeURIComponent(v);

/**
 * A lookup control for one entity. value = the chosen id (or null). onChange(id | null) runs on a user choice only;
 * setValue() writes without it. readOnly shows the label only. clearable (default true) shows the clear button.
 * Returns { el, input, setValue(id), getValue(), focus(), setDisabled(on) }. focus() also opens the list.
 */
export function lookupInput({
  entity, value = null, readOnly = false, onChange = () => {}, placeholder, id = null, label = null, clearable = true,
}) {
  const listId = `fm-lookup-list-${++seq}`;
  let chosen = null;     // the id of the chosen row
  let chosenLabel = '';  // its label (shown when the text is not being typed)
  let items = [];        // the last answer's rows
  let active = -1;       // the highlighted row (keyboard), -1 = none
  let isOpen = false;
  let isDisabled = false;
  let note = '';         // a line above the list: loading, nothing found, an error
  let timer = null;
  let reqSeq = 0;
  let labelSeq = 0;

  const input = h('input', {
    type: 'text', id, role: 'combobox', autocomplete: 'off', 'aria-autocomplete': 'list',
    'aria-expanded': 'false', 'aria-controls': listId, placeholder: placeholder ?? t('lookup.placeholder', { entity }),
    'aria-label': label,
    oninput: schedule, onkeydown: onKey, onblur: onBlur, onclick: () => { if (!isOpen) search(); },
  });
  const view = h('span', { class: 'fm-lookup-value' });
  const noteEl = h('div', { class: 'fm-lookup-note muted small', hidden: true });
  const list = h('ul', { class: 'fm-lookup-list', id: listId, role: 'listbox', onmousedown: (ev) => ev.preventDefault() });
  const pop = h('div', { class: 'fm-lookup-pop', hidden: true }, noteEl, list);
  const clearBtn = clearable && !readOnly
    ? h('button', {
      type: 'button', class: 'fm-lookup-clear', title: t('lookup.clear'), 'aria-label': t('lookup.clear'),
      onmousedown: (ev) => ev.preventDefault(), onclick: clear,
    }, '✕')
    : null;
  const el = readOnly
    ? h('div', { class: 'fm-lookup readonly' }, view)
    : h('div', { class: 'fm-lookup' }, input, clearBtn, pop);

  function paintText() {
    if (readOnly) view.textContent = chosenLabel || t('common.dash');
    else input.value = chosenLabel;
  }

  function syncClear() {
    if (clearBtn) clearBtn.hidden = chosen == null || isDisabled;
  }

  function setOpen(on) {
    isOpen = !!on && !readOnly && !isDisabled;
    pop.hidden = !isOpen;
    input.setAttribute('aria-expanded', String(isOpen));
    if (!isOpen) {
      active = -1;
      input.removeAttribute('aria-activedescendant');
    }
  }

  function paintList() {
    noteEl.textContent = note;
    noteEl.hidden = !note;
    list.replaceChildren(...items.map((it, i) => h('li', {
      id: `${listId}-${i}`, role: 'option', 'aria-selected': String(i === active),
      class: i === active ? 'active' : null, onclick: () => choose(it),
    }, h('span', { class: 'fm-lookup-label' }, String(it.label ?? it.id)),
    it.detail ? h('span', { class: 'fm-lookup-detail muted small' }, String(it.detail)) : null)));
  }

  function setActive(i) {
    active = i;
    [...list.children].forEach((li, k) => {
      li.setAttribute('aria-selected', String(k === i));
      li.classList.toggle('active', k === i);
    });
    if (i >= 0) {
      input.setAttribute('aria-activedescendant', `${listId}-${i}`);
      list.children[i]?.scrollIntoView({ block: 'nearest' });
    } else {
      input.removeAttribute('aria-activedescendant');
    }
  }

  /** The text sent as q: empty while the shown label is not being typed over (the list then shows the first rows). */
  const queryText = () => (input.value === chosenLabel ? '' : input.value.trim());

  function schedule() {
    setOpen(true);
    clearTimeout(timer);
    timer = setTimeout(search, SEARCH_MS);
  }

  function search() {
    clearTimeout(timer);
    const mine = ++reqSeq;
    setOpen(true);
    note = t('lookup.loading');
    paintList();
    api('GET', `/api/lookup/${enc(entity)}?q=${enc(queryText())}&limit=${LIMIT}`)
      .then((r) => {
        if (mine !== reqSeq) return;
        items = Array.isArray(r?.items) ? r.items : [];
        // New results: the highlight restarts (an old index could point past the list).
        active = -1;
        input.removeAttribute('aria-activedescendant');
        note = items.length ? '' : t('lookup.none');
        paintList();
      })
      .catch((e) => {
        if (mine !== reqSeq) return;
        items = [];
        note = friendlyError(e);
        paintList();
      });
  }

  function onKey(ev) {
    if (ev.key === 'ArrowDown') {
      ev.preventDefault();
      if (!isOpen) search();
      else if (items.length) setActive(Math.min(active + 1, items.length - 1));
    } else if (ev.key === 'ArrowUp') {
      ev.preventDefault();
      if (isOpen && items.length) setActive(Math.max(active - 1, 0));
    } else if (ev.key === 'Enter') {
      if (isOpen && items[active]) {
        ev.preventDefault();
        choose(items[active]);
      }
    } else if (ev.key === 'Escape') {
      // With the list open, Escape closes the list only (a dialog would otherwise close too).
      if (isOpen) {
        ev.preventDefault();
        setOpen(false);
      }
    }
  }

  function onBlur() {
    clearTimeout(timer);
    setOpen(false);
    paintText(); // text typed but not chosen is dropped
  }

  function choose(it) {
    const changed = it.id !== chosen;
    chosen = it.id;
    chosenLabel = String(it.label ?? it.id);
    paintText();
    setOpen(false);
    syncClear();
    if (changed) onChange(chosen);
  }

  function clear() {
    if (chosen == null) return;
    chosen = null;
    chosenLabel = '';
    paintText();
    setOpen(false);
    syncClear();
    input.focus();
    onChange(null);
  }

  /** Shows the label of an id: one request per change of the value (the answer is dropped when stale). */
  function setValue(v) {
    const next = v == null || v === '' ? null : v;
    if (next === chosen) return;
    chosen = next;
    chosenLabel = '';
    paintText();
    syncClear();
    if (next == null) return;
    const mine = ++labelSeq;
    const shown = (text) => {
      if (mine !== labelSeq || chosen !== next) return;
      chosenLabel = text;
      if (document.activeElement !== input) paintText();
    };
    api('GET', `/api/lookup/${enc(entity)}?ids=${enc(String(next))}`)
      .then((r) => {
        const rows = Array.isArray(r?.items) ? r.items : [];
        const hit = rows.find((it) => it.id === next) ?? rows[0];
        shown(hit ? String(hit.label ?? next) : `#${next}`);
      })
      .catch(() => shown(`#${next}`));
  }

  function setDisabled(on) {
    isDisabled = !!on;
    input.disabled = isDisabled;
    if (isDisabled) setOpen(false);
    syncClear();
  }

  function focus() {
    if (readOnly || isDisabled) return;
    input.focus();
    search();
  }

  setDisabled(false);
  paintText();
  if (value != null) setValue(value);
  return { el, input: readOnly ? null : input, setValue, getValue: () => chosen, focus, setDisabled };
}

/**
 * Modal picker of one row of an entity (a native <dialog>). Resolves with the picked id, or null when it is closed
 * (close button, Escape, backdrop) without a pick. title: the entity's label for the heading.
 */
export function pickRecord({ entity, title = null }) {
  return new Promise((resolve) => {
    let picked = null;
    const lookup = lookupInput({
      entity, clearable: false, label: t('lookup.pickTitle', { entity: title || entity }),
      onChange: (id) => { picked = id; dlg.close(); },
    });
    const dlg = h('dialog', { class: 'tile-dialog lookup-dialog' },
      h('div', { class: 'dlg-inner' },
        h('div', { class: 'dlg-head' },
          h('h2', {}, t('lookup.pickTitle', { entity: title || entity })),
          h('button', { type: 'button', class: 'icon-btn', 'aria-label': t('common.close'), title: t('common.close'), onclick: () => dlg.close() }, '✕')),
        h('div', { class: 'dlg-body lookup-body' },
          h('p', { class: 'muted small' }, t('lookup.pickHint')),
          lookup.el)));
    dlg.addEventListener('click', (ev) => { if (ev.target === dlg) dlg.close(); });
    dlg.addEventListener('close', () => {
      dlg.remove();
      resolve(picked);
    });
    document.body.append(dlg);
    dlg.showModal();
    lookup.focus();
  });
}
