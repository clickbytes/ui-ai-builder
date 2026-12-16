// Alive frontend (vanilla ES module). Server data is only ever put into the DOM via textContent.

const state = {
  login: localStorage.getItem('alive.login') || null,
  users: [],
  me: null,
  catalog: null,
  labelMap: null,
  current: null, // {kind:'screen'|'view', id}
};

/** Tiny DOM helper: h('div', {class:'x', onclick: fn}, child, 'text'). */
function h(tag, attrs, ...children) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v == null || v === false) continue;
    if (k.startsWith('on') && typeof v === 'function') el.addEventListener(k.slice(2), v);
    else if (k === 'class') el.className = v;
    else if (k === 'value') el.value = v;
    else el.setAttribute(k, v === true ? '' : v);
  }
  for (const c of children.flat()) {
    if (c == null || c === false) continue;
    el.append(c instanceof Node ? c : document.createTextNode(String(c)));
  }
  return el;
}

class ApiError extends Error {
  constructor(status, body) {
    super(body?.message || (body?.reasons ? body.reasons.join('; ') : `Błąd ${status}`));
    this.status = status;
    this.body = body;
  }
}

async function api(method, path, body) {
  const headers = {};
  if (state.login) headers['X-User'] = state.login;
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const res = await fetch(path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await res.text();
  let data = null;
  const isJson = (res.headers.get('content-type') || '').includes('json');
  if (text && isJson) { try { data = JSON.parse(text); } catch { data = null; } }
  if (!res.ok) throw new ApiError(res.status, data || { message: text || `Błąd ${res.status}` });
  return isJson ? data : text;
}

function toast(message, isError) {
  const t = h('div', { class: 'toast' + (isError ? ' error' : '') }, message);
  document.getElementById('toasts').append(t);
  setTimeout(() => t.remove(), isError ? 8000 : 3500);
}

const fmtNum = (n) => Number(n).toLocaleString('pl-PL');

// ---------- catalog labels ----------

async function loadCatalog() {
  state.catalog = await api('GET', '/api/catalog');
  // entity -> field path -> value -> label
  const map = new Map();
  for (const e of state.catalog.entities) {
    const fields = new Map();
    for (const f of e.fields) {
      if (f.values?.length) fields.set(f.path, new Map(f.values.map((v) => [v.value, v.label])));
    }
    map.set(e.name, fields);
  }
  state.labelMap = map;
}

function catalogValues(entity, path) {
  const e = state.catalog?.entities.find((x) => x.name === entity);
  return e?.fields.find((f) => f.path === path)?.values || [];
}

function labelFor(entity, path, value) {
  return state.labelMap?.get(entity)?.get(path)?.get(value);
}

// ---------- session / menu ----------

async function init() {
  state.users = await api('GET', '/api/users');
  if (!state.users.some((u) => u.login === state.login)) state.login = state.users[0]?.login;
  const picker = document.getElementById('user-picker');
  picker.replaceChildren(...state.users.map((u) => h('option', { value: u.login }, u.displayName)));
  picker.value = state.login;
  picker.addEventListener('change', () => switchUser(picker.value));
  await switchUser(state.login);
}

async function switchUser(login) {
  state.login = login;
  localStorage.setItem('alive.login', login);
  state.catalog = null; state.labelMap = null;
  try {
    await Promise.all([loadMe(), loadCatalog()]);
  } catch (e) { showError(e); return; }
  const first = state.me.screens[0];
  if (first) openScreen(first.id); else document.getElementById('main').replaceChildren(copilotBox());
}

async function loadMe() {
  state.me = await api('GET', '/api/me');
  const u = state.me.user;
  document.getElementById('info').textContent = `${u.roleLabel} · copilot: ${state.me.planner}`;
  renderMenu();
}

function renderMenu() {
  const menu = document.getElementById('menu');
  const nodes = [];
  const bySection = new Map();
  for (const s of state.me.screens) {
    if (!bySection.has(s.section)) bySection.set(s.section, []);
    bySection.get(s.section).push(s);
  }
  const active = (kind, id) => state.current && state.current.kind === kind && state.current.id === id;
  for (const [section, screens] of bySection) {
    nodes.push(h('h3', {}, section));
    for (const s of screens) {
      nodes.push(h('button', { class: 'menu-item' + (active('screen', s.id) ? ' active' : ''), onclick: () => openScreen(s.id) }, s.title));
    }
  }
  const saved = state.me.views.filter((v) => v.state === 'saved');
  if (saved.length) {
    nodes.push(h('h3', {}, 'Moje widoki'));
    for (const v of saved) {
      nodes.push(h('button', { class: 'menu-item' + (active('view', v.id) ? ' active' : ''), onclick: () => openView(v.id) },
        h('span', {}, v.title), h('small', {}, `${fmtNum(v.uses)}×`)));
    }
  }
  menu.replaceChildren(...nodes);
}

function showError(e) {
  document.getElementById('main').replaceChildren(h('div', { class: 'notice error' }, e.message || String(e)));
}

// ---------- opening screens and views ----------

async function openScreen(id, args) {
  state.current = { kind: 'screen', id };
  renderMenu();
  const main = document.getElementById('main');
  try {
    const data = await api('POST', `/api/screens/${encodeURIComponent(id)}/run`, args ? { args } : {});
    main.replaceChildren(viewPanel({ spec: data.spec, result: data.result, actions: data.screen.actions, runAgain: (a) => openScreen(id, a), screenId: id }));
  } catch (e) { showError(e); }
}

async function openView(id, args) {
  state.current = { kind: 'view', id };
  renderMenu();
  const main = document.getElementById('main');
  try {
    const data = await api('POST', `/api/views/${id}/run`, args ? { args } : {});
    main.replaceChildren(viewPanel({ spec: data.spec, result: data.result, view: data.view, runAgain: (a) => openView(id, a) }));
    loadMe(); // refresh "uses×" counts
  } catch (e) { showError(e); }
}

// ---------- copilot ----------

function copilotBox() {
  const box = h('div', { class: 'card' });
  const input = h('input', { class: 'copilot-input', type: 'text', maxlength: '500', placeholder: 'Czego Ci brakuje? Np. pokaż osoby na urlopie wypoczynkowym i macierzyńskim' });
  const out = h('div');
  const button = h('button', { class: 'primary' }, 'Dobuduj widok');
  async function submit() {
    const intent = input.value.trim();
    if (!intent) return;
    button.disabled = true;
    out.replaceChildren(h('div', { class: 'notice busy' }, 'Copilot składa widok…'));
    try {
      const data = await api('POST', '/api/copilot', { intent });
      out.replaceChildren(draftPanel(data, out));
      loadMe();
    } catch (e) {
      if (e.status === 422) {
        out.replaceChildren(h('div', { class: 'notice error' }, 'Copilot nie może złożyć tego widoku:',
          h('ul', {}, (e.body.reasons || []).map((r) => h('li', {}, r)))));
      } else {
        out.replaceChildren(h('div', { class: 'notice error' }, e.status === 502 ? `Copilot zawiódł: ${e.message}` : e.message));
      }
    } finally { button.disabled = false; }
  }
  button.addEventListener('click', submit);
  input.addEventListener('keydown', (ev) => { if (ev.key === 'Enter') submit(); });
  box.append(h('h3', {}, 'Copilot'), h('div', { class: 'row' }, input, button), out);
  return box;
}

function draftPanel(data, container) {
  const wrap = h('div');
  const exportOut = h('div');
  const view = data.view;
  const toolbar = h('div', { class: 'row' },
    h('button', { class: 'primary', onclick: async () => {
      const title = prompt('Tytuł widoku w menu:', data.spec.title);
      if (title === null) return;
      try {
        await api('POST', `/api/views/${view.id}/save`, title.trim() ? { title: title.trim() } : {});
        toast('Widok zapisany w menu.');
        await loadMe();
        openView(view.id);
      } catch (e) { toast(e.message, true); }
    } }, 'Zapisz w menu'),
    h('button', { class: 'danger', onclick: async () => {
      try { await api('DELETE', `/api/views/${view.id}`); container.replaceChildren(); loadMe(); }
      catch (e) { toast(e.message, true); }
    } }, 'Odrzuć'),
    exportButton(view.id, exportOut));
  wrap.append(h('div', { class: 'notice ok' }, 'Szkic widoku gotowy – zapisz go w menu albo odrzuć.'), toolbar, exportOut,
    viewPanel({ spec: data.spec, result: data.result, view, runAgain: async (args) => {
      try {
        const r = await api('POST', `/api/views/${view.id}/run`, args ? { args } : {});
        wrap.replaceWith(draftPanel({ view: r.view, spec: r.spec, result: r.result }, container));
      } catch (e) { toast(e.message, true); }
    }, bare: true }));
  return wrap;
}

function exportButton(viewId, outEl) {
  return h('button', { onclick: async () => {
    try { outEl.replaceChildren(h('pre', {}, await api('GET', `/api/views/${viewId}/export`))); }
    catch (e) { toast(e.message, true); }
  } }, 'Eksport do PR');
}

// ---------- view panel ----------

function viewPanel({ spec, result, view, actions = [], runAgain, screenId, bare }) {
  const panel = h('div', { class: bare ? '' : 'stack' });
  if (!bare && state.me.canCompose) panel.append(copilotBox());

  const card = h('div', { class: 'card' });
  const exportOut = h('div');
  const head = h('h2', {}, spec.title);
  if (view?.state) head.append(h('span', { class: 'badge' }, view.state === 'saved' ? 'zapisany' : 'szkic'));
  card.append(head);

  // date range parameters
  const rangeParams = Object.entries(spec.parameters || {}).filter(([, p]) => p.type === 'dateRange');
  if (rangeParams.length) {
    // Prefill with the range the server resolved for this run (e.g. "today" -> concrete dates).
    const resolved = result.ranges || {};
    const inputs = rangeParams.map(([name, p]) => ({
      name, label: p.label || name,
      from: h('input', { type: 'date', value: resolved[name]?.from || '' }),
      to: h('input', { type: 'date', value: resolved[name]?.to || '' }),
    }));
    const row = h('div', { class: 'row' });
    for (const i of inputs) row.append(h('span', {}, `${i.label}: od`), i.from, h('span', {}, 'do'), i.to);
    row.append(h('button', { onclick: () => {
      const args = {};
      for (const i of inputs) if (i.from.value && i.to.value) args[i.name] = { from: i.from.value, to: i.to.value };
      runAgain(Object.keys(args).length ? args : undefined);
    } }, 'Odśwież'));
    card.append(row);
  }

  if (view?.id != null && !bare) {
    card.append(h('div', { class: 'row' },
      h('button', { class: 'danger', onclick: async () => {
        if (!confirm('Usunąć ten widok?')) return;
        try {
          await api('DELETE', `/api/views/${view.id}`);
          await loadMe();
          const first = state.me.screens[0];
          if (first) openScreen(first.id);
        } catch (e) { toast(e.message, true); }
      } }, 'Usuń'),
      exportButton(view.id, exportOut)), exportOut);
  }

  if (actions.includes('requestAbsence')) card.append(absenceForm(() => runAgain()));
  if (actions.includes('createCustomer')) card.append(customerForm(() => runAgain()));

  card.append(spec.component === 'summary' ? summaryView(spec, result) : tableView(spec, result, actions, () => runAgain()));
  card.append(h('details', {}, h('summary', {}, 'Specyfikacja'), h('pre', {}, JSON.stringify(spec, null, 2))));
  panel.append(card);
  return panel;
}

function cellContent(spec, col, value) {
  if (value == null) return '';
  const label = labelFor(spec.entity, col.field, value);
  if (col.field === 'type' || col.field.endsWith('.type')) {
    if (value === 'absence') return h('span', { class: 'masked' }, label || 'nieobecność');
  }
  if (label) return label;
  if (col.type === 'number') return fmtNum(value);
  if (col.type === 'bool') return value ? 'tak' : 'nie';
  return String(value);
}

const emptyNotice = () => h('div', { class: 'empty' }, 'Brak wierszy widocznych dla Twojej roli.');

function tableView(spec, result, actions, refresh) {
  if (!result.rows.length) return emptyNotice();
  const cols = result.columns;
  const decide = actions.includes('decideAbsence');
  const stage = actions.includes('changeDealStage');
  const thead = h('tr', {}, cols.map((c) => h('th', { class: c.type === 'number' ? 'num' : '' }, c.label)),
    decide || stage ? h('th', {}, 'Akcje') : null);
  const stageValues = stage ? catalogValues('deals', 'stage') : [];
  const rows = result.rows.map((r) => {
    const tr = h('tr', {}, cols.map((c) => h('td', { class: c.type === 'number' ? 'num' : '' }, cellContent(spec, c, r[c.field]))));
    if (decide || stage) {
      const td = h('td');
      if (decide && r.status === 'requested') {
        const act = (approve) => async () => {
          try { await api('POST', `/api/absences/${r._id}/decision`, { approve }); toast(approve ? 'Zatwierdzono.' : 'Odrzucono.'); refresh(); }
          catch (e) { toast(e.message, true); }
        };
        td.append(h('button', { class: 'small primary', onclick: act(true) }, 'Zatwierdź'), ' ', h('button', { class: 'small danger', onclick: act(false) }, 'Odrzuć'));
      }
      if (stage) {
        const sel = h('select', { class: 'small' }, stageValues.map((v) => h('option', { value: v.value }, v.label)));
        if (r.stage != null) sel.value = r.stage;
        sel.addEventListener('change', async () => {
          try { await api('POST', `/api/deals/${r._id}/stage`, { stage: sel.value }); toast('Zmieniono etap.'); refresh(); }
          catch (e) { toast(e.message, true); refresh(); }
        });
        td.append(sel);
      }
      tr.append(td);
    }
    return tr;
  });
  return h('div', { style: 'overflow-x:auto' }, h('table', {}, h('thead', {}, thead), h('tbody', {}, rows)));
}

function summaryView(spec, result) {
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

// ---------- forms for built-in actions ----------

function absenceForm(done) {
  const types = catalogValues('absences', 'type').filter((v) => v.value !== 'absence');
  const type = h('select', {}, types.map((v) => h('option', { value: v.value }, v.label)));
  const from = h('input', { type: 'date' });
  const to = h('input', { type: 'date' });
  const msg = h('div');
  return h('div', { class: 'card' }, h('h3', {}, 'Wniosek o nieobecność'),
    h('div', { class: 'row' }, type, h('span', {}, 'od'), from, h('span', {}, 'do'), to,
      h('button', { class: 'primary', onclick: async () => {
        try {
          await api('POST', '/api/absences', { type: type.value, from: from.value, to: to.value });
          toast('Wniosek złożony.'); done();
        } catch (e) { msg.replaceChildren(h('div', { class: 'notice error' }, e.message)); }
      } }, 'Złóż wniosek')), msg);
}

function customerForm(done) {
  const name = h('input', { type: 'text', placeholder: 'Nazwa' });
  const city = h('input', { type: 'text', placeholder: 'Miasto' });
  const industry = h('input', { type: 'text', placeholder: 'Branża' });
  const msg = h('div');
  return h('div', { class: 'card' }, h('h3', {}, 'Nowy klient'),
    h('div', { class: 'row' }, name, city, industry,
      h('button', { class: 'primary', onclick: async () => {
        try {
          await api('POST', '/api/customers', { name: name.value, city: city.value, industry: industry.value });
          toast('Klient dodany.'); done();
        } catch (e) { msg.replaceChildren(h('div', { class: 'notice error' }, e.message)); }
      } }, 'Dodaj')), msg);
}

init().catch(showError);
