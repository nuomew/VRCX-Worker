import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
    bootstrapCache,
    hydrateBootstrapFromSwrCache,
    loadBootstrap,
    refreshBootstrapInBackground,
    resetBootstrapCache,
    scheduleConfigPatch,
    scheduleStoragePatch
} from '../bootstrapCache.js';
import { cloudState } from '../cloudState.js';
import {
    clearUserScopedSwrCache,
    clearWebSwrCache,
    hydrateHistoryTableFromSwr,
    onUserScopedSwrClear,
    readCachedBootstrapSnapshot,
    readCachedSessionUser,
    readCachedTablePage,
    readCachedUiPreferences,
    resetWebSwrCacheHandleForTest,
    sanitizeCachedBundleMap,
    sanitizeSessionUserSnapshot,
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
                objectStore: () => ({
                    get: (key) => {
                        const req = { result: store.get(key), onsuccess: null, onerror: null };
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
                        queueMicrotask(() => req.onsuccess?.({ target: req }));
                        return req;
                    },
                    delete: (key) => {
                        store.delete(key);
                        queueMicrotask(() => tx.oncomplete?.());
                    },
                    clear: () => {
                        store.clear();
                        queueMicrotask(() => tx.oncomplete?.());
                    }
                })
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

function jsonResp(data, status = 200) {
    return new Response(JSON.stringify({ ok: true, data }), {
        status,
        headers: { 'Content-Type': 'application/json' }
    });
}

describe('Web SWR cache security, subject isolation, and instant hydration', () => {
    /** @type {Map<string, any>} */
    let mockStore;

    beforeEach(() => {
        resetWebSwrCacheHandleForTest();
        resetBootstrapCache();
        const mock = createMemoryIndexedDbMock();
        mockStore = mock.store;
        vi.stubGlobal('indexedDB', mock.factory);
        cloudState.authenticated = true;
        cloudState.subject = 'sub_alice';
    });

    afterEach(() => {
        vi.unstubAllGlobals();
        vi.restoreAllMocks();
        resetWebSwrCacheHandleForTest();
        resetBootstrapCache();
        window.localStorage?.clear?.();
    });

    it('strips secrets/cookies/passwords while retaining safe UI config & session user fields', () => {
        const sanitizedBundle = sanitizeCachedBundleMap({
            'config:lastuserloggedin': 'usr_owner',
            'config:vrcx_thememode': 'lookbook',
            'config:savedcredentials': JSON.stringify({
                usr_owner: {
                    cookies: 'auth=secret_cookie_val',
                    loginParams: { username: 'alice', password: 'plaintext_password' }
                }
            }),
            VRCX_translationApiKey: 'sk-secret-key',
            adminPasscodeSecret: 'super-secret',
            'cloud:syncSecret': 'dev-secret'
        });

        expect(sanitizedBundle['config:lastuserloggedin']).toBe('usr_owner');
        expect(sanitizedBundle['config:vrcx_thememode']).toBe('lookbook');
        expect(sanitizedBundle.VRCX_translationApiKey).toBeUndefined();
        expect(sanitizedBundle.adminPasscodeSecret).toBeUndefined();
        expect(sanitizedBundle['cloud:syncSecret']).toBeUndefined();
        const creds = JSON.parse(sanitizedBundle['config:savedcredentials']);
        expect(creds.usr_owner.cookies).toBeUndefined();
        expect(creds.usr_owner.loginParams.password).toBe('');

        const sanitizedUser = sanitizeSessionUserSnapshot({
            id: 'usr_owner',
            displayName: 'Alice',
            authToken: 'vrchat-secret-token',
            secretKey: 'should-strip',
            friends: ['usr_1', 'usr_2'],
            status: 'active'
        });
        expect(sanitizedUser).toEqual({
            id: 'usr_owner',
            displayName: 'Alice',
            friends: ['usr_1', 'usr_2'],
            status: 'active'
        });
    });

    it('hydrates bootstrap from IndexedDB SWR cache on repeat visits and preserves pending edits during background sync', async () => {
        const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (url) => {
            const path = String(url);
            if (path === '/api/bootstrap?part=core') {
                return jsonResp({
                    part: 'core',
                    nextParts: ['storage'],
                    configs: {
                        'config:vrcx_thememode': 'dark',
                        'config:lastuserloggedin': 'usr_1'
                    },
                    syncIntervalSeconds: 60
                });
            }
            if (path === '/api/bootstrap?part=storage') {
                return jsonResp({
                    part: 'storage',
                    storage: { VRCX_lastUser: 'usr_1' }
                });
            }
            throw new Error(`Unexpected path: ${path}`);
        });

        await loadBootstrap();
        await new Promise((r) => setTimeout(r, 20));
        expect(bootstrapCache.loaded).toBe(true);
        expect(mockStore.has('bootstrap')).toBe(true);

        // Simulate browser reload with same authenticated subject -> instant cache hydration without fetch
        resetBootstrapCache();
        fetchSpy.mockClear();
        const hydrated = await hydrateBootstrapFromSwrCache('sub_alice');
        expect(hydrated).toBe(true);
        expect(bootstrapCache.loaded).toBe(true);
        expect(bootstrapCache.configs['config:vrcx_thememode']).toBe('dark');
        expect(fetchSpy).not.toHaveBeenCalled();

        // Different subject must NEVER see Alice's cached snapshot
        resetBootstrapCache();
        const crossUserHydrated = await hydrateBootstrapFromSwrCache('sub_bob');
        expect(crossUserHydrated).toBe(false);
        expect(bootstrapCache.loaded).toBe(false);

        // Restore Alice cache, make an unsynced local edit, then run background refresh returning stale server value
        await hydrateBootstrapFromSwrCache('sub_alice');
        scheduleConfigPatch('config:vrcx_thememode', 'lookbook');
        scheduleStoragePatch('VRCX_localDraft', 'unsaved-value');

        fetchSpy.mockImplementation(async (url) => {
            const path = String(url);
            if (path === '/api/bootstrap?part=core') {
                return jsonResp({
                    part: 'core',
                    nextParts: ['storage'],
                    configs: {
                        'config:vrcx_thememode': 'stale-dark',
                        'config:lastuserloggedin': 'usr_1',
                        'config:newServerKey': 'fresh-value'
                    },
                    syncIntervalSeconds: 60
                });
            }
            if (path === '/api/bootstrap?part=storage') {
                return jsonResp({
                    part: 'storage',
                    storage: { VRCX_lastUser: 'usr_1' }
                });
            }
            throw new Error(`Unexpected path: ${path}`);
        });

        const ok = await refreshBootstrapInBackground({ subject: 'sub_alice' });
        expect(ok).toBe(true);
        expect(bootstrapCache.configs['config:newServerKey']).toBe('fresh-value');
        expect(bootstrapCache.configs['config:vrcx_thememode']).toBe('lookbook');
        expect(bootstrapCache.storage.VRCX_localDraft).toBe('unsaved-value');
    });

    it('isolates session_user & table_page caches by subject and wipes all entries on clear/logout', async () => {
        writeCachedUiPreferences({ themeMode: 'archive', appLanguage: 'zh-CN' });
        await writeCachedSessionUser('sub_alice', { id: 'usr_1', displayName: 'Alice', status: 'join me' });
        await writeCachedTablePage('sub_alice', 'feed', 'usr_1|20|default', {
            rows: [{ type: 'GPS', displayName: 'FriendA' }],
            hasMore: true,
            historyExpanded: false
        });

        expect(readCachedUiPreferences()).toMatchObject({ themeMode: 'archive', appLanguage: 'zh-CN' });
        expect((await readCachedSessionUser('sub_alice', 'usr_1'))?.displayName).toBe('Alice');
        expect(await readCachedSessionUser('sub_bob', 'usr_1')).toBeNull();

        let appliedRows = [];
        const tableHit = await hydrateHistoryTableFromSwr({
            subject: 'sub_alice',
            tableName: 'feed',
            signature: 'usr_1|20|default',
            isStaleEpoch: () => false,
            onHit: (cached) => {
                appliedRows = cached.rows;
            }
        });
        expect(tableHit).toBe(true);
        expect(appliedRows).toHaveLength(1);

        // VRChat account logout clears user-scoped session & tables while keeping UI prefs
        await clearUserScopedSwrCache();
        expect(await readCachedSessionUser('sub_alice', 'usr_1')).toBeNull();
        const tableHitAfterLogout = await hydrateHistoryTableFromSwr({
            subject: 'sub_alice',
            tableName: 'feed',
            signature: 'usr_1|20|default',
            isStaleEpoch: () => false,
            onHit: () => {}
        });
        expect(tableHitAfterLogout).toBe(false);
        expect(readCachedUiPreferences()?.themeMode).toBe('archive');

        // Full cloud reset clears everything
        await clearWebSwrCache({ clearUiPrefs: true });
        expect(readCachedUiPreferences()).toBeNull();
    });

    it('keeps static build caching headers, lazy routes, and on-demand locale loading intact', () => {
        const repoRoot = resolve(import.meta.dirname, '../../..');
        const headersText = readFileSync(resolve(repoRoot, 'src/public/_headers'), 'utf8');
        expect(headersText).toContain('/assets/*');
        expect(headersText).toContain('! Cache-Control');
        expect(headersText).toContain('Cache-Control: public, max-age=31536000, immutable');
        expect(headersText).toContain('/index.html');
        expect(headersText).toContain('Cache-Control: no-cache, must-revalidate');

        const viteConfigText = readFileSync(resolve(repoRoot, 'src/vite.config.js'), 'utf8');
        expect(viteConfigText).toContain('createAssetFilenameResolver');
        expect(viteConfigText).toContain('excludeWebHeadersFromDesktop');
        expect(viteConfigText).toContain("const hashedSuffix = isWeb ? '-[hash]' : '';");
        expect(viteConfigText).toContain('`assets/[name]${hashedSuffix}[extname]`');
        expect(viteConfigText).toContain('`assets/fonts/[name]${hashedSuffix}[extname]`');
        expect(viteConfigText).not.toContain("return 'assets/[name][extname]'");

        const locIndexText = readFileSync(resolve(repoRoot, 'src/localization/index.js'), 'utf8');
        expect(locIndexText).not.toContain('eager: true');

        const routerText = readFileSync(resolve(repoRoot, 'src/plugins/router.js'), 'utf8');
        expect(routerText).toContain('() => import(');
        expect(routerText).not.toContain("import HotWorlds from './../views/Charts/components/HotWorlds.vue'");
    });

    it('deeply sanitizes extended credential/proxy/userinfo fields & legacy loginParmas recursively', () => {
        const sanitizedBundle = sanitizeCachedBundleMap({
            'config:vrcx_thememode': 'dark',
            VRCX_ProxyServer: 'http://alice:hunter2@proxy.internal:8080',
            'config:customwebhook': 'https://user:pass@discord.com/api/webhooks/123',
            passphraseVault: 'v',
            totpSeed: 's',
            '2faBackup': 'b',
            twofactorSecret: 'ts',
            sessionCookie: 'c',
            oauthAccessToken: 'o',
            private_key_pem: 'k',
            access_key_id: 'a',
            api_key_value: 'ak',
            hmacDigest: 'h',
            cipherKey: 'ck',
            bearerHeader: 'bh',
            jwtPayload: 'jp',
            backup_codes: 'bc',
            session_id: 'sid',
            'config:savedcredentials': JSON.stringify({
                usr_1: {
                    cookies: 'auth=leak',
                    loginParmas: { username: 'u1', password: 'pw1' },
                    loginParams: { username: 'u2', password: 'pw2' },
                    user: {
                        id: 'usr_1',
                        displayName: 'Bob',
                        authToken: 'secret-tok',
                        nested: { secretKey: 'nested-secret', safeFlag: true }
                    }
                }
            })
        });

        expect(sanitizedBundle['config:vrcx_thememode']).toBe('dark');
        for (const key of [
            'VRCX_ProxyServer',
            'config:customwebhook',
            'passphraseVault',
            'totpSeed',
            '2faBackup',
            'twofactorSecret',
            'sessionCookie',
            'oauthAccessToken',
            'private_key_pem',
            'access_key_id',
            'api_key_value',
            'hmacDigest',
            'cipherKey',
            'bearerHeader',
            'jwtPayload',
            'backup_codes',
            'session_id'
        ]) {
            expect(sanitizedBundle[key]).toBeUndefined();
        }

        const creds = JSON.parse(sanitizedBundle['config:savedcredentials']);
        expect(creds.usr_1.cookies).toBeUndefined();
        expect(creds.usr_1.loginParmas).toBeUndefined();
        expect(creds.usr_1.loginParams.password).toBe('');
        expect(creds.usr_1.loginParams.username).toBe('');
        expect(creds.usr_1.user).toEqual({
            id: 'usr_1',
            displayName: 'Bob',
            nested: { safeFlag: true }
        });

        const deepUser = sanitizeSessionUserSnapshot({
            id: 'usr_2',
            displayName: 'Carol',
            authState: 'secret',
            cookie: 'auth=1',
            profile: {
                bio: 'hello',
                webhookUrl: 'secret-hook',
                tokens: [{ token: 't', label: 'drop-entire-key' }],
                items: [{ token: 't', label: 'ok' }]
            }
        });
        expect(deepUser).toEqual({
            id: 'usr_2',
            displayName: 'Carol',
            profile: {
                bio: 'hello',
                items: [{ label: 'ok' }]
            }
        });
    });

    it('enforces 7-day TTL expiry, 200-row table page truncation, and stale-epoch skip', async () => {
        const eightDaysAgo = Date.now() - 8 * 24 * 60 * 60 * 1000;
        await writeCachedBootstrapSnapshot('sub_alice', { configs: { a: '1' } });
        mockStore.get('bootstrap').savedAt = eightDaysAgo;
        expect(await readCachedBootstrapSnapshot('sub_alice')).toBeNull();

        await writeCachedSessionUser('sub_alice', { id: 'usr_1', displayName: 'Alice' });
        mockStore.get('session_user:usr_1').savedAt = eightDaysAgo;
        expect(await readCachedSessionUser('sub_alice', 'usr_1')).toBeNull();

        const manyRows = Array.from({ length: 245 }, (_, idx) => ({ id: idx, type: 'GPS' }));
        await writeCachedTablePage('sub_alice', 'feed', 'sig_1', {
            rows: manyRows,
            hasMore: true,
            historyExpanded: true
        });
        const cachedPage = await readCachedTablePage('sub_alice', 'feed', 'sig_1');
        expect(cachedPage.rows).toHaveLength(200);
        expect(cachedPage.rows[0].id).toBe(0);
        expect(cachedPage.rows[199].id).toBe(199);

        let hitCalled = false;
        const skipped = await hydrateHistoryTableFromSwr({
            subject: 'sub_alice',
            tableName: 'feed',
            signature: 'sig_1',
            isStaleEpoch: () => true,
            onHit: () => {
                hitCalled = true;
            }
        });
        expect(skipped).toBe(false);
        expect(hitCalled).toBe(false);

        mockStore.get('table_page:feed').savedAt = eightDaysAgo;
        expect(await readCachedTablePage('sub_alice', 'feed', 'sig_1')).toBeNull();
    });

    it('waits for pending clear before serving idbGet reads and fires onUserScopedSwrClear listeners', async () => {
        resetWebSwrCacheHandleForTest();
        const delayedStore = new Map();
        const delayedDb = {
            objectStoreNames: { contains: (name) => name === 'kv' },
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
                                const req = {
                                    result: delayedStore.get(key),
                                    onsuccess: null,
                                    onerror: null
                                };
                                queueMicrotask(() => req.onsuccess?.({ target: req }));
                                return req;
                            },
                            put: (val, key) => {
                                const req = { onsuccess: null, onerror: null };
                                delayedStore.set(key, structuredClone(val));
                                queueMicrotask(() => {
                                    req.onsuccess?.({ target: req });
                                    tx.oncomplete?.();
                                });
                                return req;
                            },
                            getAllKeys: () => {
                                const req = {
                                    result: Array.from(delayedStore.keys()),
                                    onsuccess: null,
                                    onerror: null
                                };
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
                                setTimeout(() => {
                                    delayedStore.delete(key);
                                    tx.oncomplete?.();
                                }, 25);
                            },
                            clear: () => {
                                setTimeout(() => {
                                    delayedStore.clear();
                                    tx.oncomplete?.();
                                }, 25);
                            }
                        };
                    }
                };
                return tx;
            }
        };
        vi.stubGlobal('indexedDB', {
            open: () => {
                const req = {
                    result: delayedDb,
                    onupgradeneeded: null,
                    onsuccess: null,
                    onerror: null,
                    onblocked: null
                };
                queueMicrotask(() => {
                    req.onupgradeneeded?.({ target: req });
                    req.onsuccess?.({ target: req });
                });
                return req;
            }
        });

        await writeCachedSessionUser('sub_alice', { id: 'usr_race', displayName: 'RaceUser' });
        const listenerCalls = [];
        const unsub = onUserScopedSwrClear(() => listenerCalls.push('cleared'));

        const clearPromise = clearUserScopedSwrCache();
        const readDuringClear = await readCachedSessionUser('sub_alice', 'usr_race');
        await clearPromise;

        expect(readDuringClear).toBeNull();
        expect(listenerCalls).toEqual(['cleared']);

        unsub();
        await clearUserScopedSwrCache();
        expect(listenerCalls).toEqual(['cleared']);
    });
});
