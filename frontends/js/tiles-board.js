// The tile board, the home screen ("Moje kafelki"): GET /api/tiles -> one card per tile, then "+ Nowy kafelek".
import { api, h, friendlyError } from './core.js';
import { t } from './i18n.js';
import { tileCard, newTileCard } from './tiles-faces.js';

/**
 * onOpenTile(id, actionIndex?) opens the tile dialog (actionIndex preselects a card's action).
 * onCompose() opens the new-tile composer.
 */
export async function renderBoard(container, { onOpenTile, onCompose }) {
  container.replaceChildren(h('div', { class: 'notice busy' }, t('app.loading')));
  let tiles;
  try {
    tiles = await api('GET', '/api/tiles');
  } catch (e) {
    container.replaceChildren(h('div', { class: 'notice error' }, friendlyError(e)));
    return;
  }
  const cards = (tiles || []).map((tile) => tileCard(tile, {
    onOpen: (tl) => onOpenTile(tl.id),
    onAction: (tl, index) => onOpenTile(tl.id, index),
  }));
  const empty = tiles?.length ? null
    : h('div', { class: 'board-empty' },
      h('p', {}, t('board.empty')),
      h('p', { class: 'muted' }, t('board.emptyHint')));
  container.replaceChildren(
    h('div', { class: 'screen-head' },
      h('h2', {}, t('board.title')),
      h('p', { class: 'muted' }, t('board.subtitle'))),
    empty ?? '', // replaceChildren would print null as text
    h('div', { class: 'tile-grid' }, cards, newTileCard(onCompose)));
}
