import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { reactive, ref } from 'vue';

const resyncMocks = vi.hoisted(() => ({
    configMap: new Map(),
    memosRows: [],
    notesRows: [],
    syncFriendSearchIndex: vi.fn(),
    getThemeMode: vi.fn(async () => ({
        initThemeMode: resyncMocks.configMap.get('VRCX_themeMode') || 'system',
        isDarkMode: resyncMocks.configMap.get('VRCX_themeMode') === 'dark'
    }))
}));

vi.mock('vue-i18n', () => ({
    useI18n: () => ({ t: (k) => k, locale: ref('en') })
}));
vi.mock('vue-router', async (importOriginal) => {
    const actual = await importOriginal();
    return {
        ...actual,
        useRouter: () => ({ currentRoute: ref({ name: 'feed', params: {} }) })
    };
});
vi.mock('../../plugins', () => ({
    loadLocalizedStrings: vi.fn(async () => {}),
    resolveSystemLocale: vi.fn(() => 'en')
}));
vi.mock('../../shared/utils/base/ui', async (importOriginal) => {
    const actual = await importOriginal();
    return {
        ...actual,
        applyAppCjkFontPack: vi.fn(),
        applyAppFontFamily: vi.fn(),
        changeAppThemeStyle: vi.fn(),
        changeHtmlLangAttribute: vi.fn(),
        getThemeMode: resyncMocks.getThemeMode,
        setSystemIsDarkMode: vi.fn(),
        updateTrustColorClasses: vi.fn()
    };
});
vi.mock('../../services/config', () => ({
    default: {
        getString: vi.fn(async (k, def = '') => resyncMocks.configMap.get(k) ?? def),
        getBool: vi.fn(async (k, def = false) => {
            if (!resyncMocks.configMap.has(k)) return Boolean(def);
            const v = resyncMocks.configMap.get(k);
            return typeof v === 'boolean' ? v : v === 'true';
        }),
        getInt: vi.fn(async (k, def = 0) =>
            resyncMocks.configMap.has(k) ? Number(resyncMocks.configMap.get(k)) : Number(def ?? 0)
        ),
        getFloat: vi.fn(async (k, def = 0) =>
            resyncMocks.configMap.has(k) ? Number(resyncMocks.configMap.get(k)) : Number(def ?? 0)
        ),
        setString: vi.fn(async (k, v) => resyncMocks.configMap.set(k, String(v))),
        setBool: vi.fn(async (k, v) => resyncMocks.configMap.set(k, Boolean(v))),
        setInt: vi.fn(async (k, v) => resyncMocks.configMap.set(k, Number(v))),
        remove: vi.fn(async (k) => resyncMocks.configMap.delete(k))
    }
}));
vi.mock('../../services/database', () => ({
    database: {
        getAllUserMemos: vi.fn(async () => resyncMocks.memosRows),
        getAllUserNotes: vi.fn(async () => resyncMocks.notesRows),
        setUserMemo: vi.fn(async () => {}),
        deleteUserMemo: vi.fn(async () => {}),
        addUserNote: vi.fn(async () => {})
    }
}));
vi.mock('../../coordinators/searchIndexCoordinator', () => ({
    syncFriendSearchIndex: (...args) => resyncMocks.syncFriendSearchIndex(...args)
}));
vi.mock('../../services/watchState', () => ({
    watchState: reactive({ isLoggedIn: true, isFriendsLoaded: true, isFavoritesLoaded: true })
}));
vi.mock('../../api', () => ({
    instanceRequest: {},
    userRequest: { getUserNotes: vi.fn(async () => ({ json: [] })) },
    cosmeticsRequest: {},
    marketplaceRequest: {}
}));
vi.mock('../feed', () => ({
    useFeedStore: () => ({ feedTable: { pageSize: 20, pageSizeLinked: true } })
}));
vi.mock('../gameLog', () => ({
    useGameLogStore: () => ({ gameLogTable: { pageSize: 20, pageSizeLinked: true } })
}));
vi.mock('../vr', () => ({
    useVrStore: () => ({ updateVRConfigVars: vi.fn() })
}));
vi.mock('../ui', () => ({
    useUiStore: () => ({ setAppLanguage: vi.fn() })
}));
vi.mock('../modal', () => ({
    useModalStore: () => ({})
}));
vi.mock('../vrcxUpdater', () => ({
    useVRCXUpdaterStore: () => ({})
}));
vi.mock('../vrcx', () => ({
    useVrcxStore: () => ({})
}));
vi.mock('../instance', () => ({
    useInstanceStore: () => ({})
}));
vi.mock('../location', () => ({
    useLocationStore: () => ({})
}));
vi.mock('../friend', () => {
    const friends = new Map();
    return {
        useFriendStore: () => ({ friends })
    };
});

import configRepository from '../../services/config';
import { userRequest } from '../../api';
import { getAllUserMemos } from '../../coordinators/memoCoordinator.js';
import {
    hydrateBootstrapFromSwrCache,
    loadBootstrap,
    resetBootstrapCache
} from '../../ipc-web/bootstrapCache.js';
import { cloudState } from '../../ipc-web/cloudState.js';
import { resetWebSwrCacheHandleForTest, writeCachedBootstrapSnapshot } from '../../ipc-web/webSwrCache.js';
import { useAppearanceSettingsStore } from '../settings/appearance.js';
import { useGeneralSettingsStore } from '../settings/general.js';
import { useNotificationsSettingsStore } from '../settings/notifications.js';
import { useFriendStore } from '../friend.js';
import { useUserStore } from '../user.js';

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
                    }
                })
            };
            return tx;
        }
    };
    return {
        open: () => {
            const req = { result: db, onupgradeneeded: null, onsuccess: null, onerror: null, onblocked: null };
            queueMicrotask(() => {
                req.onupgradeneeded?.({ target: req });
                req.onsuccess?.({ target: req });
            });
            return req;
        }
    };
}

describe('Round 3 bootstrap background resync: Pinia settings refresh, SWR migration guard, and deleted memo/note cleanup', () => {
    let activePinia;

    beforeEach(() => {
        activePinia = createPinia();
        setActivePinia(activePinia);
        vi.clearAllMocks();
        resyncMocks.configMap.clear();
        resyncMocks.memosRows = [];
        resyncMocks.notesRows = [];
        resetWebSwrCacheHandleForTest();
        resetBootstrapCache();
        vi.stubGlobal('indexedDB', createMemoryIndexedDbMock());
        vi.stubGlobal('WEB', true);
        cloudState.authenticated = true;
        cloudState.subject = 'sub_alice';
    });

    afterEach(() => {
        cloudState.startupViewerId = '';
        activePinia?._e?.stop();
        vi.unstubAllGlobals();
        resetWebSwrCacheHandleForTest();
        resetBootstrapCache();
    });

    it('skips config migration writes during SWR preview and re-hydrates Pinia settings stores cleanly after live bootstrap completes', async () => {
        await writeCachedBootstrapSnapshot('sub_alice', { configs: { 'config:vrcx_thememode': 'dark' } });
        await hydrateBootstrapFromSwrCache('sub_alice');

        resyncMocks.configMap.set('VRCX_themeMode', 'dark');
        resyncMocks.configMap.set('VRCX_tablePageSize', 20);
        resyncMocks.configMap.set('VRCX_autoLoginDelayEnabled', false);

        const appearance = useAppearanceSettingsStore();
        const general = useGeneralSettingsStore();
        const notifications = useNotificationsSettingsStore();

        await appearance.initAppearanceSettings();
        await general.initGeneralSettings();
        expect(appearance.isDarkMode).toBe(true);
        // Must NOT trigger legacy config migration writes while still in SWR preview!
        expect(configRepository.setString).not.toHaveBeenCalled();
        expect(configRepository.remove).not.toHaveBeenCalled();

        // Simulate authoritative live bootstrap updating server settings
        vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
            new Response(
                JSON.stringify({
                    ok: true,
                    data: { part: 'core', nextParts: [], configs: {}, syncIntervalSeconds: 60 }
                }),
                { status: 200, headers: { 'Content-Type': 'application/json' } }
            )
        );
        await loadBootstrap();

        resyncMocks.configMap.set('VRCX_themeMode', 'light');
        resyncMocks.configMap.set('VRCX_tablePageSize', 50);
        resyncMocks.configMap.set('VRCX_autoLoginDelayEnabled', true);
        resyncMocks.configMap.set('VRCX_desktopToast', 'Always');

        await Promise.all([
            appearance.initAppearanceSettings(),
            general.initGeneralSettings(),
            notifications.initNotificationsSettings()
        ]);

        expect(appearance.isDarkMode).toBe(false);
        expect(appearance.tablePageSize).toBe(50);
        expect(general.autoLoginDelayEnabled).toBe(true);
        expect(notifications.desktopToast).toBe('Always');
    });

    it('restores cached notes on snapshot login and bootstrap replay without repeating VRChat pagination', async () => {
        const userStore = useUserStore();
        userStore.cachedUsers.set('usr_friend', { id: 'usr_friend' });
        resyncMocks.notesRows = [{ userId: 'usr_friend', note: 'cached' }];
        cloudState.startupViewerId = 'usr_self';
        await userStore.initUserNotes();
        expect(userStore.cachedUsers.get('usr_friend').note).toBe('cached');
        cloudState.startupViewerId = '';
        resyncMocks.notesRows = [{ userId: 'usr_friend', note: 'updated' }];
        await userStore.initUserNotes({ cacheOnly: true });
        expect(userStore.cachedUsers.get('usr_friend').note).toBe('updated');
        expect(userRequest.getUserNotes).not.toHaveBeenCalled();
        await userStore.initUserNotes();
        expect(userRequest.getUserNotes).toHaveBeenCalledTimes(1);
    });

    it('clears stale $memo, $nickName, userDialog.memo, and user.note on background resync when deleted on another device', async () => {
        const userStore = useUserStore();
        const friendStore = useFriendStore();

        userStore.cachedUsers.set('usr_deleted_memo', { id: 'usr_deleted_memo', $memo: 'old memo', note: 'old note' });
        userStore.cachedUsers.set('usr_kept', { id: 'usr_kept', $memo: 'old kept', note: 'old kept note' });
        friendStore.friends.set('usr_deleted_memo', { id: 'usr_deleted_memo', $nickName: 'old memo' });
        friendStore.friends.set('usr_kept', { id: 'usr_kept', $nickName: 'old kept' });
        userStore.userDialog.id = 'usr_deleted_memo';
        userStore.userDialog.memo = 'old memo';

        resyncMocks.memosRows = [{ userId: 'usr_kept', memo: 'fresh kept' }];
        resyncMocks.notesRows = [{ userId: 'usr_kept', note: 'fresh note', createdAt: '2026-11-29T10:00:00Z' }];

        await getAllUserMemos();
        await userStore.initUserNotes();

        expect(userStore.cachedUsers.get('usr_deleted_memo').$memo).toBe('');
        expect(friendStore.friends.get('usr_deleted_memo').$nickName).toBe('');
        expect(userStore.userDialog.memo).toBe('');
        expect(userStore.cachedUsers.get('usr_deleted_memo').note).toBe('');

        expect(userStore.cachedUsers.get('usr_kept').$memo).toBe('fresh kept');
        expect(friendStore.friends.get('usr_kept').$nickName).toBe('fresh kept');
        expect(userStore.cachedUsers.get('usr_kept').note).toBe('fresh note');
        expect(resyncMocks.syncFriendSearchIndex).toHaveBeenCalled();
    });
});
