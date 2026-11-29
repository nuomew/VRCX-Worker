import type { Env } from '../env';
import {
    attachRawD1Env,
    ExternalMysqlSession,
    getRawD1Env,
    loadExternalDbConfigAndMigration,
    MANAGED_ARCHIVE_TABLE_SET,
    MANAGED_MYSQL_TABLE_SET,
    MYSQL_CHUNK_ID_MIN,
    qualifyMysqlTableName,
    resolveExternalDbConnectionParams,
    type ExternalDbShardKey,
    type ManagedMysqlTableName
} from './externalMysql';
import { classifyStorageWriteDegradation, withStorageDegradedHeader } from './storageResilience';

const WRITE_TARGET_ONLY_HINT = '/* vrcx:write-target */';
const HYBRID_MYSQL_DB_SYMBOL = Symbol.for('vrcx.hybridMysqlD1');
const HYBRID_MYSQL_SESSION_SYMBOL = Symbol.for('vrcx.hybridMysqlSession');
const MANAGED_TABLE_REGEX_CACHE = new Map<ManagedMysqlTableName, RegExp>();

function getManagedTableRegex(table: ManagedMysqlTableName): RegExp {
    let re = MANAGED_TABLE_REGEX_CACHE.get(table);
    if (!re) {
        re = new RegExp(`\\b${table}\\b`, 'gi');
        MANAGED_TABLE_REGEX_CACHE.set(table, re);
    }
    return re;
}

interface DetectedManagedSql {
    verb: 'SELECT' | 'INSERT' | 'UPDATE' | 'DELETE';
    table: ManagedMysqlTableName;
    writeTargetOnly: boolean;
}

interface OrderTerm {
    expr: string;
    colName: string | null;
    dir: 'ASC' | 'DESC';
}

function stripLeadingCommentsAndSpace(sql: string): string {
    let s = sql.trimStart();
    while (true) {
        if (s.startsWith('/*')) {
            const end = s.indexOf('*/');
            if (end === -1) break;
            s = s.slice(end + 2).trimStart();
        } else if (s.startsWith('--')) {
            const nl = s.indexOf('\n');
            if (nl === -1) return '';
            s = s.slice(nl + 1).trimStart();
        } else {
            break;
        }
    }
    return s;
}

/**
 * Inspects a SQL statement and returns metadata if it targets one of the 8 managed MySQL tables
 * (7 compact archive chunk tables + `vrc_api_cache`). All other SQL passes untouched to D1.
 */
export function detectManagedMysqlSql(rawSql: string): DetectedManagedSql | null {
    const cleaned = stripLeadingCommentsAndSpace(rawSql);
    if (!cleaned) return null;
    const writeTargetOnly = rawSql.includes(WRITE_TARGET_ONLY_HINT);

    const upperStart = cleaned.slice(0, 16).toUpperCase();
    let verb: DetectedManagedSql['verb'] | null = null;
    let tableMatch: RegExpMatchArray | null = null;

    if (upperStart.startsWith('SELECT ')) {
        verb = 'SELECT';
        tableMatch = cleaned.match(/\bFROM\s+[`"]?([a-zA-Z_][a-zA-Z0-9_]*)[`"]?/i);
    } else if (upperStart.startsWith('INSERT ')) {
        verb = 'INSERT';
        tableMatch = cleaned.match(/\bINTO\s+[`"]?([a-zA-Z_][a-zA-Z0-9_]*)[`"]?/i);
    } else if (upperStart.startsWith('UPDATE ')) {
        verb = 'UPDATE';
        tableMatch = cleaned.match(/^UPDATE\s+(?:OR\s+\w+\s+)?[`"]?([a-zA-Z_][a-zA-Z0-9_]*)[`"]?/i);
    } else if (upperStart.startsWith('DELETE ')) {
        verb = 'DELETE';
        tableMatch = cleaned.match(/\bFROM\s+[`"]?([a-zA-Z_][a-zA-Z0-9_]*)[`"]?/i);
    }

    if (!verb || !tableMatch) return null;
    const tableName = tableMatch[1]!.toLowerCase();
    if (!MANAGED_MYSQL_TABLE_SET.has(tableName)) {
        return null;
    }
    // Never intercept JOIN queries spanning non-managed tables
    if (verb === 'SELECT' && /\bJOIN\b/i.test(cleaned)) {
        return null;
    }
    return {
        verb,
        table: tableName as ManagedMysqlTableName,
        writeTargetOnly
    };
}

/**
 * Finds the bound numeric `id` parameter when a statement has `WHERE ... id = ?`.
 */
function extractWhereIdEqualsParam(sql: string, params: unknown[]): number | null {
    const match = /\bWHERE\b[\s\S]*?\bid\s*=\s*\?/i.exec(sql);
    if (!match) return null;
    const qMarkIndex = match.index + match[0].length - 1;
    let paramIdx = 0;
    for (let i = 0; i < qMarkIndex; i++) {
        if (sql[i] === '?') paramIdx++;
    }
    const rawVal = params[paramIdx];
    const num = Number(rawVal);
    return Number.isFinite(num) && num > 0 ? Math.floor(num) : null;
}

/**
 * Routes pure `WHERE id IN (?, ...)` archive lookups strictly to MySQL (`>= MYSQL_CHUNK_ID_MIN`) or D1 (`< MYSQL_CHUNK_ID_MIN`)
 * so batched payload fetches never trigger D1+MySQL dual-reads or fall back to N+1 serial queries.
 */
function extractWhereIdInTarget(sql: string, params: unknown[]): 'mysql' | 'd1' | null {
    const match = /\bWHERE\s+[`"]?id[`"]?\s+IN\s*\(\s*(\?(?:\s*,\s*\?)*)\s*\)\s*(?:LIMIT\s+(?:\d+|\?)\s*)?;?\s*$/i.exec(
        stripLeadingCommentsAndSpace(sql)
    );
    if (!match) return null;
    const cleaned = stripLeadingCommentsAndSpace(sql);
    const inStartOffset = match.index + match[0].indexOf('(');
    let paramIdx = 0;
    for (let i = 0; i < inStartOffset; i++) {
        if (cleaned[i] === '?') paramIdx++;
    }
    const qCount = (match[1]!.match(/\?/g) ?? []).length;
    if (qCount === 0) return null;
    let allMysql = true;
    let allD1 = true;
    for (let i = 0; i < qCount; i++) {
        const num = Number(params[paramIdx + i]);
        if (!Number.isFinite(num) || num <= 0) return null;
        const cleanId = Math.floor(num);
        if (cleanId < MYSQL_CHUNK_ID_MIN) allMysql = false;
        if (cleanId >= MYSQL_CHUNK_ID_MIN) allD1 = false;
    }
    if (allMysql) return 'mysql';
    if (allD1) return 'd1';
    return null;
}

/**
 * Extracts a trailing `LIMIT <num>` or `LIMIT ?` value from a SELECT statement.
 */
function extractSelectLimit(sql: string, params: unknown[]): number | null {
    const litMatch = /\bLIMIT\s+(\d+)\s*;?\s*$/i.exec(sql);
    if (litMatch) {
        return Math.max(0, Number(litMatch[1]));
    }
    const paramMatch = /\bLIMIT\s+\?\s*;?\s*$/i.exec(sql);
    if (paramMatch) {
        const qPos = paramMatch.index + paramMatch[0].indexOf('?');
        let idx = 0;
        for (let i = 0; i < qPos; i++) {
            if (sql[i] === '?') idx++;
        }
        const n = Number(params[idx]);
        return Number.isFinite(n) ? Math.max(0, Math.floor(n)) : null;
    }
    return null;
}

/**
 * Normalizes LIMIT `?` parameter values to strict JS integers so mysql2 text protocol
 * never wraps them as quoted strings (which MySQL 5.7 rejects in LIMIT clauses).
 */
function sanitizeParamsForMysql(sql: string, table: ManagedMysqlTableName, params: unknown[]): unknown[] {
    const out = params.map((v) => {
        if (table === 'vrc_api_cache' && typeof v === 'string' && v.endsWith('\uffff')) {
            // MySQL `ascii_bin` column cannot compare against U+FFFF; DEL (0x7F) is strictly above all valid URL ASCII bytes.
            return `${v.slice(0, -1)}\x7f`;
        }
        return v;
    });

    const limitMatch = /\bLIMIT\s+\?/i.exec(sql);
    if (limitMatch) {
        const qPos = limitMatch.index + limitMatch[0].indexOf('?');
        let idx = 0;
        for (let i = 0; i < qPos; i++) {
            if (sql[i] === '?') idx++;
        }
        if (idx < out.length) {
            const parsed = Number(out[idx]);
            out[idx] = Number.isFinite(parsed) ? Math.max(0, Math.floor(parsed)) : 0;
        }
    }
    return out;
}

/**
 * Rewrites a SQLite/D1 statement targeting one of our 12 managed tables into strict MySQL 5.7+ SQL.
 */
export function rewriteManagedSqlForMysql(
    rawSql: string,
    table: ManagedMysqlTableName,
    tablePrefix: string,
    params: unknown[],
    shard?: ExternalDbShardKey
): { sql: string; params: unknown[] } {
    const qTable = qualifyMysqlTableName(tablePrefix, table, shard);
    let sql = rawSql.replace(WRITE_TARGET_ONLY_HINT, '').trim();

    // Special MySQL 5.7 rewrite for bounded cache eviction:
    // SQLite `DELETE FROM vrc_api_cache WHERE cache_key IN (SELECT cache_key FROM vrc_api_cache ORDER BY expires_at ASC LIMIT ?)`
    // triggers MySQL 5.7 Error 1093 / Error 1235; MySQL natively supports `DELETE FROM tbl ORDER BY expires_at ASC LIMIT ?`.
    if (
        table === 'vrc_api_cache' &&
        /^DELETE\s+FROM\s+vrc_api_cache\s+WHERE\s+cache_key\s+IN\s*\(\s*SELECT\s+cache_key\s+FROM\s+vrc_api_cache\s+ORDER\s+BY\s+expires_at\s+ASC\s+LIMIT\s+\?\s*\)\s*$/i.test(
            sql
        )
    ) {
        return {
            sql: `DELETE FROM \`${qTable}\` ORDER BY expires_at ASC LIMIT ?`,
            params: sanitizeParamsForMysql(`DELETE FROM \`${qTable}\` ORDER BY expires_at ASC LIMIT ?`, table, params)
        };
    }

    // Rewrite SQLite conflict & case-collation clauses into MySQL 5.7 equivalents (fast-path skips untouched regexes)
    if (sql.includes('OR ') || sql.includes('or ')) {
        sql = sql.replace(/\bINSERT\s+OR\s+IGNORE\s+INTO\b/gi, 'INSERT IGNORE INTO');
        sql = sql.replace(/\bINSERT\s+OR\s+REPLACE\s+INTO\b/gi, 'REPLACE INTO');
        sql = sql.replace(/\bUPDATE\s+OR\s+IGNORE\b/gi, 'UPDATE IGNORE');
    }
    if (sql.includes('COLLATE') || sql.includes('collate')) {
        sql = sql.replace(/\bCOLLATE\s+NOCASE\b/gi, '');
    }

    // SQLite 2-arg scalar `MAX(0, expr)` is `GREATEST(0, expr)` in MySQL 5.7 (MySQL MAX() is aggregate-only).
    if (sql.includes('MAX(') || sql.includes('max(') || sql.includes('MAX (')) {
        sql = sql.replace(/\bMAX\s*\(\s*0\s*,/gi, 'GREATEST(0,');
    }

    if ((sql.includes('CONFLICT') || sql.includes('conflict')) && /\bON\s+CONFLICT\s*\([^)]+\)\s*DO\s+UPDATE\s+SET\b/i.test(sql)) {
        sql = sql.replace(
            /\bON\s+CONFLICT\s*\([^)]+\)\s*DO\s+UPDATE\s+SET\b([\s\S]*)$/i,
            (_full, setClause: string) => {
                const mysqlSet = setClause.replace(/\bexcluded\.([a-zA-Z_][a-zA-Z0-9_]*)\b/gi, 'VALUES($1)');
                return `ON DUPLICATE KEY UPDATE${mysqlSet}`;
            }
        );
    }

    // Qualify the managed table name safely (avoid replacing occurrences inside single-quoted literals)
    const tableRe = getManagedTableRegex(table);
    if (!sql.includes("'")) {
        sql = sql.replace(tableRe, `\`${qTable}\``);
    } else {
        const parts = sql.split(/('(?:''|[^'])*')/g);
        for (let i = 0; i < parts.length; i += 2) {
            parts[i] = parts[i]!.replace(tableRe, `\`${qTable}\``);
        }
        sql = parts.join('');
    }

    return {
        sql,
        params: sanitizeParamsForMysql(sql, table, params)
    };
}

function parseOrderByTerms(sql: string): OrderTerm[] {
    const m = /\bORDER\s+BY\s+([\s\S]+?)(?=\bLIMIT\b|;|\s*$)/i.exec(sql);
    if (!m) return [];
    const rawClause = m[1]!.trim();
    if (!rawClause) return [];
    return rawClause
        .split(',')
        .map((piece) => piece.trim())
        .filter(Boolean)
        .map((piece) => {
            const dirMatch = /\s+(ASC|DESC)\s*$/i.exec(piece);
            const dir: 'ASC' | 'DESC' = dirMatch && dirMatch[1]!.toUpperCase() === 'DESC' ? 'DESC' : 'ASC';
            const expr = dirMatch ? piece.slice(0, dirMatch.index).trim() : piece;
            const simpleCol = /^[a-zA-Z_][a-zA-Z0-9_]*$/.test(expr) ? expr : null;
            return { expr, colName: simpleCol, dir };
        });
}

function getSelectedColumnSet(sql: string): { isStar: boolean; cols: Set<string>; selectEndIdx: number } {
    const cleaned = stripLeadingCommentsAndSpace(sql);
    const m = /^SELECT\s+(?:DISTINCT\s+)?([\s\S]+?)\s+FROM\b/i.exec(cleaned);
    if (!m) return { isStar: true, cols: new Set(), selectEndIdx: -1 };
    const listStr = m[1]!.trim();
    if (listStr === '*' || /(?:^|,)\s*\*\s*(?:,|$)/.test(listStr)) {
        return { isStar: true, cols: new Set(), selectEndIdx: -1 };
    }
    const cols = new Set<string>();
    // Split top-level comma-separated select expressions
    let depth = 0;
    let cur = '';
    const exprs: string[] = [];
    for (let i = 0; i < listStr.length; i++) {
        const ch = listStr[i]!;
        if (ch === '(') depth++;
        else if (ch === ')') depth = Math.max(0, depth - 1);
        else if (ch === ',' && depth === 0) {
            exprs.push(cur.trim());
            cur = '';
            continue;
        }
        cur += ch;
    }
    if (cur.trim()) exprs.push(cur.trim());

    for (const expr of exprs) {
        const asMatch = /\bAS\s+[`"]?([a-zA-Z_][a-zA-Z0-9_]*)[`"]?\s*$/i.exec(expr);
        if (asMatch) {
            cols.add(asMatch[1]!.toLowerCase());
        } else if (/^[a-zA-Z_][a-zA-Z0-9_]*$/.test(expr)) {
            cols.add(expr.toLowerCase());
        }
    }
    const fromIdx = sql.search(/\bFROM\b/i);
    return { isStar: false, cols, selectEndIdx: fromIdx };
}

function injectSortColumnsIfNeeded(
    sql: string,
    orderTerms: OrderTerm[]
): { sql: string; injectedAliases: string[]; sortKeys: Array<{ key: string; dir: 'ASC' | 'DESC' }> } {
    if (orderTerms.length === 0) {
        return { sql, injectedAliases: [], sortKeys: [] };
    }
    const { isStar, cols, selectEndIdx } = getSelectedColumnSet(sql);
    const injectedAliases: string[] = [];
    const extraSelects: string[] = [];
    const sortKeys: Array<{ key: string; dir: 'ASC' | 'DESC' }> = [];

    for (let i = 0; i < orderTerms.length; i++) {
        const term = orderTerms[i]!;
        if (term.colName && (isStar || cols.has(term.colName.toLowerCase()))) {
            sortKeys.push({ key: term.colName, dir: term.dir });
        } else if (selectEndIdx > 0) {
            const alias = `__vrcx_sort_${i}`;
            injectedAliases.push(alias);
            extraSelects.push(`${term.expr} AS ${alias}`);
            sortKeys.push({ key: alias, dir: term.dir });
        }
    }

    if (extraSelects.length === 0) {
        return { sql, injectedAliases, sortKeys };
    }
    const patchedSql = `${sql.slice(0, selectEndIdx)}, ${extraSelects.join(', ')} ${sql.slice(selectEndIdx)}`;
    return { sql: patchedSql, injectedAliases, sortKeys };
}

const ISO_TS_SORT_RE = /^\d{4}-\d{2}-\d{2}[T ]/;

function compareSortValues(a: unknown, b: unknown): number {
    if (a === b) return 0;
    if (a === null || a === undefined) return -1;
    if (b === null || b === undefined) return 1;
    if (typeof a === 'number' && typeof b === 'number') {
        return a < b ? -1 : a > b ? 1 : 0;
    }
    const sa = String(a);
    const sb = String(b);
    if (ISO_TS_SORT_RE.test(sa) && ISO_TS_SORT_RE.test(sb)) {
        const msA = Date.parse(sa);
        const msB = Date.parse(sb);
        if (Number.isFinite(msA) && Number.isFinite(msB) && msA !== msB) {
            return msA < msB ? -1 : 1;
        }
    }
    return sa < sb ? -1 : sa > sb ? 1 : 0;
}

interface AggregateSpec {
    kind: 'sum' | 'count' | 'min' | 'max';
    alias: string;
}

function detectScalarAggregates(sql: string): { isAggregate: boolean; groupByCol: string | null; specs: AggregateSpec[] } {
    const cleaned = stripLeadingCommentsAndSpace(sql);
    const m = /^SELECT\s+([\s\S]+?)\s+FROM\b/i.exec(cleaned);
    if (!m) return { isAggregate: false, groupByCol: null, specs: [] };
    const selectList = m[1]!;
    if (!/\b(SUM|COUNT|MIN|MAX)\s*\(/i.test(selectList)) {
        return { isAggregate: false, groupByCol: null, specs: [] };
    }

    const groupMatch = /\bGROUP\s+BY\s+[`"]?([a-zA-Z_][a-zA-Z0-9_]*)[`"]?/i.exec(cleaned);
    let groupByCol = groupMatch ? groupMatch[1]! : null;

    // Split top-level expressions
    let depth = 0;
    let cur = '';
    const exprs: string[] = [];
    for (let i = 0; i < selectList.length; i++) {
        const ch = selectList[i]!;
        if (ch === '(') depth++;
        else if (ch === ')') depth = Math.max(0, depth - 1);
        else if (ch === ',' && depth === 0) {
            exprs.push(cur.trim());
            cur = '';
            continue;
        }
        cur += ch;
    }
    if (cur.trim()) exprs.push(cur.trim());

    // Resolve alias when GROUP BY column is aliased in SELECT (e.g. `gamelog_kind AS kind_val`)
    if (groupByCol) {
        const aliasRe = new RegExp(
            `^[\\\`"]?${groupByCol}[\\\`"]?\\s+AS\\s+[\\\`"]?([a-zA-Z_][a-zA-Z0-9_]*)[\\\`"]?$`,
            'i'
        );
        for (const expr of exprs) {
            const mAlias = aliasRe.exec(expr);
            if (mAlias) {
                groupByCol = mAlias[1]!;
                break;
            }
        }
    }

    const specs: AggregateSpec[] = [];
    for (const expr of exprs) {
        const fnMatch = /\b(SUM|COUNT|MIN|MAX)\s*\(/i.exec(expr);
        if (!fnMatch) continue;
        const kind = fnMatch[1]!.toLowerCase() as AggregateSpec['kind'];
        const asMatch = /\bAS\s+[`"]?([a-zA-Z_][a-zA-Z0-9_]*)[`"]?\s*$/i.exec(expr);
        const alias = asMatch ? asMatch[1]! : expr;
        specs.push({ kind, alias });
    }
    return { isAggregate: specs.length > 0, groupByCol, specs };
}

function extractBusinessRowDedupKey(table: ManagedMysqlTableName, row: Record<string, unknown>): string {
    if (typeof row.chunk_key === 'string' && row.chunk_key) {
        return `ck:${row.chunk_key}`;
    }
    if (typeof row.cache_key === 'string' && row.cache_key) {
        return `k:${row.cache_key}`;
    }
    switch (table) {
        case 'memos':
        case 'notes':
        case 'friend_log_current':
        case 'moderation':
        case 'user_profile':
        case 'entity_users':
            return typeof row.user_id === 'string' && row.user_id ? `u:${row.user_id}` : '';
        case 'world_memos':
        case 'entity_worlds':
            return typeof row.world_id === 'string' && row.world_id ? `w:${row.world_id}` : '';
        case 'avatar_memos':
        case 'avatar_history':
            return typeof row.avatar_id === 'string' && row.avatar_id ? `a:${row.avatar_id}` : '';
        case 'favorite_friend':
            return row.user_id !== undefined && row.group_name !== undefined
                ? `ff:${String(row.user_id)}\0${String(row.group_name)}`
                : '';
        case 'favorite_world':
            return row.world_id !== undefined && row.group_name !== undefined
                ? `fw:${String(row.world_id)}\0${String(row.group_name)}`
                : '';
        case 'favorite_avatar':
            return row.avatar_id !== undefined && row.group_name !== undefined
                ? `fa:${String(row.avatar_id)}\0${String(row.group_name)}`
                : '';
        case 'favorite_print':
            return typeof row.print_id === 'string' && row.print_id ? `fp:${row.print_id}` : '';
        case 'avatar_tags':
            return row.avatar_id !== undefined && row.tag !== undefined
                ? `at:${String(row.avatar_id)}\0${String(row.tag)}`
                : '';
        case 'activity_sessions_v2':
            return row.session_id !== undefined ? `as:${String(row.session_id)}` : '';
        case 'cloud_chat_messages':
            return typeof row.id === 'string' && row.id ? `cm:${row.id}` : '';
        case 'cloud_rss_snapshot':
            return typeof row.snapshot_key === 'string' && row.snapshot_key ? `rss:${row.snapshot_key}` : '';
        case 'stats_counters':
            return typeof row.counter_key === 'string' && row.counter_key ? `sc:${row.counter_key}` : '';
        case 'cloud_screenshots':
            return typeof row.id === 'string' && row.id
                ? `cs:${row.id}`
                : typeof row.local_filename === 'string' && row.local_filename
                  ? `csf:${row.local_filename.toLowerCase()}`
                  : '';
        default:
            return '';
    }
}

function finalizeMergedRows(
    rawSql: string,
    params: unknown[],
    rows: Array<Record<string, unknown>>,
    sortKeys: Array<{ key: string; dir: 'ASC' | 'DESC' }>,
    injectedAliases: string[]
): Array<Record<string, unknown>> {
    if (sortKeys.length > 0) {
        rows.sort((a, b) => {
            for (const s of sortKeys) {
                const cmp = compareSortValues(a[s.key], b[s.key]);
                if (cmp !== 0) {
                    return s.dir === 'DESC' ? -cmp : cmp;
                }
            }
            return 0;
        });
    }

    const limit = extractSelectLimit(rawSql, params);
    const sliced = limit !== null ? rows.slice(0, limit) : rows;

    if (injectedAliases.length > 0) {
        return sliced.map((row) => {
            const copy = { ...row };
            for (const alias of injectedAliases) {
                delete copy[alias];
            }
            return copy;
        });
    }
    return sliced;
}

function mergeDualBusinessRows(
    table: 'stats_counters' | 'avatar_history' | 'cloud_rss_snapshot' | 'entity_users',
    rawSql: string,
    params: unknown[],
    mysqlRows: Array<Record<string, unknown>>,
    d1Rows: Array<Record<string, unknown>>,
    sortKeys: Array<{ key: string; dir: 'ASC' | 'DESC' }>,
    injectedAliases: string[]
): Array<Record<string, unknown>> | null {
    const all = [...mysqlRows, ...d1Rows];
    if (all.length === 0) return [];

    if (table === 'stats_counters') {
        const singleTargetKey =
            typeof params[0] === 'string' && /\bWHERE\b[\s\S]*\bcounter_key\s*=\s*\?/i.test(rawSql) ? params[0] : '';
        const byKey = new Map<string, Record<string, unknown>>();
        for (const r of all) {
            const k =
                typeof r.counter_key === 'string' && r.counter_key
                    ? r.counter_key
                    : singleTargetKey || '__single__';
            const prev = byKey.get(k);
            if (!prev) {
                byKey.set(k, { ...r });
                continue;
            }
            const next = { ...prev };
            const prevCnt = Number(prev.row_count ?? 0) || 0;
            const curCnt = Number(r.row_count ?? 0) || 0;
            if ('row_count' in prev || 'row_count' in r) {
                // `cloud_total_uptime_seconds` is a monotonic gauge (take max); event counters sum across stores.
                next.row_count = k === 'cloud_total_uptime_seconds' ? Math.max(prevCnt, curCnt) : prevCnt + curCnt;
            }
            const prevUpd = String(prev.updated_at ?? '');
            const curUpd = String(r.updated_at ?? '');
            if (('updated_at' in prev || 'updated_at' in r) && curUpd > prevUpd) {
                next.updated_at = curUpd;
            }
            byKey.set(k, next);
        }
        return finalizeMergedRows(rawSql, params, Array.from(byKey.values()), sortKeys, injectedAliases);
    }

    if (table === 'avatar_history') {
        const hasKey = all.some((r) => typeof r.avatar_id === 'string' && r.avatar_id);
        if (!hasKey) return null;
        const byKey = new Map<string, Record<string, unknown>>();
        for (const r of all) {
            const k = String(r.avatar_id ?? '');
            const prev = byKey.get(k);
            if (!prev) {
                byKey.set(k, { ...r });
                continue;
            }
            const next = { ...prev };
            if ('time' in prev || 'time' in r) {
                next.time = (Number(prev.time ?? 0) || 0) + (Number(r.time ?? 0) || 0);
            }
            const prevCreated = String(prev.created_at ?? '');
            const curCreated = String(r.created_at ?? '');
            if (('created_at' in prev || 'created_at' in r) && curCreated > prevCreated) {
                next.created_at = curCreated;
            }
            byKey.set(k, next);
        }
        return finalizeMergedRows(rawSql, params, Array.from(byKey.values()), sortKeys, injectedAliases);
    }

    if (table === 'cloud_rss_snapshot') {
        const byKey = new Map<string, Record<string, unknown>>();
        for (const r of all) {
            const k = typeof r.snapshot_key === 'string' && r.snapshot_key ? r.snapshot_key : '__single__';
            const prev = byKey.get(k);
            if (!prev) {
                byKey.set(k, { ...r });
                continue;
            }
            const prevSynced = String(prev.synced_at ?? '');
            const curSynced = String(r.synced_at ?? '');
            if (curSynced && (!prevSynced || curSynced > prevSynced)) {
                byKey.set(k, { ...r });
            }
        }
        return finalizeMergedRows(rawSql, params, Array.from(byKey.values()), sortKeys, injectedAliases);
    }

    if (table === 'entity_users') {
        const hasKey = all.some((r) => typeof r.user_id === 'string' && r.user_id);
        if (!hasKey) return null;
        const byKey = new Map<string, Record<string, unknown>>();
        for (const r of all) {
            const k = String(r.user_id ?? '');
            const prev = byKey.get(k);
            if (!prev) {
                byKey.set(k, { ...r });
                continue;
            }
            const prevUpd = String(prev.updated_at ?? '');
            const curUpd = String(r.updated_at ?? '');
            const curIsNewer = Boolean(curUpd) && (!prevUpd || curUpd > prevUpd);
            const next = curIsNewer ? { ...r } : { ...prev };
            if ('aliases_text' in prev || 'aliases_text' in r) {
                const aliasSet = new Set<string>();
                for (const tok of String(prev.aliases_text ?? '').split(' ').filter(Boolean)) aliasSet.add(tok);
                for (const tok of String(r.aliases_text ?? '').split(' ').filter(Boolean)) aliasSet.add(tok);
                const otherName = curIsNewer ? String(prev.display_name ?? '') : String(r.display_name ?? '');
                if (otherName && otherName !== String(next.display_name ?? '')) {
                    aliasSet.add(otherName);
                }
                next.aliases_text = Array.from(aliasSet).slice(-10).join(' ');
            }
            byKey.set(k, next);
        }
        return finalizeMergedRows(rawSql, params, Array.from(byKey.values()), sortKeys, injectedAliases);
    }

    return null;
}

function mergeDualSelectResults(
    table: ManagedMysqlTableName,
    rawSql: string,
    params: unknown[],
    mysqlRows: Array<Record<string, unknown>>,
    d1Rows: Array<Record<string, unknown>>,
    sortKeys: Array<{ key: string; dir: 'ASC' | 'DESC' }>,
    injectedAliases: string[]
): Array<Record<string, unknown>> {
    const agg = detectScalarAggregates(rawSql);

    if (agg.isAggregate && agg.groupByCol) {
        const groupCol = agg.groupByCol;
        const mergedMap = new Map<string, Record<string, unknown>>();
        for (const row of [...d1Rows, ...mysqlRows]) {
            const gKey = String(row[groupCol] ?? '');
            const existing = mergedMap.get(gKey);
            if (!existing) {
                mergedMap.set(gKey, { ...row });
                continue;
            }
            for (const spec of agg.specs) {
                const curVal = existing[spec.alias];
                const addVal = row[spec.alias];
                if (spec.kind === 'sum' || spec.kind === 'count') {
                    existing[spec.alias] = (Number(curVal ?? 0) || 0) + (Number(addVal ?? 0) || 0);
                } else if (spec.kind === 'min') {
                    if (addVal !== null && addVal !== undefined && (curVal === null || curVal === undefined || compareSortValues(addVal, curVal) < 0)) {
                        existing[spec.alias] = addVal;
                    }
                } else if (spec.kind === 'max') {
                    if (addVal !== null && addVal !== undefined && (curVal === null || curVal === undefined || compareSortValues(addVal, curVal) > 0)) {
                        existing[spec.alias] = addVal;
                    }
                }
            }
        }
        return Array.from(mergedMap.values());
    }

    if (agg.isAggregate) {
        const rA = d1Rows[0] ?? {};
        const rB = mysqlRows[0] ?? {};
        const out: Record<string, unknown> = { ...rA, ...rB };
        for (const spec of agg.specs) {
            const vA = rA[spec.alias];
            const vB = rB[spec.alias];
            if (spec.kind === 'sum' || spec.kind === 'count') {
                out[spec.alias] = (Number(vA ?? 0) || 0) + (Number(vB ?? 0) || 0);
            } else if (spec.kind === 'min') {
                if (vA === null || vA === undefined || vA === '') out[spec.alias] = vB ?? null;
                else if (vB === null || vB === undefined || vB === '') out[spec.alias] = vA;
                else out[spec.alias] = compareSortValues(vA, vB) <= 0 ? vA : vB;
            } else if (spec.kind === 'max') {
                if (vA === null || vA === undefined || vA === '') out[spec.alias] = vB ?? null;
                else if (vB === null || vB === undefined || vB === '') out[spec.alias] = vA;
                else out[spec.alias] = compareSortValues(vA, vB) >= 0 ? vA : vB;
            }
        }
        return [out];
    }

    if (
        table === 'stats_counters' ||
        table === 'avatar_history' ||
        table === 'cloud_rss_snapshot' ||
        table === 'entity_users'
    ) {
        const specialMerged = mergeDualBusinessRows(table, rawSql, params, mysqlRows, d1Rows, sortKeys, injectedAliases);
        if (specialMerged !== null) {
            return specialMerged;
        }
    }

    // Deduplicate across D1 + MySQL during live migration windows (MySQL takes precedence)
    const combined: Array<Record<string, unknown>> = [];
    const seenKeys = new Set<string>();
    const addRow = (row: Record<string, unknown>) => {
        const dedupKey = extractBusinessRowDedupKey(table, row);
        if (dedupKey) {
            if (seenKeys.has(dedupKey)) return;
            seenKeys.add(dedupKey);
        }
        if (table === 'cloud_screenshots' && typeof row.local_filename === 'string' && row.local_filename) {
            const fnKey = `csf:${row.local_filename.toLowerCase()}`;
            if (seenKeys.has(fnKey)) return;
            seenKeys.add(fnKey);
        }
        combined.push(row);
    };
    for (const r of mysqlRows) addRow(r);
    for (const r of d1Rows) addRow(r);

    return finalizeMergedRows(rawSql, params, combined, sortKeys, injectedAliases);
}

function makeD1Result<T>(
    results: T[],
    metaOverrides: Partial<D1Meta> = {}
): D1Result<T> {
    const meta: D1Meta & Record<string, unknown> = {
        duration: 0,
        size_after: 0,
        rows_read: results.length,
        rows_written: metaOverrides.changes ?? 0,
        last_row_id: 0,
        changed_db: (metaOverrides.changes ?? 0) > 0,
        changes: 0,
        ...metaOverrides
    };
    return {
        results,
        success: true,
        meta
    };
}

function pickTopTwoDistinctIso(candidates: unknown[]): [string, string] {
    const uniq = Array.from(
        new Set(
            candidates
                .map((c) => String(c ?? '').trim())
                .filter(Boolean)
        )
    );
    uniq.sort((a, b) => (b < a ? -1 : b > a ? 1 : 0));
    return [uniq[0] ?? '', uniq[1] ?? ''];
}

function mergeDualRollupRows(
    table: 'gamelog_user_rollup' | 'gamelog_world_rollup',
    rawSql: string,
    params: unknown[],
    mysqlRows: Array<Record<string, unknown>>,
    d1Rows: Array<Record<string, unknown>>,
    sortKeys: Array<{ key: string; dir: 'ASC' | 'DESC' }>,
    injectedAliases: string[]
): Array<Record<string, unknown>> {
    const all = [...d1Rows, ...mysqlRows];
    if (all.length === 0) return [];

    const out: Array<Record<string, unknown>> = [];
    if (table === 'gamelog_world_rollup') {
        const hasWorldId = all.some((r) => typeof r.world_id === 'string' && r.world_id);
        const byKey = new Map<string, Record<string, unknown>>();
        for (const r of all) {
            const k = hasWorldId ? String(r.world_id ?? '') : '__single__';
            const prev = byKey.get(k);
            if (!prev) {
                byKey.set(k, { ...r });
                continue;
            }
            const next = { ...prev };
            if ('visit_count' in prev || 'visit_count' in r) {
                next.visit_count = (Number(prev.visit_count ?? 0) || 0) + (Number(r.visit_count ?? 0) || 0);
            }
            if ('visits' in prev || 'visits' in r) {
                next.visits = (Number(prev.visits ?? 0) || 0) + (Number(r.visits ?? 0) || 0);
            }
            if ('total_time' in prev || 'total_time' in r) {
                next.total_time = (Number(prev.total_time ?? 0) || 0) + (Number(r.total_time ?? 0) || 0);
            }
            const prevVisit = String(prev.last_visit ?? '');
            const curVisit = String(r.last_visit ?? '');
            if ('last_visit' in prev || 'last_visit' in r) {
                next.last_visit = curVisit > prevVisit ? curVisit : prevVisit;
            }
            if ('world_name' in prev || 'world_name' in r) {
                const pName = String(prev.world_name ?? '');
                const cName = String(r.world_name ?? '');
                next.world_name = curVisit >= prevVisit && cName ? cName : pName || cName;
            }
            // Keep injected sort columns in sync with merged counters/timestamps
            for (const alias of injectedAliases) {
                if (alias in next || alias in r) {
                    if (typeof prev[alias] === 'number' || typeof r[alias] === 'number') {
                        next[alias] = (Number(prev[alias] ?? 0) || 0) + (Number(r[alias] ?? 0) || 0);
                    } else if (typeof prev[alias] === 'string' || typeof r[alias] === 'string') {
                        const ps = String(prev[alias] ?? '');
                        const cs = String(r[alias] ?? '');
                        next[alias] = cs > ps ? cs : ps;
                    }
                }
            }
            byKey.set(k, next);
        }
        out.push(...byKey.values());
    } else {
        const hasUserId = all.some((r) => typeof r.user_id === 'string' && r.user_id);
        const byKey = new Map<string, Record<string, unknown>>();
        for (const r of all) {
            const k = hasUserId ? String(r.user_id ?? '') : '__single__';
            const prev = byKey.get(k);
            if (!prev) {
                byKey.set(k, { ...r });
                continue;
            }
            const next = { ...prev };
            if ('join_count' in prev || 'join_count' in r) {
                next.join_count = (Number(prev.join_count ?? 0) || 0) + (Number(r.join_count ?? 0) || 0);
            }
            if ('time_spent' in prev || 'time_spent' in r) {
                next.time_spent = (Number(prev.time_spent ?? 0) || 0) + (Number(r.time_spent ?? 0) || 0);
            }
            const prevLast = String(prev.last_seen ?? '');
            const curLast = String(r.last_seen ?? '');
            const [top1, top2] = pickTopTwoDistinctIso([prev.last_seen, prev.second_last_seen, r.last_seen, r.second_last_seen]);
            if ('last_seen' in prev || 'last_seen' in r) next.last_seen = top1;
            if ('second_last_seen' in prev || 'second_last_seen' in r) next.second_last_seen = top2;
            if ('display_name' in prev || 'display_name' in r) {
                const pName = String(prev.display_name ?? '');
                const cName = String(r.display_name ?? '');
                next.display_name = curLast >= prevLast && cName ? cName : pName || cName;
            }
            // Keep injected sort columns in sync with merged counters/timestamps
            for (const alias of injectedAliases) {
                if (alias in next || alias in r) {
                    if (typeof prev[alias] === 'number' || typeof r[alias] === 'number') {
                        next[alias] = (Number(prev[alias] ?? 0) || 0) + (Number(r[alias] ?? 0) || 0);
                    } else if (typeof prev[alias] === 'string' || typeof r[alias] === 'string') {
                        const ps = String(prev[alias] ?? '');
                        const cs = String(r[alias] ?? '');
                        next[alias] = cs > ps ? cs : ps;
                    }
                }
            }
            byKey.set(k, next);
        }
        out.push(...byKey.values());
    }

    if (sortKeys.length > 0) {
        out.sort((a, b) => {
            for (const s of sortKeys) {
                const cmp = compareSortValues(a[s.key], b[s.key]);
                if (cmp !== 0) return s.dir === 'DESC' ? -cmp : cmp;
            }
            return 0;
        });
    }

    const limit = extractSelectLimit(rawSql, params);
    const sliced = limit !== null ? out.slice(0, limit) : out;
    if (injectedAliases.length > 0) {
        return sliced.map((row) => {
            const copy = { ...row };
            for (const alias of injectedAliases) delete copy[alias];
            return copy;
        });
    }
    return sliced;
}

class HybridMysqlPreparedStatement {
    private readonly rawD1: D1Database;
    private readonly session: ExternalMysqlSession;
    private readonly shard: ExternalDbShardKey;
    private readonly rawSql: string;
    private readonly detected: DetectedManagedSql;
    private boundParams: unknown[];

    constructor(
        rawD1: D1Database,
        session: ExternalMysqlSession,
        shard: ExternalDbShardKey,
        rawSql: string,
        detected: DetectedManagedSql,
        boundParams: unknown[] = []
    ) {
        this.rawD1 = rawD1;
        this.session = session;
        this.shard = shard;
        this.rawSql = rawSql;
        this.detected = detected;
        this.boundParams = boundParams;
    }

    bind(...values: unknown[]): D1PreparedStatement {
        return new HybridMysqlPreparedStatement(
            this.rawD1,
            this.session,
            this.shard,
            this.rawSql,
            this.detected,
            values
        ) as unknown as D1PreparedStatement;
    }

    private async executeSelect(): Promise<Array<Record<string, unknown>>> {
        const { table, writeTargetOnly } = this.detected;
        const params = this.boundParams;
        const isRollup = table === 'gamelog_user_rollup' || table === 'gamelog_world_rollup';

        // 1. Write-target tail/rollup lookup MUST read MySQL only so new writes never touch/double-count D1
        if (writeTargetOnly) {
            const rewritten = rewriteManagedSqlForMysql(
                this.rawSql,
                table,
                this.session.params.tablePrefix,
                params,
                this.shard
            );
            const res = await this.session.query(rewritten.sql, rewritten.params);
            return res.rows;
        }

        // 2. Direct lookup by chunk ID (`id = ?` or batched `id IN (?, ...)`) routes strictly to owning store (MySQL >= 1,000,000; D1 < 1,000,000)
        if (MANAGED_ARCHIVE_TABLE_SET.has(table)) {
            const whereId = extractWhereIdEqualsParam(this.rawSql, params);
            const idRoute =
                whereId !== null
                    ? whereId >= MYSQL_CHUNK_ID_MIN
                        ? 'mysql'
                        : 'd1'
                    : extractWhereIdInTarget(this.rawSql, params);
            if (idRoute !== null) {
                if (idRoute === 'mysql') {
                    const rewritten = rewriteManagedSqlForMysql(
                        this.rawSql,
                        table,
                        this.session.params.tablePrefix,
                        params,
                        this.shard
                    );
                    try {
                        const res = await this.session.query(rewritten.sql, rewritten.params);
                        return res.rows;
                    } catch (err) {
                        const degraded = classifyStorageWriteDegradation(err);
                        if (degraded) {
                            this.session.markDegraded(degraded);
                            return [];
                        }
                        throw err;
                    }
                }
                const d1Res = await this.rawD1.prepare(this.rawSql).bind(...params).all<Record<string, unknown>>();
                return d1Res.results ?? [];
            }
        }

        // 3. Fully migrated & drained D1 skips D1 reads completely
        if (this.session.mode === 'full_migrate' && this.session.d1Drained) {
            const rewritten = rewriteManagedSqlForMysql(
                this.rawSql,
                table,
                this.session.params.tablePrefix,
                params,
                this.shard
            );
            try {
                const res = await this.session.query(rewritten.sql, rewritten.params);
                return res.rows;
            } catch (err) {
                const degraded = classifyStorageWriteDegradation(err);
                if (degraded) {
                    this.session.markDegraded(degraded);
                    const d1Res = await this.rawD1
                        .prepare(this.rawSql)
                        .bind(...params)
                        .all<Record<string, unknown>>()
                        .catch(() => null);
                    return d1Res?.results ?? [];
                }
                throw err;
            }
        }

        // 4. Dual-read merge across MySQL (new/migrated data) + D1 (existing unmigrated data)
        const orderTerms = parseOrderByTerms(this.rawSql);
        const { sql: querySql, injectedAliases, sortKeys } = injectSortColumnsIfNeeded(this.rawSql, orderTerms);
        const rewritten = rewriteManagedSqlForMysql(
            querySql,
            table,
            this.session.params.tablePrefix,
            params,
            this.shard
        );

        const [mysqlRes, d1Rows] = await Promise.all([
            this.session.query(rewritten.sql, rewritten.params).catch((err) => {
                const degraded = classifyStorageWriteDegradation(err);
                if (degraded) {
                    this.session.markDegraded(degraded);
                    return { rows: [] as Array<Record<string, unknown>>, affectedRows: 0, insertId: 0 };
                }
                throw err;
            }),
            this.rawD1
                .prepare(querySql)
                .bind(...params)
                .all<Record<string, unknown>>()
                .then((r) => r.results ?? [])
                .catch(() => [] as Array<Record<string, unknown>>)
        ]);

        if (isRollup) {
            const agg = detectScalarAggregates(this.rawSql);
            if (!agg.isAggregate) {
                return mergeDualRollupRows(table, this.rawSql, params, mysqlRes.rows, d1Rows, sortKeys, injectedAliases);
            }
        }

        return mergeDualSelectResults(table, this.rawSql, params, mysqlRes.rows, d1Rows, sortKeys, injectedAliases);
    }

    private async executeMutation(): Promise<D1Result<Record<string, unknown>>> {
        const { verb, table } = this.detected;
        const params = this.boundParams;
        const isRollup = table === 'gamelog_user_rollup' || table === 'gamelog_world_rollup';

        // INSERT always targets external MySQL 5.7+ (Mode 1 & Mode 2 both route all new data to MySQL)
        if (verb === 'INSERT') {
            const rewritten = rewriteManagedSqlForMysql(
                this.rawSql,
                table,
                this.session.params.tablePrefix,
                params,
                this.shard
            );
            const res = await this.session.query(rewritten.sql, rewritten.params);
            return makeD1Result([], {
                changes: res.affectedRows,
                rows_written: res.affectedRows,
                last_row_id: res.insertId,
                changed_db: res.affectedRows > 0
            });
        }

        // UPDATE/DELETE targeting a specific chunk ID routes strictly to the owning store
        if (MANAGED_ARCHIVE_TABLE_SET.has(table)) {
            const whereId = extractWhereIdEqualsParam(this.rawSql, params);
            if (whereId !== null) {
                if (whereId >= MYSQL_CHUNK_ID_MIN) {
                    const rewritten = rewriteManagedSqlForMysql(
                        this.rawSql,
                        table,
                        this.session.params.tablePrefix,
                        params,
                        this.shard
                    );
                    const res = await this.session.query(rewritten.sql, rewritten.params);
                    return makeD1Result([], {
                        changes: res.affectedRows,
                        rows_written: res.affectedRows,
                        last_row_id: res.insertId,
                        changed_db: res.affectedRows > 0
                    });
                }
                return this.rawD1.prepare(this.rawSql).bind(...params).run();
            }
        }

        // Delta UPDATE on rollups or `stats_counters`: apply to MySQL first; fall back to D1 ONLY if row did not
        // exist in MySQL so a single edit/tick never increments or subtracts deltas in both stores.
        if ((isRollup || table === 'stats_counters') && verb === 'UPDATE') {
            const rewritten = rewriteManagedSqlForMysql(
                this.rawSql,
                table,
                this.session.params.tablePrefix,
                params,
                this.shard
            );
            const mysqlRes = await this.session.query(rewritten.sql, rewritten.params);
            if (mysqlRes.affectedRows > 0 || (this.session.mode === 'full_migrate' && this.session.d1Drained)) {
                return makeD1Result([], {
                    changes: mysqlRes.affectedRows,
                    rows_written: mysqlRes.affectedRows,
                    changed_db: mysqlRes.affectedRows > 0
                });
            }
            return this.rawD1.prepare(this.rawSql).bind(...params).run();
        }

        // Broad DELETE / UPDATE (e.g. cleanup range delete, clear chat, cache invalidation, clear legacy rollups):
        // execute on MySQL first; also execute on D1 unless D1 is already fully drained.
        const rewritten = rewriteManagedSqlForMysql(
            this.rawSql,
            table,
            this.session.params.tablePrefix,
            params,
            this.shard
        );
        const mysqlRes = await this.session.query(rewritten.sql, rewritten.params);
        let totalChanges = mysqlRes.affectedRows;

        if (!(this.session.mode === 'full_migrate' && this.session.d1Drained)) {
            const d1Res = await this.rawD1
                .prepare(this.rawSql)
                .bind(...params)
                .run()
                .catch(() => makeD1Result([], { changes: 0 }));
            totalChanges += Math.max(0, Number(d1Res.meta?.changes ?? 0));
        }

        return makeD1Result([], {
            changes: totalChanges,
            rows_written: totalChanges,
            last_row_id: mysqlRes.insertId,
            changed_db: totalChanges > 0
        });
    }

    async all<T = Record<string, unknown>>(): Promise<D1Result<T>> {
        if (this.detected.verb === 'SELECT') {
            const rows = await this.executeSelect();
            return makeD1Result(rows as T[]);
        }
        return (await this.executeMutation()) as unknown as D1Result<T>;
    }

    async first<T = Record<string, unknown>>(colName?: string): Promise<T | null> {
        const res = await this.all<Record<string, unknown>>();
        const row = res.results?.[0];
        if (!row) return null;
        if (colName !== undefined) {
            return (row[colName] ?? null) as T | null;
        }
        return row as T;
    }

    async run<T = Record<string, unknown>>(): Promise<D1Result<T>> {
        if (this.detected.verb === 'SELECT') {
            return this.all<T>();
        }
        return (await this.executeMutation()) as unknown as D1Result<T>;
    }

    async raw<T = unknown[]>(): Promise<T[]> {
        const res = await this.all<Record<string, unknown>>();
        return (res.results ?? []).map((row) => Object.values(row)) as T[];
    }
}

/**
 * Wraps a native Cloudflare D1Database binding so queries against the 12 managed large/rollup tables
 * seamlessly route/merge with the user's external MySQL 5.7+ server, while all other tables pass straight to D1.
 */
export function createHybridMysqlD1Database(
    rawD1: D1Database,
    session: ExternalMysqlSession,
    shard: ExternalDbShardKey = 'core'
): D1Database {
    const hybrid: Partial<D1Database> = {
        prepare(query: string): D1PreparedStatement {
            const detected = detectManagedMysqlSql(query);
            if (!detected) {
                return rawD1.prepare(query);
            }
            return new HybridMysqlPreparedStatement(
                rawD1,
                session,
                shard,
                query,
                detected
            ) as unknown as D1PreparedStatement;
        },
        async batch<T = unknown>(statements: D1PreparedStatement[]): Promise<D1Result<T>[]> {
            const hasHybrid = statements.some((s) => s instanceof HybridMysqlPreparedStatement);
            if (!hasHybrid) {
                return rawD1.batch<T>(statements);
            }
            const results: D1Result<T>[] = new Array(statements.length);
            const nativeEntries: Array<{ idx: number; stmt: D1PreparedStatement }> = [];

            for (let i = 0; i < statements.length; i++) {
                const stmt = statements[i]!;
                if (stmt instanceof HybridMysqlPreparedStatement) {
                    results[i] = await stmt.all<T>();
                } else {
                    nativeEntries.push({ idx: i, stmt });
                }
            }
            if (nativeEntries.length > 0) {
                const nativeRes = await rawD1.batch<T>(nativeEntries.map((e) => e.stmt));
                for (let j = 0; j < nativeEntries.length; j++) {
                    results[nativeEntries[j]!.idx] = nativeRes[j]!;
                }
            }
            return results;
        },
        exec(query: string): Promise<D1ExecResult> {
            return rawD1.exec(query);
        },
        dump(): Promise<ArrayBuffer> {
            return rawD1.dump();
        },
        withSession(constraintOrBookmark?: string): D1DatabaseSession {
            return rawD1.withSession(constraintOrBookmark);
        }
    };
    (hybrid as Record<symbol, unknown>)[HYBRID_MYSQL_DB_SYMBOL] = true;
    (hybrid as Record<symbol, unknown>)[HYBRID_MYSQL_SESSION_SYMBOL] = session;
    return hybrid as D1Database;
}

export function isHybridMysqlD1Database(db: D1Database | null | undefined): boolean {
    return Boolean(db && (db as unknown as Record<symbol, boolean | undefined>)[HYBRID_MYSQL_DB_SYMBOL]);
}

export function getHybridMysqlSession(db: D1Database | null | undefined): ExternalMysqlSession | null {
    if (!db) return null;
    const sess = (db as unknown as Record<symbol, unknown>)[HYBRID_MYSQL_SESSION_SYMBOL];
    return sess instanceof ExternalMysqlSession ? sess : null;
}

export function isExternalMysqlActiveOnEnv(env: Env): boolean {
    return getRawD1Env(env) !== env;
}

/**
 * Runs a Worker handler inside a request-scoped external MySQL hybrid Env.
 * - Zero overhead when external MySQL is disabled (returns immediately using original `env`).
 * - Opens at most one lazy MySQL connection only if a managed table is actually touched.
 * - Always closes the MySQL connection cleanly in `finally` to prevent connection leaks.
 */
export async function runWithExternalMysqlEnv<T>(env: Env, fn: (activeEnv: Env) => Promise<T>): Promise<T> {
    const rawEnv = getRawD1Env(env);
    const { config, migration } = await loadExternalDbConfigAndMigration(rawEnv);
    if (!config.enabled) {
        return fn(rawEnv);
    }

    const connParams = await resolveExternalDbConnectionParams(rawEnv, config);
    if (!connParams) {
        return fn(rawEnv);
    }

    const session = new ExternalMysqlSession(connParams, config.mode, migration.d1Drained);
    const wrappedEnv: Env = {
        ...rawEnv,
        DB_CORE: createHybridMysqlD1Database(rawEnv.DB_CORE, session, 'core'),
        DB_GAMELOG: createHybridMysqlD1Database(rawEnv.DB_GAMELOG, session, 'gamelog'),
        DB_FEED: createHybridMysqlD1Database(rawEnv.DB_FEED, session, 'feed'),
        DB_CACHE: rawEnv.DB_CACHE ? createHybridMysqlD1Database(rawEnv.DB_CACHE, session, 'cache') : undefined,
        DB_LEGACY: rawEnv.DB_LEGACY ? createHybridMysqlD1Database(rawEnv.DB_LEGACY, session, 'legacy') : undefined,
        DB_CHAT: rawEnv.DB_CHAT ? createHybridMysqlD1Database(rawEnv.DB_CHAT, session, 'chat') : undefined
    };
    attachRawD1Env(wrappedEnv, rawEnv);

    try {
        const res = await fn(wrappedEnv);
        if (session.degradedReason && res instanceof Response) {
            return withStorageDegradedHeader(res, session.degradedReason) as unknown as T;
        }
        return res;
    } finally {
        await session.close();
    }
}
