// Forms expression language, browser side (N2 of docs/FORMS-PLAN.md). The SERVER (src/Alive.Core/Forms/Expr*.cs) is
// the authority; this file gives instant feedback and must behave exactly like it: same parser limits and messages,
// same null rules, same named rules. Change both or neither. No dependencies, no eval / new Function.
//
// Runtime values: null, string, number, boolean, array. Dates are "YYYY-MM-DD" strings.
// Values payload: { root: {field: v, ...}, contact: {...}, addresses: [ {...}, ... ] } (a one-part is an object,
// a many-part an array; rows with _delete: true are ignored, as on the server).
// Env: { today: "YYYY-MM-DD" (from the load response), row: { part: "addresses", index: 0 } } (the current row of a many-part).

export const LIMITS = { depth: 8, nodes: 64, string: 200, array: 50 };
export const OPS = [
  'and', 'or', 'not', 'eq', 'ne', 'gt', 'gte', 'lt', 'lte', 'in', 'isEmpty',
  'concat', 'upper', 'lower', 'trim', 'len', 'today', 'addDays', 'daysBetween', 'if', 'coalesce', 'matches',
];
export const RULES = ['email', 'postalCodePL', 'phone', 'taxIdPL', 'dateOrder'];

// ---------- parser ----------

const isObj = (v) => v !== null && typeof v === 'object' && !Array.isArray(v);
const has = (o, k) => Object.prototype.hasOwnProperty.call(o, k);
const isIdent = (c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c === '_';

/** Parses a JSON AST (already JSON.parse'd). Returns { expr, errors: [{path, message}] }; expr is null when there are errors. */
export function parse(json, opts = {}) {
  const en = !!opts.english;
  const errors = [];
  let nodes = 0;
  const err = (path, pl, english) => errors.push({ path, message: en ? english : pl });
  const join = (path, next) => (path.length === 0 ? next : `${path}.${next}`);
  const shorten = (s) => (s.length > 40 ? s.slice(0, 40) : s);

  function scalar(v, path) {
    if (v === null) return { ok: true, value: null };
    if (typeof v === 'boolean') return { ok: true, value: v };
    if (typeof v === 'number' && Number.isFinite(v)) return { ok: true, value: v };
    if (typeof v === 'string') {
      if (v.length > LIMITS.string) {
        err(path, `tekst dłuższy niż ${LIMITS.string} znaków`, `text longer than ${LIMITS.string} characters`);
        return { ok: false };
      }
      return { ok: true, value: v };
    }
    err(path, 'lit musi być tekstem, liczbą, wartością logiczną, null lub tablicą takich wartości',
      'lit must be a string, number, boolean, null or an array of those');
    return { ok: false };
  }

  function lit(v, path) {
    if (Array.isArray(v)) {
      if (v.length > LIMITS.array) {
        err(path, `literał tablicowy ma więcej niż ${LIMITS.array} elementów`, `array literal has more than ${LIMITS.array} elements`);
        return null;
      }
      const items = [];
      for (const x of v) {
        const s = scalar(x, path);
        if (!s.ok) return null;
        items.push(s.value);
      }
      return { kind: 'lit', value: items };
    }
    const s = scalar(v, path);
    return s.ok ? { kind: 'lit', value: s.value } : null;
  }

  function ref(v, path) {
    const s = typeof v === 'string' ? v : null;
    if (s !== null && s.length > LIMITS.string) {
      err(path, `tekst dłuższy niż ${LIMITS.string} znaków`, `text longer than ${LIMITS.string} characters`);
      return null;
    }
    const dot = s === null ? -1 : s.indexOf('.');
    if (s === null || dot <= 0 || dot === s.length - 1 || s.indexOf('.', dot + 1) >= 0
        || ![...s].every((c) => c === '.' || isIdent(c))) {
      err(path, 'ref musi mieć postać część.pole', 'ref must look like part.field');
      return null;
    }
    return { kind: 'ref', part: s.slice(0, dot), field: s.slice(dot + 1) };
  }

  function op(j, depth, path) {
    const opv = j.op;
    const name = typeof opv === 'string' ? opv : null;
    if (name === null || !OPS.includes(name)) {
      const shown = shorten(name ?? JSON.stringify(opv));
      err(path, `nieznany operator '${shown}'`, `unknown operator '${shown}'`);
      return null;
    }
    let rule = null;
    if (has(j, 'rule')) {
      if (name !== 'matches') { err(path, "'rule' jest dozwolone tylko przy matches", "'rule' is only allowed with matches"); return null; }
      rule = typeof j.rule === 'string' ? j.rule : null;
      if (rule === null || !RULES.includes(rule)) {
        const shown = shorten(rule ?? JSON.stringify(j.rule));
        err(path, `nieznana reguła '${shown}'`, `unknown rule '${shown}'`);
        return null;
      }
    } else if (name === 'matches') {
      err(path, "matches wymaga 'rule'", "matches needs 'rule'");
      return null;
    }
    const list = [];
    if (has(j, 'args')) {
      if (!Array.isArray(j.args)) { err(path, 'args musi być tablicą', 'args must be an array'); return null; }
      let ok = true;
      j.args.forEach((a, i) => {
        const child = node(a, depth + 1, join(path, `args[${i}]`));
        if (child === null) ok = false; else list.push(child);
      });
      if (!ok) return null;
    }
    return { kind: 'op', op: name, args: list, rule };
  }

  function node(j, depth, path) {
    nodes += 1;
    if (nodes === LIMITS.nodes + 1) {
      err(path, `wyrażenie ma więcej niż ${LIMITS.nodes} węzłów`, `expression has more than ${LIMITS.nodes} nodes`);
    }
    if (nodes > LIMITS.nodes) return null;
    if (depth > LIMITS.depth) {
      err(path, `zagnieżdżenie głębsze niż ${LIMITS.depth}`, `nesting deeper than ${LIMITS.depth}`);
      return null;
    }
    if (!isObj(j)) { err(path, 'węzeł musi być obiektem', 'node must be an object'); return null; }

    let kind = null;
    let bad = false;
    for (const n of Object.keys(j)) {
      if (n === 'lit' || n === 'ref' || n === 'op') {
        if (kind !== null) { err(path, 'węzeł musi mieć dokładnie jedno z: lit, ref, op', 'node needs exactly one of lit, ref, op'); return null; }
        kind = n;
      } else if (n === 'args' || n === 'rule') {
        // checked below
      } else { err(path, `nieznany klucz '${n}'`, `unknown key '${n}'`); bad = true; }
    }
    if (kind === null) { err(path, 'węzeł musi mieć dokładnie jedno z: lit, ref, op', 'node needs exactly one of lit, ref, op'); return null; }
    if (bad) return null;

    const hasArgs = has(j, 'args');
    const hasRule = has(j, 'rule');
    if (kind !== 'op' && (hasArgs || hasRule)) {
      const k = hasArgs ? 'args' : 'rule';
      err(path, `'${k}' jest dozwolone tylko przy op`, `'${k}' is only allowed with op`);
      return null;
    }
    if (kind === 'lit') return lit(j.lit, path);
    if (kind === 'ref') return ref(j.ref, path);
    return op(j, depth, path);
  }

  const expr = node(json, 1, '');
  return errors.length === 0 ? { expr, errors } : { expr: null, errors };
}

// ---------- shared helpers (mirror ExprRules.cs) ----------

const isDigit = (c) => c >= '0' && c <= '9';

/** The whitespace set of trim and the e-mail rule (NOT String.trim: its set differs from .NET's). */
export function isSpace(c) {
  const n = c.charCodeAt(0);
  return (n >= 9 && n <= 13) || n === 32 || n === 0xA0 || n === 0x1680 || (n >= 0x2000 && n <= 0x200A)
    || n === 0x2028 || n === 0x2029 || n === 0x202F || n === 0x205F || n === 0x3000;
}

export function trim(s) {
  let a = 0;
  let b = s.length;
  while (a < b && isSpace(s[a])) a += 1;
  while (b > a && isSpace(s[b - 1])) b -= 1;
  return s.slice(a, b);
}

const daysIn = (y, m) => [31, (y % 4 === 0 && (y % 100 !== 0 || y % 400 === 0)) ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31][m - 1];

/** "YYYY-MM-DD" with a real calendar date (year 1-9999) -> {y, m, d}, else null. */
export function parseDate(s) {
  if (typeof s !== 'string' || s.length !== 10 || s[4] !== '-' || s[7] !== '-') return null;
  for (let i = 0; i < 10; i += 1) if (i !== 4 && i !== 7 && !isDigit(s[i])) return null;
  const y = Number(s.slice(0, 4));
  const m = Number(s.slice(5, 7));
  const d = Number(s.slice(8, 10));
  if (y < 1 || m < 1 || m > 12 || d < 1 || d > daysIn(y, m)) return null;
  return { y, m, d };
}

const pad = (n, w) => String(n).padStart(w, '0');

/** Number.prototype.toString; ExprRules.FormatNumber reproduces it exactly in C#. */
export function formatNumber(d) {
  return d === 0 ? '0' : String(d);
}

// Case mapping identical to ExprRules.Upper/Lower: only up to U+024F, one-to-one, except "ı" (U+0131) and "ƛ" (U+019B).
function mapCase(s, f) {
  let out = '';
  for (const ch of s) {
    const c = ch.codePointAt(0);
    if (c > 0x24f || c === 0x131 || c === 0x19b) { out += ch; continue; }
    const u = f(ch);
    out += u.length === 1 ? u : ch;
  }
  return out;
}

function upper(s) { return mapCase(s, (c) => c.toUpperCase()); }

function lower(s) { return mapCase(s, (c) => c.toLowerCase()); }

// ---------- named rules (mirror ExprRules.cs) ----------

function email(s) {
  if (s.length === 0 || s.length > 254) return false;
  let at = -1;
  for (let i = 0; i < s.length; i += 1) {
    if (isSpace(s[i])) return false;
    if (s[i] === '@') { if (at >= 0) return false; at = i; }
  }
  if (at <= 0) return false;
  const domain = s.slice(at + 1);
  if (domain.length < 3 || domain[0] === '.' || domain[domain.length - 1] === '.' || domain.includes('..')) return false;
  return domain.includes('.');
}

const postalCode = (s) => s.length === 6 && isDigit(s[0]) && isDigit(s[1]) && s[2] === '-' && isDigit(s[3]) && isDigit(s[4]) && isDigit(s[5]);

function phone(s) {
  let t = s.split(' ').join('').split('-').join('');
  if (t.startsWith('+48')) t = t.slice(3);
  return t.length === 9 && [...t].every(isDigit);
}

function taxId(s) {
  const t = s.split('-').join('');
  if (t.length !== 10 || ![...t].every(isDigit)) return false;
  const w = [6, 5, 7, 2, 3, 4, 5, 6, 7];
  let sum = 0;
  for (let i = 0; i < 9; i += 1) sum += w[i] * (t.charCodeAt(i) - 48);
  const r = sum % 11;
  return r !== 10 && r === t.charCodeAt(9) - 48;
}

/** Applies a named rule. null value (or a null date for dateOrder) passes; a non-string fails. `other` is dateOrder's second date. */
export function checkRule(rule, value, other = null) {
  if (rule === 'dateOrder') {
    if (value === null || value === undefined || other === null || other === undefined) return true;
    return typeof value === 'string' && typeof other === 'string' && parseDate(value) !== null && parseDate(other) !== null
      && !(value > other);
  }
  if (value === null || value === undefined) return true;
  if (typeof value !== 'string') return false;
  switch (rule) {
    case 'email': return email(value);
    case 'postalCodePL': return postalCode(value);
    case 'phone': return phone(value);
    case 'taxIdPL': return taxId(value);
    default: return false;
  }
}

const RULE_MESSAGES = {
  email: ['Nieprawidłowy adres e-mail', 'Invalid e-mail address'],
  postalCodePL: ['Kod pocztowy w formacie 00-000', 'Postal code in the format 00-000'],
  phone: ['Numer telefonu: 9 cyfr, opcjonalnie z +48', 'Phone number: 9 digits, optionally with +48'],
  taxIdPL: ['Nieprawidłowy NIP', 'Invalid tax ID (NIP)'],
  dateOrder: ['Data początkowa nie może być późniejsza niż końcowa', 'The start date cannot be later than the end date'],
};

/** Default message of a named rule. */
export function ruleMessage(rule, english = false) {
  const m = RULE_MESSAGES[rule] ?? ['Nieprawidłowa wartość', 'Invalid value'];
  return english ? m[1] : m[0];
}

// ---------- evaluator (mirror ExprEval.cs) ----------

function clean(v) {
  if (v === undefined || v === null) return null;
  if (typeof v === 'string' || typeof v === 'boolean') return v;
  if (typeof v === 'number') return Number.isFinite(v) ? v : null;
  if (Array.isArray(v)) return v.map((x) => (Array.isArray(x) || isObj(x) ? null : clean(x)));
  return null;
}

function read(values, part, field, env) {
  const p = values == null ? undefined : values[part];
  let row = null;
  if (Array.isArray(p)) {
    const rows = p.filter((r) => isObj(r) && r._delete !== true);
    const cur = env && env.row;
    if (cur && cur.part === part && Number.isInteger(cur.index) && cur.index >= 0 && cur.index < rows.length) row = rows[cur.index];
  } else if (isObj(p)) row = p;
  return row !== null && has(row, field) ? clean(row[field]) : null;
}

function equal(a, b) {
  if (a === null && b === null) return true;
  if (a === null || b === null) return false;
  if (typeof a !== typeof b || Array.isArray(a) || Array.isArray(b)) return false;
  return a === b;
}

/** -1, 0, 1, or null when not comparable (null, mixed kinds, strings that are not valid dates). */
function compare(a, b) {
  if (typeof a === 'number' && typeof b === 'number') return a < b ? -1 : a > b ? 1 : 0;
  if (typeof a === 'string' && typeof b === 'string' && parseDate(a) !== null && parseDate(b) !== null) {
    return a < b ? -1 : a > b ? 1 : 0;
  }
  return null;
}

function addDays(date, n) {
  if (typeof date !== 'string' || typeof n !== 'number') return null;
  const p = parseDate(date);
  if (p === null || !Number.isInteger(n) || Math.abs(n) > 3652425) return null;
  const dt = new Date(0);
  dt.setUTCFullYear(p.y, p.m - 1, p.d);
  dt.setUTCDate(dt.getUTCDate() + n);
  const y = dt.getUTCFullYear();
  if (y < 1 || y > 9999) return null;
  return `${pad(y, 4)}-${pad(dt.getUTCMonth() + 1, 2)}-${pad(dt.getUTCDate(), 2)}`;
}

/** Milliseconds of a parsed date at 00:00 UTC (setUTCFullYear, so years 1-99 are not shifted to 1901-1999). */
function utcDay({ y, m, d }) {
  const dt = new Date(0);
  dt.setUTCFullYear(y, m - 1, d);
  return dt.getTime();
}

/** Whole days from date a to date b (negative allowed); null when either is not a valid date (ExprEval.cs daysBetween). */
function daysBetween(a, b) {
  const from = typeof a === 'string' ? parseDate(a) : null;
  const to = typeof b === 'string' ? parseDate(b) : null;
  if (from === null || to === null) return null;
  return Math.round((utcDay(to) - utcDay(from)) / 86400000);
}

/** Evaluates a parsed expression. Never throws for a type-checked expression; wrong runtime kinds give null/false like the server. */
export function evaluate(expr, values, env = {}) {
  const ev = (e) => evaluate(e, values, env);
  if (expr === null || typeof expr !== 'object') return null;
  if (expr.kind === 'lit') return expr.value;
  if (expr.kind === 'ref') return read(values, expr.part, expr.field, env);
  if (expr.kind !== 'op') return null;

  const a = expr.args;
  const arg = (i) => (i < a.length ? ev(a[i]) : null);
  switch (expr.op) {
    case 'and': return a.length > 0 && a.every((x) => ev(x) === true);
    case 'or': return a.some((x) => ev(x) === true);
    case 'not': return arg(0) !== true;
    case 'eq': return equal(arg(0), arg(1));
    case 'ne': return !equal(arg(0), arg(1));
    case 'gt': { const c = compare(arg(0), arg(1)); return c !== null && c > 0; }
    case 'gte': { const c = compare(arg(0), arg(1)); return c !== null && c >= 0; }
    case 'lt': { const c = compare(arg(0), arg(1)); return c !== null && c < 0; }
    case 'lte': { const c = compare(arg(0), arg(1)); return c !== null && c <= 0; }
    case 'in': {
      const x = arg(0);
      const list = arg(1);
      if (x === null || !Array.isArray(list)) return false;
      return list.some((item) => equal(x, item));
    }
    case 'isEmpty': { const v = arg(0); return v === null || v === '' || (Array.isArray(v) && v.length === 0); }
    case 'concat': {
      let out = '';
      for (let i = 0; i < a.length; i += 1) {
        const v = arg(i);
        if (typeof v === 'string') out += v;
        else if (typeof v === 'number') out += formatNumber(v);
        else if (typeof v === 'boolean') out += v ? 'true' : 'false';
      }
      return out;
    }
    case 'upper': { const v = arg(0); return typeof v === 'string' ? upper(v) : null; }
    case 'lower': { const v = arg(0); return typeof v === 'string' ? lower(v) : null; }
    case 'trim': { const v = arg(0); return typeof v === 'string' ? trim(v) : null; }
    case 'len': {
      const v = arg(0);
      if (v === null) return 0;
      if (typeof v === 'string' || Array.isArray(v)) return v.length;
      return null;
    }
    case 'today': return env && typeof env.today === 'string' && parseDate(env.today) !== null ? env.today : null;
    case 'addDays': return addDays(arg(0), arg(1));
    case 'daysBetween': return daysBetween(arg(0), arg(1));
    case 'if': return arg(0) === true ? arg(1) : arg(2);
    case 'coalesce': {
      for (const e of a) { const v = ev(e); if (v !== null) return v; }
      return null;
    }
    case 'matches': return expr.rule === null || expr.rule === undefined ? null : checkRule(expr.rule, arg(0), arg(1));
    default: return null;
  }
}

/** True only when the expression evaluates to the boolean true (visibleWhen, requiredWhen, checks...). */
export function evaluateBool(expr, values, env = {}) {
  return evaluate(expr, values, env) === true;
}
