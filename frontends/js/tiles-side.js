// Menu screens for the tile layer: "Skrzynka" (outbox with live undo countdown) and "Dziennik" (action log).
import { api, h, friendlyError, toast, ApiError } from './core.js';
import { t } from './i18n.js';
import { logTable, formatWhen } from './tiles-panels.js';

let liveTimers = [];

/** Stops the countdown timers of the outbox (call when another screen is opened). */
export function stopSideTimers() {
  for (const id of liveTimers) clearInterval(id);
  liveTimers = [];
}

export async function renderOutbox(container) {
  stopSideTimers();
  container.replaceChildren(h('div', { class: 'notice busy' }, t('app.loading')));
  let items;
  try {
    items = await api('GET', '/api/outbox');
  } catch (e) {
    container.replaceChildren(h('div', { class: 'notice error' }, friendlyError(e)));
    return;
  }
  const head = h('div', { class: 'screen-head' },
    h('h2', {}, t('outbox.title')),
    h('p', { class: 'muted' }, t('outbox.hint')));
  if (!items?.length) {
    container.replaceChildren(head, h('div', { class: 'empty' }, t('outbox.empty')));
    return;
  }
  const thead = h('tr', {}, [t('outbox.to'), t('outbox.subject'), t('outbox.status'), t('outbox.created'), ''].map((x) => h('th', {}, x)));
  const rows = items.map((item) => outboxRow(item, () => renderOutbox(container)));
  container.replaceChildren(head, h('div', { class: 'table-wrap' }, h('table', {}, h('thead', {}, thead), h('tbody', {}, rows))));
}

function outboxRow(item, reload) {
  const status = h('span', { class: 'status' });
  const undo = h('button', { class: 'small', onclick: async () => {
    undo.disabled = true;
    try {
      await api('POST', `/api/outbox/${encodeURIComponent(item.id)}/undo`);
      item.status = 'cancelled';
      toast(t('undo.done'));
      paint();
    } catch (e) {
      toast(e instanceof ApiError && e.status === 409 ? t('undo.tooLate') : friendlyError(e), true);
      reload();
    }
  } }, t('undo.button'));

  const sendAt = Date.parse(item.sendAfter);
  let timer = null;
  const stop = () => { if (timer) { clearInterval(timer); liveTimers = liveTimers.filter((x) => x !== timer); timer = null; } };

  // Shows "queued · N s" with the undo button until sendAfter passes; then it counts as sent.
  const paint = () => {
    if (item.status === 'queued' && !Number.isNaN(sendAt)) {
      const left = Math.ceil((sendAt - Date.now()) / 1000);
      if (left > 0) {
        status.className = 'status status-queued';
        status.textContent = `${t('status.queued')} · ${left} s`;
        undo.hidden = false;
        return;
      }
      item.status = 'sent';
    }
    stop();
    undo.hidden = true;
    status.className = `status status-${item.status}`;
    status.textContent = t(`status.${item.status}`);
  };
  paint();
  if (item.status === 'queued' && !Number.isNaN(sendAt)) {
    timer = setInterval(paint, 500);
    liveTimers.push(timer);
  }

  return h('tr', {},
    h('td', {}, h('div', {}, item.toName || ''), h('div', { class: 'muted small' }, item.toEmail || '')),
    h('td', {}, h('div', {}, item.subject || ''),
      item.body ? h('details', {}, h('summary', {}, t('outbox.body')), h('pre', { class: 'effect-body' }, String(item.body))) : null),
    h('td', {}, status),
    h('td', {}, formatWhen(item.createdAt)),
    h('td', {}, undo));
}

export async function renderLog(container) {
  stopSideTimers();
  container.replaceChildren(h('div', { class: 'notice busy' }, t('app.loading')));
  let entries;
  try {
    entries = await api('GET', '/api/actions/log');
  } catch (e) {
    container.replaceChildren(h('div', { class: 'notice error' }, friendlyError(e)));
    return;
  }
  container.replaceChildren(
    h('div', { class: 'screen-head' },
      h('h2', {}, t('log.title')),
      h('p', { class: 'muted' }, t('log.hint'))),
    logTable(entries, { empty: t('log.empty') }));
}
