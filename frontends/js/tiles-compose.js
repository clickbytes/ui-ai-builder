// New-tile composer: a sentence goes to POST /api/copilot/tile; the draft opens in the tile dialog.
import { api, h, friendlyError, ApiError } from './core.js';
import { t } from './i18n.js';
import { icon } from './tiles-faces.js';
import { openTileDialog } from './tiles-dialog.js';

// Example chips per role (i18n keys). The role key is matched inside me.user.role, case-insensitive.
const EXAMPLES = {
  hr: ['ex.hr1', 'ex.hr2'],
  manager: ['ex.mgr1', 'ex.mgr2'],
  sales: ['ex.sales1', 'ex.sales2'],
  employee: ['ex.emp1', 'ex.emp2'],
};

// Progress lines shown while the local model works (3-8 s); they change every 1.5 s.
const PROGRESS = ['compose.p1', 'compose.p2', 'compose.p3', 'compose.p4'];
const PROGRESS_MS = 1500;

/** role: me.user.role (any case). onChanged() runs after the draft is added or a tile changes. */
export function openCompose({ role, onChanged = () => {} } = {}) {
  const roleKey = Object.keys(EXAMPLES).find((k) => String(role || '').toLowerCase().includes(k));
  const examples = roleKey ? EXAMPLES[roleKey] : Object.values(EXAMPLES).flat();

  const textarea = h('textarea', { rows: 3, maxlength: 500, placeholder: t('compose.placeholder') });
  const out = h('div', { class: 'compose-out' });
  const button = h('button', { class: 'primary' }, t('compose.build'));

  const dlg = h('dialog', { class: 'tile-dialog compose-dialog' },
    h('div', { class: 'dlg-inner' },
      h('div', { class: 'dlg-head' },
        h('span', { class: 'tile-icon' }, icon('chart')),
        h('h2', {}, t('compose.title')),
        h('button', { class: 'icon-btn', 'aria-label': t('common.close'), title: t('common.close'), onclick: () => dlg.close() }, '✕')),
      h('div', { class: 'dlg-body' },
        h('p', { class: 'muted' }, t('compose.hint')),
        textarea,
        h('div', { class: 'row chips' },
          h('span', { class: 'muted' }, t('compose.examples')),
          examples.map((k) => h('button', { class: 'chip', onclick: () => { textarea.value = t(k); textarea.focus(); } }, t(k)))),
        h('div', { class: 'row' }, button),
        out)));

  dlg.addEventListener('close', () => dlg.remove());
  dlg.addEventListener('click', (ev) => { if (ev.target === dlg) dlg.close(); });
  textarea.addEventListener('keydown', (ev) => { if (ev.key === 'Enter' && (ev.ctrlKey || ev.metaKey)) build(); });
  button.addEventListener('click', build);
  document.body.append(dlg);
  dlg.showModal();
  textarea.focus();

  async function build() {
    const intent = textarea.value.trim();
    if (!intent) {
      out.replaceChildren(h('div', { class: 'notice' }, t('compose.empty')));
      return;
    }
    button.disabled = true;
    textarea.disabled = true;
    const label = h('span', {}, t(PROGRESS[0]));
    out.replaceChildren(h('div', { class: 'compose-progress', role: 'status' }, h('span', { class: 'spinner', 'aria-hidden': 'true' }), label));
    let step = 0;
    const timer = setInterval(() => {
      step = (step + 1) % PROGRESS.length;
      label.textContent = t(PROGRESS[step]);
    }, PROGRESS_MS);
    try {
      const detail = await api('POST', '/api/copilot/tile', { intent });
      clearInterval(timer);
      if (!dlg.isConnected) return;
      dlg.close();
      openTileDialog({ detail, onChanged });
    } catch (e) {
      clearInterval(timer);
      if (!dlg.isConnected) return;
      out.replaceChildren(errorBox(e));
    } finally {
      button.disabled = false;
      textarea.disabled = false;
    }
  }
}

/** 422: the reasons as a friendly explanation box. 502: a short retry message. Others: plain error. */
function errorBox(e) {
  if (e instanceof ApiError && e.status === 422 && e.reasons.length) {
    return h('div', { class: 'reasons' },
      h('div', { class: 'reasons-title' }, t('compose.reasonsTitle')),
      h('ul', {}, e.reasons.map((r) => h('li', {}, String(r)))),
      h('div', { class: 'muted' }, t('compose.reasonsHint')));
  }
  if (e instanceof ApiError && e.status === 502) {
    return h('div', { class: 'notice warn' }, t('err.502'));
  }
  return h('div', { class: 'notice error' }, friendlyError(e));
}
