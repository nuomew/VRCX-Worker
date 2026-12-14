import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { nextTick } from 'vue';

const flMocks = vi.hoisted(() => {
    const { reactive: vueReactive, ref: vueRef } = require('vue');
    return {
        route: vueRef({ name: 'feed', params: {} }),
        watchState: vueReactive({
            isLoggedIn: true,
            isFriendsLoaded: true
        }),
        dbVars: { userId: 'usr_owner', userPrefix: 'u_owner' },
        database: {
            supportsHistoryCursorPagination: true,
            supportsHistoryDateNavigation: true,
            getHistoryDates: vi.fn(),
            getFriendLogHistory: vi.fn(async () => []),
            getFriendLogCurrent: vi.fn(async () => [])
        },
        configRepository: {
            getString: vi.fn(async (_k, def) => def ?? '[]'),
            getBool: vi.fn(async (_k, def) => Boolean(def)),
            getInt: vi.fn(async (_k, def) => Number(def ?? 0)),
            getFloat: vi.fn(async (_k, def) => Number(def ?? 0)),
            setString: vi.fn(async () => {}),
            setBool: vi.fn(async () => {}),
            setInt: vi.fn(async () => {}),
            setFloat: vi.fn(async () => {})
        }
    };
});

vi.mock('vue-router', async (importOriginal) => {
    const actual = await importOriginal();
    return {
        ...actual,
        useRouter: () => ({ currentRoute: flMocks.route })
    };
});
vi.mock('../../plugins/i18n', () => ({ i18n: { global: { t: (k) => k } } }));
vi.mock('vue-i18n', () => ({ useI18n: () => ({ t: (k) => k, locale: { value: 'en' } }) }));
vi.mock('../../services/database', () => ({ database: flMocks.database, dbVars: flMocks.dbVars }));
vi.mock('../../services/config', () => ({ default: flMocks.configRepository }));
vi.mock('../../services/watchState', () => ({ watchState: flMocks.watchState }));
vi.mock('../../services/appConfig', () => ({ AppDebug: { debugFriendSync: false } }));
vi.mock('../settings/appearance', () => ({
    useAppearanceSettingsStore: () => ({ hideUnfriends: false, tablePageSize: 20, sidebarSortMethods: [] })
}));
vi.mock('../settings/general', () => ({ useGeneralSettingsStore: () => ({}) }));
vi.mock('../favorite', () => ({ useFavoriteStore: () => ({}) }));
vi.mock('../group', () => ({ useGroupStore: () => ({}) }));
vi.mock('../location', () => ({ useLocationStore: () => ({}) }));
vi.mock('../user', () => ({ useUserStore: () => ({ cachedUsers: new Map() }) }));
vi.mock('../dashboard', () => ({
    useDashboardStore: () => ({ dashboards: [], getDashboard: () => false })
}));
vi.mock('../notification', () => ({ useNotificationStore: () => ({}) }));
vi.mock('../photon', () => ({ usePhotonStore: () => ({}) }));
vi.mock('../../api', () => ({ friendRequest: {}, userRequest: {} }));
vi.mock('../../coordinators/memoCoordinator', () => ({ getUserMemo: vi.fn() }));
vi.mock('../../coordinators/friendSyncCoordinator', () => ({ runInitFriendsListFlow: vi.fn() }));
vi.mock('../../coordinators/friendPresenceCoordinator', () => ({
    runPendingOfflineTickFlow: vi.fn(),
    runUpdateFriendFlow: vi.fn()
}));
vi.mock('../../coordinators/friendRelationshipCoordinator', () => ({
    updateFriendship: vi.fn(),
    runUpdateFriendshipsFlow: vi.fn()
}));
vi.mock('../../coordinators/userCoordinator', () => ({ applyUser: vi.fn() }));

import { cloudState } from '../../ipc-web/cloudState.js';
import { resetWebSwrCacheHandleForTest, writeCachedTablePage } from '../../ipc-web/webSwrCache.js';
import { useFriendStore } from '../friend.js';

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

describe('FriendLog SWR & empty calendar / route leave reset isolation', () => {
    let activePinia;
    /** @type {Map<string, any>} */
    let mockStore;

    beforeEach(() => {
        activePinia = createPinia();
        setActivePinia(activePinia);
        vi.clearAllMocks();
        resetWebSwrCacheHandleForTest();
        const mock = createMemoryIndexedDbMock();
        mockStore = mock.store;
        vi.stubGlobal('indexedDB', mock.factory);
        vi.stubGlobal('WEB', true);
        cloudState.authenticated = true;
        cloudState.subject = 'sub_alice';
        flMocks.watchState.isLoggedIn = true;
        flMocks.dbVars.userId = 'usr_owner';
        flMocks.route.value = { name: 'feed', params: {} };
    });

    afterEach(() => {
        activePinia?._e?.stop();
        vi.unstubAllGlobals();
        resetWebSwrCacheHandleForTest();
    });

    it('includes grouped players in the full online list while keeping sidebar sections separate', () => {
        const store = useFriendStore();
        store.localFavoriteFriends.add('usr_grouped');
        store.addFriend('usr_grouped', 'online');
        store.addFriend('usr_regular', 'online');
        store.addFriend('usr_offline', 'offline');

        expect(store.allOnlineFriends.map((f) => f.id).sort()).toEqual(['usr_grouped', 'usr_regular']);
        expect(store.vipFriends.map((f) => f.id)).toEqual(['usr_grouped']);
        expect(store.onlineFriends.map((f) => f.id)).toEqual(['usr_regular']);

        store.friends.get('usr_grouped').state = 'active';
        expect(store.allOnlineFriends.map((f) => f.id)).toEqual(['usr_regular']);
        expect(store.activeFriends.map((f) => f.id)).toEqual(['usr_grouped']);
    });

    it('clears stale friendlog SWR when calendar has zero available dates and resets dateNav on leaving route', async () => {
        flMocks.database.getHistoryDates.mockResolvedValue({
            months: [],
            days: [],
            latestDay: '',
            earliestDay: '',
            activeMonth: ''
        });
        flMocks.database.getFriendLogHistory.mockResolvedValue([]);

        // Seed stale cache under table_page:friendlog
        await writeCachedTablePage('sub_alice', 'friendlog', 'stale_sig', {
            rows: [{ rowId: 99, displayName: 'PhantomStaleUser' }],
            hasMore: true,
            historyExpanded: false
        });
        expect(mockStore.get('table_page:friendlog')?.rows).toHaveLength(1);

        const friendStore = useFriendStore();
        await friendStore.initFriendLogHistoryTable();
        await new Promise((r) => setTimeout(r, 25));

        expect(friendStore.friendLogTable.data).toEqual([]);
        expect(mockStore.get('table_page:friendlog')?.rows).toEqual([]);

        // Now simulate calendar having dates, then navigating away to unrelated route -> friendLogDateNav resets
        flMocks.database.getHistoryDates.mockResolvedValue({
            months: [{ month: '2026-11', approxRows: 2 }],
            days: ['2026-11-29'],
            latestDay: '2026-11-29',
            earliestDay: '2026-11-29',
            activeMonth: '2026-11'
        });
        await friendStore.friendLogDateNav.ensureInitialized();
        expect(friendStore.friendLogDateNav.initialized.value).toBe(true);

        flMocks.route.value = { name: 'settings', params: {} };
        await nextTick();
        expect(friendStore.friendLogDateNav.initialized.value).toBe(false);
    });

    it('isolates friendlog SWR signatures across date modes so day/month filter changes never overwrite default all cache', async () => {
        flMocks.database.getHistoryDates.mockResolvedValue({
            months: [{ month: '2026-11', approxRows: 5 }],
            days: ['2026-11-29'],
            latestDay: '2026-11-29',
            earliestDay: '2026-11-29',
            activeMonth: '2026-11'
        });
        flMocks.database.getFriendLogHistory.mockResolvedValue([
            { rowId: 1, created_at: '2026-11-29T10:00:00.000Z', type: 'Friend', userId: 'u1', displayName: 'AllModeRow' }
        ]);

        const friendStore = useFriendStore();
        await friendStore.initFriendLogHistoryTable();
        await new Promise((r) => setTimeout(r, 25));

        const cachedAllEntry = mockStore.get('table_page:friendlog');
        expect(cachedAllEntry?.signature).toContain('|all|');
        expect(cachedAllEntry?.rows?.[0]?.displayName).toBe('AllModeRow');

        // Switching to 'day' mode and re-applying filters must NOT overwrite the '|all|' SWR entry
        await friendStore.friendLogDateNav.setMode('day');
        flMocks.database.getFriendLogHistory.mockResolvedValue([
            { rowId: 2, created_at: '2026-11-29T11:00:00.000Z', type: 'Unfriend', userId: 'u2', displayName: 'DayFilteredRow' }
        ]);
        friendStore.friendLogTable.filters[0].value = ['Unfriend'];
        await friendStore.applyFriendLogFilters();
        await new Promise((r) => setTimeout(r, 25));

        const afterDayFilter = mockStore.get('table_page:friendlog');
        expect(afterDayFilter?.signature).toContain('|all|');
        expect(afterDayFilter?.rows?.[0]?.displayName).toBe('AllModeRow');
    });
});
