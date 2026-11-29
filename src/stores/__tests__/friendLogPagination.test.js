import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { reactive, ref } from 'vue';

const { mockDb, mockConfig, mockAppearance, mockRoute } = vi.hoisted(() => {
    if (typeof globalThis.WebGL2RenderingContext === 'undefined') {
        globalThis.WebGL2RenderingContext = class WebGL2RenderingContext {};
    }
    const { reactive, ref } = require('vue');
    return {
        mockRoute: ref({ name: 'feed', params: {} }),
        mockAppearance: reactive({
            hideUnfriends: false,
            tablePageSize: 20
        }),
        mockDb: {
            supportsHistoryCursorPagination: true,
            supportsHistoryDateNavigation: true,
            getHistoryDates: vi.fn(),
            getFriendLogHistory: vi.fn(),
            getFriendLogCurrent: vi.fn(async () => [])
        },
        mockConfig: {
            getString: vi.fn(async (key, def) => {
                if (key === 'VRCX_friendLogTableFilters') return JSON.stringify(['Unfriend']);
                return def ?? '[]';
            }),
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
        useRouter: () => ({
            currentRoute: mockRoute
        })
    };
});

vi.mock('../../plugins/i18n', () => ({
    i18n: { global: { t: (k) => k } }
}));

vi.mock('vue-i18n', () => ({
    useI18n: () => ({
        t: (k) => k,
        locale: ref('en')
    })
}));

vi.mock('../../services/database', () => ({
    database: mockDb
}));

vi.mock('../../services/config', () => ({
    default: mockConfig
}));

vi.mock('../../services/watchState', () => ({
    watchState: reactive({
        isLoggedIn: true,
        isFriendsLoaded: true
    })
}));

vi.mock('../../services/appConfig', () => ({
    AppDebug: { debugFriendSync: false }
}));

vi.mock('../settings/appearance', () => ({
    useAppearanceSettingsStore: () => mockAppearance
}));

vi.mock('../settings/general', () => ({
    useGeneralSettingsStore: () => ({})
}));

vi.mock('../favorite', () => ({
    useFavoriteStore: () => ({})
}));

vi.mock('../group', () => ({
    useGroupStore: () => ({})
}));

vi.mock('../location', () => ({
    useLocationStore: () => ({})
}));

vi.mock('../user', () => ({
    useUserStore: () => ({ cachedUsers: new Map() })
}));

vi.mock('../dashboard', () => ({
    useDashboardStore: () => ({
        dashboards: [],
        getDashboard: () => false
    })
}));

vi.mock('../notification', () => ({
    useNotificationStore: () => ({})
}));

vi.mock('../photon', () => ({
    usePhotonStore: () => ({})
}));

vi.mock('../../api', async (importOriginal) => {
    const actual = await importOriginal();
    return {
        ...actual,
        friendRequest: {},
        userRequest: {}
    };
});

vi.mock('../../coordinators/memoCoordinator', () => ({
    getUserMemo: vi.fn()
}));

vi.mock('../../coordinators/friendSyncCoordinator', () => ({
    runInitFriendsListFlow: vi.fn()
}));

vi.mock('../../coordinators/friendPresenceCoordinator', () => ({
    runPendingOfflineTickFlow: vi.fn(),
    runUpdateFriendFlow: vi.fn()
}));

vi.mock('../../coordinators/friendRelationshipCoordinator', () => ({
    updateFriendship: vi.fn(),
    runUpdateFriendshipsFlow: vi.fn()
}));

vi.mock('../../coordinators/userCoordinator', () => ({
    applyUser: vi.fn()
}));

import { useFriendStore } from '../friend.js';

describe('useFriendStore FriendLog server filter & sequential pagination', () => {
    let activePinia = null;

    beforeEach(() => {
        activePinia = createPinia();
        setActivePinia(activePinia);
        vi.clearAllMocks();
        mockRoute.value = { name: 'feed', params: {} };
        mockAppearance.hideUnfriends = false;
        mockAppearance.tablePageSize = 20;
        mockConfig.getString.mockImplementation(async (key, def) => {
            if (key === 'VRCX_friendLogTableFilters') return JSON.stringify(['Unfriend']);
            return def ?? '[]';
        });
        mockConfig.getBool.mockImplementation(async (_k, def) => Boolean(def));
        mockConfig.getInt.mockImplementation(async (_k, def) => Number(def ?? 0));
    });

    afterEach(() => {
        activePinia?._e?.stop();
        activePinia = null;
    });

    it('awaits persisted filters before querying dates/history, resets date nav when filters change, and passes active types to pagination & RSS refresh', async () => {
        const allUnfriends = Array.from({ length: 25 }, (_, i) => ({
            rowId: -(100 - i),
            created_at: `2026-09-21T${String(23 - Math.floor(i / 2)).padStart(2, '0')}:${i % 2 ? '00' : '30'}:00.000Z`,
            type: 'Unfriend',
            userId: `usr_uf_${i}`,
            displayName: `Unfriended_${i}`
        }));

        const dateCalls = [];
        const histCalls = [];

        mockDb.getHistoryDates.mockImplementation(async (_scope, opts = {}) => {
            dateCalls.push(opts);
            const types = Array.isArray(opts.types) ? opts.types : [];
            if (types.includes('Unfriend')) {
                return {
                    months: [{ month: '2026-09', approxRows: 25 }],
                    minMonth: '2026-09',
                    maxMonth: '2026-09',
                    activeMonth: '2026-09',
                    days: ['2026-09-21'],
                    latestDay: '2026-09-21',
                    earliestDay: '2026-09-21'
                };
            }
            return {
                months: [{ month: '2026-11', approxRows: 5 }],
                minMonth: '2026-11',
                maxMonth: '2026-11',
                activeMonth: '2026-11',
                days: ['2026-11-28'],
                latestDay: '2026-11-28',
                earliestDay: '2026-11-28'
            };
        });

        mockDb.getFriendLogHistory.mockImplementation(async (opts = {}) => {
            histCalls.push(opts);
            const before = opts.beforeCreatedAt || '';
            const inclusive = Boolean(opts.beforeInclusive);
            const types = Array.isArray(opts.types) ? opts.types : [];
            const source = types.includes('Unfriend')
                ? allUnfriends
                : [
                      {
                          rowId: 1,
                          created_at: '2026-11-28T12:00:00.000Z',
                          type: 'DisplayName',
                          userId: 'usr_dn',
                          displayName: 'RenamedUser'
                      }
                  ];
            const filtered = before
                ? source.filter((r) => (inclusive ? r.created_at <= before : r.created_at < before))
                : source;
            return filtered.slice(0, opts.limit || 21);
        });

        const friendStore = useFriendStore();
        friendStore.friendLogTable.pageSize = 20;

        // 1) Initial load defaults to 'all' (full sequential pagination across dates) while awaiting VRCX_friendLogTableFilters
        await friendStore.initFriendLogHistoryTable();
        expect(dateCalls[0].types).toEqual(['Unfriend']);
        expect(histCalls[0].types).toEqual(['Unfriend']);
        expect(histCalls[0].dateFrom).toBe('');
        expect(histCalls[0].dateTo).toBe('');
        expect(friendStore.friendLogDateNav.mode.value).toBe('all');
        expect(friendStore.friendLogDateNav.selectedDate.value).toBe('2026-09-21');
        expect(friendStore.friendLogTable.historyExpanded).toBe(false);
        expect(friendStore.friendLogTable.data.length).toBe(20);
        expect(friendStore.friendLogTable.hasMore).toBe(true);

        // 2) Loading older page passes types=['Unfriend'] and appends remaining 5 rows cleanly
        const added = await friendStore.loadMoreFriendLogHistory();
        expect(added).toBe(5);
        expect(histCalls[1].types).toEqual(['Unfriend']);
        expect(friendStore.friendLogTable.data.length).toBe(25);
        expect(friendStore.friendLogTable.hasMore).toBe(false);

        // 3) Switching date nav to 'day' locks dateFrom/dateTo and sets historyExpanded=true, switching back to 'all' clears bounds
        await friendStore.friendLogDateNav.setMode('day');
        expect(friendStore.friendLogDateNav.mode.value).toBe('day');
        expect(friendStore.friendLogTable.dateFrom).not.toBe('');
        expect(friendStore.friendLogTable.dateTo).not.toBe('');
        expect(friendStore.friendLogTable.historyExpanded).toBe(true);
        await friendStore.friendLogDateNav.setMode('all');
        expect(friendStore.friendLogDateNav.mode.value).toBe('all');
        expect(friendStore.friendLogTable.dateFrom).toBe('');
        expect(friendStore.friendLogTable.dateTo).toBe('');
        expect(friendStore.friendLogTable.historyExpanded).toBe(false);

        // 4) RSS refresh passes active types=['Unfriend'] so unrelated types do not pollute date index
        await friendStore.refreshRecentFriendLogHistory();
        expect(histCalls.some((c) => c.limit === 50 && Array.isArray(c.types) && c.types[0] === 'Unfriend')).toBe(true);

        // 5) Clearing filter resets date nav (preserving 'all' mode) and reloads latest unfiltered history
        friendStore.friendLogTable.filters[0].value = [];
        await friendStore.applyFriendLogFilters();
        expect(dateCalls[dateCalls.length - 1].types).toEqual([]);
        expect(histCalls[histCalls.length - 1].types).toEqual([]);
        expect(friendStore.friendLogDateNav.selectedDate.value).toBe('2026-11-28');
        expect(friendStore.friendLogTable.data.map((r) => r.displayName)).toEqual(['RenamedUser']);
    });

    it('handles mixed ISO formats (+08:00 / Z / .000Z) accurately in cursor computation and RSS recent merge', async () => {
        mockConfig.getString.mockImplementation(async (_k, def) => def ?? '[]');
        mockDb.getHistoryDates.mockResolvedValue({
            months: [
                { month: '2026-11', approxRows: 22 },
                { month: '2026-10', approxRows: 5 }
            ],
            minMonth: '2026-10',
            maxMonth: '2026-11',
            activeMonth: '2026-11',
            days: ['2026-11-20', '2026-11-18'],
            latestDay: '2026-11-20',
            earliestDay: '2026-10-05'
        });

        const mixedRows = [
            { rowId: 1, created_at: '2026-11-20T03:40:00.000Z', type: 'Unfriend', userId: 'u1', displayName: 'N1' },
            { rowId: 2, created_at: '2026-11-18T11:30:00+08:00', type: 'Unfriend', userId: 'u2', displayName: 'SameUtcA' },
            { rowId: 3, created_at: '2026-11-18T03:30:00Z', type: 'Unfriend', userId: 'u3', displayName: 'SameUtcB' },
            { rowId: 4, created_at: '2026-10-05T08:00:00.000Z', type: 'Unfriend', userId: 'u4', displayName: 'OlderOct' }
        ];
        const histCalls = [];
        mockDb.getFriendLogHistory.mockImplementation(async (opts = {}) => {
            histCalls.push(opts);
            if (!opts.beforeCreatedAt && opts.limit === 50) {
                return [
                    {
                        rowId: 5,
                        created_at: '2026-11-20T12:00:00+08:00', // 04:00:00Z (> 03:40:00Z)
                        type: 'Unfriend',
                        userId: 'u5',
                        displayName: 'Plus08New'
                    }
                ];
            }
            if (!opts.beforeCreatedAt) {
                return mixedRows.slice(0, 3);
            }
            return mixedRows.slice(2);
        });

        const friendStore = useFriendStore();
        friendStore.friendLogTable.pageSize = 2;
        await friendStore.initFriendLogHistoryTable();
        expect(friendStore.friendLogTable.data.map((r) => r.displayName)).toEqual(['N1', 'SameUtcA']);
        expect(friendStore.friendLogTable.hasMore).toBe(true);

        // Earliest on page 1 is 2026-11-18T11:30:00+08:00 (03:30Z); loadMore must pick it over Z/2026-11-20
        const added = await friendStore.loadMoreFriendLogHistory();
        expect(added).toBe(2);
        expect(histCalls[1].beforeCreatedAt).toBe('2026-11-18T11:30:00+08:00');
        expect(friendStore.friendLogTable.data.map((r) => r.displayName)).toEqual(['N1', 'SameUtcA', 'SameUtcB', 'OlderOct']);

        // Lock to day 2026-11-20 in day mode and verify +08:00 new event within UTC bounds merges cleanly
        friendStore.friendLogTable.dateFrom = '2026-11-19T16:00:00.000Z';
        friendStore.friendLogTable.dateTo = '2026-11-20T15:59:59.999Z';
        await friendStore.refreshRecentFriendLogHistory();
        expect(friendStore.friendLogTable.data[0].displayName).toBe('Plus08New');
    });

    it('syncs hideUnfriends across route unload, clears date bounds when leaving route, and skips history GET when no available dates exist', async () => {
        mockConfig.getString.mockImplementation(async (_k, def) => def ?? '[]');
        mockConfig.getBool.mockImplementation(async (key, def) => (key === 'VRCX_hideUnfriends' ? true : Boolean(def)));
        mockAppearance.hideUnfriends = true;

        const dateCalls = [];
        const histCalls = [];
        mockDb.getHistoryDates.mockImplementation(async (_scope, opts = {}) => {
            dateCalls.push(opts);
            const exclude = Array.isArray(opts.excludeTypes) ? opts.excludeTypes : [];
            if (exclude.includes('Unfriend') && opts.types?.includes('Unfriend')) {
                return { months: [], minMonth: '', maxMonth: '', activeMonth: '', days: [] };
            }
            return {
                months: [{ month: '2026-11', approxRows: 2 }],
                minMonth: '2026-11',
                maxMonth: '2026-11',
                activeMonth: '2026-11',
                days: ['2026-11-28'],
                latestDay: '2026-11-28',
                earliestDay: '2026-11-28'
            };
        });
        mockDb.getFriendLogHistory.mockImplementation(async (opts = {}) => {
            histCalls.push(opts);
            return [{ rowId: 1, created_at: '2026-11-28T10:00:00.000Z', type: 'Friend', userId: 'u1', displayName: 'F1' }];
        });

        const friendStore = useFriendStore();
        mockRoute.value = { name: 'friend-log', params: {} };
        await new Promise((r) => setTimeout(r, 15));

        // Initialized once in 'all' mode with excludeTypes=['Unfriend'] and single getHistoryDates/getFriendLogHistory pair
        expect(dateCalls.length).toBe(1);
        expect(histCalls.length).toBe(1);
        expect(dateCalls[0].excludeTypes).toEqual(['Unfriend']);
        expect(histCalls[0].excludeTypes).toEqual(['Unfriend']);
        expect(friendStore.friendLogDateNav.mode.value).toBe('all');
        expect(friendStore.friendLogTable.historyExpanded).toBe(false);

        // Switching into 'day' locks date bounds and marks historyExpanded=true until leaving route
        await friendStore.friendLogDateNav.setMode('day');
        expect(friendStore.friendLogTable.historyExpanded).toBe(true);
        expect(friendStore.friendLogTable.dateFrom).not.toBe('');

        // Switching into 'month' also locks month bounds cleanly
        await friendStore.friendLogDateNav.setMode('month');
        expect(friendStore.friendLogDateNav.mode.value).toBe('month');
        expect(friendStore.friendLogTable.historyExpanded).toBe(true);
        expect(friendStore.friendLogTable.dateFrom).not.toBe('');

        // Leave friend-log route -> clears residual bounds & flags so background RSS sync won't trigger invalid refreshes
        mockRoute.value = { name: 'feed', params: {} };
        await new Promise((r) => setTimeout(r, 10));
        expect(friendStore.friendLogTable.dateFrom).toBe('');
        expect(friendStore.friendLogTable.dateTo).toBe('');
        expect(friendStore.friendLogTable.historyExpanded).toBe(false);
        expect(friendStore.friendLogTable.hasMore).toBe(false);

        // Toggle hideUnfriends OFF while off-route (component unmounted) -> store clears filters[2].value cleanly
        mockAppearance.hideUnfriends = false;
        await new Promise((r) => setTimeout(r, 10));
        expect(friendStore.friendLogTable.filters[2].value).toBe(false);

        // Re-enter friend-log with impossible filter -> skips redundant getFriendLogHistory() when months=[]
        friendStore.friendLogTable.filters[0].value = ['Unfriend'];
        friendStore.friendLogTable.filters[2].value = true;
        histCalls.length = 0;
        await friendStore.applyFriendLogFilters();
        expect(histCalls.length).toBe(0);
        expect(friendStore.friendLogTable.data).toEqual([]);
        expect(friendStore.friendLogTable.hasMore).toBe(false);
    });

    it('keeps hasMore enabled and advances loadMore via _cloudNextCursor when cloud backend stops at bounded chunk limit', async () => {
        mockConfig.getString.mockImplementation(async (_k, def) => def ?? '[]');
        mockDb.getHistoryDates.mockResolvedValue({
            months: [
                { month: '2026-11', approxRows: 5 },
                { month: '2024-06', approxRows: 5 }
            ],
            minMonth: '2024-06',
            maxMonth: '2026-11',
            activeMonth: '2026-11',
            days: ['2026-11-20'],
            latestDay: '2026-11-20',
            earliestDay: '2024-06-01'
        });

        const calls = [];
        mockDb.getFriendLogHistory.mockImplementation(async (opts = {}) => {
            calls.push(opts);
            if (!opts.beforeCreatedAt) {
                const page1 = [
                    { rowId: 1, created_at: '2026-11-20T03:40:00.000Z', type: 'Unfriend', userId: 'u1', displayName: 'EarlyRow' }
                ];
                Object.defineProperties(page1, {
                    _cloudHasMore: { value: true, enumerable: false },
                    _cloudNextCursor: { value: '2024-06-15T00:00:00.000Z', enumerable: false }
                });
                return page1;
            }
            return [
                { rowId: 2, created_at: '2024-06-01T10:00:00.000Z', type: 'Unfriend', userId: 'u2', displayName: 'DeepOlderRow' }
            ];
        });

        const friendStore = useFriendStore();
        friendStore.friendLogTable.pageSize = 20;
        await friendStore.initFriendLogHistoryTable();
        expect(friendStore.friendLogTable.data.map((r) => r.displayName)).toEqual(['EarlyRow']);
        expect(friendStore.friendLogTable.hasMore).toBe(true);

        const added = await friendStore.loadMoreFriendLogHistory();
        expect(added).toBe(1);
        expect(calls[1].beforeCreatedAt).toBe('2024-06-15T00:00:00.000Z');
        expect(friendStore.friendLogTable.data.map((r) => r.displayName)).toEqual(['EarlyRow', 'DeepOlderRow']);
        expect(friendStore.friendLogTable.hasMore).toBe(false);
    });

    it('forwards _cloudNextSkipChunks and _cloudNextInclusive on loadMore and retries once when 0 rows advance skipChunks', async () => {
        mockConfig.getString.mockImplementation(async (_k, def) => def ?? '[]');
        mockDb.getHistoryDates.mockResolvedValue({
            months: [{ month: '2026-11', approxRows: 5 }],
            minMonth: '2026-11',
            maxMonth: '2026-11',
            activeMonth: '2026-11',
            days: ['2026-11-20'],
            latestDay: '2026-11-20',
            earliestDay: '2026-11-20'
        });

        const carriedRow = {
            rowId: 99,
            created_at: '2026-11-19T15:00:00.000Z',
            type: 'Unfriend',
            userId: 'u99',
            displayName: 'CarriedDeferredFromCall1'
        };
        const calls = [];
        let callIndex = 0;
        mockDb.getFriendLogHistory.mockImplementation(async (opts = {}) => {
            calls.push(opts);
            callIndex++;
            if (callIndex === 1) {
                const initRows = [
                    { rowId: 1, created_at: '2026-11-20T03:40:00.000Z', type: 'Unfriend', userId: 'u1', displayName: 'Page1Row' }
                ];
                Object.defineProperties(initRows, {
                    _cloudHasMore: { value: true, enumerable: false },
                    _cloudNextCursor: { value: '2026-11-20T00:00:00.000Z', enumerable: false },
                    _cloudNextInclusive: { value: false, enumerable: false },
                    _cloudNextSkipChunks: { value: ['legacy_core_chunks:L:1'], enumerable: false },
                    _cloudDeferredRows: { value: [carriedRow], enumerable: false }
                });
                return initRows;
            }
            if (callIndex === 2) {
                const emptyAdvance = [];
                Object.defineProperties(emptyAdvance, {
                    _cloudHasMore: { value: true, enumerable: false },
                    _cloudNextCursor: { value: '2026-11-20T00:00:00.000Z', enumerable: false },
                    _cloudNextInclusive: { value: false, enumerable: false },
                    _cloudNextSkipChunks: {
                        value: ['legacy_core_chunks:L:1', 'legacy_core_chunks:L:2'],
                        enumerable: false
                    },
                    _cloudDeferredRows: { value: [carriedRow], enumerable: false }
                });
                return emptyAdvance;
            }
            return [
                ...(Array.isArray(opts.deferredRows) ? opts.deferredRows : []),
                { rowId: 2, created_at: '2026-11-19T12:00:00.000Z', type: 'Unfriend', userId: 'u2', displayName: 'RetriedStraddlerRow' }
            ];
        });

        const friendStore = useFriendStore();
        friendStore.friendLogTable.pageSize = 20;
        await friendStore.initFriendLogHistoryTable();
        expect(friendStore.friendLogTable.hasMore).toBe(true);

        const added = await friendStore.loadMoreFriendLogHistory();
        expect(added).toBe(2);
        expect(calls[1].beforeCreatedAt).toBe('2026-11-20T00:00:00.000Z');
        expect(calls[1].beforeInclusive).toBe(false);
        expect(calls[1].skipChunks).toEqual(['legacy_core_chunks:L:1']);
        expect(calls[1].deferredRows).toEqual([carriedRow]);
        expect(calls[2].beforeCreatedAt).toBe('2026-11-20T00:00:00.000Z');
        expect(calls[2].beforeInclusive).toBe(false);
        expect(calls[2].skipChunks).toEqual(['legacy_core_chunks:L:1', 'legacy_core_chunks:L:2']);
        expect(calls[2].deferredRows).toEqual([carriedRow]);
        expect(friendStore.friendLogTable.data.map((r) => r.displayName)).toEqual([
            'Page1Row',
            'CarriedDeferredFromCall1',
            'RetriedStraddlerRow'
        ]);
        expect(friendStore.friendLogTable.hasMore).toBe(false);
    });
});
