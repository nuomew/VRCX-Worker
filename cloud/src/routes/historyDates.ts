import { parseCompactChunkTuples } from '../db/compactArchive';
import { getLegacyDb } from '../db/schemaBootstrap';
import type { Env } from '../env';

export type HistoryDateScope = 'feed' | 'gamelog' | 'friendlog' | 'notifications';

const VALID_SCOPES: ReadonlySet<string> = new Set<HistoryDateScope>([
    'feed',
    'gamelog',
    'friendlog',
    'notifications'
]);

const MAX_OVERVIEW_CHUNKS = 4000;
const MAX_MONTH_CHUNKS_METADATA = 250;
const MAX_CHUNKS_TO_DECODE_PER_REQUEST = 16;
const MAX_REQUEST_CHUNK_DECODE_BUDGET = 16;
const MAX_FRIENDLOG_CHUNKS_TO_DECODE = 16;
const MAX_FRIENDLOG_ROW_DECODE_COST = 3500;
const MAX_DEFAULT_ROW_DECODE_COST = 4000;
const MAX_OVERVIEW_WIDE_CHUNKS_TO_DECODE = 11;
const MAX_PAYLOAD_BATCH_IDS = 8;
const MAX_PAYLOAD_BATCH_ROWS = 800;
const MYSQL_CHUNK_ID_MIN = 1_000_000;
const MAX_GAP_MONTHS_PER_CHUNK = 12;
const SQL_TZ_PADDING_MS = 14 * 3600_000;
const MAX_TYPE_FILTER_ITEMS = 20;
const MAX_TYPE_SPLIT_PARTS = 50;
const MAX_TYPE_TOKEN_LEN = 64;
const MAX_TYPE_RAW_LEN = MAX_TYPE_TOKEN_LEN * MAX_TYPE_SPLIT_PARTS;
const MIN_VALID_HISTORY_YEAR = 2014;
const FUTURE_CLOCK_SKEW_BUFFER_MS = 86_400_000; // Allow +24h for timezone / slight clock drift, reject bogus future years like 2056

const CANONICAL_FRIENDLOG_TYPES: ReadonlyMap<string, string> = new Map([
    ['friend', 'Friend'],
    ['unfriend', 'Unfriend'],
    ['friendrequest', 'FriendRequest'],
    ['cancelfriendrequest', 'CancelFriendRequest'],
    ['displayname', 'DisplayName'],
    ['trustlevel', 'TrustLevel']
]);

export interface FriendLogTypeFilter {
    includeSet: ReadonlySet<string> | null;
    excludeSet: ReadonlySet<string> | null;
    includeLowerSet: ReadonlySet<string> | null;
    excludeLowerSet: ReadonlySet<string> | null;
    hasFilter: boolean;
    hasUnknownOnlyInclude: boolean;
}

function parseTypeFilterList(searchParams: URLSearchParams, key: string): string[] {
    const out: string[] = [];
    const seenLower = new Set<string>();
    let splitParts = 0;
    const rawValues = searchParams.getAll(key).slice(0, MAX_TYPE_FILTER_ITEMS);
    for (const raw of rawValues) {
        const boundedRaw = raw.length > MAX_TYPE_RAW_LEN ? raw.slice(0, MAX_TYPE_RAW_LEN) : raw;
        for (const part of boundedRaw.split(',')) {
            splitParts++;
            if (splitParts > MAX_TYPE_SPLIT_PARTS) return out;
            const trimmed = part.trim();
            if (!trimmed || trimmed.length > MAX_TYPE_TOKEN_LEN) continue;
            const lower = trimmed.toLowerCase();
            const canonical = CANONICAL_FRIENDLOG_TYPES.get(lower) ?? trimmed;
            if (seenLower.has(lower)) continue;
            seenLower.add(lower);
            out.push(canonical);
            if (out.length >= MAX_TYPE_FILTER_ITEMS) return out;
        }
    }
    return out;
}

export function parseFriendLogTypeFilter(searchParams: URLSearchParams): FriendLogTypeFilter {
    const includeList = parseTypeFilterList(searchParams, 'types');
    const excludeList = parseTypeFilterList(searchParams, 'excludeTypes');
    const includeSet = includeList.length > 0 ? new Set(includeList) : null;
    const excludeSet = excludeList.length > 0 ? new Set(excludeList) : null;
    const includeLowerSet = includeList.length > 0 ? new Set(includeList.map((s) => s.toLowerCase())) : null;
    const excludeLowerSet = excludeList.length > 0 ? new Set(excludeList.map((s) => s.toLowerCase())) : null;
    const hasCanonicalInclude = includeLowerSet
        ? Array.from(includeLowerSet).some((t) => CANONICAL_FRIENDLOG_TYPES.has(t))
        : false;
    return {
        includeSet,
        excludeSet,
        includeLowerSet,
        excludeLowerSet,
        hasFilter: Boolean(includeSet || excludeSet),
        hasUnknownOnlyInclude: Boolean(includeLowerSet && includeLowerSet.size > 0 && !hasCanonicalInclude)
    };
}

export function matchesFriendLogType(typeValue: string, filter: FriendLogTypeFilter | null | undefined): boolean {
    if (!filter || !filter.hasFilter) return true;
    const lower = typeValue.toLowerCase();
    if (filter.excludeLowerSet && filter.excludeLowerSet.has(lower)) return false;
    if (filter.includeLowerSet && !filter.includeLowerSet.has(lower)) return false;
    return true;
}

export function isImpossibleFriendLogFilter(filter: FriendLogTypeFilter | null | undefined): boolean {
    if (!filter || !filter.includeLowerSet || !filter.excludeLowerSet) return false;
    for (const item of filter.includeLowerSet) {
        if (!filter.excludeLowerSet.has(item)) return false;
    }
    return true;
}

export function resolveHistoryUpperBound(
    dateTo: string,
    beforeCreatedAt: string,
    beforeInclusive: boolean
): { upperValue: string; upperInclusive: boolean; upperOp: '<=' | '<' } {
    let upperValue = '';
    let upperInclusive = true;
    if (dateTo && beforeCreatedAt) {
        const cmp = compareHistoryTimestamps(beforeCreatedAt, dateTo);
        if (cmp < 0) {
            upperValue = beforeCreatedAt;
            upperInclusive = beforeInclusive;
        } else if (cmp > 0) {
            upperValue = dateTo;
            upperInclusive = true;
        } else {
            upperValue = beforeCreatedAt;
            upperInclusive = beforeInclusive;
        }
    } else if (beforeCreatedAt) {
        upperValue = beforeCreatedAt;
        upperInclusive = beforeInclusive;
    } else if (dateTo) {
        upperValue = dateTo;
        upperInclusive = true;
    }
    return { upperValue, upperInclusive, upperOp: upperInclusive ? '<=' : '<' };
}

export function buildFriendLogTypeSql(
    filter: FriendLogTypeFilter | null | undefined
): { clauses: string[]; binds: string[] } {
    const clauses: string[] = [];
    const binds: string[] = [];
    if (!filter || !filter.hasFilter) return { clauses, binds };
    if (filter.includeSet && filter.includeSet.size > 0) {
        const list = Array.from(filter.includeSet);
        if (list.length === 1) {
            clauses.push('type = ?');
            binds.push(list[0]!);
        } else {
            clauses.push(`type IN (${list.map(() => '?').join(', ')})`);
            binds.push(...list);
        }
    }
    if (filter.excludeSet && filter.excludeSet.size > 0) {
        const list = Array.from(filter.excludeSet);
        if (list.length === 1) {
            clauses.push('type != ?');
            binds.push(list[0]!);
        } else {
            clauses.push(`type NOT IN (${list.map(() => '?').join(', ')})`);
            binds.push(...list);
        }
    }
    return { clauses, binds };
}

interface ChunkMetaRow {
    id: number;
    chunk_key?: string;
    min_created_at: string;
    max_created_at: string;
    row_count: number;
}

interface TaggedChunkMeta extends ChunkMetaRow {
    db: D1Database;
    archiveTable: string;
    isLegacy: boolean;
}

export interface ChunkDecodeBudget {
    remainingChunks: number;
    remainingRowCost: number;
}

export function estimateChunkRowCost(rowCount: unknown): number {
    const n = Number(rowCount);
    if (!Number.isFinite(n) || n <= 0) return 200;
    return Math.max(40, Math.min(1000, Math.floor(n)));
}

export function takeChunksWithinBudget<T extends { row_count?: unknown }>(
    items: T[],
    budget: ChunkDecodeBudget,
    maxChunksLimit = items.length,
    allowFirstOversize = false
): { selected: T[]; rowCost: number; truncated: boolean } {
    const allowedChunks = Math.min(items.length, maxChunksLimit, Math.max(0, budget.remainingChunks));
    if (allowedChunks === 0 || (!allowFirstOversize && budget.remainingRowCost <= 0)) {
        return { selected: [], rowCost: 0, truncated: items.length > 0 };
    }
    const selected: T[] = [];
    let rowCost = 0;
    for (let i = 0; i < allowedChunks; i++) {
        const item = items[i]!;
        const cost = estimateChunkRowCost(item.row_count);
        if (rowCost + cost > budget.remainingRowCost && !(allowFirstOversize && selected.length === 0)) {
            return { selected, rowCost, truncated: true };
        }
        selected.push(item);
        rowCost += cost;
    }
    return {
        selected,
        rowCost,
        truncated: selected.length < items.length
    };
}

interface InspectCandidate {
    db: D1Database;
    archiveTable: string;
    isLegacy: boolean;
    id: number;
    unknownDays: number;
    maxCreatedAt: string;
    row_count?: number;
}

interface ScopeSourceConfig {
    activeDb: D1Database;
    activeArchiveTable: string;
    legacyArchiveTable: string;
    kindColumn: 'core_kind' | null;
    kindValues: readonly string[];
    hotTables: readonly string[];
}

function resolveScopeConfig(env: Env, scope: HistoryDateScope): ScopeSourceConfig {
    switch (scope) {
        case 'feed':
            return {
                activeDb: env.DB_FEED,
                activeArchiveTable: 'feed_archive_chunks',
                legacyArchiveTable: 'legacy_feed_chunks',
                kindColumn: null,
                kindValues: [],
                hotTables: ['feed_gps', 'feed_online_offline', 'feed_status', 'feed_bio']
            };
        case 'gamelog':
            return {
                activeDb: env.DB_GAMELOG,
                activeArchiveTable: 'gamelog_archive_chunks',
                legacyArchiveTable: 'legacy_gamelog_chunks',
                kindColumn: null,
                kindValues: [],
                hotTables: [
                    'gamelog_location',
                    'gamelog_join_leave',
                    'gamelog_portal_spawn',
                    'gamelog_video_play',
                    'gamelog_event',
                    'gamelog_external'
                ]
            };
        case 'friendlog':
            return {
                activeDb: env.DB_CORE,
                activeArchiveTable: 'core_archive_chunks',
                legacyArchiveTable: 'legacy_core_chunks',
                kindColumn: 'core_kind',
                kindValues: ['friend_log'],
                hotTables: ['friend_log_history']
            };
        case 'notifications':
            return {
                activeDb: env.DB_CORE,
                activeArchiveTable: 'core_archive_chunks',
                legacyArchiveTable: 'legacy_core_chunks',
                kindColumn: 'core_kind',
                kindValues: ['notif_v1', 'notif_v2'],
                hotTables: ['notifications', 'notifications_v2']
            };
    }
}

function clampTzOffsetMinutes(raw: string | null): number {
    if (!raw) return 0;
    const n = Number(raw);
    if (!Number.isFinite(n)) return 0;
    return Math.max(-840, Math.min(840, Math.trunc(n)));
}

function pad2(n: number): string {
    return n < 10 ? `0${n}` : String(n);
}

/**
 * Parses an ISO-like history timestamp to UTC epoch milliseconds, returning `NaN` when invalid.
 */
export function parseHistoryTimestampMs(raw: unknown): number {
    const str = typeof raw === 'string' ? raw.trim() : '';
    if (!str) return NaN;
    const ms = Date.parse(str);
    return Number.isFinite(ms) ? ms : NaN;
}

/**
 * Compares two history timestamps chronologically (UTC epoch ms first, codepoint fallback when equal/unparseable).
 */
export function compareHistoryTimestamps(a: string, b: string): number {
    if (a === b) return 0;
    const aMs = parseHistoryTimestampMs(a);
    const bMs = parseHistoryTimestampMs(b);
    if (Number.isFinite(aMs) && Number.isFinite(bMs) && aMs !== bMs) {
        return aMs < bMs ? -1 : 1;
    }
    return a < b ? -1 : a > b ? 1 : 0;
}

/**
 * Shifts a timestamp by `deltaMs` to provide a safe SQL range cushion for non-UTC / space-separated formats.
 */
const MAX_JS_DATE_MS = 8_640_000_000_000_000;

export function shiftIsoTimestampMs(raw: string, deltaMs: number): string {
    const ms = parseHistoryTimestampMs(raw);
    if (!Number.isFinite(ms)) return raw;
    const shifted = ms + deltaMs;
    if (!Number.isFinite(shifted) || shifted < -MAX_JS_DATE_MS || shifted > MAX_JS_DATE_MS) {
        return raw;
    }
    return new Date(shifted).toISOString();
}

/**
 * Converts a UTC ISO timestamp to a local calendar date (`YYYY-MM-DD`) using the browser's
 * `Date.prototype.getTimezoneOffset()` convention (`localMs = utcMs - tzOffsetMinutes * 60_000`).
 * Rejects bogus pre-VRChat or far-future clock-skew timestamps (e.g. `2056-05-05`).
 */
export function utcIsoToLocalDay(
    iso: string,
    tzOffsetMinutes: number,
    maxAllowedUtcMs = Date.now() + FUTURE_CLOCK_SKEW_BUFFER_MS
): string {
    const trimmed = typeof iso === 'string' ? iso.trim() : '';
    if (!trimmed) return '';
    const utcMs = Date.parse(trimmed);
    if (!Number.isFinite(utcMs)) {
        return '';
    }
    if (utcMs > maxAllowedUtcMs) {
        return '';
    }
    const local = new Date(utcMs - tzOffsetMinutes * 60_000);
    const y = local.getUTCFullYear();
    if (y < MIN_VALID_HISTORY_YEAR || y > 2100) return '';
    return `${y}-${pad2(local.getUTCMonth() + 1)}-${pad2(local.getUTCDate())}`;
}

/**
 * Converts a local `YYYY-MM` month into exact UTC `[startIso, endIso]` bounds.
 */
export function localMonthToUtcBounds(month: string, tzOffsetMinutes: number): { startIso: string; endIso: string } | null {
    const match = /^(\d{4})-(\d{2})$/.exec(month.trim());
    if (!match) return null;
    const year = Number(match[1]);
    const monthNum = Number(match[2]);
    if (!Number.isFinite(year) || !Number.isFinite(monthNum) || monthNum < 1 || monthNum > 12) {
        return null;
    }
    const startUtcMs = Date.UTC(year, monthNum - 1, 1, 0, 0, 0, 0) + tzOffsetMinutes * 60_000;
    const endUtcMs = Date.UTC(year, monthNum, 1, 0, 0, 0, 0) + tzOffsetMinutes * 60_000 - 1;
    return {
        startIso: new Date(startUtcMs).toISOString(),
        endIso: new Date(endUtcMs).toISOString()
    };
}

function parseMonthToIndex(month: string): number {
    const y = Number(month.slice(0, 4));
    const m = Number(month.slice(5, 7));
    return y * 12 + (m - 1);
}

function monthIndexToStr(idx: number): string {
    const y = Math.floor(idx / 12);
    const m = (idx % 12) + 1;
    return `${y}-${pad2(m)}`;
}

function getDaysInMonth(month: string): number {
    const y = Number(month.slice(0, 4));
    const m = Number(month.slice(5, 7));
    return new Date(Date.UTC(y, m, 0)).getUTCDate();
}

function buildKindWhere(kindColumn: 'core_kind' | null, kindValues: readonly string[]): { clause: string; binds: unknown[] } {
    if (!kindColumn || kindValues.length === 0) {
        return { clause: '', binds: [] };
    }
    if (kindValues.length === 1) {
        return { clause: `${kindColumn} = ?`, binds: [kindValues[0]] };
    }
    const ph = kindValues.map(() => '?').join(', ');
    return { clause: `${kindColumn} IN (${ph})`, binds: [...kindValues] };
}

async function queryChunkMetadata(
    db: D1Database,
    archiveTable: string,
    kindColumn: 'core_kind' | null,
    kindValues: readonly string[],
    bounds?: { startIso: string; endIso: string }
): Promise<ChunkMetaRow[]> {
    const conds: string[] = [];
    const binds: unknown[] = [];
    const kind = buildKindWhere(kindColumn, kindValues);
    if (kind.clause) {
        conds.push(kind.clause);
        binds.push(...kind.binds);
    }
    if (bounds) {
        const sqlStart = shiftIsoTimestampMs(bounds.startIso, -SQL_TZ_PADDING_MS);
        const sqlEnd = shiftIsoTimestampMs(bounds.endIso, SQL_TZ_PADDING_MS);
        conds.push('min_created_at <= ?', 'max_created_at >= ?');
        binds.push(sqlEnd, sqlStart);
    }
    const whereSql = conds.length > 0 ? `WHERE ${conds.join(' AND ')}` : '';
    const limit = bounds ? MAX_MONTH_CHUNKS_METADATA : MAX_OVERVIEW_CHUNKS;
    try {
        const res = await db
            .prepare(
                `SELECT id, chunk_key, min_created_at, max_created_at, row_count
                 FROM ${archiveTable}
                 ${whereSql}
                 ORDER BY max_created_at DESC, id DESC
                 LIMIT ?`
            )
            .bind(...binds, limit)
            .all<ChunkMetaRow>();
        return res.results ?? [];
    } catch {
        return [];
    }
}

function chunkCacheKey(archiveTable: string, isLegacy: boolean, id: number): string {
    return `${archiveTable}:${isLegacy ? 'L' : 'A'}:${id}`;
}

export async function fetchChunkPayloadsById(
    items: Array<{ db: D1Database; archiveTable: string; isLegacy: boolean; id: number; row_count?: number }>
): Promise<Map<string, string>> {
    const payloads = new Map<string, string>();
    if (items.length === 0) return payloads;

    // Group by (db, archiveTable, owning store bucket) and batch into bounded `WHERE id IN (...)` statements
    // so both D1 and MySQL Proxy execute ~1-3 round-trips while keeping packets far below MySQL 64 KiB cliffs.
    type BatchGroupItem = { archiveTable: string; isLegacy: boolean; id: number; row_count?: number };
    const grouped = new Map<D1Database, Map<string, BatchGroupItem[]>>();
    for (const it of items) {
        const bucket = it.id >= MYSQL_CHUNK_ID_MIN ? 'mysql' : 'd1';
        const subKey = `${it.archiveTable}|${bucket}`;
        let byTable = grouped.get(it.db);
        if (!byTable) {
            byTable = new Map<string, BatchGroupItem[]>();
            grouped.set(it.db, byTable);
        }
        const arr = byTable.get(subKey);
        const entry: BatchGroupItem = { archiveTable: it.archiveTable, isLegacy: it.isLegacy, id: it.id, row_count: it.row_count };
        if (arr) arr.push(entry);
        else byTable.set(subKey, [entry]);
    }

    await Promise.all(
        Array.from(grouped.entries()).map(async ([db, subGroups]) => {
            const stmts: D1PreparedStatement[] = [];
            const stmtBatches: BatchGroupItem[][] = [];
            for (const subItems of subGroups.values()) {
                let current: BatchGroupItem[] = [];
                let currentRows = 0;
                const flushBatch = () => {
                    if (current.length === 0) return;
                    const table = current[0]!.archiveTable;
                    if (current.length === 1) {
                        stmts.push(db.prepare(`SELECT id, payload_json FROM ${table} WHERE id = ? LIMIT 1`).bind(current[0]!.id));
                    } else {
                        const ph = current.map(() => '?').join(', ');
                        stmts.push(
                            db.prepare(`SELECT id, payload_json FROM ${table} WHERE id IN (${ph})`).bind(...current.map((c) => c.id))
                        );
                    }
                    stmtBatches.push(current);
                    current = [];
                    currentRows = 0;
                };
                for (const item of subItems) {
                    const cost = estimateChunkRowCost(item.row_count);
                    if (
                        current.length > 0 &&
                        (current.length >= MAX_PAYLOAD_BATCH_IDS || currentRows + cost > MAX_PAYLOAD_BATCH_ROWS)
                    ) {
                        flushBatch();
                    }
                    current.push(item);
                    currentRows += cost;
                }
                flushBatch();
            }
            if (stmts.length === 0) return;
            try {
                const batch = (await db.batch(stmts)) as D1Result<{ id: number; payload_json?: string }>[];
                for (let idx = 0; idx < stmtBatches.length; idx++) {
                    const metas = stmtBatches[idx]!;
                    const byId = new Map<number, string>();
                    for (const row of batch[idx]?.results ?? []) {
                        const rowId = Number(row.id);
                        if (Number.isFinite(rowId)) {
                            byId.set(rowId, String(row.payload_json ?? ''));
                        }
                    }
                    for (const meta of metas) {
                        payloads.set(chunkCacheKey(meta.archiveTable, meta.isLegacy, meta.id), byId.get(meta.id) ?? '');
                    }
                }
            } catch {
                // Non-fatal: leave missing keys unset so callers know the read failed instead of caching empty tuples
            }
        })
    );
    return payloads;
}

async function fetchAndParseChunkBatch(
    items: Array<{ db: D1Database; archiveTable: string; isLegacy: boolean; id: number; row_count?: number }>,
    cache: Map<string, unknown[][]>,
    budget?: ChunkDecodeBudget,
    maxChunksLimit = items.length
): Promise<{ decodedCount: number; usedRowCost: number; truncated: boolean }> {
    const missing = items.filter((it) => !cache.has(chunkCacheKey(it.archiveTable, it.isLegacy, it.id)));
    if (missing.length === 0) {
        return { decodedCount: 0, usedRowCost: 0, truncated: false };
    }
    let allowed = missing;
    let usedRowCost = 0;
    let truncated = false;
    if (budget) {
        const picked = takeChunksWithinBudget(missing, budget, maxChunksLimit, cache.size === 0);
        allowed = picked.selected;
        usedRowCost = picked.rowCost;
        truncated = picked.truncated;
        if (allowed.length === 0) {
            return { decodedCount: 0, usedRowCost: 0, truncated: missing.length > 0 };
        }
        budget.remainingChunks = Math.max(0, budget.remainingChunks - allowed.length);
        budget.remainingRowCost = Math.max(0, budget.remainingRowCost - usedRowCost);
    } else if (allowed.length > maxChunksLimit) {
        allowed = allowed.slice(0, maxChunksLimit);
        truncated = true;
    }

    const rawPayloads = await fetchChunkPayloadsById(allowed);
    let readFailure = false;
    let decodedCount = 0;
    for (const meta of allowed) {
        const key = chunkCacheKey(meta.archiveTable, meta.isLegacy, meta.id);
        if (!rawPayloads.has(key)) {
            readFailure = true;
            continue;
        }
        const payload = rawPayloads.get(key) ?? '';
        cache.set(key, payload ? parseCompactChunkTuples(payload) : []);
        decodedCount++;
    }
    return { decodedCount, usedRowCost, truncated: truncated || readFailure };
}

async function queryHotTableMonthSummaries(
    db: D1Database,
    hotTables: readonly string[],
    typeFilter?: FriendLogTypeFilter | null
): Promise<Array<{ min_at: string; max_at: string; cnt: number }>> {
    if (hotTables.length === 0) return [];
    const typeSql = buildFriendLogTypeSql(typeFilter);
    const stmts = hotTables.map((table) => {
        const useTypeFilter = table === 'friend_log_history' && typeSql.clauses.length > 0;
        const whereSql = useTypeFilter ? `WHERE ${typeSql.clauses.join(' AND ')}` : '';
        const stmt = db.prepare(
            `SELECT MIN(created_at) AS min_at, MAX(created_at) AS max_at, COUNT(*) AS cnt
             FROM ${table}
             ${whereSql}
             GROUP BY SUBSTR(created_at, 1, 7)`
        );
        return useTypeFilter ? stmt.bind(...typeSql.binds) : stmt;
    });
    try {
        const batch = (await db.batch(stmts)) as D1Result<{ min_at?: string; max_at?: string; cnt?: number }>[];
        const out: Array<{ min_at: string; max_at: string; cnt: number }> = [];
        for (const res of batch) {
            for (const row of res?.results ?? []) {
                const minAt = String(row.min_at ?? '').trim();
                const maxAt = String(row.max_at ?? '').trim();
                const cnt = Math.max(0, Number(row.cnt ?? 0));
                if ((minAt || maxAt) && cnt > 0) {
                    out.push({ min_at: minAt || maxAt, max_at: maxAt || minAt, cnt });
                }
            }
        }
        return out;
    } catch {
        return [];
    }
}

async function queryHotTableDaysInWindow(
    db: D1Database,
    hotTables: readonly string[],
    paddedStartIso: string,
    paddedEndIso: string,
    typeFilter?: FriendLogTypeFilter | null
): Promise<string[]> {
    if (hotTables.length === 0) return [];
    const typeSql = buildFriendLogTypeSql(typeFilter);
    const stmts = hotTables.map((table) => {
        const conds = ['created_at >= ?', 'created_at <= ?'];
        const binds: unknown[] = [paddedStartIso, paddedEndIso];
        if (table === 'friend_log_history' && typeSql.clauses.length > 0) {
            conds.push(...typeSql.clauses);
            binds.push(...typeSql.binds);
        }
        return db
            .prepare(
                `SELECT MIN(created_at) AS min_at, MAX(created_at) AS max_at
                 FROM ${table}
                 WHERE ${conds.join(' AND ')}
                 GROUP BY SUBSTR(created_at, 1, 10)`
            )
            .bind(...binds);
    });
    try {
        const batch = (await db.batch(stmts)) as D1Result<{ min_at?: string; max_at?: string }>[];
        const timestamps: string[] = [];
        for (const res of batch) {
            for (const row of res?.results ?? []) {
                const minAt = String(row.min_at ?? '').trim();
                const maxAt = String(row.max_at ?? '').trim();
                if (minAt) timestamps.push(minAt);
                if (maxAt && maxAt !== minAt) timestamps.push(maxAt);
            }
        }
        return timestamps;
    } catch {
        return [];
    }
}

async function resolveExactDaysForMonth(
    targetMonth: string,
    tzOffsetMinutes: number,
    sources: Array<{
        db: D1Database;
        archiveTable: string;
        isLegacy: boolean;
        chunks: ChunkMetaRow[];
        hotTables: readonly string[];
    }>,
    maxAllowedUtcMs: number,
    typeFilter?: FriendLogTypeFilter | null,
    prefetchedTuples: Map<string, unknown[][]> = new Map(),
    decodeBudget: ChunkDecodeBudget = {
        remainingChunks: MAX_REQUEST_CHUNK_DECODE_BUDGET,
        remainingRowCost: MAX_DEFAULT_ROW_DECODE_COST
    },
    maxMonthChunksLimit = MAX_CHUNKS_TO_DECODE_PER_REQUEST
): Promise<{ days: string[]; daysPartial: boolean }> {
    const bounds = localMonthToUtcBounds(targetMonth, tzOffsetMinutes);
    if (!bounds) return { days: [], daysPartial: false };
    const startMs = Date.parse(bounds.startIso);
    const endMs = Date.parse(bounds.endIso);
    const paddedStartIso = shiftIsoTimestampMs(bounds.startIso, -SQL_TZ_PADDING_MS);
    const paddedEndIso = shiftIsoTimestampMs(bounds.endIso, SQL_TZ_PADDING_MS);

    const hasTypeFilter = Boolean(typeFilter?.hasFilter);
    const totalDaysInMonth = getDaysInMonth(targetMonth);
    const confirmedDays = new Set<string>();
    const addLocalDayIfInMonth = (iso: string) => {
        const localDay = utcIsoToLocalDay(iso, tzOffsetMinutes, maxAllowedUtcMs);
        if (localDay && localDay.startsWith(targetMonth)) {
            confirmedDays.add(localDay);
        }
    };
    const scanTuplesForMonth = (tuples: unknown[][]) => {
        for (const tuple of tuples) {
            if (!Array.isArray(tuple)) continue;
            if (hasTypeFilter && !matchesFriendLogType(String(tuple[1] ?? ''), typeFilter)) continue;
            const rawTs = tuple[0];
            if (typeof rawTs === 'string' && rawTs.length >= 10) {
                addLocalDayIfInMonth(rawTs);
            }
        }
    };

    // 1) Collect exact days from hot tables in parallel using ±14h padded SQL window;
    // `addLocalDayIfInMonth` filters each min/max timestamp precisely to the target local month.
    const hotTimestampsPerSource = await Promise.all(
        sources.map((src) => queryHotTableDaysInWindow(src.db, src.hotTables, paddedStartIso, paddedEndIso, typeFilter))
    );
    for (const list of hotTimestampsPerSource) {
        for (const ts of list) addLocalDayIfInMonth(ts);
    }

    // 2) Confirm chunk boundary days (only when untyped, because typed filtering cannot trust untyped endpoint metadata)
    let metadataTruncated = false;
    const spanningChunks: Array<{
        db: D1Database;
        archiveTable: string;
        isLegacy: boolean;
        id: number;
        startDayNum: number;
        endDayNum: number;
        maxCreatedAt: string;
        row_count?: number;
    }> = [];

    for (const src of sources) {
        if (src.chunks.length >= MAX_MONTH_CHUNKS_METADATA) {
            metadataTruncated = true;
        }
        for (const c of src.chunks) {
            const minTs = String(c.min_created_at ?? '').trim();
            const maxTs = String(c.max_created_at ?? '').trim();
            if (!minTs || !maxTs) continue;
            const minMs = parseHistoryTimestampMs(minTs);
            const maxMs = parseHistoryTimestampMs(maxTs);
            if (Number.isFinite(minMs) && Number.isFinite(maxMs)) {
                if (minMs > endMs || maxMs < startMs) continue;
            } else if (minTs > paddedEndIso || maxTs < paddedStartIso) {
                continue;
            }

            if (hasTypeFilter) {
                if (Number.isFinite(c.id) && c.id > 0) {
                    spanningChunks.push({
                        db: src.db,
                        archiveTable: src.archiveTable,
                        isLegacy: src.isLegacy,
                        id: Math.floor(Number(c.id)),
                        startDayNum: 1,
                        endDayNum: totalDaysInMonth,
                        maxCreatedAt: maxTs,
                        row_count: c.row_count
                    });
                }
                continue;
            }

            const minDay = utcIsoToLocalDay(minTs, tzOffsetMinutes, maxAllowedUtcMs);
            const maxDay = utcIsoToLocalDay(maxTs, tzOffsetMinutes, maxAllowedUtcMs);

            const minInMonth = Boolean(minDay && minDay.startsWith(targetMonth));
            const maxInMonth = Boolean(maxDay && maxDay.startsWith(targetMonth));
            if (minInMonth) confirmedDays.add(minDay);
            if (maxInMonth) confirmedDays.add(maxDay);

            // Chunks whose endpoints fall inside the month with gap <= 1 day already have 100% exact day coverage!
            const startDayNum = minInMonth ? Number(minDay.slice(8, 10)) : 1;
            const endDayNum = maxInMonth ? Number(maxDay.slice(8, 10)) : totalDaysInMonth;
            const spansInterior = !minInMonth || !maxInMonth || endDayNum - startDayNum >= 2;
            if (spansInterior && Number.isFinite(c.id) && c.id > 0) {
                spanningChunks.push({
                    db: src.db,
                    archiveTable: src.archiveTable,
                    isLegacy: src.isLegacy,
                    id: Math.floor(Number(c.id)),
                    startDayNum,
                    endDayNum,
                    maxCreatedAt: maxTs,
                    row_count: c.row_count
                });
            }
        }
    }

    // First scan any chunks already decoded in this request (zero extra D1 reads).
    const uncachedSpanning: typeof spanningChunks = [];
    for (const item of spanningChunks) {
        const cached = prefetchedTuples.get(chunkCacheKey(item.archiveTable, item.isLegacy, item.id));
        if (cached) {
            scanTuplesForMonth(cached);
        } else {
            uncachedSpanning.push(item);
        }
    }

    // 3) Inspect only the minimum set of multi-day spanning chunks that could contain unconfirmed days,
    // strictly bounded by the shared per-request decode budget to keep Workers Free CPU well under 10ms.
    let daysPartial = false;
    if (uncachedSpanning.length > 0 && confirmedDays.size < totalDaysInMonth) {
        const candidates: InspectCandidate[] = [];
        for (const item of uncachedSpanning) {
            let unknownDays = 0;
            for (let d = item.startDayNum; d <= item.endDayNum; d++) {
                const dayKey = `${targetMonth}-${pad2(d)}`;
                if (!confirmedDays.has(dayKey)) unknownDays++;
            }
            if (unknownDays > 0) {
                candidates.push({
                    db: item.db,
                    archiveTable: item.archiveTable,
                    isLegacy: item.isLegacy,
                    id: item.id,
                    unknownDays,
                    maxCreatedAt: item.maxCreatedAt,
                    row_count: item.row_count
                });
            }
        }
        if (candidates.length > 0) {
            candidates.sort((a, b) =>
                hasTypeFilter
                    ? compareHistoryTimestamps(b.maxCreatedAt, a.maxCreatedAt) || b.id - a.id
                    : b.unknownDays - a.unknownDays ||
                      compareHistoryTimestamps(b.maxCreatedAt, a.maxCreatedAt) ||
                      b.id - a.id
            );
            const batchRes = await fetchAndParseChunkBatch(
                candidates,
                prefetchedTuples,
                decodeBudget,
                hasTypeFilter ? decodeBudget.remainingChunks : maxMonthChunksLimit
            );
            for (const item of candidates) {
                const tuples = prefetchedTuples.get(chunkCacheKey(item.archiveTable, item.isLegacy, item.id));
                if (tuples) {
                    scanTuplesForMonth(tuples);
                }
            }
            if ((batchRes.truncated || metadataTruncated) && confirmedDays.size < totalDaysInMonth) {
                daysPartial = true;
            }
        }
    }
    if (metadataTruncated && confirmedDays.size < totalDaysInMonth) {
        daysPartial = true;
    }

    return {
        days: Array.from(confirmedDays).sort(),
        daysPartial
    };
}

export async function handleHistoryDatesRoutes(request: Request, env: Env, url: URL): Promise<Response | null> {
    if (url.pathname !== '/api/history/dates' || request.method !== 'GET') {
        return null;
    }

    const rawScope = (url.searchParams.get('scope') ?? '').trim().toLowerCase();
    if (!VALID_SCOPES.has(rawScope)) {
        return Response.json(
            { ok: false, error: { code: 'BAD_REQUEST', message: 'Invalid history date scope' } },
            { status: 400 }
        );
    }
    const scope = rawScope as HistoryDateScope;
    const tzOffsetMinutes = clampTzOffsetMinutes(url.searchParams.get('tzOffsetMinutes'));
    const requestedMonth = (url.searchParams.get('month') ?? '').trim();
    const maxAllowedUtcMs = Date.now() + FUTURE_CLOCK_SKEW_BUFFER_MS;
    const typeFilter = scope === 'friendlog' ? parseFriendLogTypeFilter(url.searchParams) : null;

    if (typeFilter && isImpossibleFriendLogFilter(typeFilter)) {
        if (requestedMonth) {
            const bounds = localMonthToUtcBounds(requestedMonth, tzOffsetMinutes);
            if (!bounds) {
                return Response.json(
                    { ok: false, error: { code: 'BAD_REQUEST', message: 'Invalid month format (expected YYYY-MM)' } },
                    { status: 400 }
                );
            }
            return Response.json({
                ok: true,
                data: {
                    scope,
                    activeMonth: requestedMonth,
                    days: []
                }
            });
        }
        return Response.json({
            ok: true,
            data: {
                scope,
                months: [],
                minMonth: '',
                maxMonth: '',
                activeMonth: '',
                days: [],
                latestDay: '',
                earliestDay: ''
            }
        });
    }

    const cfg = resolveScopeConfig(env, scope);
    const legacyDb = getLegacyDb(env);

    // Fast path: when a specific `month=YYYY-MM` is requested, only inspect that month window.
    if (requestedMonth) {
        const bounds = localMonthToUtcBounds(requestedMonth, tzOffsetMinutes);
        if (!bounds) {
            return Response.json(
                { ok: false, error: { code: 'BAD_REQUEST', message: 'Invalid month format (expected YYYY-MM)' } },
                { status: 400 }
            );
        }
        const [activeChunks, legacyChunks] = await Promise.all([
            queryChunkMetadata(cfg.activeDb, cfg.activeArchiveTable, cfg.kindColumn, cfg.kindValues, bounds),
            legacyDb
                ? queryChunkMetadata(legacyDb, cfg.legacyArchiveTable, cfg.kindColumn, cfg.kindValues, bounds)
                : Promise.resolve([] as ChunkMetaRow[])
        ]);
        const sources = [
            {
                db: cfg.activeDb,
                archiveTable: cfg.activeArchiveTable,
                isLegacy: false,
                chunks: activeChunks,
                hotTables: cfg.hotTables
            }
        ];
        if (legacyDb) {
            sources.push({
                db: legacyDb,
                archiveTable: cfg.legacyArchiveTable,
                isLegacy: true,
                chunks: legacyChunks,
                hotTables: cfg.hotTables
            });
        }
        const monthBudget: ChunkDecodeBudget =
            scope === 'friendlog'
                ? { remainingChunks: MAX_FRIENDLOG_CHUNKS_TO_DECODE, remainingRowCost: MAX_FRIENDLOG_ROW_DECODE_COST }
                : { remainingChunks: MAX_REQUEST_CHUNK_DECODE_BUDGET, remainingRowCost: MAX_DEFAULT_ROW_DECODE_COST };
        const maxMonthChunksLimit =
            scope === 'friendlog' ? MAX_FRIENDLOG_CHUNKS_TO_DECODE : MAX_CHUNKS_TO_DECODE_PER_REQUEST;
        const resolvedMonth = await resolveExactDaysForMonth(
            requestedMonth,
            tzOffsetMinutes,
            sources,
            maxAllowedUtcMs,
            typeFilter,
            new Map(),
            monthBudget,
            maxMonthChunksLimit
        );
        return Response.json({
            ok: true,
            data: {
                scope,
                activeMonth: requestedMonth,
                days: resolvedMonth.days,
                ...(resolvedMonth.daysPartial ? { daysPartial: true } : {})
            }
        });
    }

    // Overview path: gather metadata across active + legacy shards, selectively unpacking only
    // wide-spanning / skewed-boundary / type-filtered chunks (strictly capped) so sparse tables
    // such as FriendLog never drop intermediate months or jump years.
    const [activeChunks, legacyChunks, activeHotMonths, legacyHotMonths] = await Promise.all([
        queryChunkMetadata(cfg.activeDb, cfg.activeArchiveTable, cfg.kindColumn, cfg.kindValues),
        legacyDb
            ? queryChunkMetadata(legacyDb, cfg.legacyArchiveTable, cfg.kindColumn, cfg.kindValues)
            : Promise.resolve([] as ChunkMetaRow[]),
        queryHotTableMonthSummaries(cfg.activeDb, cfg.hotTables, typeFilter),
        legacyDb ? queryHotTableMonthSummaries(legacyDb, cfg.hotTables, typeFilter) : Promise.resolve([])
    ]);

    const monthApproxCounts = new Map<string, number>();
    let earliestDay = '';
    let latestDay = '';

    const recordDayExtremes = (day: string) => {
        if (!day) return;
        if (!earliestDay || day < earliestDay) earliestDay = day;
        if (!latestDay || day > latestDay) latestDay = day;
    };

    const addSpanToMonths = (minIso: string, maxIso: string, rowCount: number) => {
        const minDay = utcIsoToLocalDay(minIso, tzOffsetMinutes, maxAllowedUtcMs);
        const maxDay = utcIsoToLocalDay(maxIso, tzOffsetMinutes, maxAllowedUtcMs);
        if (!minDay && !maxDay) return;
        const startDay = minDay || maxDay;
        const endDay = maxDay || minDay;
        recordDayExtremes(startDay);
        recordDayExtremes(endDay);

        const startMonth = startDay.slice(0, 7);
        const endMonth = endDay.slice(0, 7);
        const startIdx = parseMonthToIndex(startMonth);
        const endIdx = parseMonthToIndex(endMonth);
        const count = Math.max(1, Number(rowCount || 0));

        if (endIdx <= startIdx) {
            monthApproxCounts.set(startMonth, (monthApproxCounts.get(startMonth) ?? 0) + count);
            return;
        }
        const spanMonths = endIdx - startIdx + 1;
        if (spanMonths <= MAX_GAP_MONTHS_PER_CHUNK) {
            const perMonth = Math.max(1, Math.round(count / spanMonths));
            for (let idx = startIdx; idx <= endIdx; idx++) {
                const ym = monthIndexToStr(idx);
                monthApproxCounts.set(ym, (monthApproxCounts.get(ym) ?? 0) + perMonth);
            }
        } else {
            const half = Math.max(1, Math.round(count / 2));
            monthApproxCounts.set(startMonth, (monthApproxCounts.get(startMonth) ?? 0) + half);
            monthApproxCounts.set(endMonth, (monthApproxCounts.get(endMonth) ?? 0) + half);
        }
    };

    const taggedChunks: Array<TaggedChunkMeta & { maxMs: number }> = [
        ...activeChunks.map((c) => ({
            ...c,
            db: cfg.activeDb,
            archiveTable: cfg.activeArchiveTable,
            isLegacy: false,
            maxMs: parseHistoryTimestampMs(c.max_created_at)
        })),
        ...(legacyDb
            ? legacyChunks.map((c) => ({
                  ...c,
                  db: legacyDb,
                  archiveTable: cfg.legacyArchiveTable,
                  isLegacy: true,
                  maxMs: parseHistoryTimestampMs(c.max_created_at)
              }))
            : [])
    ].sort((a, b) => {
        if (Number.isFinite(a.maxMs) && Number.isFinite(b.maxMs) && a.maxMs !== b.maxMs) {
            return b.maxMs - a.maxMs;
        }
        return (
            String(b.max_created_at ?? '').localeCompare(String(a.max_created_at ?? '')) ||
            Number(b.id ?? 0) - Number(a.id ?? 0)
        );
    });

    const prefetchedTuples = new Map<string, unknown[][]>();
    const isFriendLog = scope === 'friendlog';
    const decodeBudget: ChunkDecodeBudget = isFriendLog
        ? { remainingChunks: MAX_FRIENDLOG_CHUNKS_TO_DECODE, remainingRowCost: MAX_FRIENDLOG_ROW_DECODE_COST }
        : { remainingChunks: MAX_REQUEST_CHUNK_DECODE_BUDGET, remainingRowCost: MAX_DEFAULT_ROW_DECODE_COST };
    const reserveChunks = 5;
    const reserveRowCost = isFriendLog ? 1000 : 1200;
    const overviewBudget: ChunkDecodeBudget = {
        remainingChunks: Math.max(1, decodeBudget.remainingChunks - reserveChunks),
        remainingRowCost: Math.max(800, decodeBudget.remainingRowCost - reserveRowCost)
    };

    if (typeFilter?.hasFilter) {
        const hasIncludeFilter = Boolean(typeFilter.includeSet && typeFilter.includeSet.size > 0);
        const validChunks = taggedChunks.filter((c) => Number.isFinite(c.id) && c.id > 0);
        const maxOverviewFilterChunks = isFriendLog
            ? typeFilter.hasUnknownOnlyInclude
                ? Math.min(4, overviewBudget.remainingChunks)
                : overviewBudget.remainingChunks
            : hasIncludeFilter
              ? Math.min(11, overviewBudget.remainingChunks)
              : Math.min(11, overviewBudget.remainingChunks);
        const pickedFiltered = takeChunksWithinBudget(validChunks, overviewBudget, maxOverviewFilterChunks, true);
        const filteredInspect = pickedFiltered.selected;
        const overflowFiltered = validChunks.slice(filteredInspect.length);

        await fetchAndParseChunkBatch(filteredInspect, prefetchedTuples, decodeBudget);
        for (const c of filteredInspect) {
            const tuples = prefetchedTuples.get(chunkCacheKey(c.archiveTable, c.isLegacy, c.id)) ?? [];
            for (const tuple of tuples) {
                if (!Array.isArray(tuple)) continue;
                if (!matchesFriendLogType(String(tuple[1] ?? ''), typeFilter)) continue;
                const localDay = utcIsoToLocalDay(String(tuple[0] ?? ''), tzOffsetMinutes, maxAllowedUtcMs);
                if (!localDay) continue;
                recordDayExtremes(localDay);
                const ym = localDay.slice(0, 7);
                monthApproxCounts.set(ym, (monthApproxCounts.get(ym) ?? 0) + 1);
            }
        }

        // For exclude-only filters (e.g. hideUnfriends = true), keep older chunks past the decode cap
        // in overview months via span summaries so legacy history years are never silently truncated.
        if (!hasIncludeFilter && overflowFiltered.length > 0) {
            for (const c of overflowFiltered) {
                addSpanToMonths(c.min_created_at, c.max_created_at, c.row_count);
            }
        }
    } else {
        // Determine the newest non-future month so recent 2-month FriendLog chunks prioritize exact tuple counting
        // ahead of older (>12m / skewed) Tier-0 wide chunks and never fall back to half/half smearing.
        let newestValidMonthIdx = -1;
        for (const c of taggedChunks) {
            const dMax = utcIsoToLocalDay(c.max_created_at, tzOffsetMinutes, maxAllowedUtcMs);
            if (dMax) {
                newestValidMonthIdx = Math.max(newestValidMonthIdx, parseMonthToIndex(dMax.slice(0, 7)));
            }
        }
        for (const h of [...activeHotMonths, ...legacyHotMonths]) {
            const dMax = utcIsoToLocalDay(h.max_at, tzOffsetMinutes, maxAllowedUtcMs);
            if (dMax) {
                newestValidMonthIdx = Math.max(newestValidMonthIdx, parseMonthToIndex(dMax.slice(0, 7)));
            }
        }

        const wideCandidates: Array<{
            chunk: TaggedChunkMeta;
            tier: number;
            spanMonths: number;
            row_count?: number;
        }> = [];
        for (const c of taggedChunks) {
            const minDay = utcIsoToLocalDay(c.min_created_at, tzOffsetMinutes, maxAllowedUtcMs);
            const maxDay = utcIsoToLocalDay(c.max_created_at, tzOffsetMinutes, maxAllowedUtcMs);
            const spanMonths =
                minDay && maxDay
                    ? parseMonthToIndex(maxDay.slice(0, 7)) - parseMonthToIndex(minDay.slice(0, 7)) + 1
                    : Infinity;
            const singleMonthOrNonFriendLog2m =
                minDay && maxDay && (spanMonths <= 1 || (!isFriendLog && spanMonths <= 2));
            if (singleMonthOrNonFriendLog2m) {
                addSpanToMonths(c.min_created_at, c.max_created_at, c.row_count);
            } else if (Number.isFinite(c.id) && c.id > 0) {
                // Tier -1 (friendlog only): recent 2-month chunks touching newest 2 months so sparse current month counts never smear (e.g. 118/2=59).
                // Tier 0: skewed/dirty bounds or >12m sparse chunks that would drop years if left uninspected.
                // Tier 1: multi-month chunks (3..12m, or older 2m for friendlog) sorted newest first.
                const isRecent2mFriendLog =
                    isFriendLog &&
                    Boolean(minDay && maxDay) &&
                    spanMonths === 2 &&
                    newestValidMonthIdx >= 0 &&
                    newestValidMonthIdx - parseMonthToIndex(maxDay.slice(0, 7)) <= 1;
                const tier = isRecent2mFriendLog
                    ? -1
                    : !minDay || !maxDay || spanMonths > MAX_GAP_MONTHS_PER_CHUNK
                      ? 0
                      : 1;
                wideCandidates.push({ chunk: c, tier, spanMonths, row_count: c.row_count });
            } else {
                addSpanToMonths(c.min_created_at, c.max_created_at, c.row_count);
            }
        }

        wideCandidates.sort(
            (a, b) =>
                a.tier - b.tier ||
                compareHistoryTimestamps(String(b.chunk.max_created_at ?? ''), String(a.chunk.max_created_at ?? '')) ||
                b.spanMonths - a.spanMonths ||
                Number(b.chunk.id ?? 0) - Number(a.chunk.id ?? 0)
        );
        const maxWideChunks = isFriendLog ? overviewBudget.remainingChunks : MAX_OVERVIEW_WIDE_CHUNKS_TO_DECODE;
        const pickedWide = takeChunksWithinBudget(wideCandidates, overviewBudget, maxWideChunks, true);
        const toInspect = pickedWide.selected.map((item) => item.chunk);
        const overflowWide = wideCandidates.slice(toInspect.length).map((item) => item.chunk);
        await fetchAndParseChunkBatch(toInspect, prefetchedTuples, decodeBudget);
        for (const c of toInspect) {
            const tuples = prefetchedTuples.get(chunkCacheKey(c.archiveTable, c.isLegacy, c.id)) ?? [];
            if (tuples.length === 0) {
                addSpanToMonths(c.min_created_at, c.max_created_at, c.row_count);
                continue;
            }
            for (const tuple of tuples) {
                if (!Array.isArray(tuple)) continue;
                const localDay = utcIsoToLocalDay(String(tuple[0] ?? ''), tzOffsetMinutes, maxAllowedUtcMs);
                if (!localDay) continue;
                recordDayExtremes(localDay);
                const ym = localDay.slice(0, 7);
                monthApproxCounts.set(ym, (monthApproxCounts.get(ym) ?? 0) + 1);
            }
        }
        for (const c of overflowWide) {
            addSpanToMonths(c.min_created_at, c.max_created_at, c.row_count);
        }
    }

    for (const h of activeHotMonths) addSpanToMonths(h.min_at, h.max_at, h.cnt);
    for (const h of legacyHotMonths) addSpanToMonths(h.min_at, h.max_at, h.cnt);

    let months = Array.from(monthApproxCounts.entries())
        .map(([month, approxRows]) => ({ month, approxRows }))
        .sort((a, b) => b.month.localeCompare(a.month));

    const sources = [
        {
            db: cfg.activeDb,
            archiveTable: cfg.activeArchiveTable,
            isLegacy: false,
            chunks: activeChunks,
            hotTables: cfg.hotTables
        }
    ];
    if (legacyDb) {
        sources.push({
            db: legacyDb,
            archiveTable: cfg.legacyArchiveTable,
            isLegacy: true,
            chunks: legacyChunks,
            hotTables: cfg.hotTables
        });
    }

    let activeMonth = months[0]?.month ?? '';
    let days: string[] = [];
    let daysPartial = false;
    if (months.length > 0) {
        const emptyPhantomMonths = new Set<string>();
        const maxFallbackTries = Math.min(months.length, 3);
        const maxMonthChunksLimit = isFriendLog ? MAX_FRIENDLOG_CHUNKS_TO_DECODE : MAX_CHUNKS_TO_DECODE_PER_REQUEST;
        for (let i = 0; i < maxFallbackTries; i++) {
            const candidateMonth = months[i]!.month;
            const resolved = await resolveExactDaysForMonth(
                candidateMonth,
                tzOffsetMinutes,
                sources,
                maxAllowedUtcMs,
                typeFilter,
                prefetchedTuples,
                decodeBudget,
                maxMonthChunksLimit
            );
            if (resolved.days.length > 0) {
                activeMonth = candidateMonth;
                days = resolved.days;
                daysPartial = resolved.daysPartial;
                break;
            }
            if (resolved.daysPartial) {
                // Budget exhaustion prevented checking all chunks in this month; keep it intact and mark partial
                // so the client fetches `?month=...` on demand instead of deleting a legitimate recorded month.
                activeMonth = candidateMonth;
                days = [];
                daysPartial = true;
                break;
            }
            emptyPhantomMonths.add(candidateMonth);
        }
        if (emptyPhantomMonths.size > 0) {
            months = months.filter((m) => !emptyPhantomMonths.has(m.month));
            if (days.length === 0) {
                activeMonth = months[0]?.month ?? '';
            }
        }
        if (days.length > 0) {
            const newestResolved = days[days.length - 1]!;
            if (!latestDay || newestResolved > latestDay) latestDay = newestResolved;
        }
    }

    return Response.json({
        ok: true,
        data: {
            scope,
            months,
            minMonth: months.length > 0 ? months[months.length - 1]!.month : '',
            maxMonth: months.length > 0 ? months[0]!.month : '',
            activeMonth,
            days,
            ...(daysPartial ? { daysPartial: true } : {}),
            latestDay: days.length > 0 ? days[days.length - 1]! : latestDay,
            earliestDay
        }
    });
}
