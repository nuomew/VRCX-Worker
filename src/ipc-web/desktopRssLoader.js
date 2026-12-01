import { applyCloudPresenceUpdate, cloudState } from './cloudState.js';

const RSS_JS_MARKER = '})(';
const CHUNK_RETRY_DELAY_MS = 250;

/**
 * Safely parses a standard executable VRCX Cloud RSS `.js` file (`manifest.js` or `chunk/*.js`)
 * without using `eval()` or `Function()`.
 *
 * @template [T=Record<string, any>]
 * @param {string} jsText
 * @returns {{ slot: string; data: T }}
 */
export function parseDesktopRssJsText(jsText) {
    if (typeof jsText !== 'string' || !jsText) {
        throw new Error('Empty RSS JS payload');
    }
    const markerIdx = jsText.indexOf(RSS_JS_MARKER);
    if (markerIdx < 0) {
        throw new Error('Unrecognized RSS JS wrapper format');
    }
    const rawArgs = jsText.slice(markerIdx + RSS_JS_MARKER.length).trim().replace(/\);\s*$/, '');
    const parsed = JSON.parse(`[${rawArgs}]`);
    if (!Array.isArray(parsed) || parsed.length < 2 || typeof parsed[0] !== 'string') {
        throw new Error('Malformed RSS JS payload arguments');
    }
    return {
        slot: parsed[0],
        data: /** @type {T} */ (parsed[1])
    };
}

/**
 * Fetches one `.js` RSS endpoint with 1 short automatic retry on transient 502/503/504 spikes.
 *
 * @param {string} url
 * @param {RequestInit} [init]
 * @param {typeof fetch} [fetchImpl]
 * @returns {Promise<{ slot: string; data: any; bytes: number }>}
 */
async function fetchRssJsEndpointWithRetry(url, init = {}, fetchImpl = fetch) {
    const runOnce = async () => {
        const res = await fetchImpl(url, {
            credentials: 'include',
            cache: 'no-store',
            redirect: 'manual',
            ...init
        });
        if (res.status === 401) {
            const err = new Error('Cloud authentication required');
            // @ts-ignore attach status for callers
            err.status = 401;
            throw err;
        }
        if (res.status === 404) {
            const err = new Error(`RSS JS endpoint not found: ${url}`);
            // @ts-ignore attach status for graceful fallback
            err.status = 404;
            throw err;
        }
        const text = await res.text();
        if (!res.ok) {
            const err = new Error(`RSS JS request failed (${res.status})`);
            // @ts-ignore attach status
            err.status = res.status;
            throw err;
        }
        const parsed = parseDesktopRssJsText(text);
        return { ...parsed, bytes: text.length };
    };

    try {
        return await runOnce();
    } catch (err) {
        const status = Number(err?.status ?? 0);
        const isTransient = status === 502 || status === 503 || status === 504 || status === 0;
        if (!isTransient || status === 401 || status === 404) {
            throw err;
        }
        await new Promise((resolve) => setTimeout(resolve, CHUNK_RETRY_DELAY_MS));
        return runOnce();
    }
}

/**
 * Normalizes a presence payload from `manifest.inline.presence` or `presence-0.js`
 * and applies it directly to `cloudState`.
 *
 * @param {Record<string, any> | null | undefined} presence
 */
function applyDesktopPresenceChunk(presence) {
    if (!presence || typeof presence !== 'object') return;
    /** @type {Record<string, { state: Record<string, any>; updatedAt: string }>} */
    const deviceStates = {};
    if (presence.deviceStates && typeof presence.deviceStates === 'object') {
        const nowIso = new Date().toISOString();
        for (const [devId, st] of Object.entries(presence.deviceStates)) {
            if (!devId || !st || typeof st !== 'object') continue;
            deviceStates[devId] = {
                state: /** @type {Record<string, any>} */ (st),
                updatedAt:
                    typeof st.stateSyncedAt === 'string' && st.stateSyncedAt ? st.stateSyncedAt : nowIso
            };
        }
    }
    applyCloudPresenceUpdate({
        httpAgentsOnline: Array.isArray(presence.agentsOnline) ? presence.agentsOnline : undefined,
        deviceLastSeen:
            presence.deviceLastSeen && typeof presence.deviceLastSeen === 'object'
                ? presence.deviceLastSeen
                : undefined,
        deviceStates,
        syncIntervalSeconds: presence.syncIntervalSeconds,
        webSyncIntervalSeconds: presence.webSyncIntervalSeconds,
        totalUptimeSeconds: presence.statsCounters?.cloud_total_uptime_seconds
    });
}

/**
 * Pulls cloud data for the Desktop edition via strictly sub-10ms RSS `.js` files:
 * - Small payloads arrive in a single `manifest.js` request (`singleShot: true`).
 * - Large payloads automatically split into bounded `chunk/*.js` requests fetched with small concurrency (<=2).
 *
 * @param {{
 *     since?: string;
 *     forceSync?: boolean;
 *     maxConcurrency?: number;
 *     fetchImpl?: typeof fetch;
 * }} [options]
 * @returns {Promise<Record<string, any>>}
 */
export async function fetchDesktopRssJsSnapshot(options = {}) {
    const since = typeof options.since === 'string' ? options.since.trim() : '';
    const forceSync = Boolean(options.forceSync);
    const maxConcurrency = Math.min(Math.max(Number(options.maxConcurrency) || 2, 1), 3);
    const fetchImpl = options.fetchImpl ?? fetch;

    const query = since ? `?since=${encodeURIComponent(since)}` : '';
    const manifestUrl = forceSync ? `/api/desktop/rss/sync.js${query}` : `/api/desktop/rss/manifest.js${query}`;
    const manifestRes = await fetchRssJsEndpointWithRetry(
        manifestUrl,
        { method: forceSync ? 'POST' : 'GET' },
        fetchImpl
    );
    const manifest = manifestRes.data || {};

    if (!manifest.changed) {
        cloudState.desktop.lastRssChunksFetched = 0;
        if (manifest.syncedAt) {
            cloudState.desktop.lastRssSyncedAt = manifest.syncedAt;
        }
        return {
            changed: false,
            syncedAt: manifest.syncedAt || since,
            ...(typeof manifest.gamelogWatermark === 'string'
                ? { gamelogWatermark: manifest.gamelogWatermark }
                : {}),
            webSyncIntervalSeconds: manifest.webSyncIntervalSeconds,
            hasVrcSession: Boolean(manifest.hasVrcSession),
            onlineCount: Number(manifest.onlineCount || 0),
            feedInserted: Number(manifest.feedInserted || 0),
            notificationsInserted: Number(manifest.notificationsInserted || 0),
            bioChecked: Number(manifest.bioChecked || 0),
            friendLogInserted: Number(manifest.friendLogInserted || 0),
            onlineFriendsTruncated: Boolean(manifest.onlineFriendsTruncated),
            onlineFriends: [],
            recentFeeds: [],
            notificationsV1: [],
            notificationsV2: []
        };
    }

    // Fast path: 1 request pulled everything under the <10ms inline ceiling.
    if (manifest.singleShot && manifest.inline) {
        applyDesktopPresenceChunk(manifest.inline.presence);
        cloudState.desktop.lastRssChunksFetched = 1;
        if (manifest.syncedAt) {
            cloudState.desktop.lastRssSyncedAt = manifest.syncedAt;
        }
        return {
            changed: true,
            syncedAt: manifest.syncedAt || '',
            ...(typeof manifest.gamelogWatermark === 'string'
                ? { gamelogWatermark: manifest.gamelogWatermark }
                : {}),
            webSyncIntervalSeconds: manifest.webSyncIntervalSeconds,
            hasVrcSession: Boolean(manifest.hasVrcSession),
            onlineCount: Number(manifest.onlineCount || 0),
            feedInserted: Number(manifest.feedInserted || 0),
            notificationsInserted: Number(manifest.notificationsInserted || 0),
            bioChecked: Number(manifest.bioChecked || 0),
            friendLogInserted: Number(manifest.friendLogInserted || 0),
            onlineFriendsTruncated: Boolean(manifest.onlineFriendsTruncated),
            onlineFriends: Array.isArray(manifest.inline.onlineFriends) ? manifest.inline.onlineFriends : [],
            recentFeeds: Array.isArray(manifest.inline.recentFeeds) ? manifest.inline.recentFeeds : [],
            notificationsV1: Array.isArray(manifest.inline.notificationsV1) ? manifest.inline.notificationsV1 : [],
            notificationsV2: Array.isArray(manifest.inline.notificationsV2) ? manifest.inline.notificationsV2 : []
        };
    }

    // Multi-chunk path: fetch each bounded `.js` chunk with small concurrency so every Worker request stays <10ms.
    const descriptors = Array.isArray(manifest.chunks) ? manifest.chunks : [];
    /** @type {Array<{ kind: string; index: number; data: any }>} */
    const loadedChunks = [];
    let cursor = 0;

    const workerLoop = async () => {
        while (cursor < descriptors.length) {
            const idx = cursor++;
            const desc = descriptors[idx];
            if (!desc?.url) continue;
            const res = await fetchRssJsEndpointWithRetry(desc.url, { method: 'GET' }, fetchImpl);
            loadedChunks.push({
                kind: String(desc.kind || res.data?.kind || ''),
                index: Number(desc.index ?? res.data?.index ?? idx),
                data: res.data || {}
            });
        }
    };

    const workerCount = Math.min(maxConcurrency, Math.max(1, descriptors.length));
    await Promise.all(Array.from({ length: workerCount }, () => workerLoop()));

    // Reassemble friend chunks strictly in index order.
    const friendChunks = loadedChunks
        .filter((c) => c.kind === 'friends')
        .sort((a, b) => a.index - b.index);
    const onlineFriends = [];
    for (const chunk of friendChunks) {
        if (Array.isArray(chunk.data.items)) {
            onlineFriends.push(...chunk.data.items);
        }
    }

    const recentFeeds = [];
    for (const chunk of loadedChunks.filter((c) => c.kind === 'feeds').sort((a, b) => a.index - b.index)) {
        if (Array.isArray(chunk.data.items)) {
            recentFeeds.push(...chunk.data.items);
        }
    }

    let notificationsV1 = [];
    let notificationsV2 = [];
    for (const chunk of loadedChunks.filter((c) => c.kind === 'notifications')) {
        if (Array.isArray(chunk.data.notificationsV1)) notificationsV1 = chunk.data.notificationsV1;
        if (Array.isArray(chunk.data.notificationsV2)) notificationsV2 = chunk.data.notificationsV2;
    }

    for (const chunk of loadedChunks.filter((c) => c.kind === 'presence')) {
        applyDesktopPresenceChunk(chunk.data);
    }

    cloudState.desktop.lastRssChunksFetched = descriptors.length + 1;
    if (manifest.syncedAt) {
        cloudState.desktop.lastRssSyncedAt = manifest.syncedAt;
    }

    return {
        changed: true,
        syncedAt: manifest.syncedAt || '',
        ...(typeof manifest.gamelogWatermark === 'string'
            ? { gamelogWatermark: manifest.gamelogWatermark }
            : {}),
        webSyncIntervalSeconds: manifest.webSyncIntervalSeconds,
        hasVrcSession: Boolean(manifest.hasVrcSession),
        onlineCount: Number(manifest.onlineCount || onlineFriends.length),
        feedInserted: Number(manifest.feedInserted || 0),
        notificationsInserted: Number(manifest.notificationsInserted || 0),
        bioChecked: Number(manifest.bioChecked || 0),
        friendLogInserted: Number(manifest.friendLogInserted || 0),
        onlineFriendsTruncated: Boolean(manifest.onlineFriendsTruncated),
        onlineFriends,
        recentFeeds,
        notificationsV1,
        notificationsV2
    };
}
