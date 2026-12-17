// Alive frontend shell (vanilla ES module). Server data only ever enters the DOM via textContent.
// Start screen: the tile board. Menu: board, outbox, activity log, built-in screens, saved views.
import { api, h, session, hooks, fmtNum } from './core.js';
import { t, setLang, getLang, onLangChange, applyStatic } from './i18n.js';
import { setCatalog } from './catalog.js';
import { renderBoard } from './tiles-board.js';
import { openTileDialog, refreshOpenTileDialog } from './tiles-dialog.js';
import { openCompose } from './tiles-compose.js';
import { renderOutbox, renderLog, stopSideTimers } from './tiles-side.js';
import { openScreen, openView, showError } from './screens.js';
import { closeRecord } from './record.js';

const state = {
  users: [],
  setup: null, // set while a prerequisite is missing: the application is blocked
  current: null, // {kind: 'board'|'outbox'|'log'|'screen'|'view', id}
};

const main = () => document.getElementById('main');

// ---------- session ----------

async function init() {
  applyStatic();
  paintLangSwitch();
  for (const btn of document.querySelectorAll('[data-lang]')) {
    btn.addEventListener('click', () => setLang(btn.dataset.lang));
  }
  const setup = await api('GET', '/api/setup');
  if (!setup.ready) { showSetup(setup); return; }
  await start();
}

// Blocks the whole UI until the server finds the tool it needs.
function showSetup(setup, retried) {
  state.setup = setup;
  document.body.classList.add('setup-blocked');
  const vars = { tool: setup.tool };
  const retry = h('button', {
    type: 'button', class: 'primary',
    onclick: async () => {
      retry.disabled = true;
      try {
        const now = await api('GET', '/api/setup');
        if (!now.ready) { showSetup(now, true); return; }
        state.setup = null;
        document.body.classList.remove('setup-blocked');
        main().replaceChildren();
        await start();
      } catch (e) { showError(e); retry.disabled = false; }
    },
  }, t('setup.retry'));
  main().replaceChildren(h('div', { class: 'card setup-card', role: 'alert' },
    h('h2', {}, t('setup.title', vars)),
    h('p', {}, t('setup.text', vars)),
    h('p', {}, t('setup.how')),
    h('pre', {}, setup.install),
    h('p', {}, h('a', { href: setup.url, target: '_blank', rel: 'noopener noreferrer' }, t('setup.docs'))),
    retried ? h('div', { class: 'notice error' }, t('setup.still', vars)) : null,
    retry));
}

async function start() {
  await loadUsers();
  if (!state.users.some((u) => u.login === session.login)) session.login = state.users[0]?.login ?? null;
  const picker = document.getElementById('user-picker');
  paintUsers();
  picker.addEventListener('change', () => switchUser(picker.value));
  await switchUser(session.login);
}

async function loadUsers() {
  state.users = await api('GET', '/api/users');
}

function paintUsers() {
  const picker = document.getElementById('user-picker');
  picker.replaceChildren(...state.users.map((u) => h('option', { value: u.login }, u.displayName)));
  picker.value = session.login;
}

async function switchUser(login) {
  closeRecord(); // the card was read with the previous user's rights
  session.login = login;
  localStorage.setItem('alive.login', login);
  session.me = null;
  try {
    await Promise.all([loadMe(), loadCatalog()]);
  } catch (e) { showError(e); return; }
  showBoard();
}

async function loadMe() {
  session.me = await api('GET', '/api/me');
  const u = session.me.user;
  document.getElementById('info').textContent = t('app.info', { role: u.roleLabel, planner: session.me.planner });
  renderMenu();
}

async function loadCatalog() {
  setCatalog(await api('GET', '/api/catalog'));
}

// ---------- language ----------

function paintLangSwitch() {
  for (const btn of document.querySelectorAll('[data-lang]')) {
    const on = btn.dataset.lang === getLang();
    btn.classList.toggle('active', on);
    btn.setAttribute('aria-pressed', String(on));
  }
}

// Switching the language re-renders everything; server strings (menu titles, manifests, labels) are refetched.
onLangChange(async () => {
  applyStatic();
  paintLangSwitch();
  if (state.setup) { showSetup(state.setup); return; }
  if (!session.login) return;
  try {
    await Promise.all([loadUsers(), loadMe(), loadCatalog()]);
  } catch (e) { showError(e); return; }
  paintUsers();
  refreshOpenTileDialog();
  showCurrent();
});

// ---------- menu ----------

function isActive(kind, id) {
  return state.current?.kind === kind && state.current?.id === id;
}

function renderMenu() {
  if (!session.me) return; // a user switch is loading: the old menu buttons may still be clicked
  const menu = document.getElementById('menu');
  const nodes = [];
  const navItem = (kind, id, label, extra) => h('button', {
    class: 'menu-item' + (isActive(kind, id) ? ' active' : ''),
    onclick: () => navigate(kind, id),
  }, h('span', {}, label), extra ?? null);

  nodes.push(navItem('board', undefined, t('menu.tiles')));
  nodes.push(navItem('outbox', undefined, t('menu.outbox')));
  nodes.push(navItem('log', undefined, t('menu.log')));

  const bySection = new Map();
  for (const s of session.me.screens) {
    if (!bySection.has(s.section)) bySection.set(s.section, []);
    bySection.get(s.section).push(s);
  }
  for (const [section, screens] of bySection) {
    nodes.push(h('h3', { 'data-section': section }, screens[0].sectionLabel));
    for (const s of screens) nodes.push(navItem('screen', s.id, s.title));
  }

  const saved = session.me.views.filter((v) => v.state === 'saved');
  if (saved.length) {
    nodes.push(h('h3', {}, t('menu.views')));
    for (const v of saved) nodes.push(navItem('view', v.id, v.title, h('small', {}, `${fmtNum(v.uses)}×`)));
  }
  menu.replaceChildren(...nodes);
}

// ---------- navigation ----------

const boardHandlers = {
  onOpenTile: (id, actionIndex) => {
    const dlg = openTileDialog({ id, actionIndex: actionIndex ?? null, onChanged: refreshBoard });
    dlg.addEventListener('close', refreshBoard);
  },
  onCompose: () => openCompose({ role: session.me?.user?.role, onChanged: refreshBoard }),
};

function refreshBoard() {
  if (state.current?.kind === 'board') renderBoard(main(), boardHandlers);
}

function showBoard() {
  navigate('board');
}

function navigate(kind, id) {
  state.current = { kind, id };
  renderMenu();
  showCurrent();
}

function showCurrent() {
  const { kind, id } = state.current || { kind: 'board' };
  stopSideTimers();
  switch (kind) {
    case 'outbox': return renderOutbox(main());
    case 'log': return renderLog(main());
    case 'screen': return openScreen(id);
    case 'view': return openView(id);
    case 'board':
    default: return renderBoard(main(), boardHandlers);
  }
}

Object.assign(hooks, {
  reloadMe: () => loadMe().catch(showError),
  openView: (id) => navigate('view', id),
  showBoard: () => showBoard(),
  markCurrent: (kind, id) => { state.current = { kind, id }; renderMenu(); },
});

init().catch(showError);
