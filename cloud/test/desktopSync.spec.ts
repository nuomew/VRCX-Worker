import { env as rawEnv } from 'cloudflare:workers';
import { beforeAll, describe, expect, it } from 'vitest';
import { writeRssSnapshot } from '../src/cache/vrcCache';
import type { Env } from '../src/env';
import worker from '../src/index';
import {
    DESKTOP_RSS_CHUNK_MAX_BYTES,
    DESKTOP_RSS_FRIENDS_PER_CHUNK,
    type DesktopRssManifestPayload
} from '../src/routes/desktopRssRoutes';

const baseEnv = rawEnv as unknown as Env;

function parseRssJsFile<T = Record<string, unknown>>(jsText: string): { slot: string; data: T } {
    const marker = '})(';
    const idx = jsText.indexOf(marker);
    expect(idx).toBeGreaterThan(-1);
    const argsStr = jsText.slice(idx + marker.length).trim().replace(/\);\s*$/, '');
    // Parse exact two JSON arguments `(slotKey, payload)` without using eval/Function
    const parsed = JSON.parse(`[${argsStr}]`) as [string, T];
    return { slot: parsed[0], data: parsed[1] };
}

describe('Desktop Cloud Auth, <10ms RSS JS Chunks & Split Parallel Sync', () => {
    let syncKey = '';
    let deviceId = '';
    const gatedEnv: Env = {
        ...baseEnv,
        ADMIN_PASSCODE: 'secret-passcode-for-desktop-test',
        COOKIE_MASTER_KEY: 'desktop-test-master-key-0123456789abcdef'
    };

    beforeAll(async () => {
        const health = await worker.fetch(new Request('https://vrcx.example.com/health'), baseEnv);
        expect(health.status).toBe(200);

        // Create a real per-device sync key (same model as VRCX.Agent)
        const keyRes = await worker.fetch(
            new Request('https://vrcx.example.com/api/agent/sync-key', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ deviceName: 'Princess-Desktop-PC' })
            }),
            baseEnv
        );
        expect(keyRes.status).toBe(200);
        const keyJson = (await keyRes.json()) as {
            ok: boolean;
            data: { deviceId: string; deviceName: string; syncKey: string };
        };
        expect(keyJson.ok).toBe(true);
        expect(keyJson.data.syncKey.startsWith('vrcx_sync_')).toBe(true);
        syncKey = keyJson.data.syncKey;
        deviceId = keyJson.data.deviceId;
    });

    it('authenticates Desktop device key directly across all Web APIs even when passcode gate is enabled', async () => {
        // Unauthenticated browser is blocked under gatedEnv
        const blockedRes = await worker.fetch(
            new Request('https://vrcx.example.com/api/bootstrap?part=core'),
            gatedEnv
        );
        expect(blockedRes.status).toBe(401);

        // Invalid vrcx_sync_ key is rejected EVEN under open_setup baseEnv (fail closed)
        const badKeyRes = await worker.fetch(
            new Request('https://vrcx.example.com/api/auth/me', {
                headers: { Authorization: 'Bearer vrcx_sync_deadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeef' }
            }),
            baseEnv
        );
        expect(badKeyRes.status).toBe(200);
        const badMe = (await badKeyRes.json()) as { ok: boolean; data: { authenticated: boolean; authMode: string } };
        expect(badMe.data.authenticated).toBe(false);
        expect(badMe.data.authMode).toBe('device_key');

        const badApiRes = await worker.fetch(
            new Request('https://vrcx.example.com/api/bootstrap?part=core', {
                headers: { 'X-Sync-Key': 'vrcx_sync_deadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeef' }
            }),
            baseEnv
        );
        expect(badApiRes.status).toBe(401);

        // Valid device sync key bypasses passcode gate and unlocks /api/auth/me + full Web APIs
        const meRes = await worker.fetch(
            new Request('https://vrcx.example.com/api/auth/me', {
                headers: { Authorization: `Bearer ${syncKey}` }
            }),
            gatedEnv
        );
        expect(meRes.status).toBe(200);
        const meJson = (await meRes.json()) as {
            ok: boolean;
            data: { authenticated: boolean; authMode: string; deviceId?: string; deviceName?: string };
        };
        expect(meJson.data.authenticated).toBe(true);
        expect(meJson.data.authMode).toBe('device_key');
        expect(meJson.data.deviceId).toBe(deviceId);
        expect(meJson.data.deviceName).toBe('Princess-Desktop-PC');

        const bootRes = await worker.fetch(
            new Request('https://vrcx.example.com/api/bootstrap?part=core', {
                headers: { Authorization: `Bearer ${syncKey}` }
            }),
            gatedEnv
        );
        expect(bootRes.status).toBe(200);
        const bootJson = (await bootRes.json()) as { ok: boolean; data: Record<string, unknown> };
        expect(bootJson.ok).toBe(true);
    });

    it('delivers small RSS snapshots in a single executable .js file and short-circuits unchanged ?since=', async () => {
        const syncedAt = '2026-11-29T02:00:00.000Z';
        await writeRssSnapshot(baseEnv, {
            syncedAt,
            onlineCount: 3,
            feedInserted: 1,
            notificationsInserted: 0,
            bioChecked: 0,
            friendLogInserted: 0,
            onlineFriendsTruncated: false,
            onlineFriends: [
                { id: 'usr_a', displayName: 'Alice', location: 'wrld_1:123', status: 'active', platform: 'standalonewindows' },
                { id: 'usr_b', displayName: 'Bob', location: 'private', status: 'join me', platform: 'standalonewindows' },
                { id: 'usr_c', displayName: 'Carol', location: 'offline', status: 'active', platform: 'web' }
            ]
        });

        const res = await worker.fetch(
            new Request('https://vrcx.example.com/api/desktop/rss/manifest.js', {
                headers: { Authorization: `Bearer ${syncKey}` }
            }),
            gatedEnv
        );
        expect(res.status).toBe(200);
        expect(res.headers.get('Content-Type')).toContain('application/javascript');
        expect(res.headers.get('X-VRCX-RSS-SingleShot')).toBe('1');

        const jsBody = await res.text();
        const { slot, data } = parseRssJsFile<DesktopRssManifestPayload>(jsBody);
        expect(slot).toBe('manifest');
        expect(data.format).toBe('vrcx-rss-js-v1');
        expect(data.changed).toBe(true);
        expect(data.singleShot).toBe(true);
        expect(data.chunks).toHaveLength(0);
        expect(data.inline?.onlineFriends).toHaveLength(3);

        // Re-fetching with matching ?since= short-circuits immediately with changed=false
        const unchangedRes = await worker.fetch(
            new Request(`https://vrcx.example.com/api/desktop/rss/manifest.js?since=${encodeURIComponent(syncedAt)}`, {
                headers: { Authorization: `Bearer ${syncKey}` }
            }),
            gatedEnv
        );
        expect(unchangedRes.status).toBe(200);
        const unchanged = parseRssJsFile<DesktopRssManifestPayload>(await unchangedRes.text());
        expect(unchanged.data.changed).toBe(false);
        expect(unchanged.data.chunks).toHaveLength(0);
    });

    it('splits large online-friend snapshots into multiple bounded <10ms .js chunks', async () => {
        const syncedAt = '2026-11-29T02:15:00.000Z';
        const manyFriends = Array.from({ length: 95 }, (_, idx) => ({
            id: `usr_friend_${String(idx).padStart(3, '0')}`,
            displayName: `Friend_${idx}_DisplayName`,
            location: `wrld_00000000-0000-0000-0000-000000000001:${10000 + idx}~region(jp)`,
            status: 'active',
            statusDescription: `Status description payload for friend #${idx}`,
            platform: 'standalonewindows',
            $online_for: 1795830000000 + idx * 1000,
            $location_at: 1795830000000 + idx * 1000
        }));

        await writeRssSnapshot(baseEnv, {
            syncedAt,
            onlineCount: manyFriends.length,
            feedInserted: 2,
            notificationsInserted: 1,
            bioChecked: 0,
            friendLogInserted: 0,
            onlineFriendsTruncated: false,
            onlineFriends: manyFriends
        });

        // Seed 2 feed rows & 1 notification row so feeds-0.js and notifications-0.js return concrete entries
        await baseEnv.DB_FEED.prepare(
            `INSERT OR IGNORE INTO feed_online_offline (created_at, type, user_id, display_name, location, world_name, time, group_name)
             VALUES (?, 'Online', 'usr_friend_000', 'Friend_0_DisplayName', 'wrld_1:10000', 'Test World', 0, '')`
        )
            .bind('2026-11-29T02:14:00.000Z')
            .run();
        await baseEnv.DB_CORE.prepare(
            `INSERT OR IGNORE INTO notifications (created_at, id, type, sender_user_id, sender_username, receiver_user_id, message, world_id, world_name, image_url, invite_message, request_message, response_message, expired)
             VALUES (?, 'not_desktop_001', 'invite', 'usr_friend_000', 'Friend_0_DisplayName', 'usr_me', 'Join me', 'wrld_1', 'Test World', '', 'hi', '', '', 0)`
        )
            .bind('2026-11-29T02:14:30.000Z')
            .run();

        const manifestRes = await worker.fetch(
            new Request('https://vrcx.example.com/api/desktop/rss/manifest.js', {
                headers: { Authorization: `Bearer ${syncKey}` }
            }),
            gatedEnv
        );
        expect(manifestRes.status).toBe(200);
        expect(manifestRes.headers.get('X-VRCX-RSS-SingleShot')).toBe('0');

        const { data: manifest } = parseRssJsFile<DesktopRssManifestPayload>(await manifestRes.text());
        expect(manifest.singleShot).toBe(false);
        expect(manifest.inline).toBeUndefined();

        const friendChunks = manifest.chunks.filter((c) => c.kind === 'friends');
        expect(friendChunks.length).toBeGreaterThanOrEqual(Math.ceil(95 / DESKTOP_RSS_FRIENDS_PER_CHUNK));

        // Fetch every advertised chunk .js file and verify bounded payload size + lossless reconstruction
        const reassembledFriends: Array<{ id: string }> = [];
        let fetchedFeeds = 0;
        let fetchedNotifsV1 = 0;
        let sawPresence = false;

        for (const descriptor of manifest.chunks) {
            const chunkRes = await worker.fetch(
                new Request(`https://vrcx.example.com${descriptor.url}`, {
                    headers: { Authorization: `Bearer ${syncKey}` }
                }),
                gatedEnv
            );
            expect(chunkRes.status).toBe(200);
            expect(chunkRes.headers.get('Content-Type')).toContain('application/javascript');
            const chunkText = await chunkRes.text();
            expect(new TextEncoder().encode(chunkText).byteLength).toBeLessThanOrEqual(DESKTOP_RSS_CHUNK_MAX_BYTES + 4096);

            const parsedChunk = parseRssJsFile<Record<string, unknown>>(chunkText);
            expect(parsedChunk.slot).toBe(descriptor.key);

            if (descriptor.kind === 'friends') {
                const items = parsedChunk.data.items as Array<{ id: string }>;
                expect(items.length).toBeLessThanOrEqual(DESKTOP_RSS_FRIENDS_PER_CHUNK);
                reassembledFriends.push(...items);
            } else if (descriptor.kind === 'feeds') {
                fetchedFeeds = (parsedChunk.data.items as unknown[]).length;
            } else if (descriptor.kind === 'notifications') {
                fetchedNotifsV1 = (parsedChunk.data.notificationsV1 as unknown[]).length;
            } else if (descriptor.kind === 'presence') {
                sawPresence = true;
                expect(typeof parsedChunk.data.syncIntervalSeconds).toBe('number');
            }
        }

        expect(reassembledFriends).toHaveLength(95);
        expect(new Set(reassembledFriends.map((f) => f.id)).size).toBe(95);
        expect(fetchedFeeds).toBeGreaterThanOrEqual(1);
        expect(fetchedNotifsV1).toBeGreaterThanOrEqual(1);
        expect(sawPresence).toBe(true);
    });

    it('keeps failed GameLog uploads retryable without advancing the cursor or duplicating a retry', async () => {
        const headers = { 'X-Sync-Key': syncKey, 'Content-Type': 'application/json' };
        const owner = { displayName: 'Owner', userId: 'usr_retry', location: 'wrld_retry:1' };
        const events = [
            { ...owner, type: 'OnPlayerJoined', created_at: '2026-12-12T16:52:00.000Z' },
            { ...owner, type: 'OnPlayerLeft', created_at: '2026-12-12T16:54:00.000Z' }
        ];
        const cursor = { fileName: 'retry.log', byteOffset: 123 };
        const post = (path: string, body: object, target = baseEnv) =>
            worker.fetch(new Request('https://vrcx.example.com' + path, {
                method: 'POST', headers, body: JSON.stringify(body)
            }), target);
        const full = new Proxy(baseEnv.DB_GAMELOG, {
            get(target, prop) {
                if (prop === 'prepare') return (sql: string) => {
                    if (/^\s*(INSERT|UPDATE).*gamelog_archive_chunks/i.test(sql)) throw new Error('SQLITE_FULL');
                    return target.prepare(sql);
                };
                const value = Reflect.get(target, prop, target);
                return typeof value === 'function' ? value.bind(target) : value;
            }
        });
        const blocked = { ...baseEnv, DB_GAMELOG: full };
        for (const path of ['/api/agent/sync', '/api/agent/sync/upload', '/api/agent/ingest/gamelog', '/api/gamelog']) {
            const field = path === '/api/gamelog' ? 'items' : 'events';
            const oversized = await post(path, { [field]: Array(101).fill(events[0]), cursor });
            expect(oversized.status, path).toBe(413);
            const response = await post(path, { [field]: events, cursor }, blocked);
            expect.soft(response.status, path).toBe(507);
            expect.soft(response.headers.get('X-VRCX-Storage-Degraded'), path).toBe('storage_full');
        }
        expect.soft(await baseEnv.DB_CORE.prepare(
            "SELECT byte_offset FROM cloud_sync_cursors WHERE device_id = ? AND file_name = 'retry.log'"
        ).bind(deviceId).first()).toBeNull();
        for (const inserted of [2, 0]) {
            const response = await post('/api/agent/sync/upload', { events, cursor });
            expect(await response.json()).toMatchObject({ ok: true, data: { accepted: 2, ingest: { inserted } } });
        }
        const history = await post('/api/gamelog/query', { dateFrom: '2026-12-12T16:00:00.000Z', dateTo: '2026-12-13T15:59:59.999Z' });
        expect(await history.json()).toMatchObject({ data: [events[1], events[0]] });
    });

    it('reads sparse GameLog chunks through the requested date and cursor', async () => {
        for (let i = 0; i < 5; i++) {
            const dt = `2026-12-09T00:0${i}:00.000Z`;
            const rows = [[dt, 'OnPlayerJoined', 'Player' + i, 'wrld_sparse:1', 'usr_' + i, 0]];
            if (i >= 3) rows.push(['2026-12-10T00:00:00.000Z', 'OnPlayerLeft', 'Player' + i, 'wrld_sparse:1', 'usr_' + i, 0]);
            await baseEnv.DB_GAMELOG.prepare(
                `INSERT INTO gamelog_archive_chunks (chunk_key, gamelog_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES (?, 'join_leave', ?, ?, ?, ?)`
            ).bind(`sparse_${i}`, dt, rows[rows.length - 1]![0], rows.length, JSON.stringify(rows)).run();
        }
        const res = await worker.fetch(new Request('https://vrcx.example.com/api/gamelog/query', {
            method: 'POST',
            headers: { 'X-Sync-Key': syncKey, 'Content-Type': 'application/json' },
            body: JSON.stringify({ dateFrom: '2026-12-09T00:00:00.000Z', dateTo: '2026-12-09T23:59:59.999Z', limit: 21 })
        }), baseEnv);
        const { data } = await res.json() as { data: { displayName: string }[] };
        expect(data.map(r => r.displayName)).toEqual(['Player4', 'Player3', 'Player2', 'Player1', 'Player0']);
    });

    it('executes split write-upload and read-pull channels in parallel with strict <10ms batch guardrails', async () => {
        // Queue 7 pending commands to verify pull caps to 5 per request and signals hasMoreCommands
        const nowIso = new Date().toISOString();
        const futureIso = new Date(Date.now() + 600_000).toISOString();
        for (let i = 0; i < 7; i++) {
            await baseEnv.DB_CORE.prepare(
                `INSERT OR REPLACE INTO cloud_commands (cmd_id, target_device_id, action, payload_json, status, result_json, created_at, expires_at, finished_at)
                 VALUES (?, ?, 'sync_now', '{}', 'pending', '{}', ?, ?, '')`
            )
                .bind(`cmd_split_${i}`, deviceId, `2026-11-29T02:00:0${i}.000Z`, futureIso)
                .run();
        }

        // Reject oversized upload (>25 events) with 413 + split guidance so client chunks safely
        const oversizedEvents = Array.from({ length: 26 }, (_, i) => ({
            type: 'Event',
            created_at: `2026-11-29T02:20:${String(i).padStart(2, '0')}.000Z`,
            data: `event_${i}`
        }));
        const rejectRes = await worker.fetch(
            new Request('https://vrcx.example.com/api/agent/sync/upload', {
                method: 'POST',
                headers: {
                    Authorization: `Bearer ${syncKey}`,
                    'Content-Type': 'application/json'
                },
                body: JSON.stringify({ events: oversizedEvents })
            }),
            gatedEnv
        );
        expect(rejectRes.status).toBe(413);
        const rejectJson = (await rejectRes.json()) as {
            ok: boolean;
            error: { code: string; recommendedMaxEvents: number; recommendedMaxBytes: number };
        };
        expect(rejectJson.error.code).toBe('PAYLOAD_TOO_LARGE');
        expect(rejectJson.error.recommendedMaxEvents).toBe(20);

        // Run write upload batch + read pull concurrently in parallel
        const validBatch = Array.from({ length: 12 }, (_, i) => ({
            type: 'Event',
            created_at: `2026-11-29T02:25:${String(i).padStart(2, '0')}.000Z`,
            data: `parallel_event_${i}`
        }));

        const [uploadRes, pullRes1] = await Promise.all([
            worker.fetch(
                new Request('https://vrcx.example.com/api/agent/sync/upload', {
                    method: 'POST',
                    headers: {
                        Authorization: `Bearer ${syncKey}`,
                        'Content-Type': 'application/json'
                    },
                    body: JSON.stringify({
                        agentVersion: '2.0.0',
                        batchIndex: 0,
                        events: validBatch,
                        cursor: { fileName: 'output_log_2026.txt', byteOffset: 4096, lastEventDt: nowIso },
                        state: { vrcRunning: true, steamVrRunning: false }
                    })
                }),
                gatedEnv
            ),
            worker.fetch(
                new Request('https://vrcx.example.com/api/agent/sync/pull', {
                    method: 'GET',
                    headers: { Authorization: `Bearer ${syncKey}` }
                }),
                gatedEnv
            )
        ]);

        expect(uploadRes.status).toBe(200);
        const uploadJson = (await uploadRes.json()) as {
            ok: boolean;
            data: { channel: string; accepted: number; ingest: { inserted: number } };
        };
        expect(uploadJson.data.channel).toBe('upload');
        expect(uploadJson.data.accepted).toBe(12);
        expect(uploadJson.data.ingest.inserted).toBe(12);

        expect(pullRes1.status).toBe(200);
        const pullJson1 = (await pullRes1.json()) as {
            ok: boolean;
            data: {
                channel: string;
                pendingCommands: Array<{ cmdId: string }>;
                hasMoreCommands: boolean;
                rss: { manifestUrl: string; syncedAt: string };
            };
        };
        expect(pullJson1.data.channel).toBe('pull');
        expect(pullJson1.data.pendingCommands).toHaveLength(5);
        expect(pullJson1.data.hasMoreCommands).toBe(true);
        expect(pullJson1.data.rss.manifestUrl).toBe('/api/desktop/rss/manifest.js');
        expect(pullJson1.data.rss.syncedAt).toBe('2026-11-29T02:15:00.000Z');

        // Second pull batch drains remaining 2 commands cleanly
        const pullRes2 = await worker.fetch(
            new Request('https://vrcx.example.com/api/agent/sync/pull', {
                method: 'GET',
                headers: { Authorization: `Bearer ${syncKey}` }
            }),
            gatedEnv
        );
        expect(pullRes2.status).toBe(200);
        const pullJson2 = (await pullRes2.json()) as {
            ok: boolean;
            data: { pendingCommands: Array<{ cmdId: string }>; hasMoreCommands: boolean };
        };
        expect(pullJson2.data.pendingCommands).toHaveLength(2);
        expect(pullJson2.data.hasMoreCommands).toBe(false);
    });

    it('immediately revokes Desktop key access across both Web and Split Sync endpoints once deleted', async () => {
        const createRes = await worker.fetch(
            new Request('https://vrcx.example.com/api/agent/sync-key', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ deviceName: 'Revokable-PC' })
            }),
            baseEnv
        );
        const created = (await createRes.json()) as {
            data: { deviceId: string; syncKey: string };
        };

        // Works before revoke
        const okBefore = await worker.fetch(
            new Request('https://vrcx.example.com/api/desktop/rss/manifest.js', {
                headers: { Authorization: `Bearer ${created.data.syncKey}` }
            }),
            gatedEnv
        );
        expect(okBefore.status).toBe(200);

        // Revoke device
        const delRes = await worker.fetch(
            new Request(`https://vrcx.example.com/api/agent/devices?deviceId=${encodeURIComponent(created.data.deviceId)}`, {
                method: 'DELETE'
            }),
            baseEnv
        );
        expect(delRes.status).toBe(200);

        // Immediately fails with 401 on Web RSS, Split Upload, and Split Pull
        const [rssAfter, uploadAfter, pullAfter] = await Promise.all([
            worker.fetch(
                new Request('https://vrcx.example.com/api/desktop/rss/manifest.js', {
                    headers: { Authorization: `Bearer ${created.data.syncKey}` }
                }),
                gatedEnv
            ),
            worker.fetch(
                new Request('https://vrcx.example.com/api/agent/sync/upload', {
                    method: 'POST',
                    headers: { Authorization: `Bearer ${created.data.syncKey}`, 'Content-Type': 'application/json' },
                    body: JSON.stringify({ events: [] })
                }),
                gatedEnv
            ),
            worker.fetch(
                new Request('https://vrcx.example.com/api/agent/sync/pull', {
                    headers: { Authorization: `Bearer ${created.data.syncKey}` }
                }),
                gatedEnv
            )
        ]);
        expect(rssAfter.status).toBe(401);
        expect(uploadAfter.status).toBe(401);
        expect(pullAfter.status).toBe(401);
    });

    it('uses one universal Sync Key across Win Agent sync and all Desktop/Web APIs under open_setup + static passphrase gate', async () => {
        let gateEnabled = false;
        try {
            // 1. Enable static passphrase gate on an open_setup Worker (same config as production without ADMIN_PASSCODE)
            const enableRes = await worker.fetch(
                new Request('https://vrcx.example.com/api/auth/static-passcode/enable', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ passphrase: 'princess-static-passphrase-123' })
                }),
                baseEnv
            );
            expect(enableRes.status).toBe(200);
            const enableJson = (await enableRes.json()) as { ok: boolean };
            expect(enableJson.ok).toBe(true);
            gateEnabled = true;

            // 2. Anonymous browser sees open_setup + staticPasscodeGateEnabled and gets 401 on /api/bootstrap
            const anonMeRes = await worker.fetch(new Request('https://vrcx.example.com/api/auth/me'), baseEnv);
            expect(anonMeRes.status).toBe(200);
            const anonMe = (await anonMeRes.json()) as {
                ok: boolean;
                data: {
                    authenticated: boolean;
                    primaryAuthenticated: boolean;
                    authMode: string;
                    staticPasscodeGateEnabled: boolean;
                };
            };
            expect(anonMe.data.authenticated).toBe(false);
            expect(anonMe.data.primaryAuthenticated).toBe(true);
            expect(anonMe.data.authMode).toBe('open_setup');
            expect(anonMe.data.staticPasscodeGateEnabled).toBe(true);

            const anonBoot = await worker.fetch(
                new Request('https://vrcx.example.com/api/bootstrap?part=core'),
                baseEnv
            );
            expect(anonBoot.status).toBe(401);

            // 3. Invalid vrcx_sync_ key still fails closed on both headers even under open_setup + static gate
            const [badMeRes, badBootRes] = await Promise.all([
                worker.fetch(
                    new Request('https://vrcx.example.com/api/auth/me', {
                        headers: { Authorization: 'Bearer vrcx_sync_invalid0000000000000000000000000000' }
                    }),
                    baseEnv
                ),
                worker.fetch(
                    new Request('https://vrcx.example.com/api/bootstrap?part=core', {
                        headers: { 'X-Sync-Key': 'vrcx_sync_invalid0000000000000000000000000000' }
                    }),
                    baseEnv
                )
            ]);
            const badMe = (await badMeRes.json()) as { data: { authenticated: boolean; authMode: string } };
            expect(badMe.data.authenticated).toBe(false);
            expect(badMe.data.authMode).toBe('device_key');
            expect(badBootRes.status).toBe(401);

            // 4. The exact same universal Sync Key works via single-header Authorization: Bearer OR single-header X-Sync-Key
            //    across BOTH Win Agent (/api/agent/sync) AND Desktop/Web APIs (/api/auth/me, /api/bootstrap, /api/desktop/rss/*)
            const [agentSyncBearerRes, meBearerRes, bootXSyncRes, rssBearerRes, pullXSyncRes] = await Promise.all([
                worker.fetch(
                    new Request('https://vrcx.example.com/api/agent/sync', {
                        method: 'POST',
                        headers: {
                            Authorization: `Bearer ${syncKey}`,
                            'Content-Type': 'application/json'
                        },
                        body: JSON.stringify({ probeOnly: true, events: [], agentVersion: '1.0.0' })
                    }),
                    baseEnv
                ),
                worker.fetch(
                    new Request('https://vrcx.example.com/api/auth/me', {
                        headers: { Authorization: `Bearer ${syncKey}` }
                    }),
                    baseEnv
                ),
                worker.fetch(
                    new Request('https://vrcx.example.com/api/bootstrap?part=core', {
                        headers: { 'X-Sync-Key': syncKey }
                    }),
                    baseEnv
                ),
                worker.fetch(
                    new Request('https://vrcx.example.com/api/desktop/rss/manifest.js', {
                        headers: { Authorization: `Bearer ${syncKey}` }
                    }),
                    baseEnv
                ),
                worker.fetch(
                    new Request('https://vrcx.example.com/api/agent/sync/pull?claimCommands=0', {
                        headers: { 'X-Sync-Key': syncKey }
                    }),
                    baseEnv
                )
            ]);

            expect(agentSyncBearerRes.status).toBe(200);
            expect(meBearerRes.status).toBe(200);
            const meData = (await meBearerRes.json()) as {
                ok: boolean;
                data: { authenticated: boolean; authMode: string; deviceId?: string };
            };
            expect(meData.data.authenticated).toBe(true);
            expect(meData.data.authMode).toBe('device_key');
            expect(meData.data.deviceId).toBe(deviceId);
            expect(bootXSyncRes.status).toBe(200);
            expect(rssBearerRes.status).toBe(200);
            expect(pullXSyncRes.status).toBe(200);

            // 5. Static env AGENT_SYNC_KEY also unlocks both Agent and Web APIs symmetrically and fails closed on wrong Bearer
            const staticEnvKey = 'custom-static-env-sync-key-xyz';
            const envKeyCfg: Env = { ...baseEnv, AGENT_SYNC_KEY: staticEnvKey };
            const [envAgentOk, envBootOk, envWrongBearerMe, envWrongBearerBoot] = await Promise.all([
                worker.fetch(
                    new Request('https://vrcx.example.com/api/agent/sync', {
                        method: 'POST',
                        headers: { Authorization: `Bearer ${staticEnvKey}`, 'Content-Type': 'application/json' },
                        body: JSON.stringify({ probeOnly: true, events: [], agentVersion: '1.0.0' })
                    }),
                    envKeyCfg
                ),
                worker.fetch(
                    new Request('https://vrcx.example.com/api/bootstrap?part=core', {
                        headers: { Authorization: `Bearer ${staticEnvKey}` }
                    }),
                    envKeyCfg
                ),
                worker.fetch(
                    new Request('https://vrcx.example.com/api/auth/me', {
                        headers: { Authorization: 'Bearer wrong-static-env-key' }
                    }),
                    envKeyCfg
                ),
                worker.fetch(
                    new Request('https://vrcx.example.com/api/bootstrap?part=core', {
                        headers: { Authorization: 'Bearer wrong-static-env-key' }
                    }),
                    envKeyCfg
                )
            ]);
            expect(envAgentOk.status).toBe(200);
            expect(envBootOk.status).toBe(200);
            const wrongEnvMeData = (await envWrongBearerMe.json()) as {
                data: { authenticated: boolean; authMode: string };
            };
            expect(wrongEnvMeData.data.authenticated).toBe(false);
            expect(wrongEnvMeData.data.authMode).toBe('device_key');
            expect(envWrongBearerBoot.status).toBe(401);
        } finally {
            if (gateEnabled) {
                const disableRes = await worker.fetch(
                    new Request('https://vrcx.example.com/api/auth/static-passcode/disable', {
                        method: 'POST',
                        headers: {
                            Authorization: `Bearer ${syncKey}`,
                            'Content-Type': 'application/json'
                        },
                        body: JSON.stringify({ passphrase: 'princess-static-passphrase-123' })
                    }),
                    baseEnv
                );
                expect(disableRes.status).toBe(200);
            }
        }
    });

    it('exposes advancing gamelogWatermark on RSS feed and Desktop RSS manifest even when friend snapshot is unchanged', async () => {
        const testSyncKey = 'vrcx_gamelog_watermark_key_0123456789abcdef';
        const authEnv: Env = { ...baseEnv, AGENT_SYNC_KEY: testSyncKey };

        // Seed an RSS snapshot so `since === syncedAt` takes the fast `changed: false` path.
        const fixedSyncedAt = '2026-12-01T08:40:00.000Z';
        await writeRssSnapshot(authEnv, {
            syncedAt: fixedSyncedAt,
            onlineCount: 0,
            feedInserted: 0,
            notificationsInserted: 0,
            bioChecked: 0,
            onlineFriends: []
        });

        const beforeFeedRes = await worker.fetch(
            new Request(`https://vrcx.example.com/api/rss/feed?since=${encodeURIComponent(fixedSyncedAt)}`, {
                headers: { Authorization: `Bearer ${testSyncKey}` }
            }),
            authEnv
        );
        expect(beforeFeedRes.status).toBe(200);
        const beforeFeedJson = (await beforeFeedRes.json()) as {
            ok: boolean;
            data: { changed: boolean; gamelogWatermark?: string };
        };
        expect(beforeFeedJson.data.changed).toBe(false);
        const watermarkBefore = beforeFeedJson.data.gamelogWatermark ?? '';

        // Upload a fresh live room join + player join via split upload channel
        const uploadRes = await worker.fetch(
            new Request('https://vrcx.example.com/api/agent/sync/upload', {
                method: 'POST',
                headers: {
                    Authorization: `Bearer ${testSyncKey}`,
                    'X-Device-Id': 'desk-wm-1',
                    'Content-Type': 'application/json'
                },
                body: JSON.stringify({
                    deviceName: 'Princess-PC',
                    agentVersion: '1.0.5',
                    events: [
                        {
                            type: 'Location',
                            created_at: '2026-12-01T08:41:00.000Z',
                            location: 'wrld_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee:59681~private(usr_self)',
                            worldId: 'wrld_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee',
                            worldName: '崩铁小窝-愿此行，终抵群星 1.0.3-5'
                        },
                        {
                            type: 'OnPlayerJoined',
                            created_at: '2026-12-01T08:46:10.000Z',
                            location: 'wrld_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee:59681~private(usr_self)',
                            displayName: '白いバラの夜',
                            userId: 'usr_friend_rose'
                        }
                    ]
                })
            }),
            authEnv
        );
        expect(uploadRes.status).toBe(200);

        const afterFeedRes = await worker.fetch(
            new Request(`https://vrcx.example.com/api/rss/feed?since=${encodeURIComponent(fixedSyncedAt)}`, {
                headers: { Authorization: `Bearer ${testSyncKey}` }
            }),
            authEnv
        );
        expect(afterFeedRes.status).toBe(200);
        const afterFeedJson = (await afterFeedRes.json()) as {
            ok: boolean;
            data: { changed: boolean; gamelogWatermark?: string };
        };
        expect(afterFeedJson.data.gamelogWatermark).toBeTruthy();
        expect(afterFeedJson.data.gamelogWatermark).not.toBe(watermarkBefore);

        const manifestRes = await worker.fetch(
            new Request(
                `https://vrcx.example.com/api/desktop/rss/manifest.js?since=${encodeURIComponent(fixedSyncedAt)}`,
                {
                    headers: { Authorization: `Bearer ${testSyncKey}` }
                }
            ),
            authEnv
        );
        expect(manifestRes.status).toBe(200);
        const manifestParsed = parseRssJsFile<DesktopRssManifestPayload & { gamelogWatermark?: string }>(
            await manifestRes.text()
        );
        expect(manifestParsed.data.gamelogWatermark).toBe(afterFeedJson.data.gamelogWatermark);

        // Fault isolation: if stats_counters gamelog watermark query throws, manifest.js must still return 200 with empty watermark (never 500).
        let presenceSawWatermarkQuery = false;
        const proxiedCore = new Proxy(authEnv.DB_CORE, {
            get(target, prop) {
                if (prop === 'prepare') {
                    return (sql: string) => {
                        if (sql.includes('gamelog_location') && sql.includes('stats_counters')) {
                            presenceSawWatermarkQuery = true;
                            return {
                                first: async () => {
                                    throw new Error('simulated stats_counters outage');
                                }
                            };
                        }
                        return target.prepare(sql);
                    };
                }
                const value = Reflect.get(target, prop, target);
                return typeof value === 'function' ? value.bind(target) : value;
            }
        });
        const degradedEnv: Env = { ...authEnv, DB_CORE: proxiedCore };
        const degradedManifestRes = await worker.fetch(
            new Request(
                `https://vrcx.example.com/api/desktop/rss/manifest.js?since=${encodeURIComponent(fixedSyncedAt)}`,
                {
                    headers: { Authorization: `Bearer ${testSyncKey}` }
                }
            ),
            degradedEnv
        );
        expect(degradedManifestRes.status).toBe(200);
        const degradedParsed = parseRssJsFile<DesktopRssManifestPayload & { gamelogWatermark?: string }>(
            await degradedManifestRes.text()
        );
        expect(degradedParsed.data.gamelogWatermark).toBe('');

        // presence-0.js chunk must skip the unused gamelog watermark query entirely.
        presenceSawWatermarkQuery = false;
        const presenceRes = await worker.fetch(
            new Request('https://vrcx.example.com/api/desktop/rss/chunk/presence-0.js', {
                headers: { Authorization: `Bearer ${testSyncKey}` }
            }),
            degradedEnv
        );
        expect(presenceRes.status).toBe(200);
        expect(presenceSawWatermarkQuery).toBe(false);
    });
});
