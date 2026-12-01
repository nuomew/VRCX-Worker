import { computed, reactive, ref, shallowRef, watch } from 'vue';
import { defineStore } from 'pinia';
import { useRouter } from 'vue-router';

import { buildGameLogSessions } from '../../views/GameLog/sessions/buildGameLogSessions';

import {
    compareGameLogRows,
    findUserByDisplayName,
    formatSeconds,
    gameLogSearchFilter,
    getGroupName
} from '../../shared/utils';
import { createHistoryDateController, resolveHistoryPageBatchSize } from '../../composables/useHistoryDateNavigation';
import { createMediaParsers } from './mediaParsers';
import { createNowPlayingSpecHandler } from './nowPlayingSpec';
import { database, dbVars } from '../../services/database';
import { cloudState } from '../../ipc-web/cloudState';
import { hydrateHistoryTableFromSwr, writeCachedTablePage } from '../../ipc-web/webSwrCache';
import { tryLoadPlayerList } from '../../coordinators/gameLogCoordinator';
import { useAdvancedSettingsStore } from '../settings/advanced';
import { useFriendStore } from '../friend';
import { useNotificationStore } from '../notification';
import { useDashboardStore } from '../dashboard';

import { useUserStore } from '../user';
import { useVrStore } from '../vr';
import { useVrcxStore } from '../vrcx';
import { watchState } from '../../services/watchState';

import configRepository from '../../services/config';

import * as workerTimers from 'worker-timers';

const SESSIONS_EVENT_FILTER_ALL = 'All';
const SESSIONS_EVENT_FILTER_TYPES = ['OnPlayerJoined', 'OnPlayerLeft', 'VideoPlay'];
const SESSIONS_DATE_RANGE_MAX_DAYS = 7;
const SESSIONS_GLOBAL_SEARCH_INITIAL_LOCATIONS = 50;
const SESSIONS_SEARCH_BATCH_ATTEMPTS = 3;

function createEmptyNowPlaying() {
    return {
        url: '',
        name: '',
        videoName: '',
        length: 0,
        startTime: 0,
        offset: 0,
        elapsed: 0,
        percentage: 0,
        remainingText: '',
        playing: false,
        thumbnailUrl: '',
        speed: 1,
        paused: false,
        spec: false,
        urlHidden: false
    };
}

export const useGameLogStore = defineStore('GameLog', () => {
    const notificationStore = useNotificationStore();
    const vrStore = useVrStore();
    const friendStore = useFriendStore();
    const userStore = useUserStore();

    const vrcxStore = useVrcxStore();
    const advancedSettingsStore = useAdvancedSettingsStore();
    const dashboardStore = useDashboardStore();

    const router = useRouter();

    const state = reactive({
        lastLocationAvatarList: new Map()
    });

    const GAMELOG_CLOUD_MAX_REQUEST_LIMIT = 200;

    const gameLogTableData = shallowRef([]);
    const gameLogTable = ref({
        loading: false,
        loadingMore: false,
        hasMore: false,
        historyExpanded: false,
        dateFrom: '',
        dateTo: '',
        search: '',
        filter: [],
        pageSize: resolveHistoryPageBatchSize('gameLog', 20, GAMELOG_CLOUD_MAX_REQUEST_LIMIT),
        pageIndex: 0,
        pageSizeLinked: true,
        vip: false
    });
    let gameLogLookupEpoch = 0;
    let gameLogHistoryCapacity = 0;
    let hasLoadedOlderPages = false;
    let nonSilentGameLogLookupInFlight = 0;
    let silentRefreshInFlight = false;
    let pendingForceGameLogRefresh = false;
    let lastSilentDateProbeAtMs = 0;

    function getGameLogCloudPageSize() {
        const raw = Number(gameLogTable.value.pageSize);
        if (Number.isFinite(raw) && raw > 0) {
            return Math.min(Math.max(Math.floor(raw), 1), GAMELOG_CLOUD_MAX_REQUEST_LIMIT);
        }
        return resolveHistoryPageBatchSize('gameLog', 20, GAMELOG_CLOUD_MAX_REQUEST_LIMIT);
    }

    function setGameLogPageSize(size) {
        const next = Number(size);
        if (!Number.isFinite(next) || next <= 0) return;
        const normalized = Math.min(Math.max(Math.floor(next), 1), GAMELOG_CLOUD_MAX_REQUEST_LIMIT);
        const changed = normalized !== gameLogTable.value.pageSize;
        gameLogTable.value.pageSize = normalized;
        if (changed && (database.supportsHistoryCursorPagination || gameLogDateNav.enabled.value)) {
            gameLogTableLookup();
        }
    }

    const gameLogDateNav = createHistoryDateController('gamelog', async ({ dateFrom, dateTo }) => {
        gameLogTable.value.dateFrom = dateFrom;
        gameLogTable.value.dateTo = dateTo;
        await gameLogTableLookup();
    });

    function gameLogRowDedupKey(r) {
        const type = String(r?.type ?? '');
        const created = String(r?.created_at ?? '');
        if (type === 'Location') return `Location|${created}|${String(r?.location ?? '')}`;
        if (type === 'OnPlayerJoined' || type === 'OnPlayerLeft') {
            return `${type}|${created}|${String(r?.displayName ?? '')}`;
        }
        if (type === 'PortalSpawn') return `PortalSpawn|${created}|${String(r?.displayName ?? '')}`;
        if (type === 'VideoPlay') return `VideoPlay|${created}|${String(r?.videoUrl ?? '')}`;
        if (type === 'Event') return `Event|${created}|${String(r?.data ?? '')}`;
        if (type === 'External') return `External|${created}|${String(r?.message ?? '')}`;
        return `${type}|${created}|${String(r?.rowId ?? '')}`;
    }

    function getOldestGameLogCursor(rows) {
        let oldest = '';
        for (const r of rows) {
            const ts = String(r?.created_at ?? '').trim();
            if (!ts) continue;
            if (!oldest || ts < oldest) {
                oldest = ts;
            }
        }
        if (!oldest) return { oldest: '', sameTsCount: 0 };
        let sameTsCount = 0;
        for (const r of rows) {
            if (String(r?.created_at ?? '').trim() === oldest) {
                sameTsCount++;
            }
        }
        return { oldest, sameTsCount };
    }

    // ── Sessions view state ──
    const sessionsViewMode = ref('sessions'); // 'sessions' | 'table'
    const sessionsSegments = shallowRef([]);
    const sessionsCursor = ref(null);
    const sessionsLoading = ref(false);
    const sessionsHasMore = ref(true);
    const sessionsVipFilter = ref(false);
    const sessionsEventFilters = ref([]);
    const sessionsSearch = ref('');
    const sessionsDateFrom = ref('');
    const sessionsDateTo = ref('');
    const sessionsRawLocations = shallowRef([]);
    const sessionsRawEvents = shallowRef([]);
    let sessionsReloadPending = false;
    let sessionsEpoch = 0;
    let sessionsHistoryBrowsing = false;
    const sessionsEventFilterSelection = computed({
        get() {
            return sessionsEventFilters.value.length === 0 ? [SESSIONS_EVENT_FILTER_ALL] : sessionsEventFilters.value;
        },
        set(value) {
            handleSessionsEventFilterChange(value);
        }
    });
    const sessionsDateRangeActive = computed(() => !!sessionsDateFrom.value || !!sessionsDateTo.value);

    const nowPlaying = ref(createEmptyNowPlaying());
    let nowPlayingTimer = null;
    let nowPlayingEntry = null;

    const lastVideoUrl = ref('');

    const lastResourceloadUrl = ref('');

    // Latest entry ref for GameLog Widget to watch
    const latestGameLogEntry = ref(null);
    let initPromise = Promise.resolve();

    watch(
        () => watchState.isLoggedIn,
        (isLoggedIn) => {
            gameLogLookupEpoch++;
            sessionsEpoch++;
            sessionsReloadPending = false;
            hasLoadedOlderPages = false;
            sessionsHistoryBrowsing = false;
            pendingForceGameLogRefresh = false;
            lastSilentDateProbeAtMs = 0;
            gameLogTableData.value = [];
            gameLogTable.value.dateFrom = '';
            gameLogTable.value.dateTo = '';
            gameLogTable.value.hasMore = false;
            gameLogTable.value.loading = false;
            gameLogTable.value.loadingMore = false;
            gameLogTable.value.historyExpanded = false;
            gameLogTable.value.pageIndex = 0;
            gameLogDateNav.reset();
            sessionsSegments.value = [];
            sessionsRawLocations.value = [];
            sessionsRawEvents.value = [];
            sessionsCursor.value = null;
            sessionsHasMore.value = true;
            if (isLoggedIn) {
                const route = router.currentRoute.value;
                const isDashboardPanel =
                    route?.name === 'dashboard' && dashboardStore.getDashboard(route?.params?.id, 'game-log');
                if (route?.name === 'game-log' || isDashboardPanel) {
                    if (sessionsViewMode.value === 'sessions') {
                        loadSessionsSegments();
                    } else {
                        gameLogTableLookup();
                    }
                }
            }
        },
        { flush: 'sync' }
    );

    watch(
        [
            () => router.currentRoute.value?.name,
            () => router.currentRoute.value?.params?.id,
            () => dashboardStore.dashboards
        ],
        async ([routeName, routeId]) => {
            await initPromise;
            const isDashboardPanel =
                routeName === 'dashboard' && dashboardStore.getDashboard(routeId, 'game-log');
            if ((routeName === 'game-log' || isDashboardPanel) && watchState.isLoggedIn) {
                if (sessionsViewMode.value === 'sessions') {
                    loadSessionsSegments();
                } else {
                    gameLogTableLookup();
                }
            } else {
                gameLogLookupEpoch++;
                sessionsEpoch++;
                sessionsReloadPending = false;
                hasLoadedOlderPages = false;
                sessionsHistoryBrowsing = false;
                pendingForceGameLogRefresh = false;
                lastSilentDateProbeAtMs = 0;
                gameLogTableData.value = [];
                gameLogTable.value.dateFrom = '';
                gameLogTable.value.dateTo = '';
                gameLogTable.value.hasMore = false;
                gameLogTable.value.loading = false;
                gameLogTable.value.loadingMore = false;
                gameLogTable.value.historyExpanded = false;
                gameLogTable.value.pageIndex = 0;
                gameLogDateNav.reset();
                sessionsSegments.value = [];
                sessionsRawLocations.value = [];
                sessionsRawEvents.value = [];
                sessionsCursor.value = null;
                sessionsHasMore.value = true;
            }
        },
        { immediate: true }
    );

    watch(
        () => watchState.isFavoritesLoaded,
        (isFavoritesLoaded) => {
            if (isFavoritesLoaded && gameLogTable.value.vip) {
                gameLogTableLookup(); // re-apply VIP filter after friends are loaded
            }
        }
    );

    watch(
        () => watchState.isFriendsLoaded,
        (isFriendsLoaded) => {
            if (isFriendsLoaded) {
                tryLoadPlayerList();
            }
        },
        { flush: 'sync' }
    );

    async function init() {
        gameLogTable.value.filter = JSON.parse(await configRepository.getString('VRCX_gameLogTableFilters', '[]'));
        gameLogTable.value.vip = await configRepository.getBool('VRCX_gameLogTableVIPFilter', false);
        const savedViewMode = await configRepository.getString('VRCX_gameLogViewMode', 'table');
        if (savedViewMode === 'sessions' || savedViewMode === 'table') {
            sessionsViewMode.value = savedViewMode;
        }
    }

    initPromise = init();

    /**
     * @param entry
     */
    function insertGameLogSorted(entry) {
        const arr = gameLogTableData.value;
        if (arr.length === 0) {
            gameLogTableData.value = [entry];
            return;
        }
        if (compareGameLogRows(entry, arr[0]) < 0) {
            gameLogTableData.value = [entry, ...arr];
            return;
        }
        if (compareGameLogRows(entry, arr[arr.length - 1]) > 0) {
            gameLogTableData.value = [...arr, entry];
            return;
        }
        for (let i = 1; i < arr.length; i++) {
            if (compareGameLogRows(entry, arr[i]) < 0) {
                gameLogTableData.value = [...arr.slice(0, i), entry, ...arr.slice(i)];
                return;
            }
        }
        gameLogTableData.value = [...arr, entry];
    }

    function clearNowPlaying() {
        stopNowPlayingTicker();
        nowPlayingEntry = null;
        nowPlaying.value = createEmptyNowPlaying();
        vrStore.updateVrNowPlaying();
    }

    /**
     * Fills in the title of the current video play row when it was logged without one.
     *
     * @param {string} videoName
     */
    async function updateNowPlayingVideoName(videoName) {
        const entry = nowPlayingEntry;
        if (!entry || entry.videoName || !videoName) {
            return;
        }
        const updated = { ...entry, videoName };
        nowPlayingEntry = updated;
        await database.updateGamelogVideoPlayName(entry.rowId, videoName);

        if (gameLogTableData.value.includes(entry)) {
            gameLogTableData.value = gameLogTableData.value.map((row) => (row === entry ? updated : row));
        }
        const isSameEvent = (event) =>
            event.type === 'VideoPlay' && event.created_at === entry.created_at && event.videoUrl === entry.videoUrl;
        if (sessionsRawEvents.value.some(isSameEvent)) {
            sessionsRawEvents.value = sessionsRawEvents.value.map((event) =>
                isSameEvent(event) ? { ...event, videoName } : event
            );
            rebuildSessionsDebounced();
        }
    }

    function resetLastMediaUrls() {
        lastVideoUrl.value = '';
        lastResourceloadUrl.value = '';
    }

    /**
     * @param data
     */
    async function setNowPlaying(data) {
        const ctx = structuredClone(data);
        if (nowPlaying.value.url !== ctx.videoUrl) {
            if (!ctx.userId && ctx.displayName) {
                ctx.userId =
                    findUserByDisplayName(userStore.cachedUsers, ctx.displayName, userStore.cachedUserIdsByDisplayName)
                        ?.id ?? '';
            }
            const logEntry = ctx.urlHidden ? { ...ctx, videoUrl: '' } : ctx;
            notificationStore.queueGameLogNoty(logEntry);
            const persistedEntry = await database.addGamelogVideoPlayToDatabase(logEntry);
            nowPlayingEntry = persistedEntry ?? null;
            if (persistedEntry) {
                addGameLog(persistedEntry);
            }

            let name = '';
            if (ctx.videoName) {
                name = ctx.displayName ? `${ctx.videoName} (${ctx.displayName})` : ctx.videoName;
            }
            nowPlaying.value = {
                ...createEmptyNowPlaying(),
                url: ctx.videoUrl,
                name,
                videoName: ctx.videoName || '',
                length: ctx.videoLength,
                startTime: Date.parse(ctx.created_at) / 1000,
                offset: ctx.videoPos,
                thumbnailUrl: ctx.thumbnailUrl
            };
        } else {
            nowPlaying.value = {
                ...nowPlaying.value,
                length: ctx.videoLength,
                offset: ctx.videoPos,
                elapsed: 0,
                percentage: 0,
                remainingText: '',
                thumbnailUrl: ctx.thumbnailUrl
            };
            if (ctx.updatedAt && ctx.videoPos) {
                nowPlaying.value.startTime = Date.parse(ctx.updatedAt) / 1000 - ctx.videoPos;
            } else {
                nowPlaying.value.startTime = Date.parse(ctx.created_at) / 1000 - ctx.videoPos;
            }
        }
        vrStore.updateVrNowPlaying();
        if (!nowPlaying.value.playing && ctx.videoLength > 0) {
            nowPlaying.value.playing = true;
            startNowPlayingTicker();
        }
    }

    const { addGameLogVideo, addGameLogVRDancing, addGameLogLSMedia, addGameLogPopcornPalace } = createMediaParsers({
        nowPlaying,
        setNowPlaying,
        clearNowPlaying,
        userStore,
        advancedSettingsStore
    });

    const { handleNowPlayingEvent, resetNowPlayingProducers, hasNowPlayingProducer } = createNowPlayingSpecHandler({
        nowPlaying,
        setNowPlaying,
        clearNowPlaying,
        startNowPlayingTicker,
        updateNowPlayingVideoName,
        addGameLogVideo
    });

    function stopNowPlayingTicker() {
        if (nowPlayingTimer !== null) {
            workerTimers.clearTimeout(nowPlayingTimer);
            nowPlayingTimer = null;
        }
    }

    function startNowPlayingTicker() {
        stopNowPlayingTicker();
        updateNowPlaying();
    }

    function updateNowPlaying() {
        nowPlayingTimer = null;
        const np = nowPlaying.value;
        if (!np.playing) {
            return;
        }

        if (!np.paused) {
            const now = Date.now() / 1000;
            np.elapsed = Math.round((now - np.startTime) * np.speed * 10) / 10;
        }
        if (np.elapsed >= np.length) {
            if (!np.spec) {
                clearNowPlaying();
                return;
            }
            np.elapsed = np.length;
        }
        np.remainingText = formatSeconds(np.length - np.elapsed);
        np.percentage = Math.round(((np.elapsed * 100) / np.length) * 10) / 10;
        vrStore.updateVrNowPlaying();
        if (!np.paused && np.elapsed < np.length) {
            nowPlayingTimer = workerTimers.setTimeout(() => updateNowPlaying(), 1000);
        }
    }

    /**
     * @param row
     */
    function gameLogIsFriend(row) {
        if (typeof row.isFriend !== 'undefined') {
            return row.isFriend;
        }
        if (!row.userId) {
            return false;
        }
        return friendStore.friends.has(row.userId);
    }

    /**
     * @param row
     */
    function gameLogIsFavorite(row) {
        if (typeof row.isFavorite !== 'undefined') {
            return row.isFavorite;
        }
        if (!row.userId) {
            return false;
        }
        return friendStore.localFavoriteFriends.has(row.userId);
    }

    function areGameLogTableRowsEqual(currentRows, currentHasMore, nextRows, nextHasMore) {
        if (Boolean(currentHasMore) !== Boolean(nextHasMore) || currentRows.length !== nextRows.length) {
            return false;
        }
        for (let i = 0; i < currentRows.length; i++) {
            const a = currentRows[i];
            const b = nextRows[i];
            if (
                gameLogRowDedupKey(a) !== gameLogRowDedupKey(b) ||
                Number(a?.time ?? 0) !== Number(b?.time ?? 0) ||
                String(a?.worldName ?? '') !== String(b?.worldName ?? '') ||
                String(a?.groupName ?? '') !== String(b?.groupName ?? '') ||
                String(a?.userId ?? '') !== String(b?.userId ?? '') ||
                String(a?.displayName ?? '') !== String(b?.displayName ?? '') ||
                String(a?.videoName ?? '') !== String(b?.videoName ?? '') ||
                String(a?.data ?? '') !== String(b?.data ?? '')
            ) {
                return false;
            }
        }
        return true;
    }

    async function gameLogTableLookup(options = {}) {
        const silent = Boolean(options && typeof options === 'object' && options.silent === true);
        // Never bump gameLogLookupEpoch while a non-silent lookup (including SWR revalidation) or loadMore is in flight,
        // otherwise the in-flight non-silent request would discard results and leave loading/loadingMore stuck true.
        if (
            silent &&
            (gameLogTable.value.loading ||
                gameLogTable.value.loadingMore ||
                nonSilentGameLogLookupInFlight > 0)
        ) {
            return;
        }
        const epoch = ++gameLogLookupEpoch;
        if (!silent) {
            nonSilentGameLogLookupInFlight += 1;
        }
        try {
            if (!silent) {
                await configRepository.setString('VRCX_gameLogTableFilters', JSON.stringify(gameLogTable.value.filter));
                await configRepository.setBool('VRCX_gameLogTableVIPFilter', gameLogTable.value.vip);
                if (epoch !== gameLogLookupEpoch) return;
                gameLogTable.value.loading = true;
                gameLogTable.value.loadingMore = false;
                gameLogTable.value.historyExpanded = false;
                gameLogHistoryCapacity = 0;
                hasLoadedOlderPages = false;
            }
            const pageSize = getGameLogCloudPageSize();
            const search = gameLogTable.value.search.trim();
            const isWebMode = typeof WEB !== 'undefined' && WEB;
            const swrEligible = Boolean(
                !silent &&
                    isWebMode &&
                    cloudState.authenticated &&
                    watchState.isLoggedIn &&
                    dbVars.userId &&
                    !search &&
                    !gameLogTable.value.vip &&
                    (!gameLogTable.value.filter || gameLogTable.value.filter.length === 0) &&
                    !gameLogTable.value.dateFrom &&
                    !gameLogTable.value.dateTo &&
                    (!gameLogDateNav.enabled.value || !gameLogDateNav.initialized.value)
            );
            const swrSignature = swrEligible ? `${dbVars.userId}|${pageSize}|default` : '';
            if (swrEligible) {
                await hydrateHistoryTableFromSwr({
                    subject: cloudState.subject,
                    tableName: 'gamelog',
                    signature: swrSignature,
                    isStaleEpoch: () => epoch !== gameLogLookupEpoch,
                    onHit: (cached) => {
                        gameLogTableData.value = cached.rows;
                        gameLogTable.value.hasMore = cached.hasMore;
                        gameLogTable.value.historyExpanded = cached.historyExpanded;
                        gameLogTable.value.loading = false;
                    }
                });
                if (epoch !== gameLogLookupEpoch) return;
            }
            let vipList = [];
            if (gameLogTable.value.vip) {
                vipList = Array.from(friendStore.localFavoriteFriends.values());
            }
            const supportsCursor = Boolean(database.supportsHistoryCursorPagination);
            const supportsDateNav = Boolean(gameLogDateNav.enabled.value);

            if (supportsDateNav && !search) {
                const bounds = await gameLogDateNav.ensureInitialized();
                if (epoch !== gameLogLookupEpoch) return;
                if (bounds) {
                    gameLogTable.value.dateFrom = bounds.dateFrom;
                    gameLogTable.value.dateTo = bounds.dateTo;
                }
            }

            const { dateFrom, dateTo } = gameLogTable.value;
            const requestLimit = Math.min(GAMELOG_CLOUD_MAX_REQUEST_LIMIT, pageSize + 1);
            let rows = [];
            if (search) {
                rows = await database.searchGameLogDatabase(
                    search,
                    gameLogTable.value.filter,
                    vipList,
                    vrcxStore.searchLimit
                );
            } else if (supportsCursor) {
                rows = await database.lookupGameLogDatabase(gameLogTable.value.filter, vipList, requestLimit, {
                    dateFrom,
                    dateTo,
                    throwOnError: true
                });
            } else {
                rows = await database.lookupGameLogDatabase(gameLogTable.value.filter, vipList);
            }
            if (epoch !== gameLogLookupEpoch) return;
            if (silent) {
                // Guard against user paging, loadMore, search, or date switch occurring while silent query was in flight.
                if (
                    !watchState.isLoggedIn ||
                    !isActiveGameLogRoute() ||
                    sessionsViewMode.value !== 'table' ||
                    gameLogTable.value.loading ||
                    gameLogTable.value.loadingMore ||
                    nonSilentGameLogLookupInFlight > 0 ||
                    hasLoadedOlderPages ||
                    Number(gameLogTable.value.pageIndex || 0) > 0 ||
                    gameLogTable.value.search.trim() ||
                    (supportsDateNav && gameLogDateNav.initialized.value && !gameLogDateNav.isViewingLatest.value)
                ) {
                    return;
                }
            }

            const rawList = Array.isArray(rows) ? [...rows] : [];
            const isPagedCloudLookup = supportsCursor && !search;
            const hasMore = Boolean(
                isPagedCloudLookup &&
                    (rawList.length > pageSize ||
                        (pageSize >= GAMELOG_CLOUD_MAX_REQUEST_LIMIT && rawList.length >= requestLimit))
            );
            const list = isPagedCloudLookup && rawList.length > pageSize ? rawList.slice(0, pageSize) : rawList;

            for (const row of list) {
                row.isFriend = gameLogIsFriend(row);
                row.isFavorite = gameLogIsFavorite(row);
            }

            if (silent && areGameLogTableRowsEqual(gameLogTableData.value, gameLogTable.value.hasMore, list, hasMore)) {
                return;
            }

            gameLogTableData.value = list;
            gameLogHistoryCapacity = Math.max(gameLogHistoryCapacity, list.length);
            if (!silent) {
                hasLoadedOlderPages = false;
            }
            gameLogTable.value.historyExpanded = Boolean(
                (supportsDateNav && !search && (dateFrom || dateTo)) || list.length > vrcxStore.maxTableSize
            );
            gameLogTable.value.hasMore = hasMore;
            if (swrEligible && watchState.isLoggedIn && cloudState.authenticated && dbVars.userId) {
                void writeCachedTablePage(cloudState.subject, 'gamelog', swrSignature, {
                    rows: list,
                    hasMore,
                    historyExpanded: gameLogTable.value.historyExpanded
                });
            }
        } catch (err) {
            console.warn('[gameLog] Failed to lookup GameLog table:', err);
        } finally {
            if (!silent) {
                nonSilentGameLogLookupInFlight = Math.max(0, nonSilentGameLogLookupInFlight - 1);
                if (epoch === gameLogLookupEpoch) {
                    gameLogTable.value.loading = false;
                }
            }
        }
    }

    async function loadMoreGameLogHistory() {
        if (
            !database.supportsHistoryCursorPagination ||
            gameLogTable.value.loading ||
            gameLogTable.value.loadingMore ||
            !gameLogTable.value.hasMore ||
            gameLogTable.value.search.trim()
        ) {
            return 0;
        }
        const { oldest, sameTsCount } = getOldestGameLogCursor(gameLogTableData.value);
        if (!oldest) {
            gameLogTable.value.hasMore = false;
            return 0;
        }
        const epoch = gameLogLookupEpoch;
        gameLogTable.value.loadingMore = true;
        try {
            let vipList = [];
            if (gameLogTable.value.vip) {
                vipList = Array.from(friendStore.localFavoriteFriends.values());
            }
            const { dateFrom, dateTo } = gameLogTable.value;
            const pageSize = getGameLogCloudPageSize();
            const existingKeys = new Set(gameLogTableData.value.map(gameLogRowDedupKey));
            let requestLimit = Math.min(GAMELOG_CLOUD_MAX_REQUEST_LIMIT, pageSize + Math.min(sameTsCount, 80) + 1);
            let fetched = await database.lookupGameLogDatabase(gameLogTable.value.filter, vipList, requestLimit, {
                dateFrom,
                dateTo,
                beforeCreatedAt: oldest,
                beforeInclusive: true,
                throwOnError: true
            });
            if (epoch !== gameLogLookupEpoch) return 0;

            let newRows = [];
            for (const row of Array.isArray(fetched) ? fetched : []) {
                const key = gameLogRowDedupKey(row);
                if (existingKeys.has(key)) continue;
                existingKeys.add(key);
                row.isFriend = gameLogIsFriend(row);
                row.isFavorite = gameLogIsFavorite(row);
                newRows.push(row);
            }

            if (newRows.length === 0 && Array.isArray(fetched) && fetched.length >= requestLimit) {
                requestLimit = Math.min(GAMELOG_CLOUD_MAX_REQUEST_LIMIT, pageSize + 1);
                fetched = await database.lookupGameLogDatabase(gameLogTable.value.filter, vipList, requestLimit, {
                    dateFrom,
                    dateTo,
                    beforeCreatedAt: oldest,
                    beforeInclusive: false,
                    throwOnError: true
                });
                if (epoch !== gameLogLookupEpoch) return 0;
                for (const row of Array.isArray(fetched) ? fetched : []) {
                    const key = gameLogRowDedupKey(row);
                    if (existingKeys.has(key)) continue;
                    existingKeys.add(key);
                    row.isFriend = gameLogIsFriend(row);
                    row.isFavorite = gameLogIsFavorite(row);
                    newRows.push(row);
                }
            }

            if (newRows.length > 0) {
                const hasExtraInBatch = newRows.length > pageSize;
                const pageRows = hasExtraInBatch ? newRows.slice(0, pageSize) : newRows;
                gameLogTableData.value = [...gameLogTableData.value, ...pageRows];
                gameLogHistoryCapacity = Math.max(gameLogHistoryCapacity, gameLogTableData.value.length);
                hasLoadedOlderPages = true;
                gameLogTable.value.historyExpanded = true;
                gameLogTable.value.hasMore =
                    hasExtraInBatch || (Array.isArray(fetched) && fetched.length >= requestLimit);
                return pageRows.length;
            }

            gameLogTable.value.hasMore = false;
            return 0;
        } catch (err) {
            console.warn('[gameLog] Failed to load older GameLog history:', err);
            return 0;
        } finally {
            if (epoch === gameLogLookupEpoch) {
                gameLogTable.value.loadingMore = false;
            }
        }
    }

    /**
     * @param entry
     */
    function addGameLog(entry) {
        entry.isFriend = gameLogIsFriend(entry);
        entry.isFavorite = gameLogIsFavorite(entry);
        if (entry?.created_at) {
            gameLogDateNav.registerRecordedTimestamp(entry.created_at);
        }

        // Update ref for GameLog Widget (independent data stream)
        latestGameLogEntry.value = entry;

        if (
            entry.type === 'LocationDestination' ||
            entry.type === 'AvatarChange' ||
            entry.type === 'ChatBoxMessage' ||
            (entry.userId === userStore.currentUser.id &&
                (entry.type === 'OnPlayerJoined' || entry.type === 'OnPlayerLeft'))
        ) {
            return;
        }
        if (sessionsViewMode.value === 'table') {
            // Table view applies its own VIP/filter/search/date gating.
            if (gameLogTable.value.dateFrom && entry.created_at && entry.created_at < gameLogTable.value.dateFrom) {
                return;
            }
            if (gameLogTable.value.dateTo && entry.created_at && entry.created_at > gameLogTable.value.dateTo) {
                return;
            }
            if (
                gameLogTable.value.vip &&
                !friendStore.localFavoriteFriends.has(entry.userId) &&
                (entry.type === 'OnPlayerJoined' ||
                    entry.type === 'OnPlayerLeft' ||
                    entry.type === 'VideoPlay' ||
                    entry.type === 'PortalSpawn' ||
                    entry.type === 'External')
            ) {
                return;
            }
            if (gameLogTable.value.filter.length > 0 && !gameLogTable.value.filter.includes(entry.type)) {
                return;
            }
            if (!gameLogSearch(entry)) {
                return;
            }
            insertGameLogSorted(entry);
            sweepGameLog();
        }
        // Keep sessions view live while it is active
        if (sessionsViewMode.value === 'sessions') {
            appendSessionsEntry(entry);
        }
    }

    /**
     * @param input
     */
    async function addGamelogLocationToDatabase(input) {
        const groupName = await getGroupName(input.location);
        const entry = {
            ...input,
            groupName
        };
        return database.addGamelogLocationToDatabase(entry);
    }

    /**
     * @param row
     */
    function gameLogSearch(row) {
        return gameLogSearchFilter(row, gameLogTable.value.search);
    }

    function sweepGameLog() {
        const j = gameLogTableData.value.length;
        const effectiveCap = Math.max(vrcxStore.maxTableSize, gameLogHistoryCapacity);
        if (j > effectiveCap + 50) {
            gameLogTableData.value = gameLogTableData.value.slice(0, -50);
        }
    }

    /**
     * @param {string} value
     */
    function setLastVideoUrl(value) {
        lastVideoUrl.value = value;
    }

    /**
     * @param {string} value
     */
    function setLastResourceloadUrl(value) {
        lastResourceloadUrl.value = value;
    }

    // ── Sessions view methods ──

    /**
     * @param {string} value
     * @returns {number}
     */
    function toSessionsEpoch(value) {
        if (!value) return 0;
        const ts = Date.parse(value);
        return Number.isNaN(ts) ? 0 : ts;
    }

    /**
     * @param {string} value
     * @returns {string}
     */
    function normalizeSessionsSearch(value) {
        return String(value ?? '')
            .trim()
            .toUpperCase();
    }

    /**
     * @returns {boolean}
     */
    function isSessionsGlobalSearchMode() {
        return !sessionsDateRangeActive.value && normalizeSessionsSearch(sessionsSearch.value).length > 0;
    }

    /**
     * @param {object} location
     * @returns {boolean}
     */
    function isSessionsLocationInDateRange(location) {
        if (!sessionsDateRangeActive.value) {
            return true;
        }

        const createdAt = toSessionsEpoch(location?.created_at);
        if (sessionsDateFrom.value) {
            const from = toSessionsEpoch(sessionsDateFrom.value);
            if (createdAt < from) {
                return false;
            }
        }
        if (sessionsDateTo.value) {
            const to = toSessionsEpoch(sessionsDateTo.value);
            if (createdAt > to) {
                return false;
            }
        }
        return true;
    }

    /**
     * @param {string} from
     * @param {string} to
     * @returns {[string, string]}
     */
    function clampSessionsDateRange(from, to) {
        const start = String(from ?? '');
        const end = String(to ?? '');
        const startTs = toSessionsEpoch(start);
        const endTs = toSessionsEpoch(end);
        if (!startTs || !endTs) {
            return [start, end];
        }

        const lower = Math.min(startTs, endTs);
        const upper = Math.max(startTs, endTs);
        if (upper - lower <= SESSIONS_DATE_RANGE_MAX_DAYS * 86400000) {
            return startTs <= endTs ? [start, end] : [end, start];
        }

        const clampedEnd = new Date(lower + SESSIONS_DATE_RANGE_MAX_DAYS * 86400000).toISOString();
        return startTs <= endTs ? [start, clampedEnd] : [clampedEnd, start];
    }

    /**
     * @param {object} event
     * @param {string} value
     * @returns {boolean}
     */
    function isSessionsMemberSearchMatch(event, value) {
        if (!event) {
            return false;
        }

        return [event.displayName].map((item) => String(item ?? '').toUpperCase()).some((item) => item.includes(value));
    }

    /**
     * @param {object} event
     * @param {string} value
     * @returns {boolean}
     */
    function isSessionsEventSearchMatch(event, value) {
        if (!event) {
            return false;
        }
        if (event.type === 'JoinGroup' || event.type === 'LeftGroup') {
            return Array.isArray(event.members)
                ? event.members.some((member) => isSessionsMemberSearchMatch(member, value))
                : false;
        }
        if (gameLogSearchFilter(event, value)) {
            return true;
        }
        return [event.displayName, event.videoName, event.videoUrl]
            .map((item) => String(item ?? '').toUpperCase())
            .some((item) => item.includes(value));
    }

    /**
     * @param {object} segment
     * @param {string} value
     * @returns {boolean}
     */
    function isSessionsSegmentHeaderSearchMatch(segment, value) {
        return [segment.worldName].map((item) => String(item ?? '').toUpperCase()).some((item) => item.includes(value));
    }

    /**
     * @param {object[]} events
     * @returns {object[]}
     */
    function filterSessionsEventsByFilters(events) {
        let result = events;

        if (sessionsVipFilter.value) {
            result = result.filter((event) => event.type === 'VideoPlay' || event.isFavorite);
        }

        if (sessionsEventFilters.value.length > 0) {
            result = result.filter((event) => sessionsEventFilters.value.includes(event.type));
        }

        return result;
    }

    /**
     * @param {object[]} segments
     * @returns {object[]}
     */
    function filterSessionsSegmentsByDateRange(segments) {
        if (!sessionsDateRangeActive.value) {
            return segments;
        }
        return segments.filter((segment) => isSessionsLocationInDateRange(segment));
    }

    /**
     * @param {object[]} segments
     * @returns {object[]}
     */
    function applySessionsSearchFilter(segments) {
        const value = normalizeSessionsSearch(sessionsSearch.value);
        if (!value) {
            return segments;
        }

        const filtered = [];
        for (const segment of segments) {
            if (isSessionsSegmentHeaderSearchMatch(segment, value)) {
                filtered.push(segment);
                continue;
            }

            const events = Array.isArray(segment.events)
                ? segment.events.flatMap((event) => {
                      if (event.type === 'JoinGroup' || event.type === 'LeftGroup') {
                          if (!Array.isArray(event.members)) {
                              return [];
                          }
                          const matchedMembers = event.members.filter((member) =>
                              isSessionsMemberSearchMatch(member, value)
                          );
                          return matchedMembers.map((member) => ({
                              ...member,
                              type: event.type === 'JoinGroup' ? 'OnPlayerJoined' : 'OnPlayerLeft',
                              location: segment.location
                          }));
                      }

                      return isSessionsEventSearchMatch(event, value) ? [event] : [];
                  })
                : [];
            if (events.length > 0) {
                filtered.push({
                    ...segment,
                    events
                });
            }
        }
        return filtered.slice(0, vrcxStore.searchLimit);
    }

    /**
     * Rebuild sessions output from raw data (immediate).
     */
    function rebuildSessions() {
        if (sessionsReloadPending) {
            return;
        }
        const events = filterSessionsEventsByFilters(sessionsRawEvents.value);
        const result = buildGameLogSessions(sessionsRawLocations.value, events);
        sessionsSegments.value = applySessionsSearchFilter(filterSessionsSegmentsByDateRange(result.segments));
    }

    /**
     * Debounced rebuild for real-time appends.
     * Waits for burst of events to settle before recalculating.
     */
    let rebuildSessionsTimer = null;
    function rebuildSessionsDebounced() {
        if (rebuildSessionsTimer) clearTimeout(rebuildSessionsTimer);
        rebuildSessionsTimer = setTimeout(() => {
            rebuildSessionsTimer = null;
            rebuildSessions();
        }, 500);
    }

    /**
     * @param {string[]} value
     */
    async function handleSessionsEventFilterChange(value) {
        const selected = Array.isArray(value) ? value : [];
        const wasAll = sessionsEventFilters.value.length === 0;
        const hasAll = selected.includes(SESSIONS_EVENT_FILTER_ALL);
        const types = selected.filter(
            (item) => item !== SESSIONS_EVENT_FILTER_ALL && SESSIONS_EVENT_FILTER_TYPES.includes(item)
        );

        if (hasAll && !wasAll) {
            sessionsEventFilters.value = [];
        } else if (wasAll && types.length > 0) {
            sessionsEventFilters.value = types;
        } else {
            sessionsEventFilters.value =
                types.length === SESSIONS_EVENT_FILTER_TYPES.length ? [] : types.length > 0 ? types : [];
        }
        if (isSessionsGlobalSearchMode()) {
            await loadSessionsSegments();
            return;
        }
        rebuildSessions();
    }

    /**
     * @param {string} value
     */
    async function setSessionsSearch(value) {
        sessionsSearch.value = String(value ?? '');
        if (isSessionsGlobalSearchMode()) {
            await loadSessionsSegments();
            return;
        }
        await loadSessionsSegments();
    }

    /**
     * @param {string} from
     * @param {string} to
     */
    async function setSessionsDateRange(from, to) {
        const [normalizedFrom, normalizedTo] = clampSessionsDateRange(from, to);
        sessionsDateFrom.value = normalizedFrom;
        sessionsDateTo.value = normalizedTo;
        await loadSessionsSegments();
    }

    /**
     * Clear the active sessions date range.
     */
    async function clearSessionsDateRange() {
        sessionsDateFrom.value = '';
        sessionsDateTo.value = '';
        await loadSessionsSegments();
    }

    /**
     * @param {number | null} beforeId
     * @param {number} fetchCount
     * @returns {Promise<{ beforeId: number | null; hasMore: boolean }>}
     */
    async function loadSessionsSearchBatch(beforeId, fetchCount) {
        const locations = await database.getSessionsLocationSegments(beforeId, fetchCount);
        if (locations.length === 0) {
            return { beforeId, hasMore: false };
        }

        const hasExtraTail = locations.length >= fetchCount;
        if (hasExtraTail) {
            locations.pop();
        }
        if (locations.length === 0) {
            return { beforeId, hasMore: false };
        }

        const events = await fetchEventsForLocations(locations);
        sessionsRawLocations.value = [...sessionsRawLocations.value, ...locations];
        sessionsRawEvents.value = [...sessionsRawEvents.value, ...events];
        rebuildSessions();

        return {
            beforeId: locations[locations.length - 1].id,
            hasMore: hasExtraTail && sessionsSegments.value.length < vrcxStore.searchLimit
        };
    }

    async function finishSessionsLoad() {
        sessionsLoading.value = false;
        if (sessionsReloadPending) {
            sessionsReloadPending = false;
            if (watchState.isLoggedIn && isActiveGameLogRoute() && sessionsViewMode.value === 'sessions') {
                await loadSessionsSegments();
            }
        }
    }

    function areSessionsDataEqual(curLocs, curEvents, curHasMore, curCursor, nextLocs, nextEvents, nextHasMore, nextCursor) {
        if (
            Boolean(curHasMore) !== Boolean(nextHasMore) ||
            curCursor !== nextCursor ||
            curLocs.length !== nextLocs.length ||
            curEvents.length !== nextEvents.length
        ) {
            return false;
        }
        for (let i = 0; i < curLocs.length; i++) {
            const a = curLocs[i];
            const b = nextLocs[i];
            if (
                a?.id !== b?.id ||
                Number(a?.time ?? 0) !== Number(b?.time ?? 0) ||
                String(a?.created_at ?? '') !== String(b?.created_at ?? '') ||
                String(a?.location ?? '') !== String(b?.location ?? '') ||
                String(a?.worldName ?? '') !== String(b?.worldName ?? '') ||
                String(a?.groupName ?? '') !== String(b?.groupName ?? '')
            ) {
                return false;
            }
        }
        for (let i = 0; i < curEvents.length; i++) {
            const a = curEvents[i];
            const b = nextEvents[i];
            if (
                String(a?.type ?? '') !== String(b?.type ?? '') ||
                Number(a?.time ?? 0) !== Number(b?.time ?? 0) ||
                String(a?.created_at ?? '') !== String(b?.created_at ?? '') ||
                String(a?.userId ?? '') !== String(b?.userId ?? '') ||
                String(a?.displayName ?? '') !== String(b?.displayName ?? '') ||
                String(a?.location ?? '') !== String(b?.location ?? '') ||
                String(a?.videoUrl ?? '') !== String(b?.videoUrl ?? '') ||
                String(a?.videoName ?? '') !== String(b?.videoName ?? '')
            ) {
                return false;
            }
        }
        return true;
    }

    /**
     * Load the initial batch of session segments.
     * Uses maxTableSize as a total-event budget: divide by ~50 to estimate
     * a reasonable number of location segments. Fetches one extra and drops
     * the oldest to ensure the boundary has complete event data.
     *
     * @param {{ silent?: boolean }} [options]
     */
    async function loadSessionsSegments(options = {}) {
        const silent = Boolean(options && typeof options === 'object' && options.silent === true);
        if (sessionsLoading.value) {
            if (!silent) {
                sessionsReloadPending = true;
            }
            return;
        }
        if (
            silent &&
            (!watchState.isLoggedIn ||
                !isActiveGameLogRoute() ||
                sessionsViewMode.value !== 'sessions' ||
                sessionsSearch.value.trim() ||
                sessionsDateRangeActive.value ||
                sessionsHistoryBrowsing)
        ) {
            return;
        }
        const epoch = ++sessionsEpoch;
        if (!silent) {
            sessionsLoading.value = true;
            sessionsHistoryBrowsing = false;
        }
        try {
            if (!silent) {
                sessionsCursor.value = null;
                sessionsHasMore.value = true;
            }

            // Derive location budget from maxTableSize (total event budget)
            const locationBudget = Math.max(5, Math.ceil(vrcxStore.maxTableSize / 50));
            let fetchCount = locationBudget + 1; // +1 to drop last for clean boundary

            if (isSessionsGlobalSearchMode()) {
                fetchCount = SESSIONS_GLOBAL_SEARCH_INITIAL_LOCATIONS + 1;
                let beforeId = null;
                let hasMore = true;
                let attempts = 0;
                sessionsRawLocations.value = [];
                sessionsRawEvents.value = [];
                sessionsSegments.value = [];

                while (hasMore && sessionsSegments.value.length === 0 && attempts < SESSIONS_SEARCH_BATCH_ATTEMPTS) {
                    const nextBatch = await loadSessionsSearchBatch(beforeId, fetchCount);
                    if (epoch !== sessionsEpoch) return;
                    beforeId = nextBatch.beforeId;
                    hasMore = nextBatch.hasMore;
                    attempts += 1;
                }

                sessionsCursor.value = beforeId;
                sessionsHasMore.value = hasMore;
                return;
            }

            if (sessionsDateRangeActive.value) {
                let beforeId = null;
                let hasMore = true;
                sessionsRawLocations.value = [];
                sessionsRawEvents.value = [];
                sessionsSegments.value = [];
                while (hasMore && sessionsSegments.value.length === 0) {
                    const locations =
                        beforeId === null
                            ? await database.getSessionsLocationSegmentsByAnchor(
                                  sessionsDateFrom.value || sessionsDateTo.value,
                                  fetchCount
                              )
                            : await database.getSessionsLocationSegments(beforeId, fetchCount);
                    if (epoch !== sessionsEpoch) return;
                    if (locations.length === 0) {
                        hasMore = false;
                        break;
                    }

                    const hasExtraTail = locations.length >= fetchCount;
                    if (hasExtraTail) {
                        locations.pop();
                    }
                    if (locations.length === 0) {
                        hasMore = false;
                        break;
                    }

                    const inRangeLocations = locations.filter((location) => isSessionsLocationInDateRange(location));
                    const oldestLocationEpoch = toSessionsEpoch(locations[locations.length - 1].created_at);
                    const newestLocationEpoch = toSessionsEpoch(locations[0].created_at);
                    const isEntireBatchAfterRange =
                        Boolean(sessionsDateTo.value) && oldestLocationEpoch > toSessionsEpoch(sessionsDateTo.value);
                    const reachedRangeStart =
                        Boolean(sessionsDateFrom.value) &&
                        newestLocationEpoch < toSessionsEpoch(sessionsDateFrom.value);

                    if (inRangeLocations.length === 0) {
                        if (reachedRangeStart || !hasExtraTail) {
                            hasMore = false;
                            break;
                        }
                        beforeId = locations[locations.length - 1].id;
                        hasMore = hasExtraTail || isEntireBatchAfterRange;
                        continue;
                    }

                    const events = await fetchEventsForLocations(inRangeLocations);
                    if (epoch !== sessionsEpoch) return;
                    sessionsRawLocations.value = [...sessionsRawLocations.value, ...inRangeLocations];
                    sessionsRawEvents.value = [...sessionsRawEvents.value, ...events];
                    beforeId = locations[locations.length - 1].id;
                    rebuildSessions();
                    hasMore = hasExtraTail && !reachedRangeStart;
                }
                sessionsCursor.value = beforeId;
                sessionsHasMore.value = hasMore;
                return;
            }

            const locations = await database.getSessionsLocationSegments(null, fetchCount);
            if (epoch !== sessionsEpoch) return;
            if (
                silent &&
                (!watchState.isLoggedIn ||
                    !isActiveGameLogRoute() ||
                    sessionsViewMode.value !== 'sessions' ||
                    sessionsLoading.value ||
                    sessionsHistoryBrowsing ||
                    sessionsSearch.value.trim() ||
                    sessionsDateRangeActive.value)
            ) {
                return;
            }
            if (locations.length === 0) {
                if (silent && sessionsRawLocations.value.length === 0 && !sessionsHasMore.value) {
                    return;
                }
                sessionsRawLocations.value = [];
                sessionsRawEvents.value = [];
                sessionsSegments.value = [];
                sessionsCursor.value = null;
                sessionsHasMore.value = false;
                return;
            }

            // Drop last segment for boundary cleanliness
            const hasExtraTail = locations.length >= fetchCount;
            if (hasExtraTail) {
                locations.pop();
            }

            const events = await fetchEventsForLocations(locations);
            if (epoch !== sessionsEpoch) return;
            if (
                silent &&
                (!watchState.isLoggedIn ||
                    !isActiveGameLogRoute() ||
                    sessionsViewMode.value !== 'sessions' ||
                    sessionsLoading.value ||
                    sessionsHistoryBrowsing ||
                    sessionsSearch.value.trim() ||
                    sessionsDateRangeActive.value)
            ) {
                return;
            }
            const nextCursor = locations[locations.length - 1].id;
            if (
                silent &&
                areSessionsDataEqual(
                    sessionsRawLocations.value,
                    sessionsRawEvents.value,
                    sessionsHasMore.value,
                    sessionsCursor.value,
                    locations,
                    events,
                    hasExtraTail,
                    nextCursor
                )
            ) {
                return;
            }

            sessionsRawLocations.value = locations;
            sessionsRawEvents.value = events;
            sessionsHistoryBrowsing = false;
            rebuildSessions();

            sessionsCursor.value = nextCursor;
            sessionsHasMore.value = hasExtraTail;
        } finally {
            if (!silent) {
                await finishSessionsLoad();
            }
        }
    }

    /**
     * Load more (older) session segments for infinite scroll.
     */
    async function loadMoreSessionsSegments() {
        if (sessionsLoading.value || !sessionsHasMore.value) return;
        const epoch = ++sessionsEpoch;
        sessionsLoading.value = true;
        try {
            const batchBudget = Math.max(3, Math.ceil(vrcxStore.maxTableSize / 100));
            const fetchCount = batchBudget + 1;

            if (isSessionsGlobalSearchMode()) {
                let beforeId = sessionsCursor.value;
                /** @type {boolean} */
                let hasMore = sessionsHasMore.value;
                const previousCount = sessionsSegments.value.length;
                let attempts = 0;

                while (
                    hasMore &&
                    beforeId != null &&
                    sessionsSegments.value.length < vrcxStore.searchLimit &&
                    sessionsSegments.value.length === previousCount &&
                    attempts < SESSIONS_SEARCH_BATCH_ATTEMPTS
                ) {
                    const nextBatch = await loadSessionsSearchBatch(beforeId, fetchCount);
                    if (epoch !== sessionsEpoch) return;
                    beforeId = nextBatch.beforeId;
                    hasMore = nextBatch.hasMore;
                    attempts += 1;
                }

                sessionsHistoryBrowsing = true;
                sessionsCursor.value = beforeId;
                sessionsHasMore.value = hasMore;
                return;
            }

            const moreLocations = await database.getSessionsLocationSegments(sessionsCursor.value, fetchCount);
            if (epoch !== sessionsEpoch) return;
            if (moreLocations.length === 0) {
                sessionsHasMore.value = false;
                return;
            }

            const hasExtraTail = moreLocations.length >= fetchCount;
            if (hasExtraTail) {
                moreLocations.pop();
            }

            const moreEvents = await fetchEventsForLocations(moreLocations);
            if (epoch !== sessionsEpoch) return;

            sessionsHistoryBrowsing = true;
            sessionsRawLocations.value = [...sessionsRawLocations.value, ...moreLocations];
            sessionsRawEvents.value = [...sessionsRawEvents.value, ...moreEvents];
            rebuildSessions();

            sessionsCursor.value = moreLocations[moreLocations.length - 1].id;
            sessionsHasMore.value =
                hasExtraTail &&
                (!sessionsDateRangeActive.value ||
                    toSessionsEpoch(moreLocations[moreLocations.length - 1].created_at) >=
                        toSessionsEpoch(sessionsDateFrom.value));
        } finally {
            await finishSessionsLoad();
        }
    }

    /**
     * Jump to a time anchor (load segments from N hours ago).
     *
     * @param {number} hours - How many hours back
     */
    async function jumpToSessionsAnchor(hours) {
        if (sessionsLoading.value) return;
        const epoch = ++sessionsEpoch;
        sessionsLoading.value = true;
        sessionsHistoryBrowsing = true;
        try {
            const sinceDate = new Date(Date.now() - hours * 3600 * 1000).toISOString();
            const maxSegments = Math.max(10, Math.ceil(vrcxStore.maxTableSize / 25));

            const locations = await database.getSessionsLocationSegmentsByAnchor(sinceDate, maxSegments + 1);
            if (epoch !== sessionsEpoch) return;
            if (locations.length === 0) {
                sessionsRawLocations.value = [];
                sessionsRawEvents.value = [];
                sessionsSegments.value = [];
                sessionsHasMore.value = false;
                sessionsCursor.value = null;
                return;
            }

            // Drop last segment for boundary cleanliness
            const hasExtraTail = locations.length > maxSegments;
            if (hasExtraTail) {
                locations.pop();
            }

            const events = await fetchEventsForLocations(locations);
            if (epoch !== sessionsEpoch) return;
            sessionsRawLocations.value = locations;
            sessionsRawEvents.value = events;
            rebuildSessions();

            sessionsCursor.value = locations[locations.length - 1].id;
            sessionsHasMore.value = true;
        } finally {
            await finishSessionsLoad();
        }
    }

    /**
     * Fetch events (join/leave + video) for a batch of location segments.
     *
     * @param {object[]} locations
     * @returns {Promise<object[]>}
     */
    async function fetchEventsForLocations(locations) {
        const locationTags = [...new Set(locations.map((l) => l.location))];
        const dates = locations.map((l) => new Date(l.created_at).getTime());
        const minDate = new Date(Math.min(...dates) - 86400000).toISOString();
        const maxDate = new Date(Math.max(...dates) + 86400000).toISOString();
        const events = await database.getSessionsEventsForSegments(locationTags, minDate, maxDate);
        for (const e of events) {
            e.isFriend = gameLogIsFriend(e);
            e.isFavorite = gameLogIsFavorite(e);
        }
        return events;
    }

    async function toggleSessionsVipFilter() {
        sessionsVipFilter.value = !sessionsVipFilter.value;
        if (isSessionsGlobalSearchMode()) {
            await loadSessionsSegments();
            return;
        }
        rebuildSessions();
    }

    /**
     * Append a real-time entry to the sessions raw data and rebuild.
     * Only handles event types relevant to the sessions view.
     *
     * @param {object} entry
     */
    function appendSessionsEntry(entry) {
        const type = entry.type;
        if (type !== 'OnPlayerJoined' && type !== 'OnPlayerLeft' && type !== 'VideoPlay' && type !== 'Location') {
            return;
        }

        if (type === 'Location') {
            // Add a new location segment
            sessionsRawLocations.value = [
                {
                    id: entry.rowId || Date.now(),
                    created_at: entry.created_at,
                    location: entry.location,
                    worldId: entry.worldId,
                    worldName: entry.worldName,
                    time: entry.time,
                    groupName: entry.groupName || ''
                },
                ...sessionsRawLocations.value
            ];
        } else {
            // Append event
            sessionsRawEvents.value = [
                ...sessionsRawEvents.value,
                {
                    type,
                    created_at: entry.created_at,
                    displayName: entry.displayName,
                    userId: entry.userId,
                    location: entry.location,
                    videoUrl: entry.videoUrl,
                    videoName: entry.videoName,
                    videoId: entry.videoId,
                    isFriend: entry.isFriend,
                    isFavorite: entry.isFavorite
                }
            ];
        }
        rebuildSessionsDebounced();
    }

    /**
     * Switch between sessions and table view.
     *
     * @param {'sessions' | 'table'} mode
     */
    async function setSessionsViewMode(mode) {
        if (mode !== 'sessions' && mode !== 'table') {
            return;
        }
        if (sessionsViewMode.value === mode) {
            return;
        }
        sessionsViewMode.value = mode;
        if (mode === 'table') {
            sessionsEpoch++;
            sessionsReloadPending = false;
        } else {
            gameLogLookupEpoch++;
            gameLogTable.value.loading = false;
            gameLogTable.value.loadingMore = false;
        }
        await configRepository.setString('VRCX_gameLogViewMode', mode);
        if (sessionsViewMode.value !== mode) {
            return;
        }
        if (mode === 'table') {
            await gameLogTableLookup();
        } else {
            gameLogTableData.value = [];
            await loadSessionsSegments();
        }
    }

    function getLocalTodayDayStr() {
        const now = new Date();
        const y = now.getFullYear();
        const m = String(now.getMonth() + 1).padStart(2, '0');
        const d = String(now.getDate()).padStart(2, '0');
        return `${y}-${m}-${d}`;
    }

    function isActiveGameLogRoute() {
        const route = router.currentRoute.value;
        const isDashboardPanel =
            route?.name === 'dashboard' && dashboardStore.getDashboard(route?.params?.id, 'game-log');
        return route?.name === 'game-log' || Boolean(isDashboardPanel);
    }

    /**
     * Silently refreshes the active GameLog view (table or sessions) when viewing the latest date
     * without interrupting historical date browsing, active search queries, multi-page browsing, or flashing loaders.
     *
     * @param {{ forceDateRefresh?: boolean }} [options]
     */
    async function refreshActiveGameLogView(options = {}) {
        const forceDateRefresh = Boolean(options?.forceDateRefresh);
        if (!watchState.isLoggedIn || !isActiveGameLogRoute()) {
            return;
        }
        if (silentRefreshInFlight) {
            if (forceDateRefresh) {
                pendingForceGameLogRefresh = true;
            }
            return;
        }

        silentRefreshInFlight = true;
        let runPendingFollowUp = false;
        try {
            if (sessionsViewMode.value === 'sessions') {
                if (
                    sessionsLoading.value ||
                    sessionsSearch.value.trim() ||
                    sessionsDateRangeActive.value ||
                    sessionsHistoryBrowsing
                ) {
                    return;
                }
                await loadSessionsSegments({ silent: true });
                return;
            }

            if (
                gameLogTable.value.loading ||
                gameLogTable.value.loadingMore ||
                nonSilentGameLogLookupInFlight > 0 ||
                gameLogTable.value.search.trim() ||
                hasLoadedOlderPages ||
                Number(gameLogTable.value.pageIndex || 0) > 0
            ) {
                return;
            }

            const supportsDateNav = Boolean(gameLogDateNav.enabled.value);
            if (supportsDateNav && gameLogDateNav.initialized.value) {
                if (gameLogDateNav.loadingIndex.value || gameLogDateNav.loadingMonth.value) {
                    return;
                }
                if (!gameLogDateNav.isViewingLatest.value) {
                    return;
                }

                const modeBefore = gameLogDateNav.mode.value;
                const prevSelectedDate = gameLogDateNav.selectedDate.value;
                const prevSelectedMonth = gameLogDateNav.selectedMonth.value;

                if (modeBefore !== 'all') {
                    const todayStr = getLocalTodayDayStr();
                    const todayMonthStr = todayStr.slice(0, 7);
                    const dateBehindToday =
                        modeBefore === 'month'
                            ? !gameLogDateNav.maxMonth.value || todayMonthStr > gameLogDateNav.maxMonth.value
                            : !gameLogDateNav.latestDay.value || todayStr > gameLogDateNav.latestDay.value;
                    const nowMs = Date.now();
                    const allowMidnightProbe = dateBehindToday && nowMs - lastSilentDateProbeAtMs >= 10 * 60 * 1000;
                    const needDateIndexRefresh = forceDateRefresh || allowMidnightProbe;

                    if (needDateIndexRefresh) {
                        lastSilentDateProbeAtMs = nowMs;
                        const bounds = await gameLogDateNav.ensureInitialized(true);

                        // Re-verify live state after awaiting date index so user interactions are never overridden.
                        // Allow empty -> first-day auto-selection when the database transitions from 0 rows to its first record.
                        if (
                            !watchState.isLoggedIn ||
                            !isActiveGameLogRoute() ||
                            sessionsViewMode.value !== 'table' ||
                            gameLogTable.value.loading ||
                            gameLogTable.value.loadingMore ||
                            nonSilentGameLogLookupInFlight > 0 ||
                            gameLogTable.value.search.trim() ||
                            hasLoadedOlderPages ||
                            Number(gameLogTable.value.pageIndex || 0) > 0 ||
                            gameLogDateNav.mode.value !== modeBefore ||
                            (prevSelectedDate && gameLogDateNav.selectedDate.value !== prevSelectedDate) ||
                            (prevSelectedMonth && gameLogDateNav.selectedMonth.value !== prevSelectedMonth)
                        ) {
                            return;
                        }

                        const nextLatestDay = gameLogDateNav.latestDay.value;
                        const nextMaxMonth = gameLogDateNav.maxMonth.value;
                        let pendingBounds = bounds;
                        if (
                            modeBefore === 'day' &&
                            nextLatestDay &&
                            prevSelectedDate &&
                            nextLatestDay > prevSelectedDate &&
                            typeof gameLogDateNav.selectDay === 'function'
                        ) {
                            await gameLogDateNav.selectDay(nextLatestDay, { notify: false });
                            pendingBounds = gameLogDateNav.currentBounds?.value || pendingBounds;
                        } else if (
                            modeBefore === 'month' &&
                            nextMaxMonth &&
                            prevSelectedMonth &&
                            nextMaxMonth > prevSelectedMonth &&
                            typeof gameLogDateNav.selectMonth === 'function'
                        ) {
                            await gameLogDateNav.selectMonth(nextMaxMonth, { notify: false });
                            pendingBounds = gameLogDateNav.currentBounds?.value || pendingBounds;
                        }

                        // Re-verify again after awaiting selectDay/selectMonth before mutating date bounds or dispatching silent lookup.
                        if (
                            !watchState.isLoggedIn ||
                            !isActiveGameLogRoute() ||
                            sessionsViewMode.value !== 'table' ||
                            gameLogTable.value.loading ||
                            gameLogTable.value.loadingMore ||
                            nonSilentGameLogLookupInFlight > 0 ||
                            gameLogTable.value.search.trim() ||
                            hasLoadedOlderPages ||
                            Number(gameLogTable.value.pageIndex || 0) > 0 ||
                            !gameLogDateNav.isViewingLatest.value
                        ) {
                            return;
                        }

                        if (pendingBounds) {
                            gameLogTable.value.dateFrom = pendingBounds.dateFrom;
                            gameLogTable.value.dateTo = pendingBounds.dateTo;
                        }
                    }
                }
            }

            await gameLogTableLookup({ silent: true });
        } finally {
            runPendingFollowUp = pendingForceGameLogRefresh && watchState.isLoggedIn && isActiveGameLogRoute();
            pendingForceGameLogRefresh = false;
            silentRefreshInFlight = false;
        }
        if (runPendingFollowUp) {
            await refreshActiveGameLogView({ forceDateRefresh: true });
        }
    }

    return {
        state,

        nowPlaying,
        gameLogTable,
        gameLogTableData,
        gameLogDateNav,
        lastVideoUrl,
        lastResourceloadUrl,
        latestGameLogEntry,

        // Sessions view state
        sessionsViewMode,
        sessionsSegments,
        sessionsLoading,
        sessionsHasMore,
        sessionsVipFilter,
        sessionsEventFilters,
        sessionsSearch,
        sessionsDateFrom,
        sessionsDateTo,
        sessionsEventFilterSelection,
        sessionsDateRangeActive,
        sessionsEventFilterTypes: SESSIONS_EVENT_FILTER_TYPES,
        sessionsDateRangeMaxDays: SESSIONS_DATE_RANGE_MAX_DAYS,

        clearNowPlaying,
        resetLastMediaUrls,
        gameLogIsFriend,
        gameLogIsFavorite,
        gameLogTableLookup,
        refreshActiveGameLogView,
        loadMoreGameLogHistory,
        setGameLogPageSize,
        addGameLog,
        addGamelogLocationToDatabase,

        // Sessions view methods
        loadSessionsSegments,
        loadMoreSessionsSegments,
        jumpToSessionsAnchor,
        setSessionsViewMode,
        toggleSessionsVipFilter,
        handleSessionsEventFilterChange,
        setSessionsSearch,
        setSessionsDateRange,
        clearSessionsDateRange,

        // Media parsers (used by coordinator)
        addGameLogVideo,
        addGameLogVRDancing,
        addGameLogLSMedia,
        addGameLogPopcornPalace,
        handleNowPlayingEvent,
        resetNowPlayingProducers,
        hasNowPlayingProducer,
        setLastVideoUrl,
        setLastResourceloadUrl
    };
});
