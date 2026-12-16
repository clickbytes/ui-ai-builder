// Dialog panels: permission manifest, flip-card recipe, and the log table (also used by the activity log screen).
import { h, fmtNum } from './core.js';
import { t, locale } from './i18n.js';
import { faceNode } from './tiles-faces.js';

/** manifest = {reads:[], can:[], cannotSee:[]} with sentences in the user's language. */
export function permissionsPanel(manifest = {}) {
  const section = (title, items, mark, kind) => h('section', { class: `perm perm-${kind}` },
    h('h4', {}, title),
    items?.length
      ? h('ul', {}, items.map((x) => h('li', {}, h('span', { class: 'mark', 'aria-hidden': 'true' }, mark), ' ', String(x))))
      : h('div', { class: 'muted' }, t('perm.none')));
  return h('div', { class: 'perms' },
    section(t('perm.reads'), manifest.reads, '✓', 'ok'),
    section(t('perm.can'), manifest.can, '✓', 'ok'),
    section(t('perm.cannotSee'), manifest.cannotSee, '✗', 'no'),
    h('p', { class: 'muted small' }, t('perm.note')));
}

/** Flip card: front = the tile face, back = the recipe lines (plain-language, from the server). */
export function recipePanel(face, recipe) {
  const inner = h('div', { class: 'flip-inner' });
  const flip = (on) => inner.classList.toggle('flipped', on);
  const front = h('div', { class: 'flip-face flip-front' },
    faceNode(face),
    h('div', { class: 'flip-hint muted' }, t('recipe.hint')),
    h('button', { class: 'small', onclick: (ev) => { ev.stopPropagation(); flip(true); } }, t('recipe.flip')));
  const back = h('div', { class: 'flip-face flip-back' },
    h('h4', {}, t('recipe.title')),
    recipe?.length
      ? h('ol', { class: 'recipe' }, recipe.map((line) => h('li', {}, String(line))))
      : h('div', { class: 'muted' }, t('recipe.empty')),
    h('button', { class: 'small', onclick: (ev) => { ev.stopPropagation(); flip(false); } }, t('recipe.back')));
  inner.append(front, back);
  const card = h('div', { class: 'flip-card', onclick: () => flip(!inner.classList.contains('flipped')) }, inner);
  return card;
}

/**
 * Log entries (newest first): when, who, tile, action, effects, summary. Field names are read leniently.
 * The dialog history omits the tile column (it is always the same tile).
 */
export function logTable(entries, { empty = t('hist.empty'), tile = true } = {}) {
  if (!entries?.length) return h('div', { class: 'empty' }, empty);
  const head = [t('hist.when'), t('hist.who'), ...(tile ? [t('log.tile')] : []), t('hist.action'), t('hist.effects'), t('hist.summary')];
  const effectsAt = head.indexOf(t('hist.effects'));
  const rows = entries.map((e) => h('tr', {},
    h('td', {}, formatWhen(pickField(e, 'when', 'at', 'createdAt'))),
    h('td', {}, pickField(e, 'who', 'user', 'userName', 'login') ?? ''),
    tile ? h('td', {}, pickField(e, 'tile', 'tileTitle') ?? '') : null,
    h('td', {}, pickField(e, 'action', 'actionName') ?? ''),
    h('td', { class: 'num' }, fmtNum(pickField(e, 'effects', 'effectCount', 'count') ?? 0)),
    h('td', {}, pickField(e, 'summary', 'text') ?? '')));
  return h('div', { class: 'table-wrap' },
    h('table', {}, h('thead', {}, h('tr', {}, head.map((x, i) => h('th', { class: i === effectsAt ? 'num' : '' }, x)))),
      h('tbody', {}, rows)));
}

export function pickField(obj, ...keys) {
  for (const k of keys) if (obj?.[k] != null) return obj[k];
  return null;
}

export function formatWhen(value) {
  if (value == null) return '';
  const d = new Date(value);
  return Number.isNaN(d.getTime()) ? String(value) : d.toLocaleString(locale(), { dateStyle: 'short', timeStyle: 'short' });
}
