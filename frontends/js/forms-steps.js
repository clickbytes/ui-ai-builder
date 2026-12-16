// Wizard steps (N10u of docs/FORMS-PLAN.md). A form with steps shows one step at a time: a step bar, Back and Next.
// Next checks the current step: POST /api/forms/{id}/steps/{index}/check {rowId?, values} -> {errors, visibleSteps}.
// When the endpoint is missing (404) the dialog checks the step locally. The last visible step is the summary: its
// sections plus the diff of a preview, then Submit. The state and the flow live in forms-dialog.js; this module holds
// the pure helpers and the server call (no import of forms-dialog.js, so there is no cycle).
import { api, h, ApiError } from './core.js';
import { t, pick } from './i18n.js';

/** The steps of a form (empty when the form is one page). */
export const stepsOf = (form) => (Array.isArray(form?.steps) ? form.steps : []);

/** The section specs of one step, in the step's order; unknown section ids are skipped. */
export function sectionsOfStep(form, index) {
  const step = stepsOf(form)[index];
  const byId = new Map((form?.sections || []).map((s) => [s.id, s]));
  return (step?.sections || []).map((id) => byId.get(id)).filter(Boolean);
}

/** The index of the step that holds a section, or -1. */
export function stepOfSection(form, sectionId) {
  return stepsOf(form).findIndex((s) => (s.sections || []).includes(sectionId));
}

export const stepTitle = (step) => pick(step, 'title') || '';

/** The first visible step after `current`, or null. */
export const nextVisible = (visible, current) => (visible || []).find((i) => i > current) ?? null;

/** The last visible step before `current`, or null. */
export function prevVisible(visible, current) {
  const before = (visible || []).filter((i) => i < current);
  return before.length ? before[before.length - 1] : null;
}

/**
 * POST .../steps/{index}/check. Resolves to null when the endpoint is missing (404), so the caller checks the step
 * locally; any other failure is thrown.
 */
export async function checkStepOnServer(formId, index, body) {
  try {
    return await api('POST', `/api/forms/${encodeURIComponent(formId)}/steps/${index}/check`, body);
  } catch (e) {
    if (e instanceof ApiError && e.status === 404) return null;
    throw e;
  }
}

/** The step bar: one item per visible step (numbered); the current one is marked, the earlier ones are done. */
export function stepBar(form, visible, current) {
  const steps = stepsOf(form);
  return h('ol', { class: 'fm-steps', 'aria-label': t('form.steps') },
    (visible || []).map((i, n) => h('li', {
      class: 'fm-step' + (i === current ? ' current' : '') + (i < current ? ' done' : ''),
      'aria-current': i === current ? 'step' : null,
    }, h('span', { class: 'fm-step-no', 'aria-hidden': 'true' }, String(n + 1)), h('span', { class: 'fm-step-title' }, stepTitle(steps[i])))));
}
