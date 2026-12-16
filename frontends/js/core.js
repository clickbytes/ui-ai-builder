// Shared helpers: DOM builder, API client (sends X-User and X-Lang), errors, toasts.
// Server data only ever enters the DOM through textContent (h() never uses innerHTML).
import { getLang, locale, t } from './i18n.js';

/** Tiny DOM helper: h('div', {class:'x', onclick: fn}, child, 'text'). */
export function h(tag, attrs, ...children) {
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

/** SVG element helper (createElementNS, no innerHTML). */
export function svg(tag, attrs = {}) {
  const el = document.createElementNS('http://www.w3.org/2000/svg', tag);
  for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, String(v));
  return el;
}

/** Session state shared by all modules. app.js sets login on user switch and me after GET /api/me. */
export const session = {
  login: localStorage.getItem('alive.login') || null,
  me: null,
};

/** Navigation and refresh callbacks, filled in by app.js (avoids import cycles between modules). */
export const hooks = {
  reloadMe: async () => {},
  openView: (id, args) => {},
  showBoard: () => {},
  markCurrent: (kind, id) => {},
};

export class ApiError extends Error {
  constructor(status, body) {
    super(body?.message || `HTTP ${status}`);
    this.status = status;
    this.body = body || {};
  }
  get reasons() {
    return Array.isArray(this.body.reasons) ? this.body.reasons : [];
  }
}

/** Calls the API. Every call sends X-User (when known) and X-Lang. Throws ApiError on non-2xx. */
export async function api(method, path, body) {
  const headers = { 'X-Lang': getLang() };
  if (session.login) headers['X-User'] = session.login;
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  let res;
  try {
    res = await fetch(path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
  } catch {
    throw new ApiError(0, { message: t('err.network') });
  }
  const text = await res.text();
  const isJson = (res.headers.get('content-type') || '').includes('json');
  let data = null;
  if (text && isJson) {
    try { data = JSON.parse(text); } catch { data = null; }
  }
  if (!res.ok) throw new ApiError(res.status, data || { message: text });
  return isJson ? data : text;
}

/** Maps an error to a friendly sentence in the current language. Server strings are never HTML. */
export function friendlyError(e) {
  if (e instanceof ApiError) {
    if (e.status === 0) return t('err.network');
    if (e.status === 422 && e.reasons.length) return e.reasons.join(' ');
    const key = `err.${e.status}`;
    const msg = t(key);
    if (msg !== key) return msg;
  }
  return t('err.generic');
}

export function toast(message, isError) {
  const node = h('div', { class: 'toast' + (isError ? ' error' : '') }, message);
  document.getElementById('toasts').append(node);
  setTimeout(() => node.remove(), isError ? 8000 : 3500);
  return node;
}

export const fmtNum = (n) => Number(n).toLocaleString(locale());
