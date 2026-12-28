import { cloudFetch, onCloudUnauthorized } from './apiClient.js';
import {
    bootstrapCache,
    clearCloudFriendPresenceTime,
    setCloudFriendPresenceTime
} from './bootstrapCache.js';
import { clampWebSyncIntervalSeconds, cloudState } from './cloudState.js';
import { fetchDesktopRssJsSnapshot } from './desktopRssLoader.js';
import { removeFriendSearchIndex } from '../coordinators/searchIndexCoordinator.js';
import { runLogoutFlow } from '../coordinators/authCoordinator.js';
import { applyUser } from '../coordinators/userCoordinator.js';
import { AppDebug } from '../services/appConfig.js';
import { setSuppressCloudFeedWrites } from '../services/database/cloud/index.js';
import { applyBoopLegacyHandling } from '../shared/utils/notificationTransforms.js';
import { useFeedStore } from '../stores/feed.js';
import { useFriendStore } from '../stores/friend.js';
import { useGameLogStore } from '../stores/gameLog/index.js';
import { useNotificationStore } from '../stores/notification/index.js';
import { useUserStore } from '../stores/user.js';
import { watchState } from '../services/watchState.js';

let lastRssSyncedAt = '';
let onlineRevision = '';
/** @type {string | null} */
let lastGameLogWatermark = null;
let inFlightRssPoll = null;
let inFlightIsForce = false;
let lastRssPollAttemptAt = 0;
let nextRssPollDueAt = 0;
let lastScheduleAnchorAt = 0;
let lastStaleFallbackSyncAt = 0;
let rssSyncEpoch = 0;

function getCloudRssIntervalMs() {
    return Math.max(60, clampWebSyncIntervalSeconds(cloudState.webSyncIntervalSeconds)) * 1000;
}

/**
 * Returns the wall-clock timestamp (ms) when the next automatic passive RSS poll is due.
 * Caps the due time by the current `webSyncIntervalSeconds` so lowering the interval takes effect immediately.
 */
export function getNextCloudRssPollAt() {
    if (nextRssPollDueAt <= 0) {
        return 0;
    }
    const intervalMs = getCloudRssIntervalMs();
    const anchor = lastRssPollAttemptAt > 0 ? lastRssPollAttemptAt : lastScheduleAnchorAt;
    if (anchor > 0) {
        return Math.min(nextRssPollDueAt, anchor + intervalMs);
    }
    return nextRssPollDueAt;
}

/**
 * Schedules the next passive RSS poll relative to `now` (e.g., on login or desktop startup).
 * When `onlyIfUnscheduled` is true, preserves an earlier startup-derived due timestamp.
 *
 * @param {number} delayMs
 * @param {{ onlyIfUnscheduled?: boolean }} [options]
 */
export function scheduleCloudRssPollAfter(delayMs, options = {}) {
    if (options.onlyIfUnscheduled && nextRssPollDueAt > 0) {
        return;
    }
    const now = Date.now();
    lastScheduleAnchorAt = now;
    nextRssPollDueAt = now + Math.max(0, Number(delayMs) || 0);
}

/**
 * Returns true when a passive RSS poll is currently due and not already in flight.
 *
 * @param {number} [now]
 */
export function isCloudRssPollDue(now = Date.now()) {
    if (inFlightRssPoll) {
        return false;
    }
    const dueAt = getNextCloudRssPollAt();
    return dueAt <= 0 || now >= dueAt;
}

/**
 * Resets in-memory RSS sync watermark (used on logout or tests).
 */
export function resetCloudRssSyncState() {
    rssSyncEpoch++;
    lastRssSyncedAt = '';
    onlineRevision = '';
    cloudState.startupViewerId = '';
    lastGameLogWatermark = null;
    lastRssPollAttemptAt = 0;
    nextRssPollDueAt = 0;
    lastScheduleAnchorAt = 0;
    lastStaleFallbackSyncAt = 0;
    inFlightRssPoll = null;
    inFlightIsForce = false;
}

onCloudUnauthorized(resetCloudRssSyncState);

/**
 * Applies a single cloud RSS aggregated snapshot (online friends, new Feed events, and notifications)
 * to the local Pinia stores with zero direct api.vrchat.cloud calls.
 *
 * @param {{
 *     changed?: boolean;
 *     stale?: boolean;
 *     syncedAt?: string;
 *     gamelogWatermark?: string;
 *     webSyncIntervalSeconds?: number;
 *     onlineFriendsTruncated?: boolean;
 *     onlineFriends?: Array<Record<string, any>>;
 *     recentFeeds?: Array<Record<string, any>>;
 *     friendLogInserted?: number;
 *     notificationsV1?: Array<Record<string, any>>;
 *     notificationsV2?: Array<Record<string, any>>;
 * }} data
 */
export function applyCloudRssSnapshot(data, storeOverrides = null) {
    if (!data || typeof data !== 'object') return;
    const startup = data.status === 'ready' && data.viewer?.id;
    if (startup && data.viewer.id !== (storeOverrides?.userStore ?? useUserStore()).currentUser?.id) return;
    const prevSyncedAt = lastRssSyncedAt;
    if (data.webSyncIntervalSeconds !== undefined) {
        cloudState.webSyncIntervalSeconds = clampWebSyncIntervalSeconds(data.webSyncIntervalSeconds);
    }
    if (typeof data.syncedAt === 'string' && data.syncedAt) {
        lastRssSyncedAt = data.syncedAt;
    }
    if (startup && lastRssPollAttemptAt === 0 && typeof data.syncedAt === 'string' && data.syncedAt) {
        const syncedMs = Date.parse(data.syncedAt);
        if (Number.isFinite(syncedMs)) {
            const now = Date.now();
            const intervalMs = getCloudRssIntervalMs();
            const targetAt = syncedMs + intervalMs + 15_000;
            lastScheduleAnchorAt = now;
            nextRssPollDueAt = Math.min(Math.max(targetAt, now + 15_000), now + intervalMs);
        }
    }

    // Track companion-uploaded GameLog watermark independently of friend RSS `changed` so open Web
    // GameLog tabs automatically pick up new room joins & player joins/leaves without manual reload.
    // Distinguish uninitialized (`null`) from an initially empty database (`""`) so the very first 0 -> N
    // upload refreshes immediately, while degraded empty responses never clobber an established watermark.
    const hasGameLogWatermarkField = typeof data.gamelogWatermark === 'string';
    const nextGameLogWatermark = hasGameLogWatermarkField ? data.gamelogWatermark.trim() : '';
    let gameLogAdvanced = false;
    if (hasGameLogWatermarkField) {
        if (lastGameLogWatermark !== null && nextGameLogWatermark && nextGameLogWatermark !== lastGameLogWatermark) {
            gameLogAdvanced = true;
        }
        if (lastGameLogWatermark === null || nextGameLogWatermark) {
            lastGameLogWatermark = nextGameLogWatermark;
        }
    }
    if (gameLogAdvanced) {
        try {
            const gameLogStore = storeOverrides?.gameLogStore ?? useGameLogStore();
            if (typeof gameLogStore?.refreshActiveGameLogView === 'function') {
                void Promise.resolve(gameLogStore.refreshActiveGameLogView({ forceDateRefresh: true })).catch(() => {});
            }
        } catch {
            // Ignore when Pinia is inactive in isolated unit tests
        }
    }

    if (!data.changed) {
        return;
    }

    const friendStore = storeOverrides?.friendStore ?? useFriendStore();
    const userStore = storeOverrides?.userStore ?? useUserStore();
    const feedStore = storeOverrides?.feedStore ?? useFeedStore();
    const notificationStore = storeOverrides?.notificationStore ?? useNotificationStore();
    const applyUserFn = storeOverrides?.applyUser ?? applyUser;

    const onlineFriends = Array.isArray(data.onlineFriends) ? data.onlineFriends : [];
    // Only collapse simultaneous sessions within this snapshot, so the next one can downgrade.
    const byId = new Map();
    const rank = { offline: 0, active: 1, online: 2 };
    for (const raw of onlineFriends) {
        if (!raw || typeof raw !== 'object' || !raw.id) continue;
        const state =
            raw.platform === 'web'
                ? 'active'
                : raw.platform !== 'offline' && (raw.platform || (raw.location && raw.location !== 'offline'))
                  ? 'online'
                  : 'offline';
        const prev = byId.get(raw.id);
        if (!prev || rank[state] > rank[prev.state]) byId.set(raw.id, { raw, state });
    }

    const runBatch =
        typeof friendStore.runInSortedFriendsBatch === 'function'
            ? (fn) => friendStore.runInSortedFriendsBatch(fn)
            : (fn) => fn();

    // Suppress client-side Feed DB writes while applying server-authoritative RSS friend snapshots
    // (backgroundFeedSync already persisted Online/Offline/GPS/Status/Bio rows to DB_FEED).
    setSuppressCloudFeedWrites(true);
    try {
        runBatch(() => {
            if (data.onlineUnchanged) return;
            const roster = startup ? data.friends : data.roster;
            const avatars = new Map();
            if (Array.isArray(roster)) {
                const viewer = userStore.currentUser;
                cloudState.startupViewerId = viewer.id;
                const members = new Set(byId.keys());
                for (const row of roster) {
                    members.add(row.user_id);
                    if (row.avatar_url) avatars.set(row.user_id, row.avatar_url);
                    const friendNumber = Number(row.friend_number) || 0;
                    friendStore.state.friendNumber = Math.max(friendStore.state.friendNumber, friendNumber);
                    friendStore.friendLog.set(row.user_id, {
                        userId: row.user_id,
                        displayName: row.display_name,
                        trustLevel: row.trust_level,
                        friendNumber
                    });
                }
                members.delete(viewer.id);
                // Roster membership is complete even when the independent presence page is cut short.
                for (const id of friendStore.friends.keys()) {
                    if (members.has(id)) continue;
                    friendStore.deleteFriend(id);
                    friendStore.friendLog.delete(id);
                    clearCloudFriendPresenceTime(id);
                    removeFriendSearchIndex(id);
                }
                viewer.friends = [...members];
                for (const id of members) {
                    const state = byId.get(id)?.state ?? 'offline';
                    const existing = friendStore.friends.get(id);
                    if (!existing) friendStore.addFriend(id, state);
                    if (byId.has(id) || (existing && existing.state !== 'offline')) continue;
                    const avatar = avatars.get(id);
                    if (!existing?.ref) {
                        applyUserFn({
                            id, displayName: friendStore.friendLog.get(id)?.displayName || '',
                            ...(avatar ? { currentAvatarImageUrl: avatar } : {}),
                            isFriend: true, state: 'offline', location: 'offline'
                        });
                    } else if (avatar && existing.ref.currentAvatarImageUrl !== avatar) {
                        applyUserFn({ id, currentAvatarImageUrl: avatar });
                    }
                }
            }
            if (cloudState.startupViewerId) {
                const viewer = userStore.currentUser;
                viewer.onlineFriends = [];
                viewer.activeFriends = [];
                viewer.offlineFriends = [];
                for (const id of viewer.friends) {
                    const previous = data.onlineFriendsTruncated ? friendStore.friends.get(id)?.state : null;
                    const state = byId.get(id)?.state ?? previous ?? 'offline';
                    viewer[`${state}Friends`].push(id);
                }
            }
            for (const { raw, state } of byId.values()) {
                if (state === 'online') {
                    const onlineAt = Number(raw.$online_for);
                    const locationAt = Number(raw.$location_at);
                    if ((Number.isFinite(onlineAt) && onlineAt > 0) || (Number.isFinite(locationAt) && locationAt > 0)) {
                        setCloudFriendPresenceTime(raw.id, { onlineAt, locationAt });
                    }
                } else {
                    clearCloudFriendPresenceTime(raw.id);
                }
                applyUserFn(
                    /** @type {any} */ ({
                        ...raw,
                        isFriend: raw.isFriend ?? true,
                        state
                    })
                );
            }

            // Transition friends that disappeared from the latest online snapshot cleanly to offline
            // only when the server returned a complete (non-truncated) online friend list.
            if (!data.onlineFriendsTruncated) {
                for (const [friendId, ctx] of friendStore.friends.entries()) {
                    if (friendId === userStore.currentUser?.id) continue;
                    if (!byId.has(friendId) && ctx.state !== 'offline') {
                        clearCloudFriendPresenceTime(friendId);
                        const avatar = avatars.get(friendId);
                        applyUserFn(
                            /** @type {any} */ ({
                                id: friendId,
                                ...(avatar ? { currentAvatarImageUrl: avatar } : {}),
                                state: 'offline',
                                platform: '',
                                location: 'offline',
                                worldId: 'offline',
                                instanceId: 'offline',
                                travelingToLocation: 'offline',
                                travelingToWorld: 'offline',
                                travelingToInstance: 'offline'
                            })
                        );
                    }
                }
            }
        });
    } finally {
        setSuppressCloudFeedWrites(false);
    }
    onlineRevision = data.onlineRevision || '';

    if (Array.isArray(data.recentFeeds) && data.recentFeeds.length > 0) {
        // Keep in-memory bootstrapCache.userProfiles aligned with Cron-persisted Bio updates
        // so opening a friend profile does not emit a duplicate Bio Feed entry or duplicate toast.
        const latestBioByUser = new Map();
        for (const item of data.recentFeeds) {
            if (!item || item.type !== 'Bio' || !item.userId) continue;
            const prev = latestBioByUser.get(item.userId);
            const curAt = String(item.created_at || '');
            if (!prev || curAt >= String(prev.created_at || '')) {
                latestBioByUser.set(item.userId, item);
            }
        }
        for (const [uid, item] of latestBioByUser.entries()) {
            const existing = bootstrapCache.userProfiles.get(uid);
            const curAt = String(item.created_at || '');
            if (!existing || !existing.updatedAt || !curAt || curAt >= String(existing.updatedAt)) {
                bootstrapCache.userProfiles.set(uid, {
                    userId: uid,
                    bio: typeof item.bio === 'string' ? item.bio : '',
                    bioLinks: Array.isArray(item.bioLinks) ? item.bioLinks : [],
                    updatedAt: curAt || existing?.updatedAt || ''
                });
            }
        }
        const keepCurrentFeedView = Boolean(
            feedStore.feedTable?.historyExpanded || feedStore.feedTable?.dateFrom || feedStore.feedTable?.dateTo
        );
        if (keepCurrentFeedView && typeof feedStore.mergeRecentFeeds === 'function') {
            feedStore.mergeRecentFeeds(data.recentFeeds);
        } else {
            feedStore.feedTableLookup();
        }
    }
    if (Number(data.friendLogInserted || 0) > 0) {
        const keepCurrentFriendLogView = Boolean(
            friendStore.friendLogTable?.historyExpanded ||
                friendStore.friendLogTable?.dateFrom ||
                friendStore.friendLogTable?.dateTo
        );
        if (keepCurrentFriendLogView && typeof friendStore.refreshRecentFriendLogHistory === 'function') {
            friendStore.refreshRecentFriendLogHistory();
        } else if (typeof friendStore.initFriendLogHistoryTable === 'function') {
            friendStore.initFriendLogHistoryTable();
        }
        // Reconcile only explicit recent Unfriend events recorded by server Cron so newly added local friends
        // (in the 8s debounce window or uncached users) are never mistakenly pruned.
        if (!storeOverrides && !data.roster && watchState.isFriendsLoaded && friendStore.friends?.size > 0) {
            const reconcileEpoch = rssSyncEpoch;
            const snapshotSyncedAt = typeof data.syncedAt === 'string' ? data.syncedAt : '';
            const snapshotSyncedMs = snapshotSyncedAt ? Date.parse(snapshotSyncedAt) : NaN;
            cloudFetch('/api/friend-log/history?limit=30')
                .then((rows) => {
                    if (
                        reconcileEpoch !== rssSyncEpoch ||
                        !watchState.isLoggedIn ||
                        !cloudState.authenticated ||
                        !Array.isArray(rows) ||
                        rows.length === 0
                    ) {
                        return;
                    }
                    const selfId = userStore.currentUser?.id;
                    // Rows are ordered created_at DESC; inspect only the latest membership event per userId.
                    const latestMembershipByUser = new Map();
                    for (const row of rows) {
                        const type = row?.type;
                        if (type !== 'Unfriend' && type !== 'Friend') continue;
                        const uid = row?.user_id || row?.userId || '';
                        if (!uid || uid === selfId || latestMembershipByUser.has(uid)) continue;
                        latestMembershipByUser.set(uid, {
                            type,
                            createdAt: String(row?.created_at || '')
                        });
                    }
                    const toRemove = [];
                    for (const [uid, info] of latestMembershipByUser.entries()) {
                        if (info.type !== 'Unfriend' || !friendStore.friends.has(uid)) continue;
                        if (prevSyncedAt) {
                            if (!info.createdAt || info.createdAt <= prevSyncedAt) continue;
                        } else if (Number.isFinite(snapshotSyncedMs)) {
                            const evMs = Date.parse(info.createdAt);
                            if (!Number.isFinite(evMs) || Math.abs(snapshotSyncedMs - evMs) > 10_000) continue;
                        } else {
                            continue;
                        }
                        toRemove.push(uid);
                    }
                    if (toRemove.length === 0) return;
                    for (const uid of toRemove) {
                        if (typeof friendStore.deleteFriend === 'function') {
                            friendStore.deleteFriend(uid);
                        } else {
                            friendStore.friends.delete(uid);
                        }
                        friendStore.friendLog?.delete(uid);
                        removeFriendSearchIndex(uid);
                    }
                    if (typeof friendStore.updateOnlineFriendCounter === 'function') {
                        friendStore.updateOnlineFriendCounter();
                    }
                })
                .catch(() => {});
        }
    }

    const parseObj = (val, fallback) => {
        if (val && typeof val === 'object') return val;
        if (typeof val !== 'string' || !val) return fallback;
        try {
            const parsed = JSON.parse(val);
            return parsed && typeof parsed === 'object' ? parsed : fallback;
        } catch {
            return fallback;
        }
    };

    const normalizeV1 = (r, prev) => {
        const out = {
            id: r.id || '',
            created_at: r.created_at || '',
            type: r.type || '',
            senderUserId: r.senderUserId ?? r.sender_user_id ?? '',
            senderUsername: r.senderUsername ?? r.sender_username ?? '',
            receiverUserId: r.receiverUserId ?? r.receiver_user_id ?? '',
            message: r.message || '',
            details:
                r.details && typeof r.details === 'object'
                    ? r.details
                    : {
                          worldId: r.world_id || '',
                          worldName: r.world_name || '',
                          imageUrl: r.image_url || '',
                          inviteMessage: r.invite_message || '',
                          requestMessage: r.request_message || '',
                          responseMessage: r.response_message || ''
                      },
            $isExpired: Boolean(r.$isExpired ?? r.expired)
        };
        // Preserve upstream v1 semantics: only set `seen` when explicitly boolean on incoming or previous record,
        // avoiding forced `seen: false` that breaks Recent/Notification view filtering.
        if (typeof r.seen === 'boolean') {
            out.seen = r.seen;
        } else if (prev && typeof prev.seen === 'boolean') {
            out.seen = prev.seen;
        }
        return out;
    };

    const normalizeV2 = (r) => {
        const createdAt = r.createdAt ?? r.created_at ?? '';
        const parsedResponses = parseObj(r.responses, []);
        const item = {
            id: r.id || '',
            createdAt,
            created_at: createdAt,
            updatedAt: r.updatedAt ?? r.updated_at ?? '',
            expiresAt: r.expiresAt ?? r.expires_at ?? '',
            type: r.type || '',
            link: r.link || '',
            linkText: r.linkText ?? r.link_text ?? '',
            message: r.message || '',
            title: r.title || '',
            imageUrl: r.imageUrl ?? r.image_url ?? '',
            seen: Boolean(r.seen),
            senderUserId: r.senderUserId ?? r.sender_user_id ?? '',
            senderUsername: r.senderUsername ?? r.sender_username ?? '',
            data: parseObj(r.data, {}),
            responses: Array.isArray(parsedResponses) ? parsedResponses : [],
            details: parseObj(r.details, {}),
            version: 2
        };
        if (item.type === 'boop' && item.title && item.details?.emojiId) {
            applyBoopLegacyHandling(item, AppDebug.endpointDomain);
        }
        return item;
    };

    const n1 = Array.isArray(data.notificationsV1) ? data.notificationsV1 : [];
    const n2 = Array.isArray(data.notificationsV2) ? data.notificationsV2 : [];
    if (n1.length > 0 || n2.length > 0) {
        const byId = new Map();
        const existing = Array.isArray(notificationStore.notificationTable.data)
            ? notificationStore.notificationTable.data
            : [];
        for (const row of existing) {
            if (row?.id) byId.set(row.id, row);
        }
        const unseenList = Array.isArray(notificationStore.unseenNotifications)
            ? [...notificationStore.unseenNotifications]
            : [];
        const unseenSet = new Set(unseenList);
        const nowMs = Date.now();

        for (const row of n1) {
            if (!row?.id) continue;
            const prev = byId.get(row.id);
            const norm = normalizeV1(row, prev);
            if (prev?.seen === true && norm.seen !== true) {
                norm.seen = true;
            }
            if (prev?.$isExpired === true) {
                norm.$isExpired = true;
            }
            byId.set(row.id, norm);
            if (!prev && !norm.$isExpired && norm.seen !== true && !unseenSet.has(norm.id)) {
                unseenSet.add(norm.id);
                unseenList.push(norm.id);
            }
        }
        for (const row of n2) {
            if (!row?.id) continue;
            const prev = byId.get(row.id);
            const norm = normalizeV2(row);
            if (prev?.seen && !norm.seen && prev.updatedAt === norm.updatedAt) {
                norm.seen = true;
            }
            if (prev?.expiresAt && prev.updatedAt === norm.updatedAt) {
                const prevExpMs = Date.parse(prev.expiresAt);
                const normExpMs = norm.expiresAt ? Date.parse(norm.expiresAt) : Infinity;
                if (Number.isFinite(prevExpMs) && (!Number.isFinite(normExpMs) || prevExpMs < normExpMs)) {
                    norm.expiresAt = prev.expiresAt;
                }
            }
            byId.set(row.id, norm);
            const expMs = norm.expiresAt ? Date.parse(norm.expiresAt) : NaN;
            const isExpired = Number.isFinite(expMs) && expMs <= nowMs;
            const isNewOrUpdated = !prev || prev.updatedAt !== norm.updatedAt;
            if (isNewOrUpdated && !norm.seen && !isExpired && !unseenSet.has(norm.id)) {
                unseenSet.add(norm.id);
                unseenList.push(norm.id);
            }
        }
        const merged = Array.from(byId.values());
        merged.sort(
            (a, b) => Date.parse(b.created_at || b.createdAt || '') - Date.parse(a.created_at || a.createdAt || '')
        );
        notificationStore.notificationTable.data = merged;
        const unseen = notificationStore.unseenNotifications;
        unseen.splice(0, unseen.length, ...unseenList);
    }
}

/**
 * Fetches the latest RSS-style aggregated snapshot from the Worker's dedicated DB_CACHE
 * (or triggers an on-demand Worker aggregation when `forceSync` is true).
 *
 * @param {{ forceSync?: boolean }} [options]
 * @returns {Promise<any>}
 */
export async function pollCloudRssFeed(options = {}) {
    const forceSync = Boolean(options.forceSync);
    if (!watchState.isLoggedIn || !cloudState.authenticated) {
        return null;
    }
    if (inFlightRssPoll) {
        if (!forceSync || inFlightIsForce) {
            return inFlightRssPoll;
        }
        // Wait for an in-flight passive /api/rss/feed read to finish, then execute the requested forceSync.
        await inFlightRssPoll.catch(() => null);
        if (!watchState.isLoggedIn || !cloudState.authenticated) {
            return null;
        }
        if (inFlightRssPoll) {
            return inFlightRssPoll;
        }
    }
    const now = Date.now();
    const minWaitMs = Math.max(60, clampWebSyncIntervalSeconds(cloudState.webSyncIntervalSeconds)) * 1000 - 5_000;
    if (!forceSync && lastRssPollAttemptAt > 0) {
        if (now - lastRssPollAttemptAt < minWaitMs) {
            return null;
        }
    }
    const epochAtStart = rssSyncEpoch;
    const startupViewerId = cloudState.startupViewerId;
    inFlightIsForce = forceSync;

    let query = lastRssSyncedAt ? `?since=${encodeURIComponent(lastRssSyncedAt)}` : '';
    if (startupViewerId) {
        query += `${query ? '&' : '?'}viewer=${encodeURIComponent(startupViewerId)}`;
        if (onlineRevision) query += `&onlineRevision=${encodeURIComponent(onlineRevision)}`;
    }
    const currentTask = (async () => {
        try {
            const fetchSnapshot = async (force) => {
                if (cloudState.desktop.active) {
                    try {
                        return await fetchDesktopRssJsSnapshot({
                            since: lastRssSyncedAt,
                            forceSync: force
                        });
                    } catch (rssJsErr) {
                        if (Number(rssJsErr?.status) !== 404) {
                            throw rssJsErr;
                        }
                        // Graceful fallback if connected to an older Worker without `/api/desktop/rss/*.js`
                        return force
                            ? await cloudFetch(`/api/rss/sync${query}`, { method: 'POST' })
                            : await cloudFetch(`/api/rss/feed${query}`);
                    }
                }
                return force
                    ? await cloudFetch(`/api/rss/sync${query}`, { method: 'POST' })
                    : await cloudFetch(`/api/rss/feed${query}`);
            };

            let data = await fetchSnapshot(forceSync);
            // Re-check auth & logout epoch BEFORE stamping lastRssPollAttemptAt or mutating Pinia stores
            // so a stale pre-logout response cannot suppress passive RSS polling for the next 5-minute window.
            if (epochAtStart !== rssSyncEpoch || !watchState.isLoggedIn || !cloudState.authenticated) {
                return null;
            }
            if (startupViewerId && data?.hasVrcSession === false) {
                await runLogoutFlow({ silent: true, clearCookies: false, clearLastUser: false });
                return null;
            }
            // If passive /api/rss/feed reports that the server's Cron snapshot is overdue/missing,
            // self-heal once via POST /api/rss/sync so open Web tabs never stall until manual refresh.
            if (
                !forceSync &&
                !data?.changed &&
                data?.stale === true &&
                data?.hasVrcSession !== false &&
                cloudState.cloudFallbackAllowed !== false &&
                Date.now() - lastStaleFallbackSyncAt >= minWaitMs
            ) {
                lastStaleFallbackSyncAt = Date.now();
                try {
                    const refreshed = await fetchSnapshot(true);
                    if (epochAtStart !== rssSyncEpoch || !watchState.isLoggedIn || !cloudState.authenticated) {
                        return null;
                    }
                    if (startupViewerId && refreshed?.hasVrcSession === false) {
                        await runLogoutFlow({ silent: true, clearCookies: false, clearLastUser: false });
                        return null;
                    }
                    if (refreshed) {
                        data = refreshed;
                    }
                } catch (syncErr) {
                    console.warn('[cloud] Stale RSS fallback sync failed:', syncErr);
                }
            }
            const finishedAt = Date.now();
            lastRssPollAttemptAt = finishedAt;
            applyCloudRssSnapshot(data);
            lastScheduleAnchorAt = finishedAt;
            nextRssPollDueAt = finishedAt + getCloudRssIntervalMs();
            return data;
        } catch (err) {
            // Apply a brief 15s backoff on transient network/server errors instead of suppressing sync for a full 5-minute cycle.
            if (epochAtStart === rssSyncEpoch) {
                const failedAt = Date.now();
                lastRssPollAttemptAt = failedAt - Math.max(0, minWaitMs - 15_000);
                lastScheduleAnchorAt = failedAt;
                nextRssPollDueAt = failedAt + 15_000;
            }
            throw err;
        }
    })();
    /** @type {Promise<any> | null} */
    let wrappedTask = null;
    wrappedTask = currentTask.finally(() => {
        if (inFlightRssPoll === wrappedTask) {
            inFlightRssPoll = null;
            inFlightIsForce = false;
        }
    });
    inFlightRssPoll = wrappedTask;
    return wrappedTask;
}
