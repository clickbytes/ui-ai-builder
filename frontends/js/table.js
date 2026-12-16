// Table and bar renderers shared by built-in screens, copilot views and tile dialogs.
import { h, fmtNum } from './core.js';
import { labelFor } from './catalog.js';
import { t } from './i18n.js';

export function cellContent(spec, col, value) {
  if (value == null) return '';
  const label = labelFor(spec.entity, col.field, value);
  if (col.field === 'type' || col.field.endsWith('.type')) {
    if (value === 'absence') return h('span', { class: 'masked' }, label || t('view.absence'));
  }
  if (label) return label;
  if (col.type === 'number') return fmtNum(value);
  if (col.type === 'bool') return value ? t('common.yes') : t('common.no');
  return String(value);
}

export const emptyNotice = (text = t('data.noRows')) => h('div', { class: 'empty' }, text);

/**
 * Renders result.rows with result.columns.
 * opts.rowExtra(row) -> Node | null   extra cell at the end of each row
 * opts.extraHeader                    header text for that extra cell
 * opts.selection { ids: Set, onChange() }  adds a checkbox per row (keyed by row._id) and select-all
 */
export function tableView(spec, result, opts = {}) {
  if (!result.rows.length) return emptyNotice();
  const cols = result.columns;
  const { rowExtra, extraHeader, selection } = opts;
  const rowBoxes = [];
  let headBox = null;

  const syncHead = () => {
    if (headBox) headBox.checked = result.rows.every((r) => selection.ids.has(r._id));
  };

  const headCells = [];
  if (selection) {
    headBox = h('input', { type: 'checkbox', 'aria-label': t('data.selectAll'), title: t('data.selectAll') });
    headBox.addEventListener('change', () => {
      for (const { row, box } of rowBoxes) {
        if (headBox.checked) selection.ids.add(row._id); else selection.ids.delete(row._id);
        box.checked = headBox.checked;
      }
      selection.onChange?.();
    });
    headCells.push(h('th', { class: 'check' }, headBox));
  }
  headCells.push(...cols.map((c) => h('th', { class: c.type === 'number' ? 'num' : '', 'data-field': c.field }, c.label)));
  if (rowExtra) headCells.push(h('th', {}, extraHeader || ''));

  const rows = result.rows.map((r) => {
    const cells = [];
    if (selection) {
      const box = h('input', { type: 'checkbox', 'aria-label': `#${r._id}` });
      box.checked = selection.ids.has(r._id);
      box.addEventListener('change', () => {
        if (box.checked) selection.ids.add(r._id); else selection.ids.delete(r._id);
        syncHead();
        selection.onChange?.();
      });
      rowBoxes.push({ row: r, box });
      cells.push(h('td', { class: 'check' }, box));
    }
    cells.push(...cols.map((c) => h('td', { class: c.type === 'number' ? 'num' : '', 'data-field': c.field }, cellContent(spec, c, r[c.field]))));
    if (rowExtra) cells.push(h('td', {}, rowExtra(r)));
    return h('tr', { class: selection && selection.ids.has(r._id) ? 'selected' : '', 'data-row': r._id }, cells);
  });
  syncHead();
  return h('div', { class: 'table-wrap' }, h('table', {}, h('thead', {}, h('tr', {}, headCells)), h('tbody', {}, rows)));
}

/** Horizontal bars for summary results (first column = group, count column = count). */
export function summaryView(spec, result) {
  if (!result.rows.length) return emptyNotice();
  const [groupCol] = result.columns;
  const max = Math.max(...result.rows.map((r) => Number(r.count) || 0), 1);
  const nodes = [];
  for (const r of result.rows) {
    const n = Number(r.count) || 0;
    nodes.push(h('div', {}, cellContent(spec, groupCol, r[groupCol.field])),
      h('div', { class: 'bar-track' }, h('div', { class: 'bar', style: `width:${(n / max) * 100}%` })),
      h('div', { class: 'count' }, fmtNum(n)));
  }
  return h('div', { class: 'bars' }, nodes);
}
