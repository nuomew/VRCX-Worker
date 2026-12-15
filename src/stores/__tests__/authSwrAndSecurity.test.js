import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { nextTick, reactive } from 'vue';

const authMocks = vi.hoisted(() => ({
    watchState: null,
    toast: { dismiss: vi.fn(), error: vi.fn(), info: vi.fn(), success: vi.fn(), warning: vi.fn() },
    request: vi.fn(),
    authRequest: { getConfig: vi.fn(async () => ({ json: {} })) },
    runLoginSuccessFlow: vi.fn(),
    startup: vi.fn(async () => null),
    runLogoutFlow: vi.fn(async () => {}),
    runHandleAutoLoginFlow: vi.fn(async () => {}),
    getCurrentUser: vi.fn(),
    initWebsocket: vi.fn(),
    resetCloudDatabaseState: vi.fn(),
    modalStore: { prompt: vi.fn(), otpPrompt: vi.fn(async () => ({ ok: false })), confirm: vi.fn(), alert: vi.fn() },
    updateLoopStore: { setNextCurrentUserRefresh: vi.fn(), setIpcTimeout: vi.fn() },
    userStore: { currentUser: { id: '', displayName: '' }, setUserDialogVisible: vi.fn() },
    vrcxStore: { waitForDatabaseInit: vi.fn(async () => true) },
    generalSettingsStore: { autoLoginDelayEnabled: false, autoLoginDelaySeconds: 0 },
    advancedSettingsStore: {
        enablePrimaryPassword: false,
        setEnablePrimaryPassword: vi.fn(),
        setEnablePrimaryPasswordConfigRepository: vi.fn(),
        runAvatarAutoCleanup: vi.fn()
    },
    configMap: new Map(),
    configRepository: {
        getString: vi.fn(async (key, def = '') => authMocks.configMap.get(key) ?? def),
        getBool: vi.fn(async (_k, def = false) => Boolean(def)),
        setString: vi.fn(async (key, val) => {
            authMocks.configMap.set(key, String(val));
        }),
        setBool: vi.fn(async () => {}),
        remove: vi.fn(async (key) => {
            authMocks.configMap.delete(key);
        })
    },
    webApiService: {
        clearCookies: vi.fn(async () => {}),
        getCookies: vi.fn(async () => []),
        setCookies: vi.fn(async () => {})
    },
    security: { encrypt: vi.fn((v) => v), decrypt: vi.fn((v) => v) }
}));

vi.mock('vue-sonner', () => ({ toast: authMocks.toast }));
vi.mock('noty', () => ({
    default: vi.fn().mockImplementation(function NotyStub() {
        this.show = vi.fn();
    })
}));
vi.mock('vue-i18n', () => ({ useI18n: () => ({ t: (k) => k }) }));
vi.mock('../../services/request', () => ({ request: (...args) => authMocks.request(...args) }));
vi.mock('../../api', () => ({ authRequest: authMocks.authRequest }));
vi.mock('../../ipc-web/apiClient.js', () => ({ cloudFetch: authMocks.startup }));
vi.mock('../../coordinators/authCoordinator', () => ({
    runLoginSuccessFlow: (...args) => authMocks.runLoginSuccessFlow(...args),
    runLogoutFlow: (...args) => authMocks.runLogoutFlow(...args)
}));
vi.mock('../../coordinators/authAutoLoginCoordinator', () => ({
    runHandleAutoLoginFlow: (...args) => authMocks.runHandleAutoLoginFlow(...args)
}));
vi.mock('../../coordinators/userCoordinator', () => ({
    getCurrentUser: (...args) => authMocks.getCurrentUser(...args)
}));
vi.mock('../../services/appConfig', () => ({
    AppDebug: {
        endpointDomain: 'https://api.vrchat.cloud/api/1',
        websocketDomain: 'wss://pipeline.vrchat.cloud',
        endpointDomainVrchat: 'https://vrchat.com',
        websocketDomainVrchat: 'wss://pubsub.vrchat.com',
        errorNoty: null
    }
}));
vi.mock('../../shared/utils', () => ({ escapeTag: (v) => v }));
vi.mock('../../services/database', () => ({
    database: new Proxy(
        {},
        {
            get: (_t, prop) => (prop === '__esModule' ? false : vi.fn(async () => undefined))
        }
    )
}));
vi.mock('../../services/database/cloud/index.js', () => ({
    resetCloudDatabaseState: (...args) => authMocks.resetCloudDatabaseState(...args)
}));
vi.mock('../../ipc-web/bootstrapCache.js', () => ({
    bootstrapCache: { configs: {}, storage: {} }
}));
vi.mock('../../services/security', () => ({ default: authMocks.security }));
vi.mock('../../services/webapi', () => ({ default: authMocks.webApiService }));
vi.mock('../../services/watchState', () => {
    const { reactive: vueReactive } = require('vue');
    authMocks.watchState = vueReactive({
        isLoggedIn: false,
        isFriendsLoaded: false,
        isFavoritesLoaded: false
    });
    return { watchState: authMocks.watchState };
});
vi.mock('../../services/config', () => ({ default: authMocks.configRepository }));
vi.mock('../../services/websocket', () => ({ initWebsocket: authMocks.initWebsocket, closeWebSocket: vi.fn() }));
vi.mock('../settings/advanced', () => ({ useAdvancedSettingsStore: () => authMocks.advancedSettingsStore }));
vi.mock('../settings/general', () => ({ useGeneralSettingsStore: () => authMocks.generalSettingsStore }));
vi.mock('../modal', () => ({ useModalStore: () => authMocks.modalStore }));
vi.mock('../updateLoop', () => ({ useUpdateLoopStore: () => authMocks.updateLoopStore }));
vi.mock('../user', () => ({ useUserStore: () => authMocks.userStore }));
vi.mock('../vrcx', () => ({ useVrcxStore: () => authMocks.vrcxStore }));
vi.mock('../activity', () => ({ useActivityStore: () => ({}) }));
vi.mock('worker-timers', () => ({ setTimeout: vi.fn() }));

import {
    cloudState,
    bumpAuthSessionEpoch,
    getAuthSessionEpoch,
    isSwrSessionRevalidating,
    isTwoFactorFallbackActive,
    setSwrSessionRevalidating,
    setTwoFactorFallbackActive
} from '../../ipc-web/cloudState.js';
import {
    readCachedSessionUser,
    resetWebSwrCacheHandleForTest,
    writeCachedSessionUser
} from '../../ipc-web/webSwrCache.js';
import { useAuthStore } from '../auth.js';

function createMemoryIndexedDbMock() {
    const store = new Map();
    const db = {
        objectStoreNames: { contains: (name) => name === 'kv' },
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
                    }
                })
            };
            return tx;
        }
    };
    return {
        store,
        factory: {
            open: () => {
                const req = { result: db, onupgradeneeded: null, onsuccess: null, onerror: null, onblocked: null };
                queueMicrotask(() => {
                    req.onupgradeneeded?.({ target: req });
                    req.onsuccess?.({ target: req });
                });
                return req;
            }
        }
    };
}

async function flushMicrotasks(ticks = 6) {
    for (let i = 0; i < ticks; i++) {
        await Promise.resolve();
    }
    await nextTick();
}

describe('auth store Web SWR fast mount, background 401/2FA fallback, and same-subject VRChat account switch', () => {
    let activePinia;

    beforeEach(() => {
        activePinia = createPinia();
        setActivePinia(activePinia);
        vi.clearAllMocks();
        authMocks.configMap.clear();
        resetWebSwrCacheHandleForTest();
        const mock = createMemoryIndexedDbMock();
        vi.stubGlobal('indexedDB', mock.factory);
        vi.stubGlobal('WEB', true);
        cloudState.authenticated = true;
        cloudState.startupViewerId = '';
        cloudState.subject = 'owner';
        authMocks.watchState.isLoggedIn = false;
        authMocks.watchState.isFriendsLoaded = false;
        authMocks.watchState.isFavoritesLoaded = false;
        authMocks.userStore.currentUser = { id: '', displayName: '' };
        setSwrSessionRevalidating(false);
        setTwoFactorFallbackActive(false);
    });

    afterEach(() => {
        activePinia?._e?.stop();
        vi.unstubAllGlobals();
        resetWebSwrCacheHandleForTest();
        setSwrSessionRevalidating(false);
        setTwoFactorFallbackActive(false);
    });

    it('restores static configuration and the cloud viewer without reloading the account or overwriting it', async () => {
        authMocks.configMap.set('lastUserLoggedIn', 'usr_alice');
        authMocks.startup.mockResolvedValueOnce({
            status: 'ready', syncedAt: '2026-12-14T01:00:00Z',
            viewer: { id: 'usr_alice', displayName: 'Alice' },
            friends: [{ user_id: 'usr_one' }, { user_id: 'usr_two' }],
            onlineFriends: [{ id: 'usr_one' }, { id: 'usr_new' }]
        });
        const store = useAuthStore();
        await store.autoLoginAfterMounted();
        expect(authMocks.startup).toHaveBeenCalledWith('/api/rss/startup');
        expect(authMocks.getCurrentUser).not.toHaveBeenCalled();
        expect(authMocks.authRequest.getConfig).toHaveBeenCalledTimes(1);
        const [viewer] = authMocks.runLoginSuccessFlow.mock.calls[0];
        expect(viewer.friends).toEqual(['usr_one', 'usr_two', 'usr_new']);
        authMocks.userStore.currentUser = viewer;
        authMocks.watchState.isLoggedIn = true;
        await flushMicrotasks();
        expect(store.takeCloudStartup(viewer.id)?.onlineFriends).toHaveLength(2);
        expect(store.takeCloudStartup(viewer.id)).toBeNull();
        expect(authMocks.configMap.has('savedCredentials')).toBe(false);
        bumpAuthSessionEpoch();
        authMocks.watchState.isLoggedIn = false;
        authMocks.configMap.set('lastUserLoggedIn', 'usr_new');
        await store.updateStoredUser(viewer);
        expect(authMocks.configMap.get('lastUserLoggedIn')).toBe('usr_new');
    });

    it('drops a startup response that crossed logout or two-factor authentication', async () => {
        authMocks.configMap.set('lastUserLoggedIn', 'usr_alice');
        authMocks.startup.mockImplementationOnce(async () => {
            bumpAuthSessionEpoch();
            return {
                status: 'ready', syncedAt: '2026-12-14T01:00:00Z', viewer: { id: 'usr_alice' },
                friends: [], onlineFriends: []
            };
        });
        const store = useAuthStore();
        await store.autoLoginAfterMounted();
        expect(authMocks.runLoginSuccessFlow).not.toHaveBeenCalled();
        expect(store.takeCloudStartup('usr_alice')).toBeNull();
    });

    it('does not restore an obsolete browser login after the cloud session ended', async () => {
        authMocks.configMap.set('lastUserLoggedIn', 'usr_alice');
        await writeCachedSessionUser('owner', { id: 'usr_alice', displayName: 'Alice' });
        authMocks.startup.mockResolvedValueOnce({ status: 'signed_out' });
        await useAuthStore().autoLoginAfterMounted();
        expect(authMocks.runLoginSuccessFlow).not.toHaveBeenCalled();
        expect(await readCachedSessionUser('owner', 'usr_alice')).toBeNull();
    });

    it('instantly runs login success flow from SWR session cache and runs full silent logout when background check gets 401', async () => {
        authMocks.configMap.set('lastUserLoggedIn', 'usr_alice');
        await writeCachedSessionUser('owner', { id: 'usr_alice', displayName: 'Alice' });

        let rejectUserCheck;
        authMocks.getCurrentUser.mockImplementationOnce(
            () =>
                new Promise((_res, rej) => {
                    rejectUserCheck = rej;
                })
        );

        const store = useAuthStore();
        await store.autoLoginAfterMounted();

        expect(authMocks.runLoginSuccessFlow).toHaveBeenCalledWith(
            expect.objectContaining({ id: 'usr_alice', displayName: 'Alice' }),
            { fromSwrCache: true }
        );
        expect(isSwrSessionRevalidating()).toBe(true);

        const err401 = new Error('Unauthorized');
        err401.status = 401;
        rejectUserCheck(err401);
        await flushMicrotasks();

        expect(authMocks.runLogoutFlow).toHaveBeenCalledWith({ silent: true, clearCookies: false });
        expect(isSwrSessionRevalidating()).toBe(false);
    });

    it('sets twoFactorFallbackActive, bumps epoch, resets cloud DB and wipes SWR cache when revalidation requires 2FA', async () => {
        await writeCachedSessionUser('owner', { id: 'usr_alice', displayName: 'Alice' });
        authMocks.watchState.isLoggedIn = true;
        const epochBefore = getAuthSessionEpoch();

        const store = useAuthStore();
        await store.handleCurrentUserUpdate({ requiresTwoFactorAuth: ['totp'] });

        expect(isTwoFactorFallbackActive()).toBe(true);
        expect(getAuthSessionEpoch()).toBeGreaterThan(epochBefore);
        expect(authMocks.watchState.isLoggedIn).toBe(false);
        expect(authMocks.resetCloudDatabaseState).toHaveBeenCalledWith({ clearUserVars: true });
        expect(await readCachedSessionUser('owner', 'usr_alice')).toBeNull();
        expect(authMocks.modalStore.otpPrompt).toHaveBeenCalled();
    });

    it('resets old VRChat account state before completing login when backend switches account under shared subject', async () => {
        authMocks.watchState.isLoggedIn = true;
        authMocks.userStore.currentUser = { id: 'usr_alice', displayName: 'Alice' };

        const store = useAuthStore();
        await store.handleCurrentUserUpdate({ id: 'usr_bob', displayName: 'Bob' });

        expect(authMocks.runLogoutFlow).toHaveBeenCalledWith({
            silent: true,
            clearCookies: false,
            clearLastUser: false
        });
        expect(authMocks.runLoginSuccessFlow).toHaveBeenCalledWith(
            expect.objectContaining({ id: 'usr_bob', displayName: 'Bob' })
        );
        expect(isTwoFactorFallbackActive()).toBe(false);
    });
});
