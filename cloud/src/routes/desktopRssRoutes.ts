import {
    decodeCoreChunkRows,
    decodeFeedChunkRows
} from '../db/compactArchive';
import type { Env } from '../env';
import {
    getAgentOnlineWindowMs,
    parseCloudSyncIntervalSeconds,
    parseWebSyncIntervalSeconds,
    resolveRecentHttpAgents
} from './coreData';
import {
    readRssSnapshot,
    readRssSnapshotMeta,
    type RssSnapshotPayload
} from '../cache/vrcCache';
import {
    readGameLogWatermark,
    runBackgroundFeedSync
} from '../sync/backgroundFeedSync';
import { withStorageDegradedHeader } from '../db/storageResilience';

// Strict Cloudflare Workers Free 10ms CPU & payload guardrails for Desktop RSS JS streaming.
export const DESKTOP_RSS_INLINE_MAX_BYTES = 24 * 1024;
export const DESKTOP_RSS_CHUNK_MAX_BYTES = 28 * 1024;
export const DESKTOP_RSS_FRIENDS_PER_CHUNK = 35;
export const DESKTOP_RSS_FEEDS_PER_CHUNK = 30;
export const DESKTOP_RSS_NOTIFS_PER_CHUNK = 25;

const utf8Encoder = new TextEncoder();

export interface DesktopRssChunkDescriptor {
    key: string;
    kind: 'friends' | 'feeds' | 'notifications' | 'presence';
    url: string;
    index: number;
    itemCount: number;
    estimatedBytes: number;
}

export interface DesktopRssManifestPayload {
    format: 'vrcx-rss-js-v1';
    changed: boolean;
    singleShot: boolean;
    syncedAt: string;
    gamelogWatermark: string;
    version: string;
    webSyncIntervalSeconds: number;
    syncIntervalSeconds: number;
    hasVrcSession: boolean;
    onlineCount: number;
    feedInserted: number;
    notificationsInserted: number;
    bioChecked: number;
    friendLogInserted: number;
    onlineFriendsTruncated: boolean;
    chunkMaxBytes: number;
    chunks: DesktopRssChunkDescriptor[];
    inline?: {
        onlineFriends: Array<Record<string, unknown>>;
        recentFeeds: Array<Record<string, unknown>>;
        notificationsV1: Array<Record<string, unknown>>;
        notificationsV2: Array<Record<string, unknown>>;
        presence: DesktopRssPresencePayload;
    };
}

export interface DesktopRssPresencePayload {
    agentsOnline: string[];
    deviceLastSeen: Record<string, number>;
    deviceStates: Record<string, Record<string, unknown>>;
    statsCounters: Record<string, number>;
    syncIntervalSeconds: number;
    webSyncIntervalSeconds: number;
}

function safeJsonParse<T>(raw: string | null | undefined, fallback: T): T {
    if (!raw) return fallback;
    try {
        return JSON.parse(raw) as T;
    } catch {
        return fallback;
    }
}

/**
 * Escapes characters that could prematurely close `<script>` tags or break JS line terminators
 * when embedding JSON payloads inside executable `.js` RSS files.
 */
function safeJsJson(value: unknown): string {
    return JSON.stringify(value)
        .replace(/</g, '\\u003c')
        .replace(/\u2028/g, '\\u2028')
        .replace(/\u2029/g, '\\u2029');
}

/**
 * Serializes a manifest or chunk payload as a standard executable JavaScript RSS file
 * (`Content-Type: application/javascript; charset=utf-8`).
 * Both browser `<script>` loaders and desktop C# sync plugins consume the exact same file format.
 */
export function buildRssJsResponse(
    slotKey: string,
    payload: unknown,
    extraHeaders?: Record<string, string>
): Response {
    const jsSource =
        `/* VRCX Cloud RSS JS v1 (${slotKey}) */\n` +
        `(globalThis.__VRCX_RSS_CALLBACK__||function(k,d){globalThis.__VRCX_RSS_STORE__=globalThis.__VRCX_RSS_STORE__||{};globalThis.__VRCX_RSS_STORE__[k]=d;})(${safeJsJson(slotKey)},${safeJsJson(payload)});\n`;
    const headers = new Headers({
        'Content-Type': 'application/javascript; charset=utf-8',
        'Cache-Control': 'no-store',
        'X-Content-Type-Options': 'nosniff',
        'X-VRCX-RSS-Format': 'js-chunk-v1',
        'X-VRCX-RSS-Slot': slotKey
    });
    if (extraHeaders) {
        for (const [k, v] of Object.entries(extraHeaders)) {
            headers.set(k, v);
        }
    }
    return new Response(jsSource, { status: 200, headers });
}

async function readDesktopSyncIntervalsAndSession(
    env: Env,
    options: { includeGameLogWatermark?: boolean } = {}
): Promise<{
    webSyncIntervalSeconds: number;
    syncIntervalSeconds: number;
    hasVrcSession: boolean;
    gamelogWatermark: string;
}> {
    const includeWatermark = options.includeGameLogWatermark !== false;
    const [[cfgRow, vaultRow], gamelogWatermark] = await Promise.all([
        env.DB_CORE.batch([
            env.DB_CORE.prepare("SELECT payload_json FROM config_bundles WHERE bundle_key = 'vrcx_config' LIMIT 1"),
            env.DB_CORE.prepare(
                'SELECT 1 AS has_session FROM cloud_cookie_vault WHERE LENGTH(ciphertext_b64) > 0 LIMIT 1'
            )
        ]),
        includeWatermark ? readGameLogWatermark(env) : Promise.resolve('')
    ]);
    const cfgRaw = ((cfgRow as D1Result<{ payload_json?: string }>).results?.[0]?.payload_json) ?? '';
    const cfg = safeJsonParse<Record<string, unknown>>(cfgRaw, {});
    const hasSessionRow = (vaultRow as D1Result<{ has_session?: number }>).results?.[0];
    return {
        webSyncIntervalSeconds: parseWebSyncIntervalSeconds(cfg['cloud:webSyncIntervalSeconds']),
        syncIntervalSeconds: parseCloudSyncIntervalSeconds(cfg['cloud:syncIntervalSeconds']),
        hasVrcSession: Boolean(hasSessionRow?.has_session),
        gamelogWatermark
    };
}

/**
 * Slices an online-friends list into strict byte- & item-bounded chunks so every single
 * `/api/desktop/rss/chunk/friends-<idx>.js` request stays well under Workers Free 10ms CPU.
 */
export function partitionOnlineFriendsIntoChunks(
    friends: Array<Record<string, unknown>>,
    maxItemsPerChunk = DESKTOP_RSS_FRIENDS_PER_CHUNK,
    maxBytesPerChunk = DESKTOP_RSS_CHUNK_MAX_BYTES
): Array<{ items: Array<Record<string, unknown>>; bytes: number }> {
    const partitions: Array<{ items: Array<Record<string, unknown>>; bytes: number }> = [];
    if (!Array.isArray(friends) || friends.length === 0) {
        return partitions;
    }
    const itemCap = Math.max(1, maxItemsPerChunk);
    const byteCap = Math.max(4096, maxBytesPerChunk);

    let current: Array<Record<string, unknown>> = [];
    let currentBytes = 2; // []

    for (const friend of friends) {
        const serializedLen = utf8Encoder.encode(JSON.stringify(friend)).byteLength + 1;
        if (current.length > 0 && (current.length >= itemCap || currentBytes + serializedLen > byteCap)) {
            partitions.push({ items: current, bytes: currentBytes });
            current = [];
            currentBytes = 2;
        }
        current.push(friend);
        currentBytes += serializedLen;
    }
    if (current.length > 0) {
        partitions.push({ items: current, bytes: currentBytes });
    }
    return partitions;
}

/**
 * Reads a bounded slice of recent Feed rows (at most 1 hot batch + at most 1 compact archive chunk)
 * strictly sized to stay under 10ms CPU.
 */
async function readBoundedRecentFeeds(
    env: Env,
    options: { since?: string; before?: string; limit?: number } = {}
): Promise<{ items: Array<Record<string, unknown>>; hasMore: boolean; nextBefore: string }> {
    const limit = Math.min(Math.max(options.limit ?? DESKTOP_RSS_FEEDS_PER_CHUNK, 1), DESKTOP_RSS_FEEDS_PER_CHUNK);
    const since = (options.since ?? '').trim();
    const before = (options.before ?? '').trim();
    const perTableLimit = Math.min(limit + 1, 20);

    const whereClause = before ? 'WHERE created_at < ? ' : '';
    const buildHot = (table: string) => {
        const stmt = env.DB_FEED.prepare(
            `SELECT * FROM ${table} ${whereClause}ORDER BY created_at DESC, id DESC LIMIT ?`
        );
        return before ? stmt.bind(before, perTableLimit) : stmt.bind(perTableLimit);
    };

    const hotResults = (await env.DB_FEED.batch([
        buildHot('feed_gps'),
        buildHot('feed_online_offline'),
        buildHot('feed_status'),
        buildHot('feed_bio')
    ])) as D1Result<Record<string, unknown>>[];

    const collected: Array<Record<string, unknown>> = [];
    const [gps, onoff, status, bio] = hotResults;
    for (const r of gps?.results ?? []) {
        collected.push({
            rowId: r.id,
            created_at: r.created_at,
            type: 'GPS',
            userId: r.user_id,
            displayName: r.display_name,
            location: r.location,
            worldName: r.world_name,
            previousLocation: r.previous_location,
            time: r.time,
            groupName: r.group_name
        });
    }
    for (const r of onoff?.results ?? []) {
        collected.push({
            rowId: r.id,
            created_at: r.created_at,
            type: r.type,
            userId: r.user_id,
            displayName: r.display_name,
            location: r.location,
            worldName: r.world_name,
            time: r.time,
            groupName: r.group_name
        });
    }
    for (const r of status?.results ?? []) {
        collected.push({
            rowId: r.id,
            created_at: r.created_at,
            type: 'Status',
            userId: r.user_id,
            displayName: r.display_name,
            status: r.status,
            statusDescription: r.status_description,
            previousStatus: r.previous_status,
            previousStatusDescription: r.previous_status_description
        });
    }
    for (const r of bio?.results ?? []) {
        collected.push({
            rowId: r.id,
            created_at: r.created_at,
            type: 'Bio',
            userId: r.user_id,
            displayName: r.display_name,
            bio: r.bio,
            previousBio: r.previous_bio,
            bioLinks: safeJsonParse<string[]>(typeof r.bio_links === 'string' ? r.bio_links : null, []),
            previousBioLinks: safeJsonParse<string[]>(
                typeof r.previous_bio_links === 'string' ? r.previous_bio_links : null,
                []
            )
        });
    }

    // Only unpack at most 1 compact archive chunk if hot rows alone do not fill the page (strict <10ms CPU guard).
    if (collected.length < limit) {
        const archiveStmt = before
            ? env.DB_FEED.prepare(
                  'SELECT id, feed_kind, payload_json FROM feed_archive_chunks WHERE min_created_at < ? ORDER BY max_created_at DESC, id DESC LIMIT 1'
              ).bind(before)
            : env.DB_FEED.prepare(
                  'SELECT id, feed_kind, payload_json FROM feed_archive_chunks ORDER BY max_created_at DESC, id DESC LIMIT 1'
              );
        const archiveRes = await archiveStmt
            .all<{ id: number; feed_kind: string; payload_json: string }>()
            .catch(() => ({ results: [] as Array<{ id: number; feed_kind: string; payload_json: string }> }));
        for (const c of archiveRes.results ?? []) {
            collected.push(...decodeFeedChunkRows(c.id, c.feed_kind, c.payload_json, { negateRowIds: false }));
        }
    }

    const seen = new Set<string>();
    const deduped = collected.filter((f) => {
        const createdAt = String(f.created_at ?? '');
        if (since && createdAt <= since) return false;
        if (before && createdAt >= before) return false;
        const k = `${String(f.type ?? '')}|${createdAt}|${String(f.userId ?? '')}|${String(f.location ?? f.status ?? f.bio ?? '')}`;
        if (seen.has(k)) return false;
        seen.add(k);
        return true;
    });
    deduped.sort((a, b) => String(b.created_at ?? '').localeCompare(String(a.created_at ?? '')));

    // Enforce both row limit and byte ceiling.
    const items: Array<Record<string, unknown>> = [];
    let usedBytes = 2;
    for (const item of deduped) {
        if (items.length >= limit) break;
        const itemBytes = utf8Encoder.encode(JSON.stringify(item)).byteLength + 1;
        if (items.length > 0 && usedBytes + itemBytes > DESKTOP_RSS_CHUNK_MAX_BYTES) break;
        items.push(item);
        usedBytes += itemBytes;
    }
    const hasMore = deduped.length > items.length;
    const nextBefore = items.length > 0 ? String(items[items.length - 1]?.created_at ?? '') : '';
    return { items, hasMore, nextBefore };
}

/**
 * Reads a bounded slice of normalized v1 + v2 notifications (strict <10ms CPU guard:
 * hot tables capped to 25 each, at most 1 compact archive chunk unpacked only when needed).
 */
async function readBoundedNotifications(
    env: Env,
    limit = DESKTOP_RSS_NOTIFS_PER_CHUNK
): Promise<{
    notificationsV1: Array<Record<string, unknown>>;
    notificationsV2: Array<Record<string, unknown>>;
}> {
    const cap = Math.min(Math.max(limit, 1), DESKTOP_RSS_NOTIFS_PER_CHUNK);
    const notifResults = (await env.DB_CORE.batch([
        env.DB_CORE.prepare('SELECT * FROM notifications ORDER BY created_at DESC LIMIT ?').bind(cap),
        env.DB_CORE.prepare('SELECT * FROM notifications_v2 ORDER BY created_at DESC LIMIT ?').bind(cap)
    ])) as D1Result<Record<string, unknown>>[];

    const v1Map = new Map<string, Record<string, unknown>>();
    const v2Map = new Map<string, Record<string, unknown>>();
    for (const r of notifResults[0]?.results ?? []) {
        const id = String(r.id ?? '');
        if (id) v1Map.set(id, r);
    }
    for (const r of notifResults[1]?.results ?? []) {
        const id = String(r.id ?? '');
        if (id) v2Map.set(id, r);
    }

    if (v1Map.size < cap || v2Map.size < cap) {
        const archiveRes = await env.DB_CORE.prepare(
            "SELECT id, core_kind, payload_json FROM core_archive_chunks WHERE core_kind IN ('notif_v1', 'notif_v2') ORDER BY max_created_at DESC, id DESC LIMIT 1"
        )
            .all<{ id: number; core_kind: string; payload_json: string }>()
            .catch(() => ({ results: [] as Array<{ id: number; core_kind: string; payload_json: string }> }));
        for (const c of archiveRes.results ?? []) {
            const unpacked = decodeCoreChunkRows(c.id, c.core_kind, c.payload_json, { negateRowIds: false });
            for (const r of unpacked) {
                const id = String(r.id ?? '');
                if (!id) continue;
                if (c.core_kind === 'notif_v1' && !v1Map.has(id)) v1Map.set(id, r);
                else if (c.core_kind === 'notif_v2' && !v2Map.has(id)) v2Map.set(id, r);
            }
        }
    }

    const rawV1 = Array.from(v1Map.values())
        .sort((a, b) => String(b.created_at ?? '').localeCompare(String(a.created_at ?? '')))
        .slice(0, cap);
    const rawV2 = Array.from(v2Map.values())
        .sort((a, b) => String(b.created_at ?? '').localeCompare(String(a.created_at ?? '')))
        .slice(0, cap);

    const notificationsV1 = rawV1.map((r) => ({
        id: String(r.id ?? ''),
        created_at: String(r.created_at ?? ''),
        type: String(r.type ?? ''),
        senderUserId: String(r.sender_user_id ?? ''),
        senderUsername: String(r.sender_username ?? ''),
        receiverUserId: String(r.receiver_user_id ?? ''),
        message: String(r.message ?? ''),
        details: {
            worldId: String(r.world_id ?? ''),
            worldName: String(r.world_name ?? ''),
            imageUrl: String(r.image_url ?? ''),
            inviteMessage: String(r.invite_message ?? ''),
            requestMessage: String(r.request_message ?? ''),
            responseMessage: String(r.response_message ?? '')
        },
        $isExpired: Boolean(r.expired)
    }));

    const notificationsV2 = rawV2.map((r) => {
        const createdAt = String(r.created_at ?? '');
        const parsedResponses = safeJsonParse<unknown>(typeof r.responses === 'string' ? r.responses : null, []);
        return {
            id: String(r.id ?? ''),
            createdAt,
            created_at: createdAt,
            updatedAt: String(r.updated_at ?? ''),
            expiresAt: String(r.expires_at ?? ''),
            type: String(r.type ?? ''),
            link: String(r.link ?? ''),
            linkText: String(r.link_text ?? ''),
            message: String(r.message ?? ''),
            title: String(r.title ?? ''),
            imageUrl: String(r.image_url ?? ''),
            seen: Boolean(r.seen),
            senderUserId: String(r.sender_user_id ?? ''),
            senderUsername: String(r.sender_username ?? ''),
            data: safeJsonParse<Record<string, unknown>>(typeof r.data === 'string' ? r.data : null, {}),
            responses: Array.isArray(parsedResponses) ? parsedResponses : [],
            details: safeJsonParse<Record<string, unknown>>(typeof r.details === 'string' ? r.details : null, {}),
            version: 2
        };
    });

    return { notificationsV1, notificationsV2 };
}

async function readDesktopPresenceSummary(
    env: Env,
    syncIntervalSeconds: number,
    webSyncIntervalSeconds: number
): Promise<DesktopRssPresencePayload> {
    const [devRes, stateRes, statsRes] = (await env.DB_CORE.batch([
        env.DB_CORE.prepare('SELECT device_id, last_seen_at FROM cloud_devices ORDER BY last_seen_at DESC LIMIT 20'),
        env.DB_CORE.prepare('SELECT device_id, state_json FROM cloud_device_states LIMIT 20'),
        env.DB_CORE.prepare('SELECT counter_key, row_count FROM stats_counters LIMIT 50')
    ])) as [
        D1Result<{ device_id: string; last_seen_at: string }>,
        D1Result<{ device_id: string; state_json: string }>,
        D1Result<{ counter_key: string; row_count: number }>
    ];
    const nowMs = Date.now();
    const { httpAgentsOnline, deviceLastSeen } = resolveRecentHttpAgents(
        devRes.results ?? [],
        nowMs,
        getAgentOnlineWindowMs(syncIntervalSeconds)
    );
    const deviceStates: Record<string, Record<string, unknown>> = {};
    for (const row of stateRes.results ?? []) {
        if (!row.device_id) continue;
        const parsed = safeJsonParse<Record<string, unknown>>(row.state_json, {});
        if (parsed && typeof parsed === 'object') {
            deviceStates[row.device_id] = parsed;
        }
    }
    const statsCounters: Record<string, number> = {};
    for (const row of statsRes.results ?? []) {
        if (row.counter_key) {
            statsCounters[row.counter_key] = Number(row.row_count ?? 0) || 0;
        }
    }
    return {
        agentsOnline: httpAgentsOnline,
        deviceLastSeen,
        deviceStates,
        statsCounters,
        syncIntervalSeconds,
        webSyncIntervalSeconds
    };
}

function buildManifestVersion(snapshot: RssSnapshotPayload | null): string {
    if (!snapshot?.syncedAt) return 'empty';
    return `${snapshot.syncedAt}|${snapshot.onlineCount}|${snapshot.feedInserted}|${snapshot.notificationsInserted}|${snapshot.friendLogInserted ?? 0}`;
}

async function buildDesktopRssManifest(
    env: Env,
    options: { since?: string; forceSync?: boolean; inlineAllowed?: boolean } = {}
): Promise<{ manifest: DesktopRssManifestPayload; degradedReason?: string }> {
    const since = (options.since ?? '').trim();
    let degradedReason: string | undefined;

    if (options.forceSync) {
        const syncRes = await runBackgroundFeedSync(env, { force: true, trigger: 'manual' });
        degradedReason = syncRes.degradedReason;
    }

    const [{ webSyncIntervalSeconds, syncIntervalSeconds, hasVrcSession, gamelogWatermark }, meta] = await Promise.all([
        readDesktopSyncIntervalsAndSession(env),
        readRssSnapshotMeta(env)
    ]);

    // Ultra-fast unchanged short-circuit (<1ms CPU, zero snapshot decompression).
    if (!options.forceSync && since && meta && meta.syncedAt && meta.syncedAt <= since) {
        return {
            manifest: {
                format: 'vrcx-rss-js-v1',
                changed: false,
                singleShot: true,
                syncedAt: meta.syncedAt,
                gamelogWatermark,
                version: meta.syncedAt,
                webSyncIntervalSeconds,
                syncIntervalSeconds,
                hasVrcSession,
                onlineCount: 0,
                feedInserted: 0,
                notificationsInserted: 0,
                bioChecked: 0,
                friendLogInserted: 0,
                onlineFriendsTruncated: false,
                chunkMaxBytes: DESKTOP_RSS_CHUNK_MAX_BYTES,
                chunks: []
            },
            degradedReason
        };
    }

    const snapshot = await readRssSnapshot(env);
    if (!snapshot) {
        // Still allow presence-only fast response when no VRChat RSS snapshot exists yet.
        const presence = await readDesktopPresenceSummary(env, syncIntervalSeconds, webSyncIntervalSeconds);
        return {
            manifest: {
                format: 'vrcx-rss-js-v1',
                changed: !since,
                singleShot: true,
                syncedAt: '',
                gamelogWatermark,
                version: 'empty',
                webSyncIntervalSeconds,
                syncIntervalSeconds,
                hasVrcSession,
                onlineCount: 0,
                feedInserted: 0,
                notificationsInserted: 0,
                bioChecked: 0,
                friendLogInserted: 0,
                onlineFriendsTruncated: false,
                chunkMaxBytes: DESKTOP_RSS_CHUNK_MAX_BYTES,
                chunks: [],
                inline: {
                    onlineFriends: [],
                    recentFeeds: [],
                    notificationsV1: [],
                    notificationsV2: [],
                    presence
                }
            },
            degradedReason
        };
    }

    const version = buildManifestVersion(snapshot);
    const friendPartitions = partitionOnlineFriendsIntoChunks(snapshot.onlineFriends);
    const friendTotalBytes = friendPartitions.reduce((acc, p) => acc + p.bytes, 0);

    // Fast path: when online friends fit in a single small chunk (<= 35 friends & <= 14 KiB),
    // try one-shot inline delivery if total payload stays strictly <= DESKTOP_RSS_INLINE_MAX_BYTES (24 KiB).
    const canTrySingleShot =
        options.inlineAllowed !== false &&
        friendPartitions.length <= 1 &&
        friendTotalBytes <= 14 * 1024;

    if (canTrySingleShot) {
        const [feedsRes, notifsRes, presence] = await Promise.all([
            readBoundedRecentFeeds(env, { since, limit: 18 }),
            readBoundedNotifications(env, 15),
            readDesktopPresenceSummary(env, syncIntervalSeconds, webSyncIntervalSeconds)
        ]);
        const inlineCandidate = {
            onlineFriends: snapshot.onlineFriends,
            recentFeeds: feedsRes.items,
            notificationsV1: notifsRes.notificationsV1,
            notificationsV2: notifsRes.notificationsV2,
            presence
        };
        const inlineBytes = utf8Encoder.encode(JSON.stringify(inlineCandidate)).byteLength;
        if (inlineBytes <= DESKTOP_RSS_INLINE_MAX_BYTES && !feedsRes.hasMore) {
            return {
                manifest: {
                    format: 'vrcx-rss-js-v1',
                    changed: true,
                    singleShot: true,
                    syncedAt: snapshot.syncedAt,
                    gamelogWatermark,
                    version,
                    webSyncIntervalSeconds,
                    syncIntervalSeconds,
                    hasVrcSession,
                    onlineCount: snapshot.onlineCount,
                    feedInserted: snapshot.feedInserted,
                    notificationsInserted: snapshot.notificationsInserted,
                    bioChecked: snapshot.bioChecked,
                    friendLogInserted: Number(snapshot.friendLogInserted ?? 0),
                    onlineFriendsTruncated: Boolean(snapshot.onlineFriendsTruncated),
                    chunkMaxBytes: DESKTOP_RSS_CHUNK_MAX_BYTES,
                    chunks: [],
                    inline: inlineCandidate
                },
                degradedReason
            };
        }
    }

    // Multi-chunk path: return lightweight descriptor list so the client fetches each bounded .js chunk
    // in separate <10ms requests without ever blowing Workers Free CPU limits.
    const sinceQuery = since ? `?since=${encodeURIComponent(since)}` : '';
    const chunks: DesktopRssChunkDescriptor[] = [];
    for (let i = 0; i < friendPartitions.length; i++) {
        const part = friendPartitions[i]!;
        chunks.push({
            key: `friends-${i}`,
            kind: 'friends',
            url: `/api/desktop/rss/chunk/friends-${i}.js`,
            index: i,
            itemCount: part.items.length,
            estimatedBytes: part.bytes
        });
    }
    chunks.push({
        key: 'feeds-0',
        kind: 'feeds',
        url: `/api/desktop/rss/chunk/feeds-0.js${sinceQuery}`,
        index: 0,
        itemCount: DESKTOP_RSS_FEEDS_PER_CHUNK,
        estimatedBytes: DESKTOP_RSS_CHUNK_MAX_BYTES
    });
    chunks.push({
        key: 'notifications-0',
        kind: 'notifications',
        url: '/api/desktop/rss/chunk/notifications-0.js',
        index: 0,
        itemCount: DESKTOP_RSS_NOTIFS_PER_CHUNK * 2,
        estimatedBytes: DESKTOP_RSS_CHUNK_MAX_BYTES
    });
    chunks.push({
        key: 'presence-0',
        kind: 'presence',
        url: '/api/desktop/rss/chunk/presence-0.js',
        index: 0,
        itemCount: 1,
        estimatedBytes: 4096
    });

    return {
        manifest: {
            format: 'vrcx-rss-js-v1',
            changed: true,
            singleShot: false,
            syncedAt: snapshot.syncedAt,
            gamelogWatermark,
            version,
            webSyncIntervalSeconds,
            syncIntervalSeconds,
            hasVrcSession,
            onlineCount: snapshot.onlineCount,
            feedInserted: snapshot.feedInserted,
            notificationsInserted: snapshot.notificationsInserted,
            bioChecked: snapshot.bioChecked,
            friendLogInserted: Number(snapshot.friendLogInserted ?? 0),
            onlineFriendsTruncated: Boolean(snapshot.onlineFriendsTruncated),
            chunkMaxBytes: DESKTOP_RSS_CHUNK_MAX_BYTES,
            chunks
        },
        degradedReason
    };
}

/**
 * Handles Desktop / Plugin RSS-as-JS chunked pull routes (`/api/desktop/rss/*`).
 * Every route strictly enforces sub-10ms CPU budgets by isolating each domain into small bounded `.js` chunks.
 */
export async function handleDesktopRssRoutes(
    request: Request,
    env: Env,
    url: URL
): Promise<Response | null> {
    if (!url.pathname.startsWith('/api/desktop/rss/')) {
        return null;
    }

    if (url.pathname === '/api/desktop/rss/manifest.js' && request.method === 'GET') {
        const since = url.searchParams.get('since') ?? '';
        const forceChunks = url.searchParams.get('chunked') === '1';
        const { manifest, degradedReason } = await buildDesktopRssManifest(env, {
            since,
            forceSync: false,
            inlineAllowed: !forceChunks
        });
        return withStorageDegradedHeader(
            buildRssJsResponse('manifest', manifest, {
                'X-VRCX-RSS-SingleShot': manifest.singleShot ? '1' : '0',
                'X-VRCX-RSS-Chunks': String(manifest.chunks.length)
            }),
            degradedReason as never
        );
    }

    if (url.pathname === '/api/desktop/rss/sync.js' && request.method === 'POST') {
        const since = url.searchParams.get('since') ?? '';
        const { manifest, degradedReason } = await buildDesktopRssManifest(env, {
            since,
            forceSync: true,
            inlineAllowed: true
        });
        return withStorageDegradedHeader(
            buildRssJsResponse('manifest', manifest, {
                'X-VRCX-RSS-SingleShot': manifest.singleShot ? '1' : '0',
                'X-VRCX-RSS-Chunks': String(manifest.chunks.length)
            }),
            degradedReason as never
        );
    }

    const chunkMatch = url.pathname.match(/^\/api\/desktop\/rss\/chunk\/([a-z0-9-]+)\.js$/);
    if (chunkMatch && request.method === 'GET') {
        const chunkKey = chunkMatch[1]!;

        const friendsMatch = chunkKey.match(/^friends-(\d{1,3})$/);
        if (friendsMatch) {
            const idx = Number(friendsMatch[1]);
            const snapshot = await readRssSnapshot(env);
            if (!snapshot) {
                return buildRssJsResponse(chunkKey, {
                    key: chunkKey,
                    kind: 'friends',
                    index: idx,
                    totalChunks: 0,
                    syncedAt: '',
                    items: [],
                    hasMore: false
                });
            }
            const partitions = partitionOnlineFriendsIntoChunks(snapshot.onlineFriends);
            const selected = idx >= 0 && idx < partitions.length ? partitions[idx]!.items : [];
            return buildRssJsResponse(chunkKey, {
                key: chunkKey,
                kind: 'friends',
                index: idx,
                totalChunks: partitions.length,
                syncedAt: snapshot.syncedAt,
                onlineFriendsTruncated: Boolean(snapshot.onlineFriendsTruncated),
                items: selected,
                hasMore: idx + 1 < partitions.length,
                nextKey: idx + 1 < partitions.length ? `friends-${idx + 1}` : ''
            });
        }

        const feedsMatch = chunkKey.match(/^feeds-(\d{1,3})$/);
        if (feedsMatch) {
            const idx = Number(feedsMatch[1]);
            const since = url.searchParams.get('since') ?? '';
            const before = url.searchParams.get('before') ?? '';
            const res = await readBoundedRecentFeeds(env, {
                since,
                before,
                limit: DESKTOP_RSS_FEEDS_PER_CHUNK
            });
            return buildRssJsResponse(chunkKey, {
                key: chunkKey,
                kind: 'feeds',
                index: idx,
                items: res.items,
                hasMore: res.hasMore,
                nextBefore: res.nextBefore,
                nextUrl:
                    res.hasMore && res.nextBefore
                        ? `/api/desktop/rss/chunk/feeds-${idx + 1}.js?before=${encodeURIComponent(res.nextBefore)}${since ? `&since=${encodeURIComponent(since)}` : ''}`
                        : ''
            });
        }

        if (chunkKey === 'notifications-0') {
            const { notificationsV1, notificationsV2 } = await readBoundedNotifications(env, DESKTOP_RSS_NOTIFS_PER_CHUNK);
            return buildRssJsResponse(chunkKey, {
                key: chunkKey,
                kind: 'notifications',
                index: 0,
                notificationsV1,
                notificationsV2,
                hasMore: false
            });
        }

        if (chunkKey === 'presence-0') {
            const { syncIntervalSeconds, webSyncIntervalSeconds } = await readDesktopSyncIntervalsAndSession(env, {
                includeGameLogWatermark: false
            });
            const presence = await readDesktopPresenceSummary(env, syncIntervalSeconds, webSyncIntervalSeconds);
            return buildRssJsResponse(chunkKey, {
                key: chunkKey,
                kind: 'presence',
                index: 0,
                ...presence,
                hasMore: false
            });
        }

        return Response.json(
            { ok: false, error: { code: 'UNKNOWN_RSS_CHUNK', message: `Unknown RSS chunk "${chunkKey}"` } },
            { status: 404 }
        );
    }

    return null;
}
