import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { nextTick, reactive, ref } from 'vue';

const fgMocks = vi.hoisted(() => {
    const { reactive: vueReactive, ref: vueRef } = require('vue');
    return {
        route: vueRef({ name: 'feed', params: {} }),
        watchState: vueReactive({
            isLoggedIn: true,
            isFriendsLoaded: true,
            isFavoritesLoaded: true
        }),
        dbVars: { userId: 'usr_owner', userPrefix: 'u_owner' },
        database: {
            supportsHistoryCursorPagination: true,
            supportsHistoryDateNavigation: true,
            getHistoryDates: vi.fn(async () => ({
                months: [],
                days: [],
                latestDay: '',
                earliestDay: '',
                activeMonth: ''
            })),
            lookupFeedDatabase: vi.fn(async () => []),
            searchFeedDatabase: vi.fn(async () => []),
            lookupGameLogDatabase: vi.fn(async () => []),
            searchGameLogDatabase: vi.fn(async () => []),
            getSessionsLocationSegments: vi.fn(async () => []),
            getSessionsEventsForSegments: vi.fn(async () => [])
        },
        configRepository: {
            getString: vi.fn(async (_k, def = '') => def),
            getBool: vi.fn(async (_k, def = false) => Boolean(def)),
            getInt: vi.fn(async (_k, def = 0) => Number(def ?? 0)),
            setString: vi.fn(async () => {}),
            setBool: vi.fn(async () => {}),
            setInt: vi.fn(async () => {})
        }
    };
});

vi.mock('vue-router', async (importOriginal) => {
    const actual = await importOriginal();
    return {
        ...actual,
        useRouter: () => ({ currentRoute: fgMocks.route })
    };
});

vi.mock('../../services/database', () => ({
    database: fgMocks.database,
    dbVars: fgMocks.dbVars
}));

vi.mock('../../services/watchState', () => ({
    watchState: fgMocks.watchState
}));

vi.mock('../../services/config', () => ({
    default: fgMocks.configRepository
}));

vi.mock('../friend', () => ({
    useFriendStore: () => ({
        friends: new Map(),
        allFavoriteFriendIds: new Set(),
        localFavoriteFriends: new Set()
    })
}));

vi.mock('../notification', () => ({
    useNotificationStore: () => ({
        queueGameLogNoty: vi.fn()
    })
}));

vi.mock('../dashboard', () => ({
    useDashboardStore: () => ({
        dashboards: [],
        getDashboard: () => false
    })
}));

vi.mock('../settings/advanced', () => ({
    useAdvancedSettingsStore: () => ({
        gameLogDisabled: false,
        hideRestrictedWorlds: false,
        ugcBlocked: false
    })
}));

vi.mock('../user', () => ({
    useUserStore: () => ({
        currentUser: { id: 'usr_owner', displayName: 'Owner' },
        cachedUsers: new Map()
    })
}));

vi.mock('../vr', () => ({
    useVrStore: () => ({ updateVrFeed: vi.fn() })
}));

vi.mock('../vrcx', () => ({
    useVrcxStore: () => ({ ipcEnabled: false })
}));

vi.mock('../../coordinators/gameLogCoordinator', () => ({
    tryLoadPlayerList: vi.fn()
}));

vi.mock('../../shared/utils', async (importOriginal) => {
    const actual = await importOriginal();
    return {
        ...actual,
        compareGameLogRows: (a, b) => String(b.created_at || '').localeCompare(String(a.created_at || ''))
    };
});

import { cloudState } from '../../ipc-web/cloudState.js';
import {
    readCachedTablePage,
    resetWebSwrCacheHandleForTest
} from '../../ipc-web/webSwrCache.js';
import { useFeedStore } from '../feed.js';
import { useGameLogStore } from '../gameLog/index.js';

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

describe('Feed & GameLog SWR hydration guards (auth, loggedOut, and date-navigation isolation)', () => {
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
        fgMocks.watchState.isLoggedIn = true;
        fgMocks.dbVars.userId = 'usr_owner';
        fgMocks.route.value = { name: 'feed', params: {} };
    });

    afterEach(() => {
        activePinia?._e?.stop();
        vi.unstubAllGlobals();
        resetWebSwrCacheHandleForTest();
    });

    it('writes & hydrates Feed SWR only while logged-in without active date calendar, and blocks unauthenticated / date-nav cross-contamination', async () => {
        fgMocks.database.lookupFeedDatabase.mockResolvedValueOnce([
            { id: 1, type: 'GPS', displayName: 'Alice', created_at: '2026-11-29T10:00:00Z' }
        ]);
        const feedStore = useFeedStore();
        await feedStore.feedTableLookup();
        await new Promise((r) => setTimeout(r, 25));

        expect(mockStore.has('table_page:feed')).toBe(true);
        const persistedEntry = mockStore.get('table_page:feed');
        expect(persistedEntry.rows[0].displayName).toBe('Alice');

        // Re-create Pinia to simulate page mount hydration while DB query is pending
        activePinia?._e?.stop();
        activePinia = createPinia();
        setActivePinia(activePinia);

        let resolveDb;
        fgMocks.database.lookupFeedDatabase.mockImplementationOnce(
            () =>
                new Promise((res) => {
                    resolveDb = res;
                })
        );
        const feedStore2 = useFeedStore();
        const lookupPromise = feedStore2.feedTableLookup();
        await new Promise((r) => setTimeout(r, 15));
        expect(feedStore2.feedTableData).toHaveLength(1);
        expect(feedStore2.feedTableData[0].displayName).toBe('Alice');

        resolveDb([{ id: 2, type: 'Online', displayName: 'Bob', created_at: '2026-11-29T11:00:00Z' }]);
        await lookupPromise;
        expect(feedStore2.feedTableData[0].displayName).toBe('Bob');

        // Logged out -> clears & skips SWR writes
        mockStore.delete('table_page:feed');
        fgMocks.watchState.isLoggedIn = false;
        fgMocks.database.lookupFeedDatabase.mockResolvedValueOnce([{ id: 3, type: 'Offline', displayName: 'Ghost' }]);
        await feedStore2.feedTableLookup();
        await new Promise((r) => setTimeout(r, 15));
        expect(mockStore.has('table_page:feed')).toBe(false);

        // Date navigation active -> never overwrites default SWR table_page
        fgMocks.watchState.isLoggedIn = true;
        fgMocks.database.getHistoryDates.mockResolvedValueOnce({
            months: [{ month: '2026-10', approxRows: 5 }],
            days: ['2026-10-01'],
            latestDay: '2026-10-01',
            earliestDay: '2026-10-01',
            activeMonth: '2026-10'
        });
        await feedStore2.feedDateNav.ensureInitialized();
        fgMocks.database.lookupFeedDatabase.mockResolvedValueOnce([{ id: 4, type: 'GPS', displayName: 'OctRow' }]);
        await feedStore2.feedTableLookup();
        await new Promise((r) => setTimeout(r, 15));
        expect(mockStore.has('table_page:feed')).toBe(false);
    });

    it('writes & hydrates GameLog SWR cleanly and isolates date-nav / unauthenticated states', async () => {
        fgMocks.route.value = { name: 'game-log', params: {} };
        fgMocks.database.lookupGameLogDatabase.mockResolvedValueOnce([
            { id: 10, type: 'Location', worldName: 'TestWorld', created_at: '2026-11-29T10:00:00Z' }
        ]);
        const gameLogStore = useGameLogStore();
        await gameLogStore.gameLogTableLookup();
        await new Promise((r) => setTimeout(r, 25));

        expect(mockStore.has('table_page:gamelog')).toBe(true);
        const signature = mockStore.get('table_page:gamelog').signature;
        expect((await readCachedTablePage('sub_alice', 'gamelog', signature)).rows[0].worldName).toBe('TestWorld');

        // Rehydrate in fresh Pinia
        activePinia?._e?.stop();
        activePinia = createPinia();
        setActivePinia(activePinia);

        let resolveGL;
        fgMocks.database.lookupGameLogDatabase.mockImplementationOnce(
            () =>
                new Promise((res) => {
                    resolveGL = res;
                })
        );
        const gameLogStore2 = useGameLogStore();
        const lookupPromise = gameLogStore2.gameLogTableLookup();
        await new Promise((r) => setTimeout(r, 15));
        expect(gameLogStore2.gameLogTableData[0].worldName).toBe('TestWorld');

        resolveGL([{ id: 11, type: 'Location', worldName: 'FreshWorld', created_at: '2026-11-29T11:00:00Z' }]);
        await lookupPromise;
        expect(gameLogStore2.gameLogTableData[0].worldName).toBe('FreshWorld');

        // Date navigation active -> never overwrites default SWR table_page
        mockStore.delete('table_page:gamelog');
        fgMocks.database.getHistoryDates.mockResolvedValueOnce({
            months: [{ month: '2026-10', approxRows: 5 }],
            days: ['2026-10-01'],
            latestDay: '2026-10-01',
            earliestDay: '2026-10-01',
            activeMonth: '2026-10'
        });
        await gameLogStore2.gameLogDateNav.ensureInitialized();
        fgMocks.database.lookupGameLogDatabase.mockResolvedValueOnce([{ id: 12, type: 'Location', worldName: 'OctWorld' }]);
        await gameLogStore2.gameLogTableLookup();
        await new Promise((r) => setTimeout(r, 15));
        expect(mockStore.has('table_page:gamelog')).toBe(false);
    });
});
