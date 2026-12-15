import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

vi.mock('../desktopBridge.js', () => ({
    initDesktopBridge: vi.fn()
}));

vi.mock('../../plugins/ui.js', () => ({
    prewarmUiLocale: vi.fn(),
    syncUiFromBootstrap: vi.fn()
}));

import { disconnectCloudHubWs, cloudFetch } from '../apiClient.js';
import { createVrcxStorageBridge } from '../appApiWeb.js';
import {
    bootstrapCache,
    clearBootstrapDomainDirty,
    isBootstrapSwrPreview,
    loadBootstrap,
    markBootstrapDomainDirty,
    onBootstrapBackgroundRefreshed,
    refreshBootstrapInBackground,
    resetBootstrapCache,
    scheduleConfigPatch,
    scheduleStoragePatch
} from '../bootstrapCache.js';
import { cloudState } from '../cloudState.js';
import { refreshCloudAuthAndBootstrap } from '../index.js';
import { createWebApiBridge } from '../webApiRemote.js';
import {
    clearUserScopedSwrCache,
    readCachedBootstrapSnapshot,
    readCachedSessionUser,
    readCachedUiPreferences,
    readCachedWebApiEntries,
    resetWebSwrCacheHandleForTest,
    schedulePersistWebApiEntries,
    writeCachedBootstrapSnapshot,
    writeCachedSessionUser,
    writeCachedTablePage,
    writeCachedUiPreferences
} from '../webSwrCache.js';

function createMemoryIndexedDbMock() {
    const store = new Map();
    const db = {
        objectStoreNames: {
            contains: (name) => name === 'kv'
        },
        createObjectStore: () => ({}),
        close: () => {},
        onversionchange: null,
        transaction: () => {
            const tx = {
                oncomplete: null,
                onerror: null,
                onabort: null,
                objectStore: () => {
                    let deleteScheduled = false;
                    return {
                        get: (key) => {
                            const raw = store.get(key);
                            const req = {
                                result: raw !== undefined ? structuredClone(raw) : undefined,
                                onsuccess: null,
                                onerror: null
                            };
                            queueMicrotask(() => req.onsuccess?.({ target: req }));
                            return req;
                        },
                        put: (val, key) => {
                            const req = { onsuccess: null, onerror: null };
                            store.set(key, structuredClone(val));
                            queueMicrotask(() => {
                                req.onsuccess?.({ target: req });
                                tx.oncomplete?.();
                            });
                            return req;
                        },
                        getAllKeys: () => {
                            const req = { result: Array.from(store.keys()), onsuccess: null, onerror: null };
                            queueMicrotask(() => {
                                req.onsuccess?.({ target: req });
                                if (!deleteScheduled) {
                                    tx.oncomplete?.();
                                }
                            });
                            return req;
                        },
                        delete: (key) => {
                            deleteScheduled = true;
                            store.delete(key);
                            queueMicrotask(() => tx.oncomplete?.());
                        },
                        clear: () => {
                            store.clear();
                            queueMicrotask(() => tx.oncomplete?.());
                        }
                    };
                }
            };
            return tx;
        }
    };
    const factory = {
        open: () => {
            const req = { result: db, onupgradeneeded: null, onsuccess: null, onerror: null, onblocked: null };
            queueMicrotask(() => {
                req.onupgradeneeded?.({ target: req });
                req.onsuccess?.({ target: req });
            });
            return req;
        }
    };
    return { store, factory };
}

class MockWebSocket {
    static CONNECTING = 0;
    static OPEN = 1;
    static CLOSING = 2;
    static CLOSED = 3;
    constructor() {
        this.readyState = MockWebSocket.CONNECTING;
    }
    close() {
        this.readyState = MockWebSocket.CLOSED;
    }
}

function jsonResp(data, status = 200) {
    return new Response(JSON.stringify({ ok: true, data }), {
        status,
        headers: { 'Content-Type': 'application/json' }
    });
}

describe('Web SWR integration: webApiRemote, bootstrapCache, ipc-web, and Storage.Clear', () => {
    /** @type {Map<string, any>} */
    let mockStore;

    beforeEach(() => {
        resetWebSwrCacheHandleForTest();
        resetBootstrapCache();
        const mock = createMemoryIndexedDbMock();
        mockStore = mock.store;
        vi.stubGlobal('indexedDB', mock.factory);
        vi.stubGlobal('WebSocket', MockWebSocket);
        cloudState.authenticated = true;
        cloudState.subject = 'sub_alice';
        cloudState.authMode = 'passphrase';
        cloudState.primaryAuthenticated = true;
        cloudState.requiresTotp = false;
        cloudState.totpVerified = true;
        cloudState.wsAgentsOnline = [];
        cloudState.cloudFallbackAllowed = true;
        cloudState.webSyncIntervalSeconds = 300;
        cloudState.uiPreferences = { themeMode: '', themeColor: '', appLanguage: '' };
    });

    afterEach(() => {
        disconnectCloudHubWs();
        vi.useRealTimers();
        vi.unstubAllGlobals();
        vi.restoreAllMocks();
        resetWebSwrCacheHandleForTest();
        resetBootstrapCache();
        window.localStorage?.clear?.();
    });

    it('persists non-volatile VRChat GETs, excludes all /auth* variants, trims persisted limits, and prevents 401 debounce write-back', async () => {
        const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (url, init) => {
            const path = String(url);
            if (path === '/api/vrc/execute') {
                const body = JSON.parse(String(init.body));
                return jsonResp({
                    route: 'cloud_direct',
                    status: 200,
                    data: JSON.stringify({ echoedUrl: body.url, ok: true })
                });
            }
            if (path === '/api/bootstrap?part=core') {
                return new Response(JSON.stringify({ ok: false, error: 'Unauthorized' }), { status: 401 });
            }
            if (path === '/api/auth/me') {
                return jsonResp({ authenticated: false, subject: '' });
            }
            throw new Error(`Unexpected path: ${path}`);
        });

        const bridgeA = createWebApiBridge();

        // Cacheable non-volatile world GET + forbidden /auth* trailing slash / 2FA variants
        await bridgeA.ExecuteJson(JSON.stringify({ url: 'https://api.vrchat.cloud/api/1/worlds/wrld_keep', method: 'GET' }));
        const configGet = JSON.stringify({ url: 'https://api.vrchat.cloud/api/1/config', method: 'GET' });
        const configResponse = await bridgeA.ExecuteJson(configGet);
        await bridgeA.ExecuteJson(JSON.stringify({ url: 'https://api.vrchat.cloud/api/1/auth/user/', method: 'GET' }));
        await bridgeA.ExecuteJson(
            JSON.stringify({ url: 'https://api.vrchat.cloud/api/1/auth/twofactorauth/totp/verify', method: 'GET' })
        );

        await new Promise((r) => setTimeout(r, 240));
        const persisted = await readCachedWebApiEntries('sub_alice');
        const keys = Object.keys(persisted);
        expect(keys.some((u) => u.includes('/worlds/wrld_keep'))).toBe(true);
        expect(keys.some((u) => u.includes('/api/1/auth/'))).toBe(false);
        const reopened = createWebApiBridge();
        await reopened.hydrateReadCache('sub_alice');
        fetchSpy.mockClear();
        expect(await reopened.ExecuteJson(configGet)).toBe(configResponse);
        expect(fetchSpy).not.toHaveBeenCalled();

        // Verify schedulePersistWebApiEntries enforces 250-entry & 128 KiB persistence caps
        const now = Date.now();
        const hugeMap = new Map();
        for (let i = 0; i < 265; i++) {
            hugeMap.set(`https://api.vrchat.cloud/api/1/worlds/wrld_${i}`, {
                expiresAt: now + 60_000,
                responseJson: JSON.stringify({ id: `wrld_${i}` }),
                tier: 'entity'
            });
        }
        hugeMap.set('https://api.vrchat.cloud/api/1/worlds/wrld_oversized', {
            expiresAt: now + 60_000,
            responseJson: 'x'.repeat(130 * 1024),
            tier: 'entity'
        });
        schedulePersistWebApiEntries('sub_alice', hugeMap);
        await new Promise((r) => setTimeout(r, 230));
        const trimmedPersisted = await readCachedWebApiEntries('sub_alice');
        expect(Object.keys(trimmedPersisted).length).toBeLessThanOrEqual(250);
        expect(trimmedPersisted['https://api.vrchat.cloud/api/1/worlds/wrld_oversized']).toBeUndefined();

        // Also verify defense-in-depth read filtering against expired / oversized / /auth* entries in IDB
        mockStore.set('web_api_get', {
            v: 1,
            subject: 'sub_alice',
            savedAt: now,
            entries: {
                'https://api.vrchat.cloud/api/1/worlds/wrld_260': {
                    expiresAt: now + 60_000,
                    responseJson: JSON.stringify({
                        status: 200,
                        message: JSON.stringify({ id: 'wrld_260' })
                    }),
                    tier: 'entity'
                },
                'https://api.vrchat.cloud/api/1/worlds/wrld_oversized': {
                    expiresAt: now + 60_000,
                    responseJson: 'x'.repeat(130 * 1024),
                    tier: 'entity'
                },
                'https://api.vrchat.cloud/api/1/worlds/wrld_expired': {
                    expiresAt: now - 10_000,
                    responseJson: JSON.stringify({ id: 'wrld_expired' }),
                    tier: 'entity'
                },
                'https://api.vrchat.cloud/api/1/auth/user/': {
                    expiresAt: now + 60_000,
                    responseJson: JSON.stringify({ secret: 'nope' }),
                    tier: 'entity'
                }
            }
        });

        const bridgeB = createWebApiBridge();
        await bridgeB.hydrateReadCache('sub_alice');
        fetchSpy.mockClear();

        // Hit hydrated world with zero network round-trip
        const cachedWorldRes = JSON.parse(
            await bridgeB.ExecuteJson(JSON.stringify({ url: 'https://api.vrchat.cloud/api/1/worlds/wrld_260', method: 'GET' }))
        );
        expect(cachedWorldRes.status).toBe(200);
        expect(JSON.parse(cachedWorldRes.message).id).toBe('wrld_260');
        expect(fetchSpy).not.toHaveBeenCalled();

        // Oversized, expired & /auth/user/ entries were skipped during read hydration -> must hit network
        await bridgeB.ExecuteJson(JSON.stringify({ url: 'https://api.vrchat.cloud/api/1/worlds/wrld_oversized', method: 'GET' }));
        expect(fetchSpy).toHaveBeenCalledTimes(1);

        // Schedule debounce write, then trigger 401 unauthorized BEFORE 180ms timer fires
        fetchSpy.mockClear();
        await bridgeB.ExecuteJson(
            JSON.stringify({ url: 'https://api.vrchat.cloud/api/1/worlds/wrld_pending_race', method: 'GET' })
        );
        // Simulate 401 triggering onCloudUnauthorized -> resetInMemoryCacheOnly (must NOT reschedule timer)
        await expect(cloudFetch('/api/bootstrap?part=core')).rejects.toThrow(/Cloud authentication required/);
        mockStore.delete('web_api_get');
        await clearUserScopedSwrCache();

        await new Promise((r) => setTimeout(r, 250));
        expect(mockStore.has('web_api_get')).toBe(false);
    });

    it('keeps bootstrapCache atomic when secondary parts fail and protects in-flight patches & dirty deleted domain keys during refresh', async () => {
        // 1. Atomic staging failure: core succeeds, storage always fails -> cloud configs not polluted
        vi.spyOn(globalThis, 'fetch').mockImplementation(async (url) => {
            const path = String(url);
            if (path === '/api/bootstrap?part=core') {
                return jsonResp({
                    part: 'core',
                    nextParts: ['storage'],
                    configs: { 'config:atomic_probe': 'should_not_commit' },
                    syncIntervalSeconds: 60
                });
            }
            if (path === '/api/bootstrap?part=storage') {
                return new Response(JSON.stringify({ ok: false, error: 'DB down' }), { status: 500 });
            }
            throw new Error(`Unexpected path: ${path}`);
        });

        await expect(loadBootstrap()).rejects.toThrow();
        expect(bootstrapCache.loaded).toBe(false);
        expect(bootstrapCache.configs['config:atomic_probe']).toBeUndefined();

        // 2. Full load succeeds, then local edits + dirty domain deletion protect against stale background refresh
        let callIndex = 0;
        vi.spyOn(globalThis, 'fetch').mockImplementation(async (url) => {
            const path = String(url);
            if (path === '/api/bootstrap?part=core') {
                callIndex++;
                if (callIndex === 1) {
                    return jsonResp({
                        part: 'core',
                        nextParts: ['storage', 'memos'],
                        configs: { 'config:vrcx_thememode': 'dark' },
                        syncIntervalSeconds: 60
                    });
                }
                return jsonResp({
                    part: 'core',
                    nextParts: ['storage', 'memos'],
                    configs: {
                        'config:vrcx_thememode': 'old-server-dark',
                        'config:fresh_from_server': 'yes'
                    },
                    syncIntervalSeconds: 60
                });
            }
            if (path === '/api/bootstrap?part=storage') {
                return jsonResp({
                    part: 'storage',
                    storage: { VRCX_savedPref: callIndex === 1 ? 'v1' : 'stale-server-v1' }
                });
            }
            if (path === '/api/bootstrap?part=memos') {
                return jsonResp({
                    part: 'memos',
                    memos:
                        callIndex === 1
                            ? [{ user_id: 'usr_del', edited_at: '2026-11-28', memo: 'old memo' }]
                            : [
                                  { user_id: 'usr_del', edited_at: '2026-11-28', memo: 'stale server memo' },
                                  { user_id: 'usr_keep', edited_at: '2026-11-29', memo: 'fresh memo' }
                              ]
                });
            }
            throw new Error(`Unexpected path: ${path}`);
        });

        await loadBootstrap();
        expect(bootstrapCache.memos.has('usr_del')).toBe(true);

        // Local delete of usr_del + dirty mark + pending/in-flight config & storage edits
        bootstrapCache.memos.delete('usr_del');
        markBootstrapDomainDirty('memos', 'usr_del');
        scheduleConfigPatch('config:vrcx_thememode', 'lookbook');
        scheduleStoragePatch('VRCX_savedPref', 'local-override');

        let refreshedCount = 0;
        const unsub = onBootstrapBackgroundRefreshed(() => {
            refreshedCount++;
        });

        const ok = await refreshBootstrapInBackground({ subject: 'sub_alice' });
        unsub();

        expect(ok).toBe(true);
        expect(refreshedCount).toBe(1);
        expect(bootstrapCache.configs['config:fresh_from_server']).toBe('yes');
        expect(bootstrapCache.configs['config:vrcx_thememode']).toBe('lookbook');
        expect(bootstrapCache.storage.VRCX_savedPref).toBe('local-override');
        expect(bootstrapCache.memos.has('usr_del')).toBe(false);
        expect(bootstrapCache.memos.get('usr_keep')?.memo).toBe('fresh memo');
    });

    it('hydrates cached bootstrap quickly during refreshCloudAuthAndBootstrap, wipes cache when unauthenticated, and clears IDB on Storage.Clear failure', async () => {
        writeCachedUiPreferences({ themeMode: 'archive', themeColor: 'blue', appLanguage: 'zh-CN' });
        await writeCachedBootstrapSnapshot('sub_alice', {
            configs: { 'config:vrcx_thememode': 'dark' },
            storage: { VRCX_lastUser: 'usr_1' }
        });
        await writeCachedSessionUser('sub_alice', { id: 'usr_1', displayName: 'Alice' });
        await writeCachedTablePage('sub_alice', 'feed', 'usr_1|20|default', {
            rows: [{ type: 'GPS' }],
            hasMore: false,
            historyExpanded: false
        });

        // Case 1: unauthenticated -> clearWebSwrCache wipes sensitive snapshots immediately
        vi.spyOn(globalThis, 'fetch').mockImplementation(async (url) => {
            if (String(url) === '/api/auth/me') {
                return jsonResp({ authenticated: false, subject: '' });
            }
            throw new Error(`Unexpected path: ${url}`);
        });

        await refreshCloudAuthAndBootstrap();
        expect(cloudState.authenticated).toBe(false);
        expect(await readCachedBootstrapSnapshot('sub_alice')).toBeNull();
        expect(await readCachedSessionUser('sub_alice', 'usr_1')).toBeNull();

        // Case 2: Storage.Clear() clears local SWR + UI prefs even when /api/storage/clear returns 507
        cloudState.authenticated = true;
        cloudState.subject = 'sub_alice';
        await writeCachedBootstrapSnapshot('sub_alice', { configs: { 'config:a': 'b' } });
        await writeCachedSessionUser('sub_alice', { id: 'usr_1', displayName: 'Alice' });
        vi.spyOn(globalThis, 'fetch').mockImplementation(async (url) => {
            if (String(url) === '/api/storage/clear') {
                return new Response(JSON.stringify({ ok: false, error: 'Storage full' }), { status: 507 });
            }
            return jsonResp({});
        });

        const storageBridge = createVrcxStorageBridge();
        await storageBridge.Clear().catch(() => {});

        expect(await readCachedBootstrapSnapshot('sub_alice')).toBeNull();
        expect(await readCachedSessionUser('sub_alice', 'usr_1')).toBeNull();
        expect(readCachedUiPreferences()).toBeNull();

        // Case 3: Warm authenticated reload returns quickly while background refresh updates in parallel
        await writeCachedBootstrapSnapshot('sub_alice', {
            configs: { 'config:vrcx_thememode': 'dark' },
            storage: {}
        });
        vi.spyOn(globalThis, 'fetch').mockImplementation(async (url) => {
            const path = String(url);
            if (path === '/api/auth/me') {
                return jsonResp({
                    authenticated: true,
                    subject: 'sub_alice',
                    authMode: 'passphrase',
                    primaryAuthenticated: true,
                    totpVerified: true,
                    uiPreferences: { themeMode: 'lookbook', themeColor: '', appLanguage: 'en' }
                });
            }
            if (path.startsWith('/api/bootstrap')) {
                return jsonResp({
                    part: 'core',
                    nextParts: [],
                    configs: { 'config:vrcx_thememode': 'lookbook' },
                    syncIntervalSeconds: 60
                });
            }
            return jsonResp({});
        });

        resetBootstrapCache();
        await refreshCloudAuthAndBootstrap();
        expect(bootstrapCache.loaded).toBe(true);
        // Wait for background refresh tick to settle cleanly
        await new Promise((r) => setTimeout(r, 20));
        expect(isBootstrapSwrPreview()).toBe(false);
        expect(bootstrapCache.configs['config:vrcx_thememode']).toBe('lookbook');
    });

    it('uses reference-counted dirty domain keys, replays missed refresh listeners on mount, and guards authenticated writes', async () => {
        // 1. Reference-counted dirty domain protection + replayLatest listener behavior
        let step = 0;
        vi.spyOn(globalThis, 'fetch').mockImplementation(async (url) => {
            const path = String(url);
            if (path === '/api/bootstrap?part=core') {
                step++;
                return jsonResp({
                    part: 'core',
                    nextParts: ['memos'],
                    configs: { 'config:vrcx_thememode': 'dark' },
                    syncIntervalSeconds: 60
                });
            }
            if (path === '/api/bootstrap?part=memos') {
                return jsonResp({
                    part: 'memos',
                    memos: [{ user_id: 'usr_rc', edited_at: '2026-11-29', memo: `server-memo-${step}` }]
                });
            }
            throw new Error(`Unexpected path: ${path}`);
        });

        await loadBootstrap();
        // Mark usr_rc dirty twice (simulating overlapping batch writes), delete locally, clear once -> still protected!
        bootstrapCache.memos.delete('usr_rc');
        markBootstrapDomainDirty('memos', 'usr_rc');
        markBootstrapDomainDirty('memos', 'usr_rc');
        clearBootstrapDomainDirty('memos', 'usr_rc');

        await refreshBootstrapInBackground({ subject: 'sub_alice' });
        expect(bootstrapCache.memos.has('usr_rc')).toBe(false);

        // Late-mounted listener with replayLatest: true fires once because backgroundRefreshVersion > 0
        let replayed = 0;
        const unsubReplay = onBootstrapBackgroundRefreshed(
            () => {
                replayed++;
            },
            { replayLatest: true }
        );
        await Promise.resolve();
        expect(replayed).toBe(1);
        unsubReplay();

        // Second clear brings ref-count to 0 -> next refresh restores server value cleanly
        clearBootstrapDomainDirty('memos', 'usr_rc');
        await refreshBootstrapInBackground({ subject: 'sub_alice' });
        expect(bootstrapCache.memos.get('usr_rc')?.memo).toBe('server-memo-3');

        // 2. Preserves safe /auth/permissions & /auth/user/friends?offline=true in IDB read filtering while stripping /auth/user/
        const now = Date.now();
        mockStore.set('web_api_get', {
            v: 1,
            subject: 'sub_alice',
            savedAt: now,
            entries: {
                'https://api.vrchat.cloud/api/1/auth/permissions': {
                    expiresAt: now + 60_000,
                    responseJson: JSON.stringify({ status: 200, message: '[]' }),
                    tier: 'static'
                },
                'https://api.vrchat.cloud/api/1/auth/user/friends?offline=true': {
                    expiresAt: now + 60_000,
                    responseJson: JSON.stringify({ status: 200, message: '[]' }),
                    tier: 'dynamic'
                },
                'https://api.vrchat.cloud/api/1/auth/user/': {
                    expiresAt: now + 60_000,
                    responseJson: JSON.stringify({ status: 200, message: '{"secret":1}' }),
                    tier: 'entity'
                }
            }
        });
        const filteredRead = await readCachedWebApiEntries('sub_alice');
        expect(filteredRead['https://api.vrchat.cloud/api/1/auth/permissions']).toBeDefined();
        expect(filteredRead['https://api.vrchat.cloud/api/1/auth/user/friends?offline=true']).toBeDefined();
        expect(filteredRead['https://api.vrchat.cloud/api/1/auth/user/']).toBeUndefined();

        // 3. Unauthenticated write invalidation must NOT schedule empty shell IDB write-back
        vi.spyOn(globalThis, 'fetch').mockImplementation(async (url) => {
            if (String(url) === '/api/vrc/execute') {
                return jsonResp({ route: 'cloud_direct', status: 200, data: '{}' });
            }
            return jsonResp({});
        });
        const bridgeC = createWebApiBridge();
        mockStore.delete('web_api_get');
        cloudState.authenticated = false;
        await bridgeC.ExecuteJson(
            JSON.stringify({ url: 'https://api.vrchat.cloud/api/1/userNotes', method: 'POST', body: '{}' })
        );
        await new Promise((r) => setTimeout(r, 230));
        expect(mockStore.has('web_api_get')).toBe(false);
    });
});
