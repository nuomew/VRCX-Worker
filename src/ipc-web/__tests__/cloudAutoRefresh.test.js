import { webcrypto } from 'node:crypto';
import { createPinia, setActivePinia } from 'pinia';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { encryptAesGcm, sha256Hex } from '../../../cloud/src/crypto/vault';
import { getRssAggregatedFeed } from '../../../cloud/src/sync/backgroundFeedSync';
import {
    applyCloudRssSnapshot,
    getNextCloudRssPollAt,
    isCloudRssPollDue,
    pollCloudRssFeed,
    resetCloudRssSyncState,
    scheduleCloudRssPollAfter
} from '../cloudRssSync.js';
import { cloudState } from '../cloudState.js';
import { watchState } from '../../services/watchState.js';

vi.mock('../../../cloud/src/db/externalMysql', () => ({}));
vi.mock('vue-i18n', () => ({
    useI18n: () => ({
        t: (key) => key,
        locale: { value: 'zh-CN' }
    })
}));
vi.mock('worker-timers', () => ({
    setTimeout: vi.fn((fn, ms) => globalThis.setTimeout(fn, ms)),
    clearTimeout: vi.fn((id) => globalThis.clearTimeout(id)),
    setInterval: vi.fn((fn, ms) => globalThis.setInterval(fn, ms)),
    clearInterval: vi.fn((id) => globalThis.clearInterval(id))
}));
vi.mock('../../stores/auth', () => ({ useAuthStore: () => ({ updateStoredUser: vi.fn() }) }));
vi.mock('../../stores/user', () => ({ useUserStore: () => ({ currentUser: { id: 'usr_self' }, getAllProductPurchases: vi.fn() }) }));
vi.mock('../../stores/friend', () => ({ useFriendStore: () => ({ setIsRefreshFriendsLoading: vi.fn(), friends: new Map() }) }));
vi.mock('../../stores/vrcx', () => ({ useVrcxStore: () => ({ clearVRCXCacheFrequency: 0, setIpcEnabled: vi.fn(), tryAutoBackupVrcRegistry: vi.fn() }) }));
vi.mock('../../stores/settings/discordPresence', () => ({ useDiscordPresenceSettingsStore: () => ({ discordActive: false, updateDiscord: vi.fn() }) }));
vi.mock('../../stores/vrcxUpdater', () => ({ useVRCXUpdaterStore: () => ({ autoUpdateVRCX: 'Off', checkForVRCXUpdate: vi.fn() }) }));
vi.mock('../../stores/vr', () => ({ useVrStore: () => ({ vrInit: vi.fn() }) }));
vi.mock('../../stores/notification', () => ({ useNotificationStore: () => ({ checkInventoryBundles: vi.fn(), checkFreeStoreItems: vi.fn(), notificationTable: { data: [] }, unseenNotifications: [] }) }));
vi.mock('../../stores/notification/index.js', () => ({ useNotificationStore: () => ({ checkInventoryBundles: vi.fn(), checkFreeStoreItems: vi.fn(), notificationTable: { data: [] }, unseenNotifications: [] }) }));
vi.mock('../../stores/gameLog/index.js', () => ({ useGameLogStore: () => ({ refreshActiveGameLogView: vi.fn() }) }));
vi.mock('../../stores/feed.js', () => ({ useFeedStore: () => ({ feedTable: {}, feedTableLookup: vi.fn(), mergeRecentFeeds: vi.fn() }) }));
vi.mock('../../services/database', () => ({ database: { optimize: vi.fn(async () => {}) } }));
vi.mock('../../coordinators/friendSyncCoordinator', () => ({ runRefreshFriendsListFlow: vi.fn() }));
vi.mock('../../coordinators/gameCoordinator', () => ({ runUpdateIsGameRunningFlow: vi.fn() }));
vi.mock('../../coordinators/gameLogCoordinator', () => ({ addGameLogEvent: vi.fn() }));
vi.mock('../../coordinators/moderationCoordinator', () => ({ runRefreshPlayerModerationsFlow: vi.fn() }));
vi.mock('../../coordinators/vrcxCoordinator', () => ({ clearVRCXCache: vi.fn() }));
vi.mock('../../coordinators/groupCoordinator', () => ({ handleGroupUserInstances: vi.fn() }));
vi.mock('../../coordinators/userCoordinator', () => ({ applyUser: vi.fn(), getCurrentUser: vi.fn(), updateAutoStateChange: vi.fn() }));
vi.mock('../../coordinators/authCoordinator.js', () => ({ runLogoutFlow: vi.fn() }));
vi.mock('../../coordinators/searchIndexCoordinator.js', () => ({ removeFriendSearchIndex: vi.fn() }));
vi.mock('../../api', () => ({ groupRequest: { getUsersGroupInstances: vi.fn() } }));

function mockOk(data) {
    return new Response(JSON.stringify({ ok: true, data }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' }
    });
}

function mockErr(code, message, status = 500) {
    return new Response(JSON.stringify({ ok: false, error: { code, message } }), {
        status,
        headers: { 'Content-Type': 'application/json' }
    });
}

describe('cloud web auto-refresh scheduling, visibility resume, and stale snapshot self-healing', () => {
    let fetchSpy;

    beforeEach(() => {
        vi.useFakeTimers();
        vi.setSystemTime(new Date('2026-12-28T08:00:00.000Z'));
        setActivePinia(createPinia());
        globalThis.WEB = true;
        cloudState.authenticated = true;
        cloudState.cloudFallbackAllowed = true;
        cloudState.desktop.active = false;
        cloudState.webSyncIntervalSeconds = 300;
        watchState.isLoggedIn = true;
        watchState.isFriendsLoaded = true;
        resetCloudRssSyncState();
        fetchSpy = vi.spyOn(globalThis, 'fetch');
    });

    afterEach(() => {
        resetCloudRssSyncState();
        watchState.isLoggedIn = false;
        watchState.isFriendsLoaded = false;
        vi.restoreAllMocks();
        vi.unstubAllGlobals();
        vi.useRealTimers();
    });

    it('keeps a due poll pending while tab is hidden and catches up immediately on visibilitychange', async () => {
        const { useUpdateLoopStore } = await import('../../stores/updateLoop.js');
        const store = useUpdateLoopStore();

        let vis = 'hidden';
        const visDesc = Object.getOwnPropertyDescriptor(document, 'visibilityState');
        Object.defineProperty(document, 'visibilityState', {
            configurable: true,
            get: () => vis
        });

        try {
            // Schedule poll for 60s from now and advance 5 minutes while tab stays hidden.
            scheduleCloudRssPollAfter(60_000);
            vi.advanceTimersByTime(300_000);
            expect(isCloudRssPollDue()).toBe(true);

            // Simulate updateLoop ticks while hidden: must NOT poll AND must NOT reset due time.
            await store.updateLoop();
            expect(fetchSpy).not.toHaveBeenCalled();
            expect(isCloudRssPollDue()).toBe(true);

            // User switches back to the tab -> visibilitychange triggers immediate catch-up poll!
            fetchSpy.mockResolvedValueOnce(
                mockOk({ changed: false, syncedAt: '2026-12-28T08:04:00.000Z', hasVrcSession: true })
            );
            vis = 'visible';
            document.dispatchEvent(new Event('visibilitychange'));
            await Promise.resolve();
            await Promise.resolve();

            expect(fetchSpy).toHaveBeenCalledTimes(1);
            expect(fetchSpy.mock.calls[0][0]).toContain('/api/rss/feed');
        } finally {
            if (visDesc) {
                Object.defineProperty(document, 'visibilityState', visDesc);
            } else {
                delete document.visibilityState;
            }
        }
    });

    it('never drops the next scheduled cycle after a slow response or manual refresh, and honors 15s error retry', async () => {
        cloudState.webSyncIntervalSeconds = 300;

        // 1. Slow 10s response: next due time is anchored to completion time so next cycle is never skipped by minWaitMs
        fetchSpy.mockImplementationOnce(
            () =>
                new Promise((resolve) => {
                    setTimeout(() => {
                        resolve(mockOk({ changed: false, syncedAt: '2026-12-28T08:00:10.000Z', hasVrcSession: true }));
                    }, 10_000);
                })
        );
        const slowPromise = pollCloudRssFeed({ forceSync: false });
        await vi.advanceTimersByTimeAsync(10_000);
        await slowPromise;

        const dueAfterSlow = getNextCloudRssPollAt();
        expect(dueAfterSlow).toBe(Date.now() + 300_000);
        expect(isCloudRssPollDue()).toBe(false);

        await vi.advanceTimersByTimeAsync(300_000);
        expect(isCloudRssPollDue()).toBe(true);

        // 2. Transient 500 error schedules an actual 15s retry (not 300s!)
        fetchSpy.mockResolvedValueOnce(mockErr('UPSTREAM_500', 'temporary failure', 500));
        await expect(pollCloudRssFeed({ forceSync: false })).rejects.toThrow();
        expect(getNextCloudRssPollAt()).toBe(Date.now() + 15_000);
        expect(isCloudRssPollDue()).toBe(false);

        await vi.advanceTimersByTimeAsync(15_000);
        expect(isCloudRssPollDue()).toBe(true);
        fetchSpy.mockResolvedValueOnce(mockOk({ changed: false, syncedAt: '2026-12-28T08:05:25.000Z', hasVrcSession: true }));
        await pollCloudRssFeed({ forceSync: false });
        expect(fetchSpy).toHaveBeenCalledTimes(3);

        // 3. Lowering webSyncIntervalSeconds from 300s to 60s takes effect immediately
        await vi.advanceTimersByTimeAsync(65_000);
        expect(isCloudRssPollDue()).toBe(false);
        cloudState.webSyncIntervalSeconds = 60;
        expect(isCloudRssPollDue()).toBe(true);
    });

    it('schedules initial poll based on startup snapshot age instead of always waiting a full interval', () => {
        cloudState.webSyncIntervalSeconds = 300;
        const fourMinAgo = new Date(Date.now() - 240_000).toISOString();
        const viewer = { id: 'usr_self', friends: [] };
        const friendStore = {
            state: { friendNumber: 0 },
            friendLog: new Map(),
            friends: new Map(),
            addFriend: vi.fn(),
            deleteFriend: vi.fn(),
            runInSortedFriendsBatch: (fn) => fn()
        };

        applyCloudRssSnapshot(
            {
                status: 'ready',
                changed: true,
                syncedAt: fourMinAgo,
                viewer,
                friends: [],
                onlineFriends: []
            },
            {
                userStore: { currentUser: viewer },
                friendStore,
                feedStore: {},
                notificationStore: { notificationTable: { data: [] }, unseenNotifications: [] },
                applyUser: vi.fn()
            }
        );

        const waitMs = getNextCloudRssPollAt() - Date.now();
        // 4 min old snapshot + 5 min interval + 15s Cron commit grace => ~75s wait instead of 300s
        expect(waitMs).toBe(75_000);
    });

    it('self-heals overdue Cron snapshots by automatically calling POST /api/rss/sync when /api/rss/feed flags stale=true', async () => {
        cloudState.webSyncIntervalSeconds = 300;
        fetchSpy
            .mockResolvedValueOnce(
                mockOk({
                    changed: false,
                    stale: true,
                    syncedAt: '2026-12-28T07:40:00.000Z',
                    hasVrcSession: true
                })
            )
            .mockResolvedValueOnce(
                mockOk({
                    changed: false,
                    syncedAt: '2026-12-28T08:00:00.000Z',
                    hasVrcSession: true
                })
            );

        const result = await pollCloudRssFeed({ forceSync: false });
        expect(fetchSpy).toHaveBeenCalledTimes(2);
        expect(fetchSpy.mock.calls[0][0]).toContain('/api/rss/feed');
        expect(fetchSpy.mock.calls[1][0]).toContain('/api/rss/sync');
        expect(fetchSpy.mock.calls[1][1]?.method).toBe('POST');
        expect(result?.syncedAt).toBe('2026-12-28T08:00:00.000Z');
    });

    it('marks passive getRssAggregatedFeed responses stale=true only when Cron snapshot is overdue and eligible', async () => {
        vi.stubGlobal('crypto', webcrypto);
        fetchSpy.mockImplementation(() => {
            throw new Error('Unexpected upstream VRChat call during passive GET /api/rss/feed');
        });

        const key = crypto.randomUUID();
        const auth = crypto.randomUUID();
        const { ciphertextB64, ivB64 } = await encryptAesGcm(key, JSON.stringify({ auth }));
        const staleAt = new Date(Date.now() - 400_000).toISOString(); // > 300s + 45s
        const meta = { lastStatus: 'ok', lastSuccessAt: staleAt, lastRunAt: staleAt };
        const owner = {
            userId: 'usr_self',
            sessionHash: await sha256Hex(auth),
            viewer: { id: 'usr_self', displayName: 'Alice' }
        };
        const rss = { syncedAt: staleAt, onlineFriends: [] };
        const configBundle = { 'cloud:bgFeedSyncEnabled': 'true' };

        const db = {
            prepare(sql) {
                return {
                    sql,
                    bind(...values) {
                        this.values = values;
                        return this;
                    },
                    async all() {
                        return { results: [] };
                    },
                    async first() {
                        return sql.includes('cloud_rss_snapshot') ? { payload_json: JSON.stringify(rss) } : null;
                    }
                };
            },
            async batch(statements) {
                return statements.map(({ sql }) => {
                    if (sql.includes('config_bundles')) {
                        return { results: [{ payload_json: JSON.stringify(configBundle) }] };
                    }
                    if (sql.includes('cloud_cookie_vault')) {
                        return { results: [{ ciphertext_b64: ciphertextB64, iv_b64: ivB64, updated_at: staleAt }] };
                    }
                    if (sql.includes('cloud_bg_sync_state')) {
                        return {
                            results: [
                                { state_key: 'poller_meta', payload_json: JSON.stringify(meta) },
                                { state_key: 'friend_log_owner', payload_json: JSON.stringify(owner) }
                            ]
                        };
                    }
                    return { results: [] };
                });
            }
        };
        const env = { COOKIE_MASTER_KEY: key, DB_CORE: db, DB_FEED: db, DB_GAMELOG: db };

        // 1. Overdue snapshot -> stale: true (with 0 VRChat calls!)
        const overdue = await getRssAggregatedFeed(env, { viewerId: 'usr_self', since: staleAt });
        expect(overdue.changed).toBe(false);
        expect(overdue.stale).toBe(true);
        expect(fetchSpy).not.toHaveBeenCalled();

        // 2. Fresh snapshot -> stale omitted
        const freshAt = new Date(Date.now() - 60_000).toISOString();
        rss.syncedAt = meta.lastSuccessAt = meta.lastRunAt = freshAt;
        const fresh = await getRssAggregatedFeed(env, { viewerId: 'usr_self', since: freshAt });
        expect(fresh.changed).toBe(false);
        expect(fresh.stale).toBeUndefined();

        // 3. Background sync disabled -> stale omitted even when overdue
        rss.syncedAt = meta.lastSuccessAt = meta.lastRunAt = staleAt;
        configBundle['cloud:bgFeedSyncEnabled'] = 'false';
        const disabled = await getRssAggregatedFeed(env, { viewerId: 'usr_self', since: staleAt });
        expect(disabled.changed).toBe(false);
        expect(disabled.stale).toBeUndefined();
    });
});
