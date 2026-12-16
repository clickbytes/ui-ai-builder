// Tile visuals: inline SVG icons (createElementNS only) and the five face kinds.
import { h, svg, fmtNum } from './core.js';
import { t } from './i18n.js';

// Each icon is a list of [tag, attrs] shapes on a 24x24 grid, stroked with currentColor.
const ICONS = {
  mail: [['rect', { x: 3, y: 5, width: 18, height: 14, rx: 2 }], ['path', { d: 'M3 7l9 6 9-6' }]],
  calendar: [['rect', { x: 3, y: 4, width: 18, height: 17, rx: 2 }], ['path', { d: 'M3 9h18M8 2v4M16 2v4' }]],
  chart: [['path', { d: 'M3 3v18h18' }], ['path', { d: 'M7 15l4-4 3 3 5-6' }]],
  alert: [['path', { d: 'M12 3L2 21h20L12 3z' }], ['path', { d: 'M12 10v4' }], ['circle', { cx: 12, cy: 17.5, r: 0.6, fill: 'currentColor' }]],
  clock: [['circle', { cx: 12, cy: 12, r: 9 }], ['path', { d: 'M12 7v5l3 2' }]],
  people: [['circle', { cx: 9, cy: 8, r: 4 }], ['path', { d: 'M2 21c0-4 3-7 7-7s7 3 7 7' }], ['path', { d: 'M16 4.5a4 4 0 010 7M22 21c0-3-2-5.5-5-6.5' }]],
  money: [['rect', { x: 2, y: 6, width: 20, height: 12, rx: 2 }], ['circle', { cx: 12, cy: 12, r: 2.5 }], ['path', { d: 'M6 10v4M18 10v4' }]],
  check: [['circle', { cx: 12, cy: 12, r: 9 }], ['path', { d: 'M8 12.5l2.5 2.5L16 9.5' }]],
  edit: [['path', { d: 'M4 20h4L19 9l-4-4L4 16v4z' }], ['path', { d: 'M13.5 6.5l4 4' }]],
};

export const ICON_NAMES = Object.keys(ICONS);

/** Returns an inline SVG icon node for a known name (unknown names fall back to 'chart'). */
export function icon(name) {
  const shapes = ICONS[name] || ICONS.chart;
  const el = svg('svg', {
    viewBox: '0 0 24 24', width: 22, height: 22, fill: 'none', stroke: 'currentColor',
    'stroke-width': 1.8, 'stroke-linecap': 'round', 'stroke-linejoin': 'round', 'aria-hidden': 'true',
  });
  for (const [tag, attrs] of shapes) el.append(svg(tag, attrs));
  return el;
}

function counterFace(face) {
  return h('div', { class: 'face face-counter' },
    h('div', { class: 'big' }, fmtNum(face.count ?? 0)),
    face.unit ? h('div', { class: 'unit' }, face.unit) : null);
}

function sentenceFace(face) {
  return h('div', { class: 'face face-sentence' }, face.text || '');
}

function barsFace(face) {
  const bars = (face.bars || []).slice(0, 4);
  if (!bars.length) return h('div', { class: 'face face-empty' }, t('board.noItems'));
  const max = Math.max(...bars.map((b) => Number(b.count) || 0), 1);
  return h('div', { class: 'face face-bars' }, bars.map((b) => {
    const n = Number(b.count) || 0;
    return h('div', { class: 'mini-bar' },
      h('span', { class: 'mini-label' }, b.label),
      h('span', { class: 'mini-track' }, h('span', { class: 'mini-fill', style: `width:${(n / max) * 100}%` })),
      h('span', { class: 'mini-count' }, fmtNum(n)));
  }));
}

function countdownFace(face) {
  const days = face.daysLeft;
  if (days == null) return h('div', { class: 'face face-countdown' }, h('div', { class: 'big' }, t('common.dash')));
  if (days === 0) return h('div', { class: 'face face-countdown' }, h('div', { class: 'big' }, t('board.today')));
  if (days < 0) return h('div', { class: 'face face-countdown' }, h('div', { class: 'big muted' }, t('board.past')));
  return h('div', { class: 'face face-countdown' },
    h('div', { class: 'big' }, fmtNum(days)),
    h('div', { class: 'unit' }, days === 1 ? t('board.day') : t('board.days')));
}

function listFace(face) {
  const items = (face.items || []).slice(0, 3);
  if (!items.length) return h('div', { class: 'face face-empty' }, t('board.noItems'));
  return h('ul', { class: 'face face-list' }, items.map((x) => h('li', {}, String(x))));
}

/** Renders the face of a TileFaceValue by face.kind. */
export function faceNode(face) {
  switch (face?.kind) {
    case 'sentence': return sentenceFace(face);
    case 'bars': return barsFace(face);
    case 'countdown': return countdownFace(face);
    case 'list': return listFace(face);
    case 'counter':
    default: return counterFace(face || {});
  }
}

/**
 * A board card. handlers.onOpen(tile) opens the dialog; handlers.onAction(tile, index)
 * opens the dialog with that action preselected (the first action gets the small button).
 */
export function tileCard(tile, handlers) {
  const face = tile.face || {};
  const first = (tile.actions || [])[0];
  const attention = !!face.attention;
  const card = h('article', {
    class: 'tile-card' + (attention ? ' attention' : '') + (tile.state === 'draft' ? ' draft' : ''),
    tabindex: 0, role: 'button', 'aria-label': tile.title,
    onclick: () => handlers.onOpen(tile),
    onkeydown: (ev) => { if (ev.key === 'Enter' || ev.key === ' ') { ev.preventDefault(); handlers.onOpen(tile); } },
  },
  h('header', { class: 'tile-head' },
    h('span', { class: 'tile-icon' }, icon(tile.icon)),
    h('span', { class: 'tile-title' }, tile.title),
    attention ? h('span', { class: 'pulse', title: t('board.attention'), 'aria-label': t('board.attention') }) : null),
  faceNode(face),
  h('footer', { class: 'tile-foot' },
    tile.state === 'draft' ? h('span', { class: 'badge' }, t('board.draft')) : null,
    first ? h('button', {
      class: 'small primary tile-action',
      onclick: (ev) => { ev.stopPropagation(); handlers.onAction(tile, first.index ?? 0); },
      onkeydown: (ev) => ev.stopPropagation(),
    }, first.label) : null));
  return card;
}

/** The last card of the board: starts the copilot composer. */
export function newTileCard(onNew) {
  return h('button', { class: 'tile-card tile-new', onclick: onNew },
    h('span', { class: 'tile-new-plus' }, '+'),
    h('span', { class: 'tile-new-title' }, t('board.new').replace(/^\+\s*/, '')),
    h('span', { class: 'tile-new-sub' }, t('board.newSub')));
}
