import { beforeEach, describe, expect, it, vi } from 'vitest';
import { cloudState } from '../cloudState.js';
import { fetchDesktopRssJsSnapshot, parseDesktopRssJsText } from '../desktopRssLoader.js';
import { resolveSystemLocale } from '../../plugins/i18n.js';

function wrapRssJs(slot, payload) {
    return (
        `/* VRCX Cloud RSS JS v1 (${slot}) */\n` +
        `(globalThis.__VRCX_RSS_CALLBACK__||function(k,d){globalThis.__VRCX_RSS_STORE__=globalThis.__VRCX_RSS_STORE__||{};globalThis.__VRCX_RSS_STORE__[k]=d;})(${JSON.stringify(slot)},${JSON.stringify(payload)});\n`
    );
}

function makeJsResponse(slot, payload, status = 200) {
    return {
        ok: status >= 200 && status < 300,
        status,
        text: async () => wrapRssJs(slot, payload)
    };
}

describe('desktopRssLoader', () => {
    beforeEach(() => {
        cloudState.desktop.lastRssChunksFetched = 0;
        cloudState.desktop.lastRssSyncedAt = '';
        cloudState.deviceLastSeen = {};
        cloudState.deviceStates = {};
        cloudState.agentsOnline = [];
    });

    it('parses standard executable RSS .js payloads without eval', () => {
        const js = wrapRssJs('manifest', { changed: true, syncedAt: '2026-11-29T03:00:00.000Z' });
        const parsed = parseDesktopRssJsText(js);
        expect(parsed.slot).toBe('manifest');
        expect(parsed.data.changed).toBe(true);
        expect(parsed.data.syncedAt).toBe('2026-11-29T03:00:00.000Z');
    });

    it('loads singleShot inline RSS .js manifest in one request', async () => {
        const fetchMock = vi.fn().mockResolvedValueOnce(
            makeJsResponse('manifest', {
                format: 'vrcx-rss-js-v1',
                changed: true,
                singleShot: true,
                syncedAt: '2026-11-29T03:01:00.000Z',
                webSyncIntervalSeconds: 300,
                hasVrcSession: true,
                onlineCount: 2,
                feedInserted: 1,
                notificationsInserted: 0,
                bioChecked: 0,
                friendLogInserted: 0,
                onlineFriendsTruncated: false,
                chunks: [],
                inline: {
                    onlineFriends: [{ id: 'usr_1', displayName: 'Alice' }, { id: 'usr_2', displayName: 'Bob' }],
                    recentFeeds: [{ type: 'Online', userId: 'usr_1' }],
                    notificationsV1: [],
                    notificationsV2: [],
                    presence: {
                        agentsOnline: ['win-pc1'],
                        deviceLastSeen: { 'win-pc1': Date.now() },
                        deviceStates: {},
                        statsCounters: { cloud_total_uptime_seconds: 1234 },
                        syncIntervalSeconds: 60,
                        webSyncIntervalSeconds: 300
                    }
                }
            })
        );

        const res = await fetchDesktopRssJsSnapshot({ fetchImpl: /** @type {any} */ (fetchMock) });
        expect(fetchMock).toHaveBeenCalledTimes(1);
        expect(fetchMock).toHaveBeenCalledWith('/api/desktop/rss/manifest.js', expect.any(Object));
        expect(res.changed).toBe(true);
        expect(res.onlineFriends).toHaveLength(2);
        expect(res.recentFeeds).toHaveLength(1);
        expect(cloudState.desktop.lastRssChunksFetched).toBe(1);
        expect(cloudState.totalUptimeBaseSeconds).toBe(1234);
    });

    it('fetches multi-chunk RSS .js files and reassembles ordered friends, feeds, notifications, and presence', async () => {
        let feedsAttempts = 0;
        const fetchMock = vi.fn(async (url) => {
            if (url === '/api/desktop/rss/manifest.js') {
                return makeJsResponse('manifest', {
                    format: 'vrcx-rss-js-v1',
                    changed: true,
                    singleShot: false,
                    syncedAt: '2026-11-29T03:05:00.000Z',
                    webSyncIntervalSeconds: 300,
                    hasVrcSession: true,
                    onlineCount: 4,
                    chunks: [
                        { key: 'friends-0', kind: 'friends', url: '/api/desktop/rss/chunk/friends-0.js', index: 0 },
                        { key: 'friends-1', kind: 'friends', url: '/api/desktop/rss/chunk/friends-1.js', index: 1 },
                        { key: 'feeds-0', kind: 'feeds', url: '/api/desktop/rss/chunk/feeds-0.js', index: 0 },
                        { key: 'notifications-0', kind: 'notifications', url: '/api/desktop/rss/chunk/notifications-0.js', index: 0 },
                        { key: 'presence-0', kind: 'presence', url: '/api/desktop/rss/chunk/presence-0.js', index: 0 }
                    ]
                });
            }
            if (url === '/api/desktop/rss/chunk/friends-0.js') {
                return makeJsResponse('friends-0', {
                    kind: 'friends',
                    index: 0,
                    items: [{ id: 'usr_1' }, { id: 'usr_2' }]
                });
            }
            if (url === '/api/desktop/rss/chunk/friends-1.js') {
                return makeJsResponse('friends-1', {
                    kind: 'friends',
                    index: 1,
                    items: [{ id: 'usr_3' }, { id: 'usr_4' }]
                });
            }
            if (url === '/api/desktop/rss/chunk/feeds-0.js') {
                feedsAttempts++;
                if (feedsAttempts === 1) {
                    return { ok: false, status: 503, text: async () => 'transient 503' };
                }
                return makeJsResponse('feeds-0', {
                    kind: 'feeds',
                    index: 0,
                    items: [{ type: 'GPS', userId: 'usr_1' }]
                });
            }
            if (url === '/api/desktop/rss/chunk/notifications-0.js') {
                return makeJsResponse('notifications-0', {
                    kind: 'notifications',
                    index: 0,
                    notificationsV1: [{ id: 'not_1', type: 'invite' }],
                    notificationsV2: [{ id: 'not2_1', type: 'boop', version: 2 }]
                });
            }
            if (url === '/api/desktop/rss/chunk/presence-0.js') {
                return makeJsResponse('presence-0', {
                    kind: 'presence',
                    index: 0,
                    agentsOnline: ['win-desk'],
                    deviceLastSeen: { 'win-desk': Date.now() },
                    deviceStates: {},
                    statsCounters: { cloud_total_uptime_seconds: 5678 },
                    syncIntervalSeconds: 60,
                    webSyncIntervalSeconds: 300
                });
            }
            throw new Error(`Unexpected URL: ${url}`);
        });

        const res = await fetchDesktopRssJsSnapshot({ fetchImpl: /** @type {any} */ (fetchMock) });
        expect(res.changed).toBe(true);
        expect(res.onlineFriends.map((f) => f.id)).toEqual(['usr_1', 'usr_2', 'usr_3', 'usr_4']);
        expect(res.recentFeeds).toHaveLength(1);
        expect(res.notificationsV1).toHaveLength(1);
        expect(res.notificationsV2).toHaveLength(1);
        expect(feedsAttempts).toBe(2); // Verified transient 503 auto-retry
        expect(cloudState.desktop.lastRssChunksFetched).toBe(6);
        expect(cloudState.totalUptimeBaseSeconds).toBe(5678);
    });

    it('resolves OS/browser system locale accurately across Simplified/Traditional Chinese and other supported locales', () => {
        expect(resolveSystemLocale(['zh-CN'])).toBe('zh-CN');
        expect(resolveSystemLocale(['zh-Hans-CN'])).toBe('zh-CN');
        expect(resolveSystemLocale(['zh-SG'])).toBe('zh-CN');
        expect(resolveSystemLocale(['zh-TW'])).toBe('zh-TW');
        expect(resolveSystemLocale(['zh-HK'])).toBe('zh-TW');
        expect(resolveSystemLocale(['zh-Hant'])).toBe('zh-TW');
        expect(resolveSystemLocale(['ja-JP'])).toBe('ja');
        expect(resolveSystemLocale(['ko-KR'])).toBe('ko');
        expect(resolveSystemLocale(['xx-YY'])).toBe('en');
    });

    it('preserves tri-state gamelogWatermark across unchanged, singleShot, and multi-chunk paths (omits when legacy Worker lacks field)', async () => {
        // 1. changed: false with non-empty string watermark
        const unchangedWithWm = vi.fn().mockResolvedValueOnce(
            makeJsResponse('manifest', {
                changed: false,
                syncedAt: '2026-12-01T09:00:00.000Z',
                gamelogWatermark: '2026-12-01T09:00:00.000Z|12'
            })
        );
        const r1 = await fetchDesktopRssJsSnapshot({ fetchImpl: /** @type {any} */ (unchangedWithWm) });
        expect(r1.gamelogWatermark).toBe('2026-12-01T09:00:00.000Z|12');

        // 2. changed: false on legacy Worker (field missing -> omitted, NOT coerced to "")
        const unchangedLegacy = vi.fn().mockResolvedValueOnce(
            makeJsResponse('manifest', {
                changed: false,
                syncedAt: '2026-12-01T09:00:00.000Z'
            })
        );
        const r2 = await fetchDesktopRssJsSnapshot({ fetchImpl: /** @type {any} */ (unchangedLegacy) });
        expect('gamelogWatermark' in r2).toBe(false);

        // 3. singleShot with empty-DB "" baseline vs missing
        const singleShotEmpty = vi.fn().mockResolvedValueOnce(
            makeJsResponse('manifest', {
                changed: true,
                singleShot: true,
                syncedAt: '2026-12-01T09:01:00.000Z',
                gamelogWatermark: '',
                inline: { onlineFriends: [], recentFeeds: [], notificationsV1: [], notificationsV2: [], presence: {} }
            })
        );
        const r3 = await fetchDesktopRssJsSnapshot({ fetchImpl: /** @type {any} */ (singleShotEmpty) });
        expect('gamelogWatermark' in r3).toBe(true);
        expect(r3.gamelogWatermark).toBe('');

        const singleShotLegacy = vi.fn().mockResolvedValueOnce(
            makeJsResponse('manifest', {
                changed: true,
                singleShot: true,
                syncedAt: '2026-12-01T09:01:00.000Z',
                inline: { onlineFriends: [], recentFeeds: [], notificationsV1: [], notificationsV2: [], presence: {} }
            })
        );
        const r4 = await fetchDesktopRssJsSnapshot({ fetchImpl: /** @type {any} */ (singleShotLegacy) });
        expect('gamelogWatermark' in r4).toBe(false);

        // 4. multi-chunk with string watermark vs missing
        const multiChunkWithWm = vi.fn(async (url) => {
            if (url === '/api/desktop/rss/manifest.js') {
                return makeJsResponse('manifest', {
                    changed: true,
                    singleShot: false,
                    syncedAt: '2026-12-01T09:02:00.000Z',
                    gamelogWatermark: '2026-12-01T09:02:00.000Z|13',
                    chunks: [{ key: 'presence-0', kind: 'presence', url: '/api/desktop/rss/chunk/presence-0.js', index: 0 }]
                });
            }
            return makeJsResponse('presence-0', { kind: 'presence', index: 0 });
        });
        const r5 = await fetchDesktopRssJsSnapshot({ fetchImpl: /** @type {any} */ (multiChunkWithWm) });
        expect(r5.gamelogWatermark).toBe('2026-12-01T09:02:00.000Z|13');

        const multiChunkLegacy = vi.fn(async (url) => {
            if (url === '/api/desktop/rss/manifest.js') {
                return makeJsResponse('manifest', {
                    changed: true,
                    singleShot: false,
                    syncedAt: '2026-12-01T09:02:00.000Z',
                    chunks: [{ key: 'presence-0', kind: 'presence', url: '/api/desktop/rss/chunk/presence-0.js', index: 0 }]
                });
            }
            return makeJsResponse('presence-0', { kind: 'presence', index: 0 });
        });
        const r6 = await fetchDesktopRssJsSnapshot({ fetchImpl: /** @type {any} */ (multiChunkLegacy) });
        expect('gamelogWatermark' in r6).toBe(false);
    });
});
