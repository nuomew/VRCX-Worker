const DB_NAME = 'vrcx_web_swr_cache_v1';
const STORE_NAME = 'kv';
const SCHEMA_VERSION = 1;

const UI_PREFS_STORAGE_KEY = 'vrcx:web:ui-prefs:v1';
const BOOTSTRAP_CACHE_KEY = 'bootstrap';
const WEB_API_CACHE_KEY = 'web_api_get';
const SESSION_USER_KEY_PREFIX = 'session_user:';
const TABLE_PAGE_KEY_PREFIX = 'table_page:';

const MAX_BOOTSTRAP_AGE_MS = 7 * 24 * 60 * 60 * 1000;
const MAX_SESSION_USER_AGE_MS = 7 * 24 * 60 * 60 * 1000;
const MAX_TABLE_PAGE_AGE_MS = 7 * 24 * 60 * 60 * 1000;
const MAX_TABLE_PAGE_ROWS = 200;
const MAX_PERSISTED_WEB_API_ENTRIES = 250;
const MAX_PERSISTED_WEB_API_ENTRY_CHARS = 128 * 1024;
const WEB_API_PERSIST_DEBOUNCE_MS = 180;

const SENSITIVE_KEY_RE =
    /(passcode|passphrase|totp|2fa|twofactor|secret|password|cookie|token|credential|private[_-]?key|access[_-]?key|api[_-]?key|oauth|webhook|hmac|cipher|bearer|vault|jwt|backup[_-]?codes|session[_-]?id)/i;
const SAFE_CREDENTIAL_LIKE_KEYS = new Set([
    'config:lastuserloggedin',
    'lastuserloggedin',
    'vrcx_lastuser'
]);
const BUNDLE_STRIPPED_EXACT_KEYS = new Set(['vrcx_proxyserver', 'config:vrcx_proxyserver']);
const URL_WITH_USERINFO_RE = /^[a-z][a-z0-9+.-]*:\/\/[^/@\s]+:[^/@\s]+@/i;

let cacheEpoch = 0;
/** @type {Promise<IDBDatabase | null> | null} */
let dbPromise = null;
/** @type {Promise<void>} */
let pendingClearPromise = Promise.resolve();
/** @type {ReturnType<typeof setTimeout> | null} */
let webApiPersistTimer = null;
/** @type {Set<() => void>} */
const userScopedClearHooks = new Set();

/**
 * Registers an in-memory clear callback invoked whenever `clearUserScopedSwrCache` or
 * `clearWebSwrCache` clears user/session SWR entries.
 *
 * @param {() => void} listener
 * @returns {() => void}
 */
export function onUserScopedSwrClear(listener) {
    userScopedClearHooks.add(listener);
    return () => {
        userScopedClearHooks.delete(listener);
    };
}

function runUserScopedClearHooks() {
    for (const fn of userScopedClearHooks) {
        try {
            fn();
        } catch {
            // Ignore cleanup hook failures
        }
    }
}

function isSafeBrowserStorageAvailable() {
    try {
        return typeof window !== 'undefined' && typeof window.localStorage !== 'undefined';
    } catch {
        return false;
    }
}

function getIndexedDbFactory() {
    try {
        return typeof globalThis !== 'undefined' && globalThis.indexedDB ? globalThis.indexedDB : null;
    } catch {
        return null;
    }
}

function sanitizeNestedObject(value, seen = new WeakSet()) {
    if (value === null || value === undefined) return value;
    if (typeof value !== 'object') return value;
    if (seen.has(value)) return undefined;
    seen.add(value);
    if (Array.isArray(value)) {
        return value.map((item) => sanitizeNestedObject(item, seen));
    }
    /** @type {Record<string, any>} */
    const cleaned = {};
    for (const [k, v] of Object.entries(value)) {
        if (!k) continue;
        const lower = k.toLowerCase();
        if (!SAFE_CREDENTIAL_LIKE_KEYS.has(lower) && (SENSITIVE_KEY_RE.test(k) || /^auth/i.test(k))) {
            continue;
        }
        cleaned[k] = sanitizeNestedObject(v, seen);
    }
    return cleaned;
}

/**
 * Strips any plaintext password/cookie/API secret entries before writing a non-authoritative
 * browser SWR cache mirror.
 *
 * @param {Record<string, unknown> | null | undefined} input
 * @returns {Record<string, string>}
 */
export function sanitizeCachedBundleMap(input) {
    /** @type {Record<string, string>} */
    const out = {};
    if (!input || typeof input !== 'object' || Array.isArray(input)) {
        return out;
    }
    for (const [rawKey, rawVal] of Object.entries(input)) {
        const key = String(rawKey || '');
        if (!key) continue;
        const lower = key.toLowerCase();
        if (lower === 'config:savedcredentials' || lower === 'savedcredentials') {
            try {
                const parsed = JSON.parse(String(rawVal ?? '{}'));
                if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
                    for (const entry of Object.values(parsed)) {
                        if (!entry || typeof entry !== 'object') continue;
                        delete entry.cookies;
                        delete entry.loginParmas;
                        if (entry.loginParams && typeof entry.loginParams === 'object') {
                            entry.loginParams.password = '';
                            entry.loginParams.username = '';
                        }
                        if (entry.user && typeof entry.user === 'object') {
                            entry.user = sanitizeSessionUserSnapshot(entry.user) || { id: entry.user.id || '' };
                        }
                    }
                    out[key] = JSON.stringify(parsed);
                }
            } catch {
                // Skip malformed credential map
            }
            continue;
        }
        if (BUNDLE_STRIPPED_EXACT_KEYS.has(lower)) {
            continue;
        }
        if (!SAFE_CREDENTIAL_LIKE_KEYS.has(lower) && SENSITIVE_KEY_RE.test(lower)) {
            continue;
        }
        const strVal = typeof rawVal === 'string' ? rawVal : String(rawVal ?? '');
        if (URL_WITH_USERINFO_RE.test(strVal.trim())) {
            continue;
        }
        out[key] = strVal;
    }
    return out;
}

/**
 * Produces a credential-free `currentUser` UI snapshot safe for temporary browser SWR hydration.
 *
 * @param {Record<string, any> | null | undefined} user
 * @returns {Record<string, any> | null}
 */
export function sanitizeSessionUserSnapshot(user) {
    if (!user || typeof user !== 'object' || Array.isArray(user) || !user.id) {
        return null;
    }
    const cleaned = sanitizeNestedObject(user);
    if (!cleaned || typeof cleaned !== 'object' || !cleaned.id) {
        return null;
    }
    try {
        return JSON.parse(JSON.stringify(cleaned));
    } catch {
        return null;
    }
}

function openCacheDb() {
    const idb = getIndexedDbFactory();
    if (!idb) return Promise.resolve(null);
    if (dbPromise) return dbPromise;

    dbPromise = new Promise((resolve) => {
        try {
            const req = idb.open(DB_NAME, SCHEMA_VERSION);
            req.onupgradeneeded = () => {
                const db = req.result;
                if (!db.objectStoreNames.contains(STORE_NAME)) {
                    db.createObjectStore(STORE_NAME);
                }
            };
            req.onsuccess = () => {
                const db = req.result;
                db.onversionchange = () => {
                    try {
                        db.close();
                    } catch {
                        // Ignore close errors
                    }
                    dbPromise = null;
                };
                resolve(db);
            };
            req.onerror = () => {
                dbPromise = null;
                resolve(null);
            };
            req.onblocked = () => {
                resolve(null);
            };
        } catch {
            dbPromise = null;
            resolve(null);
        }
    });

    return dbPromise;
}

/**
 * @param {string} key
 * @returns {Promise<any>}
 */
async function idbGet(key) {
    await pendingClearPromise;
    const db = await openCacheDb();
    if (!db) return null;
    return new Promise((resolve) => {
        try {
            const tx = db.transaction(STORE_NAME, 'readonly');
            const store = tx.objectStore(STORE_NAME);
            const req = store.get(key);
            req.onsuccess = () => resolve(req.result ?? null);
            req.onerror = () => resolve(null);
        } catch {
            dbPromise = null;
            resolve(null);
        }
    });
}

/**
 * @param {string} key
 * @param {any} value
 * @param {number} epochAtStart
 * @returns {Promise<boolean>}
 */
async function idbSet(key, value, epochAtStart) {
    await pendingClearPromise;
    if (epochAtStart !== cacheEpoch) return false;
    const db = await openCacheDb();
    if (!db || epochAtStart !== cacheEpoch) return false;
    return new Promise((resolve) => {
        try {
            const tx = db.transaction(STORE_NAME, 'readwrite');
            const store = tx.objectStore(STORE_NAME);
            const req = store.put(value, key);
            req.onsuccess = () => resolve(true);
            req.onerror = () => resolve(false);
        } catch {
            dbPromise = null;
            resolve(false);
        }
    });
}

/**
 * @param {string[]} prefixes
 * @returns {Promise<void>}
 */
async function idbDeleteByPrefixes(prefixes) {
    const db = await openCacheDb();
    if (!db) return;
    await new Promise((resolve) => {
        try {
            const tx = db.transaction(STORE_NAME, 'readwrite');
            const store = tx.objectStore(STORE_NAME);
            const keysReq = store.getAllKeys();
            keysReq.onsuccess = () => {
                const keys = Array.isArray(keysReq.result) ? keysReq.result : [];
                for (const key of keys) {
                    const strKey = String(key);
                    if (prefixes.some((prefix) => strKey.startsWith(prefix))) {
                        store.delete(key);
                    }
                }
            };
            tx.oncomplete = () => resolve();
            tx.onerror = () => resolve();
            tx.onabort = () => resolve();
        } catch {
            dbPromise = null;
            resolve();
        }
    });
}

/**
 * Synchronously reads non-sensitive cached UI preferences (`themeMode`, `themeColor`, `appLanguage`)
 * so theme and active locale preload immediately in parallel with `/api/auth/me`.
 *
 * @returns {{ themeMode: string; themeColor: string; appLanguage: string } | null}
 */
export function readCachedUiPreferences() {
    if (!isSafeBrowserStorageAvailable()) return null;
    try {
        const raw = window.localStorage.getItem(UI_PREFS_STORAGE_KEY);
        if (!raw) return null;
        const parsed = JSON.parse(raw);
        if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return null;
        return {
            themeMode: typeof parsed.themeMode === 'string' ? parsed.themeMode : '',
            themeColor: typeof parsed.themeColor === 'string' ? parsed.themeColor : '',
            appLanguage: typeof parsed.appLanguage === 'string' ? parsed.appLanguage : ''
        };
    } catch {
        return null;
    }
}

/**
 * @param {{ themeMode?: string; themeColor?: string; appLanguage?: string }} prefs
 */
export function writeCachedUiPreferences(prefs) {
    if (!isSafeBrowserStorageAvailable() || !prefs || typeof prefs !== 'object') return;
    try {
        const prev = readCachedUiPreferences() || { themeMode: '', themeColor: '', appLanguage: '' };
        const next = {
            themeMode: typeof prefs.themeMode === 'string' && prefs.themeMode ? prefs.themeMode : prev.themeMode,
            themeColor: typeof prefs.themeColor === 'string' && prefs.themeColor ? prefs.themeColor : prev.themeColor,
            appLanguage:
                typeof prefs.appLanguage === 'string' && prefs.appLanguage ? prefs.appLanguage : prev.appLanguage,
            updatedAt: Date.now()
        };
        window.localStorage.setItem(UI_PREFS_STORAGE_KEY, JSON.stringify(next));
    } catch {
        // Ignore storage quota or private browsing errors
    }
}

/**
 * @param {string} subject
 * @returns {Promise<Record<string, any> | null>}
 */
export async function readCachedBootstrapSnapshot(subject) {
    const cleanSubject = String(subject || '').trim();
    if (!cleanSubject) return null;
    const entry = await idbGet(BOOTSTRAP_CACHE_KEY);
    if (!entry || typeof entry !== 'object') return null;
    if (entry.v !== SCHEMA_VERSION || entry.subject !== cleanSubject) {
        return null;
    }
    const ageMs = Date.now() - Number(entry.savedAt || 0);
    if (!Number.isFinite(ageMs) || ageMs < 0 || ageMs > MAX_BOOTSTRAP_AGE_MS) {
        return null;
    }
    return entry.payload && typeof entry.payload === 'object' ? entry.payload : null;
}

/**
 * @param {string} subject
 * @param {Record<string, any>} snapshot
 */
export async function writeCachedBootstrapSnapshot(subject, snapshot) {
    const cleanSubject = String(subject || '').trim();
    if (!cleanSubject || !snapshot || typeof snapshot !== 'object') return;
    const epochAtStart = cacheEpoch;

    const payload = {
        configs: sanitizeCachedBundleMap(snapshot.configs),
        storage: sanitizeCachedBundleMap(snapshot.storage),
        memos: Array.isArray(snapshot.memos) ? snapshot.memos : [],
        worldMemos: Array.isArray(snapshot.worldMemos) ? snapshot.worldMemos : [],
        avatarMemos: Array.isArray(snapshot.avatarMemos) ? snapshot.avatarMemos : [],
        notes: Array.isArray(snapshot.notes) ? snapshot.notes : [],
        favoriteFriends: Array.isArray(snapshot.favoriteFriends) ? snapshot.favoriteFriends : [],
        favoriteWorlds: Array.isArray(snapshot.favoriteWorlds) ? snapshot.favoriteWorlds : [],
        favoriteAvatars: Array.isArray(snapshot.favoriteAvatars) ? snapshot.favoriteAvatars : [],
        favoritePrints: Array.isArray(snapshot.favoritePrints) ? snapshot.favoritePrints : [],
        avatarTags: Array.isArray(snapshot.avatarTags) ? snapshot.avatarTags : [],
        moderations: Array.isArray(snapshot.moderations) ? snapshot.moderations : [],
        userProfiles: Array.isArray(snapshot.userProfiles) ? snapshot.userProfiles : [],
        friendPresenceTimes:
            snapshot.friendPresenceTimes && typeof snapshot.friendPresenceTimes === 'object'
                ? snapshot.friendPresenceTimes
                : {},
        statsCounters:
            snapshot.statsCounters && typeof snapshot.statsCounters === 'object' ? snapshot.statsCounters : {},
        r2Enabled: Boolean(snapshot.r2Enabled),
        b2Enabled: Boolean(snapshot.b2Enabled),
        syncIntervalSeconds: Number(snapshot.syncIntervalSeconds) || 60,
        webSyncIntervalSeconds: Number(snapshot.webSyncIntervalSeconds) || 300,
        agentStatus: snapshot.agentStatus && typeof snapshot.agentStatus === 'object' ? snapshot.agentStatus : null
    };

    try {
        const plainPayload = JSON.parse(JSON.stringify(payload));
        await idbSet(
            BOOTSTRAP_CACHE_KEY,
            {
                v: SCHEMA_VERSION,
                subject: cleanSubject,
                savedAt: Date.now(),
                payload: plainPayload
            },
            epochAtStart
        );
    } catch {
        // Ignore serialization or IDB write failures
    }
}

/**
 * @param {string} subject
 * @param {string} userId
 * @returns {Promise<Record<string, any> | null>}
 */
export async function readCachedSessionUser(subject, userId) {
    const cleanSubject = String(subject || '').trim();
    const cleanUserId = String(userId || '').trim();
    if (!cleanSubject || !cleanUserId) return null;
    const entry = await idbGet(`${SESSION_USER_KEY_PREFIX}${cleanUserId}`);
    if (!entry || typeof entry !== 'object') return null;
    if (entry.v !== SCHEMA_VERSION || entry.subject !== cleanSubject || entry.userId !== cleanUserId) {
        return null;
    }
    const ageMs = Date.now() - Number(entry.savedAt || 0);
    if (!Number.isFinite(ageMs) || ageMs < 0 || ageMs > MAX_SESSION_USER_AGE_MS) {
        return null;
    }
    return entry.user && typeof entry.user === 'object' ? entry.user : null;
}

/**
 * @param {string} subject
 * @param {Record<string, any>} user
 */
export async function writeCachedSessionUser(subject, user) {
    const cleanSubject = String(subject || '').trim();
    const sanitized = sanitizeSessionUserSnapshot(user);
    if (!cleanSubject || !sanitized?.id) return;
    const epochAtStart = cacheEpoch;
    await idbSet(
        `${SESSION_USER_KEY_PREFIX}${sanitized.id}`,
        {
            v: SCHEMA_VERSION,
            subject: cleanSubject,
            userId: sanitized.id,
            savedAt: Date.now(),
            user: sanitized
        },
        epochAtStart
    );
}

/**
 * @typedef {'static' | 'entity' | 'dynamic' | 'volatile'} WebApiCacheTier
 */

/**
 * @param {unknown} raw
 * @returns {WebApiCacheTier}
 */
function normalizeWebApiTier(raw) {
    if (raw === 'static' || raw === 'entity' || raw === 'dynamic' || raw === 'volatile') {
        return raw;
    }
    return 'entity';
}

/**
 * @param {string} subject
 * @returns {Promise<Record<string, { expiresAt: number; responseJson: string; tier: WebApiCacheTier }>>}
 */
export async function readCachedWebApiEntries(subject) {
    const cleanSubject = String(subject || '').trim();
    if (!cleanSubject) return {};
    const entry = await idbGet(WEB_API_CACHE_KEY);
    if (!entry || typeof entry !== 'object') return {};
    if (entry.v !== SCHEMA_VERSION || entry.subject !== cleanSubject || !entry.entries) {
        return {};
    }
    const now = Date.now();
    /** @type {Record<string, { expiresAt: number; responseJson: string; tier: WebApiCacheTier }>} */
    const active = {};
    for (const [k, item] of Object.entries(entry.entries)) {
        if (!item || typeof item !== 'object') continue;
        if (/\/api\/1\/auth(?:\/?(?:\?|$)|\/user(?:\/?(?:\?|$))|\/twofactor)/i.test(k)) continue;
        if (item.tier === 'volatile') continue;
        if (
            Number(item.expiresAt) > now &&
            typeof item.responseJson === 'string' &&
            item.responseJson.length <= MAX_PERSISTED_WEB_API_ENTRY_CHARS
        ) {
            active[k] = {
                expiresAt: Number(item.expiresAt),
                responseJson: item.responseJson,
                tier: normalizeWebApiTier(item.tier)
            };
        }
    }
    return active;
}

/**
 * Debounces persistence of in-memory WebApi read cache (`static` / `entity` / `dynamic`)
 * so repeated page opens skip redundant VRChat API round-trips.
 *
 * @param {string} subject
 * @param {Map<string, { expiresAt: number; responseJson: string; tier: string }>} cacheMap
 */
export function schedulePersistWebApiEntries(subject, cacheMap) {
    const cleanSubject = String(subject || '').trim();
    if (!cleanSubject || !(cacheMap instanceof Map)) return;
    const epochAtSchedule = cacheEpoch;
    if (webApiPersistTimer) {
        clearTimeout(webApiPersistTimer);
    }
    webApiPersistTimer = setTimeout(() => {
        webApiPersistTimer = null;
        if (epochAtSchedule !== cacheEpoch) return;
        const now = Date.now();
        /** @type {Array<[string, { expiresAt: number; responseJson: string; tier: string }]>} */
        const candidates = [];
        for (const [key, item] of cacheMap.entries()) {
            if (!item || item.expiresAt <= now) continue;
            if (item.tier === 'volatile') continue;
            if (typeof item.responseJson !== 'string' || item.responseJson.length > MAX_PERSISTED_WEB_API_ENTRY_CHARS) {
                continue;
            }
            candidates.push([key, { expiresAt: item.expiresAt, responseJson: item.responseJson, tier: item.tier }]);
        }
        const trimmed = candidates.slice(-MAX_PERSISTED_WEB_API_ENTRIES);
        /** @type {Record<string, { expiresAt: number; responseJson: string; tier: string }>} */
        const entries = {};
        for (const [k, v] of trimmed) {
            entries[k] = v;
        }
        void idbSet(
            WEB_API_CACHE_KEY,
            {
                v: SCHEMA_VERSION,
                subject: cleanSubject,
                savedAt: now,
                entries
            },
            epochAtSchedule
        );
    }, WEB_API_PERSIST_DEBOUNCE_MS);
}

/**
 * Reads a cached initial page of a history list (`feed`, `gamelog`, `friendlog`, `notification`).
 *
 * @param {string} subject
 * @param {string} tableName
 * @param {string} expectedSignature
 * @returns {Promise<{ rows: any[]; hasMore: boolean; historyExpanded: boolean } | null>}
 */
export async function readCachedTablePage(subject, tableName, expectedSignature) {
    const cleanSubject = String(subject || '').trim();
    const cleanTable = String(tableName || '').trim();
    if (!cleanSubject || !cleanTable) return null;
    const entry = await idbGet(`${TABLE_PAGE_KEY_PREFIX}${cleanTable}`);
    if (!entry || typeof entry !== 'object') return null;
    if (
        entry.v !== SCHEMA_VERSION ||
        entry.subject !== cleanSubject ||
        entry.signature !== expectedSignature ||
        !Array.isArray(entry.rows)
    ) {
        return null;
    }
    const ageMs = Date.now() - Number(entry.savedAt || 0);
    if (!Number.isFinite(ageMs) || ageMs < 0 || ageMs > MAX_TABLE_PAGE_AGE_MS) {
        return null;
    }
    return {
        rows: entry.rows,
        hasMore: Boolean(entry.hasMore),
        historyExpanded: Boolean(entry.historyExpanded)
    };
}

/**
 * Persists a sanitized first-page list slice for instant SWR rendering on subsequent page opens.
 *
 * @param {string} subject
 * @param {string} tableName
 * @param {string} signature
 * @param {{ rows: any[]; hasMore: boolean; historyExpanded?: boolean }} payload
 */
export async function writeCachedTablePage(subject, tableName, signature, payload) {
    const cleanSubject = String(subject || '').trim();
    const cleanTable = String(tableName || '').trim();
    if (!cleanSubject || !cleanTable || !Array.isArray(payload?.rows)) return;
    const epochAtStart = cacheEpoch;
    try {
        const slicedRows = JSON.parse(JSON.stringify(payload.rows.slice(0, MAX_TABLE_PAGE_ROWS)));
        await idbSet(
            `${TABLE_PAGE_KEY_PREFIX}${cleanTable}`,
            {
                v: SCHEMA_VERSION,
                subject: cleanSubject,
                signature,
                savedAt: Date.now(),
                rows: slicedRows,
                hasMore: Boolean(payload.hasMore),
                historyExpanded: Boolean(payload.historyExpanded)
            },
            epochAtStart
        );
    } catch {
        // Ignore serialization errors
    }
}

/**
 * Shared SWR helper for default unsearched history tables (`feed`, `gamelog`, `friendlog`, `notification`).
 * Immediately populates cached rows if the caller's epoch is still current and browser IndexedDB holds
 * a matching snapshot for this `subject` + `userId` + `pageSize` + active filters.
 *
 * @param {{
 *     subject: string;
 *     tableName: string;
 *     signature: string;
 *     isStaleEpoch: () => boolean;
 *     onHit: (cached: { rows: any[]; hasMore: boolean; historyExpanded: boolean }) => void;
 * }} opts
 * @returns {Promise<boolean>}
 */
export async function hydrateHistoryTableFromSwr(opts) {
    const cleanSubject = String(opts?.subject || '').trim();
    if (!cleanSubject || !opts?.tableName || !opts?.signature) return false;
    const cached = await readCachedTablePage(cleanSubject, opts.tableName, opts.signature);
    if (!cached || opts.isStaleEpoch()) return false;
    opts.onHit(cached);
    return true;
}

/**
 * Clears VRChat-user-scoped caches (`session_user`, `web_api_get`, `table_page`)
 * on VRChat logout/account switch while preserving worker-gate UI preferences.
 */
export async function clearUserScopedSwrCache() {
    cacheEpoch += 1;
    if (webApiPersistTimer) {
        clearTimeout(webApiPersistTimer);
        webApiPersistTimer = null;
    }
    runUserScopedClearHooks();
    const task = pendingClearPromise.then(() =>
        idbDeleteByPrefixes([SESSION_USER_KEY_PREFIX, TABLE_PAGE_KEY_PREFIX, WEB_API_CACHE_KEY])
    );
    pendingClearPromise = task.catch(() => {});
    await task;
}

/**
 * Wipes all browser SWR IndexedDB entries (and optionally local UI preferences)
 * when cloud auth fails (`401`), Access session drops, or `VRCXStorage.Clear()` runs.
 *
 * @param {{ clearUiPrefs?: boolean }} [options]
 */
export async function clearWebSwrCache(options = {}) {
    cacheEpoch += 1;
    if (webApiPersistTimer) {
        clearTimeout(webApiPersistTimer);
        webApiPersistTimer = null;
    }
    runUserScopedClearHooks();
    if (options.clearUiPrefs && isSafeBrowserStorageAvailable()) {
        try {
            window.localStorage.removeItem(UI_PREFS_STORAGE_KEY);
        } catch {
            // Ignore localStorage cleanup errors
        }
    }
    const task = pendingClearPromise.then(async () => {
        const db = await openCacheDb();
        if (!db) return;
        await new Promise((resolve) => {
            try {
                const tx = db.transaction(STORE_NAME, 'readwrite');
                const store = tx.objectStore(STORE_NAME);
                store.clear();
                tx.oncomplete = () => resolve();
                tx.onerror = () => resolve();
                tx.onabort = () => resolve();
            } catch {
                dbPromise = null;
                resolve();
            }
        });
    });
    pendingClearPromise = task.catch(() => {});
    await task;
}

export function resetWebSwrCacheHandleForTest() {
    cacheEpoch += 1;
    if (webApiPersistTimer) {
        clearTimeout(webApiPersistTimer);
        webApiPersistTimer = null;
    }
    pendingClearPromise = Promise.resolve();
    dbPromise = null;
}
