import { computed, reactive, ref, shallowRef, watch } from 'vue';
import { defineStore } from 'pinia';
import { useRouter } from 'vue-router';

import { i18n } from '../plugins/i18n';
import {
    compareByCreatedAtAscending,
    createRateLimiter,
    executeWithBackoff,
    getFriendsSortFunction,
    isRealInstance
} from '../shared/utils';
import { getUserMemo } from '../coordinators/memoCoordinator';
import { friendRequest, userRequest } from '../api';
import { runInitFriendsListFlow } from '../coordinators/friendSyncCoordinator';
import { runPendingOfflineTickFlow, runUpdateFriendFlow } from '../coordinators/friendPresenceCoordinator';
import { updateFriendship, runUpdateFriendshipsFlow } from '../coordinators/friendRelationshipCoordinator';
import { applyUser } from '../coordinators/userCoordinator';
import { AppDebug } from '../services/appConfig';
import { createHistoryDateController, resolveHistoryPageBatchSize } from '../composables/useHistoryDateNavigation';
import { database, dbVars } from '../services/database';
import { cloudState, isTwoFactorFallbackActive } from '../ipc-web/cloudState';
import { hydrateHistoryTableFromSwr, writeCachedTablePage } from '../ipc-web/webSwrCache';
import { useAppearanceSettingsStore } from './settings/appearance';
import { useFavoriteStore } from './favorite';
import { useGeneralSettingsStore } from './settings/general';
import { useGroupStore } from './group';
import { useLocationStore } from './location';
import { useUserStore } from './user';
import { useDashboardStore } from './dashboard';
import { watchState } from '../services/watchState';

import configRepository from '../services/config';

import * as workerTimers from 'worker-timers';

export const useFriendStore = defineStore('Friend', () => {
    const appearanceSettingsStore = useAppearanceSettingsStore();
    const generalSettingsStore = useGeneralSettingsStore();
    const userStore = useUserStore();
    const groupStore = useGroupStore();
    const locationStore = useLocationStore();
    const dashboardStore = useDashboardStore();

    const router = useRouter();

    const state = reactive({
        friendNumber: 0
    });

    const friendLog = new Map();

    const friends = reactive(new Map());

    const localFavoriteFriends = reactive(new Set());
    const sortedFriends = shallowRef([]);
    let sortedFriendsBatchDepth = 0;
    let pendingSortedFriendsRebuild = false;
    let allUserStatsRequestId = 0;
    let allUserMutualCountRequestId = 0;
    let allUserMutualOptedOutRequestId = 0;

    const derivedDebugCounters = reactive({
        allFavoriteFriendIds: 0,
        allFavoriteOnlineFriends: 0,
        vipFriends: 0,
        onlineFriends: 0,
        activeFriends: 0,
        offlineFriends: 0,
        friendsInSameInstance: 0
    });

    /**
     * Tracks recomputes for the hottest friend-derived lists.
     * Guarded by AppDebug.debugRecompute so normal behavior stays unchanged.
     *
     * @param {keyof typeof derivedDebugCounters} name
     * @param {number} resultSize
     */
    function trackDerivedDebug(name, resultSize) {
        derivedDebugCounters[name] += 1;
        if (!AppDebug.debugRecompute) {
            return;
        }
        console.log('[friendStore derived]', {
            name,
            count: derivedDebugCounters[name],
            resultSize,
            friendCount: friends.size,
            sortMethods: appearanceSettingsStore.sidebarSortMethods
        });
    }

    function resetDerivedDebugCounters() {
        for (const key in derivedDebugCounters) {
            derivedDebugCounters[key] = 0;
        }
        if (AppDebug.debugRecompute) {
            console.log('[friendStore derived] counters reset');
        }
    }

    /**
     * @returns {Record<string, number>}
     */
    function getDerivedDebugCounters() {
        const snapshot = { ...derivedDebugCounters };
        if (AppDebug.debugRecompute) {
            console.log('[friendStore derived] counters snapshot', snapshot);
        }
        return snapshot;
    }

    const allFavoriteFriendIds = computed(() => {
        const favoriteStore = useFavoriteStore();
        const groups = generalSettingsStore.localFavoriteFriendsGroups;
        const set = new Set();
        for (const ref of favoriteStore.cachedFavorites.values()) {
            if (ref.type === 'friend' && (groups.length === 0 || groups.includes(ref.$groupKey))) {
                set.add(ref.favoriteId);
            }
        }
        let localGroups = groups.filter((key) => key.startsWith('local:')).map((key) => key.replace('local:', ''));
        if (groups.length === 0) {
            // Use all groups when no groups are selected
            localGroups = Object.keys(favoriteStore.localFriendFavorites);
        }
        for (const groupName of localGroups) {
            const userIds = favoriteStore.localFriendFavorites[groupName];
            if (userIds) {
                for (const id of userIds) {
                    set.add(id);
                }
            }
        }
        trackDerivedDebug('allFavoriteFriendIds', set.size);
        return set;
    });

    /**
     * @returns {(a: object, b: object) => number}
     */
    function getSortedFriendsComparator() {
        return getFriendsSortFunction(appearanceSettingsStore.sidebarSortMethods);
    }

    /**
     * @param {string} id
     * @returns {number}
     */
    function findSortedFriendIndex(id) {
        return sortedFriends.value.findIndex((friend) => friend.id === id);
    }

    function rebuildSortedFriends() {
        sortedFriends.value = Array.from(friends.values()).sort(getSortedFriendsComparator());
        pendingSortedFriendsRebuild = false;
    }

    function beginSortedFriendsBatch() {
        sortedFriendsBatchDepth += 1;
    }

    function endSortedFriendsBatch() {
        if (sortedFriendsBatchDepth === 0) {
            return;
        }
        sortedFriendsBatchDepth -= 1;
        if (sortedFriendsBatchDepth === 0 && pendingSortedFriendsRebuild) {
            rebuildSortedFriends();
        }
    }

    /**
     * @template T
     * @param {() => T} fn
     * @returns {T}
     */
    function runInSortedFriendsBatch(fn) {
        beginSortedFriendsBatch();
        try {
            return fn();
        } finally {
            endSortedFriendsBatch();
        }
    }

    /**
     * @param {string} id
     */
    function removeSortedFriend(id) {
        if (sortedFriendsBatchDepth > 0) {
            pendingSortedFriendsRebuild = true;
            return;
        }
        const index = findSortedFriendIndex(id);
        if (index === -1) {
            return;
        }
        const next = sortedFriends.value.slice();
        next.splice(index, 1);
        sortedFriends.value = next;
    }

    /**
     * @param {object | string} input
     */
    function reindexSortedFriend(input) {
        const ctx = typeof input === 'string' ? friends.get(input) : input;
        if (!ctx) {
            return;
        }
        if (sortedFriendsBatchDepth > 0) {
            pendingSortedFriendsRebuild = true;
            return;
        }
        const compare = getSortedFriendsComparator();
        const next = sortedFriends.value.slice();
        const existingIndex = next.findIndex((friend) => friend.id === ctx.id);
        if (existingIndex !== -1) {
            next.splice(existingIndex, 1);
        }
        let low = 0;
        let high = next.length;
        while (low < high) {
            const mid = Math.floor((low + high) / 2);
            if (compare(next[mid], ctx) <= 0) {
                low = mid + 1;
            } else {
                high = mid;
            }
        }
        next.splice(low, 0, ctx);
        sortedFriends.value = next;
    }

    const allOnlineFriends = computed(() => sortedFriends.value.filter((f) => f.state === 'online'));

    const allFavoriteOnlineFriends = computed(() => {
        const favoriteIds = allFavoriteFriendIds.value;
        const result = allOnlineFriends.value.filter((f) => favoriteIds.has(f.id));
        trackDerivedDebug('allFavoriteOnlineFriends', result.length);
        return result;
    });

    const isRefreshFriendsLoading = ref(false);
    const onlineFriendCount = ref(0);

    const pendingOfflineDelay = 170000;
    let pendingOfflineWorker = null;
    const pendingOfflineMap = new Map();

    const FRIENDLOG_CLOUD_MAX_REQUEST_LIMIT = 200;
    let friendLogLoadEpoch = 0;
    let friendLogCloudNextCursor = '';
    let friendLogCloudNextInclusive = true;
    /** @type {string[]} */
    let friendLogCloudNextSkipChunks = [];
    /** @type {any[]} */
    let friendLogCloudNextDeferredRows = [];

    const clearFriendLogCloudContinuation = () => {
        friendLogCloudNextCursor = '';
        friendLogCloudNextInclusive = true;
        friendLogCloudNextSkipChunks = [];
        friendLogCloudNextDeferredRows = [];
    };

    const setFriendLogCloudContinuation = (hint) => {
        friendLogCloudNextCursor = hint.nextCursor;
        friendLogCloudNextInclusive = hint.nextInclusive;
        friendLogCloudNextSkipChunks = hint.nextSkipChunks;
        friendLogCloudNextDeferredRows = hint.nextDeferredRows;
    };

    const readCloudContinuationHint = (rows) => {
        const meta = /** @type {any} */ (rows);
        const nextCursor =
            meta && meta._cloudHasMore && typeof meta._cloudNextCursor === 'string'
                ? meta._cloudNextCursor.trim()
                : '';
        if (!nextCursor) {
            return {
                hasMoreHint: false,
                nextCursor: '',
                nextInclusive: true,
                /** @type {string[]} */
                nextSkipChunks: [],
                /** @type {any[]} */
                nextDeferredRows: []
            };
        }
        return {
            hasMoreHint: true,
            nextCursor,
            nextInclusive: typeof meta._cloudNextInclusive === 'boolean' ? meta._cloudNextInclusive : true,
            nextSkipChunks: Array.isArray(meta._cloudNextSkipChunks)
                ? meta._cloudNextSkipChunks.map((k) => String(k || '').trim()).filter(Boolean)
                : [],
            nextDeferredRows: Array.isArray(meta._cloudDeferredRows) ? [...meta._cloudDeferredRows] : []
        };
    };

    const friendLogTable = ref({
        data: [],
        filters: /** @type {import('@/types/vrcx').TableFilter[]} */ ([
            {
                prop: 'type',
                value: []
            },
            {
                prop: 'displayName',
                value: ''
            },
            {
                prop: 'type',
                value: false,
                filterFn: (row, filter) => !(filter.value && row.type === 'Unfriend')
            }
        ]),
        pageSize: resolveHistoryPageBatchSize('friendLog', 20, FRIENDLOG_CLOUD_MAX_REQUEST_LIMIT),
        pageSizeLinked: true,
        dateFrom: '',
        dateTo: '',
        loading: false,
        loadingMore: false,
        hasMore: false,
        historyExpanded: false
    });

    function getFriendLogCloudPageSize() {
        const raw = Number(friendLogTable.value.pageSize);
        if (Number.isFinite(raw) && raw > 0) {
            return Math.min(Math.max(Math.floor(raw), 1), FRIENDLOG_CLOUD_MAX_REQUEST_LIMIT);
        }
        return resolveHistoryPageBatchSize('friendLog', 20, FRIENDLOG_CLOUD_MAX_REQUEST_LIMIT);
    }

    function getFriendLogServerFilters() {
        const rawTypes = Array.isArray(friendLogTable.value.filters?.[0]?.value)
            ? friendLogTable.value.filters[0].value
            : [];
        const types = rawTypes.map((v) => String(v || '').trim()).filter(Boolean);
        const hideUnfriends = Boolean(friendLogTable.value.filters?.[2]?.value);
        const excludeTypes = hideUnfriends ? ['Unfriend'] : [];
        return { types, excludeTypes };
    }

    /**
     * Checks whether the current router location displays FriendLog (route or dashboard panel).
     *
     * @param {{ name?: unknown; params?: { id?: unknown } }} [route]
     * @returns {boolean}
     */
    function isFriendLogRouteActive(route = router.currentRoute.value) {
        if (!route) return false;
        const isDashboardPanel =
            route.name === 'dashboard' && dashboardStore.getDashboard(route.params?.id, 'friend-log');
        return route.name === 'friend-log' || Boolean(isDashboardPanel);
    }

    function setFriendLogPageSize(size) {
        const next = Number(size);
        if (!Number.isFinite(next) || next <= 0) return;
        if (!database.supportsHistoryCursorPagination && !friendLogDateNav.enabled.value) {
            friendLogTable.value.pageSize = Math.floor(next);
            return;
        }
        const normalized = Math.min(Math.max(Math.floor(next), 1), FRIENDLOG_CLOUD_MAX_REQUEST_LIMIT);
        const changed = normalized !== friendLogTable.value.pageSize;
        friendLogTable.value.pageSize = normalized;
        if (changed) {
            initFriendLogHistoryTable();
        }
    }

    function parseFriendLogTsMs(raw) {
        if (typeof raw !== 'string') return Number.NaN;
        const trimmed = raw.trim();
        if (!trimmed) return Number.NaN;
        return Date.parse(trimmed);
    }

    function compareFriendLogTs(a, b) {
        const msA = parseFriendLogTsMs(a);
        const msB = parseFriendLogTsMs(b);
        if (Number.isFinite(msA) && Number.isFinite(msB) && msA !== msB) {
            return msA - msB;
        }
        return String(a ?? '').localeCompare(String(b ?? ''));
    }

    const friendLogDateNav = createHistoryDateController(
        'friendlog',
        async ({ mode, dateFrom, dateTo }) => {
            friendLogTable.value.dateFrom = mode === 'all' ? '' : dateFrom;
            friendLogTable.value.dateTo = mode === 'all' ? '' : dateTo;
            await initFriendLogHistoryTable();
        },
        {
            getFilterParams: getFriendLogServerFilters,
            defaultMode: 'all',
            allowAllMode: true
        }
    );

    async function applyFriendLogFilters({ resetDateNav = true } = {}) {
        if (resetDateNav && friendLogDateNav.enabled.value) {
            friendLogDateNav.reset({ preserveMode: true });
        }
        friendLogTable.value.dateFrom = '';
        friendLogTable.value.dateTo = '';
        clearFriendLogCloudContinuation();
        await initFriendLogHistoryTable();
    }

    watch(
        () => appearanceSettingsStore.hideUnfriends,
        (newValue, oldValue) => {
            const next = Boolean(newValue);
            const prev = Boolean(friendLogTable.value.filters[2].value);
            friendLogTable.value.filters[2].value = next;
            if (oldValue !== undefined && next !== prev && watchState.isLoggedIn && isFriendLogRouteActive()) {
                applyFriendLogFilters();
            }
        }
    );

    watch(
        [
            () => router.currentRoute.value?.name,
            () => router.currentRoute.value?.params?.id,
            () => dashboardStore.dashboards,
            () => watchState.isLoggedIn
        ],
        ([routeName, routeId, , isLoggedIn]) => {
            if (!isLoggedIn) {
                friendLogLoadEpoch++;
                clearFriendLogCloudContinuation();
                friendLogTable.value.data = [];
                friendLogTable.value.dateFrom = '';
                friendLogTable.value.dateTo = '';
                friendLogTable.value.hasMore = false;
                friendLogTable.value.loadingMore = false;
                friendLogTable.value.historyExpanded = false;
                friendLogDateNav.reset();
                return;
            }
            const routeStub = { name: routeName, params: { id: routeId } };
            if (isFriendLogRouteActive(routeStub) && isLoggedIn) {
                initFriendLogHistoryTable();
            } else {
                friendLogLoadEpoch++;
                clearFriendLogCloudContinuation();
                friendLogTable.value.data = [];
                friendLogTable.value.dateFrom = '';
                friendLogTable.value.dateTo = '';
                friendLogTable.value.hasMore = false;
                friendLogTable.value.loadingMore = false;
                friendLogTable.value.historyExpanded = false;
                friendLogDateNav.reset();
            }
        },
        { immediate: true }
    );

    const vipFriends = computed(() => {
        const result = allOnlineFriends.value.filter((f) => f.isVIP);
        trackDerivedDebug('vipFriends', result.length);
        return result;
    });

    const onlineFriends = computed(() => {
        const result = allOnlineFriends.value.filter((f) => !f.isVIP);
        trackDerivedDebug('onlineFriends', result.length);
        return result;
    });

    const activeFriends = computed(() => {
        const result = sortedFriends.value.filter((f) => f.state === 'active');
        trackDerivedDebug('activeFriends', result.length);
        return result;
    });

    const offlineFriends = computed(() => {
        const result = sortedFriends.value.filter((f) => f.state === 'offline' || !f.state);
        trackDerivedDebug('offlineFriends', result.length);
        return result;
    });

    const friendsInSameInstance = computed(() => {
        const friendsList = {};

        sortedFriends.value.forEach((friend) => {
            if (friend.state !== 'online') {
                return;
            }
            if (!friend.ref?.$location) {
                return;
            }

            let locationTag = friend.ref.$location.tag;
            if (!friend.ref.$location.isRealInstance && locationStore.lastLocation.friendList.has(friend.id)) {
                locationTag = locationStore.lastLocation.location;
            }
            const isReal = isRealInstance(locationTag);
            if (!isReal) {
                return;
            }

            if (!friendsList[locationTag]) {
                friendsList[locationTag] = [];
            }
            friendsList[locationTag].push(friend);
        });

        const sortedFriendsList = [];
        for (const group of Object.values(friendsList)) {
            if (group.length > 1) {
                // Group order already matches the globally sorted online list.
                sortedFriendsList.push(group);
            }
        }

        const result = sortedFriendsList.sort((a, b) => b.length - a.length);
        trackDerivedDebug('friendsInSameInstance', result.length);
        return result;
    });

    watch(
        () => watchState.isLoggedIn,
        (isLoggedIn) => {
            friends.clear();
            sortedFriends.value = [];
            pendingSortedFriendsRebuild = false;
            state.friendNumber = 0;
            friendLog.clear();
            friendLogTable.value.data = [];
            groupStore.clearGroupInstances();
            onlineFriendCount.value = 0;
            pendingOfflineMap.clear();
            if (isLoggedIn) {
                runInitFriendsListFlow(i18n.global.t);
                pendingOfflineWorkerFunction();
            } else {
                if (pendingOfflineWorker !== null) {
                    workerTimers.clearInterval(pendingOfflineWorker);
                    pendingOfflineWorker = null;
                }
            }
        },
        { flush: 'sync' }
    );

    watch(
        () => appearanceSettingsStore.sidebarSortMethods,
        () => {
            rebuildSortedFriends();
        },
        { deep: true }
    );

    watch(
        () => watchState.isFriendsLoaded,
        (isFriendsLoaded) => {
            if (isFriendsLoaded) {
                updateOnlineFriendCounter();
            }
        },
        { flush: 'sync' }
    );

    async function init() {
        const initDefaultPageSize = friendLogTable.value.pageSize;
        try {
            const [raw, hideUnfriendsCfg, defaultTablePageSize] = await Promise.all([
                configRepository.getString('VRCX_friendLogTableFilters', '[]'),
                typeof configRepository.getBool === 'function'
                    ? configRepository.getBool('VRCX_hideUnfriends', false)
                    : Promise.resolve(false),
                typeof configRepository.getInt === 'function'
                    ? configRepository.getInt('VRCX_tablePageSize', 20)
                    : Promise.resolve(20)
            ]);
            const friendLogTableFiltersValue = JSON.parse(raw || '[]');
            friendLogTable.value.filters[0].value = Array.isArray(friendLogTableFiltersValue)
                ? friendLogTableFiltersValue
                : [];
            friendLogTable.value.filters[2].value = Boolean(appearanceSettingsStore.hideUnfriends || hideUnfriendsCfg);
            if (friendLogTable.value.pageSize === initDefaultPageSize) {
                const fallbackPageSize =
                    Number(appearanceSettingsStore.tablePageSize) > 0
                        ? Number(appearanceSettingsStore.tablePageSize)
                        : Number(defaultTablePageSize) > 0
                          ? Number(defaultTablePageSize)
                          : 20;
                friendLogTable.value.pageSize = resolveHistoryPageBatchSize(
                    'friendLog',
                    fallbackPageSize,
                    FRIENDLOG_CLOUD_MAX_REQUEST_LIMIT
                );
            }
        } catch {
            friendLogTable.value.filters[0].value = [];
        }
    }

    const friendFiltersReady = init();

    function updateLocalFavoriteFriends() {
        localFavoriteFriends.clear();
        for (const id of allFavoriteFriendIds.value) {
            localFavoriteFriends.add(id);
        }
        updateSidebarFavorites();
    }

    function updateSidebarFavorites() {
        runInSortedFriendsBatch(() => {
            for (const ctx of friends.values()) {
                const isVIP = localFavoriteFriends.has(ctx.id);
                if (ctx.isVIP === isVIP) {
                    continue;
                }
                ctx.isVIP = isVIP;
                reindexSortedFriend(ctx);
            }
        });
    }

    async function pendingOfflineWorkerFunction() {
        pendingOfflineWorker = workerTimers.setInterval(() => {
            runPendingOfflineTickFlow();
        }, 1000);
    }

    /**
     * @param {string} id
     */
    function deleteFriend(id) {
        const ctx = friends.get(id);
        if (typeof ctx === 'undefined') {
            return;
        }
        friends.delete(id);
        removeSortedFriend(id);
    }

    /**
     * @param ref
     */
    function refreshFriendsStatus(ref) {
        return runInSortedFriendsBatch(() => {
            let id;
            const map = new Map();
            for (id of ref.friends) {
                map.set(id, 'offline');
            }
            for (id of ref.offlineFriends) {
                map.set(id, 'offline');
            }
            for (id of ref.activeFriends) {
                map.set(id, 'active');
            }
            for (id of ref.onlineFriends) {
                map.set(id, 'online');
            }
            const added = [];
            const removed = [];
            for (const friend of map) {
                const [id, state_input] = friend;
                if (friends.has(id)) {
                    runUpdateFriendFlow(id, state_input);
                } else {
                    addFriend(id, state_input);
                    added.push(id);
                }
            }
            for (id of friends.keys()) {
                if (map.has(id) === false) {
                    deleteFriend(id);
                    removed.push(id);
                }
            }
            return { added, removed };
        });
    }

    /**
     * @param {string} id
     * @param {string | null} state_input
     */
    function addFriend(id, state_input = undefined) {
        if (friends.has(id)) {
            return;
        }
        const ref = userStore.cachedUsers.get(id);
        const isVIP = localFavoriteFriends.has(id);
        let name = '';
        const friend = friendLog.get(id);
        if (friend) {
            name = friend.displayName;
        }
        const ctx = reactive({
            id,
            state: state_input || 'offline',
            isVIP,
            ref,
            name,
            pendingOffline: false,
            $nickName: ''
        });
        if (watchState.isFriendsLoaded) {
            getUserMemo(id);
        }
        if (typeof ref === 'undefined') {
            const friendLogRef = friendLog.get(id);
            if (friendLogRef?.displayName) {
                ctx.name = friendLogRef.displayName;
            }
        } else {
            ctx.name = ref.name;
        }
        friends.set(id, ctx);
        if (!isTwoFactorFallbackActive() && userStore.currentUser?.id) {
            watchState.isLoggedIn = true;
        }
        // Startup fill flow:
        //
        // login
        // -> runInitFriendsListFlow()
        // -> initFriendLog() / getFriendLog()
        // -> refreshFriendsStatus(currentUser)
        // -> addFriend(...)
        // -> friends.set(id, ctx)
        // -> reindexSortedFriend(ctx)
        //
        // During batch init, reindexSortedFriend() only marks the list dirty.
        // When the batch ends:
        // -> rebuildSortedFriends()
        // -> sortedFriends = sorted(Array.from(friends.values()))
        //
        // After full friend payloads arrive:
        // -> applyUser(friend)
        // -> update ctx.ref / ctx.name
        // -> reindexSortedFriend(ctx)
        // -> batch end
        // -> rebuildSortedFriends()
        reindexSortedFriend(ctx);
    }

    /**
     * @returns {Promise< any []>}
     */
    async function refreshFriends() {
        isRefreshFriendsLoading.value = true;
        const isWebMode = typeof WEB !== 'undefined' && WEB;
        try {
            let friends;
            if (isWebMode) {
                // Fetch online and offline friend pages in parallel so webApiRemote coalesces
                // same-tick page GETs into a single /api/vrc/execute-batch hitting DB_CACHE in 1 RTT.
                const [onlineFriends, offlineFriends] = await Promise.all([
                    bulkRefreshFriends({ offline: false }),
                    bulkRefreshFriends({ offline: true })
                ]);
                friends = onlineFriends.concat(offlineFriends);
            } else {
                const onlineFriends = await bulkRefreshFriends({
                    offline: false
                });
                const offlineFriends = await bulkRefreshFriends({
                    offline: true
                });
                friends = onlineFriends.concat(offlineFriends);
                friends = await refetchBrokenFriends(friends);
                if (!watchState.isFriendsLoaded) {
                    friends = await refreshRemainingFriends(friends);
                }
            }

            isRefreshFriendsLoading.value = false;
            return friends;
        } catch (err) {
            isRefreshFriendsLoading.value = false;
            throw err;
        }
    }

    /**
     * @param {object} args
     * @returns {Promise< any []>}
     */
    async function bulkRefreshFriends(args) {
        // API offset limit *was* 5000
        // it is now 7500
        const isWebMode = typeof WEB !== 'undefined' && WEB;
        const MAX_OFFSET = 7500;
        const PAGE_SIZE = isWebMode ? 100 : 50;
        const knownExpectedCount = isWebMode
            ? args?.offline
                ? Array.isArray(userStore.currentUser?.offlineFriends)
                    ? userStore.currentUser.offlineFriends.length
                    : 0
                : (Array.isArray(userStore.currentUser?.onlineFriends)
                      ? userStore.currentUser.onlineFriends.length
                      : 0) +
                  (Array.isArray(userStore.currentUser?.activeFriends)
                      ? userStore.currentUser.activeFriends.length
                      : 0)
            : 0;
        const expectedPages = knownExpectedCount > 0 ? Math.ceil(knownExpectedCount / PAGE_SIZE) : 1;
        const CONCURRENCY = isWebMode ? Math.min(4, Math.max(1, expectedPages)) : 5;
        const RATE_PER_MINUTE = 60;
        const MAX_RETRY = 5;
        const RETRY_BASE_DELAY = 1000;

        const rateLimiter = createRateLimiter({
            limitPerInterval: RATE_PER_MINUTE,
            intervalMs: 60_000
        });

        /**
         * @param offset
         */
        async function fetchPage(offset) {
            const result = await executeWithBackoff(
                async () => {
                    const { json } = await friendRequest.getFriends({
                        ...args,
                        n: PAGE_SIZE,
                        offset
                    });
                    return Array.isArray(json) ? json : [];
                },
                {
                    maxRetries: MAX_RETRY,
                    baseDelay: RETRY_BASE_DELAY,
                    shouldRetry: (err) => err?.status === 429 || (err?.message || '').includes('429')
                }
            );
            return result;
        }

        let nextOffset = 0;
        let stopFlag = false;
        const friends = [];

        function getNextOffset(workerIndex) {
            if (stopFlag) return null;
            // Beyond the known expected page window, let only worker 0 probe tail pages to avoid empty cache misses.
            if (isWebMode && workerIndex > 0 && nextOffset >= expectedPages * PAGE_SIZE) {
                return null;
            }
            const cur = nextOffset;
            nextOffset += PAGE_SIZE;
            if (cur > MAX_OFFSET) return null;
            return cur;
        }

        async function worker(workerIndex) {
            while (true) {
                const offset = getNextOffset(workerIndex);
                if (offset === null) break;

                await rateLimiter.wait();

                const page = await fetchPage(offset);
                if (page.length === 0) {
                    stopFlag = true;
                    break;
                }
                friends.push(...page);
                if (isWebMode && page.length < PAGE_SIZE) {
                    stopFlag = true;
                    break;
                }
            }
        }

        await Promise.all(Array.from({ length: CONCURRENCY }, (_, idx) => worker(idx)));

        return friends;
    }

    /**
     * @param {Array} friendsArray
     * @returns {Promise< any >}
     */
    async function refetchBrokenFriends(friendsArray) {
        // attempt to fix broken data from bulk friend fetch
        for (let i = 0; i < friendsArray.length; i++) {
            const friend = friendsArray[i];
            try {
                // we don't update friend state here, it's not reliable
                let state_input = 'offline';
                if (friend.platform === 'web') {
                    state_input = 'active';
                } else if (friend.platform) {
                    state_input = 'online';
                }
                const ref = friends.get(friend.id);
                if (ref?.state !== state_input) {
                    if (AppDebug.debugFriendState) {
                        console.log(
                            `Refetching friend state it does not match ${friend.displayName} from ${ref?.state} to ${state_input}`,
                            friend
                        );
                    }
                    const args = await userRequest.getUser({
                        userId: friend.id
                    });
                    friendsArray[i] = args.json;
                } else if (friend.location === 'traveling') {
                    if (AppDebug.debugFriendState) {
                        console.log('Refetching traveling friend', friend.displayName);
                    }
                    const args = await userRequest.getUser({
                        userId: friend.id
                    });
                    friendsArray[i] = args.json;
                }
            } catch (err) {
                console.error(err);
            }
        }
        return friendsArray;
    }

    /**
     * @param {Array} friends
     * @returns {Promise< any >}
     */
    async function refreshRemainingFriends(friends) {
        const friendsSet = new Set(friends.map((x) => x.id));
        for (const userId of userStore.currentUser.friends) {
            if (!friendsSet.has(userId)) {
                try {
                    if (!watchState.isLoggedIn) {
                        console.error(`User isn't logged in`);
                        return friends;
                    }
                    console.log('Fetching remaining friend', userId);
                    const args = await userRequest.getUser({ userId });
                    friends.push(args.json);
                } catch (err) {
                    console.error(err);
                }
            }
        }
        return friends;
    }

    /**
     * @returns {Promise<void>}
     */
    /**
     * @param forceUpdate
     */
    function updateOnlineFriendCounter(forceUpdate = false) {
        const onlineFriendCounts = vipFriends.value.length + onlineFriends.value.length;
        if (onlineFriendCounts !== onlineFriendCount.value || forceUpdate) {
            AppApi.ExecuteVrOverlayFunction('updateOnlineFriendCount', `${onlineFriendCounts}`);
            onlineFriendCount.value = onlineFriendCounts;
        }
    }

    async function getAllUserStats() {
        let ref;
        let item;
        const userIds = [];
        const displayNames = [];
        for (const ctx of friends.values()) {
            userIds.push(ctx.id);
            if (ctx.ref?.displayName) {
                displayNames.push(ctx.ref.displayName);
            }
        }
        if (!userIds.length) {
            return;
        }

        const requestId = ++allUserStatsRequestId;

        const data = await database.getAllUserStats(userIds, displayNames);
        if (requestId !== allUserStatsRequestId) {
            return;
        }

        const dataByDisplayName = new Map();
        const friendsByDisplayName = new Map();

        for (const ref of data) {
            if (ref.displayName && ref.userId) {
                dataByDisplayName.set(ref.displayName, ref.userId);
            }
        }

        for (const ref of friends.values()) {
            if (ref?.ref?.id && ref.ref.displayName) {
                friendsByDisplayName.set(ref.ref.displayName, ref.id);
            }
        }

        const friendListMap = new Map();
        for (item of data) {
            if (!item.userId) {
                // find userId from previous data with matching displayName
                item.userId = dataByDisplayName.get(item.displayName);

                // if still no userId, find userId from friends list
                if (!item.userId) {
                    item.userId = friendsByDisplayName.get(item.displayName);
                }

                // if still no userId, skip
                if (!item.userId) {
                    continue;
                }
            }

            const friend = friendListMap.get(item.userId);
            if (!friend) {
                friendListMap.set(item.userId, item);
                continue;
            }
            if (Date.parse(item.lastSeen) > Date.parse(friend.lastSeen)) {
                friend.lastSeen = item.lastSeen;
            }
            friend.timeSpent += item.timeSpent;
            friend.joinCount += item.joinCount;
            friend.displayName = item.displayName;
            friendListMap.set(item.userId, friend);
        }
        runInSortedFriendsBatch(() => {
            for (item of friendListMap.values()) {
                ref = friends.get(item.userId);
                if (ref?.ref) {
                    ref.ref.$joinCount = item.joinCount;
                    ref.ref.$lastSeen = item.lastSeen;
                    ref.ref.$timeSpent = item.timeSpent;
                    reindexSortedFriend(ref);
                }
            }
        });
    }

    /**
     * @param {string} userId
     * @param {string} lastSeen
     */
    function updateFriendLastSeen(userId, lastSeen) {
        const ctx = friends.get(userId);
        if (!ctx?.ref || !lastSeen) {
            return;
        }
        ctx.ref.$lastSeen = lastSeen;
        reindexSortedFriend(ctx);
    }

    async function getAllUserMutualCount() {
        if (!friends.size) {
            return;
        }
        const requestId = ++allUserMutualCountRequestId;
        const mutualCountMap = await database.getMutualCountForAllUsers();
        if (requestId !== allUserMutualCountRequestId) {
            return;
        }
        runInSortedFriendsBatch(() => {
            for (const ctx of friends.values()) {
                if (ctx?.ref) {
                    ctx.ref.$mutualCount = 0;
                }
            }
            for (const [userId, mutualCount] of mutualCountMap.entries()) {
                const ref = friends.get(userId);
                if (ref?.ref) {
                    ref.ref.$mutualCount = mutualCount;
                    reindexSortedFriend(ref);
                }
            }
        });
    }

    async function getAllUserMutualOptedOut() {
        if (!friends.size) {
            return;
        }
        const requestId = ++allUserMutualOptedOutRequestId;
        const metaMap = await database.getMutualGraphMeta();
        if (requestId !== allUserMutualOptedOutRequestId) {
            return;
        }
        runInSortedFriendsBatch(() => {
            for (const ctx of friends.values()) {
                if (ctx?.ref) {
                    ctx.ref.$mutualOptedOut = false;
                }
            }
            for (const [userId, meta] of metaMap.entries()) {
                const ref = friends.get(userId);
                if (ref?.ref) {
                    ref.ref.$mutualOptedOut = Boolean(meta.optedOut);
                }
            }
        });
    }

    /**
     * @param {string} id
     */

    /**
     * @param {object} ref
     */

    /**
     * @param {object} currentUser
     * @returns {Promise<void>}
     */
    async function initFriendLog(currentUser) {
        refreshFriendsStatus(currentUser);
        const sqlValues = [];
        const friends = await refreshFriends();
        runInSortedFriendsBatch(() => {
            for (const friend of friends) {
                const ref = applyUser(friend);
                const row = {
                    userId: ref.id,
                    displayName: ref.displayName,
                    trustLevel: ref.$trustLevel,
                    friendNumber: 0
                };
                friendLog.set(friend.id, row);
                sqlValues.unshift(row);
            }
        });
        await database.setFriendLogCurrentArray(sqlValues);
        await configRepository.setBool(`friendLogInit_${currentUser.id}`, true);
        watchState.isFriendsLoaded = true;
    }

    /**
     * @param {string} userId
     * @returns {Promise<void>}
     */
    async function migrateFriendLog(userId) {
        VRCXStorage.Remove(`${userId}_friendLogUpdatedAt`);
        VRCXStorage.Remove(`${userId}_friendLog`);
        friendLogTable.value.data = await VRCXStorage.GetArray(`${userId}_friendLogTable`);
        database.addFriendLogHistoryArray(friendLogTable.value.data);
        VRCXStorage.Remove(`${userId}_friendLogTable`);
        await configRepository.setBool(`friendLogInit_${userId}`, true);
    }

    /**
     * @param {object} currentUser
     * @returns {Promise<void>}
     */
    async function getFriendLog(currentUser) {
        let friend;
        state.friendNumber = await configRepository.getInt(`VRCX_friendNumber_${currentUser.id}`, 0);
        const maxFriendLogNumber = await database.getMaxFriendLogNumber();
        if (state.friendNumber < maxFriendLogNumber) {
            state.friendNumber = maxFriendLogNumber;
        }

        const friendLogCurrentArray = await database.getFriendLogCurrent();
        if (
            typeof WEB !== 'undefined' &&
            WEB &&
            friendLogCurrentArray.length === 0 &&
            Array.isArray(currentUser?.friends) &&
            currentUser.friends.length > 0
        ) {
            await initFriendLog(currentUser);
            return;
        }
        for (friend of friendLogCurrentArray) {
            friendLog.set(friend.userId, friend);
        }
        refreshFriendsStatus(currentUser);

        await refreshFriends();
        watchState.isFriendsLoaded = true;

        // check for friend/name/rank change AFTER isFriendsLoaded is set
        for (friend of friendLogCurrentArray) {
            const ref = userStore.cachedUsers.get(friend.userId);
            if (typeof ref !== 'undefined') {
                updateFriendship(ref);
            }
        }
        if (typeof currentUser.friends !== 'undefined') {
            runUpdateFriendshipsFlow(currentUser);
        }
    }

    async function initFriendLogHistoryTable() {
        const epoch = ++friendLogLoadEpoch;
        clearFriendLogCloudContinuation();
        friendLogTable.value.loading = true;
        friendLogTable.value.loadingMore = false;
        friendLogTable.value.historyExpanded = false;
        const isWebMode = typeof WEB !== 'undefined' && WEB;
        let swrEligible = false;
        let swrSignature = '';
        try {
            await friendFiltersReady;
            if (epoch !== friendLogLoadEpoch) return;
            const filterParams = getFriendLogServerFilters();
            const pageSize = getFriendLogCloudPageSize();
            const supportsCursor = Boolean(database.supportsHistoryCursorPagination);
            const supportsDateNav = Boolean(friendLogDateNav.enabled.value);
            const defaultNavMode = friendLogDateNav.allowAllMode ? 'all' : 'day';
            swrEligible = Boolean(
                isWebMode &&
                    cloudState.authenticated &&
                    watchState.isLoggedIn &&
                    dbVars.userId &&
                    !friendLogTable.value.dateFrom &&
                    !friendLogTable.value.dateTo &&
                    (!supportsDateNav ||
                        (!friendLogDateNav.initialized.value && friendLogDateNav.mode.value === defaultNavMode))
            );
            if (swrEligible) {
                swrSignature = `${dbVars.userId}|${friendLogDateNav.mode.value}|${pageSize}|${JSON.stringify(filterParams)}`;
                await hydrateHistoryTableFromSwr({
                    subject: cloudState.subject,
                    tableName: 'friendlog',
                    signature: swrSignature,
                    isStaleEpoch: () => epoch !== friendLogLoadEpoch,
                    onHit: (cached) => {
                        friendLogTable.value.data = cached.rows;
                        friendLogTable.value.hasMore = cached.hasMore;
                        friendLogTable.value.historyExpanded = cached.historyExpanded;
                        friendLogTable.value.loading = false;
                    }
                });
                if (epoch !== friendLogLoadEpoch) return;
            }
            if (supportsDateNav) {
                const bounds = await friendLogDateNav.ensureInitialized();
                if (epoch !== friendLogLoadEpoch) return;
                friendLogTable.value.dateFrom = bounds?.dateFrom ?? '';
                friendLogTable.value.dateTo = bounds?.dateTo ?? '';
                if (friendLogDateNav.initialized.value && !friendLogDateNav.hasAvailableDates.value) {
                    friendLogTable.value.data = [];
                    friendLogTable.value.hasMore = false;
                    friendLogTable.value.historyExpanded = false;
                    if (swrEligible && watchState.isLoggedIn && cloudState.authenticated && dbVars.userId) {
                        void writeCachedTablePage(cloudState.subject, 'friendlog', swrSignature, {
                            rows: [],
                            hasMore: false,
                            historyExpanded: false
                        });
                    }
                    return;
                }
            }
            const { dateFrom, dateTo } = friendLogTable.value;
            const requestLimit = Math.min(FRIENDLOG_CLOUD_MAX_REQUEST_LIMIT, pageSize + 1);
            const rows = supportsCursor
                ? await database.getFriendLogHistory({
                      limit: requestLimit,
                      dateFrom,
                      dateTo,
                      ...filterParams,
                      throwOnError: true
                  })
                : await database.getFriendLogHistory();
            if (epoch !== friendLogLoadEpoch) return;
            const rawList = Array.isArray(rows) ? [...rows] : [];
            const initHint = supportsCursor
                ? readCloudContinuationHint(rows)
                : {
                      hasMoreHint: false,
                      nextCursor: '',
                      nextInclusive: true,
                      nextSkipChunks: [],
                      nextDeferredRows: []
                  };
            const hasMore = Boolean(
                supportsCursor &&
                    (rawList.length > pageSize ||
                        (pageSize >= FRIENDLOG_CLOUD_MAX_REQUEST_LIMIT && rawList.length >= requestLimit) ||
                        initHint.hasMoreHint)
            );
            const list = supportsCursor && rawList.length > pageSize ? rawList.slice(0, pageSize) : rawList;
            if (rawList.length <= pageSize && initHint.hasMoreHint) {
                setFriendLogCloudContinuation(initHint);
            } else {
                clearFriendLogCloudContinuation();
            }

            friendLogTable.value.data = list;
            friendLogTable.value.historyExpanded = Boolean(supportsDateNav && (dateFrom || dateTo));
            friendLogTable.value.hasMore = hasMore;
            if (
                swrEligible &&
                (list.length > 0 || !hasMore) &&
                watchState.isLoggedIn &&
                cloudState.authenticated &&
                dbVars.userId
            ) {
                void writeCachedTablePage(cloudState.subject, 'friendlog', swrSignature, {
                    rows: list,
                    hasMore,
                    historyExpanded: friendLogTable.value.historyExpanded
                });
            }
        } catch (err) {
            console.warn('[friend] Failed to init friend log history table:', err);
        } finally {
            if (epoch === friendLogLoadEpoch) {
                friendLogTable.value.loading = false;
            }
        }
    }

    async function refreshRecentFriendLogHistory() {
        if (!database.supportsHistoryCursorPagination) {
            return initFriendLogHistoryTable();
        }
        const epoch = friendLogLoadEpoch;
        try {
            await friendFiltersReady;
            if (epoch !== friendLogLoadEpoch) return;
            const filterParams = getFriendLogServerFilters();
            const recent = await database.getFriendLogHistory({ limit: 50, ...filterParams });
            if (epoch !== friendLogLoadEpoch || !Array.isArray(recent) || recent.length === 0) return;
            const { dateFrom, dateTo } = friendLogTable.value;
            const friendLogKey = (r) =>
                `${String(r?.created_at ?? '')}|${String(r?.type ?? '')}|${String(r?.userId ?? '')}|${String(r?.displayName ?? '')}`;
            const existingKeys = new Set(friendLogTable.value.data.map(friendLogKey));
            const additions = [];
            for (const row of recent) {
                if (row?.created_at) {
                    friendLogDateNav.registerRecordedTimestamp(row.created_at);
                }
                const rowTs = row?.created_at;
                if (dateFrom && rowTs && compareFriendLogTs(rowTs, dateFrom) < 0) continue;
                if (dateTo && rowTs && compareFriendLogTs(rowTs, dateTo) > 0) continue;
                const key = friendLogKey(row);
                if (existingKeys.has(key)) continue;
                existingKeys.add(key);
                additions.push(row);
            }
            if (additions.length > 0) {
                friendLogTable.value.data = [...additions, ...friendLogTable.value.data];
            }
        } catch (err) {
            console.warn('[friend] Failed to merge recent friend log history:', err);
        }
    }

    async function loadMoreFriendLogHistory() {
        if (
            !database.supportsHistoryCursorPagination ||
            friendLogTable.value.loading ||
            friendLogTable.value.loadingMore ||
            !friendLogTable.value.hasMore
        ) {
            return 0;
        }
        let oldest = '';
        for (const r of friendLogTable.value.data) {
            const ts = String(r?.created_at ?? '').trim();
            if (!ts) continue;
            if (!oldest || compareFriendLogTs(ts, oldest) < 0) oldest = ts;
        }
        const friendLogKey = (r) =>
            `${String(r?.created_at ?? '')}|${String(r?.type ?? '')}|${String(r?.userId ?? '')}|${String(r?.displayName ?? '')}`;
        const epoch = friendLogLoadEpoch;
        friendLogTable.value.loadingMore = true;
        try {
            const { dateFrom, dateTo } = friendLogTable.value;
            const filterParams = getFriendLogServerFilters();
            const pageSize = getFriendLogCloudPageSize();
            const existingKeys = new Set(friendLogTable.value.data.map(friendLogKey));

            for (let attempt = 0; attempt < 2; attempt++) {
                const cursorBefore = friendLogCloudNextCursor || oldest;
                if (!cursorBefore) {
                    clearFriendLogCloudContinuation();
                    friendLogTable.value.hasMore = false;
                    return 0;
                }
                let sameTsCount = 0;
                const cursorMs = parseFriendLogTsMs(cursorBefore);
                for (const r of friendLogTable.value.data) {
                    const ts = String(r?.created_at ?? '').trim();
                    if (!ts) continue;
                    if (ts === cursorBefore || (Number.isFinite(cursorMs) && parseFriendLogTsMs(ts) === cursorMs)) {
                        sameTsCount++;
                    }
                }
                const prevNextCursor = friendLogCloudNextCursor;
                const prevNextInclusive = friendLogCloudNextInclusive;
                const prevSkipChunks = friendLogCloudNextSkipChunks;
                const prevDeferredRows = friendLogCloudNextDeferredRows;
                let requestLimit = Math.min(FRIENDLOG_CLOUD_MAX_REQUEST_LIMIT, pageSize + Math.min(sameTsCount, 80) + 1);
                let fetched = await database.getFriendLogHistory({
                    limit: requestLimit,
                    dateFrom,
                    dateTo,
                    beforeCreatedAt: cursorBefore,
                    beforeInclusive: prevNextCursor ? prevNextInclusive : true,
                    ...(prevNextCursor && prevSkipChunks.length > 0 ? { skipChunks: prevSkipChunks } : {}),
                    ...(prevNextCursor && prevDeferredRows.length > 0 ? { deferredRows: prevDeferredRows } : {}),
                    ...filterParams,
                    throwOnError: true
                });
                if (epoch !== friendLogLoadEpoch) return 0;

                const newRows = [];
                for (const row of Array.isArray(fetched) ? fetched : []) {
                    const key = friendLogKey(row);
                    if (existingKeys.has(key)) continue;
                    existingKeys.add(key);
                    newRows.push(row);
                }

                if (
                    newRows.length === 0 &&
                    !prevNextCursor &&
                    Array.isArray(fetched) &&
                    fetched.length >= requestLimit
                ) {
                    requestLimit = Math.min(FRIENDLOG_CLOUD_MAX_REQUEST_LIMIT, pageSize + 1);
                    fetched = await database.getFriendLogHistory({
                        limit: requestLimit,
                        dateFrom,
                        dateTo,
                        beforeCreatedAt: cursorBefore,
                        beforeInclusive: false,
                        ...filterParams,
                        throwOnError: true
                    });
                    if (epoch !== friendLogLoadEpoch) return 0;
                    for (const row of Array.isArray(fetched) ? fetched : []) {
                        const key = friendLogKey(row);
                        if (existingKeys.has(key)) continue;
                        existingKeys.add(key);
                        newRows.push(row);
                    }
                }

                const hint = readCloudContinuationHint(fetched);
                if (newRows.length > 0) {
                    const hasExtraInBatch = newRows.length > pageSize;
                    const pageRows = hasExtraInBatch ? newRows.slice(0, pageSize) : newRows;
                    friendLogTable.value.data = [...friendLogTable.value.data, ...pageRows];
                    friendLogTable.value.historyExpanded = true;
                    if (!hasExtraInBatch && hint.hasMoreHint) {
                        setFriendLogCloudContinuation(hint);
                    } else {
                        clearFriendLogCloudContinuation();
                    }
                    friendLogTable.value.hasMore =
                        hasExtraInBatch ||
                        (Array.isArray(fetched) && fetched.length >= requestLimit) ||
                        Boolean(friendLogCloudNextCursor);
                    return pageRows.length;
                }

                const prevSkipSet = new Set(prevSkipChunks);
                const cursorAdvanced = Boolean(hint.hasMoreHint && compareFriendLogTs(hint.nextCursor, cursorBefore) < 0);
                const skipAdvanced = Boolean(
                    hint.hasMoreHint &&
                        compareFriendLogTs(hint.nextCursor, cursorBefore) === 0 &&
                        hint.nextSkipChunks.some((k) => !prevSkipSet.has(k))
                );
                if (cursorAdvanced || skipAdvanced) {
                    setFriendLogCloudContinuation(hint);
                    friendLogTable.value.hasMore = true;
                    continue;
                }

                clearFriendLogCloudContinuation();
                friendLogTable.value.hasMore = false;
                return 0;
            }
            return 0;
        } catch (err) {
            console.warn('[friend] Failed to load older friend log history:', err);
            return 0;
        } finally {
            if (epoch === friendLogLoadEpoch) {
                friendLogTable.value.loadingMore = false;
            }
        }
    }

    /**
     * @param {number} friendNumber
     * @param {string} userId
     * @returns Void
     */
    function setFriendNumber(friendNumber, userId) {
        const ref = friendLog.get(userId);
        if (!ref) {
            return;
        }
        ref.friendNumber = friendNumber;
        friendLog.set(ref.userId, ref);
        database.setFriendLogCurrent(ref);
        const friendRef = friends.get(userId);
        if (friendRef?.ref) {
            friendRef.ref.$friendNumber = friendNumber;
            reindexSortedFriend(friendRef);
        }
    }

    async function tryApplyFriendOrder() {
        const lastUpdate = await configRepository.getString(`VRCX_lastStoreTime_${userStore.currentUser.id}`);
        if (lastUpdate === '-5') {
            // this means we're done
            return;
        }

        // reset friendNumber and friendLog
        state.friendNumber = 0;
        for (const ref of friendLog.values()) {
            ref.friendNumber = 0;
        }

        const friendOrder = userStore.currentUser.friends;
        runInSortedFriendsBatch(() => {
            for (let i = 0; i < friendOrder.length; i++) {
                const userId = friendOrder[i];
                state.friendNumber++;
                setFriendNumber(state.friendNumber, userId);
            }
        });
        if (state.friendNumber === 0) {
            state.friendNumber = friends.size;
        }
        console.log('Applied friend order from API', state.friendNumber);
        await configRepository.setInt(`VRCX_friendNumber_${userStore.currentUser.id}`, state.friendNumber);
        await configRepository.setString(`VRCX_lastStoreTime_${userStore.currentUser.id}`, '-5');
    }

    /**
     * @deprecated We might need this again one day
     */
    async function _tryRestoreFriendNumber() {
        const lastUpdate = await configRepository.getString(`VRCX_lastStoreTime_${userStore.currentUser.id}`);
        if (lastUpdate === '-4') {
            // this means the backup was already applied
            return;
        }
        var _status = false;
        state.friendNumber = 0;
        for (const ref of friendLog.values()) {
            ref.friendNumber = 0;
        }
        try {
            if (lastUpdate) {
                // backup ready to try apply
                _status = await restoreFriendNumber();
            }
            // needs to be in reverse because we don't know the starting number
            applyFriendLogFriendOrderInReverse();
        } catch (err) {
            console.error(err);
        }
        // if (status) {
        //     this.$message({
        //         message: 'Friend order restored from backup',
        //         type: 'success',
        //         duration: 0,
        //         showClose: true
        //     });
        // } else if (this.friendLogTable.data.length > 0) {
        //     this.$message({
        //         message:
        //             'No backup found, friend order partially restored from friendLog',
        //         type: 'success',
        //         duration: 0,
        //         showClose: true
        //     });
        // }
        await configRepository.setString(`VRCX_lastStoreTime_${userStore.currentUser.id}`, '-4');
    }

    async function restoreFriendNumber() {
        let message;
        let storedData = null;
        try {
            const data = await configRepository.getString(`VRCX_friendOrder_${userStore.currentUser.id}`);
            if (data) {
                storedData = JSON.parse(data);
            }
        } catch (err) {
            console.error(err);
        }
        if (!storedData || storedData.length === 0) {
            message = 'whomp whomp, no friend order backup found';
            console.error(message);
            return false;
        }

        const friendLogTable = getFriendLogFriendOrder();

        // for storedData
        const machList = [];
        for (let i = 0; i < Object.keys(storedData).length; i++) {
            const key = Object.keys(storedData)[i];
            const value = storedData[key];
            const item = parseFriendOrderBackup(friendLogTable, key, value);
            machList.push(item);
        }
        machList.sort((a, b) => b.matches - a.matches);
        console.log(`friendLog: ${friendLogTable.length} friendOrderBackups:`, machList);

        const bestBackup = machList[0];
        if (!bestBackup?.isValid) {
            message = 'whomp whomp, no valid backup found';
            console.error(message);
            return false;
        }

        applyFriendOrderBackup(bestBackup.table);
        applyFriendLogFriendOrder();
        await configRepository.setInt(`VRCX_friendNumber_${userStore.currentUser.id}`, state.friendNumber);
        return true;
    }

    function applyFriendLogFriendOrderInReverse() {
        state.friendNumber = friends.size + 1;
        const friendLogTable = getFriendLogFriendOrder();
        for (let i = friendLogTable.length - 1; i > -1; i--) {
            const friendLogEntry = friendLogTable[i];
            const ref = friendLog.get(friendLogEntry.id);
            if (!ref) {
                continue;
            }
            if (ref.friendNumber) {
                break;
            }
            ref.friendNumber = --state.friendNumber;
            friendLog.set(ref.userId, ref);
            database.setFriendLogCurrent(ref);
            const friendRef = friends.get(friendLogEntry.id);
            if (friendRef?.ref) {
                friendRef.ref.$friendNumber = ref.friendNumber;
            }
        }
        state.friendNumber = friends.size;
        console.log('Applied friend order from friendLog');
    }

    function getFriendLogFriendOrder() {
        const result = [];
        for (let i = 0; i < friendLogTable.value.data.length; i++) {
            const ref = friendLogTable.value.data[i];
            if (ref.type !== 'Friend') {
                continue;
            }
            if (result.findIndex((x) => x.id === ref.userId) !== -1) {
                // console.log(
                //     'ignoring duplicate friend',
                //     ref.displayName,
                //     ref.created_at
                // );
                continue;
            }
            result.push({
                id: ref.userId,
                displayName: ref.displayName,
                created_at: ref.created_at
            });
        }
        result.sort(compareByCreatedAtAscending);
        return result;
    }

    /**
     * @param friendLogTable
     * @param created_at
     * @param backupUserIds
     */
    function parseFriendOrderBackup(friendLogTable, created_at, backupUserIds) {
        let i;
        const backupTable = [];
        for (i = 0; i < backupUserIds.length; i++) {
            const userId = backupUserIds[i];
            const ctx = friends.get(userId);
            if (ctx) {
                backupTable.push({
                    id: ctx.id,
                    displayName: ctx.name
                });
            }
        }

        // var compareTable = [];
        // compare 2 tables, find max amount of id's in same order
        let maxMatches = 0;
        let currentMatches = 0;
        let backupIndex = 0;
        for (i = 0; i < friendLogTable.length; i++) {
            var _isMatch = false;
            const ref = friendLogTable[i];
            if (backupIndex <= 0) {
                backupIndex = backupTable.findIndex((x) => x.id === ref.id);
                if (backupIndex !== -1) {
                    currentMatches = 1;
                }
            } else if (backupTable[backupIndex].id === ref.id) {
                currentMatches++;
                _isMatch = true;
            } else {
                backupIndex = backupTable.findIndex((x) => x.id === ref.id);
                if (backupIndex !== -1) {
                    currentMatches = 1;
                }
            }
            if (backupIndex === backupTable.length - 1) {
                backupIndex = 0;
            } else {
                backupIndex++;
            }
            if (currentMatches > maxMatches) {
                maxMatches = currentMatches;
            }
            // compareTable.push({
            //     id: ref.id,
            //     displayName: ref.displayName,
            //     match: isMatch
            // });
        }

        const lerp = (a, b, alpha) => {
            return a + alpha * (b - a);
        };
        return {
            matches: parseFloat(`${maxMatches}.${created_at}`),
            table: backupUserIds,
            isValid: maxMatches > lerp(4, 10, backupTable.length / 1000) // pls no collisions
        };
    }

    /**
     * @param userIdOrder
     */
    function applyFriendOrderBackup(userIdOrder) {
        for (let i = 0; i < userIdOrder.length; i++) {
            const userId = userIdOrder[i];
            const ctx = friends.get(userId);
            const ref = ctx?.ref;
            if (!ref || ref.$friendNumber) {
                continue;
            }
            const friendLogCurrent = {
                userId,
                displayName: ref.displayName,
                trustLevel: ref.$trustLevel,
                friendNumber: i + 1
            };
            friendLog.set(userId, friendLogCurrent);
            database.setFriendLogCurrent(friendLogCurrent);
            state.friendNumber = i + 1;
        }
    }

    function applyFriendLogFriendOrder() {
        const friendLogTable = getFriendLogFriendOrder();
        if (state.friendNumber === 0) {
            console.log('No backup applied, applying friend log in reverse');
            // this means no FriendOrderBackup was applied
            // will need to apply in reverse order instead
            return;
        }
        for (const friendLogEntry of friendLogTable) {
            const ref = friendLog.get(friendLogEntry.id);
            if (!ref || ref.friendNumber) {
                continue;
            }
            ref.friendNumber = ++state.friendNumber;
            friendLog.set(ref.userId, ref);
            database.setFriendLogCurrent(ref);
            const friendRef = friends.get(friendLogEntry.id);
            if (friendRef?.ref) {
                friendRef.ref.$friendNumber = ref.friendNumber;
            }
        }
    }

    /**
     * @param id
     */

    /**
     * Clears all entries in friendLog.
     * Uses .clear() instead of reassignment to keep the same Map reference,
     * so that coordinators reading friendStore.friendLog stay in sync.
     */
    function resetFriendLog() {
        friendLog.clear();
    }

    /**
     * @param {boolean} value
     */
    function setIsRefreshFriendsLoading(value) {
        isRefreshFriendsLoading.value = value;
    }

    return {
        state,

        friends,

        vipFriends,
        allOnlineFriends,
        onlineFriends,
        activeFriends,
        offlineFriends,
        friendsInSameInstance,

        allFavoriteFriendIds,
        allFavoriteOnlineFriends,
        localFavoriteFriends,
        isRefreshFriendsLoading,
        onlineFriendCount,
        friendLog,
        friendLogTable,
        friendLogDateNav,
        pendingOfflineMap,
        pendingOfflineDelay,

        updateLocalFavoriteFriends,
        updateSidebarFavorites,
        deleteFriend,
        refreshFriendsStatus,
        addFriend,
        refreshFriends,
        updateOnlineFriendCounter,
        getAllUserStats,
        updateFriendLastSeen,
        getAllUserMutualCount,
        getAllUserMutualOptedOut,
        initFriendLog,
        migrateFriendLog,
        getFriendLog,
        tryApplyFriendOrder,
        resetFriendLog,
        reindexSortedFriend,
        runInSortedFriendsBatch,
        resetDerivedDebugCounters,
        getDerivedDebugCounters,
        initFriendLogHistoryTable,
        applyFriendLogFilters,
        refreshRecentFriendLogHistory,
        loadMoreFriendLogHistory,
        setFriendLogPageSize,
        setIsRefreshFriendsLoading
    };
});
