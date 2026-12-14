import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { nextTick, reactive, ref, watch } from 'vue';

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
            getSessionsLocationSegmentsByAnchor: vi.fn(async () => []),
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

vi.mock('../location', () => ({ useLocationStore: () => ({ lastLocation: { playerList: new Map() } }) }));
vi.mock('../instance', () => ({ useInstanceStore: () => ({}) }));
vi.mock('../gallery', () => ({ useGalleryStore: () => ({}) }));
vi.mock('../game', () => ({ useGameStore: () => ({}) }));
vi.mock('../photon', () => ({ usePhotonStore: () => ({}) }));
vi.mock('../sharedFeed', () => ({ useSharedFeedStore: () => ({}) }));
vi.mock('../settings/general', () => ({ useGeneralSettingsStore: () => ({}) }));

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
    useVrcxStore: () => ({ ipcEnabled: false, maxTableSize: 500, searchLimit: 100 })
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

    it('recovers an already persisted leave after reconnect without a live roster entry', async () => {
        const { addGameLogEntry } = await vi.importActual('../../coordinators/gameLogCoordinator');
        fgMocks.route.value = { name: 'game-log', params: {} };
        const store = useGameLogStore();
        await nextTick();
        await store.gameLogTableLookup();
        expect(store.gameLogTableData).toHaveLength(0);
        const leave = {
            rowId: 123, type: 'OnPlayerLeft', created_at: '2026-12-12T16:54:00.000Z',
            displayName: 'Owner', userId: 'usr_owner', location: 'wrld_old:1'
        };
        fgMocks.database.lookupGameLogDatabase.mockResolvedValueOnce([leave]);
        await addGameLogEntry({ type: 'player-left', dt: leave.created_at, userId: leave.userId, displayName: leave.displayName }, 'wrld_new:2');
        await vi.waitFor(() => expect(store.gameLogTableData).toMatchObject([leave]));
    });

    it('keeps live owner joins and leaves alongside other players and respects table filters', async () => {
        const store = useGameLogStore();
        await store.gameLogTableLookup();
        const owner = { displayName: 'Owner', userId: 'usr_owner', location: 'wrld_room:1' };
        store.addGameLog({ ...owner, type: 'OnPlayerJoined', created_at: '2026-12-12T16:52:00.000Z' });
        store.addGameLog({ userId: 'usr_other', displayName: 'Other', type: 'OnPlayerJoined', created_at: '2026-12-12T16:53:00.000Z' });
        store.addGameLog({ ...owner, type: 'OnPlayerLeft', created_at: '2026-12-12T16:54:00.000Z' });
        expect(store.gameLogTableData.map((r) => [r.userId, r.type])).toEqual([
            ['usr_owner', 'OnPlayerLeft'],
            ['usr_other', 'OnPlayerJoined'],
            ['usr_owner', 'OnPlayerJoined']
        ]);
        store.gameLogTable.vip = true;
        store.addGameLog({ ...owner, type: 'OnPlayerJoined', created_at: '2026-12-12T16:55:00.000Z' });
        expect(store.gameLogTableData).toHaveLength(3);
    });

    it('refreshActiveGameLogView handles silent no-flicker updates, midnight day/month rollover, older-date/search/paging/sessions-history guards, and concurrent reentrancy', async () => {
        fgMocks.database.getHistoryDates.mockReset();
        fgMocks.database.lookupGameLogDatabase.mockReset();
        fgMocks.database.getSessionsLocationSegments.mockReset();
        fgMocks.database.getSessionsLocationSegmentsByAnchor.mockReset();
        fgMocks.database.getSessionsEventsForSegments.mockReset();
        fgMocks.configRepository.getString.mockImplementation(async (k, def = '') =>
            k === 'VRCX_gameLogViewMode' ? 'table' : def
        );
        fgMocks.route.value = { name: 'game-log', params: {} };

        let servedDates = {
            months: [
                { month: '2026-11', approxRows: 5 },
                { month: '2026-10', approxRows: 3 }
            ],
            days: ['2026-11-29'],
            latestDay: '2026-11-29',
            earliestDay: '2026-10-30',
            activeMonth: '2026-11',
            daysPartial: false
        };
        let servedRows = [
            {
                rowId: 1,
                type: 'Location',
                created_at: '2026-11-29T08:41:00.000Z',
                location: 'wrld_1:100',
                worldName: '崩铁小窝'
            }
        ];
        fgMocks.database.getHistoryDates.mockImplementation(async (_scope, opts = {}) => {
            if (opts?.month === '2026-10') {
                return { months: servedDates.months, days: ['2026-10-30'], activeMonth: '2026-10', daysPartial: false };
            }
            return servedDates;
        });
        fgMocks.database.lookupGameLogDatabase.mockImplementation(async () => servedRows.map((r) => ({ ...r })));

        const store = useGameLogStore();
        await store.gameLogTableLookup();
        expect(store.gameLogDateNav.selectedDate.value).toBe('2026-11-29');
        expect(store.gameLogDateNav.isViewingLatest.value).toBe(true);
        const initialRef = store.gameLogTableData;

        // 1. Silent refresh with identical data must NOT flash loading=true and must preserve array reference.
        let loadingTurnedTrue = false;
        const stopLoadingWatch = watch(
            () => store.gameLogTable.loading,
            (val) => {
                if (val) loadingTurnedTrue = true;
            },
            { flush: 'sync' }
        );
        await store.refreshActiveGameLogView({ forceDateRefresh: false });
        expect(store.gameLogTable.loading).toBe(false);
        expect(store.gameLogTableData).toBe(initialRef);
        expect(loadingTurnedTrue).toBe(false);
        stopLoadingWatch();

        // 2. Real midnight day rollover (2026-11-29 -> 2026-11-30) MUST advance selectedDate via selectDay and keep isViewingLatest=true!
        servedDates = {
            ...servedDates,
            days: ['2026-11-29', '2026-11-30'],
            latestDay: '2026-11-30'
        };
        servedRows = [
            {
                rowId: 2,
                type: 'OnPlayerJoined',
                created_at: '2026-11-30T00:05:00.000Z',
                displayName: '白いバラの夜',
                userId: 'usr_friend_rose'
            }
        ];
        await store.refreshActiveGameLogView({ forceDateRefresh: true });
        expect(store.gameLogTable.loading).toBe(false);
        expect(store.gameLogDateNav.selectedDate.value).toBe('2026-11-30');
        expect(store.gameLogDateNav.isViewingLatest.value).toBe(true);
        expect(store.gameLogTableData).toHaveLength(1);
        expect(store.gameLogTableData[0].displayName).toBe('白いバラの夜');

        // 3. Month mode rollover (2026-11 -> 2026-12) MUST advance selectedMonth via selectMonth and keep isViewingLatest=true!
        await store.gameLogDateNav.setMode('month');
        expect(store.gameLogDateNav.mode.value).toBe('month');
        expect(store.gameLogDateNav.selectedMonth.value).toBe('2026-11');
        servedDates = {
            months: [
                { month: '2026-12', approxRows: 2 },
                { month: '2026-11', approxRows: 5 }
            ],
            days: ['2026-12-01'],
            latestDay: '2026-12-01',
            earliestDay: '2026-10-30',
            activeMonth: '2026-12',
            maxMonth: '2026-12',
            daysPartial: false
        };
        await store.refreshActiveGameLogView({ forceDateRefresh: true });
        expect(store.gameLogDateNav.selectedMonth.value).toBe('2026-12');
        expect(store.gameLogDateNav.isViewingLatest.value).toBe(true);

        // 4. Switch back to day mode and verify guards: local addGameLog pushing length > pageSize does NOT stop refresh,
        //    whereas pageIndex > 0, search active, older day, or loadMoreGameLogHistory DO skip refresh.
        await store.gameLogDateNav.setMode('day');
        store.gameLogTable.pageSize = 2;
        servedRows = [
            { rowId: 10, type: 'Location', created_at: '2026-12-01T01:00:00.000Z', location: 'wrld_1:1' },
            { rowId: 11, type: 'OnPlayerJoined', created_at: '2026-12-01T01:01:00.000Z', displayName: 'A' }
        ];
        await store.gameLogTableLookup();
        store.addGameLog({ rowId: 12, type: 'Event', created_at: '2026-12-01T01:02:00.000Z', data: 'local' });
        expect(store.gameLogTableData.length).toBe(3); // pageSize + 1 via addGameLog, NOT loadMore
        const callsBeforeAddGl = fgMocks.database.lookupGameLogDatabase.mock.calls.length;
        await store.refreshActiveGameLogView({ forceDateRefresh: false });
        expect(fgMocks.database.lookupGameLogDatabase.mock.calls.length).toBe(callsBeforeAddGl + 1);

        // Page 2 (pageIndex > 0) skips
        store.gameLogTable.pageIndex = 1;
        const callsBeforePage2 = fgMocks.database.lookupGameLogDatabase.mock.calls.length;
        await store.refreshActiveGameLogView({ forceDateRefresh: true });
        expect(fgMocks.database.lookupGameLogDatabase.mock.calls.length).toBe(callsBeforePage2);
        store.gameLogTable.pageIndex = 0;

        // Search skips
        store.gameLogTable.search = '白いバラ';
        await store.refreshActiveGameLogView({ forceDateRefresh: true });
        expect(fgMocks.database.lookupGameLogDatabase.mock.calls.length).toBe(callsBeforePage2);
        store.gameLogTable.search = '';

        // LoadMore marks hasLoadedOlderPages -> skips
        servedRows = [
            { rowId: 10, type: 'Location', created_at: '2026-12-01T01:00:00.000Z', location: 'wrld_1:1' },
            { rowId: 11, type: 'OnPlayerJoined', created_at: '2026-12-01T01:01:00.000Z', displayName: 'A' },
            { rowId: 9, type: 'OnPlayerLeft', created_at: '2026-12-01T00:50:00.000Z', displayName: 'Old' }
        ];
        await store.gameLogTableLookup();
        expect(store.gameLogTable.hasMore).toBe(true);
        await store.loadMoreGameLogHistory();
        const callsAfterLoadMore = fgMocks.database.lookupGameLogDatabase.mock.calls.length;
        await store.refreshActiveGameLogView({ forceDateRefresh: true });
        expect(fgMocks.database.lookupGameLogDatabase.mock.calls.length).toBe(callsAfterLoadMore);

        // Reset via normal lookup, then verify older day skips
        await store.gameLogTableLookup();
        await store.gameLogDateNav.selectDay('2026-10-30');
        expect(store.gameLogDateNav.isViewingLatest.value).toBe(false);
        const callsBeforeOlder = fgMocks.database.lookupGameLogDatabase.mock.calls.length;
        await store.refreshActiveGameLogView({ forceDateRefresh: true });
        expect(fgMocks.database.lookupGameLogDatabase.mock.calls.length).toBe(callsBeforeOlder);

        // 5. Concurrent reentrancy lock + in-flight user older-date switch protection
        await store.gameLogDateNav.selectDay('2026-12-01');
        let releaseDateIndex;
        fgMocks.database.getHistoryDates.mockImplementationOnce(
            () =>
                new Promise((resolve) => {
                    releaseDateIndex = () => resolve({ ...servedDates, latestDay: '2026-12-02', days: ['2026-12-01', '2026-12-02'] });
                })
        );
        const callsBeforeRace = fgMocks.database.lookupGameLogDatabase.mock.calls.length;
        const p1 = store.refreshActiveGameLogView({ forceDateRefresh: true });
        const p2 = store.refreshActiveGameLogView({ forceDateRefresh: true }); // dropped by silentRefreshInFlight
        await store.gameLogDateNav.selectDay('2026-10-30');
        releaseDateIndex();
        await Promise.all([p1, p2]);
        expect(store.gameLogDateNav.selectedDate.value).toBe('2026-10-30');
        // Only the selectDay('2026-10-30') lookup ran; the stale silent refresh aborted after await!
        expect(fgMocks.database.lookupGameLogDatabase.mock.calls.length).toBe(callsBeforeRace + 1);

        // 6. Sessions mode: jumpToSessionsAnchor / loadMoreSessionsSegments protect history from silent overwrite;
        //    normal sessions silent refresh does NOT flash sessionsLoading=true.
        fgMocks.database.getSessionsLocationSegments.mockResolvedValue([
            { id: 50, created_at: '2026-12-01T02:00:00.000Z', location: 'wrld_s:1', worldName: 'SessionWorld' }
        ]);
        fgMocks.database.getSessionsLocationSegmentsByAnchor.mockResolvedValue([
            { id: 40, created_at: '2026-11-30T20:00:00.000Z', location: 'wrld_old:1', worldName: 'AnchorWorld' }
        ]);
        fgMocks.database.getSessionsEventsForSegments.mockResolvedValue([]);
        await store.setSessionsViewMode('sessions');
        const sessCallsDefault = fgMocks.database.getSessionsLocationSegments.mock.calls.length;
        await store.refreshActiveGameLogView({ forceDateRefresh: true });
        expect(store.sessionsLoading).toBe(false);
        expect(fgMocks.database.getSessionsLocationSegments.mock.calls.length).toBe(sessCallsDefault + 1);

        await store.jumpToSessionsAnchor(24);
        const sessCallsAfterAnchor = fgMocks.database.getSessionsLocationSegments.mock.calls.length;
        await store.refreshActiveGameLogView({ forceDateRefresh: true });
        expect(fgMocks.database.getSessionsLocationSegments.mock.calls.length).toBe(sessCallsAfterAnchor);

        // 7. In-flight silent table lookup MUST NOT overwrite concurrent loadMoreGameLogHistory() results,
        //    and in-place field updates (time / videoName) MUST update table data cleanly.
        await store.setSessionsViewMode('table');
        store.gameLogDateNav.reset();
        store.gameLogTable.pageSize = 2;
        servedDates = {
            months: [{ month: '2026-12', approxRows: 5 }],
            days: ['2026-12-01'],
            latestDay: '2026-12-01',
            earliestDay: '2026-12-01',
            activeMonth: '2026-12',
            daysPartial: false
        };
        servedRows = [
            { rowId: 201, type: 'Location', created_at: '2026-12-01T10:00:00.000Z', location: 'wrld_1:1', worldName: 'W1', time: 0 },
            { rowId: 202, type: 'VideoPlay', created_at: '2026-12-01T09:55:00.000Z', videoUrl: 'https://v.test/1', videoName: '' },
            { rowId: 200, type: 'OnPlayerJoined', created_at: '2026-12-01T09:50:00.000Z', displayName: 'Older' }
        ];
        await store.gameLogTableLookup();
        expect(store.gameLogTableData).toHaveLength(2);

        // 7a. Same-key in-place update (`time` & `videoName`) is detected and applied silently.
        servedRows = [
            { rowId: 201, type: 'Location', created_at: '2026-12-01T10:00:00.000Z', location: 'wrld_1:1', worldName: 'W1', time: 90_000 },
            { rowId: 202, type: 'VideoPlay', created_at: '2026-12-01T09:55:00.000Z', videoUrl: 'https://v.test/1', videoName: 'StarRail OST' },
            { rowId: 200, type: 'OnPlayerJoined', created_at: '2026-12-01T09:50:00.000Z', displayName: 'Older' }
        ];
        await store.refreshActiveGameLogView({ forceDateRefresh: false });
        expect(store.gameLogTableData[0].time).toBe(90_000);
        expect(store.gameLogTableData[1].videoName).toBe('StarRail OST');

        // 7b. Concurrent loadMoreGameLogHistory during an in-flight silent lookup MUST NOT be overwritten when silent finishes.
        let releaseSilentLookup;
        let markSilentStarted;
        const silentStarted = new Promise((resolve) => {
            markSilentStarted = resolve;
        });
        fgMocks.database.lookupGameLogDatabase.mockImplementationOnce(
            () =>
                new Promise((resolve) => {
                    releaseSilentLookup = () => resolve(servedRows.map((r) => ({ ...r })));
                    markSilentStarted();
                })
        );
        const silentPromise = store.refreshActiveGameLogView({ forceDateRefresh: false });
        await silentStarted;
        await store.loadMoreGameLogHistory(); // loads rowId 200 -> total 3 rows & hasLoadedOlderPages=true
        expect(store.gameLogTableData).toHaveLength(3);
        releaseSilentLookup();
        await silentPromise;
        expect(store.gameLogTableData).toHaveLength(3); // NOT reset back to 2!

        // 7c. Midnight probe throttle on a fresh store: first behind-today non-force refresh probes exactly once,
        //     second within 10 minutes is strictly throttled, and forceDateRefresh=true bypasses the throttle.
        servedDates = {
            months: [{ month: '2026-11', approxRows: 2 }],
            days: ['2026-11-28'],
            latestDay: '2026-11-28',
            earliestDay: '2026-11-28',
            activeMonth: '2026-11',
            daysPartial: false
        };
        activePinia?._e?.stop();
        activePinia = createPinia();
        setActivePinia(activePinia);
        const freshStore = useGameLogStore();
        await freshStore.setSessionsViewMode('table');
        await freshStore.gameLogTableLookup();
        expect(freshStore.gameLogDateNav.latestDay.value).toBe('2026-11-28');
        const dateCallsBeforeThrottle = fgMocks.database.getHistoryDates.mock.calls.length;
        await freshStore.refreshActiveGameLogView({ forceDateRefresh: false });
        expect(fgMocks.database.getHistoryDates.mock.calls.length).toBe(dateCallsBeforeThrottle + 1);
        await freshStore.refreshActiveGameLogView({ forceDateRefresh: false });
        expect(fgMocks.database.getHistoryDates.mock.calls.length).toBe(dateCallsBeforeThrottle + 1);
        await freshStore.refreshActiveGameLogView({ forceDateRefresh: true });
        expect(fgMocks.database.getHistoryDates.mock.calls.length).toBe(dateCallsBeforeThrottle + 2);

        // 8a. Concurrent silent gameLogTableLookup MUST short-circuit without bumping epoch or stalling loading=true.
        let releaseUserLookup;
        let markUserLookupStarted;
        const userLookupStarted = new Promise((resolve) => {
            markUserLookupStarted = resolve;
        });
        const userRows = [
            { rowId: 301, type: 'Location', created_at: '2026-11-28T11:00:00.000Z', location: 'wrld_u:1', worldName: 'UserWorld' },
            { rowId: 302, type: 'OnPlayerJoined', created_at: '2026-11-28T10:55:00.000Z', displayName: 'Rose' },
            { rowId: 300, type: 'OnPlayerJoined', created_at: '2026-11-28T10:50:00.000Z', displayName: 'OlderRose' }
        ];
        freshStore.gameLogTable.pageSize = 2;
        const lookupCallsBefore8a = fgMocks.database.lookupGameLogDatabase.mock.calls.length;
        fgMocks.database.lookupGameLogDatabase.mockImplementationOnce(
            () =>
                new Promise((resolve) => {
                    releaseUserLookup = () => resolve(userRows.map((r) => ({ ...r })));
                    markUserLookupStarted();
                })
        );
        const userLookupPromise = freshStore.gameLogTableLookup();
        await userLookupStarted;
        expect(freshStore.gameLogTable.loading).toBe(true);
        await freshStore.gameLogTableLookup({ silent: true });
        expect(fgMocks.database.lookupGameLogDatabase.mock.calls.length).toBe(lookupCallsBefore8a + 1);
        releaseUserLookup();
        await userLookupPromise;
        expect(freshStore.gameLogTable.loading).toBe(false);
        expect(freshStore.gameLogTableData).toHaveLength(2);
        expect(freshStore.gameLogTableData[0].worldName).toBe('UserWorld');

        // 8b. Concurrent silent gameLogTableLookup during loadMoreGameLogHistory MUST NOT stall loadingMore=true.
        let releaseLoadMore;
        let markLoadMoreStarted;
        const loadMoreStarted = new Promise((resolve) => {
            markLoadMoreStarted = resolve;
        });
        const lookupCallsBefore8b = fgMocks.database.lookupGameLogDatabase.mock.calls.length;
        fgMocks.database.lookupGameLogDatabase.mockImplementationOnce(
            () =>
                new Promise((resolve) => {
                    releaseLoadMore = () =>
                        resolve([
                            { rowId: 300, type: 'OnPlayerJoined', created_at: '2026-11-28T10:50:00.000Z', displayName: 'OlderRose' }
                        ]);
                    markLoadMoreStarted();
                })
        );
        const loadMorePromise = freshStore.loadMoreGameLogHistory();
        await loadMoreStarted;
        expect(freshStore.gameLogTable.loadingMore).toBe(true);
        await freshStore.gameLogTableLookup({ silent: true });
        expect(fgMocks.database.lookupGameLogDatabase.mock.calls.length).toBe(lookupCallsBefore8b + 1);
        releaseLoadMore();
        await loadMorePromise;
        expect(freshStore.gameLogTable.loadingMore).toBe(false);
        expect(freshStore.gameLogTableData).toHaveLength(3);

        // 8c. Switching from sessions to table while a silent loadSessionsSegments is in flight MUST invalidate stale session writeback.
        fgMocks.database.getSessionsLocationSegments.mockResolvedValueOnce([]);
        await freshStore.setSessionsViewMode('sessions');
        expect(freshStore.sessionsViewMode).toBe('sessions');
        expect(freshStore.sessionsSegments).toHaveLength(0);
        let releaseSilentSessions;
        let markSilentSessionsStarted;
        const silentSessionsStarted = new Promise((resolve) => {
            markSilentSessionsStarted = resolve;
        });
        fgMocks.database.getSessionsLocationSegments.mockImplementationOnce(
            () =>
                new Promise((resolve) => {
                    releaseSilentSessions = () =>
                        resolve([
                            { id: 901, created_at: '2026-11-28T11:00:00.000Z', location: 'wrld_stale:1', worldName: 'StaleSess' }
                        ]);
                    markSilentSessionsStarted();
                })
        );
        const silentSessionsPromise = freshStore.loadSessionsSegments({ silent: true });
        await silentSessionsStarted;
        await freshStore.setSessionsViewMode('table');
        releaseSilentSessions();
        await silentSessionsPromise;
        expect(freshStore.sessionsViewMode).toBe('table');
        expect(freshStore.sessionsSegments).toHaveLength(0);

        // 8d. A forceDateRefresh=true arriving while a normal silent refresh is in flight MUST replay via pendingForceGameLogRefresh.
        let releaseFirstSilent;
        let markFirstSilentStarted;
        const firstSilentStarted = new Promise((resolve) => {
            markFirstSilentStarted = resolve;
        });
        fgMocks.database.lookupGameLogDatabase.mockImplementationOnce(
            () =>
                new Promise((resolve) => {
                    releaseFirstSilent = () => resolve(userRows.slice(0, 2).map((r) => ({ ...r })));
                    markFirstSilentStarted();
                })
        );
        const inFlightNormal = freshStore.refreshActiveGameLogView({ forceDateRefresh: false });
        await firstSilentStarted;
        servedDates = {
            months: [{ month: '2026-11', approxRows: 4 }],
            days: ['2026-11-28', '2026-11-29'],
            latestDay: '2026-11-29',
            earliestDay: '2026-11-28',
            activeMonth: '2026-11',
            daysPartial: false
        };
        const queuedForce = freshStore.refreshActiveGameLogView({ forceDateRefresh: true });
        releaseFirstSilent();
        await Promise.all([inFlightNormal, queuedForce]);
        expect(freshStore.gameLogDateNav.selectedDate.value).toBe('2026-11-29');
        expect(freshStore.gameLogDateNav.isViewingLatest.value).toBe(true);

        // 8e. Logout / route leave MUST clear sessionsReloadPending and prevent ghost session reloads in finishSessionsLoad().
        fgMocks.database.getSessionsLocationSegments.mockResolvedValueOnce([]);
        await freshStore.setSessionsViewMode('sessions');
        let releaseGhostSession;
        let markGhostSessionStarted;
        const ghostSessionStarted = new Promise((resolve) => {
            markGhostSessionStarted = resolve;
        });
        const sessCallsBefore8e = fgMocks.database.getSessionsLocationSegments.mock.calls.length;
        fgMocks.database.getSessionsLocationSegments.mockImplementationOnce(
            () =>
                new Promise((resolve) => {
                    releaseGhostSession = () => resolve([]);
                    markGhostSessionStarted();
                })
        );
        const firstSess = freshStore.loadSessionsSegments();
        await ghostSessionStarted;
        // Queue pending reload while loading=true, then leave route and log out before first finishes.
        await freshStore.loadSessionsSegments();
        fgMocks.route.value = { name: 'feed', params: {} };
        fgMocks.watchState.isLoggedIn = false;
        releaseGhostSession();
        await firstSess;
        expect(fgMocks.database.getSessionsLocationSegments.mock.calls.length).toBe(sessCallsBefore8e + 1);
        expect(freshStore.sessionsLoading).toBe(false);

        // 8f. Non-silent gameLogTableLookup suspended inside configRepository.setString MUST NOT revive after switching to sessions.
        fgMocks.watchState.isLoggedIn = true;
        fgMocks.route.value = { name: 'game-log', params: {} };
        await freshStore.setSessionsViewMode('table');
        let releaseConfigSave;
        let markConfigSaveStarted;
        const configSaveStarted = new Promise((resolve) => {
            markConfigSaveStarted = resolve;
        });
        const lookupCallsBefore8f = fgMocks.database.lookupGameLogDatabase.mock.calls.length;
        fgMocks.configRepository.setString.mockImplementationOnce(
            () =>
                new Promise((resolve) => {
                    releaseConfigSave = resolve;
                    markConfigSaveStarted();
                })
        );
        const stalledTableLookup = freshStore.gameLogTableLookup();
        await configSaveStarted;
        fgMocks.database.getSessionsLocationSegments.mockResolvedValueOnce([]);
        await freshStore.setSessionsViewMode('sessions');
        releaseConfigSave();
        await stalledTableLookup;
        expect(freshStore.sessionsViewMode).toBe('sessions');
        expect(freshStore.gameLogTable.loading).toBe(false);
        expect(fgMocks.database.lookupGameLogDatabase.mock.calls.length).toBe(lookupCallsBefore8f);

        // 8g. While SWR hydration already set loading=false and non-silent revalidation is still in flight,
        //     silent lookup MUST be blocked by nonSilentGameLogLookupInFlight so SWR cache write-back is NOT skipped.
        fgMocks.database.supportsHistoryDateNavigation = false;
        try {
            fgMocks.route.value = { name: 'feed', params: {} };
            activePinia?._e?.stop();
            activePinia = createPinia();
            setActivePinia(activePinia);
            const swrSeedStore = useGameLogStore();
            await new Promise((r) => setTimeout(r, 15));
            fgMocks.database.lookupGameLogDatabase.mockResolvedValueOnce([
                { rowId: 401, type: 'Location', created_at: '2026-11-29T08:00:00.000Z', worldName: 'OldSwrWorld' }
            ]);
            await swrSeedStore.gameLogTableLookup();
            await new Promise((r) => setTimeout(r, 25));
            expect(mockStore.has('table_page:gamelog')).toBe(true);

            activePinia?._e?.stop();
            activePinia = createPinia();
            setActivePinia(activePinia);
            const swrStore = useGameLogStore();
            await new Promise((r) => setTimeout(r, 15));
            let releaseRevalidate;
            let markRevalidateStarted;
            const revalidateStarted = new Promise((resolve) => {
                markRevalidateStarted = resolve;
            });
            fgMocks.database.lookupGameLogDatabase.mockImplementationOnce(
                () =>
                    new Promise((resolve) => {
                        releaseRevalidate = () =>
                            resolve([
                                { rowId: 402, type: 'Location', created_at: '2026-11-29T09:00:00.000Z', worldName: 'FreshSwrWorld' }
                            ]);
                        markRevalidateStarted();
                    })
            );
            const revalidatePromise = swrStore.gameLogTableLookup();
            await revalidateStarted;
            // SWR hit has cleared loading=false while non-silent revalidation is still pending.
            expect(swrStore.gameLogTable.loading).toBe(false);
            expect(swrStore.gameLogTableData[0]?.worldName).toBe('OldSwrWorld');
            const callsDuringRevalidate = fgMocks.database.lookupGameLogDatabase.mock.calls.length;
            await swrStore.gameLogTableLookup({ silent: true });
            expect(fgMocks.database.lookupGameLogDatabase.mock.calls.length).toBe(callsDuringRevalidate);
            releaseRevalidate();
            await revalidatePromise;
            await new Promise((r) => setTimeout(r, 25));
            expect(swrStore.gameLogTableData[0].worldName).toBe('FreshSwrWorld');
            expect(mockStore.get('table_page:gamelog')?.rows?.[0]?.worldName).toBe('FreshSwrWorld');
        } finally {
            fgMocks.database.supportsHistoryDateNavigation = true;
        }
    });
});
