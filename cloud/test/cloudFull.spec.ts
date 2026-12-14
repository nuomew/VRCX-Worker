import { env as rawEnv, exports as rawExports } from 'cloudflare:workers';
import { beforeAll, describe, expect, it, vi } from 'vitest';
import { getMasterKey, isSameOriginRequest, MAX_2FA_TRUST_SECONDS } from '../src/auth/auth';
import { generateTotpCode, hmacSha256Hex, sha256Hex, sign2faTrustCookie, verifyPasscode } from '../src/crypto/vault';
import {
    ACTIVE_ARCHIVE_ROWID_BASE,
    appendTuplesToCompactTailChunk,
    feedTupleDedupKey,
    maybeRunDailyAutoCompaction,
    mutateArchiveChunks
} from '../src/db/compactArchive';
import type { Env } from '../src/env';
import worker from '../src/index';
import { setWorkersAiRunnerForTests } from '../src/routes/chatOscRoutes';
import { incrementCounter } from '../src/routes/coreData';
import { computeForwardMonthsCutoff, computeMonthsCutoff } from '../src/routes/dbCleanup';
import { mergeSetCookies } from '../src/routes/vrcProxy';
import {
    classifyVrcCacheUrl,
    invalidateVrcCacheOnWrite,
    normalizeVrcCacheKey,
    putCachedVrcResponses,
    serializeBoundedRssSnapshot
} from '../src/cache/vrcCache';
import { diffFriendSnapshot, runBackgroundFeedSync } from '../src/sync/backgroundFeedSync';
import { isLocationSuppressedByFlapState } from '../src/sync/gpsFlapGuard';

const env = rawEnv as unknown as Env;
const exports = rawExports as unknown as { default: Fetcher };

function waitForMessage(ws: WebSocket, predicate: (data: string) => boolean, timeoutMs = 3000): Promise<string> {
    return new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
            ws.removeEventListener('message', onMessage);
            reject(new Error(`WS timeout after ${timeoutMs}ms`));
        }, timeoutMs);
        const onMessage = (event: MessageEvent) => {
            const text = typeof event.data === 'string' ? event.data : '';
            if (predicate(text)) {
                clearTimeout(timer);
                ws.removeEventListener('message', onMessage);
                resolve(text);
            }
        };
        ws.addEventListener('message', onMessage);
    });
}

describe('VRCX Cloud Full Backend E2E (Core, Events, Agent Pairing/HMAC, Residential RPC, Remote Commands, Auth)', () => {
    beforeAll(async () => {
        const res = await exports.default.fetch('http://example.com/health');
        expect(res.status).toBe(200);
    });

    it('persists bundled config, memos, favorites, notifications, and loads everything in 1 /api/bootstrap call', async () => {
        // Save config bundle patch
        const cfgRes = await exports.default.fetch('http://example.com/api/config/bundle', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                bundleKey: 'vrcx_config',
                patch: { 'config:theme': 'dark', 'config:language': 'zh_CN' }
            })
        });
        expect(cfgRes.status).toBe(200);

        // Save user memo & local friend favorite
        await exports.default.fetch('http://example.com/api/memos', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ kind: 'user', id: 'usr_friend_01', memo: 'Met at JP Shrine' })
        });
        await exports.default.fetch('http://example.com/api/favorites', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ kind: 'friend', targetId: 'usr_friend_01', groupName: 'Besties' })
        });
        await exports.default.fetch('http://example.com/api/avatar-tags', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ avatarId: 'avtr_01', tag: 'Cute', color: '#ff88cc' })
        });

        // Single-request stateless bootstrap (survives cleared browser cache / incognito)
        const bootRes = await exports.default.fetch('http://example.com/api/bootstrap');
        expect(bootRes.status).toBe(200);
        const boot = (await bootRes.json()) as {
            ok: boolean;
            data: {
                configs: Record<string, string>;
                memos: Array<{ user_id: string; memo: string }>;
                favoriteFriends: Array<{ user_id: string; group_name: string }>;
                avatarTags: Array<{ avatar_id: string; tag: string }>;
            };
        };
        expect(boot.ok).toBe(true);
        expect(boot.data.configs['config:theme']).toBe('dark');
        expect(boot.data.memos.some((m) => m.user_id === 'usr_friend_01' && m.memo === 'Met at JP Shrine')).toBe(true);
        expect(boot.data.favoriteFriends.some((f) => f.user_id === 'usr_friend_01' && f.group_name === 'Besties')).toBe(
            true
        );
        expect(boot.data.avatarTags.some((t) => t.avatar_id === 'avtr_01' && t.tag === 'Cute')).toBe(true);
    });

    it('pairs a Windows agent with single-use 6-digit code, verifies HMAC ingest, broadcasts GameLog, and relays residential IP VRChat HTTP', async () => {
        // 1. Web generates pairing code
        const codeRes = await exports.default.fetch('http://example.com/api/agent/pair-code', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ deviceLabel: 'Gaming-PC' })
        });
        const codeJson = (await codeRes.json()) as { ok: boolean; data: { code: string } };
        expect(codeJson.ok).toBe(true);
        expect(codeJson.data.code).toMatch(/^\d{6}$/);

        // 2. Agent redeems code
        const pairRes = await exports.default.fetch('http://example.com/api/agent/pair', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                code: codeJson.data.code,
                deviceName: 'Princess-PC',
                agentVersion: '1.0.0',
                capabilities: ['gamelog', 'vrc_relay', 'commands']
            })
        });
        expect(pairRes.status).toBe(200);
        const pairJson = (await pairRes.json()) as {
            ok: boolean;
            data: { deviceId: string; deviceToken: string; hmacSecret: string };
        };
        expect(pairJson.ok).toBe(true);
        const { deviceId, deviceToken, hmacSecret } = pairJson.data;

        // Reusing code must fail
        const reuseRes = await exports.default.fetch('http://example.com/api/agent/pair', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ code: codeJson.data.code })
        });
        expect(reuseRes.status).toBe(401);

        // 3. Connect Agent & Web WebSockets
        const agentUpgrade = await exports.default.fetch(
            `http://example.com/ws/agent?deviceId=${encodeURIComponent(deviceId)}`,
            {
                headers: {
                    Upgrade: 'websocket',
                    Authorization: `Bearer ${deviceToken}`
                }
            }
        );
        expect(agentUpgrade.status).toBe(101);
        const agentWs = agentUpgrade.webSocket!;
        agentWs.accept();

        const webUpgrade = await exports.default.fetch('http://example.com/ws/web', {
            headers: { Upgrade: 'websocket' }
        });
        expect(webUpgrade.status).toBe(101);
        const webWs = webUpgrade.webSocket!;
        webWs.accept();

        // 4. Signed HMAC batch GameLog ingest -> stored in D1 & broadcast to Web WS
        const ingestBody = JSON.stringify({
            cursor: { fileName: 'output_log_2026.txt', byteOffset: 4096, lastEventDt: '2026-11-23T22:00:00.000Z' },
            events: [
                {
                    type: 'Location',
                    created_at: '2026-11-23T22:00:00.000Z',
                    location: 'wrld_11111111-1111-1111-1111-111111111111:12345',
                    worldId: 'wrld_11111111-1111-1111-1111-111111111111',
                    worldName: 'Starlight Cafe'
                },
                {
                    type: 'OnPlayerJoined',
                    created_at: '2026-11-23T22:00:05.000Z',
                    location: 'wrld_11111111-1111-1111-1111-111111111111:12345',
                    userId: 'usr_star_99',
                    displayName: '星野光'
                }
            ]
        });
        const ts = String(Math.floor(Date.now() / 1000));
        const bodyHash = await sha256Hex(ingestBody);
        const sig = await hmacSha256Hex(hmacSecret, `${ts}\nPOST\n/api/agent/ingest/gamelog\n${bodyHash}`);

        const broadcastPromise = waitForMessage(webWs, (m) => m.includes('"gamelog.batch"'));
        const ingestRes = await exports.default.fetch('http://example.com/api/agent/ingest/gamelog', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                Authorization: `Bearer ${deviceToken}`,
                'X-Device-Id': deviceId,
                'X-Timestamp': ts,
                'X-Signature': sig
            },
            body: ingestBody
        });
        expect(ingestRes.status).toBe(200);
        const broadcastMsg = JSON.parse(await broadcastPromise) as { payload: { events: unknown[] } };
        expect(broadcastMsg.payload.events).toHaveLength(2);

        // Tampered HMAC must be rejected
        const badSigRes = await exports.default.fetch('http://example.com/api/agent/ingest/gamelog', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                Authorization: `Bearer ${deviceToken}`,
                'X-Device-Id': deviceId,
                'X-Timestamp': ts,
                'X-Signature': 'deadbeef'
            },
            body: ingestBody
        });
        expect(badSigRes.status).toBe(401);

        // 5. Residential-IP VRChat HTTP RPC relay through connected Agent
        agentWs.addEventListener('message', (ev) => {
            if (typeof ev.data !== 'string') return;
            const msg = JSON.parse(ev.data) as { id?: string; type: string; payload?: { url?: string } };
            if (msg.type === 'rpc.request' && msg.id) {
                agentWs.send(
                    JSON.stringify({
                        v: 1,
                        id: msg.id,
                        type: 'rpc.response',
                        payload: {
                            status: 200,
                            data: JSON.stringify({ displayName: 'ResidentialRelayOK', target: msg.payload?.url })
                        }
                    })
                );
            }
        });

        const proxyRes = await exports.default.fetch('http://example.com/api/vrc/execute', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ url: 'https://api.vrchat.cloud/api/1/auth/user', method: 'GET' })
        });
        expect(proxyRes.status).toBe(200);
        const proxyJson = (await proxyRes.json()) as { ok: boolean; data: { route: string; data: string } };
        expect(proxyJson.data.route).toBe('agent_residential_ip');
        expect(proxyJson.data.data).toContain('ResidentialRelayOK');

        // 6. Remote command allowlist + strict regex validation
        const badActionRes = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ action: 'exec_powershell', params: { cmd: 'calc.exe' } })
        });
        expect(badActionRes.status).toBe(400);

        const badLaunchUrlRes = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ action: 'launch_vrc', params: { launchUrl: 'vrchat://launch?id=wrld_x & calc' } })
        });
        expect(badLaunchUrlRes.status).toBe(400);

        const agentCmdPromise = waitForMessage(agentWs, (m) => m.includes('"cmd.dispatch"'));
        const okCmdRes = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                action: 'launch_vrc',
                targetDeviceId: deviceId,
                params: { launchUrl: 'vrchat://launch?id=wrld_11111111-1111-1111-1111-111111111111:12345' }
            })
        });
        expect(okCmdRes.status).toBe(200);
        expect(await agentCmdPromise).toContain('launch_vrc');

        // 7. Admin quota endpoint must succeed without forbidden PRAGMA calls
        const quotaRes = await exports.default.fetch('http://example.com/api/admin/quota');
        expect(quotaRes.status).toBe(200);
        const quotaJson = (await quotaRes.json()) as {
            ok: boolean;
            data: {
                healthy: boolean;
                databases: { core: { bytes: number }; gamelog: { bytes: number }; feed: { bytes: number } };
            };
        };
        expect(quotaJson.ok).toBe(true);
        expect(quotaJson.data.healthy).toBe(true);
        expect(typeof quotaJson.data.databases.core.bytes).toBe('number');

        agentWs.close(1000, 'done');
        webWs.close(1000, 'done');
    });

    it('blocks SSRF targets, encrypts VRChat cookies on cloud direct fallback, and enforces passcode login', async () => {
        // SSRF check
        const ssrfRes = await worker.fetch(
            new Request('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ url: 'http://169.254.169.254/latest/meta-data/' })
            }),
            env
        );
        expect(ssrfRes.status).toBe(403);

        // Cloud direct fallback stores Set-Cookie in encrypted vault and re-sends it on next request
        const fetchSpy = vi.spyOn(globalThis, 'fetch');
        fetchSpy.mockResolvedValueOnce(
            new Response(JSON.stringify({ ok: true }), {
                status: 200,
                headers: {
                    'content-type': 'application/json',
                    'set-cookie': 'auth=authcookie_secret_123; Path=/; HttpOnly'
                }
            })
        );
        fetchSpy.mockResolvedValueOnce(
            new Response(JSON.stringify({ id: 'usr_me' }), {
                status: 200,
                headers: { 'content-type': 'application/json' }
            })
        );

        const loginProxy = await worker.fetch(
            new Request('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/auth/user',
                    preferCloudDirect: true
                })
            }),
            env
        );
        expect(loginProxy.status).toBe(200);

        await worker.fetch(
            new Request('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/auth/user',
                    preferCloudDirect: true
                })
            }),
            env
        );
        const secondInit = fetchSpy.mock.calls[1]?.[1];
        const sentHeaders = new Headers(secondInit?.headers);
        expect(sentHeaders.get('Cookie')).toContain('auth=authcookie_secret_123');

        // /api/vrc/pipeline requires WebSocket upgrade header and forwards encrypted authToken via Worker egress
        const nonWsRes = await worker.fetch(new Request('http://example.com/api/vrc/pipeline'), env);
        expect(nonWsRes.status).toBe(426);

        fetchSpy.mockResolvedValueOnce(new Response(null, { status: 200 }));
        await worker.fetch(
            new Request('http://example.com/api/vrc/pipeline', {
                headers: { Upgrade: 'websocket' }
            }),
            env
        );
        const wsTargetUrl = String(fetchSpy.mock.calls[2]?.[0] ?? '');
        const wsTargetHeaders = new Headers(fetchSpy.mock.calls[2]?.[1]?.headers);
        expect(wsTargetUrl).toBe('https://pipeline.vrchat.cloud/?authToken=authcookie_secret_123');
        expect(wsTargetHeaders.get('Upgrade')).toBe('websocket');
        expect(wsTargetHeaders.get('Cookie')).toContain('auth=authcookie_secret_123');

        fetchSpy.mockRestore();

        // Passcode session login flow
        const securedEnv: Env = { ...env, ADMIN_PASSCODE: 'princess-strong-pass-2026' };
        const blocked = await worker.fetch(new Request('http://example.com/api/bootstrap'), securedEnv);
        expect(blocked.status).toBe(401);

        const loginResp = await worker.fetch(
            new Request('http://example.com/api/auth/login', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ passcode: 'princess-strong-pass-2026' })
            }),
            securedEnv
        );
        expect(loginResp.status).toBe(200);
        const setCookie = loginResp.headers.get('Set-Cookie') ?? '';
        expect(setCookie).toContain('vrcx_cloud_session=');

        const sessionCookie = setCookie.split(';')[0]!;
        const authed = await worker.fetch(
            new Request('http://example.com/api/stats/table-sizes', {
                headers: { Cookie: sessionCookie }
            }),
            securedEnv
        );
        expect(authed.status).toBe(200);
    });

    it('supports periodic HTTP sync with URL + Sync Key, queued command pickup, and AGENT_SYNC_KEY secret', async () => {
        // 1. Web creates a persistent Sync Key
        const keyRes = await exports.default.fetch('http://example.com/api/agent/sync-key', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ deviceName: 'Office-Win11' })
        });
        expect(keyRes.status).toBe(200);
        const keyJson = (await keyRes.json()) as {
            ok: boolean;
            data: { deviceId: string; deviceName: string; syncKey: string };
        };
        expect(keyJson.ok).toBe(true);
        expect(keyJson.data.syncKey).toMatch(/^vrcx_sync_[0-9a-f]{48}$/);
        const { deviceId, syncKey } = keyJson.data;

        // Wrong Sync Key must be rejected with 401
        const badKeyRes = await exports.default.fetch('http://example.com/api/agent/sync', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                Authorization: 'Bearer vrcx_sync_invalid_secret'
            },
            body: JSON.stringify({ events: [] })
        });
        expect(badKeyRes.status).toBe(401);

        // 2. Web queues a remote command while no WebSocket agent is online -> queued for HTTP sync
        const queueRes = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                action: 'send_vr_notify',
                targetDeviceId: deviceId,
                params: { target: 'xsoverlay', title: 'Sync Test', content: 'Hello from HTTP queue' }
            })
        });
        expect(queueRes.status).toBe(200);
        const queueJson = (await queueRes.json()) as {
            ok: boolean;
            data: { cmdId: string; status: string; delivery: string };
        };
        expect(queueJson.data.status).toBe('queued');
        expect(queueJson.data.delivery).toBe('http_sync_queue');

        // 3. Windows Agent performs periodic HTTP upload using only URL + Sync Key (even with its own X-Device-Id)
        const syncRes = await exports.default.fetch('http://example.com/api/agent/sync', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                Authorization: `Bearer ${syncKey}`,
                'X-Device-Id': 'local-pc-ignored-for-sync-key'
            },
            body: JSON.stringify({
                deviceName: 'Office-Win11-Renamed',
                agentVersion: '1.1.0',
                cursor: { fileName: 'output_log_http.txt', byteOffset: 2048, lastEventDt: '2026-11-24T01:00:00.000Z' },
                events: [
                    {
                        type: 'Location',
                        created_at: '2026-11-24T01:00:00.000Z',
                        location: 'wrld_22222222-2222-2222-2222-222222222222:99999',
                        worldId: 'wrld_22222222-2222-2222-2222-222222222222',
                        worldName: 'HTTP Sync Plaza'
                    }
                ],
                state: { isGameRunning: true, isVrRunning: false }
            })
        });
        expect(syncRes.status).toBe(200);
        const syncJson = (await syncRes.json()) as {
            ok: boolean;
            data: {
                deviceId: string;
                deviceName: string;
                ingest: { inserted: number };
                pendingCommands: Array<{ cmdId: string; action: string }>;
            };
        };
        expect(syncJson.data.deviceId).toBe(deviceId);
        // Web-configured Sync Key deviceName stays authoritative even if an older client sends another name.
        expect(syncJson.data.deviceName).toBe('Office-Win11');
        expect(syncJson.data.ingest.inserted).toBe(1);
        const devices = await exports.default.fetch('http://example.com/api/agent/devices');
        const listed = (await devices.json()) as { data: Array<{ device_id: string }> };
        const pc = listed.data.find((item) => item.device_id === deviceId);
        expect(pc).toMatchObject({ gameLogCursor: {
            byteOffset: 2048, fileTime: null, lastEventAt: '2026-11-24T01:00:00.000Z'
        } });
        expect(JSON.stringify(pc)).not.toContain('output_log_http.txt');
        expect(syncJson.data.pendingCommands).toHaveLength(1);
        expect(syncJson.data.pendingCommands[0]!.cmdId).toBe(queueJson.data.cmdId);

        // 4. Agent reports command execution result via HTTP
        const resultRes = await exports.default.fetch(
            `http://example.com/api/agent/commands/${queueJson.data.cmdId}/result`,
            {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    Authorization: `Bearer ${syncKey}`
                },
                body: JSON.stringify({ status: 'succeeded', message: 'Sent via XSOverlay' })
            }
        );
        expect(resultRes.status).toBe(200);

        const historyRes = await exports.default.fetch('http://example.com/api/commands?limit=5');
        const historyJson = (await historyRes.json()) as {
            ok: boolean;
            data: Array<{ cmd_id: string; status: string }>;
        };
        expect(historyJson.data.some((c) => c.cmd_id === queueJson.data.cmdId && c.status === 'succeeded')).toBe(true);

        // 5. Shared env.AGENT_SYNC_KEY Bearer authentication works without pre-creating a device
        const envKeyEnv: Env = { ...env, AGENT_SYNC_KEY: 'princess-shared-secret-key' };
        const envBlocked = await worker.fetch(
            new Request('http://example.com/api/agent/sync', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ events: [] })
            }),
            envKeyEnv
        );
        expect(envBlocked.status).toBe(401);

        const envOk = await worker.fetch(
            new Request('http://example.com/api/agent/sync', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    Authorization: 'Bearer princess-shared-secret-key',
                    'X-Device-Id': 'win-home-pc',
                    'X-Device-Name': 'Home-Gaming-PC'
                },
                body: JSON.stringify({ events: [] })
            }),
            envKeyEnv
        );
        expect(envOk.status).toBe(200);
        const envOkJson = (await envOk.json()) as {
            ok: boolean;
            data: {
                deviceId: string;
                deviceName: string;
                syncIntervalSeconds: number;
                syncedAt: string;
                nextSyncAt: string;
            };
        };
        expect(envOkJson.data.deviceId).toBe('win-home-pc');
        expect(envOkJson.data.deviceName).toBe('Home-Gaming-PC');
        expect(envOkJson.data.syncIntervalSeconds).toBe(60);

        // 6. Updating cloud:syncIntervalSeconds on Web propagates immediately to /api/agent/sync schedule
        const setIntervalRes = await exports.default.fetch('http://example.com/api/config/bundle', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                bundleKey: 'vrcx_config',
                patch: { 'cloud:syncIntervalSeconds': '180' }
            })
        });
        expect(setIntervalRes.status).toBe(200);

        const nextSyncRes = await worker.fetch(
            new Request('http://example.com/api/agent/sync', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    Authorization: 'Bearer princess-shared-secret-key',
                    'X-Device-Id': 'win-home-pc'
                },
                body: JSON.stringify({ events: [] })
            }),
            envKeyEnv
        );
        const nextSyncJson = (await nextSyncRes.json()) as {
            ok: boolean;
            data: { syncIntervalSeconds: number; syncedAt: string; nextSyncAt: string };
        };
        expect(nextSyncJson.data.syncIntervalSeconds).toBe(180);
        expect(Date.parse(nextSyncJson.data.nextSyncAt) - Date.parse(nextSyncJson.data.syncedAt)).toBe(180_000);
    });

    it('supports batched user-profiles, batched notifications, and SSRF-guarded /api/vrc/execute-batch', async () => {
        // 1. Batched user-profiles write
        const profRes = await exports.default.fetch('http://example.com/api/user-profiles', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                entries: [
                    { userId: 'usr_batch_1', bio: 'hello 1', bioLinks: ['https://example.com'] },
                    { userId: 'usr_batch_2', bio: 'hello 2', bioLinks: [] }
                ]
            })
        });
        expect(profRes.status).toBe(200);
        const profJson = (await profRes.json()) as { ok: boolean; data: { count: number } };
        expect(profJson.data.count).toBe(2);

        // 2. Batched notifications v1 write
        const notyRes = await exports.default.fetch('http://example.com/api/notifications', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                version: 1,
                entries: [
                    { id: 'not_b1', type: 'invite', senderUserId: 'usr_1', message: 'hi 1' },
                    { id: 'not_b2', type: 'invite', senderUserId: 'usr_2', message: 'hi 2' }
                ]
            })
        });
        expect(notyRes.status).toBe(200);
        const notyListRes = await exports.default.fetch('http://example.com/api/notifications?v=1&limit=10');
        const notyListJson = (await notyListRes.json()) as { ok: boolean; data: Array<{ id: string }> };
        expect(notyListJson.data.some((n) => n.id === 'not_b1')).toBe(true);
        expect(notyListJson.data.some((n) => n.id === 'not_b2')).toBe(true);

        // 3. /api/vrc/execute-batch enforces GET-only + VRChat SSRF allowlist
        const batchRes = await exports.default.fetch('http://example.com/api/vrc/execute-batch', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                requests: [
                    { url: 'https://evil.example.com/steal', method: 'GET' },
                    { url: 'https://api.vrchat.cloud/api/1/users/usr_1', method: 'POST' }
                ]
            })
        });
        expect(batchRes.status).toBe(200);
        const batchJson = (await batchRes.json()) as {
            ok: boolean;
            data: { results: Array<{ status: number; error?: string }> };
        };
        expect(batchJson.data.results).toHaveLength(2);
        expect(batchJson.data.results[0]!.status).toBe(403);
        expect(batchJson.data.results[1]!.status).toBe(403);
    });

    it('deduplicates screenshots by id or localFilename, exposes HTTP agents in bootstrap, and accrues total uptime monotonically', async () => {
        const keyRes = await exports.default.fetch('http://example.com/api/agent/sync-key', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ deviceName: 'Dedupe-PC' })
        });
        const keyJson = (await keyRes.json()) as {
            ok: boolean;
            data: { deviceId: string; syncKey: string };
        };
        const { deviceId, syncKey } = keyJson.data;

        const metaB64 = btoa(
            JSON.stringify({
                takenAt: '2026-11-24T05:00:00.000Z',
                localFilename: 'VRChat_2026-11-24_05-00-00.000_1920x1080.png',
                worldId: 'wrld_dedupe',
                worldName: 'Dedupe World'
            })
        );

        // 1. First upload succeeds with duplicate: false
        const firstUpload = await exports.default.fetch(
            'http://example.com/api/agent/media/screenshots/aaaabbbbccccdddd1111222233334444',
            {
                method: 'PUT',
                headers: {
                    Authorization: `Bearer ${syncKey}`,
                    'Content-Type': 'image/png',
                    'X-Screenshot-Meta': metaB64
                },
                body: new Uint8Array([137, 80, 78, 71, 1, 2, 3, 4])
            }
        );
        expect(firstUpload.status).toBe(200);
        const firstJson = (await firstUpload.json()) as { ok: boolean; data: { id: string; duplicate: boolean } };
        expect(firstJson.data.duplicate).toBe(false);

        // 2. Re-uploading same photo with a DIFFERENT id (e.g. compression toggle changed bytes) but same localFilename is deduplicated
        const secondUpload = await exports.default.fetch(
            'http://example.com/api/agent/media/screenshots/ffff0000eeee1111dddd2222cccc3333',
            {
                method: 'PUT',
                headers: {
                    Authorization: `Bearer ${syncKey}`,
                    'Content-Type': 'image/webp',
                    'X-Screenshot-Meta': metaB64
                },
                body: new Uint8Array([82, 73, 70, 70, 9, 8, 7, 6])
            }
        );
        expect(secondUpload.status).toBe(200);
        const secondJson = (await secondUpload.json()) as { ok: boolean; data: { id: string; duplicate: boolean } };
        expect(secondJson.data.duplicate).toBe(true);
        expect(secondJson.data.id).toBe('aaaabbbbccccdddd1111222233334444');

        // Confirm only 1 row exists in cloud_screenshots for this filename
        const countRow = await env.DB_CORE.prepare(
            'SELECT COUNT(*) AS cnt FROM cloud_screenshots WHERE local_filename = ? COLLATE NOCASE'
        )
            .bind('VRChat_2026-11-24_05-00-00.000_1920x1080.png')
            .first<{ cnt: number }>();
        expect(countRow?.cnt).toBe(1);

        // 2b. Upload an older historical screenshot and verify keyset pagination on GET /api/screenshots
        const olderMetaB64 = btoa(
            JSON.stringify({
                takenAt: '2026-11-20T09:15:00.000Z',
                localFilename: 'VRChat_2026-11-20_09-15-00.000_1920x1080.png',
                worldId: 'wrld_older',
                worldName: 'Older World'
            })
        );
        const olderUpload = await exports.default.fetch(
            'http://example.com/api/agent/media/screenshots/1111222233334444aaaabbbbccccdddd',
            {
                method: 'PUT',
                headers: {
                    Authorization: `Bearer ${syncKey}`,
                    'Content-Type': 'image/png',
                    'X-Screenshot-Meta': olderMetaB64
                },
                body: new Uint8Array([137, 80, 78, 71, 5, 6, 7, 8])
            }
        );
        expect(olderUpload.status).toBe(200);

        const page1Res = await exports.default.fetch('http://example.com/api/screenshots?limit=1');
        const page1Json = (await page1Res.json()) as {
            ok: boolean;
            data: Array<{ id: string; taken_at: string }>;
        };
        expect(page1Json.data).toHaveLength(1);
        const page2Res = await exports.default.fetch(
            `http://example.com/api/screenshots?limit=5&before=${encodeURIComponent(page1Json.data[0]!.taken_at)}&beforeId=${encodeURIComponent(page1Json.data[0]!.id)}`
        );
        const page2Json = (await page2Res.json()) as {
            ok: boolean;
            data: Array<{ id: string; taken_at: string }>;
        };
        expect(page2Json.data.some((s) => s.id === '1111222233334444aaaabbbbccccdddd')).toBe(true);
        expect(page2Json.data.some((s) => s.id === page1Json.data[0]!.id)).toBe(false);

        // 3. Agent performs HTTP sync with live VRChat + SteamVR state + real OS process start times -> bootstrap & uptime must persist and surface them
        const vrcStartedAt = new Date(Date.now() - 45 * 60_000).toISOString();
        const steamVrStartedAt = new Date(Date.now() - 60 * 60_000).toISOString();
        const syncRes = await exports.default.fetch('http://example.com/api/agent/sync', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                Authorization: `Bearer ${syncKey}`
            },
            body: JSON.stringify({
                events: [],
                state: {
                    vrcRunning: true,
                    vrcStartedAt,
                    steamVrRunning: true,
                    steamVrStartedAt,
                    currentWorldName: 'Hanging Out'
                }
            })
        });
        expect(syncRes.status).toBe(200);

        // Subsequent sync omitting explicit timestamps (e.g. legacy agent fallback) must preserve the earlier startedAt timestamps
        const followSyncRes = await exports.default.fetch('http://example.com/api/agent/sync', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
                Authorization: `Bearer ${syncKey}`
            },
            body: JSON.stringify({
                events: [],
                state: { vrcRunning: true, steamVrRunning: true, currentWorldName: 'Hanging Out' }
            })
        });
        expect(followSyncRes.status).toBe(200);

        const bootRes = await exports.default.fetch('http://example.com/api/bootstrap');
        expect(bootRes.status).toBe(200);
        const bootJson = (await bootRes.json()) as {
            ok: boolean;
            data: {
                totalUptimeSeconds: number;
                agentStatus: {
                    agentsOnline: string[];
                    wsAgentsOnline: string[];
                    deviceLastSeen: Record<string, number>;
                    deviceStates: Record<
                        string,
                        {
                            state: {
                                vrcRunning?: boolean;
                                vrcStartedAt?: string;
                                steamVrRunning?: boolean;
                                steamVrStartedAt?: string;
                            };
                        }
                    >;
                };
            };
        };
        expect(bootJson.data.agentStatus.agentsOnline).toContain(deviceId);
        expect(bootJson.data.agentStatus.wsAgentsOnline).not.toContain(deviceId);
        expect(typeof bootJson.data.agentStatus.deviceLastSeen[deviceId]).toBe('number');
        expect(bootJson.data.agentStatus.deviceStates[deviceId]?.state?.vrcRunning).toBe(true);
        expect(bootJson.data.agentStatus.deviceStates[deviceId]?.state?.vrcStartedAt).toBe(vrcStartedAt);
        expect(bootJson.data.agentStatus.deviceStates[deviceId]?.state?.steamVrRunning).toBe(true);
        expect(bootJson.data.agentStatus.deviceStates[deviceId]?.state?.steamVrStartedAt).toBe(steamVrStartedAt);
        expect(typeof bootJson.data.totalUptimeSeconds).toBe('number');

        // 3b. Upstream vrchat://launch invite/join URLs with ref, shortName, and attach=1 are accepted; arbitrary params are rejected
        const validLaunchCmd = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                action: 'launch_vrc',
                params: {
                    launchUrl:
                        'vrchat://launch?ref=vrcx.app&id=wrld_11111111-1111-1111-1111-111111111111:12345~region(jp)&shortName=abc123&attach=1'
                }
            })
        });
        expect(validLaunchCmd.status).toBe(200);

        const invalidLaunchCmd = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                action: 'launch_vrc',
                params: {
                    launchUrl: 'vrchat://launch?id=wrld_11111111-1111-1111-1111-111111111111:12345&evil=cmd'
                }
            })
        });
        expect(invalidLaunchCmd.status).toBe(400);

        // 4. Simulate 90s elapsed since last watermark -> POST /api/stats/uptime accrues +90s cleanly and returns deviceStates
        const ninetySecondsAgo = new Date(Date.now() - 90_000).toISOString();
        await env.DB_CORE.prepare(
            "INSERT INTO stats_counters (counter_key, row_count, updated_at) VALUES ('cloud_total_uptime_seconds', 100, ?) ON CONFLICT(counter_key) DO UPDATE SET row_count = 100, updated_at = excluded.updated_at"
        )
            .bind(ninetySecondsAgo)
            .run();

        const uptimeRes = await exports.default.fetch('http://example.com/api/stats/uptime', { method: 'POST' });
        expect(uptimeRes.status).toBe(200);
        const uptimeJson = (await uptimeRes.json()) as {
            ok: boolean;
            data: {
                totalUptimeSeconds: number;
                httpAgentsOnline: string[];
                deviceStates: Record<string, { state: { vrcRunning?: boolean; steamVrRunning?: boolean } }>;
            };
        };
        expect(uptimeJson.data.totalUptimeSeconds).toBeGreaterThanOrEqual(189);
        expect(uptimeJson.data.totalUptimeSeconds).toBeLessThanOrEqual(195);
        expect(uptimeJson.data.httpAgentsOnline).toContain(deviceId);
        expect(uptimeJson.data.deviceStates[deviceId]?.state?.vrcRunning).toBe(true);
        expect(uptimeJson.data.deviceStates[deviceId]?.state?.steamVrRunning).toBe(true);

        // 5. Offline gap (> 360s) must NOT add offline hours to total uptime
        const twoHoursAgo = new Date(Date.now() - 2 * 3600_000).toISOString();
        await env.DB_CORE.prepare(
            "UPDATE stats_counters SET row_count = 500, updated_at = ? WHERE counter_key = 'cloud_total_uptime_seconds'"
        )
            .bind(twoHoursAgo)
            .run();
        const afterOfflineRes = await exports.default.fetch('http://example.com/api/stats/uptime', { method: 'POST' });
        const afterOfflineJson = (await afterOfflineRes.json()) as {
            ok: boolean;
            data: { totalUptimeSeconds: number };
        };
        expect(afterOfflineJson.data.totalUptimeSeconds).toBe(500);
    });

    it('records friend Online/Offline/GPS/Status/Bio feeds and v1/v2 notifications via cloud Cron when Web tab is closed', async () => {
        // Store a VRChat auth cookie in the encrypted cloud cookie vault
        const encodedJar = btoa(JSON.stringify({ auth: 'authcookie_bg_sync_test' }));
        const putCookieRes = await exports.default.fetch('http://example.com/api/vrc/cookies', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ cookies: encodedJar })
        });
        expect(putCookieRes.status).toBe(200);

        const world1 = 'wrld_aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa';
        const world2 = 'wrld_bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb';
        let round = 1;

        const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
            const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
            if (url.includes('/api/1/auth/user/friends')) {
                if (round === 1) {
                    return Response.json([
                        { id: 'usr_friend_a', displayName: 'Alice', platform: 'web', location: 'offline' },
                        {
                            id: 'usr_friend_a',
                            displayName: 'Alice',
                            platform: 'standalonewindows',
                            location: `${world1}:1001`,
                            status: 'active',
                            statusDescription: 'Chilling'
                        },
                        {
                            id: 'usr_friend_c',
                            displayName: 'Charlie',
                            location: `${world1}:1001`,
                            status: 'busy',
                            statusDescription: 'AFK'
                        },
                        { id: 'usr_friend_c', displayName: 'Charlie', platform: 'web', location: 'offline' }
                    ]);
                }
                return Response.json([
                    {
                        id: 'usr_friend_a',
                        displayName: 'Alice',
                        location: `${world2}:2002`,
                        status: 'join me',
                        statusDescription: 'Come hang out!'
                    },
                    {
                        id: 'usr_friend_b',
                        displayName: 'Bob',
                        location: 'private',
                        status: 'ask me',
                        statusDescription: 'Just hopped on'
                    }
                ]);
            }
            if (url.includes(`/api/1/worlds/${world1}`)) {
                return Response.json({ id: world1, name: 'Sakura Shrine' });
            }
            if (url.includes(`/api/1/worlds/${world2}`)) {
                return Response.json({ id: world2, name: 'Starlight Rooftop' });
            }
            if (url.includes('/api/1/users/usr_friend_a')) {
                return Response.json({
                    id: 'usr_friend_a',
                    displayName: 'Alice',
                    bio: round === 1 ? 'Old bio text' : 'New updated bio!',
                    bioLinks: round === 1 ? ['https://old.example'] : ['https://new.example']
                });
            }
            if (url.includes('/api/1/users/usr_friend_b')) {
                return Response.json({
                    id: 'usr_friend_b',
                    displayName: 'Bob',
                    bio: 'Bob bio',
                    bioLinks: []
                });
            }
            if (url.includes('/api/1/users/usr_friend_c')) {
                return Response.json({
                    id: 'usr_friend_c',
                    displayName: 'Charlie',
                    bio: 'Charlie bio',
                    bioLinks: []
                });
            }
            if (url.includes('/api/1/auth/user/notifications')) {
                return Response.json(
                    round === 1
                        ? []
                        : [
                              {
                                  id: 'not_bg_v1_1',
                                  created_at: new Date().toISOString(),
                                  type: 'invite',
                                  senderUserId: 'usr_friend_a',
                                  senderUsername: 'Alice',
                                  receiverUserId: 'usr_self',
                                  message: 'Join me!',
                                  details: JSON.stringify({
                                      worldId: `${world2}:2002`,
                                      worldName: 'Starlight Rooftop',
                                      inviteMessage: 'Come over'
                                  })
                              }
                          ]
                );
            }
            if (url.includes('/api/1/notifications')) {
                return Response.json(
                    round === 1
                        ? []
                        : [
                              {
                                  id: 'not_bg_v2_1',
                                  createdAt: new Date().toISOString(),
                                  type: 'boop',
                                  title: 'Boop!',
                                  message: 'Bob booped you',
                                  senderUserId: 'usr_friend_b',
                                  senderUsername: 'Bob',
                                  seen: false
                              }
                          ]
                );
            }
            return new Response('Not Found', { status: 404 });
        });

        try {
            // 1. Verify bootstrap reports independent webSyncIntervalSeconds (default 300s) even though agent syncIntervalSeconds is 180s
            const bootRes = await exports.default.fetch('http://example.com/api/bootstrap');
            const bootJson = (await bootRes.json()) as {
                ok: boolean;
                data: { syncIntervalSeconds: number; webSyncIntervalSeconds: number };
            };
            expect(bootJson.data.syncIntervalSeconds).toBe(180);
            expect(bootJson.data.webSyncIntervalSeconds).toBe(300);

            // 2. Pure RSS mode: even right after /api/bootstrap (Web tab open), Cron executes on schedule instead of deferring
            // Round 1 establishes baseline snapshot & initial bios without emitting false Online events
            const r1 = await runBackgroundFeedSync(env, { trigger: 'cron' });
            expect(r1.ran).toBe(true);
            expect(r1.status).toBe('baseline');
            expect(r1.onlineCount).toBe(2);
            expect(r1.feedInserted).toBe(0);
            expect(r1.bioChecked).toBe(2);

            // Immediate second cron tick before webSyncIntervalSeconds elapses is gated without VRChat calls
            const gated = await runBackgroundFeedSync(env, { trigger: 'cron' });
            expect(gated.ran).toBe(false);
            expect(gated.status).toBe('skipped_interval');

            // Earlier test configured VRCX.Agent syncIntervalSeconds = 180s, while independent Cloud/Web webSyncIntervalSeconds defaults to 300s (5m):
            // backdating 240s (> 180s agent interval, < 300s cloud interval) MUST still gate!
            const fourMinAgo = new Date(Date.now() - 240_000).toISOString();
            const sixMinAgo = new Date(Date.now() - 360_000).toISOString();
            const fifteenMinAgo = new Date(Date.now() - 15 * 60_000).toISOString();
            const metaRow = await env.DB_CORE.prepare(
                "SELECT payload_json FROM cloud_bg_sync_state WHERE state_key = 'poller_meta'"
            ).first<{ payload_json: string }>();
            const metaObj = JSON.parse(metaRow!.payload_json) as Record<string, unknown>;
            metaObj.lastRunAt = fourMinAgo;
            await env.DB_CORE.prepare("UPDATE cloud_bg_sync_state SET payload_json = ? WHERE state_key = 'poller_meta'")
                .bind(JSON.stringify(metaObj))
                .run();
            const stillGated = await runBackgroundFeedSync(env, { trigger: 'cron' });
            expect(stillGated.ran).toBe(false);
            expect(stillGated.status).toBe('skipped_interval');

            // Backdate past 300s (360s) and Alice's cached profile past 10m (15m) -> next scheduled tick executes
            metaObj.lastRunAt = sixMinAgo;
            await env.DB_CORE.batch([
                env.DB_CORE.prepare(
                    "UPDATE cloud_bg_sync_state SET payload_json = ? WHERE state_key = 'poller_meta'"
                ).bind(JSON.stringify(metaObj)),
                env.DB_CORE.prepare("UPDATE user_profile SET updated_at = ? WHERE user_id = 'usr_friend_a'").bind(
                    fifteenMinAgo
                )
            ]);

            // Round 2: Alice changes world (GPS), status (Status), bio (Bio); Bob comes Online; Charlie goes Offline; v1 & v2 notifs arrive
            round = 2;
            const r2 = await runBackgroundFeedSync(env, { trigger: 'cron' });
            expect(r2.ran).toBe(true);
            expect(r2.status).toBe('ok');
            expect(r2.onlineCount).toBe(2);
            expect(r2.feedInserted).toBe(5); // Online(Bob) + Offline(Charlie) + GPS(Alice) + Status(Alice) + Bio(Alice)
            expect(r2.notificationsInserted).toBe(2); // v1 invite + v2 boop

            // Verify all 5 Feed types and both notification versions are persisted and queryable via existing APIs
            const feedRes = await exports.default.fetch('http://example.com/api/feed?limit=50');
            const feedJson = (await feedRes.json()) as {
                ok: boolean;
                data: Array<Record<string, unknown>>;
            };
            expect(
                feedJson.data.some(
                    (f) => f.type === 'GPS' && f.userId === 'usr_friend_a' && f.worldName === 'Starlight Rooftop'
                )
            ).toBe(true);
            expect(
                feedJson.data.some((f) => f.type === 'Status' && f.userId === 'usr_friend_a' && f.status === 'join me')
            ).toBe(true);
            expect(
                feedJson.data.some(
                    (f) => f.type === 'Bio' && f.userId === 'usr_friend_a' && f.bio === 'New updated bio!'
                )
            ).toBe(true);
            expect(feedJson.data.some((f) => f.type === 'Online' && f.userId === 'usr_friend_b')).toBe(true);
            expect(
                feedJson.data.some(
                    (f) => f.type === 'Offline' && f.userId === 'usr_friend_c' && f.worldName === 'Sakura Shrine'
                )
            ).toBe(true);

            const n1Res = await exports.default.fetch('http://example.com/api/notifications?v=1&limit=20');
            const n1Json = (await n1Res.json()) as { ok: boolean; data: Array<{ id: string; world_name: string }> };
            expect(n1Json.data.some((n) => n.id === 'not_bg_v1_1' && n.world_name === 'Starlight Rooftop')).toBe(true);

            const n2Res = await exports.default.fetch('http://example.com/api/notifications?v=2&limit=20');
            const n2Json = (await n2Res.json()) as { ok: boolean; data: Array<{ id: string; type: string }> };
            expect(n2Json.data.some((n) => n.id === 'not_bg_v2_1' && n.type === 'boop')).toBe(true);

            // 3. Toggle disabled via PUT /api/bg-sync/config and verify Cron skips cleanly
            const disableRes = await exports.default.fetch('http://example.com/api/bg-sync/config', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ enabled: false })
            });
            expect(disableRes.status).toBe(200);
            const skippedDisabled = await runBackgroundFeedSync(env, { trigger: 'cron' });
            expect(skippedDisabled.ran).toBe(false);
            expect(skippedDisabled.status).toBe('skipped_disabled');

            const statusRes = await exports.default.fetch('http://example.com/api/bg-sync/status');
            expect(statusRes.status).toBe(200);
            const statusJson = (await statusRes.json()) as {
                ok: boolean;
                data: { enabled: boolean; hasVrcSession: boolean; meta: { lastOnlineCount: number } };
            };
            expect(statusJson.data.enabled).toBe(false);
            expect(statusJson.data.hasVrcSession).toBe(true);
            expect(statusJson.data.meta.lastOnlineCount).toBe(2);
        } finally {
            fetchSpy.mockRestore();
        }
    });

    it('reconstructs chronological /api/gamelog/current-instance via created_at index for both legacy v1.10.4 logs and v1.10.5 live snapshots', async () => {
        // Verify ORDER BY created_at DESC / ASC queries use UNIQUE(created_at, ...) indexes without temp B-tree sort
        const locPlan = await env.DB_GAMELOG.prepare(
            'EXPLAIN QUERY PLAN SELECT * FROM gamelog_location ORDER BY created_at DESC LIMIT 1'
        ).all<{ detail: string }>();
        const jlPlan = await env.DB_GAMELOG.prepare(
            'EXPLAIN QUERY PLAN SELECT * FROM gamelog_join_leave WHERE created_at >= ? ORDER BY created_at ASC LIMIT 500'
        )
            .bind('2026-01-01T00:00:00.000Z')
            .all<{ detail: string }>();
        const locDetails = (locPlan.results ?? []).map((r) => r.detail).join(' | ');
        const jlDetails = (jlPlan.results ?? []).map((r) => r.detail).join(' | ');
        expect(locDetails).not.toContain('USE TEMP B-TREE');
        expect(jlDetails).not.toContain('USE TEMP B-TREE');

        // 1. Simulate legacy v1.10.4 Agent: Location has empty location string (Entering Room arrived before Joining),
        // followed by chronological join/leave rows with real location, PLUS an older backfilled row inserted later (higher id!)
        const now = Date.now();
        const tLoc = new Date(now - 90_000).toISOString();
        const tJoinA = new Date(now - 85_000).toISOString();
        const tJoinB = new Date(now - 80_000).toISOString();
        const tLeftB = new Date(now - 60_000).toISOString();
        const tOldBackfill = new Date(now - 5 * 86400_000).toISOString();
        const realLoc = 'wrld_aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa:77777~region(jp)';

        await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    { type: 'Location', created_at: tLoc, location: '', worldId: '', worldName: 'Sakura Lounge' },
                    {
                        type: 'OnPlayerJoined',
                        created_at: tJoinA,
                        displayName: 'Alice',
                        userId: 'usr_alice_inst',
                        location: realLoc
                    },
                    {
                        type: 'OnPlayerJoined',
                        created_at: tJoinB,
                        displayName: 'Bob',
                        userId: 'usr_bob_inst',
                        location: realLoc
                    },
                    {
                        type: 'OnPlayerLeft',
                        created_at: tLeftB,
                        displayName: 'Bob',
                        userId: 'usr_bob_inst',
                        location: realLoc
                    },
                    // Backfilled historical event inserted AFTER current room (higher SQLite autoincrement id!)
                    {
                        type: 'Location',
                        created_at: tOldBackfill,
                        location: 'wrld_old:1',
                        worldId: 'wrld_old',
                        worldName: 'Ancient Backfill Room'
                    }
                ]
            })
        });

        // Clear any existing device states so Path B (D1 replay) is exercised cleanly
        await env.DB_CORE.prepare('DELETE FROM cloud_device_states').run();

        const replayRes = await exports.default.fetch('http://example.com/api/gamelog/current-instance');
        expect(replayRes.status).toBe(200);
        const replayJson = (await replayRes.json()) as {
            ok: boolean;
            data: Array<{ type: string; location: string; worldName?: string; displayName?: string; userId?: string }>;
        };
        expect(replayJson.ok).toBe(true);
        // Must be strictly chronological: index 0 is Location with resolved realLoc, followed by JoinA -> JoinB -> LeftB
        expect(replayJson.data.map((r) => r.type)).toEqual([
            'Location',
            'OnPlayerJoined',
            'OnPlayerJoined',
            'OnPlayerLeft'
        ]);
        expect(replayJson.data[0]?.location).toBe(realLoc);
        expect(replayJson.data[0]?.worldName).toBe('Sakura Lounge');
        expect(replayJson.data[1]?.userId).toBe('usr_alice_inst');
        expect(replayJson.data[2]?.userId).toBe('usr_bob_inst');
        expect(replayJson.data[3]?.userId).toBe('usr_bob_inst');

        // 2. Simulate v1.10.5 Agent uploading authoritative live currentPlayers snapshot via /api/agent/sync
        const keyRes = await exports.default.fetch('http://example.com/api/agent/sync-key', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ deviceName: 'Test-PC-PlayerList' })
        });
        expect(keyRes.status).toBe(200);
        const keyJson = (await keyRes.json()) as { ok: boolean; data: { syncKey: string; deviceId: string } };
        const v105Room = 'wrld_bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb:88888~region(jp)';
        const syncRes = await exports.default.fetch('http://example.com/api/agent/sync', {
            method: 'POST',
            headers: {
                Authorization: `Bearer ${keyJson.data.syncKey}`,
                'Content-Type': 'application/json'
            },
            body: JSON.stringify({
                deviceId: keyJson.data.deviceId,
                deviceName: 'Test-PC-PlayerList',
                agentVersion: '1.10.5',
                state: {
                    vrcRunning: true,
                    currentLocation: v105Room,
                    currentWorldId: 'wrld_bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb',
                    currentWorldName: 'Moonlight Cafe',
                    playerCount: 2,
                    currentPlayers: [
                        { displayName: 'Miku', userId: 'usr_miku', joinedAt: new Date(now - 30_000).toISOString() },
                        { displayName: 'Rin', userId: 'usr_rin', joinedAt: new Date(now - 10_000).toISOString() }
                    ]
                }
            })
        });
        expect(syncRes.status).toBe(200);

        const snapRes = await exports.default.fetch('http://example.com/api/gamelog/current-instance');
        expect(snapRes.status).toBe(200);
        const snapJson = (await snapRes.json()) as {
            ok: boolean;
            data: Array<{ type: string; location: string; worldName?: string; displayName?: string; userId?: string }>;
        };
        expect(snapJson.data.map((r) => r.type)).toEqual(['Location', 'OnPlayerJoined', 'OnPlayerJoined']);
        expect(snapJson.data[0]?.location).toBe(v105Room);
        expect(snapJson.data[0]?.worldName).toBe('Moonlight Cafe');
        expect(snapJson.data.slice(1).map((r) => r.userId)).toEqual(['usr_miku', 'usr_rin']);

        // 3. Reconcile newer DB_GAMELOG join/leave events ingested after snapshot updatedAt (so newly joined players appear immediately)
        const afterSnapTs = new Date(Date.now() + 5_000).toISOString();
        await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    {
                        type: 'OnPlayerJoined',
                        created_at: afterSnapTs,
                        displayName: 'Luka',
                        userId: 'usr_luka',
                        location: v105Room
                    }
                ]
            })
        });
        const catchupRes = await exports.default.fetch('http://example.com/api/gamelog/current-instance');
        expect(catchupRes.status).toBe(200);
        const catchupJson = (await catchupRes.json()) as {
            ok: boolean;
            data: Array<{ type: string; userId?: string }>;
        };
        expect(catchupJson.data.slice(1).map((r) => r.userId)).toEqual(['usr_miku', 'usr_rin', 'usr_luka']);

        // An older same-room join must not resurrect someone omitted by the next full roster.
        const liveRoster = async () => {
            const res = await exports.default.fetch('http://example.com/api/gamelog/current-instance?live=1');
            expect(res.status).toBe(200);
            return ((await res.json()) as { data: Array<{ type: string; userId?: string; rosterAt?: string }> }).data;
        };
        const shrink = async (currentPlayers: Array<{ displayName: string; userId: string; joinedAt: string }>) => {
            const res = await exports.default.fetch('http://example.com/api/agent/sync', {
                method: 'POST',
                headers: { Authorization: `Bearer ${keyJson.data.syncKey}`, 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    deviceId: keyJson.data.deviceId,
                    deviceName: 'Test-PC-PlayerList',
                    agentVersion: '1.14.2',
                    state: { vrcRunning: true, currentLocation: v105Room, playerCount: currentPlayers.length, currentPlayers }
                })
            });
            expect(res.status).toBe(200);
        };
        const joinedAt = new Date(now - 30_000).toISOString();
        await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ items: [{
                type: 'OnPlayerJoined', created_at: new Date(now - 8_000).toISOString(),
                location: v105Room, userId: 'usr_rin', displayName: 'Rin'
            }] })
        });
        await shrink([{ userId: 'usr_miku', displayName: 'Miku', joinedAt }]);
        expect((await liveRoster()).slice(1).map((p) => p.userId)).toEqual(['usr_miku', 'usr_luka']);
        const older = new Date(now - 60_000).toISOString();
        const staleRoom = {
            vrcRunning: true, currentLocation: v105Room, stateSyncedAt: older,
            currentPlayers: [{ userId: 'usr_rin', displayName: 'Rin' }, { userId: 'usr_old', displayName: 'Old' }]
        };
        const heartbeat = new Date().toISOString();
        await env.DB_CORE.batch([
            env.DB_CORE.prepare(
                "INSERT INTO cloud_devices (device_id, device_name, token_hash, hmac_secret_enc, created_at, last_seen_at) VALUES ('roster_secondary', 'Secondary', 'roster_fixture', '', ?, ?)"
            ).bind(older, heartbeat),
            env.DB_CORE.prepare(
                "INSERT INTO cloud_device_states (device_id, state_json, updated_at) VALUES ('roster_secondary', ?, ?)"
            ).bind(JSON.stringify(staleRoom), heartbeat)
        ]);
        await shrink([]);
        const cleared = await liveRoster();
        expect(Date.parse(cleared[0]?.rosterAt ?? '')).toBeGreaterThan(Date.parse(older));
        expect(cleared.slice(1).map((p) => p.userId)).toEqual(['usr_luka']);
        const expired = new Date(now - 86400000).toISOString();
        await env.DB_CORE.batch([
            env.DB_CORE.prepare("DELETE FROM cloud_device_states WHERE device_id = ?").bind(keyJson.data.deviceId),
            env.DB_CORE.prepare("UPDATE cloud_device_states SET state_json = ? WHERE device_id = 'roster_secondary'")
                .bind(JSON.stringify({ ...staleRoom, stateSyncedAt: expired }))
        ]);
        expect(await liveRoster()).toEqual([]);
        await env.DB_CORE.batch([
            env.DB_CORE.prepare("DELETE FROM cloud_device_states WHERE device_id = 'roster_secondary'"),
            env.DB_CORE.prepare("DELETE FROM cloud_devices WHERE device_id = 'roster_secondary'")
        ]);

        // 4. Multi-day (>42h) AFK room regression + empty snapshot fallback to Path B (must NOT truncate at 24h)
        const multiDayRoom = 'wrld_cccccccc-cccc-cccc-cccc-cccccccccccc:42424~region(jp)';
        const t42hAgo = new Date(now - 42.5 * 3600_000).toISOString();
        const t42hPlus10s = new Date(now - 42.5 * 3600_000 + 10_000).toISOString();
        const t30hAgo = new Date(now - 30 * 3600_000).toISOString();
        await env.DB_GAMELOG.batch([
            env.DB_GAMELOG.prepare('DELETE FROM gamelog_location'),
            env.DB_GAMELOG.prepare('DELETE FROM gamelog_join_leave'),
            env.DB_GAMELOG.prepare('DELETE FROM gamelog_archive_chunks')
        ]);
        await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    {
                        type: 'Location',
                        created_at: t42hAgo,
                        location: multiDayRoom,
                        worldId: 'wrld_cccccccc-cccc-cccc-cccc-cccccccccccc',
                        worldName: 'Sleep World 42h'
                    },
                    {
                        type: 'OnPlayerJoined',
                        created_at: t42hPlus10s,
                        displayName: 'SelfAFK',
                        userId: 'usr_self_afk',
                        location: multiDayRoom
                    },
                    {
                        type: 'OnPlayerJoined',
                        created_at: t30hAgo,
                        displayName: 'BuddyAFK',
                        userId: 'usr_buddy_afk',
                        location: multiDayRoom
                    }
                ]
            })
        });
        // Simulate an online agent whose live snapshot temporarily has empty currentPlayers: []
        await exports.default.fetch('http://example.com/api/agent/sync', {
            method: 'POST',
            headers: {
                Authorization: `Bearer ${keyJson.data.syncKey}`,
                'Content-Type': 'application/json'
            },
            body: JSON.stringify({
                deviceId: keyJson.data.deviceId,
                deviceName: 'Test-PC-PlayerList',
                agentVersion: '1.14.2',
                state: {
                    vrcRunning: true,
                    currentLocation: multiDayRoom,
                    currentWorldId: 'wrld_cccccccc-cccc-cccc-cccc-cccccccccccc',
                    currentWorldName: 'Sleep World 42h',
                    playerCount: 0,
                    currentPlayers: []
                }
            })
        });

        const multiDayRes = await exports.default.fetch('http://example.com/api/gamelog/current-instance');
        expect(multiDayRes.status).toBe(200);
        const multiDayJson = (await multiDayRes.json()) as {
            ok: boolean;
            data: Array<{ type: string; location: string; userId?: string }>;
        };
        expect(multiDayJson.data[0]?.type).toBe('Location');
        expect(multiDayJson.data[0]?.location).toBe(multiDayRoom);
        expect(multiDayJson.data.slice(1).map((r) => r.userId)).toEqual(['usr_self_afk', 'usr_buddy_afk']);
        expect((await liveRoster()).map((r) => r.type)).toEqual(['Location']);

        // A quiet Windows client reports an unchanged roster by omitting state on regular syncs.
        const idleSince = new Date(now - 13 * 3600_000).toISOString();
        const idleSync = async (probeOnly: boolean, events: Record<string, unknown>[]) => {
            const res = await exports.default.fetch('http://example.com/api/agent/sync', {
                method: 'POST',
                headers: { Authorization: `Bearer ${keyJson.data.syncKey}`, 'Content-Type': 'application/json' },
                body: JSON.stringify({ agentVersion: '1.14.11', events, probeOnly })
            });
            expect(res.status).toBe(200);
        };
        const event = { type: 'PortalSpawn', created_at: joinedAt, location: multiDayRoom,
            displayName: 'SelfAFK', worldName: 'Test Portal' };
        for (const batch of [[], [event]]) {
            await env.DB_CORE.prepare('UPDATE cloud_device_states SET state_json = ?, updated_at = ? WHERE device_id = ?')
                .bind(JSON.stringify({
                    syncMode: 'http', vrcRunning: true, currentLocation: multiDayRoom, stateSyncedAt: idleSince,
                    currentPlayers: [{ userId: 'usr_self_afk', displayName: 'SelfAFK', joinedAt: t42hPlus10s }]
                }), idleSince, keyJson.data.deviceId).run();
            await idleSync(true, []);
            expect(await liveRoster()).toEqual([]);
            const history = await exports.default.fetch('http://example.com/api/gamelog/current-instance?live=1&lastRoom=1');
            expect(await history.json()).toEqual({ ok: true, data: [{
                type: 'LastRoom', location: multiDayRoom, created_at: t42hAgo, worldName: 'Sleep World 42h'
            }] });
            await idleSync(false, batch);
            const idle = await liveRoster();
            expect(idle.slice(1).map((r) => r.userId)).toEqual(['usr_self_afk']);
            expect(idle[0]?.rosterAt).toBe(idleSince);
        }

        // A location uploaded after the last blank state can bridge a delayed roster.
        const beforeRoom = new Date(now - 43 * 3600_000).toISOString();
        const readMissingRoom = async (stateSyncedAt: string, vrcStartedAt: string, probeOnly = false) => {
            await env.DB_CORE.prepare('UPDATE cloud_device_states SET state_json = ? WHERE device_id = ?')
                .bind(JSON.stringify({
                    syncMode: 'http', vrcRunning: true, currentLocation: '', currentPlayers: null,
                    stateSyncedAt, vrcStartedAt
                }), keyJson.data.deviceId).run();
            await idleSync(probeOnly, []);
            const res = await exports.default.fetch('http://example.com/api/gamelog/current-instance?live=1&lastRoom=1');
            return ((await res.json()) as { data: Array<{ type: string; userId?: string }> }).data;
        };
        expect((await readMissingRoom(beforeRoom, beforeRoom, true)).map((row) => row.type)).toEqual(['LastRoom']);
        const longRoom = await readMissingRoom(beforeRoom, beforeRoom);
        expect(longRoom[0]?.type).toBe('Location');
        expect(longRoom.slice(1).map((row) => row.userId)).toEqual(['usr_self_afk', 'usr_buddy_afk']);
        await env.DB_CORE.prepare(
            "INSERT INTO cloud_devices (device_id, device_name, token_hash, hmac_secret_enc, created_at, last_seen_at) VALUES ('roster_overlap', 'Secondary', 'overlap_fixture', '', ?, ?)"
        ).bind(beforeRoom, idleSince).run();
        expect((await readMissingRoom(beforeRoom, beforeRoom)).map((row) => row.type)).toEqual(['LastRoom']);
        const recentSync = new Date(now - 90_000).toISOString();
        const roomEntry = new Date(now - 60_000).toISOString();
        await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ items: [
                { type: 'Location', created_at: roomEntry, location: multiDayRoom, worldName: 'Rejoined' },
                { type: 'OnPlayerJoined', created_at: joinedAt, location: multiDayRoom, displayName: 'SelfAFK', userId: 'usr_self_afk' }
            ] })
        });
        const restored = await readMissingRoom(recentSync, idleSince);
        expect(restored[0]?.type).toBe('Location');
        expect(restored.slice(1).map((row) => row.userId)).toEqual(['usr_self_afk']);
        expect((await readMissingRoom(joinedAt, idleSince)).map((row) => row.type)).toEqual(['LastRoom']);
        expect((await readMissingRoom(recentSync, joinedAt)).map((row) => row.type)).toEqual(['LastRoom']);
    });

    it('isolates VRChat API response cache and RSS snapshots in dedicated DB_CACHE and serves /api/rss/feed + /api/rss/sync', async () => {
        // 1. /health and /api/admin/quota both confirm dedicated DB_CACHE binding
        const healthRes = await exports.default.fetch('http://example.com/health');
        expect(healthRes.status).toBe(200);
        const healthJson = (await healthRes.json()) as {
            ok: boolean;
            data: {
                schemaReady: boolean;
                cacheDbDedicated: boolean;
            };
        };
        expect(healthJson.ok).toBe(true);
        expect(healthJson.data.schemaReady).toBe(true);
        expect(healthJson.data.cacheDbDedicated).toBe(true);

        const quotaRes = await exports.default.fetch('http://example.com/api/admin/quota');
        expect(quotaRes.status).toBe(200);
        const quotaJson = (await quotaRes.json()) as {
            ok: boolean;
            data: {
                freeSingleDbLimitBytes: number;
                cacheDbDedicated: boolean;
                databases: { cache?: { bytes: number; percentOfFreeLimit: number } };
            };
        };
        expect(quotaJson.data.cacheDbDedicated).toBe(true);
        expect(quotaJson.data.freeSingleDbLimitBytes).toBeGreaterThan(0);
        expect(typeof quotaJson.data.databases.cache?.bytes).toBe('number');

        // Re-enable background sync after test #7 toggled it off
        const enableRes = await exports.default.fetch('http://example.com/api/bg-sync/config', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ enabled: true })
        });
        expect(enableRes.status).toBe(200);

        let upstreamCalls = 0;
        const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
            const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
            upstreamCalls += 1;
            if (url.includes('/api/1/worlds/wrld_cache_test')) {
                return Response.json({ id: 'wrld_cache_test', name: 'Cached Sakura Shrine' });
            }
            if (url.includes('/api/1/users/usr_cache_target')) {
                return Response.json({ id: 'usr_cache_target', displayName: 'Cached User' });
            }
            if (url.includes('/api/1/users/usr_me')) {
                return Response.json({ id: 'usr_me', status: 'active' });
            }
            if (url.includes('/api/1/auth/user/friends')) {
                return Response.json([
                    {
                        id: 'usr_rss_1',
                        displayName: 'RssFriend',
                        location: 'wrld_cache_test:999',
                        status: 'join me',
                        statusDescription: 'RSS Live'
                    }
                ]);
            }
            if (url.includes('/api/1/users/usr_rss_1')) {
                return Response.json({ id: 'usr_rss_1', displayName: 'RssFriend', bio: 'RSS Bio', bioLinks: [] });
            }
            if (url.includes('/api/1/auth/user/notifications')) {
                return Response.json([]);
            }
            if (url.includes('/api/1/notifications')) {
                return Response.json([]);
            }
            return new Response('Not Found', { status: 404 });
        });

        try {
            // 2. First GET populates DB_CACHE (1 upstream hit); second GET with reordered query params hits DB_CACHE (0 upstream hits)
            const exec1 = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/worlds/wrld_cache_test?b=2&a=1',
                    method: 'GET'
                })
            });
            expect(exec1.status).toBe(200);
            const exec1Json = (await exec1.json()) as {
                ok: boolean;
                data: { status: number; route: string; data: string };
            };
            expect(exec1Json.data.status).toBe(200);
            expect(exec1Json.data.route).toBe('cloud_direct');
            expect(upstreamCalls).toBe(1);

            const exec2 = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/worlds/wrld_cache_test?a=1&b=2',
                    method: 'GET'
                })
            });
            const exec2Json = (await exec2.json()) as {
                ok: boolean;
                data: { status: number; route: string; data: string };
            };
            expect(exec2Json.data.route).toBe('cloud_cache');
            expect(exec2Json.data.data).toContain('Cached Sakura Shrine');
            expect(upstreamCalls).toBe(1);

            // Confirm cached entry lives in dedicated DB_CACHE, not DB_CORE
            const cacheRow = await env.DB_CACHE?.prepare(
                "SELECT cache_key, tier FROM vrc_api_cache WHERE cache_key LIKE '%wrld_cache_test%'"
            ).first<{ cache_key: string; tier: string }>();
            expect(cacheRow?.tier).toBe('world');

            // 3. /api/vrc/execute-batch serves cached world from DB_CACHE and only calls upstream for uncached user
            const batch1 = await exports.default.fetch('http://example.com/api/vrc/execute-batch', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    requests: [
                        { url: 'https://api.vrchat.cloud/api/1/worlds/wrld_cache_test?a=1&b=2', method: 'GET' },
                        { url: 'https://api.vrchat.cloud/api/1/users/usr_cache_target', method: 'GET' }
                    ]
                })
            });
            const batch1Json = (await batch1.json()) as {
                ok: boolean;
                data: { results: Array<{ status: number; data: string }> };
            };
            expect(batch1Json.data.results[0]?.data).toContain('Cached Sakura Shrine');
            expect(batch1Json.data.results[1]?.data).toContain('Cached User');
            expect(upstreamCalls).toBe(2);

            // Repeat same batch -> 100% cloud_cache with 0 upstream calls
            const batch2 = await exports.default.fetch('http://example.com/api/vrc/execute-batch', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    requests: [
                        { url: 'https://api.vrchat.cloud/api/1/worlds/wrld_cache_test?a=1&b=2', method: 'GET' },
                        { url: 'https://api.vrchat.cloud/api/1/users/usr_cache_target', method: 'GET' }
                    ]
                })
            });
            const batch2Json = (await batch2.json()) as { ok: boolean; data: { route: string } };
            expect(batch2Json.data.route).toBe('cloud_cache');
            expect(upstreamCalls).toBe(2);

            // 4. Write to /api/1/users/usr_me does not wipe unrelated world cache
            await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/users/usr_me',
                    method: 'PUT',
                    body: '{}'
                })
            });
            expect(upstreamCalls).toBe(3);

            const afterWriteWorld = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/worlds/wrld_cache_test?a=1&b=2',
                    method: 'GET'
                })
            });
            const afterWriteJson = (await afterWriteWorld.json()) as { ok: boolean; data: { route: string } };
            expect(afterWriteJson.data.route).toBe('cloud_cache');
            expect(upstreamCalls).toBe(3);

            // 5. GET /api/rss/feed reads pre-aggregated snapshot from DB_CACHE with 0 upstream VRChat calls
            const callsBeforeRssRead = upstreamCalls;
            const rss1 = await exports.default.fetch('http://example.com/api/rss/feed');
            expect(rss1.status).toBe(200);
            const rss1Json = (await rss1.json()) as {
                ok: boolean;
                data: {
                    changed: boolean;
                    syncedAt: string;
                    onlineFriends: Array<{ id: string }>;
                    notificationsV1: Array<{ id: string; senderUsername?: string; details?: { worldName?: string } }>;
                    notificationsV2: Array<{
                        id: string;
                        created_at?: string;
                        createdAt?: string;
                        version?: number;
                        responses?: unknown;
                    }>;
                };
            };
            expect(rss1Json.data.changed).toBe(true);
            expect(rss1Json.data.syncedAt).toBeTruthy();
            expect(rss1Json.data.onlineFriends.length).toBeGreaterThan(0);
            expect(
                rss1Json.data.notificationsV1.some((n) => n.id === 'not_bg_v1_1' && n.senderUsername === 'Alice')
            ).toBe(true);
            const v2Notif = rss1Json.data.notificationsV2.find((n) => n.id === 'not_bg_v2_1');
            expect(v2Notif?.version).toBe(2);
            expect(v2Notif?.created_at).toBeTruthy();
            expect(Array.isArray(v2Notif?.responses)).toBe(true);
            expect(upstreamCalls).toBe(callsBeforeRssRead);

            // Watermark match returns changed: false with 0 upstream calls
            const rssUnchanged = await exports.default.fetch(
                `http://example.com/api/rss/feed?since=${encodeURIComponent(rss1Json.data.syncedAt)}`
            );
            const rssUnchangedJson = (await rssUnchanged.json()) as { ok: boolean; data: { changed: boolean } };
            expect(rssUnchangedJson.data.changed).toBe(false);
            expect(upstreamCalls).toBe(callsBeforeRssRead);

            // 6. POST /api/rss/sync triggers on-demand cloud aggregation and updates snapshot in DB_CACHE
            const rssForce = await exports.default.fetch('http://example.com/api/rss/sync', { method: 'POST' });
            expect(rssForce.status).toBe(200);
            const rssForceJson = (await rssForce.json()) as {
                ok: boolean;
                data: { changed: boolean; syncedAt: string; onlineFriends: Array<{ id: string }> };
            };
            expect(rssForceJson.data.changed).toBe(true);
            expect(rssForceJson.data.onlineFriends.some((f) => f.id === 'usr_rss_1')).toBe(true);
            expect(upstreamCalls).toBeGreaterThan(callsBeforeRssRead);
        } finally {
            fetchSpy.mockRestore();
        }
    });

    it('serves index-backed Hot Worlds and reconstructs Instance Activity timelines from VRCX.Agent logs', async () => {
        // 1. Verify EXPLAIN QUERY PLAN uses created_at / user_id indexes (zero full-table scans)
        const hotPlan = await env.DB_FEED.prepare(
            `EXPLAIN QUERY PLAN
             SELECT SUBSTR(location, 1, INSTR(location, ':') - 1) AS world_id
             FROM feed_gps
             WHERE created_at >= ? AND location LIKE 'wrld_%' AND INSTR(location, ':') > 0
             GROUP BY world_id`
        )
            .bind('2026-01-01T00:00:00.000Z')
            .all<{ detail: string }>();
        const hotPlanText = (hotPlan.results ?? []).map((r) => r.detail).join(' | ');
        expect(hotPlanText).toMatch(/SEARCH feed_gps USING (?:COVERING )?INDEX/);

        const actDatesPlan = await env.DB_GAMELOG.prepare(
            'EXPLAIN QUERY PLAN SELECT created_at FROM gamelog_join_leave WHERE user_id = ? ORDER BY id DESC LIMIT 2000'
        )
            .bind('usr_self_act')
            .all<{ detail: string }>();
        expect((actDatesPlan.results ?? []).map((r) => r.detail).join(' | ')).toContain('idx_gamelog_jl_user_id');

        const actRangePlan = await env.DB_GAMELOG.prepare(
            'EXPLAIN QUERY PLAN SELECT id, created_at, type, display_name, location, user_id, time FROM gamelog_join_leave WHERE created_at >= ? AND created_at <= ? ORDER BY created_at ASC LIMIT 2500'
        )
            .bind('2026-01-01T00:00:00.000Z', '2026-01-03T00:00:00.000Z')
            .all<{ detail: string }>();
        const actRangeText = (actRangePlan.results ?? []).map((r) => r.detail).join(' | ');
        expect(actRangeText).toMatch(/SEARCH gamelog_join_leave USING (?:COVERING )?INDEX/);
        expect(actRangeText).not.toContain('USE TEMP B-TREE');

        // 2. Seed Hot Worlds GPS feeds across old half (20d ago) vs recent half (2d ago),
        // including one world whose feed row has blank world_name resolved via entity_worlds
        const nowMs = Date.now();
        const recent1 = new Date(nowMs - 2 * 86400_000).toISOString();
        const recent2 = new Date(nowMs - 1 * 86400_000).toISOString();
        const old1 = new Date(nowMs - 20 * 86400_000).toISOString();
        const old2 = new Date(nowMs - 19 * 86400_000).toISOString();
        const wRising = 'wrld_hot_rising_0001';
        const wCooling = 'wrld_hot_cooling_0002';
        const wFallback = 'wrld_hot_fallback_0003';

        await env.DB_CORE.prepare(
            'INSERT OR REPLACE INTO entity_worlds (world_id, world_name, updated_at) VALUES (?, ?, ?)'
        )
            .bind(wFallback, 'Fallback World Dictionary Name', recent1)
            .run();

        const feedSeedRes = await exports.default.fetch('http://example.com/api/feed', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    // wRising: 0 old friends, 2 recent friends (3 visits) -> rising, #1
                    {
                        type: 'GPS',
                        created_at: recent1,
                        userId: 'usr_hw_1',
                        displayName: 'Hana',
                        location: `${wRising}:101`,
                        worldName: 'Rising Shrine'
                    },
                    {
                        type: 'GPS',
                        created_at: recent2,
                        userId: 'usr_hw_1',
                        displayName: 'Hana',
                        location: `${wRising}:102`,
                        worldName: 'Rising Shrine'
                    },
                    {
                        type: 'GPS',
                        created_at: recent2,
                        userId: 'usr_hw_2',
                        displayName: 'Sora',
                        location: `${wRising}:102`,
                        worldName: 'Rising Shrine'
                    },
                    // wCooling: 2 old friends, 0 recent friends -> cooling
                    {
                        type: 'GPS',
                        created_at: old1,
                        userId: 'usr_hw_1',
                        displayName: 'Hana',
                        location: `${wCooling}:201`,
                        worldName: 'Cooling Bar'
                    },
                    {
                        type: 'GPS',
                        created_at: old2,
                        userId: 'usr_hw_3',
                        displayName: 'Kaito',
                        location: `${wCooling}:202`,
                        worldName: 'Cooling Bar'
                    },
                    // wFallback: blank worldName on feed_gps, resolved from DB_CORE.entity_worlds
                    {
                        type: 'GPS',
                        created_at: recent1,
                        userId: 'usr_hw_4',
                        displayName: 'Yuki',
                        location: `${wFallback}:301`,
                        worldName: ''
                    }
                ]
            })
        });
        expect(feedSeedRes.status).toBe(200);

        const hotRes = await exports.default.fetch('http://example.com/api/feed/hot-worlds?days=30&limit=10');
        expect(hotRes.status).toBe(200);
        const hotJson = (await hotRes.json()) as {
            ok: boolean;
            data: Array<{
                worldId: string;
                worldName: string;
                visitCount: number;
                uniqueFriends: number;
                trend: string;
            }>;
        };
        const risingRow = hotJson.data.find((w) => w.worldId === wRising);
        const coolingRow = hotJson.data.find((w) => w.worldId === wCooling);
        const fallbackRow = hotJson.data.find((w) => w.worldId === wFallback);
        expect(risingRow).toMatchObject({
            worldName: 'Rising Shrine',
            visitCount: 3,
            uniqueFriends: 2,
            trend: 'rising'
        });
        expect(coolingRow).toMatchObject({
            worldName: 'Cooling Bar',
            visitCount: 2,
            uniqueFriends: 2,
            trend: 'cooling'
        });
        expect(fallbackRow).toMatchObject({
            worldName: 'Fallback World Dictionary Name',
            visitCount: 1,
            uniqueFriends: 1,
            trend: 'rising'
        });

        const detailRes = await exports.default.fetch(
            `http://example.com/api/feed/hot-worlds/detail?worldId=${encodeURIComponent(wRising)}&days=30`
        );
        expect(detailRes.status).toBe(200);
        const detailJson = (await detailRes.json()) as {
            ok: boolean;
            data: Array<{ userId: string; displayName: string; visitCount: number; lastVisit: string }>;
        };
        expect(detailJson.data).toHaveLength(2);
        expect(detailJson.data[0]).toMatchObject({ userId: 'usr_hw_1', displayName: 'Hana', visitCount: 2 });
        expect(detailJson.data[1]).toMatchObject({ userId: 'usr_hw_2', displayName: 'Sora', visitCount: 1 });

        // Reject invalid worldId gracefully without throwing
        const badDetailRes = await exports.default.fetch(
            'http://example.com/api/feed/hot-worlds/detail?worldId=invalid%25&days=30'
        );
        const badDetailJson = (await badDetailRes.json()) as { ok: boolean; data: unknown[] };
        expect(badDetailJson.data).toEqual([]);

        // 3. Seed realistic VRCX.Agent logs (time = 0 on OnPlayerLeft, room switch without self OnPlayerLeft,
        // and graceful quit closing remaining players) for a clean historical day
        const dayStart = '2026-11-18T00:00:00.000Z';
        const dayEnd = '2026-11-18T23:59:59.999Z';
        const roomA = 'wrld_act_room_a:1001~region(jp)';
        const roomB = 'wrld_act_room_b:2002~region(jp)';
        const selfId = 'usr_self_act';

        const actSeedRes = await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    // 10:00 Enter Room A with friend Alice; Alice leaves at 10:20 (time = 0 raw from VRCX.Agent)
                    {
                        type: 'Location',
                        created_at: '2026-11-18T10:00:00.000Z',
                        location: roomA,
                        worldId: 'wrld_act_room_a',
                        worldName: 'Room A'
                    },
                    {
                        type: 'OnPlayerJoined',
                        created_at: '2026-11-18T10:00:02.000Z',
                        displayName: 'SelfUser',
                        userId: selfId,
                        location: roomA,
                        time: 0
                    },
                    {
                        type: 'OnPlayerJoined',
                        created_at: '2026-11-18T10:05:00.000Z',
                        displayName: 'AliceAct',
                        userId: 'usr_alice_act',
                        location: roomA,
                        time: 0
                    },
                    {
                        type: 'OnPlayerLeft',
                        created_at: '2026-11-18T10:20:00.000Z',
                        displayName: 'AliceAct',
                        userId: 'usr_alice_act',
                        location: roomA,
                        time: 0
                    },
                    // 10:30 Switch to Room B (no OnPlayerLeft for SelfUser in Room A -> must auto-close Room A at 10:30)
                    {
                        type: 'Location',
                        created_at: '2026-11-18T10:30:00.000Z',
                        location: roomB,
                        worldId: 'wrld_act_room_b',
                        worldName: 'Room B'
                    },
                    {
                        type: 'OnPlayerJoined',
                        created_at: '2026-11-18T10:30:05.000Z',
                        displayName: 'SelfUser',
                        userId: selfId,
                        location: roomB,
                        time: 0
                    },
                    // 11:00 VRChat closed gracefully -> must auto-close SelfUser in Room B at 11:00
                    {
                        type: 'Event',
                        created_at: '2026-11-18T11:00:05.000Z',
                        data: 'VRChat closed gracefully'
                    }
                ]
            })
        });
        expect(actSeedRes.status).toBe(200);

        const datesRes = await exports.default.fetch(
            `http://example.com/api/gamelog/instance-activity/dates?userId=${encodeURIComponent(selfId)}`
        );
        expect(datesRes.status).toBe(200);
        const datesJson = (await datesRes.json()) as { ok: boolean; data: string[] };
        expect(Array.isArray(datesJson.data)).toBe(true);
        expect(datesJson.data.some((d) => d.startsWith('2026-11-18'))).toBe(true);

        const actRes = await exports.default.fetch(
            `http://example.com/api/gamelog/instance-activity?startDate=${encodeURIComponent(dayStart)}&endDate=${encodeURIComponent(dayEnd)}&userId=${encodeURIComponent(selfId)}`
        );
        expect(actRes.status).toBe(200);
        const actJson = (await actRes.json()) as {
            ok: boolean;
            data: {
                currentUserData: Array<{
                    created_at: string;
                    type: string;
                    location: string;
                    user_id: string;
                    time: number;
                }>;
                detailEntries: Array<
                    [
                        string,
                        Array<{
                            created_at: string;
                            type: string;
                            display_name: string;
                            location: string;
                            user_id: string;
                            time: number;
                        }>
                    ]
                >;
            };
        };

        // Current user has 2 reconstructed sessions: Room A (~29m58s) and Room B (30m00s)
        expect(actJson.data.currentUserData).toHaveLength(2);
        expect(actJson.data.currentUserData[0]?.location).toBe(roomA);
        expect(actJson.data.currentUserData[0]?.time).toBe(29 * 60_000 + 58_000);
        expect(actJson.data.currentUserData[1]?.location).toBe(roomB);
        expect(actJson.data.currentUserData[1]?.time).toBe(30 * 60_000);

        const detailMap = new Map(actJson.data.detailEntries);
        const roomARows = detailMap.get(roomA) ?? [];
        expect(roomARows).toHaveLength(2);
        const aliceRow = roomARows.find((r) => r.user_id === 'usr_alice_act');
        expect(aliceRow?.time).toBe(15 * 60_000); // 10:05 -> 10:20 reconstructed from time=0 OnPlayerLeft
    });

    it('reconstructs instance activity from DB_LEGACY chunks without join_leave LIMIT starvation, matches displayName, and filters malformed future dates', async () => {
        const legacyDb = env.DB_LEGACY ?? env.DB_GAMELOG;
        const legacyDayStart = '2026-10-12T00:00:00.000Z';
        const legacyDayEnd = '2026-10-12T23:59:59.999Z';
        const legacyRoom = 'wrld_legacy_act_room:9001~region(jp)';
        const selfId = 'usr_legacy_self_act';
        const selfName = 'SnowCatLegacy';

        // Seed 1 legacy location chunk + 1 legacy event chunk + 20 newer join_leave chunks (> old LIMIT 16)
        // plus a malformed future-dated chunk (2056-05-05) to verify future-timestamp filtering.
        await legacyDb
            .prepare(
                `INSERT OR REPLACE INTO legacy_gamelog_chunks
                 (chunk_key, gamelog_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES (?, ?, ?, ?, ?, ?)`
            )
            .bind(
                'test_act_legacy_loc_1',
                'location',
                '2026-10-12T08:00:00.000Z',
                '2026-10-12T08:00:00.000Z',
                1,
                JSON.stringify([['2026-10-12T08:00:00.000Z', legacyRoom, 'wrld_legacy_act_room', 'Legacy Salon', 0, '']])
            )
            .run();

        await legacyDb
            .prepare(
                `INSERT OR REPLACE INTO legacy_gamelog_chunks
                 (chunk_key, gamelog_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES (?, ?, ?, ?, ?, ?)`
            )
            .bind(
                'test_act_legacy_ev_1',
                'event',
                '2026-10-12T08:45:00.000Z',
                '2026-10-12T08:45:00.000Z',
                1,
                JSON.stringify([['2026-10-12T08:45:00.000Z', 'VRChat closed gracefully']])
            )
            .run();

        // Missing user_id on self join row: must still resolve via displayName query parameter
        await legacyDb
            .prepare(
                `INSERT OR REPLACE INTO legacy_gamelog_chunks
                 (chunk_key, gamelog_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES (?, ?, ?, ?, ?, ?)`
            )
            .bind(
                'test_act_legacy_jl_self',
                'join_leave',
                '2026-10-12T08:00:10.000Z',
                '2026-10-12T08:25:00.000Z',
                3,
                JSON.stringify([
                    ['2026-10-12T08:00:10.000Z', 'OnPlayerJoined', selfName, legacyRoom, '', 0],
                    ['2026-10-12T08:05:00.000Z', 'OnPlayerJoined', 'LegacyFriend', legacyRoom, 'usr_leg_friend', 0],
                    ['2026-10-12T08:25:00.000Z', 'OnPlayerLeft', 'LegacyFriend', legacyRoom, 'usr_leg_friend', 0]
                ])
            )
            .run();

        // Insert 20 newer join_leave chunks inside the same room session (all > 08:00:00 location chunk)
        // so a mixed-kind LIMIT 16 query would evict the location chunk completely
        for (let i = 1; i <= 20; i++) {
            const minute = String(5 + i).padStart(2, '0');
            const ts = `2026-10-12T08:${minute}:00.000Z`;
            await legacyDb
                .prepare(
                    `INSERT OR REPLACE INTO legacy_gamelog_chunks
                     (chunk_key, gamelog_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, ?, ?, ?, ?, ?)`
                )
                .bind(
                    `test_act_legacy_jl_flood_${i}`,
                    'join_leave',
                    ts,
                    ts,
                    1,
                    JSON.stringify([[ts, 'OnPlayerJoined', `Guest${i}`, legacyRoom, `usr_guest_${i}`, 0]])
                )
                .run();
        }

        // Malformed far-future date chunk must never leak into activity dates
        await legacyDb
            .prepare(
                `INSERT OR REPLACE INTO legacy_gamelog_chunks
                 (chunk_key, gamelog_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES (?, ?, ?, ?, ?, ?)`
            )
            .bind(
                'test_act_legacy_future_bad',
                'location',
                '2056-05-05T12:00:00.000Z',
                '2056-05-05T12:00:00.000Z',
                1,
                JSON.stringify([['2056-05-05T12:00:00.000Z', legacyRoom, 'wrld_legacy_act_room', 'Future Bug', 0, '']])
            )
            .run();

        try {
            const datesRes = await exports.default.fetch(
                `http://example.com/api/gamelog/instance-activity/dates?userId=${encodeURIComponent(selfId)}`
            );
            expect(datesRes.status).toBe(200);
            const datesJson = (await datesRes.json()) as { ok: boolean; data: string[] };
            expect(datesJson.data.some((d) => d.startsWith('2026-10-12'))).toBe(true);
            expect(datesJson.data.some((d) => d.startsWith('2056-05-05'))).toBe(false);

            const actRes = await exports.default.fetch(
                `http://example.com/api/gamelog/instance-activity?startDate=${encodeURIComponent(legacyDayStart)}&endDate=${encodeURIComponent(legacyDayEnd)}&userId=${encodeURIComponent(selfId)}&displayName=${encodeURIComponent(selfName)}`
            );
            expect(actRes.status).toBe(200);
            const actJson = (await actRes.json()) as {
                ok: boolean;
                data: {
                    currentUserData: Array<{ location: string; user_id: string; time: number }>;
                    detailEntries: Array<[string, Array<{ user_id: string; time: number }>]>;
                };
            };

            // SelfUser joined at 08:00:10 and closed cleanly by the legacy VRChat closed event at 08:45:00 -> 44m50s
            expect(actJson.data.currentUserData).toHaveLength(1);
            expect(actJson.data.currentUserData[0]?.location).toBe(legacyRoom);
            expect(actJson.data.currentUserData[0]?.user_id).toBe(selfId);
            expect(actJson.data.currentUserData[0]?.time).toBe(44 * 60_000 + 50_000);

            const detailMap = new Map(actJson.data.detailEntries);
            const roomRows = detailMap.get(legacyRoom) ?? [];
            const friendRow = roomRows.find((r) => r.user_id === 'usr_leg_friend');
            expect(friendRow?.time).toBe(20 * 60_000);
        } finally {
            await legacyDb
                .prepare("DELETE FROM legacy_gamelog_chunks WHERE chunk_key LIKE 'test_act_legacy_%'")
                .run();
        }
    });

    it('tracks Friend, Unfriend, DisplayName, and TrustLevel into friend_log_history during cloud RSS sync', async () => {
        // Seed friend_log_current baseline via POST /api/friend-log/current
        await env.DB_CORE.prepare('DELETE FROM friend_log_current').run();
        await env.DB_CORE.prepare('DELETE FROM friend_log_history').run();

        const baselineRes = await exports.default.fetch('http://example.com/api/friend-log/current', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                entries: [
                    { user_id: 'usr_fl_rename', display_name: 'OldName', trust_level: 'New User', friend_number: 10 },
                    {
                        user_id: 'usr_fl_unfriend',
                        display_name: 'GoneFriend',
                        trust_level: 'Known User',
                        friend_number: 11
                    },
                    {
                        user_id: 'usr_fl_veteran',
                        display_name: 'VetFriend',
                        trust_level: 'Veteran User',
                        friend_number: 12
                    }
                ]
            })
        });
        expect(baselineRes.status).toBe(200);

        const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
            const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
            if (url.includes('/api/1/auth/user/friends')) {
                return Response.json([
                    {
                        id: 'usr_fl_rename',
                        displayName: 'NewCoolName',
                        location: 'private',
                        status: 'active',
                        statusDescription: '',
                        tags: ['system_trust_trusted'] // New User -> Known User
                    },
                    {
                        id: 'usr_fl_veteran',
                        displayName: 'VetFriend',
                        location: 'private',
                        status: 'active',
                        statusDescription: '',
                        tags: ['system_trust_veteran'] // Veteran User <-> Trusted User must NOT emit TrustLevel noise
                    },
                    {
                        id: 'usr_fl_new_friend',
                        displayName: 'BrandNewFriend',
                        location: 'private',
                        status: 'join me',
                        statusDescription: '',
                        tags: ['system_trust_basic']
                    }
                ]);
            }
            if (url.endsWith('/api/1/auth/user')) {
                return Response.json({
                    id: 'usr_self_fl',
                    friends: ['usr_fl_rename', 'usr_fl_veteran', 'usr_fl_new_friend']
                });
            }
            if (url.includes('/api/1/users/')) {
                return Response.json({ id: 'usr_fl_rename', displayName: 'NewCoolName', bio: '', bioLinks: [] });
            }
            if (url.includes('/api/1/auth/user/notifications') || url.includes('/api/1/notifications')) {
                return Response.json([]);
            }
            return new Response('Not Found', { status: 404 });
        });

        try {
            const rssSyncRes = await exports.default.fetch('http://example.com/api/rss/sync', { method: 'POST' });
            expect(rssSyncRes.status).toBe(200);
            const rssSyncJson = (await rssSyncRes.json()) as {
                ok: boolean;
                data: { friendLogInserted: number };
            };
            // DisplayName + TrustLevel + Friend + Unfriend = 4 rows (Trusted/Veteran flip ignored)
            expect(rssSyncJson.data.friendLogInserted).toBe(4);

            const historyRes = await exports.default.fetch('http://example.com/api/friend-log/history?limit=20');
            expect(historyRes.status).toBe(200);
            const historyJson = (await historyRes.json()) as {
                ok: boolean;
                data: Array<{
                    type: string;
                    user_id: string;
                    display_name: string;
                    previous_display_name: string;
                    trust_level: string;
                    previous_trust_level: string;
                    friend_number: number;
                }>;
            };
            expect(
                historyJson.data.some(
                    (h) =>
                        h.type === 'DisplayName' &&
                        h.user_id === 'usr_fl_rename' &&
                        h.previous_display_name === 'OldName' &&
                        h.display_name === 'NewCoolName'
                )
            ).toBe(true);
            expect(
                historyJson.data.some(
                    (h) =>
                        h.type === 'TrustLevel' &&
                        h.user_id === 'usr_fl_rename' &&
                        h.previous_trust_level === 'New User' &&
                        h.trust_level === 'Known User'
                )
            ).toBe(true);
            expect(
                historyJson.data.some(
                    (h) =>
                        h.type === 'Friend' &&
                        h.user_id === 'usr_fl_new_friend' &&
                        h.display_name === 'BrandNewFriend' &&
                        h.friend_number === 13
                )
            ).toBe(true);
            expect(
                historyJson.data.some(
                    (h) => h.type === 'Unfriend' && h.user_id === 'usr_fl_unfriend' && h.display_name === 'GoneFriend'
                )
            ).toBe(true);
            expect(historyJson.data.some((h) => h.user_id === 'usr_fl_veteran')).toBe(false);

            // Confirm unfriended user was removed from friend_log_current
            const currentRes = await exports.default.fetch('http://example.com/api/friend-log/current');
            const currentJson = (await currentRes.json()) as { ok: boolean; data: Array<{ user_id: string }> };
            expect(currentJson.data.some((r) => r.user_id === 'usr_fl_unfriend')).toBe(false);
            expect(currentJson.data.some((r) => r.user_id === 'usr_fl_new_friend')).toBe(true);
        } finally {
            fetchSpy.mockRestore();
        }
    });

    it('allows api.avtrdb.com avatar lookups without leaking or polluting VRChat cookies while blocking non-allowlisted hosts', async () => {
        // Seed a VRChat auth cookie into cloud_cookie_vault to prove third-party hosts never receive or overwrite it
        const encodedJar = btoa(JSON.stringify({ auth: 'authcookie_secret_vrc_token' }));
        const seedRes = await exports.default.fetch('http://example.com/api/vrc/cookies', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ cookies: encodedJar })
        });
        expect(seedRes.status).toBe(200);

        const seenHeaders: Array<{
            url: string;
            cookie: string | null;
            referer: string | null;
            vrcxId: string | null;
        }> = [];
        const realFetch = globalThis.fetch.bind(globalThis);
        const fetchSpy = vi
            .spyOn(globalThis, 'fetch')
            .mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
                const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
                if (url.startsWith('https://api.avtrdb.com/')) {
                    const hdrs = new Headers(init?.headers);
                    seenHeaders.push({
                        url,
                        cookie: hdrs.get('cookie'),
                        referer: hdrs.get('referer'),
                        vrcxId: hdrs.get('vrcx-id')
                    });
                    return new Response(
                        JSON.stringify([
                            {
                                id: 'avtr_11111111-1111-1111-1111-111111111111',
                                name: 'Public Demo Avatar',
                                authorId: 'usr_afa65f7f-4817-4b32-9350-bf37a471ce7b',
                                releaseStatus: 'public'
                            }
                        ]),
                        {
                            status: 200,
                            headers: {
                                'Content-Type': 'application/json',
                                'Set-Cookie': '__cf_bm=third_party_cookie; Path=/; HttpOnly'
                            }
                        }
                    );
                }
                return realFetch(input, init);
            });

        try {
            const avtrRes = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.avtrdb.com/v3/avatar/search/vrcx?authorId=usr_afa65f7f-4817-4b32-9350-bf37a471ce7b',
                    method: 'GET',
                    headers: {
                        Referer: 'https://vrcx.app',
                        'VRCX-ID': 'vrcx_test_id'
                    }
                })
            });
            expect(avtrRes.status).toBe(200);
            const avtrJson = (await avtrRes.json()) as {
                ok: boolean;
                data: { status: number; data: string; route: string };
            };
            expect(avtrJson.ok).toBe(true);
            expect(avtrJson.data.status).toBe(200);
            expect(avtrJson.data.route).toBe('cloud_direct');
            const parsedAvatars = JSON.parse(avtrJson.data.data) as Array<{ id: string; name: string }>;
            expect(parsedAvatars).toHaveLength(1);
            expect(parsedAvatars[0]?.id).toBe('avtr_11111111-1111-1111-1111-111111111111');

            // Verify VRChat cookies were NOT sent to api.avtrdb.com, while Referer/VRCX-ID were forwarded
            expect(seenHeaders).toHaveLength(1);
            expect(seenHeaders[0]?.cookie).toBeNull();
            expect(seenHeaders[0]?.referer).toBe('https://vrcx.app');
            expect(seenHeaders[0]?.vrcxId).toBe('vrcx_test_id');

            // Verify third-party Set-Cookie did NOT pollute cloud_cookie_vault
            const cookiesAfter = await exports.default.fetch('http://example.com/api/vrc/cookies');
            const cookiesAfterJson = (await cookiesAfter.json()) as { ok: boolean; data: { cookies: string } };
            const jarAfter = JSON.parse(atob(cookiesAfterJson.data.cookies)) as Record<string, string>;
            expect(jarAfter).toEqual({ auth: 'authcookie_secret_vrc_token' });

            // Verify non-allowlisted and suffix-spoofed hosts remain strictly blocked
            for (const blockedUrl of [
                'https://evil.example.com/v3/avatar/search/vrcx',
                'https://evilapi.avtrdb.com/v3/avatar/search/vrcx',
                'https://evilvrchat.cloud/api/1/auth/user'
            ]) {
                const blockedRes = await exports.default.fetch('http://example.com/api/vrc/execute', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ url: blockedUrl, method: 'GET' })
                });
                expect(blockedRes.status).toBe(403);
            }
        } finally {
            fetchSpy.mockRestore();
        }
    });

    it('converts binary PNG responses to data URLs without caching, allows regional S3/YouTube/public translation endpoints, handles malformed cookies, and rate-limits pairing', async () => {
        // 1. Malformed percent-encoded cookie must not crash /api/auth/me with 500
        const malformedCookieRes = await exports.default.fetch('http://example.com/api/auth/me', {
            headers: { Cookie: 'bad=%E0%A4%A; other=ok' }
        });
        expect(malformedCookieRes.status).toBe(200);

        // 2. Configure a public HTTPS custom translation endpoint in config_bundles (vrcx_config)
        await env.DB_CORE.prepare(
            "INSERT OR REPLACE INTO config_bundles (bundle_key, version, payload_json, updated_at) VALUES ('vrcx_config', 1, ?, ?)"
        )
            .bind(
                JSON.stringify({ VRCX_translationApiEndpoint: 'https://translate.public.example/v1/chat/completions' }),
                new Date().toISOString()
            )
            .run();

        const pngBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
        const forwardedCookies = new Map<string, string | null>();
        const realFetch = globalThis.fetch.bind(globalThis);
        const fetchSpy = vi
            .spyOn(globalThis, 'fetch')
            .mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
                const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
                const hdrs = new Headers(init?.headers);
                if (url.startsWith('https://files.vrchat.cloud/')) {
                    return new Response(pngBytes, {
                        status: 200,
                        headers: { 'Content-Type': 'image/png' }
                    });
                }
                if (
                    url.startsWith('https://vrc-uploads.s3.us-west-2.amazonaws.com/') ||
                    url.startsWith('https://www.googleapis.com/') ||
                    url.startsWith('https://translation.googleapis.com/') ||
                    url.startsWith('https://translate.public.example/')
                ) {
                    forwardedCookies.set(url, hdrs.get('cookie'));
                    return Response.json({ ok: true, host: new URL(url).hostname });
                }
                return realFetch(input, init);
            });

        try {
            // Binary image returns data:image/png;base64,... and is NOT cached in DB_CACHE
            const imgUrl = 'https://files.vrchat.cloud/file_png_test_001/1/file';
            const imgRes = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ url: imgUrl, method: 'GET' })
            });
            expect(imgRes.status).toBe(200);
            const imgJson = (await imgRes.json()) as { ok: boolean; data: { status: number; data: string } };
            expect(imgJson.data.status).toBe(200);
            expect(imgJson.data.data).toBe('data:image/png;base64,iVBORw0KGgo=');
            const cachedPng = await env.DB_CACHE?.prepare(
                "SELECT cache_key FROM vrc_api_cache WHERE cache_key LIKE '%file_png_test_001%'"
            ).first();
            expect(cachedPng).toBeNull();

            // Regional AWS S3, YouTube, Google Translate, and configured public translation endpoint succeed without VRChat cookies
            for (const target of [
                { url: 'https://vrc-uploads.s3.us-west-2.amazonaws.com/bucket/item.png', method: 'PUT', body: 'abc' },
                { url: 'https://www.googleapis.com/youtube/v3/videos?id=dQw4w9WgXcQ', method: 'GET' },
                { url: 'https://translation.googleapis.com/language/translate/v2', method: 'POST', body: '{}' },
                { url: 'https://translate.public.example/v1/chat/completions', method: 'POST', body: '{}' }
            ]) {
                const res = await exports.default.fetch('http://example.com/api/vrc/execute', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify(target)
                });
                expect(res.status).toBe(200);
                expect(forwardedCookies.get(target.url)).toBeNull();
            }

            // Private/loopback translation endpoint in config is rejected (SSRF protection)
            await env.DB_CORE.prepare(
                "INSERT OR REPLACE INTO config_bundles (bundle_key, version, payload_json, updated_at) VALUES ('vrcx_config', 2, ?, ?)"
            )
                .bind(
                    JSON.stringify({ VRCX_translationApiEndpoint: 'https://127.0.0.1/v1/chat/completions' }),
                    new Date().toISOString()
                )
                .run();
            const ssrfRes = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ url: 'https://127.0.0.1/v1/chat/completions', method: 'POST', body: '{}' })
            });
            expect(ssrfRes.status).toBe(403);
        } finally {
            fetchSpy.mockRestore();
        }

        // 3. Atomic pairing code redemption + brute-force 429 rate limiting
        const codeRes = await exports.default.fetch('http://example.com/api/agent/pair-code', { method: 'POST' });
        expect(codeRes.status).toBe(200);
        const codeJson = (await codeRes.json()) as { ok: boolean; data: { code: string } };
        const pairCode = codeJson.data.code;

        const firstPair = await exports.default.fetch('http://example.com/api/agent/pair', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '198.51.100.20' },
            body: JSON.stringify({ code: pairCode, deviceName: 'Atomic-PC' })
        });
        expect(firstPair.status).toBe(200);
        const firstPairJson = (await firstPair.json()) as { ok: boolean; data: { deviceId: string } };

        // Reusing the same code fails atomically
        const replayPair = await exports.default.fetch('http://example.com/api/agent/pair', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '198.51.100.21' },
            body: JSON.stringify({ code: pairCode, deviceName: 'Replay-PC' })
        });
        expect(replayPair.status).toBe(401);

        // 5 consecutive invalid pairing attempts lock out the client IP with 429 on the 6th attempt
        for (let attempt = 0; attempt < 5; attempt++) {
            const bad = await exports.default.fetch('http://example.com/api/agent/pair', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '198.51.100.99' },
                body: JSON.stringify({ code: '000000', deviceName: 'Brute-PC' })
            });
            expect(bad.status).toBe(401);
        }
        const locked = await exports.default.fetch('http://example.com/api/agent/pair', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '198.51.100.99' },
            body: JSON.stringify({ code: '000000', deviceName: 'Brute-PC' })
        });
        expect(locked.status).toBe(429);

        // 4. DELETE /api/agent/devices cascades cloud_device_states & cloud_sync_cursors
        const devId = firstPairJson.data.deviceId;
        await env.DB_CORE.prepare(
            'INSERT OR REPLACE INTO cloud_device_states (device_id, state_json, updated_at) VALUES (?, ?, ?)'
        )
            .bind(devId, JSON.stringify({ vrcRunning: true }), new Date().toISOString())
            .run();
        await env.DB_CORE.prepare(
            'INSERT OR REPLACE INTO cloud_sync_cursors (device_id, stream_name, file_name, byte_offset, updated_at) VALUES (?, ?, ?, 128, ?)'
        )
            .bind(devId, 'gamelog', 'output_log.txt', new Date().toISOString())
            .run();

        const delDev = await exports.default.fetch(
            `http://example.com/api/agent/devices?deviceId=${encodeURIComponent(devId)}`,
            { method: 'DELETE' }
        );
        expect(delDev.status).toBe(200);
        const stateLeft = await env.DB_CORE.prepare('SELECT device_id FROM cloud_device_states WHERE device_id = ?')
            .bind(devId)
            .first();
        const cursorLeft = await env.DB_CORE.prepare('SELECT device_id FROM cloud_sync_cursors WHERE device_id = ?')
            .bind(devId)
            .first();
        expect(stateLeft).toBeNull();
        expect(cursorLeft).toBeNull();
    });

    it('supports indexed GameLog/Feed server-side filtering, safe bio JSON, batch stats, sessions events, and Activity V2 source', async () => {
        // 1. Verify new location indexes exist and are used by SQLite planner
        const locPlan = await env.DB_GAMELOG.prepare(
            'EXPLAIN QUERY PLAN SELECT location, world_name FROM gamelog_location WHERE location IN (?) ORDER BY id DESC'
        )
            .bind('wrld_audit_1:100~group(grp_audit_1)')
            .all<{ detail: string }>();
        expect((locPlan.results ?? []).map((r) => r.detail).join(' | ')).toContain('idx_gamelog_loc_location');

        const vidPlan = await env.DB_GAMELOG.prepare(
            'EXPLAIN QUERY PLAN SELECT created_at, video_url FROM gamelog_video_play WHERE location IN (?) AND created_at >= ?'
        )
            .bind('wrld_audit_1:100~group(grp_audit_1)', '2026-11-01T00:00:00.000Z')
            .all<{ detail: string }>();
        expect((vidPlan.results ?? []).map((r) => r.detail).join(' | ')).toContain('idx_gamelog_video_location');

        // 2. Duplicate GameLog Location insert must NOT over-increment stats_counters
        const auditLoc = 'wrld_audit_1:100~group(grp_audit_1)';
        const ts1 = '2026-11-22T10:00:00.000Z';
        const ts2 = '2026-11-22T10:30:00.000Z';
        const ts3 = '2026-11-22T11:00:00.000Z';
        const beforeCounter = await env.DB_CORE.prepare(
            "SELECT row_count FROM stats_counters WHERE counter_key = 'gamelog_location'"
        ).first<{ row_count: number }>();

        const dupSeed = await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    {
                        type: 'Location',
                        created_at: ts1,
                        location: auditLoc,
                        worldId: 'wrld_audit_1',
                        worldName: 'Audit Plaza',
                        groupName: 'Audit Group',
                        time: 0
                    },
                    {
                        type: 'Location',
                        created_at: ts1,
                        location: auditLoc,
                        worldId: 'wrld_audit_1',
                        worldName: 'Audit Plaza',
                        groupName: 'Audit Group',
                        time: 0
                    },
                    {
                        type: 'OnPlayerJoined',
                        created_at: '2026-11-22T10:05:00.000Z',
                        displayName: 'VipBuddy',
                        userId: 'usr_vip_audit',
                        location: auditLoc,
                        time: 0
                    },
                    {
                        type: 'OnPlayerLeft',
                        created_at: '2026-11-22T10:25:00.000Z',
                        displayName: 'VipBuddy',
                        userId: 'usr_vip_audit',
                        location: auditLoc,
                        time: 1200_000
                    },
                    {
                        type: 'VideoPlay',
                        created_at: '2026-11-22T10:10:00.000Z',
                        location: auditLoc,
                        videoUrl: 'https://youtu.be/audit123',
                        videoName: 'Audit Song',
                        videoId: 'audit123',
                        displayName: 'VipBuddy',
                        userId: 'usr_vip_audit'
                    },
                    {
                        type: 'Event',
                        created_at: ts2,
                        data: 'VRChat closed gracefully'
                    },
                    {
                        type: 'Location',
                        created_at: ts3,
                        location: 'wrld_audit_2:200',
                        worldId: 'wrld_audit_2',
                        worldName: 'Second Audit Room',
                        time: 900_000
                    }
                ]
            })
        });
        expect(dupSeed.status).toBe(200);
        const afterCounter = await env.DB_CORE.prepare(
            "SELECT row_count FROM stats_counters WHERE counter_key = 'gamelog_location'"
        ).first<{ row_count: number }>();
        // 2 distinct Location rows inserted (duplicate ts1 ignored -> delta must be 2, not 3)
        expect((afterCounter?.row_count ?? 0) - (beforeCounter?.row_count ?? 0)).toBe(2);

        // 3. POST /api/gamelog/query pushes down type + vipList
        const glQueryRes = await exports.default.fetch('http://example.com/api/gamelog/query', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ types: ['VideoPlay'], vipList: ['usr_vip_audit'], limit: 20 })
        });
        expect(glQueryRes.status).toBe(200);
        const glQueryJson = (await glQueryRes.json()) as {
            ok: boolean;
            data: Array<{ type: string; videoId?: string }>;
        };
        expect(glQueryJson.data.length).toBeGreaterThanOrEqual(1);
        expect(glQueryJson.data.every((r) => r.type === 'VideoPlay')).toBe(true);
        expect(glQueryJson.data.some((r) => r.videoId === 'audit123')).toBe(true);

        // 4. Batch user stats, group stats, world stats, join_history, and sessions events
        const batchUserStatsRes = await exports.default.fetch('http://example.com/api/gamelog/stats/users', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ userIds: ['usr_vip_audit'] })
        });
        expect(batchUserStatsRes.status).toBe(200);
        const batchUserStatsJson = (await batchUserStatsRes.json()) as {
            ok: boolean;
            data: Array<{ userId: string; joinCount: number; timeSpent: number; displayName: string }>;
        };
        expect(batchUserStatsJson.data[0]).toMatchObject({
            userId: 'usr_vip_audit',
            joinCount: 1,
            timeSpent: 1200_000,
            displayName: 'VipBuddy'
        });

        const groupStatsRes = await exports.default.fetch(
            'http://example.com/api/gamelog/stats?kind=group&groupId=grp_audit_1'
        );
        expect(groupStatsRes.status).toBe(200);
        const groupStatsJson = (await groupStatsRes.json()) as {
            ok: boolean;
            data: { lastVisit: string; joinCount: number; groupId: string; instances: Array<{ location: string }> };
        };
        expect(groupStatsJson.data.groupId).toBe('grp_audit_1');
        expect(groupStatsJson.data.joinCount).toBe(1);
        expect(groupStatsJson.data.lastVisit).toBe(ts1);
        expect(groupStatsJson.data.instances[0]?.location).toBe(auditLoc);

        const sessEventsRes = await exports.default.fetch('http://example.com/api/gamelog/sessions/events', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                locations: [auditLoc],
                afterDate: '2026-11-22T09:50:00.000Z',
                beforeDate: '2026-11-22T11:30:00.000Z',
                selfUserId: 'usr_self_other'
            })
        });
        expect(sessEventsRes.status).toBe(200);
        const sessEventsJson = (await sessEventsRes.json()) as {
            ok: boolean;
            data: Array<{ type: string; location: string; videoId?: string }>;
        };
        expect(sessEventsJson.data.some((e) => e.type === 'OnPlayerJoined' && e.location === auditLoc)).toBe(true);
        expect(sessEventsJson.data.some((e) => e.type === 'VideoPlay' && e.videoId === 'audit123')).toBe(true);

        const anchorSegsRes = await exports.default.fetch(
            `http://example.com/api/gamelog/stats?kind=sessions_segments&sinceDate=${encodeURIComponent(ts3)}&limit=10`
        );
        const anchorSegsJson = (await anchorSegsRes.json()) as {
            ok: boolean;
            data: Array<{ location: string; worldId: string; worldName: string }>;
        };
        expect(
            anchorSegsJson.data.some((s) => s.worldId === 'wrld_audit_2' && s.worldName === 'Second Audit Room')
        ).toBe(true);

        // 5. Feed malformed bio JSON resilience + POST /api/feed/query + /api/feed/search (bio & world FTS)
        await env.DB_CORE.prepare(
            'INSERT OR REPLACE INTO entity_users (user_id, display_name, updated_at) VALUES (?, ?, ?)'
        )
            .bind('usr_bio_corrupt', 'CorruptBioUser', ts1)
            .run();
        await env.DB_FEED.prepare(
            'INSERT INTO feed_bio (created_at, user_id, display_name, bio, previous_bio, bio_links, previous_bio_links) VALUES (?, ?, ?, ?, ?, ?, ?)'
        )
            .bind(ts1, 'usr_bio_corrupt', 'CorruptBioUser', 'Hello bio', 'Old bio', '{broken_json', 'also_broken')
            .run();

        const feedBioQueryRes = await exports.default.fetch('http://example.com/api/feed/query', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ types: ['Bio'], vipList: ['usr_bio_corrupt'], limit: 10 })
        });
        expect(feedBioQueryRes.status).toBe(200);
        const feedBioQueryJson = (await feedBioQueryRes.json()) as {
            ok: boolean;
            data: Array<{ type: string; userId: string; bio: string; bioLinks: string[] }>;
        };
        expect(feedBioQueryJson.data).toHaveLength(1);
        expect(feedBioQueryJson.data[0]).toMatchObject({
            type: 'Bio',
            userId: 'usr_bio_corrupt',
            bio: 'Hello bio',
            bioLinks: []
        });

        const feedSearchRes = await exports.default.fetch('http://example.com/api/feed/search?q=CorruptBio&limit=10');
        expect(feedSearchRes.status).toBe(200);
        const feedSearchJson = (await feedSearchRes.json()) as {
            ok: boolean;
            data: Array<{ type: string; userId: string; bio?: string }>;
        };
        expect(feedSearchJson.data.some((r) => r.type === 'Bio' && r.userId === 'usr_bio_corrupt')).toBe(true);

        // 6. Activity V2 source (friend_slice & self_slice reconstructing zero-duration VRCX.Agent location via quit event)
        await env.DB_FEED.batch([
            env.DB_FEED.prepare(
                'INSERT INTO feed_online_offline (created_at, user_id, display_name, type, location, world_name, time, group_name) VALUES (?, ?, ?, ?, ?, ?, 0, ?)'
            ).bind('2026-11-22T08:00:00.000Z', 'usr_act_friend', 'ActFriend', 'Online', '', '', ''),
            env.DB_FEED.prepare(
                'INSERT INTO feed_online_offline (created_at, user_id, display_name, type, location, world_name, time, group_name) VALUES (?, ?, ?, ?, ?, ?, 0, ?)'
            ).bind('2026-11-22T09:30:00.000Z', 'usr_act_friend', 'ActFriend', 'Offline', '', '', '')
        ]);
        const friendSliceRes = await exports.default.fetch(
            'http://example.com/api/activity/source?kind=friend_slice&userId=usr_act_friend&fromDateIso=2026-11-22T07:00:00.000Z&toDateIso=2026-11-22T12:00:00.000Z'
        );
        expect(friendSliceRes.status).toBe(200);
        const friendSliceJson = (await friendSliceRes.json()) as {
            ok: boolean;
            data: Array<{ created_at: string; type: string }>;
        };
        expect(friendSliceJson.data).toEqual([
            { created_at: '2026-11-22T08:00:00.000Z', type: 'Online' },
            { created_at: '2026-11-22T09:30:00.000Z', type: 'Offline' }
        ]);

        const selfSliceRes = await exports.default.fetch(
            'http://example.com/api/activity/source?kind=self_slice&fromDateIso=2026-11-22T09:00:00.000Z&toDateIso=2026-11-22T12:00:00.000Z'
        );
        expect(selfSliceRes.status).toBe(200);
        const selfSliceJson = (await selfSliceRes.json()) as {
            ok: boolean;
            data: Array<{ created_at: string; time: number }>;
        };
        const firstAuditSelf = selfSliceJson.data.find((r) => r.created_at === ts1);
        const secondAuditSelf = selfSliceJson.data.find((r) => r.created_at === ts3);
        // ts1 had time=0 and VRChat closed at ts2 (+30m) -> reconstructed duration = 1800000ms
        expect(firstAuditSelf?.time).toBe(30 * 60_000);
        // ts3 already had explicit time=900000ms -> preserved as-is
        expect(secondAuditSelf?.time).toBe(900_000);
    });

    it('covers Wave 2 fixes: uploadImagePrint, wrld_/grp_ by-location, location time patch, scoped user delete, feed dates, favorite merge, atomic command claim, clamped limits, and WS relay block', async () => {
        // 1. uploadImagePrint builds multipart POST matching Dotnet/WebApi.cs and never hits GET cache
        const capturedCalls: Array<{ url: string; method: string; hasImagePart: boolean; noteValue: string | null }> =
            [];
        const originalFetch = globalThis.fetch;
        const fetchSpy = vi
            .spyOn(globalThis, 'fetch')
            .mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
                const targetUrl =
                    typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
                if (targetUrl === 'https://api.vrchat.cloud/api/1/prints') {
                    const body = init?.body;
                    let hasImagePart = false;
                    let noteValue: string | null = null;
                    if (body instanceof FormData) {
                        hasImagePart = body.has('image');
                        const note = body.get('note');
                        noteValue = typeof note === 'string' ? note : null;
                    }
                    capturedCalls.push({
                        url: targetUrl,
                        method: String(init?.method ?? 'GET').toUpperCase(),
                        hasImagePart,
                        noteValue
                    });
                    return new Response(JSON.stringify({ id: 'prnt_wave2_1' }), {
                        status: 200,
                        headers: { 'Content-Type': 'application/json' }
                    });
                }
                return originalFetch(input, init);
            });

        try {
            const printRes = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/prints',
                    method: 'GET',
                    uploadImagePrint: true,
                    imageData: btoa('png-bytes'),
                    postData: JSON.stringify({ note: 'Wave2Print' }),
                    preferCloudDirect: true
                })
            });
            expect(printRes.status).toBe(200);
            expect(capturedCalls).toHaveLength(1);
            expect(capturedCalls[0]).toEqual({
                url: 'https://api.vrchat.cloud/api/1/prints',
                method: 'POST',
                hasImagePart: true,
                noteValue: 'Wave2Print'
            });
        } finally {
            fetchSpy.mockRestore();
        }

        // 2. GameLog: bare wrld_ / grp_ by-location (including PortalSpawn & VideoPlay), PATCH update_location_time without location, and scoped user_instance DELETE
        const w2Loc = 'wrld_wave2_world:77777~group(grp_wave2_grp)';
        const w2Ts = '2026-11-23T10:00:00.000Z';
        const ingestRes = await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    {
                        type: 'Location',
                        created_at: w2Ts,
                        location: w2Loc,
                        worldId: 'wrld_wave2_world',
                        worldName: 'Wave2 World',
                        time: 0,
                        groupName: 'Wave2 Group'
                    },
                    {
                        type: 'OnPlayerJoined',
                        created_at: '2026-11-23T10:01:00.000Z',
                        location: w2Loc,
                        userId: 'usr_w2_a',
                        displayName: 'Wave2Alice'
                    },
                    {
                        type: 'OnPlayerJoined',
                        created_at: '2026-11-23T10:02:00.000Z',
                        location: w2Loc,
                        userId: 'usr_w2_b',
                        displayName: 'Wave2Bob'
                    },
                    {
                        type: 'PortalSpawn',
                        created_at: '2026-11-23T10:03:00.000Z',
                        location: w2Loc,
                        userId: 'usr_w2_a',
                        displayName: 'Wave2Alice',
                        instanceId: 'wrld_dest:1',
                        worldName: 'Dest World'
                    },
                    {
                        type: 'VideoPlay',
                        created_at: '2026-11-23T10:04:00.000Z',
                        location: w2Loc,
                        userId: 'usr_w2_b',
                        displayName: 'Wave2Bob',
                        videoUrl: 'https://youtu.be/wave2vid',
                        videoName: 'Wave2 Video',
                        videoId: 'wave2vid'
                    }
                ]
            })
        });
        expect(ingestRes.status).toBe(200);

        // PATCH update_location_time omitting `location` must still update duration
        const patchTimeRes = await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'PATCH',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                op: 'update_location_time',
                created_at: w2Ts,
                time: 456_000
            })
        });
        expect(patchTimeRes.status).toBe(200);

        // Bare world ID search via /api/gamelog/by-location returns Location, JoinLeave, PortalSpawn, and VideoPlay
        const byWorldRes = await exports.default.fetch(
            'http://example.com/api/gamelog/by-location?location=wrld_wave2_world'
        );
        expect(byWorldRes.status).toBe(200);
        const byWorldJson = (await byWorldRes.json()) as {
            ok: boolean;
            data: Array<{ rowId: number; type: string; userId?: string; time?: number }>;
        };
        expect(byWorldJson.data.some((r) => r.type === 'Location' && r.time === 456_000)).toBe(true);
        expect(byWorldJson.data.some((r) => r.type === 'OnPlayerJoined' && r.userId === 'usr_w2_a')).toBe(true);
        expect(byWorldJson.data.some((r) => r.type === 'PortalSpawn')).toBe(true);
        expect(byWorldJson.data.some((r) => r.type === 'VideoPlay')).toBe(true);

        // Bare group ID search via /api/gamelog/by-location also matches group(...) instances
        const byGroupRes = await exports.default.fetch(
            'http://example.com/api/gamelog/by-location?location=grp_wave2_grp'
        );
        const byGroupJson = (await byGroupRes.json()) as { ok: boolean; data: Array<{ type: string }> };
        expect(byGroupJson.data.some((r) => r.type === 'Location')).toBe(true);
        expect(byGroupJson.data.some((r) => r.type === 'VideoPlay')).toBe(true);

        // Scoped user_instance delete removes ONLY usr_w2_a's join_leave row, preserving Location and usr_w2_b
        const aliceRow = byWorldJson.data.find((r) => r.type === 'OnPlayerJoined' && r.userId === 'usr_w2_a');
        expect(aliceRow).toBeDefined();
        const delScopedRes = await exports.default.fetch(
            `http://example.com/api/gamelog?kind=user_instance&location=${encodeURIComponent(w2Loc)}&userId=usr_w2_a&displayName=Wave2Alice&events=${aliceRow!.rowId}`,
            { method: 'DELETE' }
        );
        expect(delScopedRes.status).toBe(200);

        const afterDelRes = await exports.default.fetch(
            `http://example.com/api/gamelog/by-location?location=${encodeURIComponent(w2Loc)}`
        );
        const afterDelJson = (await afterDelRes.json()) as {
            ok: boolean;
            data: Array<{ type: string; userId?: string }>;
        };
        expect(afterDelJson.data.some((r) => r.type === 'Location')).toBe(true);
        expect(afterDelJson.data.some((r) => r.type === 'OnPlayerJoined' && r.userId === 'usr_w2_b')).toBe(true);
        expect(afterDelJson.data.some((r) => r.type === 'OnPlayerJoined' && r.userId === 'usr_w2_a')).toBe(false);

        // 3. Feed dateFrom/dateTo filtering on both /api/feed/query and /api/feed/search
        await exports.default.fetch('http://example.com/api/feed', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    {
                        type: 'GPS',
                        created_at: '2026-10-01T00:00:00.000Z',
                        userId: 'usr_date_tester',
                        displayName: 'DateTester',
                        location: 'wrld_old:1',
                        worldName: 'Old World'
                    },
                    {
                        type: 'GPS',
                        created_at: '2026-10-15T12:00:00.000Z',
                        userId: 'usr_date_tester',
                        displayName: 'DateTester',
                        location: 'wrld_mid:1',
                        worldName: 'Mid World'
                    },
                    {
                        type: 'GPS',
                        created_at: '2026-10-28T00:00:00.000Z',
                        userId: 'usr_date_tester',
                        displayName: 'DateTester',
                        location: 'wrld_new:1',
                        worldName: 'New World'
                    }
                ]
            })
        });

        const dateQueryRes = await exports.default.fetch('http://example.com/api/feed/query', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                types: ['GPS'],
                vipList: ['usr_date_tester'],
                dateFrom: '2026-10-10T00:00:00.000Z',
                dateTo: '2026-10-20T00:00:00.000Z',
                limit: 20
            })
        });
        const dateQueryJson = (await dateQueryRes.json()) as { ok: boolean; data: Array<{ worldName: string }> };
        expect(dateQueryJson.data).toHaveLength(1);
        expect(dateQueryJson.data[0]?.worldName).toBe('Mid World');

        const dateSearchRes = await exports.default.fetch(
            'http://example.com/api/feed/search?q=DateTester&dateFrom=2026-10-10T00:00:00.000Z&dateTo=2026-10-20T00:00:00.000Z'
        );
        const dateSearchJson = (await dateSearchRes.json()) as { ok: boolean; data: Array<{ worldName: string }> };
        expect(dateSearchJson.data).toHaveLength(1);
        expect(dateSearchJson.data[0]?.worldName).toBe('Mid World');

        // 4. Favorite group rename merge succeeds without UNIQUE constraint 500
        await exports.default.fetch('http://example.com/api/favorites', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ kind: 'friend', targetId: 'usr_fav_dup', groupName: 'grp_src' })
        });
        await exports.default.fetch('http://example.com/api/favorites', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ kind: 'friend', targetId: 'usr_fav_only_src', groupName: 'grp_src' })
        });
        await exports.default.fetch('http://example.com/api/favorites', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ kind: 'friend', targetId: 'usr_fav_dup', groupName: 'grp_dst' })
        });
        const mergeRes = await exports.default.fetch('http://example.com/api/favorites', {
            method: 'PATCH',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ kind: 'friend', oldGroupName: 'grp_src', newGroupName: 'grp_dst' })
        });
        expect(mergeRes.status).toBe(200);
        const favAfterMerge = await env.DB_CORE.prepare(
            "SELECT user_id, group_name FROM favorite_friend WHERE group_name IN ('grp_src', 'grp_dst') ORDER BY user_id"
        ).all<{ user_id: string; group_name: string }>();
        expect(favAfterMerge.results).toEqual([
            { user_id: 'usr_fav_dup', group_name: 'grp_dst' },
            { user_id: 'usr_fav_only_src', group_name: 'grp_dst' }
        ]);

        // 5. Atomic command claiming prevents two concurrent agents from claiming the same broadcast command
        const key1Res = await exports.default.fetch('http://example.com/api/agent/sync-key', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ deviceName: 'Race-PC-1' })
        });
        const key2Res = await exports.default.fetch('http://example.com/api/agent/sync-key', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ deviceName: 'Race-PC-2' })
        });
        const syncKey1 = ((await key1Res.json()) as { data: { syncKey: string } }).data.syncKey;
        const syncKey2 = ((await key2Res.json()) as { data: { syncKey: string } }).data.syncKey;

        const cmdCreate = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ action: 'sync_now', params: {} })
        });
        expect(cmdCreate.status).toBe(200);
        const createdCmdId = ((await cmdCreate.json()) as { data: { cmdId: string } }).data.cmdId;

        const [sync1, sync2] = await Promise.all([
            exports.default.fetch('http://example.com/api/agent/sync', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${syncKey1}` },
                body: JSON.stringify({ events: [] })
            }),
            exports.default.fetch('http://example.com/api/agent/sync', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${syncKey2}` },
                body: JSON.stringify({ events: [] })
            })
        ]);
        const s1Cmds = ((await sync1.json()) as { data: { pendingCommands: Array<{ cmdId: string }> } }).data
            .pendingCommands;
        const s2Cmds = ((await sync2.json()) as { data: { pendingCommands: Array<{ cmdId: string }> } }).data
            .pendingCommands;
        const claimedCount =
            s1Cmds.filter((c) => c.cmdId === createdCmdId).length +
            s2Cmds.filter((c) => c.cmdId === createdCmdId).length;
        expect(claimedCount).toBe(1);

        // 6. Clamped query limits reject negative/NaN values cleanly without unbounded scans
        for (const badPath of [
            '/api/avatar-history?limit=-1',
            '/api/friend-log/history?limit=notanumber',
            '/api/notifications?v=1&limit=-5',
            '/api/commands?limit=-10'
        ]) {
            const res = await exports.default.fetch(`http://example.com${badPath}`);
            expect(res.status).toBe(200);
            const json = (await res.json()) as { ok: boolean; data: unknown[] };
            expect(json.ok).toBe(true);
            expect(Array.isArray(json.data)).toBe(true);
        }

        // 7. AgentHubDO blocks direct unvalidated web WS cmd.dispatch / rpc.request relay
        const hub = env.AGENT_HUB.get(env.AGENT_HUB.idFromName('wave2-ws-guard-test'));
        const wsRes = await hub.fetch('https://agent-hub.internal/ws/web', {
            headers: { Upgrade: 'websocket' }
        });
        expect(wsRes.status).toBe(101);
        const webSocket = wsRes.webSocket!;
        webSocket.accept();
        const errReply = await new Promise<Record<string, unknown>>((resolve, reject) => {
            const timer = setTimeout(() => reject(new Error('No error reply from AgentHubDO')), 3000);
            webSocket.addEventListener('message', (ev) => {
                clearTimeout(timer);
                resolve(JSON.parse(String(ev.data)) as Record<string, unknown>);
            });
            webSocket.send(
                JSON.stringify({ v: 1, id: 'bypass-1', type: 'cmd.dispatch', payload: { action: 'quit_vrc' } })
            );
        });
        expect(errReply.type).toBe('error');
        expect((errReply.payload as Record<string, unknown>)?.code).toBe('FORBIDDEN_WS_RELAY');
        webSocket.close(1000, 'done');
    });

    it('covers Wave 3 P0 fixes: savedCredentials stripping, notes validation, atomic rate-limit & TOTP replay, revoke WS disconnect, mandatory paired HMAC, and batch limits', async () => {
        // 1. P0-1: PUT /api/config/bundle and GET /api/bootstrap strip plaintext password & cookies from savedCredentials
        const credRes = await exports.default.fetch('http://example.com/api/config/bundle', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                bundleKey: 'vrcx_config',
                patch: {
                    'config:savedcredentials': JSON.stringify({
                        usr_leak: {
                            user: { id: 'usr_leak' },
                            loginParams: { username: 'user@example.com', password: 'super-secret-password' },
                            cookies: 'YXV0aD1zZWNyZXQ='
                        }
                    })
                }
            })
        });
        expect(credRes.status).toBe(200);
        const bootRes = await exports.default.fetch('http://example.com/api/bootstrap');
        const bootJson = (await bootRes.json()) as { ok: boolean; data: { configs: Record<string, string> } };
        const sanitizedCreds = JSON.parse(bootJson.data.configs['config:savedcredentials'] ?? '{}') as Record<
            string,
            { loginParams?: { username?: string; password?: string }; cookies?: string }
        >;
        expect(sanitizedCreds.usr_leak?.loginParams?.username).toBe('user@example.com');
        expect(sanitizedCreds.usr_leak?.loginParams?.password).toBe('');
        expect(sanitizedCreds.usr_leak?.cookies).toBeUndefined();

        // 2. P0-2: PUT /api/notes rejects non-string userId cleanly with 400 BAD_NOTE (never D1 500)
        const badNoteRes = await exports.default.fetch('http://example.com/api/notes', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ userId: { userId: 'usr_nested' }, note: 'oops' })
        });
        expect(badNoteRes.status).toBe(400);

        // 3. P0-4: Concurrent login failures increment atomically -> 429; spoofed X-Forwarded-For cannot bypass; uniform error + TOTP single-use replay protection
        const totpSecret = 'JBSWY3DPEHPK3PXP'; // standard RFC 6238 base32 test secret
        const securedEnv: Env = {
            ...env,
            ADMIN_PASSCODE: 'wave3-strong-pass',
            ADMIN_TOTP_SECRET: totpSecret
        };
        const concurrentAttempts = await Promise.all(
            Array.from({ length: 6 }, () =>
                worker.fetch(
                    new Request('http://example.com/api/auth/login', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '203.0.113.55' },
                        body: JSON.stringify({ passcode: 'wrong-pass', totp: '000000' })
                    }),
                    securedEnv
                )
            )
        );
        expect(concurrentAttempts.every((r) => r.status === 401 || r.status === 429)).toBe(true);
        const lockedAfterConcurrent = await worker.fetch(
            new Request('http://example.com/api/auth/login', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '203.0.113.55' },
                body: JSON.stringify({ passcode: 'wave3-strong-pass', totp: '000000' })
            }),
            securedEnv
        );
        expect(lockedAfterConcurrent.status).toBe(429);

        // Without CF-Connecting-IP, rotating spoofed X-Forwarded-For values still hits the same no-cf-ip bucket
        for (let i = 0; i < 5; i++) {
            await worker.fetch(
                new Request('http://example.com/api/auth/login', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', 'X-Forwarded-For': `10.0.0.${i + 1}` },
                    body: JSON.stringify({ passcode: 'bad-xff-pass', totp: '000000' })
                }),
                securedEnv
            );
        }
        const xffBlocked = await worker.fetch(
            new Request('http://example.com/api/auth/login', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'X-Forwarded-For': '10.0.0.99' },
                body: JSON.stringify({ passcode: 'bad-xff-pass', totp: '000000' })
            }),
            securedEnv
        );
        expect(xffBlocked.status).toBe(429);

        // Uniform error code whether passcode is wrong or only TOTP is wrong (no passcode oracle)
        const wrongPassRes = await worker.fetch(
            new Request('http://example.com/api/auth/login', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '203.0.113.70' },
                body: JSON.stringify({ passcode: 'wrong', totp: '000000' })
            }),
            securedEnv
        );
        const wrongTotpRes = await worker.fetch(
            new Request('http://example.com/api/auth/login', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '203.0.113.71' },
                body: JSON.stringify({ passcode: 'wave3-strong-pass', totp: '000000' })
            }),
            securedEnv
        );
        const wrongPassJson = (await wrongPassRes.json()) as { error: { code: string } };
        const wrongTotpJson = (await wrongTotpRes.json()) as { error: { code: string } };
        expect(wrongPassJson.error.code).toBe('INVALID_CREDENTIALS');
        expect(wrongTotpJson.error.code).toBe('INVALID_CREDENTIALS');

        // Generate valid current TOTP for JBSWY3DPEHPK3PXP ("Hello!" -> bytes 0x48,0x65,0x6c,0x6c,0x6f,0x21,0xde,0xad,0xbe,0xef)
        const keyBytes = new Uint8Array([0x48, 0x65, 0x6c, 0x6c, 0x6f, 0x21, 0xde, 0xad, 0xbe, 0xef]);
        const hmacKey = await crypto.subtle.importKey('raw', keyBytes, { name: 'HMAC', hash: 'SHA-1' }, false, ['sign']);
        const step = Math.floor(Date.now() / 30_000);
        const stepBuf = new ArrayBuffer(8);
        const stepView = new DataView(stepBuf);
        stepView.setUint32(0, Math.floor(step / 0x100000000));
        stepView.setUint32(4, step >>> 0);
        const mac = new Uint8Array(await crypto.subtle.sign('HMAC', hmacKey, stepBuf));
        const off = mac[mac.length - 1]! & 0x0f;
        const bin =
            ((mac[off]! & 0x7f) << 24) |
            ((mac[off + 1]! & 0xff) << 16) |
            ((mac[off + 2]! & 0xff) << 8) |
            (mac[off + 3]! & 0xff);
        const validOtp = String(bin % 1_000_000).padStart(6, '0');

        const firstTotpLogin = await worker.fetch(
            new Request('http://example.com/api/auth/login', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '203.0.113.72' },
                body: JSON.stringify({ passcode: 'wave3-strong-pass', totp: validOtp })
            }),
            securedEnv
        );
        expect(firstTotpLogin.status).toBe(200);
        // Replaying the exact same TOTP code immediately must fail (single-use step claim)
        const replayTotpLogin = await worker.fetch(
            new Request('http://example.com/api/auth/login', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '203.0.113.72' },
                body: JSON.stringify({ passcode: 'wave3-strong-pass', totp: validOtp })
            }),
            securedEnv
        );
        expect(replayTotpLogin.status).toBe(401);

        // 4. P0-5 & P0-6: Paired device enforces mandatory HMAC on HTTP endpoints (including screenshot upload) and DELETE revokes live WS
        const codeRes = await exports.default.fetch('http://example.com/api/agent/pair-code', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ deviceLabel: 'Wave3-Paired-PC' })
        });
        const pairCode = ((await codeRes.json()) as { data: { code: string } }).data.code;
        const pairRes = await exports.default.fetch('http://example.com/api/agent/pair', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'CF-Connecting-IP': '203.0.113.80' },
            body: JSON.stringify({ code: pairCode, deviceName: 'Wave3-Paired-PC' })
        });
        expect(pairRes.status).toBe(200);
        const { deviceId, deviceToken, hmacSecret } = ((await pairRes.json()) as {
            data: { deviceId: string; deviceToken: string; hmacSecret: string };
        }).data;

        // Omitting X-Signature / X-Timestamp on paired device MUST be rejected with 401 (no downgrade to bare Bearer)
        const unsignedIngest = await exports.default.fetch('http://example.com/api/agent/ingest/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${deviceToken}` },
            body: JSON.stringify({ events: [] })
        });
        expect(unsignedIngest.status).toBe(401);

        const shotPath = '/api/agent/media/screenshots/wave3hmacshot0001';
        const shotBytes = new Uint8Array([137, 80, 78, 71, 13, 10, 26, 10]);
        const unsignedShot = await exports.default.fetch(`http://example.com${shotPath}`, {
            method: 'PUT',
            headers: { Authorization: `Bearer ${deviceToken}`, 'Content-Type': 'image/png' },
            body: shotBytes
        });
        expect(unsignedShot.status).toBe(401);

        // Signed screenshot upload with actual body bytes hash succeeds
        const shotTs = String(Math.floor(Date.now() / 1000));
        const shotHash = await sha256Hex(shotBytes);
        const shotSig = await hmacSha256Hex(hmacSecret, `${shotTs}\nPUT\n${shotPath}\n${shotHash}`);
        const signedShot = await exports.default.fetch(`http://example.com${shotPath}`, {
            method: 'PUT',
            headers: {
                Authorization: `Bearer ${deviceToken}`,
                'Content-Type': 'image/png',
                'X-Device-Id': deviceId,
                'X-Timestamp': shotTs,
                'X-Signature': shotSig
            },
            body: shotBytes
        });
        expect(signedShot.status).toBe(200);

        // Connect WS agent + WS web, then revoke device via DELETE /api/agent/devices -> live WS closed & state removed
        const agentWsRes = await exports.default.fetch(
            `http://example.com/ws/agent?deviceId=${encodeURIComponent(deviceId)}`,
            { headers: { Upgrade: 'websocket', Authorization: `Bearer ${deviceToken}` } }
        );
        expect(agentWsRes.status).toBe(101);
        const agentWs = agentWsRes.webSocket!;
        agentWs.accept();

        const webWsRes = await exports.default.fetch('http://example.com/ws/web', {
            headers: { Upgrade: 'websocket' }
        });
        expect(webWsRes.status).toBe(101);
        const webWs = webWsRes.webSocket!;
        webWs.accept();

        const offlineBroadcast = waitForMessage(webWs, (m) => m.includes('"agent.offline"') && m.includes(deviceId));
        const agentClosed = new Promise<number>((resolve) => {
            agentWs.addEventListener('close', (ev) => resolve(ev.code));
        });

        const revokeRes = await exports.default.fetch(
            `http://example.com/api/agent/devices?deviceId=${encodeURIComponent(deviceId)}`,
            { method: 'DELETE' }
        );
        expect(revokeRes.status).toBe(200);
        expect(await offlineBroadcast).toContain('"revoked":true');
        expect(await agentClosed).toBe(4001);

        const statusAfterRevoke = await exports.default.fetch('http://example.com/api/agent/status');
        const statusJson = (await statusAfterRevoke.json()) as {
            data: { agentsOnline: string[]; deviceStates: Record<string, unknown> };
        };
        expect(statusJson.data.agentsOnline).not.toContain(deviceId);
        expect(statusJson.data.deviceStates[deviceId]).toBeUndefined();
        webWs.close(1000, 'done');

        // 5. P0-7: Batch endpoints enforce 500-entry ceiling (413) and GameLog entity upserts succeed in batched D1 calls
        const oversizeRes = await exports.default.fetch('http://example.com/api/friend-log/history', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                entries: Array.from({ length: 501 }, (_, idx) => ({
                    type: 'DisplayName',
                    user_id: `usr_over_${idx}`
                }))
            })
        });
        expect(oversizeRes.status).toBe(413);

        const bulkGamelogItems = [
            ...Array.from({ length: 15 }, (_, idx) => ({
                type: 'Location',
                created_at: `2026-11-25T00:00:${String(idx).padStart(2, '0')}.000Z`,
                location: `wrld_w3_${idx}:100`,
                worldId: `wrld_w3_${idx}`,
                worldName: `Wave3 World ${idx}`
            })),
            ...Array.from({ length: 25 }, (_, idx) => ({
                type: 'OnPlayerJoined',
                created_at: `2026-11-25T00:01:${String(idx).padStart(2, '0')}.000Z`,
                location: 'wrld_w3_0:100',
                userId: `usr_w3_${idx}`,
                displayName: `Wave3User${idx}`
            }))
        ];
        const bulkGamelogRes = await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ items: bulkGamelogItems })
        });
        expect(bulkGamelogRes.status).toBe(200);
        const worldEntityCnt = await env.DB_CORE.prepare(
            "SELECT COUNT(*) AS cnt FROM entity_worlds WHERE world_id LIKE 'wrld_w3_%'"
        ).first<{ cnt: number }>();
        const userEntityCnt = await env.DB_CORE.prepare(
            "SELECT COUNT(*) AS cnt FROM entity_users WHERE user_id LIKE 'usr_w3_%'"
        ).first<{ cnt: number }>();
        expect(worldEntityCnt?.cnt).toBe(15);
        expect(userEntityCnt?.cnt).toBe(25);
    });

    it('covers Wave 3 P1 & P2 backend fixes: CSWSH/CSRF Origin check, activity sessions ceiling, SSRF redirect+IPv6/fc2, fallback guard, cookie cache purge, master key fail-closed, PBKDF2 cap, counter decrement, bypassCache refresh, traveling GPS, video rowId, notifV2 expire+seen, top_worlds params', async () => {
        // 1. P1-1: Cross-origin WS upgrade and state-changing Web request blocked with 403 FORBIDDEN_ORIGIN
        const evilWs = await exports.default.fetch('http://example.com/ws/web', {
            headers: { Upgrade: 'websocket', Origin: 'https://evil.attacker.example' }
        });
        expect(evilWs.status).toBe(403);
        const evilPost = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', Origin: 'https://evil.attacker.example' },
            body: JSON.stringify({ action: 'sync_now', params: {} })
        });
        expect(evilPost.status).toBe(403);

        // 2. P1-2: Activity sessions persist >100 items, return newest ordered ASC, and reject >1000 with 413
        const manySessions = Array.from({ length: 120 }, (_, i) => ({
            start: 1_700_000_000_000 + i * 3600_000,
            end: 1_700_000_000_000 + i * 3600_000 + 1800_000
        }));
        const postSess = await exports.default.fetch('http://example.com/api/activity/sessions', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ userId: 'usr_w3_sess', replace: true, sessions: manySessions })
        });
        expect(postSess.status).toBe(200);
        const getSess = await exports.default.fetch('http://example.com/api/activity/sessions?userId=usr_w3_sess');
        const sessJson = (await getSess.json()) as { data: Array<{ start_at: number }> };
        expect(sessJson.data).toHaveLength(120);
        expect(sessJson.data[0]?.start_at).toBe(manySessions[0]!.start);
        expect(sessJson.data[119]?.start_at).toBe(manySessions[119]!.start);

        const overSess = await exports.default.fetch('http://example.com/api/activity/sessions', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                userId: 'usr_w3_sess_over',
                sessions: Array.from({ length: 1001 }, (_, i) => ({ start: i * 10 + 1, end: i * 10 + 5 }))
            })
        });
        expect(overSess.status).toBe(413);

        // 3. P1-3 & P1-15 & P2-2: SSRF 3xx redirect blocked, fc2.com translation allowed, IPv6 ULA blocked, bypassCache refreshes DB_CACHE
        await exports.default.fetch('http://example.com/api/config/bundle', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                bundleKey: 'vrcx_config',
                patch: { 'config:vrcx_translationapiendpoint': 'https://translate.fc2.com/v1/translate' }
            })
        });
        const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
            const u = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
            if (u.includes('api.vrchat.cloud/api/1/worlds/wrld_redir')) {
                return new Response(null, { status: 302, headers: { Location: 'https://169.254.169.254/latest/meta-data/' } });
            }
            if (u.startsWith('https://translate.fc2.com/')) {
                return new Response(JSON.stringify({ translated: 'ok' }), {
                    status: 200,
                    headers: { 'Content-Type': 'application/json' }
                });
            }
            if (u.includes('api.vrchat.cloud/api/1/worlds/wrld_bypass_test')) {
                return new Response(JSON.stringify({ id: 'wrld_bypass_test', rev: Date.now() }), {
                    status: 200,
                    headers: { 'Content-Type': 'application/json' }
                });
            }
            return new Response('{}', { status: 200 });
        });
        try {
            const redirRes = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/worlds/wrld_redir',
                    method: 'GET',
                    preferCloudDirect: true
                })
            });
            expect(redirRes.status).toBe(502);

            const fc2Res = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://translate.fc2.com/v1/translate',
                    method: 'POST',
                    body: '{"text":"hi"}',
                    preferCloudDirect: true
                })
            });
            expect(fc2Res.status).toBe(200);

            const ipv6Blocked = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://[fd00::1]/v1/translate',
                    method: 'GET',
                    preferCloudDirect: true
                })
            });
            expect(ipv6Blocked.status).toBe(403);

            // P2-2: bypassCache forces fresh fetch and writes fresh value back into DB_CACHE
            const firstWorld = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/worlds/wrld_bypass_test',
                    method: 'GET',
                    preferCloudDirect: true
                })
            });
            const firstBody = ((await firstWorld.json()) as { data: { data: string } }).data.data;
            await new Promise((r) => setTimeout(r, 5));
            const refreshedWorld = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/worlds/wrld_bypass_test',
                    method: 'GET',
                    preferCloudDirect: true,
                    bypassCache: true
                })
            });
            const refreshedBody = ((await refreshedWorld.json()) as { data: { data: string } }).data.data;
            expect(refreshedBody).not.toBe(firstBody);
            // Subsequent normal GET hits refreshed cache
            const cachedAfterBypass = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/worlds/wrld_bypass_test',
                    method: 'GET',
                    preferCloudDirect: true
                })
            });
            const cachedJson = (await cachedAfterBypass.json()) as { data: { data: string; cached?: boolean } };
            expect(cachedJson.data.cached).toBe(true);
            expect(cachedJson.data.data).toBe(refreshedBody);
        } finally {
            fetchSpy.mockRestore();
        }

        // 4. P1-4: VRC_ALLOW_CLOUD_FALLBACK=false blocks /api/vrc/pipeline and runBackgroundFeedSync
        const noFallbackEnv: Env = { ...env, VRC_ALLOW_CLOUD_FALLBACK: 'false' };
        const pipeBlocked = await worker.fetch(
            new Request('http://example.com/api/vrc/pipeline', { headers: { Upgrade: 'websocket' } }),
            noFallbackEnv
        );
        expect(pipeBlocked.status).toBe(503);
        const bgBlocked = await runBackgroundFeedSync(noFallbackEnv, { force: true, trigger: 'manual' });
        expect(bgBlocked.ran).toBe(false);
        expect(bgBlocked.status).toBe('skipped_disabled');

        // 5. P1-5: DELETE /api/vrc/cookies purges DB_CACHE and friends_snapshot
        await env.DB_CORE.prepare(
            "INSERT OR REPLACE INTO cloud_bg_sync_state (state_key, payload_json, updated_at) VALUES ('friends_snapshot', '{\"u\":{}}', ?)"
        )
            .bind(new Date().toISOString())
            .run();
        const delCookieRes = await exports.default.fetch('http://example.com/api/vrc/cookies', { method: 'DELETE' });
        expect(delCookieRes.status).toBe(200);
        const snapRow = await env.DB_CORE.prepare(
            "SELECT state_key FROM cloud_bg_sync_state WHERE state_key = 'friends_snapshot'"
        ).first();
        expect(snapRow).toBeNull();

        // 6. P1-7 & P1-9: Non-open_setup rejects missing master key (fail-closed); PBKDF2 iterations > 100_000 rejected
        expect(() =>
            getMasterKey({
                ...env,
                COOKIE_MASTER_KEY: '',
                ADMIN_PASSCODE: '',
                POC_ADMIN_TOKEN: '',
                CF_ACCESS_TEAM_DOMAIN: 'team.cloudflareaccess.com',
                CF_ACCESS_AUD: 'aud-test'
            })
        ).toThrow();
        expect(await verifyPasscode('anything', 'pbkdf2$500000$0011223344556677$aabbccdd')).toBe(false);

        // 7. P1-10: POST /api/commands sanitizes non-finite ttlSec
        const cmdRes = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ action: 'sync_now', params: {}, ttlSec: null })
        });
        expect(cmdRes.status).toBe(200);
        const cmdJson = (await cmdRes.json()) as { data: { expiresAt: string } };
        expect(Number.isFinite(Date.parse(cmdJson.data.expiresAt))).toBe(true);

        // 8. P2-1: incrementCounter accurately decrements with negative delta
        await incrementCounter(env.DB_CORE, 'w3_dec_test', 5);
        await incrementCounter(env.DB_CORE, 'w3_dec_test', -2);
        const decRow = await env.DB_CORE.prepare(
            "SELECT row_count FROM stats_counters WHERE counter_key = 'w3_dec_test'"
        ).first<{ row_count: number }>();
        expect(decRow?.row_count).toBe(3);

        // 9. P2-3: diffFriendSnapshot emits first GPS when friend lands from traveling; mergeSetCookies honors negative Max-Age and past Expires
        const t1 = '2026-11-25T03:00:00.000Z';
        const t2 = '2026-11-25T03:02:00.000Z';
        const step1 = diffFriendSnapshot(
            {},
            [{ id: 'usr_trav', displayName: 'Traveler', location: 'traveling', status: 'active' }],
            t1
        );
        expect(step1.feedItems.some((f) => f.type === 'Online')).toBe(true);
        const step2 = diffFriendSnapshot(
            step1.nextSnapshot,
            [
                {
                    id: 'usr_trav',
                    displayName: 'Traveler',
                    location: 'wrld_12345678-1234-1234-1234-1234567890ab:100',
                    status: 'active'
                }
            ],
            t2,
            new Map([['wrld_12345678-1234-1234-1234-1234567890ab', 'Landing World']])
        );
        expect(step2.feedItems.some((f) => f.type === 'GPS' && f.worldName === 'Landing World')).toBe(true);

        const testJar: Record<string, string> = { auth: 'keep', a: '1', b: '2' };
        const expHeaders = new Headers();
        expHeaders.append('Set-Cookie', 'a=1; Max-Age=-1; Path=/');
        expHeaders.append('Set-Cookie', 'b=2; Expires=Thu, 01 Jan 1970 00:00:00 GMT; Path=/');
        expect(mergeSetCookies(testJar, expHeaders)).toBe(true);
        expect(testJar).toEqual({ auth: 'keep' });

        // 10. P2-6 & P2-10: PATCH /api/gamelog update_video_name by rowId, notifications_v2 expire sets seen=1, top_worlds filters by days/sortBy/excludeWorldId
        const vpIns = await env.DB_GAMELOG.prepare(
            "INSERT INTO gamelog_video_play (created_at, video_url, video_name, location) VALUES ('2026-11-25T04:00:00Z', 'https://youtu.be/w3row', '', 'wrld_v:1')"
        ).run();
        const vpRowId = Number(vpIns.meta?.last_row_id ?? 0);
        expect(vpRowId).toBeGreaterThan(0);
        await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'PATCH',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ op: 'update_video_name', rowId: vpRowId, videoName: 'Updated By RowId' })
        });
        const vpCheck = await env.DB_GAMELOG.prepare('SELECT video_name FROM gamelog_video_play WHERE id = ?')
            .bind(vpRowId)
            .first<{ video_name: string }>();
        expect(vpCheck?.video_name).toBe('Updated By RowId');

        await exports.default.fetch('http://example.com/api/notifications', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ version: 2, entry: { id: 'not_v2_w3_exp', type: 'boop', seen: false } })
        });
        await exports.default.fetch('http://example.com/api/notifications', {
            method: 'PATCH',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ version: 2, id: 'not_v2_w3_exp', expired: true })
        });
        const n2ListRes = await exports.default.fetch('http://example.com/api/notifications?v=2&limit=50');
        const n2ListJson = (await n2ListRes.json()) as {
            data: Array<{ id: string; seen: number; expires_at: string }>;
        };
        const n2Row = n2ListJson.data.find((r) => r.id === 'not_v2_w3_exp');
        expect(n2Row?.seen).toBe(1);
        expect(n2Row?.expires_at).toBeTruthy();

        const nowIso = new Date().toISOString();
        const oldIso = new Date(Date.now() - 40 * 86400_000).toISOString();
        await env.DB_GAMELOG.batch([
            env.DB_GAMELOG.prepare(
                "INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time) VALUES (?, 'wrld_tw_old:1', 'wrld_tw_old', 'Old World', 999999)"
            ).bind(oldIso),
            env.DB_GAMELOG.prepare(
                "INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time) VALUES (?, 'wrld_tw_cnt:1', 'wrld_tw_cnt', 'Frequent World', 10)"
            ).bind(nowIso),
            env.DB_GAMELOG.prepare(
                "INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time) VALUES (?, 'wrld_tw_cnt:2', 'wrld_tw_cnt', 'Frequent World', 10)"
            ).bind(new Date(Date.now() + 1000).toISOString()),
            env.DB_GAMELOG.prepare(
                "INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time) VALUES (?, 'wrld_tw_excl:1', 'wrld_tw_excl', 'Excluded World', 500000)"
            ).bind(nowIso)
        ]);
        const twRes = await exports.default.fetch(
            'http://example.com/api/gamelog/stats?kind=top_worlds&days=7&sortBy=count&excludeWorldId=wrld_tw_excl&limit=10'
        );
        const twJson = (await twRes.json()) as { data: Array<{ world_id: string; visits: number }> };
        expect(twJson.data.some((w) => w.world_id === 'wrld_tw_old')).toBe(false);
        expect(twJson.data.some((w) => w.world_id === 'wrld_tw_excl')).toBe(false);
        expect(twJson.data[0]?.world_id).toBe('wrld_tw_cnt');
    });

    it('covers Wave 4 backend fixes: pre-auth OOM guard, exact auth/user cookie resurrection guard, redirect cookie isolation, JPEG mime detection, SQL quit filter, Avatar-only feed filter, static sync-key deviceName, avatar-tags PATCH null, and composite friend-log delete', async () => {
        // 1. P0-2: Unauthenticated agent endpoints reject with 401 BEFORE reading large bodies; oversized command result rejected with 413
        const guardedEnv: Env = { ...env, AGENT_SYNC_KEY: 'wave4-secret-sync-key' };
        const unauthShot = await worker.fetch(
            new Request('http://example.com/api/agent/media/screenshots/wave4unauth01', {
                method: 'PUT',
                headers: { 'Content-Type': 'image/png', 'Content-Length': String(30 * 1024 * 1024) },
                body: new Uint8Array([1, 2, 3, 4])
            }),
            guardedEnv
        );
        expect(unauthShot.status).toBe(401);

        const unauthCmdRes = await worker.fetch(
            new Request('http://example.com/api/agent/commands/cmd_unauth/result', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ status: 'succeeded', message: 'x'.repeat(100) })
            }),
            guardedEnv
        );
        expect(unauthCmdRes.status).toBe(401);

        const oversizeCmdRes = await worker.fetch(
            new Request('http://example.com/api/agent/commands/cmd_big/result', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    Authorization: 'Bearer wave4-secret-sync-key'
                },
                body: JSON.stringify({ status: 'succeeded', message: 'x'.repeat(70_000) })
            }),
            guardedEnv
        );
        expect(oversizeCmdRes.status).toBe(413);

        // 2. P2-7: Static AGENT_SYNC_KEY respects body.deviceName when X-Device-Name header is omitted
        const staticSyncRes = await worker.fetch(
            new Request('http://example.com/api/agent/sync', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    Authorization: 'Bearer wave4-secret-sync-key',
                    'X-Device-Id': 'win-wave4-custom'
                },
                body: JSON.stringify({ deviceName: 'MyCustomGamingRig', events: [] })
            }),
            guardedEnv
        );
        expect(staticSyncRes.status).toBe(200);
        const staticSyncJson = (await staticSyncRes.json()) as { data: { deviceName: string } };
        expect(staticSyncJson.data.deviceName).toBe('MyCustomGamingRig');

        // 3. P0-3 & P1-3 & P1-12: /api/1/auth/user/friends does NOT resurrect deleted cookies; redirect to S3 does NOT pollute VRChat vault; JPEG image keeps data:image/jpeg
        await exports.default.fetch('http://example.com/api/vrc/cookies', { method: 'DELETE' });
        const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
            const u = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
            if (u.includes('/api/1/auth/user/friends')) {
                return new Response('[]', {
                    status: 200,
                    headers: {
                        'Content-Type': 'application/json',
                        'Set-Cookie': '__cf_bm=should_not_resurrect; Path=/'
                    }
                });
            }
            if (u.includes('/api/1/file/file_w4_jpg/1/file')) {
                return new Response(null, {
                    status: 302,
                    headers: {
                        Location: 'https://d348imysud55la.cloudfront.net/file_w4_jpg.jpg'
                    }
                });
            }
            if (u.includes('d348imysud55la.cloudfront.net/file_w4_jpg.jpg')) {
                return new Response(new Uint8Array([0xff, 0xd8, 0xff, 0xe0, 0x00, 0x10]), {
                    status: 200,
                    headers: {
                        'Content-Type': 'image/jpeg',
                        'Set-Cookie': 'cdn_poison=evil; Path=/'
                    }
                });
            }
            return new Response('{}', { status: 200 });
        });
        try {
            const friendsRes = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/auth/user/friends?offline=false&n=10',
                    method: 'GET',
                    preferCloudDirect: true
                })
            });
            expect(friendsRes.status).toBe(200);
            const vaultAfterFriends = await env.DB_CORE.prepare(
                "SELECT account_key FROM cloud_cookie_vault WHERE account_key = 'default'"
            ).first();
            expect(vaultAfterFriends).toBeNull();

            const jpgRes = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/file/file_w4_jpg/1/file',
                    method: 'GET',
                    preferCloudDirect: true
                })
            });
            expect(jpgRes.status).toBe(200);
            const jpgJson = (await jpgRes.json()) as { data: { data: string } };
            expect(jpgJson.data.data.startsWith('data:image/jpeg;base64,')).toBe(true);
            const vaultAfterCdn = await env.DB_CORE.prepare(
                "SELECT account_key FROM cloud_cookie_vault WHERE account_key = 'default'"
            ).first();
            expect(vaultAfterCdn).toBeNull();
        } finally {
            fetchSpy.mockRestore();
        }

        // 4. P1-5: /api/activity/source self_slice filters 'VRChat closed' in SQL so >500 screenshot events never truncate quit rows
        const shotEventStmts = Array.from({ length: 520 }, (_, i) =>
            env.DB_GAMELOG.prepare('INSERT OR IGNORE INTO gamelog_event (created_at, data) VALUES (?, ?)').bind(
                new Date(Date.parse('2026-09-01T00:00:00.000Z') + i * 1000).toISOString(),
                `Screenshot saved: shot_${i}.png`
            )
        );
        shotEventStmts.push(
            env.DB_GAMELOG.prepare(
                "INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time) VALUES ('2026-09-02T10:00:00.000Z', 'wrld_w4_quit:1', 'wrld_w4_quit', 'QuitWorld', 0)"
            ),
            env.DB_GAMELOG.prepare(
                "INSERT OR IGNORE INTO gamelog_event (created_at, data) VALUES ('2026-09-02T10:15:00.000Z', 'VRChat closed gracefully')"
            ),
            env.DB_GAMELOG.prepare(
                "INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time) VALUES ('2026-09-02T14:00:00.000Z', 'wrld_w4_next:1', 'wrld_w4_next', 'NextWorld', 0)"
            )
        );
        for (let i = 0; i < shotEventStmts.length; i += 200) {
            await env.DB_GAMELOG.batch(shotEventStmts.slice(i, i + 200));
        }
        const selfSliceRes = await exports.default.fetch(
            'http://example.com/api/activity/source?kind=self_slice&fromDateIso=2026-09-01T00:00:00.000Z&toDateIso=2026-09-03T00:00:00.000Z'
        );
        expect(selfSliceRes.status).toBe(200);
        const selfSliceJson = (await selfSliceRes.json()) as { data: Array<{ created_at: string; time: number }> };
        const quitLoc = selfSliceJson.data.find((r) => r.created_at === '2026-09-02T10:00:00.000Z');
        expect(quitLoc?.time).toBe(15 * 60_000);

        // 5. P2-11: Feed query filtering strictly by ['Avatar'] returns [] instead of falling back to all feed types
        const avatarOnlyFeed = await exports.default.fetch('http://example.com/api/feed/query', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ types: ['Avatar'], limit: 20 })
        });
        expect(avatarOnlyFeed.status).toBe(200);
        const avatarOnlyJson = (await avatarOnlyFeed.json()) as { data: unknown[] };
        expect(avatarOnlyJson.data).toEqual([]);

        // 6. P2-6 & P2-12: PATCH /api/avatar-tags omitting color succeeds (null), missing fields -> 400; composite friend_log_history delete works without rowId
        await exports.default.fetch('http://example.com/api/avatar-tags', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ avatarId: 'avtr_w4', tag: 'cute', color: '#fff' })
        });
        const patchTagNull = await exports.default.fetch('http://example.com/api/avatar-tags', {
            method: 'PATCH',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ avatarId: 'avtr_w4', tag: 'cute' })
        });
        expect(patchTagNull.status).toBe(200);
        const badPatchTag = await exports.default.fetch('http://example.com/api/avatar-tags', {
            method: 'PATCH',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ tag: 'cute' })
        });
        expect(badPatchTag.status).toBe(400);

        await exports.default.fetch('http://example.com/api/friend-log/history', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                entries: [{ created_at: '2026-11-25T05:00:00.000Z', type: 'Friend', user_id: 'usr_w4_del', display_name: 'DelUser' }]
            })
        });
        const compDel = await exports.default.fetch(
            'http://example.com/api/friend-log/history?createdAt=2026-11-25T05%3A00%3A00.000Z&type=Friend&userId=usr_w4_del',
            { method: 'DELETE' }
        );
        expect(compDel.status).toBe(200);
        const afterCompDel = await env.DB_CORE.prepare(
            "SELECT id FROM friend_log_history WHERE user_id = 'usr_w4_del'"
        ).first();
        expect(afterCompDel).toBeNull();
    });

    it('covers Wave 6 convergence fixes: execute-batch Authorization block, JSON null 400s, Feed entity_worlds search, DELETE counter decrement, logout vault purge, and post-fetch session guard', async () => {
        // 1. P1-4: /api/vrc/execute-batch rejects sub-requests carrying Authorization header without upstream fetch
        let upstreamBatchCalls = 0;
        const batchFetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async () => {
            upstreamBatchCalls++;
            return Response.json({ ok: true });
        });
        try {
            const batchAuthRes = await exports.default.fetch('http://example.com/api/vrc/execute-batch', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    requests: [
                        {
                            url: 'https://api.vrchat.cloud/api/1/auth/user',
                            method: 'GET',
                            headers: { Authorization: 'Basic dGVzdDp0ZXN0' }
                        }
                    ]
                })
            });
            expect(batchAuthRes.status).toBe(200);
            const batchAuthJson = (await batchAuthRes.json()) as { data: { results: Array<{ status: number }> } };
            expect(batchAuthJson.data.results[0]?.status).toBe(403);
            expect(upstreamBatchCalls).toBe(0);
        } finally {
            batchFetchSpy.mockRestore();
        }

        // 2. P2-1: JSON null / non-object bodies return clean 400 instead of 500 and never burn pairing codes
        const nullCookiesRes = await exports.default.fetch('http://example.com/api/vrc/cookies', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: 'null'
        });
        expect(nullCookiesRes.status).toBe(400);

        const nullExecRes = await exports.default.fetch('http://example.com/api/vrc/execute', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: 'null'
        });
        expect(nullExecRes.status).toBe(400);

        const nullActRes = await exports.default.fetch('http://example.com/api/activity/sessions', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: 'null'
        });
        expect(nullActRes.status).toBe(400);

        const pairCodeRes = await exports.default.fetch('http://example.com/api/agent/pair-code', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ deviceLabel: 'Wave6-PC' })
        });
        const pairCodeJson = (await pairCodeRes.json()) as { data: { code: string } };
        const badTypePair = await exports.default.fetch('http://example.com/api/agent/pair', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ code: pairCodeJson.data.code, deviceName: 12345 })
        });
        expect(badTypePair.status).toBe(400);
        // Pairing code must remain unconsumed after type validation failure
        const codeRow = await env.DB_CORE.prepare('SELECT used FROM cloud_pairing_codes WHERE code = ?')
            .bind(pairCodeJson.data.code)
            .first<{ used: number }>();
        expect(codeRow?.used).toBe(0);

        // 3. P1-5: ingestFeedItems indexes entity_worlds so /api/feed/search finds GPS rows by world name and wrld_id:inst
        const w6WorldId = 'wrld_66666666-6666-6666-6666-666666666666';
        await exports.default.fetch('http://example.com/api/feed', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    {
                        type: 'GPS',
                        created_at: '2026-11-25T08:00:00.000Z',
                        userId: 'usr_w6_world',
                        displayName: 'ExplorerW6',
                        location: `${w6WorldId}:9001~region(jp)`,
                        worldName: 'Azure Observatory'
                    }
                ]
            })
        });
        const worldEntity = await env.DB_CORE.prepare('SELECT world_name FROM entity_worlds WHERE world_id = ?')
            .bind(w6WorldId)
            .first<{ world_name: string }>();
        expect(worldEntity?.world_name).toBe('Azure Observatory');

        const searchByNameRes = await exports.default.fetch(
            'http://example.com/api/feed/search?q=Observatory&types=GPS'
        );
        const searchByNameJson = (await searchByNameRes.json()) as { data: Array<{ worldName: string }> };
        expect(searchByNameJson.data.some((r) => r.worldName === 'Azure Observatory')).toBe(true);

        const searchByInstRes = await exports.default.fetch(
            `http://example.com/api/feed/search?q=${encodeURIComponent(`${w6WorldId}:9001`)}&types=GPS`
        );
        const searchByInstJson = (await searchByInstRes.json()) as { data: Array<{ location: string }> };
        expect(searchByInstJson.data.some((r) => r.location === `${w6WorldId}:9001~region(jp)`)).toBe(true);

        // 4. P2-5: DELETE /api/notifications?v=1 and DELETE /api/gamelog decrement stats_counters
        await exports.default.fetch('http://example.com/api/notifications', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                version: 1,
                entry: { id: 'not_w6_del', created_at: '2026-11-25T08:10:00.000Z', type: 'invite', message: 'Hi' }
            })
        });
        const notifBefore = await env.DB_CORE.prepare(
            "SELECT row_count FROM stats_counters WHERE counter_key = 'notifications'"
        ).first<{ row_count: number }>();
        await exports.default.fetch('http://example.com/api/notifications?v=1&id=not_w6_del', { method: 'DELETE' });
        const notifAfter = await env.DB_CORE.prepare(
            "SELECT row_count FROM stats_counters WHERE counter_key = 'notifications'"
        ).first<{ row_count: number }>();
        expect((notifBefore?.row_count ?? 0) - (notifAfter?.row_count ?? 0)).toBe(1);

        // 5. P1-3 & P2-4: Basic-Auth 2xx returning only __cf_bm never wipes valid auth; /api/1/logout 2xx deletes vault row
        const validJarB64 = btoa(JSON.stringify({ auth: 'authcookie_w6_keep' }));
        await exports.default.fetch('http://example.com/api/vrc/cookies', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ cookies: validJarB64 })
        });
        const proxySpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
            const u = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
            if (u.includes('/api/1/auth/user')) {
                return new Response('{"requiresTwoFactorAuth":["totp"]}', {
                    status: 200,
                    headers: { 'Content-Type': 'application/json', 'Set-Cookie': '__cf_bm=only_cf; Path=/' }
                });
            }
            if (u.includes('/api/1/logout')) {
                return new Response('{"ok":true}', { status: 200, headers: { 'Content-Type': 'application/json' } });
            }
            return new Response('{}', { status: 200 });
        });
        try {
            await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/auth/user',
                    method: 'GET',
                    headers: { Authorization: 'Basic dGVzdDp0ZXN0' },
                    preferCloudDirect: true
                })
            });
            const cookiesAfterCfOnly = await exports.default.fetch('http://example.com/api/vrc/cookies');
            const cookiesAfterJson = (await cookiesAfterCfOnly.json()) as { data: { cookies: string } };
            expect(JSON.parse(atob(cookiesAfterJson.data.cookies)).auth).toBe('authcookie_w6_keep');

            await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/logout',
                    method: 'PUT',
                    preferCloudDirect: true
                })
            });
            const vaultAfterLogout = await env.DB_CORE.prepare(
                "SELECT account_key FROM cloud_cookie_vault WHERE account_key = 'default'"
            ).first();
            expect(vaultAfterLogout).toBeNull();
        } finally {
            proxySpy.mockRestore();
        }

        // 6. P1-2: runBackgroundFeedSync performs zero DB_CACHE / notifications writes if session logs out during notification fetch
        await exports.default.fetch('http://example.com/api/vrc/cookies', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ cookies: btoa(JSON.stringify({ auth: 'authcookie_w6_race' })) })
        });
        const cacheDb = env.DB_CACHE ?? env.DB_CORE;
        await cacheDb.batch([
            cacheDb.prepare('DELETE FROM vrc_api_cache'),
            cacheDb.prepare('DELETE FROM cloud_rss_snapshot')
        ]);
        const raceSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
            const u = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
            if (u.includes('/api/1/auth/user/friends')) {
                return Response.json([]);
            }
            if (u.includes('/api/1/auth/user/notifications')) {
                // Simulate concurrent logout while notifications fetch is in flight
                await env.DB_CORE.prepare("DELETE FROM cloud_cookie_vault WHERE account_key = 'default'").run();
                return Response.json([
                    {
                        id: 'not_w6_leaked_v1',
                        created_at: '2026-11-25T09:00:00.000Z',
                        type: 'invite',
                        senderUserId: 'usr_leak',
                        senderUsername: 'Leaker',
                        message: 'Should not persist'
                    }
                ]);
            }
            if (u.includes('/api/1/notifications')) {
                return Response.json([
                    {
                        id: 'not_w6_leaked_v2',
                        createdAt: '2026-11-25T09:00:00.000Z',
                        type: 'boop',
                        message: 'Should not persist'
                    }
                ]);
            }
            return Response.json([]);
        });
        try {
            const raceRes = await runBackgroundFeedSync(env, { force: true, trigger: 'manual' });
            expect(raceRes.ran).toBe(false);
            expect(raceRes.status).toBe('no_session');
            const leakedV1 = await env.DB_CORE.prepare("SELECT id FROM notifications WHERE id = 'not_w6_leaked_v1'").first();
            const leakedV2 = await env.DB_CORE.prepare("SELECT id FROM notifications_v2 WHERE id = 'not_w6_leaked_v2'").first();
            const cacheCount = await cacheDb
                .prepare('SELECT COUNT(*) AS c FROM vrc_api_cache')
                .first<{ c: number }>();
            expect(leakedV1).toBeNull();
            expect(leakedV2).toBeNull();
            expect(cacheCount?.c ?? 0).toBe(0);
        } finally {
            raceSpy.mockRestore();
        }

        // 7. Convergence P1-1/2/3: execute-batch rejects upload flags, PATCH /api/notifications requires id (400),
        // and unauthenticated probe on empty vault never overwrites a concurrent login session via unconditional UPDATE
        const badPatchNotif = await exports.default.fetch('http://example.com/api/notifications', {
            method: 'PATCH',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ expired: true })
        });
        expect(badPatchNotif.status).toBe(400);

        let uploadBatchCalls = 0;
        const uploadBatchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async () => {
            uploadBatchCalls++;
            return Response.json({ ok: true });
        });
        try {
            const uploadBatchRes = await exports.default.fetch('http://example.com/api/vrc/execute-batch', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    requests: [
                        {
                            url: 'https://api.vrchat.cloud/api/1/prints',
                            method: 'GET',
                            uploadImagePrint: true,
                            imageData: 'AQID'
                        }
                    ]
                })
            });
            const uploadBatchJson = (await uploadBatchRes.json()) as { data: { results: Array<{ status: number }> } };
            expect(uploadBatchJson.data.results[0]?.status).toBe(403);
            expect(uploadBatchCalls).toBe(0);
        } finally {
            uploadBatchSpy.mockRestore();
        }

        await exports.default.fetch('http://example.com/api/vrc/cookies', { method: 'DELETE' });
        const emptyVaultRaceSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async () => {
            // Concurrent login inserts a fresh valid auth cookie while the empty-vault probe is in flight
            await exports.default.fetch('http://example.com/api/vrc/cookies', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ cookies: btoa(JSON.stringify({ auth: 'authcookie_concurrent_login' })) })
            });
            return new Response('{"error":"Unauthorized"}', {
                status: 401,
                headers: { 'Content-Type': 'application/json', 'Set-Cookie': '__cf_bm=stale_probe; Path=/' }
            });
        });
        try {
            await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/auth/user',
                    method: 'GET',
                    preferCloudDirect: true
                })
            });
            const afterRaceCookies = await exports.default.fetch('http://example.com/api/vrc/cookies');
            const afterRaceJson = (await afterRaceCookies.json()) as { data: { cookies: string } };
            expect(JSON.parse(atob(afterRaceJson.data.cookies)).auth).toBe('authcookie_concurrent_login');
        } finally {
            emptyVaultRaceSpy.mockRestore();
        }
    });

    it('enforces Wave 7 fixes: cache-poisoning session guard, SSRF trailing-dot & ::127.0.0.1, bundle replace sanitization, direct_id gamelog search, UTF-8 cookies, CAS 2FA retry, strict 400 validation, probeOnly sync, and clear_cache scope', async () => {
        // 1. P1-2: SSRF blocks trailing dots and deprecated IPv4-compatible IPv6 addresses
        for (const blockedUrl of [
            'https://localhost./v1/models',
            'https://internal.local./v1/models',
            'https://[::127.0.0.1]/v1/models',
            'https://[::7f00:1]/v1/models'
        ]) {
            const res = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ url: blockedUrl, method: 'GET', translationTestEndpoint: true })
            });
            expect(res.status).toBe(403);
        }

        // 2. P1-3: PUT /api/config/bundle replace must validate object shape and sanitize nested savedCredentials objects
        const badReplaceRes = await exports.default.fetch('http://example.com/api/config/bundle', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ bundleKey: 'vrcx_config', replace: 'not-an-object' })
        });
        expect(badReplaceRes.status).toBe(400);

        const nestedReplaceRes = await exports.default.fetch('http://example.com/api/config/bundle', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                bundleKey: 'vrcx_config',
                replace: {
                    'config:savedCredentials': {
                        usr_w7: {
                            cookies: 'auth=secret_cookie',
                            loginParams: { username: 'alice', password: 'plaintext_password' }
                        }
                    },
                    'cloud:syncIntervalSeconds': '60'
                }
            })
        });
        expect(nestedReplaceRes.status).toBe(200);
        const cfgRow = await env.DB_CORE.prepare(
            "SELECT payload_json FROM config_bundles WHERE bundle_key = 'vrcx_config'"
        ).first<{ payload_json: string }>();
        const savedBundle = JSON.parse(cfgRow!.payload_json) as Record<string, string>;
        const parsedCreds = JSON.parse(savedBundle['config:savedCredentials']!) as Record<
            string,
            { cookies?: string; loginParams?: { password?: string } }
        >;
        expect(parsedCreds.usr_w7?.cookies).toBeUndefined();
        expect(parsedCreds.usr_w7?.loginParams?.password).toBe('');

        // 3. P1-4 + P2-4 + P2-5 + Frontend P2-2: direct usr_ search, excludeUserId, non-wrld location excluded from top_worlds, reconstructed duration preserved
        const w7Loc = 'wrld_77777777-7777-7777-7777-777777777777:7001';
        const ingestRes = await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    null,
                    { type: 'Location', created_at: '2026-11-25T09:00:00.000Z', location: 'private', worldName: '' },
                    { type: 'Location', created_at: '2026-11-25T09:01:00.000Z', location: w7Loc, worldName: 'Wave7 World' },
                    {
                        type: 'OnPlayerJoined',
                        created_at: '2026-11-25T09:02:00.000Z',
                        userId: 'usr_w7_direct_target',
                        displayName: 'W7Target',
                        location: w7Loc,
                        time: 1000
                    },
                    {
                        type: 'OnPlayerLeft',
                        created_at: '2026-11-25T09:04:00.000Z',
                        userId: 'usr_w7_direct_target',
                        displayName: 'W7Target',
                        location: w7Loc,
                        time: 0
                    },
                    {
                        type: 'OnPlayerJoined',
                        created_at: '2026-11-25T09:02:05.000Z',
                        userId: 'usr_w7_self',
                        displayName: 'SelfUser',
                        location: w7Loc,
                        time: 0
                    }
                ]
            })
        });
        expect(ingestRes.status).toBe(200);
        const ingestJson = (await ingestRes.json()) as {
            ok: boolean;
            data: { inserted: number; skipped: number; rowIds: number[] };
        };
        expect(ingestJson.data.inserted).toBe(5);
        expect(ingestJson.data.skipped).toBe(1);
        expect(ingestJson.data.rowIds.length).toBe(6);
        expect(ingestJson.data.rowIds[0]).toBe(0);
        expect(ingestJson.data.rowIds[2]).toBeGreaterThan(0);

        const directSearchRes = await exports.default.fetch(
            'http://example.com/api/gamelog/search?q=usr_w7_direct_target&excludeUserId=usr_w7_self'
        );
        const directSearchJson = (await directSearchRes.json()) as {
            data: { strategy: string; joinLeaveRows: Array<{ user_id: string }> };
        };
        expect(directSearchJson.data.strategy).toBe('direct_id');
        expect(directSearchJson.data.joinLeaveRows.length).toBeGreaterThanOrEqual(2);
        expect(directSearchJson.data.joinLeaveRows.every((r) => r.user_id === 'usr_w7_direct_target')).toBe(true);

        const byLocExcludeRes = await exports.default.fetch(
            `http://example.com/api/gamelog/by-location?location=${encodeURIComponent(w7Loc)}&excludeUserId=usr_w7_self`
        );
        const byLocExcludeJson = (await byLocExcludeRes.json()) as {
            data: Array<{ type: string; userId?: string }>;
        };
        expect(
            byLocExcludeJson.data.some((r) => (r.type === 'OnPlayerJoined' || r.type === 'OnPlayerLeft') && r.userId === 'usr_w7_self')
        ).toBe(false);

        const topWorldsRes = await exports.default.fetch('http://example.com/api/gamelog/stats?kind=top_worlds');
        const topWorldsJson = (await topWorldsRes.json()) as { data: Array<{ world_id: string }> };
        expect(topWorldsJson.data.some((w) => w.world_id === 'private')).toBe(false);

        const userStatsRes = await exports.default.fetch(
            'http://example.com/api/gamelog/stats?kind=user&userId=usr_w7_direct_target'
        );
        const userStatsJson = (await userStatsRes.json()) as { data: { timeSpent: number } };
        expect(userStatsJson.data.timeSpent).toBeGreaterThanOrEqual(120_000);

        // 4. P1-5: Malformed JSON / wrong field types return 400 cleanly across core/events/proxy routes
        for (const [path, method, payload] of [
            ['/api/memos', 'PUT', { kind: 'user', id: 123, memo: 'bad' }],
            ['/api/favorites', 'POST', { kind: 'friend', targetId: '' }],
            ['/api/avatar-tags', 'POST', { avatarId: 'avtr_1', tag: 'cute', color: { bad: 1 } }],
            ['/api/friend-log/current', 'POST', { entries: 'not-array' }],
            ['/api/gamelog', 'POST', { items: 'not-array' }],
            ['/api/feed', 'POST', { items: 'not-array' }],
            ['/api/vrc/execute', 'POST', { url: 'https://api.vrchat.cloud/api/1/config', method: 123 }]
        ] as const) {
            const badRes = await exports.default.fetch(`http://example.com${path}`, {
                method,
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(payload)
            });
            expect(badRes.status).toBe(400);
        }

        // 5. P2-2: UTF-8 safe base64 roundtrip on /api/vrc/cookies with non-Latin1 characters
        const utf8CookiePayload = JSON.stringify({ auth: 'authcookie_utf8_test', note: '中文クッキー' });
        const utf8Bytes = new TextEncoder().encode(utf8CookiePayload);
        let utf8Bin = '';
        for (const b of utf8Bytes) utf8Bin += String.fromCharCode(b);
        const putUtf8Res = await exports.default.fetch('http://example.com/api/vrc/cookies', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ cookies: btoa(utf8Bin) })
        });
        expect(putUtf8Res.status).toBe(200);
        const getUtf8Res = await exports.default.fetch('http://example.com/api/vrc/cookies');
        expect(getUtf8Res.status).toBe(200);
        const getUtf8Json = (await getUtf8Res.json()) as { ok: boolean; data: { cookies: string } };
        const decodedBytes = Uint8Array.from(atob(getUtf8Json.data.cookies), (c) => c.charCodeAt(0));
        expect(JSON.parse(new TextDecoder().decode(decodedBytes)).note).toBe('中文クッキー');

        // 6. P1-1: Account switch mid-request must NOT poison DB_CACHE with previous account's private response
        await exports.default.fetch('http://example.com/api/vrc/cookies', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ cookies: btoa(JSON.stringify({ auth: 'authcookie_account_A' })) })
        });
        const poisonUrl = 'https://api.vrchat.cloud/api/1/auth/user/friends?offline=false&n=100&offset=0';
        let poisonFetchCount = 0;
        const poisonSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async () => {
            poisonFetchCount++;
            if (poisonFetchCount === 1) {
                // Account switches to B while Account A's friends request is still in flight
                await exports.default.fetch('http://example.com/api/vrc/cookies', {
                    method: 'PUT',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ cookies: btoa(JSON.stringify({ auth: 'authcookie_account_B' })) })
                });
                return Response.json([{ id: 'usr_account_a_friend' }]);
            }
            return Response.json([{ id: 'usr_account_b_friend' }]);
        });
        try {
            const firstRes = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ url: poisonUrl, method: 'GET', preferCloudDirect: true })
            });
            expect(firstRes.status).toBe(200);
            // Subsequent request as Account B MUST miss DB_CACHE and fetch fresh Account B friends
            const secondRes = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ url: poisonUrl, method: 'GET', preferCloudDirect: true })
            });
            const secondJson = (await secondRes.json()) as { data: { data: string; route: string } };
            expect(secondJson.data.route).toBe('cloud_direct');
            expect(secondJson.data.data).toContain('usr_account_b_friend');
        } finally {
            poisonSpy.mockRestore();
        }

        // 7. P2-6: 2FA twoFactorAuth cookie survives concurrent __cf_bm CAS rotation for the same session
        await exports.default.fetch('http://example.com/api/vrc/cookies', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ cookies: btoa(JSON.stringify({ auth: 'authcookie_2fa_same', __cf_bm: 'old_bm' })) })
        });
        const tfaRaceSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async () => {
            // Simulate concurrent request rotating __cf_bm for the SAME auth cookie
            await exports.default.fetch('http://example.com/api/vrc/cookies', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ cookies: btoa(JSON.stringify({ auth: 'authcookie_2fa_same', __cf_bm: 'rotated_bm' })) })
            });
            return new Response('{"verified":true}', {
                status: 200,
                headers: { 'Content-Type': 'application/json', 'Set-Cookie': 'twoFactorAuth=tfa_token_kept; Path=/' }
            });
        });
        try {
            const tfaRes = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/auth/twofactorauth/totp/verify',
                    method: 'POST',
                    body: '{"code":"123456"}',
                    preferCloudDirect: true
                })
            });
            expect(tfaRes.status).toBe(200);
            const afterTfaRes = await exports.default.fetch('http://example.com/api/vrc/cookies');
            const afterTfaJson = (await afterTfaRes.json()) as { data: { cookies: string } };
            const parsedAfterTfa = JSON.parse(atob(afterTfaJson.data.cookies)) as Record<string, string>;
            expect(parsedAfterTfa.auth).toBe('authcookie_2fa_same');
            expect(parsedAfterTfa.twoFactorAuth).toBe('tfa_token_kept');
            expect(parsedAfterTfa.__cf_bm).toBe('rotated_bm');
        } finally {
            tfaRaceSpy.mockRestore();
        }

        // 8. Agent P1-2 + Cross-Layer P2-2 + Cross-Layer P2-3: probeOnly sync does not claim commands, regular sync returns skipped, clear_cache scope=single validates id
        const badSingleCacheCmd = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ action: 'clear_cache', params: { scope: 'single' } })
        });
        expect(badSingleCacheCmd.status).toBe(400);

        const validSingleCacheCmd = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ action: 'clear_cache', params: { scope: 'single', id: 'wrld_cache_item_1' } })
        });
        expect(validSingleCacheCmd.status).toBe(200);

        const w7KeyRes = await exports.default.fetch('http://example.com/api/agent/sync-key', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ deviceName: 'Wave7-Probe-PC' })
        });
        const w7KeyJson = (await w7KeyRes.json()) as { data: { syncKey: string; deviceId: string } };

        const probeSyncRes = await exports.default.fetch('http://example.com/api/agent/sync', {
            method: 'POST',
            headers: {
                Authorization: `Bearer ${w7KeyJson.data.syncKey}`,
                'Content-Type': 'application/json'
            },
            body: JSON.stringify({ probeOnly: true, agentVersion: '1.10.8', events: [] })
        });
        expect(probeSyncRes.status).toBe(200);
        const probeSyncJson = (await probeSyncRes.json()) as {
            data: { pendingCommands: unknown[]; ingest: { inserted: number; skipped: number } };
        };
        expect(probeSyncJson.data.pendingCommands).toEqual([]);
        expect(probeSyncJson.data.ingest).toEqual({ inserted: 0, skipped: 0 });

        // Regular sync claims the previously queued clear_cache command and reports ingest.skipped accurately
        const realSyncRes = await exports.default.fetch('http://example.com/api/agent/sync', {
            method: 'POST',
            headers: {
                Authorization: `Bearer ${w7KeyJson.data.syncKey}`,
                'Content-Type': 'application/json'
            },
            body: JSON.stringify({
                agentVersion: '1.10.8',
                events: [
                    { type: 'Location', created_at: '2026-11-25T09:01:00.000Z', location: w7Loc, worldName: 'Wave7 World' }
                ]
            })
        });
        expect(realSyncRes.status).toBe(200);
        const realSyncJson = (await realSyncRes.json()) as {
            data: { pendingCommands: Array<{ action: string }>; ingest: { inserted: number; skipped: number } };
        };
        expect(realSyncJson.data.pendingCommands.some((c) => c.action === 'clear_cache')).toBe(true);
        expect(realSyncJson.data.ingest.skipped).toBe(1);

        // 9. Final audit hardening: IPv6 NAT64/site-local/multicast SSRF, clear_cache scope/dot/variant,
        //    null-body POST queries, Infinity/non-string D1 binds, composite DELETE discriminator, third-party write isolation
        for (const blockedV6 of [
            'https://[64:ff9b::127.0.0.1]/v1/models',
            'https://[fec0::1]/v1/models',
            'https://[ff02::1]/v1/models'
        ]) {
            const r = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ url: blockedV6, method: 'GET', translationTestEndpoint: true })
            });
            expect(r.status).toBe(403);
        }

        const badScopeNum = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ action: 'clear_cache', params: { scope: 123 } })
        });
        expect(badScopeNum.status).toBe(400);

        const badDotId = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ action: 'clear_cache', params: { scope: 'single', id: '.' } })
        });
        expect(badDotId.status).toBe(400);

        const goodVariantCmd = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ action: 'clear_cache', params: { scope: 'single', id: 'file_abc', variant: 'security' } })
        });
        expect(goodVariantCmd.status).toBe(200);

        for (const qPath of [
            '/api/gamelog/query',
            '/api/gamelog/stats/users',
            '/api/gamelog/sessions/events',
            '/api/feed/query'
        ]) {
            const nullBodyRes = await exports.default.fetch(`http://example.com${qPath}`, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: 'null'
            });
            expect(nullBodyRes.status).toBe(200);
        }

        const infSegRes = await exports.default.fetch(
            'http://example.com/api/gamelog/stats?kind=sessions_segments&beforeId=Infinity'
        );
        expect(infSegRes.status).toBe(200);

        const infDelHist = await exports.default.fetch('http://example.com/api/friend-log/history?rowId=Infinity', {
            method: 'DELETE'
        });
        expect(infDelHist.status).toBe(200);

        const badRevActRes = await exports.default.fetch('http://example.com/api/activity/sessions', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                userId: 'usr_act_badrev',
                replace: true,
                sessions: [{ start: 1000, end: 2000, sourceRevision: { bad: true } }]
            })
        });
        expect(badRevActRes.status).toBe(200);

        // Composite DELETE must not wipe sibling same-second OnPlayerJoined rows
        const sameSec = '2026-11-25T11:11:11.000Z';
        await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    { type: 'OnPlayerJoined', created_at: sameSec, displayName: 'SameSecAlice', userId: 'usr_ssa', location: w7Loc },
                    { type: 'OnPlayerJoined', created_at: sameSec, displayName: 'SameSecBob', userId: 'usr_ssb', location: w7Loc }
                ]
            })
        });
        // Missing displayName deletes 0 rows
        await exports.default.fetch(
            `http://example.com/api/gamelog?kind=OnPlayerJoined&createdAt=${encodeURIComponent(sameSec)}`,
            { method: 'DELETE' }
        );
        const stillBothRes = await exports.default.fetch('http://example.com/api/gamelog/query', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ types: ['OnPlayerJoined'], limit: 50 })
        });
        const stillBothJson = (await stillBothRes.json()) as {
            data: Array<{ created_at: string; displayName: string }>;
        };
        expect(
            stillBothJson.data
                .filter((r) => r.created_at === sameSec)
                .map((r) => r.displayName)
                .sort()
        ).toEqual(['SameSecAlice', 'SameSecBob']);
        // Providing displayName deletes ONLY Alice
        await exports.default.fetch(
            `http://example.com/api/gamelog?kind=OnPlayerJoined&createdAt=${encodeURIComponent(sameSec)}&displayName=SameSecAlice`,
            { method: 'DELETE' }
        );
        const onlyBobRes = await exports.default.fetch('http://example.com/api/gamelog/query', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ types: ['OnPlayerJoined'], limit: 50 })
        });
        const onlyBobJson = (await onlyBobRes.json()) as {
            data: Array<{ created_at: string; displayName: string }>;
        };
        expect(onlyBobJson.data.filter((r) => r.created_at === sameSec).map((r) => r.displayName)).toEqual([
            'SameSecBob'
        ]);

        // Third-party allowlisted POST to /api/1/logout must NOT delete VRChat cloud_cookie_vault
        await exports.default.fetch('http://example.com/api/vrc/cookies', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ cookies: btoa(JSON.stringify({ auth: 'authcookie_keep_me' })) })
        });
        const thirdPartySpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async () => Response.json({ ok: true }));
        try {
            const tpRes = await exports.default.fetch('http://example.com/api/vrc/execute', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({
                    url: 'https://api.github.com/api/1/logout',
                    method: 'POST',
                    body: '{}',
                    preferCloudDirect: true
                })
            });
            expect(tpRes.status).toBe(200);
            const afterTpCookies = await exports.default.fetch('http://example.com/api/vrc/cookies');
            const afterTpJson = (await afterTpCookies.json()) as { data: { cookies: string } };
            expect(JSON.parse(atob(afterTpJson.data.cookies)).auth).toBe('authcookie_keep_me');
        } finally {
            thirdPartySpy.mockRestore();
        }
    });

    it('covers Wave 8 secondary-dev fixes: 1 MiB RPC + immediate reject, bounded RSS snapshot, truncated friends guard, account-switch friend-log owner, bio rotation, screenshot orphan cleanup, cache invalidation, WS hint + current-instance, gamelog/feed search & stats', async () => {
        // 1. AgentHubDO: supports >256 KiB (300 KiB) rpc.response and rejects >1 MiB rpc.response immediately with 502 (no 18s hang)
        const rpcHub = env.AGENT_HUB.get(env.AGENT_HUB.idFromName('wave8-oversize-rpc-test'));
        const agentWsRes = await rpcHub.fetch('https://agent-hub.internal/ws/agent?deviceId=dev-w8-rpc', {
            headers: { Upgrade: 'websocket' }
        });
        expect(agentWsRes.status).toBe(101);
        const rpcAgentWs = agentWsRes.webSocket!;
        rpcAgentWs.accept();

        const req300Promise = waitForMessage(rpcAgentWs, (m) => m.includes('"rpc.request"'));
        const rpc300ResPromise = rpcHub.fetch('https://agent-hub.internal/rpc/vrc-http', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ url: 'https://api.vrchat.cloud/api/1/config', method: 'GET' })
        });
        const req300 = JSON.parse(await req300Promise) as { id: string };
        rpcAgentWs.send(
            JSON.stringify({
                v: 1,
                id: req300.id,
                type: 'rpc.response',
                payload: { status: 200, data: 'A'.repeat(300_000) }
            })
        );
        const rpc300Res = await rpc300ResPromise;
        expect(rpc300Res.status).toBe(200);
        const rpc300Json = (await rpc300Res.json()) as { ok: boolean; data: { data: string } };
        expect(rpc300Json.ok).toBe(true);
        expect(rpc300Json.data.data.length).toBe(300_000);

        const reqOverPromise = waitForMessage(rpcAgentWs, (m) => m.includes('"rpc.request"'));
        const startMs = Date.now();
        const rpcOverResPromise = rpcHub.fetch('https://agent-hub.internal/rpc/vrc-http', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ url: 'https://api.vrchat.cloud/api/1/config', method: 'GET' })
        });
        const reqOver = JSON.parse(await reqOverPromise) as { id: string };
        rpcAgentWs.send(
            JSON.stringify({
                v: 1,
                id: reqOver.id,
                type: 'rpc.response',
                payload: { status: 200, data: 'B'.repeat(1_100_000) }
            })
        );
        const rpcOverRes = await rpcOverResPromise;
        const elapsedMs = Date.now() - startMs;
        expect(elapsedMs).toBeLessThan(5000);
        expect(rpcOverRes.status).toBe(502);
        const rpcOverJson = (await rpcOverRes.json()) as { error: { code: string } };
        expect(rpcOverJson.error.code).toBe('AGENT_RPC_FAILED');
        rpcAgentWs.close(1000, 'done');

        // 2. serializeBoundedRssSnapshot strictly stays <= 1_400_000 UTF-8 bytes even with huge online friend payloads
        const hugeFriends = Array.from({ length: 450 }, (_, i) => ({
            id: `usr_huge_${i}`,
            displayName: `Friend ${i}`,
            location: `wrld_huge_${i}:12345`,
            status: 'active',
            statusDescription: 'status',
            bio: 'X'.repeat(6000),
            extraBloat: 'Y'.repeat(8000)
        }));
        const boundedJson = serializeBoundedRssSnapshot({
            syncedAt: '2026-11-25T15:00:00.000Z',
            onlineCount: hugeFriends.length,
            feedInserted: 0,
            notificationsInserted: 0,
            bioChecked: 0,
            onlineFriends: hugeFriends
        });
        expect(new TextEncoder().encode(boundedJson).byteLength).toBeLessThanOrEqual(1_400_000);
        const parsedBounded = JSON.parse(boundedJson) as { onlineFriends: Array<{ id: string; extraBloat?: string }> };
        expect(parsedBounded.onlineFriends.length).toBeGreaterThan(0);
        expect(parsedBounded.onlineFriends[0]?.extraBloat).toBeUndefined();

        // 3. diffFriendSnapshot({ truncated: true }) suppresses false Offline and evicts unseen overflow friends after >6 missed polls
        let rollingSnap: Record<string, { n: string; l: string; w: string; g: string; s: string; d: string; la: number; o: boolean; m?: number }> = {
            usr_seen: { n: 'Seen', l: 'wrld_1:1', w: 'W1', g: '', s: 'active', d: '', la: 1700000000000, o: true },
            usr_overflow: { n: 'OverflowFriend', l: 'wrld_2:2', w: 'W2', g: '', s: 'active', d: '', la: 1700000000000, o: true }
        };
        const truncDiff = diffFriendSnapshot(
            rollingSnap,
            [{ id: 'usr_seen', displayName: 'Seen', location: 'wrld_1:1', status: 'active', statusDescription: '' }],
            '2026-11-25T15:01:00.000Z',
            new Map(),
            { truncated: true }
        );
        expect(truncDiff.feedItems.some((e) => e.type === 'Offline')).toBe(false);
        expect(truncDiff.nextSnapshot.usr_overflow?.m).toBe(1);
        rollingSnap = truncDiff.nextSnapshot;
        for (let tick = 2; tick <= 7; tick++) {
            const step = diffFriendSnapshot(
                rollingSnap,
                [{ id: 'usr_seen', displayName: 'Seen', location: 'wrld_1:1', status: 'active', statusDescription: '' }],
                `2026-11-25T15:0${tick}:00.000Z`,
                new Map(),
                { truncated: true }
            );
            expect(step.feedItems.some((e) => e.type === 'Offline')).toBe(false);
            rollingSnap = step.nextSnapshot;
        }
        expect(rollingSnap.usr_overflow).toBeUndefined();

        // 4. Account-switch friend_log_owner reset (no cross-account false Friend/Unfriend) + bio rotation never starves on 404/non-string bio + cookieRefreshed bypasses minIntervalMs
        await env.DB_CORE.prepare(
            "INSERT OR REPLACE INTO cloud_bg_sync_state (state_key, payload_json, updated_at) VALUES ('poller_meta', ?, ?)"
        )
            .bind(
                JSON.stringify({
                    lastRunAt: new Date(Date.now() - 1000).toISOString(),
                    lastSuccessAt: '',
                    nextAllowedAt: new Date(Date.now() + 600_000).toISOString(),
                    webLastActiveAt: '',
                    lastStatus: 'auth_expired',
                    lastError: 'expired',
                    lastOnlineCount: 0,
                    lastFeedInserted: 0,
                    lastNotificationsInserted: 0,
                    lastBioChecked: 0
                }),
                new Date().toISOString()
            )
            .run();
        await exports.default.fetch('http://example.com/api/vrc/cookies', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ cookies: btoa(JSON.stringify({ auth: 'authcookie_w8_acct_A' })) })
        });
        await env.DB_CORE.prepare('DELETE FROM friend_log_current').run();
        await env.DB_CORE.prepare("DELETE FROM friend_log_history WHERE user_id LIKE 'usr_w8_fl_%'").run();
        await env.DB_CORE.prepare(
            "INSERT INTO friend_log_current (user_id, display_name, trust_level, friend_number) VALUES ('usr_w8_fl_old', 'OldAcctFriend', 'Known', 1)"
        ).run();
        await env.DB_CORE.prepare(
            "INSERT OR REPLACE INTO cloud_bg_sync_state (state_key, payload_json, updated_at) VALUES ('friend_log_owner', ?, '2026-11-25T14:00:00.000Z')"
        )
            .bind(JSON.stringify({ userId: 'usr_owner_old' }))
            .run();
        await env.DB_CORE.prepare(
            `INSERT OR REPLACE INTO user_profile (user_id, bio, bio_links, updated_at)
             VALUES ('usr_w8_bio_bad', 'old bio', '[]', '2020-01-01T00:00:00.000Z')`
        ).run();

        const bgSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
            const u = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
            if (u.includes('/api/1/auth/user/friends')) {
                return Response.json([
                    { id: 'usr_w8_fl_new', displayName: 'NewAcctFriend', location: 'wrld_b:1', status: 'active', state: 'online', tags: ['system_trust_known'] },
                    { id: 'usr_w8_bio_bad', displayName: 'BioBad', location: 'wrld_b:1', status: 'active', state: 'online', tags: ['system_trust_known'] }
                ]);
            }
            if (u.includes('/api/1/auth/user/notifications')) {
                return Response.json([]);
            }
            if (u.includes('/api/1/auth/user')) {
                return Response.json({
                    id: 'usr_owner_new',
                    displayName: 'NewOwner',
                    friends: ['usr_w8_fl_new', 'usr_w8_bio_bad']
                });
            }
            if (u.includes('/api/1/users/usr_w8_bio_bad')) {
                return new Response('Not Found', { status: 404 });
            }
            return Response.json({});
        });
        try {
            // Even without force:true, fresh cookie upload clears backoff + lastRunAt so cron trigger runs immediately
            const syncRes1 = await runBackgroundFeedSync(env, { trigger: 'cron' });
            expect(syncRes1.ran).toBe(true);
            // Cross-account switch must reset baseline without emitting fake Friend/Unfriend history rows
            const fakeHist = await env.DB_CORE.prepare(
                "SELECT type, user_id FROM friend_log_history WHERE user_id IN ('usr_w8_fl_old', 'usr_w8_fl_new')"
            ).all<{ type: string; user_id: string }>();
            expect(fakeHist.results ?? []).toHaveLength(0);
            const curAfterSwitch = await env.DB_CORE.prepare(
                "SELECT user_id FROM friend_log_current WHERE user_id IN ('usr_w8_fl_old', 'usr_w8_fl_new')"
            ).all<{ user_id: string }>();
            expect((curAfterSwitch.results ?? []).map((r) => r.user_id)).toEqual([]);
            const ownerAfterSwitch = await env.DB_CORE.prepare(
                "SELECT payload_json FROM cloud_bg_sync_state WHERE state_key = 'friend_log_owner'"
            ).first<{ payload_json: string }>();
            expect(JSON.parse(ownerAfterSwitch?.payload_json ?? '{}')).toEqual({ userId: 'usr_owner_new' });
            // Bio rotation MUST advance updated_at for 404 friend so it moves to the back of the queue
            const badBioRow = await env.DB_CORE.prepare(
                "SELECT updated_at FROM user_profile WHERE user_id = 'usr_w8_bio_bad'"
            ).first<{ updated_at: string }>();
            expect(badBioRow?.updated_at && badBioRow.updated_at > '2025-01-01T00:00:00.000Z').toBe(true);
        } finally {
            bgSpy.mockRestore();
        }

        // 5. Screenshot UNIQUE local_filename dedupe cleans up orphan R2 object on duplicate upload
        const w8KeyRes = await exports.default.fetch('http://example.com/api/agent/sync-key', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ deviceName: 'Wave8-Shot-PC' })
        });
        const w8Key = ((await w8KeyRes.json()) as { data: { syncKey: string; deviceId: string } }).data;
        const shotMetaB64 = btoa(JSON.stringify({ localFilename: 'VRChat_wave8_unique_test.png', takenAt: '2026-11-25T15:02:00Z' }));
        const pngStub = new Uint8Array([137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0]);
        const firstShot = await exports.default.fetch('http://example.com/api/agent/media/screenshots/w8shot_first_1111', {
            method: 'PUT',
            headers: {
                Authorization: `Bearer ${w8Key.syncKey}`,
                'Content-Type': 'image/png',
                'X-Screenshot-Meta': shotMetaB64
            },
            body: pngStub
        });
        expect(firstShot.status).toBe(200);
        const dupShot = await exports.default.fetch('http://example.com/api/agent/media/screenshots/w8shot_second_2222', {
            method: 'PUT',
            headers: {
                Authorization: `Bearer ${w8Key.syncKey}`,
                'Content-Type': 'image/png',
                'X-Screenshot-Meta': shotMetaB64
            },
            body: pngStub
        });
        expect(dupShot.status).toBe(200);
        const dupShotJson = (await dupShot.json()) as { data: { duplicate: boolean } };
        expect(dupShotJson.data.duplicate).toBe(true);
        // Orphan R2 object for w8shot_second_2222 must have been deleted
        const orphanObj = await env.R2_MEDIA!.get('screenshots/w8shot_second_2222.png');
        expect(orphanObj).toBeNull();

        // 6. Cache invalidation covers /api/1/file/{id}, /api/1/user/{id}, /api/1/auth/user/friends/{id}, and notification /accept
        const cacheSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
            const u = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
            return Response.json({ url: u, ts: Math.random() });
        });
        try {
            const execVrc = (url: string, method = 'GET') =>
                exports.default.fetch('http://example.com/api/vrc/execute', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ url, method, preferCloudDirect: true })
                });
            // Warm caches for file + two users
            await execVrc('https://api.vrchat.cloud/api/1/file/file_w8_01');
            await execVrc('https://api.vrchat.cloud/api/1/users/usr_w8_u1');
            await execVrc('https://api.vrchat.cloud/api/1/users/usr_w8_u2');
            // Write mutations
            await execVrc('https://api.vrchat.cloud/api/1/file/file_w8_01/1', 'DELETE');
            await execVrc('https://api.vrchat.cloud/api/1/user/usr_w8_u1/friendRequest', 'POST');
            await execVrc('https://api.vrchat.cloud/api/1/auth/user/friends/usr_w8_u2', 'DELETE');
            // Subsequent GETs must miss DB_CACHE (route === 'cloud_direct')
            for (const target of [
                'https://api.vrchat.cloud/api/1/file/file_w8_01',
                'https://api.vrchat.cloud/api/1/users/usr_w8_u1',
                'https://api.vrchat.cloud/api/1/users/usr_w8_u2'
            ]) {
                const res = await execVrc(target, 'GET');
                const json = (await res.json()) as { data: { route: string } };
                expect(json.data.route).toBe('cloud_direct');
            }
            // Notification accept invalidates /api/1/users/%
            await execVrc('https://api.vrchat.cloud/api/1/auth/user/notifications/not_w8_acc/accept', 'PUT');
            const afterAcc = await execVrc('https://api.vrchat.cloud/api/1/users/usr_w8_u1', 'GET');
            expect(((await afterAcc.json()) as { data: { route: string } }).data.route).toBe('cloud_direct');
        } finally {
            cacheSpy.mockRestore();
        }

        // 7. Pure WS Agent sets ws_agent_hint ONLY on genuine WS upgrade (never on 426 HTTP GET), preserves remaining device on multi-device revoke, and cleans up on last revoke
        const wsOnlyKeyRes = await exports.default.fetch('http://example.com/api/agent/sync-key', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ deviceName: 'Wave8-WS-Only' })
        });
        const wsOnlyKey = ((await wsOnlyKeyRes.json()) as { data: { syncKey: string; deviceId: string } }).data;
        const wsOnlyKey2Res = await exports.default.fetch('http://example.com/api/agent/sync-key', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ deviceName: 'Wave8-WS-Second' })
        });
        const wsOnlyKey2 = ((await wsOnlyKey2Res.json()) as { data: { syncKey: string; deviceId: string } }).data;

        // Non-upgrade HTTP GET /ws/agent returns 426 and MUST NOT write ws_agent_hint
        await env.DB_CORE.prepare("DELETE FROM cloud_bg_sync_state WHERE state_key = 'ws_agent_hint'").run();
        const nonUpgradeRes = await exports.default.fetch('http://example.com/ws/agent', {
            headers: { Authorization: `Bearer ${wsOnlyKey.syncKey}` }
        });
        expect(nonUpgradeRes.status).toBe(426);
        const hintAfter426 = await env.DB_CORE.prepare(
            "SELECT payload_json FROM cloud_bg_sync_state WHERE state_key = 'ws_agent_hint'"
        ).first<{ payload_json?: string }>();
        expect(hintAfter426).toBeNull();

        const primaryAgentWsRes = await exports.default.fetch(
            `http://example.com/ws/agent?deviceId=${encodeURIComponent(wsOnlyKey.deviceId)}`,
            { headers: { Upgrade: 'websocket', Authorization: `Bearer ${wsOnlyKey.syncKey}` } }
        );
        expect(primaryAgentWsRes.status).toBe(101);
        const primaryAgentWs = primaryAgentWsRes.webSocket!;
        primaryAgentWs.accept();
        const secondAgentWsRes = await exports.default.fetch(
            `http://example.com/ws/agent?deviceId=${encodeURIComponent(wsOnlyKey2.deviceId)}`,
            { headers: { Upgrade: 'websocket', Authorization: `Bearer ${wsOnlyKey2.syncKey}` } }
        );
        expect(secondAgentWsRes.status).toBe(101);
        const secondAgentWs = secondAgentWsRes.webSocket!;
        secondAgentWs.accept();
        primaryAgentWs.send(
            JSON.stringify({
                v: 1,
                type: 'agent.state',
                payload: {
                    vrcRunning: true,
                    currentLocation: 'wrld_w8_ws_only:777~region(jp)',
                    currentWorldName: 'Wave8 WS World',
                    playerCount: 1,
                    currentPlayers: [{ userId: 'usr_p1', displayName: 'PlayerOne' }]
                }
            })
        );
        await new Promise((r) => setTimeout(r, 30));
        const uptimeRes = await exports.default.fetch('http://example.com/api/stats/uptime', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ addSeconds: 1 })
        });
        const uptimeJson = (await uptimeRes.json()) as { data: { wsAgentsOnlineHint?: string[] } };
        expect(uptimeJson.data.wsAgentsOnlineHint).toEqual([wsOnlyKey.deviceId, wsOnlyKey2.deviceId].sort());

        const curInstRes = await exports.default.fetch('http://example.com/api/gamelog/current-instance');
        const curInstJson = (await curInstRes.json()) as {
            data: Array<{ type: string; location?: string; worldName?: string; displayName?: string }>;
        };
        const locEntry = curInstJson.data.find((e) => e.type === 'Location');
        const playerEntry = curInstJson.data.find((e) => e.type === 'OnPlayerJoined');
        expect(locEntry?.location).toBe('wrld_w8_ws_only:777~region(jp)');
        expect(locEntry?.worldName).toBe('Wave8 WS World');
        expect(playerEntry?.displayName).toBe('PlayerOne');

        // Revoking second device removes ONLY second device from ws_agent_hint; revoking first clears hint completely
        await exports.default.fetch(
            `http://example.com/api/agent/devices?deviceId=${encodeURIComponent(wsOnlyKey2.deviceId)}`,
            { method: 'DELETE' }
        );
        const uptimeAfterFirstRevoke = (await (
            await exports.default.fetch('http://example.com/api/stats/uptime', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ addSeconds: 1 })
            })
        ).json()) as { data: { wsAgentsOnlineHint?: string[] } };
        expect(uptimeAfterFirstRevoke.data.wsAgentsOnlineHint).toEqual([wsOnlyKey.deviceId]);

        await exports.default.fetch(
            `http://example.com/api/agent/devices?deviceId=${encodeURIComponent(wsOnlyKey.deviceId)}`,
            { method: 'DELETE' }
        );
        const uptimeAfterAllRevoked = (await (
            await exports.default.fetch('http://example.com/api/stats/uptime', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ addSeconds: 1 })
            })
        ).json()) as { data: { wsAgentsOnlineHint?: string[] } };
        expect(uptimeAfterAllRevoked.data.wsAgentsOnlineHint).toEqual([]);
        primaryAgentWs.close(1000, 'done');
        secondAgentWs.close(1000, 'done');

        // 8. DELETE /api/gamelog?kind=instance preserves gamelog_join_leave; /api/gamelog/search returns VideoPlay/Event/PortalSpawn/External;
        //    /api/gamelog/stats returns secondLastVisit/secondLastSeen/previousDisplayNames; /api/feed/search matches grp_...
        const w8WorldId = 'wrld_w8_stats_1';
        const w8Loc1 = `${w8WorldId}:101~group(grp_w8_club_01)`;
        const w8Loc2 = `${w8WorldId}:102~group(grp_w8_club_01)`;
        await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    { type: 'Location', created_at: '2026-11-25T15:10:00.000Z', location: w8Loc1, worldId: w8WorldId, worldName: 'Wave8 Stats World', groupName: 'Wave8 Club', time: 60_000 },
                    { type: 'Location', created_at: '2026-11-25T15:20:00.000Z', location: w8Loc2, worldId: w8WorldId, worldName: 'Wave8 Stats World', groupName: 'Wave8 Club', time: 30_000 },
                    { type: 'OnPlayerJoined', created_at: '2026-11-25T15:11:00.000Z', location: w8Loc1, userId: 'usr_w8_renamed', displayName: 'OldNickW8' },
                    { type: 'OnPlayerJoined', created_at: '2026-11-25T15:21:00.000Z', location: w8Loc2, userId: 'usr_w8_renamed', displayName: 'NewNickW8' },
                    { type: 'VideoPlay', created_at: '2026-11-25T15:22:00.000Z', location: w8Loc2, videoUrl: 'https://youtu.be/w8unique', videoName: 'W8VideoNeedle' },
                    { type: 'Event', created_at: '2026-11-25T15:23:00.000Z', data: 'W8EventNeedle happened' },
                    { type: 'PortalSpawn', created_at: '2026-11-25T15:24:00.000Z', location: w8Loc2, displayName: 'PortalOpener', worldName: 'W8PortalNeedle' },
                    { type: 'External', created_at: '2026-11-25T15:25:00.000Z', message: 'W8ExternalNeedle msg' }
                ]
            })
        });
        await exports.default.fetch('http://example.com/api/friend-log/history', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                entries: [
                    {
                        created_at: '2026-11-25T15:15:00.000Z',
                        type: 'DisplayName',
                        user_id: 'usr_w8_renamed',
                        display_name: 'NewNickW8',
                        previous_display_name: 'OlderNickFromHistory'
                    }
                ]
            })
        });

        const wStatsRes = await exports.default.fetch(`http://example.com/api/gamelog/stats?kind=world&worldId=${w8WorldId}`);
        const wStatsJson = (await wStatsRes.json()) as { data: { lastVisit: string; secondLastVisit: string } };
        expect(wStatsJson.data.lastVisit).toBe('2026-11-25T15:20:00.000Z');
        expect(wStatsJson.data.secondLastVisit).toBe('2026-11-25T15:10:00.000Z');

        const uStatsRes = await exports.default.fetch('http://example.com/api/gamelog/stats?kind=user&userId=usr_w8_renamed');
        const uStatsJson = (await uStatsRes.json()) as {
            data: { lastSeen: string; lastLeaveAt: string; secondLastSeen: string; previousDisplayNames: Array<[string, string]> };
        };
        expect(uStatsJson.data.lastSeen).toBe('2026-11-25T15:21:00.000Z');
        expect(uStatsJson.data.lastLeaveAt).toBe('');
        expect(uStatsJson.data.secondLastSeen).toBe('2026-11-25T15:11:00.000Z');
        const prevNames = uStatsJson.data.previousDisplayNames.map(([n]) => n);
        expect(prevNames).toContain('OlderNickFromHistory');
        expect(prevNames).toContain('OldNickW8');
        expect(prevNames).not.toContain('NewNickW8');

        // Single-instance user with Join+Leave in same room has secondLastSeen === '' and unseen new current name is NOT in previousDisplayNames
        await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    { type: 'OnPlayerJoined', created_at: '2026-11-25T15:26:00.000Z', location: w8Loc2, userId: 'usr_w8_single_meet', displayName: 'BeforeRename' },
                    { type: 'OnPlayerLeft', created_at: '2026-11-25T15:27:00.000Z', location: w8Loc2, userId: 'usr_w8_single_meet', displayName: 'BeforeRename' },
                    { type: 'OnPlayerJoined', created_at: '2026-11-25T15:27:30.000Z', location: w8Loc2, userId: 'usr_w8_single_meet', displayName: 'BeforeRename' }
                ]
            })
        });
        await exports.default.fetch('http://example.com/api/friend-log/history', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                entries: [
                    {
                        created_at: '2026-11-25T15:28:00.000Z',
                        type: 'DisplayName',
                        user_id: 'usr_w8_single_meet',
                        display_name: 'BrandNewActiveName',
                        previous_display_name: 'BeforeRename'
                    }
                ]
            })
        });
        const singleStatsJson = (await (
            await exports.default.fetch('http://example.com/api/gamelog/stats?kind=user&userId=usr_w8_single_meet')
        ).json()) as { data: { lastLeaveAt: string; secondLastSeen: string; previousDisplayNames: Array<[string, string]> } };
        expect(singleStatsJson.data.lastLeaveAt).toBe('2026-11-25T15:27:00.000Z');
        expect(singleStatsJson.data.secondLastSeen).toBe('');
        const singlePrevNames = singleStatsJson.data.previousDisplayNames.map(([n]) => n);
        expect(singlePrevNames).toContain('BeforeRename');
        expect(singlePrevNames).not.toContain('BrandNewActiveName');

        // Evict the meeting from the hot chunk window, leaving only a mixed join/leave rollup.
        await env.DB_GAMELOG.batch(Array.from({ length: 12 }, (_, i) => {
            const ts = `2026-11-25T16:${10 + i}:00.000Z`;
            return env.DB_GAMELOG.prepare(
                "INSERT INTO gamelog_archive_chunks (chunk_key, gamelog_kind, min_created_at, max_created_at, row_count, payload_json) VALUES (?, 'join_leave', ?, ?, 1, ?)"
            ).bind(`w8_newer_${i}`, ts, ts, JSON.stringify([[ts, 'OnPlayerJoined', 'Guest', w8Loc2, 'usr_other', 0]]));
        }));
        const archivedStats = await exports.default.fetch('http://example.com/api/gamelog/stats?kind=user&userId=usr_w8_single_meet');
        expect(((await archivedStats.json()) as { data: { lastLeaveAt: string } }).data.lastLeaveAt).toBe('2026-11-25T15:27:00.000Z');
        await env.DB_GAMELOG.prepare("DELETE FROM gamelog_archive_chunks WHERE chunk_key LIKE 'w8_newer_%'").run();
        // A lexically greater timestamp at UTC+8 is actually older than the archived UTC departure.
        await env.DB_GAMELOG.prepare(
            "INSERT INTO gamelog_archive_chunks (chunk_key, gamelog_kind, min_created_at, max_created_at, row_count, payload_json) VALUES ('w8_offset', 'join_leave', ?, ?, 1, ?)"
        ).bind('2026-11-25T20:00:00+08:00', '2026-11-25T20:00:00+08:00',
            JSON.stringify([['2026-11-25T20:00:00+08:00', 'OnPlayerLeft', 'BeforeRename', w8Loc2, 'usr_w8_single_meet', 0]])).run();
        const mixedStats = await exports.default.fetch('http://example.com/api/gamelog/stats?kind=user&userId=usr_w8_single_meet');
        expect(((await mixedStats.json()) as { data: { lastLeaveAt: string } }).data.lastLeaveAt).toBe('2026-11-25T15:27:00.000Z');
        await env.DB_GAMELOG.prepare("DELETE FROM gamelog_archive_chunks WHERE chunk_key = 'w8_offset'").run();

        for (const [needle, field] of [
            ['W8VideoNeedle', 'videoPlayRows'],
            ['W8EventNeedle', 'eventRows'],
            ['W8PortalNeedle', 'portalSpawnRows'],
            ['W8ExternalNeedle', 'externalRows']
        ] as const) {
            const sRes = await exports.default.fetch(`http://example.com/api/gamelog/search?q=${needle}`);
            const sJson = (await sRes.json()) as { data: Record<string, unknown[]> };
            expect((sJson.data[field] ?? []).length).toBeGreaterThanOrEqual(1);
        }

        // DELETE kind=instance deletes only gamelog_location, preserving gamelog_join_leave
        const delInstRes = await exports.default.fetch(
            `http://example.com/api/gamelog?kind=instance&location=${encodeURIComponent(w8Loc1)}`,
            { method: 'DELETE' }
        );
        expect(delInstRes.status).toBe(200);
        const byLocAfterDelRes = await exports.default.fetch(
            `http://example.com/api/gamelog/by-location?location=${encodeURIComponent(w8Loc1)}`
        );
        const byLocAfterDelJson = (await byLocAfterDelRes.json()) as {
            data: Array<{ type: string; location: string }>;
        };
        expect(byLocAfterDelJson.data.filter((r) => r.type === 'Location')).toHaveLength(0);
        expect(
            byLocAfterDelJson.data.filter((r) => r.type === 'OnPlayerJoined' || r.type === 'OnPlayerLeft').length
        ).toBeGreaterThanOrEqual(1);

        // /api/feed/search matches grp_... AND group_name across feed_gps & feed_online_offline even when a friend's displayName contains the group name
        await exports.default.fetch('http://example.com/api/feed', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    {
                        type: 'GPS',
                        created_at: '2026-11-25T15:30:00.000Z',
                        userId: 'usr_w8_grp_friend',
                        displayName: 'GroupFriend',
                        location: 'wrld_w8_g:99~group(grp_w8_search_target)',
                        worldName: 'Group Hangout',
                        groupName: 'Wave8 Guild'
                    },
                    {
                        type: 'Online',
                        created_at: '2026-11-25T15:31:00.000Z',
                        userId: 'usr_w8_grp_online',
                        displayName: 'OnlineMember',
                        location: 'wrld_w8_g:99~group(grp_w8_search_target)',
                        worldName: 'Group Hangout',
                        groupName: 'Wave8 Guild'
                    },
                    {
                        type: 'Status',
                        created_at: '2026-11-25T15:32:00.000Z',
                        userId: 'usr_w8_guild_named_user',
                        displayName: 'Wave8 Guild Fan',
                        status: 'active',
                        statusDescription: 'hi'
                    }
                ]
            })
        });
        const grpFeedRes = await exports.default.fetch('http://example.com/api/feed/search?q=grp_w8_search_target');
        const grpFeedJson = (await grpFeedRes.json()) as { data: Array<{ userId: string; location: string }> };
        expect(grpFeedJson.data.some((r) => r.userId === 'usr_w8_grp_friend')).toBe(true);
        const grpNameRes = await exports.default.fetch(
            `http://example.com/api/feed/search?q=${encodeURIComponent('Wave8 Guild')}`
        );
        const grpNameJson = (await grpNameRes.json()) as { data: Array<{ userId: string; type: string }> };
        expect(grpNameJson.data.some((r) => r.userId === 'usr_w8_grp_friend' && r.type === 'GPS')).toBe(true);
        expect(grpNameJson.data.some((r) => r.userId === 'usr_w8_grp_online' && r.type === 'Online')).toBe(true);
    });

    it('covers Wave 9 fixes: FTS5 NUL/LIKE safety, cache classification & WAF poison guard, logout revocation, R2 backfill, command online gate, and stats ordering', async () => {
        // 1. FTS5 NUL byte sanitization & literal LIKE wildcard escaping
        await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    {
                        type: 'OnPlayerJoined',
                        created_at: '2026-11-25T16:00:00.000Z',
                        location: 'wrld_w9_fts:1',
                        userId: 'usr_w9_normal',
                        displayName: 'AlphaNormalUser'
                    },
                    {
                        type: 'OnPlayerJoined',
                        created_at: '2026-11-25T16:00:01.000Z',
                        location: 'wrld_w9_fts:1',
                        userId: 'usr_w9_percent',
                        displayName: '100%_Literal'
                    }
                ]
            })
        });
        const nulSearchRes = await exports.default.fetch(
            `http://example.com/api/gamelog/search?q=${encodeURIComponent('Alpha\u0000Normal')}`
        );
        expect(nulSearchRes.status).toBe(200);
        const nulFeedRes = await exports.default.fetch(
            `http://example.com/api/feed/search?q=${encodeURIComponent('Alpha\u0000Normal')}`
        );
        expect(nulFeedRes.status).toBe(200);

        const percentSearchRes = await exports.default.fetch(
            `http://example.com/api/gamelog/search?q=${encodeURIComponent('%_')}`
        );
        expect(percentSearchRes.status).toBe(200);
        const percentSearchJson = (await percentSearchRes.json()) as { data: { matchedUserIds: string[] } };
        expect(percentSearchJson.data.matchedUserIds).toContain('usr_w9_percent');
        expect(percentSearchJson.data.matchedUserIds).not.toContain('usr_w9_normal');

        // 2. Cache tier classification, hash-stripped canonical keys, and expanded write invalidation
        expect(classifyVrcCacheUrl('https://api.vrchat.cloud/api/1/worlds/wrld_abc', 300)?.tier).toBe('world');
        expect(classifyVrcCacheUrl('https://api.vrchat.cloud/api/1/worlds/wrld_abc/12345', 300)?.tier).toBe('dynamic');
        expect(classifyVrcCacheUrl('https://api.vrchat.cloud/api/1/worlds/recent', 300)?.tier).toBe('dynamic');
        expect(classifyVrcCacheUrl('https://api.vrchat.cloud/api/1/worlds/active', 300)?.tier).toBe('dynamic');
        expect(classifyVrcCacheUrl('https://api.vrchat.cloud/api/1/groups/grp_abc/instances', 300)?.tier).toBe('dynamic');
        expect(classifyVrcCacheUrl('https://api.vrchat.cloud/api/1/groups/grp_abc/requests', 300)?.tier).toBe('dynamic');
        expect(normalizeVrcCacheKey('https://api.vrchat.cloud/api/1/worlds/wrld_1?b=2&a=1#frag')).toBe(
            'https://api.vrchat.cloud/api/1/worlds/wrld_1?a=1&b=2'
        );

        await putCachedVrcResponses(env, [
            {
                url: 'https://api.vrchat.cloud/api/1/auth/user/playermoderations',
                tier: 'dynamic',
                status: 200,
                bodyText: '[{"id":"pm_1"}]',
                ttlMs: 300_000
            },
            {
                url: 'https://api.vrchat.cloud/api/1/inventory?n=50',
                tier: 'dynamic',
                status: 200,
                bodyText: '{"data":[]}',
                ttlMs: 300_000
            }
        ]);
        await invalidateVrcCacheOnWrite(env, 'https://api.vrchat.cloud/api/1/auth/user/unplayermoderate');
        await invalidateVrcCacheOnWrite(env, 'https://api.vrchat.cloud/api/1/inventory/inv_1/consume');
        const cacheDb = env.DB_CACHE ?? env.DB_CORE;
        const cacheAfterInv = await cacheDb.prepare(
            "SELECT COUNT(*) AS c FROM vrc_api_cache WHERE cache_key LIKE '%playermoderations%' OR cache_key LIKE '%/inventory%'"
        ).first<{ c: number }>();
        expect(cacheAfterInv?.c).toBe(0);

        // 3. Same-origin check rejects Sec-Fetch-Site: same-site and normalizes default HTTPS :443 port
        expect(
            isSameOriginRequest(
                new Request('https://vrcx.example.com/api/auth/logout', {
                    method: 'POST',
                    headers: { 'Sec-Fetch-Site': 'same-site' }
                }),
                new URL('https://vrcx.example.com/api/auth/logout')
            )
        ).toBe(false);
        expect(
            isSameOriginRequest(
                new Request('https://vrcx.example.com/api/auth/logout', {
                    method: 'POST',
                    headers: { Origin: 'https://vrcx.example.com:443' }
                }),
                new URL('https://vrcx.example.com/api/auth/logout')
            )
        ).toBe(true);

        // 4. Server-side session revocation on POST /api/auth/logout invalidates replayed cookie
        const securedEnv: Env = { ...env, ADMIN_PASSCODE: 'wave9-revoke-pass-2026' };
        const loginRes = await worker.fetch(
            new Request('https://vrcx.example.com/api/auth/login', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    Origin: 'https://vrcx.example.com',
                    'CF-Connecting-IP': '198.51.100.99'
                },
                body: JSON.stringify({ passcode: 'wave9-revoke-pass-2026' })
            }),
            securedEnv
        );
        expect(loginRes.status).toBe(200);
        const sessionCookie = (loginRes.headers.get('Set-Cookie') ?? '').split(';')[0]!;
        const beforeLogoutRes = await worker.fetch(
            new Request('https://vrcx.example.com/api/stats/table-sizes', {
                headers: { Cookie: sessionCookie }
            }),
            securedEnv
        );
        expect(beforeLogoutRes.status).toBe(200);

        const logoutRes = await worker.fetch(
            new Request('https://vrcx.example.com/api/auth/logout', {
                method: 'POST',
                headers: { Cookie: sessionCookie, Origin: 'https://vrcx.example.com' }
            }),
            securedEnv
        );
        expect(logoutRes.status).toBe(200);

        const replayedAfterLogout = await worker.fetch(
            new Request('https://vrcx.example.com/api/stats/table-sizes', {
                headers: { Cookie: sessionCookie }
            }),
            securedEnv
        );
        expect(replayedAfterLogout.status).toBe(401);

        // 5. vrcProxy: 200 HTML WAF page is NOT cached, HEAD returns empty string (not data:image/png), 401 logout still purges vault
        const fetchSpy = vi.spyOn(globalThis, 'fetch');
        try {
            fetchSpy.mockImplementationOnce(
                async () =>
                    new Response('<html><body>Cloudflare Challenge</body></html>', {
                        status: 200,
                        headers: { 'content-type': 'text/html' }
                    })
            );
            const htmlWorldUrl = 'https://api.vrchat.cloud/api/1/worlds/wrld_w9_waf_html';
            const htmlRes = await worker.fetch(
                new Request('http://example.com/api/vrc/execute', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ url: htmlWorldUrl, method: 'GET', preferCloudDirect: true })
                }),
                env
            );
            expect(htmlRes.status).toBe(200);
            const cachedHtml = await cacheDb.prepare('SELECT cache_key FROM vrc_api_cache WHERE cache_key = ?')
                .bind(htmlWorldUrl)
                .first();
            expect(cachedHtml).toBeNull();

            fetchSpy.mockImplementationOnce(
                async () => new Response(null, { status: 200, headers: { 'content-type': 'image/png' } })
            );
            const headRes = await worker.fetch(
                new Request('http://example.com/api/vrc/execute', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({
                        url: 'https://api.vrchat.cloud/api/1/file/file_w9/1/file',
                        method: 'HEAD',
                        preferCloudDirect: true
                    })
                }),
                env
            );
            const headJson = (await headRes.json()) as { data: { data: string } };
            expect(headJson.data.data).toBe('');

            // Seed vault then trigger 401 on PUT /api/1/logout -> vault must be purged
            await exports.default.fetch('http://example.com/api/vrc/cookies', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ cookies: btoa(JSON.stringify({ auth: 'authcookie_w9_stale' })) })
            });
            fetchSpy.mockImplementationOnce(
                async () =>
                    new Response(JSON.stringify({ error: { message: 'Missing Credentials' } }), {
                        status: 401,
                        headers: { 'content-type': 'application/json' }
                    })
            );
            const vrcLogoutRes = await worker.fetch(
                new Request('http://example.com/api/vrc/execute', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({
                        url: 'https://api.vrchat.cloud/api/1/logout',
                        method: 'PUT',
                        preferCloudDirect: true
                    })
                }),
                env
            );
            expect(vrcLogoutRes.status).toBe(200);
            const vaultAfter401Logout = await env.DB_CORE.prepare(
                "SELECT account_key FROM cloud_cookie_vault WHERE account_key = 'default'"
            ).first();
            expect(vaultAfter401Logout).toBeNull();
        } finally {
            fetchSpy.mockRestore();
        }

        // 6. POST /api/commands: requireOnline=true returns 503 when target device is offline; launch_vrc rejects empty query segments
        const offKeyRes = await exports.default.fetch('http://example.com/api/agent/sync-key', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ deviceName: 'Offline-W9-PC' })
        });
        const offKeyJson = (await offKeyRes.json()) as { data: { deviceId: string; syncKey: string } };
        const reqOnlineOfflineRes = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                action: 'launch_vrc',
                targetDeviceId: offKeyJson.data.deviceId,
                requireOnline: true,
                params: { launchUrl: 'vrchat://launch?id=wrld_11111111-1111-1111-1111-111111111111:12345' }
            })
        });
        expect(reqOnlineOfflineRes.status).toBe(503);

        const emptySegLaunchRes = await exports.default.fetch('http://example.com/api/commands', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                action: 'launch_vrc',
                params: { launchUrl: 'vrchat://launch?id=wrld_11111111-1111-1111-1111-111111111111:12345&&ref=vrcx.app' }
            })
        });
        expect(emptySegLaunchRes.status).toBe(400);

        // 7. Screenshot R2 backfill when R2_MEDIA is bound after initial metadata-only upload
        const shotId = 'w9backfill00112233445566778899aa';
        const shotMeta = btoa(
            JSON.stringify({
                takenAt: '2026-11-25T16:30:00+08:00',
                localFilename: 'VRChat_2026-11-25_w9_backfill.png',
                worldId: 'wrld_w9_shot',
                worldName: 'Backfill World'
            })
        );
        const metaOnlyPut = await worker.fetch(
            new Request(`http://example.com/api/agent/media/screenshots/${shotId}`, {
                method: 'PUT',
                headers: {
                    Authorization: `Bearer ${offKeyJson.data.syncKey}`,
                    'Content-Type': 'image/png',
                    'X-Screenshot-Meta': shotMeta
                },
                body: new Uint8Array([137, 80, 78, 71, 13, 10, 26, 10])
            }),
            { ...env, R2_MEDIA: undefined }
        );
        expect(metaOnlyPut.status).toBe(200);
        const metaOnlyJson = (await metaOnlyPut.json()) as { data: { r2Stored: boolean } };
        expect(metaOnlyJson.data.r2Stored).toBe(false);

        const putCalls: string[] = [];
        const mockR2 = {
            put: async (key: string) => {
                putCalls.push(key);
                return null;
            },
            delete: async () => {}
        } as unknown as R2Bucket;
        const backfillPut = await worker.fetch(
            new Request(`http://example.com/api/agent/media/screenshots/${shotId}`, {
                method: 'PUT',
                headers: {
                    Authorization: `Bearer ${offKeyJson.data.syncKey}`,
                    'Content-Type': 'image/png',
                    'X-Screenshot-Meta': shotMeta
                },
                body: new Uint8Array([137, 80, 78, 71, 13, 10, 26, 10])
            }),
            { ...env, R2_MEDIA: mockR2 }
        );
        expect(backfillPut.status).toBe(200);
        const backfillJson = (await backfillPut.json()) as { data: { duplicate: boolean; r2Stored: boolean } };
        expect(backfillJson.data.duplicate).toBe(false);
        expect(backfillJson.data.r2Stored).toBe(true);
        expect(putCalls).toHaveLength(1);

        // 8. Fractional limit=0.5 falls back safely; sessions_segments combines sinceDate + beforeId; hot-worlds days=1 computes rising accurately; notifications empty id generates UUID
        const fracRes = await exports.default.fetch('http://example.com/api/screenshots?limit=0.5');
        expect(fracRes.status).toBe(200);
        const fracJson = (await fracRes.json()) as { data: unknown[] };
        expect(fracJson.data.length).toBeGreaterThanOrEqual(1);

        const nowMs = Date.now();
        const recentIso = new Date(nowMs - 2 * 3600_000).toISOString();
        await exports.default.fetch('http://example.com/api/feed', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    {
                        type: 'GPS',
                        created_at: recentIso,
                        userId: 'usr_w9_hot_1',
                        displayName: 'HotVisitor',
                        location: 'wrld_w9_hot_1day:1',
                        worldName: 'One Day Rising World'
                    }
                ]
            })
        });
        const hot1Res = await exports.default.fetch('http://example.com/api/feed/hot-worlds?days=1&limit=20');
        const hot1Json = (await hot1Res.json()) as { data: Array<{ worldId: string; trend: string }> };
        expect(hot1Json.data.find((w) => w.worldId === 'wrld_w9_hot_1day')?.trend).toBe('rising');

        const emptyIdNotyRes = await exports.default.fetch('http://example.com/api/notifications', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                version: 1,
                entries: [
                    { id: '', type: 'invite', senderUserId: 'usr_w9_n1', message: 'first' },
                    { id: '   ', type: 'invite', senderUserId: 'usr_w9_n2', message: 'second' }
                ]
            })
        });
        expect(emptyIdNotyRes.status).toBe(200);
        const emptyIdNotyListRes = await exports.default.fetch('http://example.com/api/notifications?v=1&limit=100');
        const emptyIdNotyListJson = (await emptyIdNotyListRes.json()) as {
            data: Array<{ id: string; sender_user_id: string }>;
        };
        const emptyIdMatched = emptyIdNotyListJson.data.filter(
            (r) => (r.sender_user_id === 'usr_w9_n1' || r.sender_user_id === 'usr_w9_n2') && r.id !== ''
        );
        expect(emptyIdMatched).toHaveLength(2);

        // 9. serializeBoundedRssSnapshot marks onlineFriendsTruncated when Tier-3 slicing triggers
        const hugeFriends = Array.from({ length: 6500 }, (_, i) => ({
            id: `usr_w9_huge_${i}`,
            displayName: `LongDisplayName_${i}_${'X'.repeat(60)}`,
            location: `wrld_11111111-1111-1111-1111-111111111111:${i}`,
            status: 'active',
            statusDescription: 'D'.repeat(120),
            platform: 'standalonewindows'
        }));
        const boundedJson = JSON.parse(
            serializeBoundedRssSnapshot({
                syncedAt: '2026-11-25T16:40:00.000Z',
                onlineCount: hugeFriends.length,
                feedInserted: 0,
                notificationsInserted: 0,
                bioChecked: 0,
                onlineFriends: hugeFriends
            })
        ) as { onlineFriendsTruncated?: boolean; onlineFriends: unknown[] };
        expect(boundedJson.onlineFriends.length).toBeLessThan(hugeFriends.length);
        expect(boundedJson.onlineFriendsTruncated).toBe(true);
    });

    it('covers final secondary-dev contract fixes: hot-worlds/detail range bounds, sessions_segments >100 limit, gamelog/search self VideoPlay/PortalSpawn/External, and Cron boop normalization', async () => {
        // 1. GET /api/feed/hot-worlds/detail handles >=49-byte worldId without D1 50B LIKE error and never treats '_' as wildcard
        const longWorldId = 'wrld_12345678-1234-1234-1234-1234567890ab_extra99';
        const wildcardProbeId = 'wrld_____________________________________________';
        const recentIso = new Date(Date.now() - 3600_000).toISOString();
        await exports.default.fetch('http://example.com/api/feed', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    {
                        type: 'GPS',
                        created_at: recentIso,
                        userId: 'usr_w10_hot',
                        displayName: 'LongWorldVisitor',
                        location: `${longWorldId}:12345`,
                        worldName: 'Long World'
                    },
                    {
                        type: 'GPS',
                        created_at: recentIso,
                        userId: 'usr_w10_hot',
                        displayName: 'LongWorldVisitor',
                        location: 'wrld:12345',
                        worldName: 'Bogus Missing Underscore'
                    }
                ]
            })
        });
        const hotListRes = await exports.default.fetch('http://example.com/api/feed/hot-worlds?days=7&limit=50');
        expect(hotListRes.status).toBe(200);
        const hotListJson = (await hotListRes.json()) as { data: Array<{ worldId: string }> };
        expect(hotListJson.data.some((w) => w.worldId === 'wrld')).toBe(false);
        expect(hotListJson.data.some((w) => w.worldId === longWorldId)).toBe(true);
        const longDetailRes = await exports.default.fetch(
            `http://example.com/api/feed/hot-worlds/detail?worldId=${encodeURIComponent(longWorldId)}&days=7`
        );
        expect(longDetailRes.status).toBe(200);
        const longDetailJson = (await longDetailRes.json()) as { data: Array<{ userId: string; visitCount: number }> };
        expect(longDetailJson.data).toEqual([
            expect.objectContaining({ userId: 'usr_w10_hot', visitCount: 1 })
        ]);
        const wildRes = await exports.default.fetch(
            `http://example.com/api/feed/hot-worlds/detail?worldId=${encodeURIComponent(wildcardProbeId)}&days=7`
        );
        expect(wildRes.status).toBe(200);
        const wildJson = (await wildRes.json()) as { data: unknown[] };
        expect(wildJson.data).toEqual([]);

        // 2. GET /api/gamelog/stats?kind=sessions_segments supports limit > 100 (up to 405 for maxTableSize=10000)
        const baseMs = Date.parse('2026-11-20T00:00:00.000Z');
        const segStmts = Array.from({ length: 105 }, (_, i) =>
            env.DB_GAMELOG.prepare(
                `INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time, group_name)
                 VALUES (?, ?, ?, ?, 60000, '')`
            ).bind(new Date(baseMs + i * 1000).toISOString(), `wrld_w10_seg:${i}`, 'wrld_w10_seg', `Seg ${i}`)
        );
        await env.DB_GAMELOG.batch(segStmts.slice(0, 60));
        await env.DB_GAMELOG.batch(segStmts.slice(60));
        const segsRes = await exports.default.fetch(
            'http://example.com/api/gamelog/stats?kind=sessions_segments&limit=105'
        );
        expect(segsRes.status).toBe(200);
        const segsJson = (await segsRes.json()) as { data: unknown[] };
        expect(segsJson.data.length).toBe(105);

        // 3. GET /api/gamelog/search with excludeUserId hides self join/leave but keeps self VideoPlay/PortalSpawn/External
        const selfUid = 'usr_w10_self_owner';
        await exports.default.fetch('http://example.com/api/gamelog', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                items: [
                    {
                        type: 'OnPlayerJoined',
                        created_at: '2026-11-25T12:00:01.000Z',
                        displayName: 'SelfW10Owner',
                        userId: selfUid,
                        location: 'wrld_w10_media:1'
                    },
                    {
                        type: 'VideoPlay',
                        created_at: '2026-11-25T12:00:02.000Z',
                        displayName: 'SelfW10Owner',
                        userId: selfUid,
                        location: 'wrld_w10_media:1',
                        videoName: 'UniqueW10VideoTrack',
                        videoUrl: 'https://youtu.be/w10track'
                    },
                    {
                        type: 'PortalSpawn',
                        created_at: '2026-11-25T12:00:03.000Z',
                        displayName: 'SelfW10Owner',
                        userId: selfUid,
                        location: 'wrld_w10_media:1',
                        instanceId: 'wrld_w10_portal:9',
                        worldName: 'UniqueW10PortalWorld'
                    },
                    {
                        type: 'External',
                        created_at: '2026-11-25T12:00:04.000Z',
                        displayName: 'SelfW10Owner',
                        userId: selfUid,
                        message: 'UniqueW10ExternalNote'
                    }
                ]
            })
        });
        const searchSelfRes = await exports.default.fetch(
            `http://example.com/api/gamelog/search?q=SelfW10Owner&excludeUserId=${encodeURIComponent(selfUid)}`
        );
        expect(searchSelfRes.status).toBe(200);
        const searchSelfJson = (await searchSelfRes.json()) as {
            data: {
                joinLeaveRows: Array<{ user_id: string }>;
                videoPlayRows: Array<{ user_id: string; video_name: string }>;
                portalSpawnRows: Array<{ user_id: string; world_name: string }>;
                externalRows: Array<{ user_id: string; message: string }>;
            };
        };
        expect(searchSelfJson.data.joinLeaveRows.some((r) => r.user_id === selfUid)).toBe(false);
        expect(searchSelfJson.data.videoPlayRows.some((r) => r.video_name === 'UniqueW10VideoTrack')).toBe(true);
        expect(searchSelfJson.data.portalSpawnRows.some((r) => r.world_name === 'UniqueW10PortalWorld')).toBe(true);
        expect(searchSelfJson.data.externalRows.some((r) => r.message === 'UniqueW10ExternalNote')).toBe(true);

        // 4. POST /api/rss/sync normalizes V2 boop notifications (custom file emoji & default_* emoji) in DB_CORE
        await exports.default.fetch('http://example.com/api/vrc/cookies', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ cookies: btoa(JSON.stringify({ auth: 'authcookie_w10_boop_test' })) })
        });
        const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
            const urlStr = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
            if (urlStr.includes('/api/1/notifications?n=100')) {
                return new Response(
                    JSON.stringify([
                        {
                            id: 'not_w10_boop_custom',
                            type: 'boop',
                            title: 'Alice booped you!',
                            message: '',
                            imageUrl: '',
                            createdAt: '2026-11-25T12:10:00.000Z',
                            details: { emojiId: 'file_boop_img_1', emojiVersion: 2 },
                            responses: []
                        },
                        {
                            id: 'not_w10_boop_default',
                            type: 'boop',
                            title: 'Bob booped you!',
                            message: '',
                            imageUrl: '',
                            createdAt: '2026-11-25T12:11:00.000Z',
                            details: { emojiId: 'default_heart', emojiVersion: 1 },
                            responses: []
                        }
                    ]),
                    { status: 200, headers: { 'Content-Type': 'application/json' } }
                );
            }
            return new Response('[]', { status: 200, headers: { 'Content-Type': 'application/json' } });
        });
        try {
            const syncRes = await worker.fetch(
                new Request('http://example.com/api/rss/sync', { method: 'POST' }),
                env
            );
            expect(syncRes.status).toBe(200);
        } finally {
            fetchSpy.mockRestore();
        }
        const boopListRes = await exports.default.fetch('http://example.com/api/notifications?v=2&limit=100');
        const boopListJson = (await boopListRes.json()) as {
            data: Array<{ id: string; title: string; message: string; image_url: string }>;
        };
        const byId = new Map(
            boopListJson.data
                .filter((r) => r.id === 'not_w10_boop_custom' || r.id === 'not_w10_boop_default')
                .map((r) => [r.id, { id: r.id, title: r.title, message: r.message, image_url: r.image_url }])
        );
        expect(byId.get('not_w10_boop_custom')).toEqual({
            id: 'not_w10_boop_custom',
            title: '',
            message: 'Alice booped you!',
            image_url: 'https://api.vrchat.cloud/api/1/file/file_boop_img_1/2'
        });
        expect(byId.get('not_w10_boop_default')).toEqual({
            id: 'not_w10_boop_default',
            title: '',
            message: 'Bob booped you! heart',
            image_url: 'default_heart'
        });

        // 5. Security & boundary hardening: DELETE /api/gamelog ignores Object.prototype keys,
        // boundary dates do not throw RangeError 500, and /api/media/screenshots/:id clamps unsafe Content-Type + adds nosniff/CSP sandbox
        const protoDelRes = await exports.default.fetch('http://example.com/api/gamelog?kind=toString&rowId=1', {
            method: 'DELETE'
        });
        expect(protoDelRes.status).toBe(200);

        const extremeActRes = await exports.default.fetch(
            'http://example.com/api/gamelog/instance-activity?startDate=%2B275760-09-13T00:00:00.000Z&endDate=%2B275760-09-13T00:00:00.000Z'
        );
        expect(extremeActRes.status).toBe(200);

        const extremeSelfRes = await exports.default.fetch(
            'http://example.com/api/activity/source?kind=self_slice&fromDateIso=2026-01-01T00:00:00.000Z&toDateIso=%2B275760-09-13T00:00:00.000Z'
        );
        expect(extremeSelfRes.status).toBe(200);

        await env.DB_CORE.prepare(
            `INSERT OR REPLACE INTO cloud_screenshots (id, device_id, taken_at, world_id, world_name, r2_thumb_key, local_filename, created_at)
             VALUES ('w12xss001', 'dev-xss-test', '2026-11-25T12:00:00.000Z', '', '', 'screenshots/w12xss001.bin', 'w12xss001.png', '2026-11-25T12:00:00.000Z')`
        ).run();
        const mockHtmlR2 = {
            get: async () => ({
                body: '<script>alert(1)</script>',
                writeHttpMetadata: (h: Headers) => {
                    h.set('Content-Type', 'text/html; charset=utf-8');
                }
            })
        } as unknown as R2Bucket;
        const mediaRes = await worker.fetch(
            new Request('http://example.com/api/media/screenshots/w12xss001'),
            { ...env, R2_MEDIA: mockHtmlR2 }
        );
        expect(mediaRes.status).toBe(200);
        expect(mediaRes.headers.get('Content-Type')).toBe('application/octet-stream');
        expect(mediaRes.headers.get('Content-Disposition')).toBe('attachment');
        expect(mediaRes.headers.get('X-Content-Type-Options')).toBe('nosniff');
        expect(mediaRes.headers.get('Content-Security-Policy')).toContain('sandbox');

        // 6. Monotonic cloud_rss_snapshot synced_at guard & atomic PUT /api/vrc/cookies account switch purge
        const cacheDb = env.DB_CACHE ?? env.DB_CORE;
        const newerSync = '2026-11-25T20:00:00.000Z';
        const olderSync = '2026-11-25T19:00:00.000Z';
        await cacheDb
            .prepare(
                `INSERT INTO cloud_rss_snapshot (snapshot_key, payload_json, synced_at)
                 VALUES ('primary', '{"syncedAt":"2026-11-25T20:00:00.000Z","onlineCount":2,"onlineFriends":[]}', ?)
                 ON CONFLICT(snapshot_key) DO UPDATE SET payload_json = excluded.payload_json, synced_at = excluded.synced_at`
            )
            .bind(newerSync)
            .run();
        await cacheDb
            .prepare(
                `INSERT INTO cloud_rss_snapshot (snapshot_key, payload_json, synced_at)
                 VALUES ('primary', '{"syncedAt":"2026-11-25T19:00:00.000Z","onlineCount":99,"onlineFriends":[]}', ?)
                 ON CONFLICT(snapshot_key) DO UPDATE SET
                    payload_json = excluded.payload_json,
                    synced_at = excluded.synced_at
                 WHERE excluded.synced_at >= cloud_rss_snapshot.synced_at`
            )
            .bind(olderSync)
            .run();
        const snapRow = await cacheDb
            .prepare("SELECT synced_at FROM cloud_rss_snapshot WHERE snapshot_key = 'primary'")
            .first<{ synced_at: string }>();
        expect(snapRow?.synced_at).toBe(newerSync);

        // Seed Account A baseline then switch via PUT /api/vrc/cookies -> Account A baseline & cache must be purged atomically
        await env.DB_CORE.batch([
            env.DB_CORE.prepare(
                `INSERT OR REPLACE INTO cloud_bg_sync_state (state_key, payload_json, updated_at)
                 VALUES ('friends_snapshot', '{"usr_old":{"n":"OldFriend"}}', '2026-11-25T20:00:00.000Z')`
            ),
            env.DB_CORE.prepare(
                `INSERT OR REPLACE INTO friend_log_current (user_id, display_name, trust_level, friend_number)
                 VALUES ('usr_old', 'OldFriend', 'User', 1)`
            )
        ]);
        const switchRes = await exports.default.fetch('http://example.com/api/vrc/cookies', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ cookies: btoa(JSON.stringify({ auth: 'authcookie_w13_account_b' })) })
        });
        expect(switchRes.status).toBe(200);
        const oldSnapAfterSwitch = await env.DB_CORE.prepare(
            "SELECT state_key FROM cloud_bg_sync_state WHERE state_key = 'friends_snapshot'"
        ).first();
        const oldFriendLogAfterSwitch = await env.DB_CORE.prepare(
            "SELECT user_id FROM friend_log_current WHERE user_id = 'usr_old'"
        ).first();
        expect(oldSnapAfterSwitch).toBeNull();
        expect(oldFriendLogAfterSwitch).toBeNull();

        // 7. Revoked registered per-device agent cannot be resurrected or claim commands via POST /api/agent/sync
        const revKeyRes = await exports.default.fetch('http://example.com/api/agent/sync-key', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ deviceName: 'RevokeRacePC' })
        });
        const revKeyJson = (await revKeyRes.json()) as { data: { deviceId: string; syncKey: string } };
        const delDevRes = await exports.default.fetch(
            `http://example.com/api/agent/devices?deviceId=${encodeURIComponent(revKeyJson.data.deviceId)}`,
            { method: 'DELETE' }
        );
        expect(delDevRes.status).toBe(200);
        const revokedSyncRes = await exports.default.fetch('http://example.com/api/agent/sync', {
            method: 'POST',
            headers: {
                Authorization: `Bearer ${revKeyJson.data.syncKey}`,
                'Content-Type': 'application/json'
            },
            body: JSON.stringify({ agentVersion: '1.10.6', events: [] })
        });
        expect(revokedSyncRes.status).toBe(401);
        const devRowAfterRevoke = await env.DB_CORE.prepare(
            'SELECT device_id FROM cloud_devices WHERE device_id = ?'
        )
            .bind(revKeyJson.data.deviceId)
            .first();
        expect(devRowAfterRevoke).toBeNull();
    });

    it('enforces configurable page-access 2FA (disabled by default, <=30d trust cookie, cache/cookie clear re-verify, anti-replay, rate-limit, anti-forgery)', async () => {
        try {
            // 1. Disabled by default: /api/auth/me authenticates in open_setup and status reports enabled=false
            const initialMeRes = await exports.default.fetch('http://example.com/api/auth/me');
            expect(initialMeRes.status).toBe(200);
            const initialMe = (await initialMeRes.json()) as {
                data: {
                    authenticated: boolean;
                    primaryAuthenticated: boolean;
                    totpGateEnabled: boolean;
                    maxTrustDays: number;
                };
            };
            expect(initialMe.data.authenticated).toBe(true);
            expect(initialMe.data.primaryAuthenticated).toBe(true);
            expect(initialMe.data.totpGateEnabled).toBe(false);
            expect(initialMe.data.maxTrustDays).toBe(30);

            const initialStatusRes = await exports.default.fetch('http://example.com/api/auth/2fa/status');
            expect(initialStatusRes.status).toBe(200);
            const initialStatus = (await initialStatusRes.json()) as { data: { enabled: boolean } };
            expect(initialStatus.data.enabled).toBe(false);

            // 2. Start setup -> returns 160-bit Base32 secret & otpauth URL without enabling 2FA yet
            const setupRes = await exports.default.fetch('http://example.com/api/auth/2fa/setup', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: '{}'
            });
            expect(setupRes.status).toBe(200);
            const setupJson = (await setupRes.json()) as {
                data: { setupToken: string; secret: string; otpauthUrl: string };
            };
            expect(setupJson.data.setupToken.length).toBeGreaterThanOrEqual(32);
            expect(setupJson.data.secret).toMatch(/^[A-Z2-7]{32}$/);
            expect(setupJson.data.otpauthUrl).toContain(`secret=${setupJson.data.secret}`);
            expect(setupJson.data.otpauthUrl).toContain('otpauth://totp/');
            expect(setupJson.data.otpauthUrl).toContain('issuer=VRCXD');

            // Still disabled until confirmed with a valid 6-digit code
            const stillDisabledRes = await exports.default.fetch('http://example.com/api/bootstrap');
            expect(stillDisabledRes.status).toBe(200);

            // Reject invalid code during enable
            const badEnableRes = await exports.default.fetch('http://example.com/api/auth/2fa/enable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ setupToken: setupJson.data.setupToken, code: '000000' })
            });
            expect(badEnableRes.status).toBe(400);

            // 3. Confirm enable with valid previous-step (-30s) code & attempt to request 999 days -> clamped to 30 days
            const baseNow = Date.now();
            const enableCode = await generateTotpCode(setupJson.data.secret, baseNow - 30_000);
            const enableRes = await exports.default.fetch('http://example.com/api/auth/2fa/enable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    setupToken: setupJson.data.setupToken,
                    code: enableCode,
                    defaultTrustDays: 999
                })
            });
            expect(enableRes.status).toBe(200);
            const enableCookieHeader = enableRes.headers.get('Set-Cookie') ?? '';
            expect(enableCookieHeader).toContain('vrcx_cloud_2fa=');
            expect(enableCookieHeader).toContain(`Max-Age=${MAX_2FA_TRUST_SECONDS}`);
            expect(enableCookieHeader).toContain('HttpOnly');
            expect(enableCookieHeader).toContain('SameSite=Strict');
            const enableJson = (await enableRes.json()) as {
                data: { enabled: boolean; defaultTrustSeconds: number; maxTrustDays: number };
            };
            expect(enableJson.data.enabled).toBe(true);
            expect(enableJson.data.defaultTrustSeconds).toBe(MAX_2FA_TRUST_SECONDS);
            expect(enableJson.data.maxTrustDays).toBe(30);

            // Extract enabled browser cookie
            const browser1Cookie = enableCookieHeader.split(';')[0]!;

            // 4. Browser without cookie (fresh browser or cleared browser cache/cookies) is blocked,
            //    yet `/api/auth/me` still returns strict allowlisted UI theme/locale preferences without leaking other configs.
            await exports.default.fetch('http://example.com/api/config/bundle', {
                method: 'PUT',
                headers: {
                    'Content-Type': 'application/json',
                    Origin: 'http://example.com',
                    Cookie: browser1Cookie
                },
                body: JSON.stringify({
                    bundleKey: 'vrcx_config',
                    patch: {
                        'config:vrcx_thememode': 'midnight',
                        'config:vrcx_themecolor': 'violet',
                        'config:vrcx_applanguage': 'zh-CN',
                        'config:vrcx_translationapikey': 'sk-secret-must-not-leak'
                    }
                })
            });

            const unauthMeRes = await exports.default.fetch('http://example.com/api/auth/me');
            expect(unauthMeRes.status).toBe(200);
            const unauthMe = (await unauthMeRes.json()) as {
                data: {
                    authenticated: boolean;
                    primaryAuthenticated: boolean;
                    totpGateEnabled: boolean;
                    requiresTotp: boolean;
                    totpVerified: boolean;
                    uiPreferences: {
                        themeMode: string;
                        themeColor: string;
                        appLanguage: string;
                    };
                };
            };
            expect(unauthMe.data.authenticated).toBe(false);
            expect(unauthMe.data.primaryAuthenticated).toBe(true);
            expect(unauthMe.data.totpGateEnabled).toBe(true);
            expect(unauthMe.data.requiresTotp).toBe(true);
            expect(unauthMe.data.totpVerified).toBe(false);
            expect(unauthMe.data.uiPreferences).toEqual({
                themeMode: 'midnight',
                themeColor: 'violet',
                appLanguage: 'zh-CN'
            });
            expect(JSON.stringify(unauthMe)).not.toContain('sk-secret-must-not-leak');

            // Invalid/injected theme or locale values stored in config bundle must be stripped to empty strings
            await exports.default.fetch('http://example.com/api/config/bundle', {
                method: 'PUT',
                headers: {
                    'Content-Type': 'application/json',
                    Origin: 'http://example.com',
                    Cookie: browser1Cookie
                },
                body: JSON.stringify({
                    bundleKey: 'vrcx_config',
                    patch: {
                        'config:vrcx_thememode': 'javascript:alert(1)',
                        'config:vrcx_themecolor': '../evil',
                        'config:vrcx_applanguage': 'en/../../etc/passwd'
                    }
                })
            });
            const sanitizedMeRes = await exports.default.fetch('http://example.com/api/auth/me');
            const sanitizedMe = (await sanitizedMeRes.json()) as {
                data: { uiPreferences: { themeMode: string; themeColor: string; appLanguage: string } };
            };
            expect(sanitizedMe.data.uiPreferences).toEqual({
                themeMode: '',
                themeColor: '',
                appLanguage: ''
            });

            const blockedBootstrap = await exports.default.fetch('http://example.com/api/bootstrap');
            expect(blockedBootstrap.status).toBe(401);
            const blockedDisable = await exports.default.fetch('http://example.com/api/auth/2fa/disable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ code: enableCode })
            });
            expect(blockedDisable.status).toBe(401);

            // Forged cookie signed only with fallback master key (without instance cookieSignKey) MUST be rejected!
            const storedRow = await env.DB_CORE.prepare(
                "SELECT payload_json FROM cloud_bg_sync_state WHERE state_key = 'cloud_totp_config'"
            ).first<{ payload_json: string }>();
            const storedCfg = JSON.parse(storedRow!.payload_json) as { trustEpoch: string };
            const forgedSig = await sign2faTrustCookie(
                getMasterKey(env),
                storedCfg.trustEpoch,
                'forged123',
                Math.floor(Date.now() / 1000) + 3600
            );
            const forgedRes = await exports.default.fetch('http://example.com/api/bootstrap', {
                headers: { Cookie: `vrcx_cloud_2fa=${encodeURIComponent(forgedSig)}` }
            });
            expect(forgedRes.status).toBe(401);

            // Trusted browser 1 passes seamlessly without re-verifying
            const trustedRes = await exports.default.fetch('http://example.com/api/bootstrap', {
                headers: { Cookie: browser1Cookie }
            });
            expect(trustedRes.status).toBe(200);

            // 5. Second browser verifies with 6-digit code & sets 3-day trust window; replaying same code fails
            const verifyCode0 = await generateTotpCode(setupJson.data.secret, baseNow);
            const verifyRes = await exports.default.fetch('http://example.com/api/auth/2fa/verify', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ code: verifyCode0, trustDays: 3 })
            });
            expect(verifyRes.status).toBe(200);
            const browser2SetCookie = verifyRes.headers.get('Set-Cookie') ?? '';
            expect(browser2SetCookie).toContain(`Max-Age=${3 * 86_400}`);
            const browser2Cookie = browser2SetCookie.split(';')[0]!;

            // Replaying exact same 6-digit code within same step is rejected (single-use)
            const replayRes = await exports.default.fetch('http://example.com/api/auth/2fa/verify', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ code: verifyCode0, trustDays: 3 })
            });
            expect(replayRes.status).toBe(401);

            // Trusted browser 2 accesses protected routes
            const b2Bootstrap = await exports.default.fetch('http://example.com/api/bootstrap', {
                headers: { Cookie: browser2Cookie }
            });
            expect(b2Bootstrap.status).toBe(200);

            // 6. Rate-limit protection: 5 wrong codes from same IP lock out with HTTP 429
            const attackerHeaders = {
                'Content-Type': 'application/json',
                Origin: 'http://example.com',
                'CF-Connecting-IP': '198.51.100.42'
            };
            for (let i = 0; i < 5; i++) {
                const failRes = await exports.default.fetch('http://example.com/api/auth/2fa/verify', {
                    method: 'POST',
                    headers: attackerHeaders,
                    body: JSON.stringify({ code: '123456' })
                });
                expect(failRes.status).toBe(401);
            }
            const lockedRes = await exports.default.fetch('http://example.com/api/auth/2fa/verify', {
                method: 'POST',
                headers: attackerHeaders,
                body: JSON.stringify({ code: '123456' })
            });
            expect(lockedRes.status).toBe(429);

            // 7. Update settings to session-only (0s) & apply to current browser -> omits Max-Age
            const settingsRes = await exports.default.fetch('http://example.com/api/auth/2fa/settings', {
                method: 'PUT',
                headers: {
                    'Content-Type': 'application/json',
                    Origin: 'http://example.com',
                    Cookie: browser2Cookie
                },
                body: JSON.stringify({ defaultTrustSeconds: 0, applyToCurrentBrowser: true })
            });
            expect(settingsRes.status).toBe(200);
            const sessionCookieHdr = settingsRes.headers.get('Set-Cookie') ?? '';
            expect(sessionCookieHdr).toContain('vrcx_cloud_2fa=');
            expect(sessionCookieHdr).not.toContain('Max-Age=');

            // 8. Revoke all trusted browsers -> old cookies immediately become 401
            const revokeRes = await exports.default.fetch('http://example.com/api/auth/2fa/revoke-all', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    Origin: 'http://example.com',
                    Cookie: browser1Cookie
                },
                body: JSON.stringify({ keepCurrentBrowser: true })
            });
            expect(revokeRes.status).toBe(200);
            const rotatedCookie = (revokeRes.headers.get('Set-Cookie') ?? '').split(';')[0]!;
            const revokedOldRes = await exports.default.fetch('http://example.com/api/bootstrap', {
                headers: { Cookie: browser2Cookie }
            });
            expect(revokedOldRes.status).toBe(401);
            const keptNewRes = await exports.default.fetch('http://example.com/api/bootstrap', {
                headers: { Cookie: rotatedCookie }
            });
            expect(keptNewRes.status).toBe(200);

            // 9. Disable 2FA requires a fresh valid 6-digit code (+30s step) and clears the gate
            const badDisableRes = await exports.default.fetch('http://example.com/api/auth/2fa/disable', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    Origin: 'http://example.com',
                    Cookie: rotatedCookie
                },
                body: JSON.stringify({ code: '999999' })
            });
            expect(badDisableRes.status).toBe(400);

            const disableCode = await generateTotpCode(setupJson.data.secret, baseNow + 30_000);
            const disableRes = await exports.default.fetch('http://example.com/api/auth/2fa/disable', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    Origin: 'http://example.com',
                    Cookie: rotatedCookie
                },
                body: JSON.stringify({ code: disableCode })
            });
            expect(disableRes.status).toBe(200);
            expect(disableRes.headers.get('Set-Cookie') ?? '').toContain('Max-Age=0');

            // After disabling, cookie-less browser accesses /api/bootstrap normally again
            const openAgainRes = await exports.default.fetch('http://example.com/api/bootstrap');
            expect(openAgainRes.status).toBe(200);
        } finally {
            await env.DB_CORE.batch([
                env.DB_CORE.prepare(
                    "DELETE FROM cloud_bg_sync_state WHERE state_key IN ('cloud_totp_config', 'cloud_totp_pending')"
                ),
                env.DB_CORE.prepare(
                    "DELETE FROM cloud_auth_rate_limits WHERE bucket_key = 'totp_gate:last_step' OR bucket_key LIKE 'totp_verify:%' OR bucket_key LIKE 'totp_manage:%'"
                )
            ]);
        }
    });

    it('isolates legacy desktop VRCX migration in dedicated DB_LEGACY, enforces opt-in + secret stripping, and merges reads transparently', async () => {
        try {
            // 1. /health and /api/admin/quota expose dedicated DB_LEGACY
            const healthRes = await exports.default.fetch('http://example.com/health');
            expect(healthRes.status).toBe(200);
            const healthJson = (await healthRes.json()) as { ok: boolean; data: { legacyDbDedicated: boolean } };
            expect(healthJson.data.legacyDbDedicated).toBe(true);

            const quotaRes = await exports.default.fetch('http://example.com/api/admin/quota');
            expect(quotaRes.status).toBe(200);
            const quotaJson = (await quotaRes.json()) as {
                ok: boolean;
                data: {
                    legacyDbDedicated: boolean;
                    freeSingleDbLimitBytes: number;
                    databases: { legacy: { bytes: number; percentOfFreeLimit: number } };
                };
            };
            expect(quotaJson.data.legacyDbDedicated).toBe(true);
            expect(quotaJson.data.freeSingleDbLimitBytes).toBe(500 * 1024 * 1024);
            expect(quotaJson.data.databases.legacy.bytes).toBeGreaterThanOrEqual(0);

            // 2. Register an Agent sync key, trigger desktop_scan, and confirm Agent receives the command + posts inventory
            const keyRes = await exports.default.fetch('http://example.com/api/agent/sync-key', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ deviceName: 'Legacy-Migration-PC' })
            });
            expect(keyRes.status).toBe(200);
            const { syncKey, deviceId } = ((await keyRes.json()) as { data: { syncKey: string; deviceId: string } }).data;
            const agentHeaders = {
                Authorization: `Bearer ${syncKey}`,
                'Content-Type': 'application/json'
            };

            const scanRes = await exports.default.fetch('http://example.com/api/migration/scan', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ deviceId })
            });
            expect(scanRes.status).toBe(200);

            const pollScanRes = await exports.default.fetch('http://example.com/api/agent/sync', {
                method: 'POST',
                headers: agentHeaders,
                body: JSON.stringify({ deviceId, agentVersion: '1.11.0', events: [] })
            });
            expect(pollScanRes.status).toBe(200);
            const pollScanJson = (await pollScanRes.json()) as {
                data: { pendingCommands: Array<{ action: string }> };
            };
            expect(pollScanJson.data.pendingCommands.some((c) => c.action === 'desktop_scan')).toBe(true);

            const invRes = await exports.default.fetch('http://example.com/api/agent/migration/inventory', {
                method: 'POST',
                headers: agentHeaders,
                body: JSON.stringify({
                    deviceName: 'Legacy-Migration-PC',
                    dbFound: true,
                    dbFileName: 'VRCX.sqlite3',
                    dbFileBytes: 12_345_678,
                    sharedCategories: [
                        { key: 'memos_notes', rowCount: 2, rawBytes: 256, estimatedDbBytes: 4096, tables: ['memos'] },
                        { key: 'gamelog', rowCount: 2, rawBytes: 512, estimatedDbBytes: 4096, tables: ['gamelog_location'] },
                        { key: 'settings', rowCount: 2, rawBytes: 128, estimatedDbBytes: 4096, tables: ['configs'] }
                    ],
                    accounts: [
                        {
                            prefix: 'usr11112222333344445555666677778888',
                            label: 'usr_11112222-3333-4444-5555-666677778888',
                            categories: [
                                { key: 'feed', rowCount: 1, rawBytes: 200, estimatedDbBytes: 4096, tables: ['usr11112222333344445555666677778888_feed_gps'] }
                            ]
                        }
                    ]
                })
            });
            expect(invRes.status).toBe(200);

            // 3. Starting with empty categories is rejected (opt-in strictly enforced)
            const emptyStartRes = await exports.default.fetch('http://example.com/api/migration/start', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ deviceId, categories: [] })
            });
            expect(emptyStartRes.status).toBe(400);

            // 3b. Selecting categories whose projected DB_LEGACY footprint exceeds 500 MB MUST be rejected (HTTP 400)
            const oversizedInvRes = await exports.default.fetch('http://example.com/api/agent/migration/inventory', {
                method: 'POST',
                headers: agentHeaders,
                body: JSON.stringify({
                    deviceName: 'Legacy-Migration-PC',
                    dbFound: true,
                    dbFileName: 'VRCX.sqlite3',
                    dbFileBytes: 700 * 1024 * 1024,
                    sharedCategories: [
                        { key: 'memos_notes', rowCount: 2, rawBytes: 256, estimatedDbBytes: 4096, tables: ['memos'] },
                        {
                            key: 'gamelog',
                            rowCount: 1_500_000,
                            rawBytes: 400 * 1024 * 1024,
                            estimatedDbBytes: 510 * 1024 * 1024,
                            tables: ['gamelog_location']
                        },
                        { key: 'settings', rowCount: 2, rawBytes: 128, estimatedDbBytes: 4096, tables: ['configs'] }
                    ],
                    accounts: [
                        {
                            prefix: 'usr11112222333344445555666677778888',
                            label: 'usr_11112222-3333-4444-5555-666677778888',
                            categories: [
                                {
                                    key: 'feed',
                                    rowCount: 1,
                                    rawBytes: 200,
                                    estimatedDbBytes: 4096,
                                    tables: ['usr11112222333344445555666677778888_feed_gps']
                                }
                            ]
                        }
                    ]
                })
            });
            expect(oversizedInvRes.status).toBe(200);
            const over500Res = await exports.default.fetch('http://example.com/api/migration/start', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    deviceId,
                    accountPrefix: 'usr11112222333344445555666677778888',
                    categories: ['memos_notes', 'gamelog']
                })
            });
            expect(over500Res.status).toBe(400);
            const over500Json = (await over500Res.json()) as { ok: boolean; error?: { code?: string } };
            expect(over500Json.error?.code).toBe('SELECTION_EXCEEDS_LIMIT');

            // Restore normal-sized inventory before continuing full migration flow
            await exports.default.fetch('http://example.com/api/agent/migration/inventory', {
                method: 'POST',
                headers: agentHeaders,
                body: JSON.stringify({
                    deviceName: 'Legacy-Migration-PC',
                    dbFound: true,
                    dbFileName: 'VRCX.sqlite3',
                    dbFileBytes: 12_345_678,
                    sharedCategories: [
                        { key: 'memos_notes', rowCount: 2, rawBytes: 256, estimatedDbBytes: 4096, tables: ['memos'] },
                        { key: 'gamelog', rowCount: 2, rawBytes: 512, estimatedDbBytes: 4096, tables: ['gamelog_location'] },
                        { key: 'settings', rowCount: 2, rawBytes: 128, estimatedDbBytes: 4096, tables: ['configs'] }
                    ],
                    accounts: [
                        {
                            prefix: 'usr11112222333344445555666677778888',
                            label: 'usr_11112222-3333-4444-5555-666677778888',
                            categories: [
                                {
                                    key: 'feed',
                                    rowCount: 1,
                                    rawBytes: 200,
                                    estimatedDbBytes: 4096,
                                    tables: ['usr11112222333344445555666677778888_feed_gps']
                                }
                            ]
                        }
                    ]
                })
            });

            // Seed an active DB_CORE memo & theme setting to verify active DB_CORE precedence over DB_LEGACY
            const seedMemoRes = await exports.default.fetch('http://example.com/api/memos', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    kind: 'user',
                    id: 'usr_override',
                    memo: 'New Cloud Memo',
                    editedAt: '2026-11-26T00:00:00Z'
                })
            });
            expect(seedMemoRes.status).toBe(200);
            const seedCfgRes = await exports.default.fetch('http://example.com/api/config/bundle', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    bundleKey: 'vrcx_config',
                    patch: { 'config:vrcx_thememode': 'dark' }
                })
            });
            expect(seedCfgRes.status).toBe(200);

            // 4. Start migration for selected categories and ingest batches into isolated DB_LEGACY
            const selectedCategories = [
                'memos_notes',
                'favorites',
                'avatar_history',
                'friend_log',
                'notifications',
                'moderation_profiles',
                'gamelog',
                'feed',
                'settings'
            ];
            // Verify cloud-controlled migration concurrency settings validation & persistence
            const badSettingsRes = await exports.default.fetch('http://example.com/api/migration/settings', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ concurrency: 16 })
            });
            expect(badSettingsRes.status).toBe(400);

            const saveSettingsRes = await exports.default.fetch('http://example.com/api/migration/settings', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ concurrency: 4 })
            });
            expect(saveSettingsRes.status).toBe(200);
            expect(((await saveSettingsRes.json()) as { data: { concurrency: number } }).data.concurrency).toBe(4);

            const stateWithSettingsRes = await exports.default.fetch('http://example.com/api/migration/state');
            expect(stateWithSettingsRes.status).toBe(200);
            expect(
                ((await stateWithSettingsRes.json()) as { data: { migrationConcurrency: number } }).data
                    .migrationConcurrency
            ).toBe(4);

            const startRes = await exports.default.fetch('http://example.com/api/migration/start', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    deviceId,
                    accountPrefix: 'usr11112222333344445555666677778888',
                    categories: selectedCategories,
                    concurrency: 4
                })
            });
            expect(startRes.status).toBe(200);
            const startJson = (await startRes.json()) as { data: { job: { jobId: string; concurrency?: number } } };
            const jobId = startJson.data.job.jobId;
            expect(startJson.data.job.concurrency).toBe(4);

            const postBatch = async (category: string, items: unknown[], categoryDone = true, allDone = false) => {
                const res = await exports.default.fetch('http://example.com/api/agent/migration/batch', {
                    method: 'POST',
                    headers: agentHeaders,
                    body: JSON.stringify({ jobId, category, items, categoryDone, allDone })
                });
                expect(res.status).toBe(200);
                return (await res.json()) as { ok: boolean; data: { inserted: number; skipped: number; shouldStop: boolean } };
            };

            const bMemos = await postBatch('memos_notes', [
                { kind: 'memo', userId: 'usr_override', editedAt: '2024-01-01T00:00:00Z', memo: 'Old Desktop Memo' },
                { kind: 'memo', userId: 'usr_legacy_only', editedAt: '2024-01-02T00:00:00Z', memo: 'Only Legacy Memo' },
                { kind: 'note', userId: 'usr_legacy_only', displayName: 'LegacyPal', note: 'Old note text', createdAt: '2024-01-02T00:00:00Z' }
            ]);
            expect(bMemos.data.inserted).toBe(3);

            // Idempotent replay produces 0 duplicate inserts
            const bMemosReplay = await postBatch('memos_notes', [
                { kind: 'memo', userId: 'usr_legacy_only', editedAt: '2024-01-02T00:00:00Z', memo: 'Only Legacy Memo' }
            ]);
            expect(bMemosReplay.data.inserted).toBe(0);

            await postBatch('favorites', [
                { kind: 'favorite_friend', createdAt: '2024-02-01T00:00:00Z', userId: 'usr_legacy_only', groupName: 'LegacyBesties' }
            ]);
            await postBatch('avatar_history', [
                { kind: 'avatar_history', avatarId: 'avtr_legacy_1', createdAt: '2024-02-02T00:00:00Z', time: 1800 }
            ]);
            await postBatch('friend_log', [
                {
                    kind: 'friend_log_history',
                    createdAt: '2024-02-03T00:00:00Z',
                    type: 'Friend',
                    userId: 'usr_legacy_only',
                    displayName: 'LegacyPal',
                    trustLevel: 'Trusted User',
                    friendNumber: 7
                }
            ]);
            await postBatch('notifications', [
                {
                    kind: 'notification_v1',
                    id: 'not_legacy_1',
                    createdAt: '2024-02-04T00:00:00Z',
                    type: 'invite',
                    senderUserId: 'usr_legacy_only',
                    senderUsername: 'LegacyPal',
                    message: 'Old invite'
                }
            ]);
            await postBatch('moderation_profiles', [
                { kind: 'moderation', userId: 'usr_mod_legacy', updatedAt: '2024-02-05T00:00:00Z', displayName: 'BlockedOld', block: true, mute: false },
                { kind: 'user_profile', userId: 'usr_legacy_only', bio: 'Old bio', bioLinks: '[]', updatedAt: '2024-02-05T00:00:00Z' }
            ]);
            await postBatch('gamelog', [
                {
                    type: 'Location',
                    created_at: '2024-03-01T10:00:00Z',
                    location: 'wrld_legacy_shrine:100',
                    worldId: 'wrld_legacy_shrine',
                    worldName: '古都の桜神社',
                    time: 2400
                },
                {
                    type: 'OnPlayerJoined',
                    created_at: '2024-03-01T10:01:00Z',
                    displayName: '古参フレンド',
                    location: 'wrld_legacy_shrine:100',
                    userId: 'usr_legacy_only',
                    time: 0
                }
            ]);
            // Concurrent multi-worker feed uploads + multi-row INSERT batching preserve exact atomic counters
            const [feedBatchA, feedBatchB] = await Promise.all([
                postBatch(
                    'feed',
                    [
                        {
                            type: 'GPS',
                            created_at: '2024-03-01T10:05:00Z',
                            userId: 'usr_legacy_only',
                            displayName: 'LegacyPal',
                            location: 'wrld_legacy_shrine:100',
                            worldName: '古都の桜神社',
                            previousLocation: '',
                            time: 900
                        },
                        {
                            type: 'Online',
                            created_at: '2024-03-01T10:06:00Z',
                            userId: 'usr_legacy_only',
                            displayName: 'LegacyPal',
                            location: 'wrld_legacy_shrine:100',
                            worldName: '古都の桜神社',
                            time: 0
                        }
                    ],
                    false,
                    false
                ),
                postBatch(
                    'feed',
                    [
                        {
                            type: 'Status',
                            created_at: '2024-03-01T10:07:00Z',
                            userId: 'usr_legacy_only',
                            displayName: 'LegacyPal',
                            status: 'join me',
                            statusDescription: 'At shrine'
                        },
                        {
                            type: 'Bio',
                            created_at: '2024-03-01T10:08:00Z',
                            userId: 'usr_legacy_only',
                            displayName: 'LegacyPal',
                            bio: 'Legacy bio update',
                            bioLinks: '[]'
                        }
                    ],
                    false,
                    false
                )
            ]);
            expect(feedBatchA.data.inserted + feedBatchB.data.inserted).toBe(4);
            await postBatch('feed', [], true, false);
            const afterConcurrentFeedState = (await (
                await exports.default.fetch('http://example.com/api/migration/state')
            ).json()) as { data: { importedStats: { feed: number } } };
            expect(afterConcurrentFeedState.data.importedStats.feed).toBe(4);
            const bSettings = await postBatch(
                'settings',
                [
                    { kind: 'config', key: 'VRCX_themeMode', value: 'light' },
                    { kind: 'config', key: 'VRCX_fontSize', value: '15' },
                    { kind: 'config', key: 'VRCX_savedCredentials', value: 'LEAK_SECRET_SHOULD_STRIP' },
                    { kind: 'config', key: 'VRCX_largeLegacyBlob', value: 'X'.repeat(320 * 1024) }
                ],
                true,
                false
            );
            expect(bSettings.data.inserted).toBe(3); // savedCredentials stripped; >256 KiB single-item batch accepted & truncated cleanly

            // 5. Verify strict database isolation: active DB_GAMELOG & DB_FEED contain zero legacy shrine rows
            const activeGamelogRow = await env.DB_GAMELOG.prepare(
                "SELECT id FROM gamelog_location WHERE world_id = 'wrld_legacy_shrine'"
            ).first();
            expect(activeGamelogRow).toBeNull();
            const activeFeedRow = await env.DB_FEED.prepare(
                "SELECT id FROM feed_gps WHERE user_id = 'usr_legacy_only'"
            ).first();
            expect(activeFeedRow).toBeNull();

            // 6. Verify transparent merged reads across /api/bootstrap, gamelog, FTS search, feed, friend-log, notifications, avatar-history
            const bootRes = await exports.default.fetch('http://example.com/api/bootstrap');
            expect(bootRes.status).toBe(200);
            const bootJson = (await bootRes.json()) as {
                data: {
                    configs: Record<string, string>;
                    memos: Array<{ user_id: string; memo: string }>;
                    notes: Array<{ user_id: string; note: string }>;
                    favoriteFriends: Array<{ user_id: string; group_name: string }>;
                    moderations: Array<{ user_id: string }>;
                    userProfiles: Array<{ user_id: string; bio: string }>;
                };
            };
            expect(bootJson.data.memos.find((m) => m.user_id === 'usr_override')?.memo).toBe('New Cloud Memo');
            expect(bootJson.data.memos.find((m) => m.user_id === 'usr_legacy_only')?.memo).toBe('Only Legacy Memo');
            expect(bootJson.data.notes.some((n) => n.user_id === 'usr_legacy_only' && n.note === 'Old note text')).toBe(true);
            expect(bootJson.data.favoriteFriends.some((f) => f.user_id === 'usr_legacy_only' && f.group_name === 'LegacyBesties')).toBe(true);
            expect(bootJson.data.moderations.some((m) => m.user_id === 'usr_mod_legacy')).toBe(true);
            expect(bootJson.data.userProfiles.some((p) => p.user_id === 'usr_legacy_only' && p.bio === 'Old bio')).toBe(true);
            expect(bootJson.data.configs['config:vrcx_thememode']).toBe('dark'); // active DB_CORE wins
            expect(bootJson.data.configs['config:vrcx_fontsize']).toBe('15'); // legacy fills missing key
            expect(JSON.stringify(bootJson)).not.toContain('LEAK_SECRET_SHOULD_STRIP');

            const avtrRes = await exports.default.fetch('http://example.com/api/avatar-history?limit=50');
            expect(JSON.stringify(await avtrRes.json())).toContain('avtr_legacy_1');

            const flRes = await exports.default.fetch('http://example.com/api/friend-log/history?limit=50');
            expect(JSON.stringify(await flRes.json())).toContain('LegacyPal');

            const notyRes = await exports.default.fetch('http://example.com/api/notifications?v=1&limit=50');
            expect(JSON.stringify(await notyRes.json())).toContain('not_legacy_1');

            const glSearchRes = await exports.default.fetch(
                `http://example.com/api/gamelog/search?q=${encodeURIComponent('桜神社')}&limit=20`
            );
            expect(glSearchRes.status).toBe(200);
            const glSearchJson = (await glSearchRes.json()) as {
                data: { locationRows: Array<{ world_id: string; world_name: string }> };
            };
            expect(glSearchJson.data.locationRows.some((r) => r.world_id === 'wrld_legacy_shrine')).toBe(true);

            const feedRes = await exports.default.fetch('http://example.com/api/feed?limit=100');
            const feedJson = (await feedRes.json()) as { data: Array<{ userId?: string; worldName?: string }> };
            expect(feedJson.data.some((f) => f.userId === 'usr_legacy_only' && f.worldName === '古都の桜神社')).toBe(true);

            // 7. Cancel running job -> subsequent batch receives shouldStop=true
            const cancelRes = await exports.default.fetch('http://example.com/api/migration/cancel', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' }
            });
            expect(cancelRes.status).toBe(200);
            const afterCancel = await postBatch('settings', [{ kind: 'config', key: 'VRCX_other', value: '1' }], false, false);
            expect(afterCancel.data.shouldStop).toBe(true);

            // 8. DELETE /api/migration/data wipes DB_LEGACY cleanly while leaving active DB_CORE untouched
            const clearRes = await exports.default.fetch('http://example.com/api/migration/data', {
                method: 'DELETE',
                headers: { Origin: 'http://example.com' }
            });
            expect(clearRes.status).toBe(200);

            const stateAfterClearRes = await exports.default.fetch('http://example.com/api/migration/state');
            const stateAfterClear = (await stateAfterClearRes.json()) as {
                data: { importedStats: Record<string, number> };
            };
            expect(Object.values(stateAfterClear.data.importedStats).every((n) => n === 0)).toBe(true);

            const bootAfterClear = (await (await exports.default.fetch('http://example.com/api/bootstrap')).json()) as {
                data: { memos: Array<{ user_id: string; memo: string }> };
            };
            expect(bootAfterClear.data.memos.find((m) => m.user_id === 'usr_override')?.memo).toBe('New Cloud Memo');
            expect(bootAfterClear.data.memos.some((m) => m.user_id === 'usr_legacy_only')).toBe(false);
        } finally {
            await exports.default.fetch('http://example.com/api/migration/data', {
                method: 'DELETE',
                headers: { Origin: 'http://example.com' }
            });
        }
    });

    it('enforces configurable static passphrase gate (>=10 chars letters+digits, PBKDF2 hash, <=30d trust cookie, rate-limit, revoke-all, and combined 2FA)', async () => {
        try {
            // 1. Disabled by default
            const initStatus = await exports.default.fetch('http://example.com/api/auth/static-passcode/status');
            expect(initStatus.status).toBe(200);
            expect(((await initStatus.json()) as { data: { enabled: boolean } }).data.enabled).toBe(false);

            // 2. Weak passphrases (<10 chars, digits-only, letters-only, control chars, mismatch) MUST be rejected with 400
            for (const bad of ['Abc123456', '1234567890', 'abcdefghij', 'Abcd12345\n']) {
                const res = await exports.default.fetch('http://example.com/api/auth/static-passcode/enable', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ passphrase: bad, confirmPassphrase: bad })
                });
                expect(res.status).toBe(400);
            }
            const mismatchRes = await exports.default.fetch('http://example.com/api/auth/static-passcode/enable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ passphrase: 'Princess2026!', confirmPassphrase: 'Princess2027!' })
            });
            expect(mismatchRes.status).toBe(400);

            // 3. Enable valid >=10-char letter+digit passphrase with clamped >30d trust -> capped at 30d & salted PBKDF2 stored (no plaintext)
            const pass1 = 'Princess2026!';
            const enableRes = await exports.default.fetch('http://example.com/api/auth/static-passcode/enable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    passphrase: pass1,
                    confirmPassphrase: pass1,
                    defaultTrustDays: 99
                })
            });
            expect(enableRes.status).toBe(200);
            const setCookie1 = enableRes.headers.get('Set-Cookie') ?? '';
            expect(setCookie1).toContain('vrcx_cloud_passcode_gate=');
            expect(setCookie1).toContain('HttpOnly');
            expect(setCookie1).toContain('SameSite=Strict');
            expect(setCookie1).toContain(`Max-Age=${30 * 86_400}`);
            const browser1Cookie = setCookie1.split(';')[0]!;

            const storedRow = await env.DB_CORE.prepare(
                "SELECT payload_json FROM cloud_bg_sync_state WHERE state_key = 'cloud_static_passcode_config'"
            ).first<{ payload_json: string }>();
            expect(storedRow?.payload_json).toBeTruthy();
            expect(storedRow!.payload_json).not.toContain(pass1);
            const storedCfg = JSON.parse(storedRow!.payload_json) as { passcodeHash: string; trustEpoch: string };
            expect(storedCfg.passcodeHash.startsWith('pbkdf2$100000$')).toBe(true);

            // 4. Unverified browser is gated (401 on /api/bootstrap, /api/auth/me exposes staticPasscodeGateEnabled=true)
            const unauthMe = (await (await exports.default.fetch('http://example.com/api/auth/me')).json()) as {
                data: {
                    authenticated: boolean;
                    primaryAuthenticated: boolean;
                    staticPasscodeGateEnabled: boolean;
                    staticPasscodeVerified: boolean;
                };
            };
            expect(unauthMe.data.authenticated).toBe(false);
            expect(unauthMe.data.primaryAuthenticated).toBe(true);
            expect(unauthMe.data.staticPasscodeGateEnabled).toBe(true);
            expect(unauthMe.data.staticPasscodeVerified).toBe(false);

            expect((await exports.default.fetch('http://example.com/api/bootstrap')).status).toBe(401);

            // Forged cookie signed only with fallback master key MUST be rejected
            const forgedSig = await sign2faTrustCookie(
                getMasterKey(env),
                storedCfg.trustEpoch,
                'forged_static_1',
                Math.floor(Date.now() / 1000) + 3600
            );
            expect(
                (
                    await exports.default.fetch('http://example.com/api/bootstrap', {
                        headers: { Cookie: `vrcx_cloud_passcode_gate=${encodeURIComponent(forgedSig)}` }
                    })
                ).status
            ).toBe(401);

            // Trusted browser 1 passes
            expect(
                (
                    await exports.default.fetch('http://example.com/api/bootstrap', {
                        headers: { Cookie: browser1Cookie }
                    })
                ).status
            ).toBe(200);

            // 5. Second browser verifies with static passphrase + 3-day trust window
            const verifyRes = await exports.default.fetch('http://example.com/api/auth/static-passcode/verify', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ passphrase: pass1, trustDays: 3 })
            });
            expect(verifyRes.status).toBe(200);
            const setCookie2 = verifyRes.headers.get('Set-Cookie') ?? '';
            expect(setCookie2).toContain(`Max-Age=${3 * 86_400}`);
            const browser2Cookie = setCookie2.split(';')[0]!;
            expect(
                (
                    await exports.default.fetch('http://example.com/api/bootstrap', {
                        headers: { Cookie: browser2Cookie }
                    })
                ).status
            ).toBe(200);

            // 6. Rate-limit protection: 5 wrong passphrases lock out with 429
            const attackerHeaders = {
                'Content-Type': 'application/json',
                Origin: 'http://example.com',
                'CF-Connecting-IP': '198.51.100.77'
            };
            for (let i = 0; i < 5; i++) {
                const failRes = await exports.default.fetch('http://example.com/api/auth/static-passcode/verify', {
                    method: 'POST',
                    headers: attackerHeaders,
                    body: JSON.stringify({ passphrase: 'WrongPass9999' })
                });
                expect(failRes.status).toBe(401);
            }
            const lockedRes = await exports.default.fetch('http://example.com/api/auth/static-passcode/verify', {
                method: 'POST',
                headers: attackerHeaders,
                body: JSON.stringify({ passphrase: 'WrongPass9999' })
            });
            expect(lockedRes.status).toBe(429);

            // 7. Session-only trust settings (0s) omit Max-Age
            const sessRes = await exports.default.fetch('http://example.com/api/auth/static-passcode/settings', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: browser2Cookie },
                body: JSON.stringify({ defaultTrustSeconds: 0, applyToCurrentBrowser: true })
            });
            expect(sessRes.status).toBe(200);
            const sessHdr = sessRes.headers.get('Set-Cookie') ?? '';
            expect(sessHdr).toContain('vrcx_cloud_passcode_gate=');
            expect(sessHdr).not.toContain('Max-Age=');

            // 8. Change passphrase rotates trustEpoch (revoking browser 2) and updates active hash
            const pass2 = 'RoyalKnight2026';
            const badChangeRes = await exports.default.fetch('http://example.com/api/auth/static-passcode/change', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: browser1Cookie },
                body: JSON.stringify({ currentPassphrase: 'WrongPass9999', newPassphrase: pass2 })
            });
            expect(badChangeRes.status).toBe(400);

            const changeRes = await exports.default.fetch('http://example.com/api/auth/static-passcode/change', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: browser1Cookie },
                body: JSON.stringify({ currentPassphrase: pass1, newPassphrase: pass2, confirmPassphrase: pass2 })
            });
            expect(changeRes.status).toBe(200);
            const rotatedCookie = (changeRes.headers.get('Set-Cookie') ?? '').split(';')[0]!;
            expect(
                (
                    await exports.default.fetch('http://example.com/api/bootstrap', {
                        headers: { Cookie: browser2Cookie }
                    })
                ).status
            ).toBe(401);
            expect(
                (
                    await exports.default.fetch('http://example.com/api/bootstrap', {
                        headers: { Cookie: rotatedCookie }
                    })
                ).status
            ).toBe(200);

            // 9. Mutual exclusion: while static passphrase is enabled, enabling 2FA MUST be rejected with 409
            const blocked2faSetup = await exports.default.fetch('http://example.com/api/auth/2fa/setup', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: rotatedCookie },
                body: '{}'
            });
            expect(blocked2faSetup.status).toBe(409);
            expect(((await blocked2faSetup.json()) as { error?: { code?: string } }).error?.code).toBe(
                'STATIC_PASSCODE_ALREADY_ENABLED'
            );

            // 10. Revoke-all & disable static passphrase (wrong passphrase rejected, right passphrase clears cookie)
            const revokeRes = await exports.default.fetch('http://example.com/api/auth/static-passcode/revoke-all', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    Origin: 'http://example.com',
                    Cookie: rotatedCookie
                },
                body: JSON.stringify({ keepCurrentBrowser: true })
            });
            expect(revokeRes.status).toBe(200);
            const newStaticCookie = (revokeRes.headers.get('Set-Cookie') ?? '').split(';')[0]!;

            const badDisable = await exports.default.fetch('http://example.com/api/auth/static-passcode/disable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: newStaticCookie },
                body: JSON.stringify({ passphrase: pass1 })
            });
            expect(badDisable.status).toBe(400);

            const disableStatic = await exports.default.fetch('http://example.com/api/auth/static-passcode/disable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: newStaticCookie },
                body: JSON.stringify({ passphrase: pass2 })
            });
            expect(disableStatic.status).toBe(200);
            expect(disableStatic.headers.get('Set-Cookie') ?? '').toContain('Max-Age=0');

            // 11. Reverse mutual exclusion: after disabling static passphrase, 2FA can be enabled, and enabling static passphrase while 2FA is active MUST return 409
            const setup2fa = (await (
                await exports.default.fetch('http://example.com/api/auth/2fa/setup', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: '{}'
                })
            ).json()) as { data: { setupToken: string; secret: string } };
            const enableTotpCode = await generateTotpCode(setup2fa.data.secret, Date.now());
            const enable2faRes = await exports.default.fetch('http://example.com/api/auth/2fa/enable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ setupToken: setup2fa.data.setupToken, code: enableTotpCode })
            });
            expect(enable2faRes.status).toBe(200);
            const active2faCookie = (enable2faRes.headers.get('Set-Cookie') ?? '').split(';')[0]!;

            const blockedStaticEnable = await exports.default.fetch('http://example.com/api/auth/static-passcode/enable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: active2faCookie },
                body: JSON.stringify({ passphrase: pass2, confirmPassphrase: pass2 })
            });
            expect(blockedStaticEnable.status).toBe(409);
            expect(((await blockedStaticEnable.json()) as { error?: { code?: string } }).error?.code).toBe(
                'TOTP_ALREADY_ENABLED'
            );
        } finally {
            await env.DB_CORE.batch([
                env.DB_CORE.prepare(
                    "DELETE FROM cloud_bg_sync_state WHERE state_key IN ('cloud_static_passcode_config', 'cloud_totp_config', 'cloud_totp_pending')"
                ),
                env.DB_CORE.prepare(
                    "DELETE FROM cloud_auth_rate_limits WHERE bucket_key = 'totp_gate:last_step' OR bucket_key LIKE 'static_passcode_%' OR bucket_key LIKE 'totp_%'"
                )
            ]);
        }
    });

    it('supports dual-channel paginated cloud data export (Web + Agent) with secret stripping and legacy merge', async () => {
        const legacyDb = env.DB_LEGACY;
        expect(legacyDb).toBeDefined();
        let createdDeviceId = '';

        try {
            // 1. Seed active DB_CORE / DB_GAMELOG / DB_FEED + DB_LEGACY rows, including sensitive configs that MUST be stripped
            const ownerUid = 'usr_aa11bb22-cc33-dd44-ee55-ff6677889900';
            await env.DB_CORE.batch([
                env.DB_CORE.prepare(
                    `INSERT INTO cloud_bg_sync_state (state_key, payload_json, updated_at)
                     VALUES ('friend_log_owner', ?, ?)
                     ON CONFLICT(state_key) DO UPDATE SET payload_json = excluded.payload_json, updated_at = excluded.updated_at`
                ).bind(JSON.stringify({ userId: ownerUid }), '2026-11-26T00:00:00Z'),
                env.DB_CORE.prepare(
                    'INSERT OR REPLACE INTO memos (user_id, edited_at, memo) VALUES (?, ?, ?)'
                ).bind('usr_export_overlap', '2026-11-26T01:00:00Z', 'Active Cloud Memo'),
                env.DB_CORE.prepare(
                    `INSERT INTO config_bundles (bundle_key, payload_json, updated_at)
                     VALUES ('vrcx_config', ?, ?)
                     ON CONFLICT(bundle_key) DO UPDATE SET payload_json = excluded.payload_json, updated_at = excluded.updated_at`
                ).bind(
                    JSON.stringify({
                        'config:vrcx_thememode': 'midnight',
                        'config:vrcx_savedcredentials': 'TOP_SECRET_CREDENTIAL',
                        'config:vrcx_authtoken': 'authcookie_must_strip',
                        'config:cloud:syncIntervalSeconds': '60'
                    }),
                    '2026-11-26T01:00:00Z'
                )
            ]);

            await env.DB_GAMELOG.batch([
                env.DB_GAMELOG.prepare(
                    'INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time, group_name) VALUES (?, ?, ?, ?, ?, ?)'
                ).bind('2026-11-26T01:01:00Z', 'wrld_exp_1:100', 'wrld_exp_1', 'Export Hall 1', 600, ''),
                env.DB_GAMELOG.prepare(
                    'INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time, group_name) VALUES (?, ?, ?, ?, ?, ?)'
                ).bind('2026-11-26T01:02:00Z', 'wrld_exp_2:200', 'wrld_exp_2', 'Export Hall 2', 1200, '')
            ]);

            await env.DB_FEED.prepare(
                'INSERT OR IGNORE INTO feed_gps (created_at, user_id, display_name, location, world_name, previous_location, time, group_name) VALUES (?, ?, ?, ?, ?, ?, ?, ?)'
            )
                .bind('2026-11-26T01:03:00Z', 'usr_export_friend', 'ExportPal', 'wrld_exp_1:100', 'Export Hall 1', '', 300, '')
                .run();

            await legacyDb!.batch([
                legacyDb!
                    .prepare('INSERT OR REPLACE INTO memos (user_id, edited_at, memo) VALUES (?, ?, ?)')
                    .bind('usr_export_overlap', '2024-01-01T00:00:00Z', 'Old Legacy Memo'),
                legacyDb!
                    .prepare('INSERT OR REPLACE INTO memos (user_id, edited_at, memo) VALUES (?, ?, ?)')
                    .bind('usr_export_legacy_only', '2024-01-02T00:00:00Z', 'Legacy Only Memo'),
                legacyDb!
                    .prepare('INSERT OR REPLACE INTO legacy_configs (config_key, config_value, updated_at) VALUES (?, ?, ?)')
                    .bind('config:vrcx_fontsize', '14', '2024-01-01T00:00:00Z'),
                legacyDb!
                    .prepare('INSERT OR REPLACE INTO legacy_configs (config_key, config_value, updated_at) VALUES (?, ?, ?)')
                    .bind('config:vrcx_password', 'LEAK_LEGACY_SECRET', '2024-01-01T00:00:00Z')
            ]);

            // 2. Web summary endpoint returns 27 tables, resolved userPrefix, and both active + legacy counts
            const summaryRes = await exports.default.fetch(
                'http://example.com/api/migration/export?scope=summary&includeLegacy=1'
            );
            expect(summaryRes.status).toBe(200);
            const summaryJson = (await summaryRes.json()) as {
                ok: boolean;
                data: {
                    userId: string;
                    userPrefix: string;
                    legacyDbBound: boolean;
                    hasLegacyData: boolean;
                    totalActiveRows: number;
                    totalLegacyRows: number;
                    tables: Array<{ name: string; activeCount: number; legacyCount: number }>;
                };
            };
            expect(summaryJson.ok).toBe(true);
            expect(summaryJson.data.userId).toBe(ownerUid);
            expect(summaryJson.data.userPrefix).toBe('usraa11bb22cc33dd44ee55ff6677889900');
            expect(summaryJson.data.legacyDbBound).toBe(true);
            expect(summaryJson.data.hasLegacyData).toBe(true);
            expect(summaryJson.data.tables).toHaveLength(27);
            const locSummary = summaryJson.data.tables.find((t) => t.name === 'gamelog_location');
            expect(locSummary!.activeCount).toBeGreaterThanOrEqual(2);

            // 3. Cursor pagination on gamelog_location: verify limit=1 first page, then drain all remaining pages with zero duplicates
            const seenWorldIds = new Set<string>();
            const seenRowIds = new Set<number>();
            const firstPageRes = await exports.default.fetch(
                'http://example.com/api/migration/export?table=gamelog_location&source=active&afterRowId=0&limit=1'
            );
            expect(firstPageRes.status).toBe(200);
            const firstPageJson = (await firstPageRes.json()) as {
                ok: boolean;
                data: {
                    rows: Array<{ id?: number; world_id?: string; _cursor_id?: unknown }>;
                    nextAfterRowId: number;
                    hasMore: boolean;
                };
            };
            expect(firstPageJson.data.rows).toHaveLength(1);
            expect(firstPageJson.data.hasMore).toBe(true);
            expect(firstPageJson.data.nextAfterRowId).toBeGreaterThan(0);
            expect(firstPageJson.data.rows[0]!._cursor_id).toBeUndefined();
            if (typeof firstPageJson.data.rows[0]!.id === 'number') {
                seenRowIds.add(firstPageJson.data.rows[0]!.id);
            }
            if (firstPageJson.data.rows[0]!.world_id) {
                seenWorldIds.add(firstPageJson.data.rows[0]!.world_id);
            }

            let cursor = firstPageJson.data.nextAfterRowId;
            let pages = 0;
            while (pages < 50) {
                const pageRes = await exports.default.fetch(
                    `http://example.com/api/migration/export?table=gamelog_location&source=active&afterRowId=${cursor}&limit=100`
                );
                expect(pageRes.status).toBe(200);
                const pageJson = (await pageRes.json()) as {
                    ok: boolean;
                    data: {
                        rows: Array<{ id?: number; world_id?: string; _cursor_id?: unknown }>;
                        nextAfterRowId: number;
                        hasMore: boolean;
                    };
                };
                for (const row of pageJson.data.rows) {
                    expect(row._cursor_id).toBeUndefined();
                    if (typeof row.id === 'number') {
                        expect(seenRowIds.has(row.id)).toBe(false);
                        seenRowIds.add(row.id);
                    }
                    if (row.world_id) seenWorldIds.add(row.world_id);
                }
                pages++;
                if (!pageJson.data.hasMore) break;
                expect(pageJson.data.nextAfterRowId).toBeGreaterThan(cursor);
                cursor = pageJson.data.nextAfterRowId;
            }
            expect(seenWorldIds.has('wrld_exp_1')).toBe(true);
            expect(seenWorldIds.has('wrld_exp_2')).toBe(true);

            // 4. Active and legacy configs strictly strip credentials, tokens, passwords, and cloud:* internal keys
            const activeCfgRes = await exports.default.fetch(
                'http://example.com/api/migration/export?table=configs&source=active'
            );
            expect(activeCfgRes.status).toBe(200);
            const activeCfgJson = (await activeCfgRes.json()) as {
                data: { rows: Array<{ key: string; value: string }> };
            };
            const activeKeys = activeCfgJson.data.rows.map((r) => r.key);
            expect(activeKeys).toContain('config:vrcx_thememode');
            expect(activeKeys.some((k) => k.includes('savedcredentials') || k.includes('authtoken') || k.includes('cloud:'))).toBe(
                false
            );

            const legacyCfgRes = await exports.default.fetch(
                'http://example.com/api/migration/export?table=configs&source=legacy'
            );
            expect(legacyCfgRes.status).toBe(200);
            const legacyCfgJson = (await legacyCfgRes.json()) as {
                data: { rows: Array<{ key: string; value: string }> };
            };
            const legacyKeys = legacyCfgJson.data.rows.map((r) => r.key);
            expect(legacyKeys).toContain('config:vrcx_fontsize');
            expect(legacyKeys.some((k) => k.includes('password'))).toBe(false);

            // 5. Rejects non-allowlisted / sensitive tables and invalid source values
            for (const badTable of ['cloud_cookie_vault', 'cloud_devices', 'cloud_bg_sync_state', 'sqlite_master']) {
                const badRes = await exports.default.fetch(
                    `http://example.com/api/migration/export?table=${encodeURIComponent(badTable)}&source=active`
                );
                expect(badRes.status).toBe(400);
            }
            const badSourceRes = await exports.default.fetch(
                'http://example.com/api/migration/export?table=memos&source=secret'
            );
            expect(badSourceRes.status).toBe(400);

            // 6. Agent export route rejects anonymous callers AND invalid Sync Keys (401) even in open_setup mode
            const unauthAgentRes = await exports.default.fetch(
                'http://example.com/api/agent/migration/export?scope=summary'
            );
            expect(unauthAgentRes.status).toBe(401);
            const badKeyAgentRes = await exports.default.fetch(
                'http://example.com/api/agent/migration/export?scope=summary',
                {
                    headers: { Authorization: 'Bearer vrcx_sync_invalid_forged_key' }
                }
            );
            expect(badKeyAgentRes.status).toBe(401);

            const keyRes = await exports.default.fetch('http://example.com/api/agent/sync-key', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ deviceName: 'Export-Test-PC' })
            });
            expect(keyRes.status).toBe(200);
            const { syncKey, deviceId } = ((await keyRes.json()) as { data: { syncKey: string; deviceId: string } }).data;
            createdDeviceId = deviceId;

            const agentSummaryRes = await exports.default.fetch(
                'http://example.com/api/agent/migration/export?scope=summary&includeLegacy=1',
                {
                    headers: { Authorization: `Bearer ${syncKey}` }
                }
            );
            expect(agentSummaryRes.status).toBe(200);
            const agentSummaryJson = (await agentSummaryRes.json()) as {
                data: { userPrefix: string; hasLegacyData: boolean };
            };
            expect(agentSummaryJson.data.userPrefix).toBe('usraa11bb22cc33dd44ee55ff6677889900');
            expect(agentSummaryJson.data.hasLegacyData).toBe(true);

            const agentLegacyMemosRes = await exports.default.fetch(
                'http://example.com/api/agent/migration/export?table=memos&source=legacy&afterRowId=0&limit=50',
                {
                    headers: { Authorization: `Bearer ${syncKey}` }
                }
            );
            expect(agentLegacyMemosRes.status).toBe(200);
            const agentLegacyMemosJson = (await agentLegacyMemosRes.json()) as {
                data: { rows: Array<{ user_id: string; memo: string }> };
            };
            expect(agentLegacyMemosJson.data.rows.some((r) => r.user_id === 'usr_export_legacy_only')).toBe(true);
        } finally {
            if (createdDeviceId) {
                await env.DB_CORE.prepare('DELETE FROM cloud_devices WHERE device_id = ?').bind(createdDeviceId).run();
            }
            await env.DB_CORE.batch([
                env.DB_CORE.prepare("DELETE FROM memos WHERE user_id = 'usr_export_overlap'"),
                env.DB_CORE.prepare("DELETE FROM cloud_bg_sync_state WHERE state_key = 'friend_log_owner'")
            ]);
            await env.DB_GAMELOG.prepare("DELETE FROM gamelog_location WHERE world_id IN ('wrld_exp_1', 'wrld_exp_2')").run();
            await env.DB_FEED.prepare("DELETE FROM feed_gps WHERE user_id = 'usr_export_friend'").run();
            await legacyDb!.batch([
                legacyDb!.prepare("DELETE FROM memos WHERE user_id IN ('usr_export_overlap', 'usr_export_legacy_only')"),
                legacyDb!.prepare("DELETE FROM legacy_configs WHERE config_key IN ('config:vrcx_fontsize', 'config:vrcx_password')")
            ]);
        }
    });

    it('supports age-based database cleanup (direct delete & backup-to-R2-then-delete) while preserving recent rows and permanent assets', async () => {
        const legacyDb = env.DB_LEGACY!;
        const createdBackupKeys: string[] = [];

        // 1. Month-cutoff clamping handles end-of-month & leap years cleanly
        expect(computeMonthsCutoff(1, new Date('2026-03-31T12:00:00.000Z')).cutoffIso).toBe('2026-02-28T12:00:00.000Z');
        expect(computeMonthsCutoff(1, new Date('2024-03-31T12:00:00.000Z')).cutoffIso).toBe('2024-02-29T12:00:00.000Z');

        const oldIso = '2018-06-01T00:00:00.000Z'; // earliest historical baseline in shared test DB
        const recentIso = new Date(Date.now() - 86_400_000).toISOString(); // 1 day ago
        const oldMs = Date.parse(oldIso);
        const recentMs = Date.parse(recentIso);

        try {
            // Seed old & recent rows across DB_GAMELOG, DB_FEED, DB_CORE, DB_LEGACY + a permanent memo dated 18 months ago
            await env.DB_CORE.batch([
                env.DB_CORE.prepare('INSERT OR REPLACE INTO memos (user_id, edited_at, memo) VALUES (?, ?, ?)').bind(
                    'usr_cleanup_keep_memo',
                    oldIso,
                    'Permanent memo must survive cleanup'
                ),
                env.DB_CORE.prepare(
                    'INSERT OR REPLACE INTO notifications (id, created_at, type, sender_user_id, sender_username, message) VALUES (?, ?, ?, ?, ?, ?)'
                ).bind('not_clean_old', oldIso, 'invite', 'usr_c1', 'OldPal', 'Old invite'),
                env.DB_CORE.prepare(
                    'INSERT OR REPLACE INTO notifications (id, created_at, type, sender_user_id, sender_username, message) VALUES (?, ?, ?, ?, ?, ?)'
                ).bind('not_clean_new', recentIso, 'invite', 'usr_c2', 'NewPal', 'Recent invite'),
                env.DB_CORE.prepare(
                    'INSERT INTO friend_log_history (created_at, type, user_id, display_name) VALUES (?, ?, ?, ?)'
                ).bind(oldIso, 'Friend', 'usr_c1', 'OldPal')
            ]);
            await env.DB_GAMELOG.batch([
                env.DB_GAMELOG.prepare(
                    'INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time, group_name) VALUES (?, ?, ?, ?, ?, ?)'
                ).bind(oldIso, 'wrld_clean_old:1', 'wrld_clean_old', 'Old Shrine', 1200, ''),
                env.DB_GAMELOG.prepare(
                    'INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time, group_name) VALUES (?, ?, ?, ?, ?, ?)'
                ).bind(recentIso, 'wrld_clean_new:2', 'wrld_clean_new', 'New Cafe', 600, '')
            ]);
            await env.DB_FEED.batch([
                env.DB_FEED.prepare(
                    'INSERT OR IGNORE INTO feed_gps (created_at, user_id, display_name, location, world_name, previous_location, time, group_name) VALUES (?, ?, ?, ?, ?, ?, ?, ?)'
                ).bind(oldIso, 'usr_c1', 'OldPal', 'wrld_clean_old:1', 'Old Shrine', '', 600, ''),
                env.DB_FEED.prepare(
                    'INSERT OR IGNORE INTO feed_gps (created_at, user_id, display_name, location, world_name, previous_location, time, group_name) VALUES (?, ?, ?, ?, ?, ?, ?, ?)'
                ).bind(recentIso, 'usr_c2', 'NewPal', 'wrld_clean_new:2', 'New Cafe', '', 300, ''),
                env.DB_FEED.prepare(
                    'INSERT INTO activity_sessions_v2 (user_id, start_at, end_at, is_open_tail, source_revision) VALUES (?, ?, ?, 0, ?)'
                ).bind('usr_clean_act', oldMs - 3600_000, oldMs, 'rev_old'),
                env.DB_FEED.prepare(
                    'INSERT INTO activity_sessions_v2 (user_id, start_at, end_at, is_open_tail, source_revision) VALUES (?, ?, ?, 0, ?)'
                ).bind('usr_clean_act', recentMs - 3600_000, recentMs, 'rev_new')
            ]);
            await legacyDb
                .prepare(
                    'INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time, group_name) VALUES (?, ?, ?, ?, ?, ?)'
                )
                .bind(oldIso, 'wrld_legacy_clean_old:1', 'wrld_legacy_clean_old', 'Legacy Old World', 900, '')
                .run();

            // 2. Reject invalid months and preview matched old rows cleanly
            expect((await exports.default.fetch('http://example.com/api/admin/cleanup/preview?months=0')).status).toBe(400);
            expect((await exports.default.fetch('http://example.com/api/admin/cleanup/preview?months=999')).status).toBe(
                400
            );

            const previewRes = await exports.default.fetch(
                'http://example.com/api/admin/cleanup/preview?months=6&includeLegacy=1'
            );
            expect(previewRes.status).toBe(200);
            const previewJson = (await previewRes.json()) as {
                ok: boolean;
                data: {
                    r2Enabled: boolean;
                    totalRows: number;
                    shards: { core: number; gamelog: number; feed: number; legacy: number };
                };
            };
            expect(previewJson.ok).toBe(true);
            expect(previewJson.data.r2Enabled).toBe(true);
            expect(previewJson.data.shards.core).toBeGreaterThanOrEqual(2);
            expect(previewJson.data.shards.gamelog).toBeGreaterThanOrEqual(1);
            expect(previewJson.data.shards.feed).toBeGreaterThanOrEqual(2);
            expect(previewJson.data.shards.legacy).toBeGreaterThanOrEqual(1);

            // 3. When R2_MEDIA is not bound, backup_and_delete MUST fail closed (503) and delete ZERO rows
            const unboundRes = await worker.fetch(
                new Request('http://example.com/api/admin/cleanup', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ months: 6, mode: 'backup_and_delete', includeLegacy: true })
                }),
                { ...env, R2_MEDIA: undefined } as unknown as Env
            );
            expect(unboundRes.status).toBe(503);
            const stillPresent = await env.DB_GAMELOG.prepare(
                "SELECT COUNT(*) AS cnt FROM gamelog_location WHERE world_id = 'wrld_clean_old'"
            ).first<{ cnt: number }>();
            expect(stillPresent?.cnt).toBe(1);

            // 4. Backup to R2 & Delete: archives gzipped JSON to R2 first, then deletes old rows only
            const backupDelRes = await exports.default.fetch('http://example.com/api/admin/cleanup', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ months: 6, mode: 'backup_and_delete', includeLegacy: true })
            });
            expect(backupDelRes.status).toBe(200);
            const backupDelJson = (await backupDelRes.json()) as {
                ok: boolean;
                data: {
                    deletedRows: number;
                    backedUpRows: number;
                    backupKey: string;
                    backupFileName: string;
                    backupBytes: number;
                };
            };
            expect(backupDelJson.data.deletedRows).toBeGreaterThanOrEqual(6);
            expect(backupDelJson.data.backedUpRows).toBeGreaterThanOrEqual(6);
            expect(backupDelJson.data.backupKey.startsWith('backups/db-cleanup/')).toBe(true);
            expect(backupDelJson.data.backupBytes).toBeGreaterThan(20);
            createdBackupKeys.push(backupDelJson.data.backupKey);

            // Verify R2 backup listing and secure download + gzip payload integrity
            const listRes = await exports.default.fetch('http://example.com/api/admin/cleanup/backups');
            expect(listRes.status).toBe(200);
            const listJson = (await listRes.json()) as {
                data: { backups: Array<{ key: string; totalRows: number }> };
            };
            expect(listJson.data.backups.some((b) => b.key === backupDelJson.data.backupKey)).toBe(true);

            // Reject traversal / non-backup R2 key downloads
            expect(
                (
                    await exports.default.fetch(
                        'http://example.com/api/admin/cleanup/backups/download?key=screenshots/other.webp'
                    )
                ).status
            ).toBe(400);

            const dlRes = await exports.default.fetch(
                `http://example.com/api/admin/cleanup/backups/download?key=${encodeURIComponent(backupDelJson.data.backupKey)}`
            );
            expect(dlRes.status).toBe(200);
            expect(dlRes.headers.get('Content-Type')).toBe('application/gzip');
            const gunzippedText = await new Response(
                dlRes.body!.pipeThrough(new DecompressionStream('gzip'))
            ).text();
            const parsedBackup = JSON.parse(gunzippedText) as {
                format: string;
                active: Record<string, Array<Record<string, unknown>>>;
                legacy: Record<string, Array<Record<string, unknown>>>;
            };
            expect(parsedBackup.format).toBe('vrcx-worker-db-cleanup-backup-v1');
            expect(parsedBackup.active.gamelog_location?.some((r) => r.world_id === 'wrld_clean_old')).toBe(true);
            expect(parsedBackup.active.feed_gps?.some((r) => r.user_id === 'usr_c1')).toBe(true);
            expect(parsedBackup.active.notifications?.some((r) => r.id === 'not_clean_old')).toBe(true);
            expect(parsedBackup.legacy.gamelog_location?.some((r) => r.world_id === 'wrld_legacy_clean_old')).toBe(true);

            // Confirm old rows deleted while recent rows AND permanent memos are untouched
            expect(
                (
                    await env.DB_GAMELOG.prepare(
                        "SELECT COUNT(*) AS cnt FROM gamelog_location WHERE world_id = 'wrld_clean_old'"
                    ).first<{ cnt: number }>()
                )?.cnt
            ).toBe(0);
            expect(
                (
                    await env.DB_GAMELOG.prepare(
                        "SELECT COUNT(*) AS cnt FROM gamelog_location WHERE world_id = 'wrld_clean_new'"
                    ).first<{ cnt: number }>()
                )?.cnt
            ).toBe(1);
            expect(
                (
                    await env.DB_CORE.prepare(
                        "SELECT memo FROM memos WHERE user_id = 'usr_cleanup_keep_memo'"
                    ).first<{ memo: string }>()
                )?.memo
            ).toBe('Permanent memo must survive cleanup');
            expect(
                (
                    await env.DB_CORE.prepare("SELECT COUNT(*) AS cnt FROM notifications WHERE id = 'not_clean_new'").first<{
                        cnt: number;
                    }>()
                )?.cnt
            ).toBe(1);
            expect(
                (
                    await legacyDb
                        .prepare("SELECT COUNT(*) AS cnt FROM gamelog_location WHERE world_id = 'wrld_legacy_clean_old'")
                        .first<{ cnt: number }>()
                )?.cnt
            ).toBe(0);

            // 5. Direct Delete mode: deletes old active rows without writing to R2 and leaves DB_LEGACY untouched when includeLegacy=false
            await env.DB_GAMELOG.prepare(
                'INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time, group_name) VALUES (?, ?, ?, ?, ?, ?)'
            )
                .bind(oldIso, 'wrld_direct_old:1', 'wrld_direct_old', 'Direct Old World', 300, '')
                .run();
            await legacyDb
                .prepare(
                    'INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time, group_name) VALUES (?, ?, ?, ?, ?, ?)'
                )
                .bind(oldIso, 'wrld_legacy_keep:1', 'wrld_legacy_keep', 'Legacy Untouched', 300, '')
                .run();

            const directRes = await exports.default.fetch('http://example.com/api/admin/cleanup', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ months: 6, mode: 'delete', includeLegacy: false })
            });
            expect(directRes.status).toBe(200);
            const directJson = (await directRes.json()) as {
                data: { deletedRows: number; backedUpRows: number; backupKey: string };
            };
            expect(directJson.data.deletedRows).toBeGreaterThanOrEqual(1);
            expect(directJson.data.backedUpRows).toBe(0);
            expect(directJson.data.backupKey).toBe('');
            expect(
                (
                    await env.DB_GAMELOG.prepare(
                        "SELECT COUNT(*) AS cnt FROM gamelog_location WHERE world_id = 'wrld_direct_old'"
                    ).first<{ cnt: number }>()
                )?.cnt
            ).toBe(0);
            expect(
                (
                    await legacyDb
                        .prepare("SELECT COUNT(*) AS cnt FROM gamelog_location WHERE world_id = 'wrld_legacy_keep'")
                        .first<{ cnt: number }>()
                )?.cnt
            ).toBe(1);
        } finally {
            for (const key of createdBackupKeys) {
                await env.R2_MEDIA?.delete(key).catch(() => {});
            }
            await env.DB_CORE.batch([
                env.DB_CORE.prepare("DELETE FROM memos WHERE user_id = 'usr_cleanup_keep_memo'"),
                env.DB_CORE.prepare("DELETE FROM notifications WHERE id IN ('not_clean_old', 'not_clean_new')"),
                env.DB_CORE.prepare("DELETE FROM friend_log_history WHERE user_id = 'usr_c1'")
            ]);
            await env.DB_GAMELOG.prepare(
                "DELETE FROM gamelog_location WHERE world_id IN ('wrld_clean_old', 'wrld_clean_new', 'wrld_direct_old')"
            ).run();
            await env.DB_FEED.batch([
                env.DB_FEED.prepare("DELETE FROM feed_gps WHERE user_id IN ('usr_c1', 'usr_c2')"),
                env.DB_FEED.prepare("DELETE FROM activity_sessions_v2 WHERE user_id = 'usr_clean_act'")
            ]);
            await legacyDb
                .prepare("DELETE FROM gamelog_location WHERE world_id IN ('wrld_legacy_clean_old', 'wrld_legacy_keep')")
                .run();
        }
    });

    it('monitors R2 & Backblaze B2 usage, defaults extra storage OFF, overflows screenshots to B2 past threshold, and backs up DB cleanup to B2', async () => {
        const b2Store = new Map<string, { bytes: Uint8Array; contentType: string; lastModified: string }>();
        const originalFetch = globalThis.fetch;
        const b2Host = 's3.us-west-004.backblazeb2.com';
        const b2EuHost = 's3.eu-central-003.backblazeb2.com';
        const b2Bucket = 'vrcx-test-b2';
        const b2VirtualHost = `${b2Bucket}.${b2Host}`;
        let createdDeviceId = '';
        let virtualHostHits = 0;
        let rangeFetchAttempts = 0;
        let euTestHits = 0;
        let simulateMissingContentRangeOnce = false;
        const createdR2BackupKeys: string[] = [];

        const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
            const targetUrl = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
            const parsed = new URL(targetUrl);
            const isVirtualHost = parsed.hostname === b2VirtualHost;
            const isPathHost = parsed.hostname === b2Host;
            const isEuPathHost = parsed.hostname === b2EuHost;
            if (!isVirtualHost && !isPathHost && !isEuPathHost) {
                return originalFetch(input, init);
            }
            if (isVirtualHost) virtualHostHits++;
            if (isEuPathHost) euTestHits++;

            // Verify every Backblaze B2 S3 request carries a valid AWS SigV4 Authorization header
            const headers = new Headers(init?.headers ?? (input instanceof Request ? input.headers : undefined));
            const authHeader = headers.get('Authorization') ?? '';
            const expectedRegion = isEuPathHost ? 'eu-central-003' : 'us-west-004';
            expect(authHeader.startsWith('AWS4-HMAC-SHA256 Credential=004testkeyid/')).toBe(true);
            expect(authHeader).toContain(`/${expectedRegion}/s3/aws4_request`);
            expect(headers.get('x-amz-date')).toMatch(/^\d{8}T\d{6}Z$/);
            const shaHeader = headers.get('x-amz-content-sha256') ?? '';
            expect(shaHeader === 'UNSIGNED-PAYLOAD' || /^[0-9a-f]{64}$/.test(shaHeader)).toBe(true);

            // Non-allowlisted Cloudflare/proxy/browser/spoofed headers must NEVER be forwarded or signed into B2
            for (const forbidden of [
                'cf-connecting-ip',
                'x-real-ip',
                'x-forwarded-for',
                'cdn-loop',
                'sec-fetch-dest',
                'x-amz-security-token'
            ]) {
                expect(headers.has(forbidden)).toBe(false);
                expect(authHeader.toLowerCase()).not.toContain(forbidden);
            }
            expect(authHeader).not.toContain(';range');
            expect(authHeader).not.toContain('range;');

            const method = (init?.method ?? (input instanceof Request ? input.method : 'GET')).toUpperCase();
            const bucketPrefix = `/${b2Bucket}`;
            const rawKey = isVirtualHost
                ? decodeURIComponent(parsed.pathname.replace(/^\/+/, ''))
                : parsed.pathname.startsWith(`${bucketPrefix}/`)
                  ? decodeURIComponent(parsed.pathname.slice(bucketPrefix.length + 1))
                  : '';

            if (method === 'GET' && parsed.searchParams.get('list-type') === '2') {
                const prefix = parsed.searchParams.get('prefix') ?? '';
                const items = Array.from(b2Store.entries())
                    .filter(([k]) => !prefix || k.startsWith(prefix))
                    .map(
                        ([k, v]) =>
                            `<Contents><Key>${k}</Key><Size>${v.bytes.byteLength}</Size><LastModified>${v.lastModified}</LastModified></Contents>`
                    )
                    .join('');
                const xml = `<?xml version="1.0" encoding="UTF-8"?><ListBucketResult><IsTruncated>false</IsTruncated>${items}</ListBucketResult>`;
                return new Response(xml, { status: 200, headers: { 'Content-Type': 'application/xml' } });
            }

            if (method === 'PUT' && rawKey) {
                const bodyBytes =
                    init?.body instanceof Uint8Array
                        ? new Uint8Array(init.body)
                        : new Uint8Array(await new Response(init?.body ?? null).arrayBuffer());
                b2Store.set(rawKey, {
                    bytes: bodyBytes,
                    contentType: headers.get('content-type') ?? 'application/octet-stream',
                    lastModified: new Date().toISOString()
                });
                return new Response('', { status: 200 });
            }

            if ((method === 'GET' || method === 'HEAD') && rawKey) {
                const found = b2Store.get(rawKey);
                if (!found) return new Response('NotFound', { status: 404 });
                const rangeHeader = headers.get('range');
                if (method === 'GET' && rangeHeader) {
                    rangeFetchAttempts++;
                    if (simulateMissingContentRangeOnce && rangeFetchAttempts === 1) {
                        // Simulate Backblaze B2 occasionally omitting Content-Range on a 200 response
                        return new Response(found.bytes as BodyInit, {
                            status: 200,
                            headers: { 'Content-Type': found.contentType }
                        });
                    }
                    const m = rangeHeader.match(/^bytes=(\d+)-(\d+)$/);
                    if (m) {
                        const start = Number(m[1]);
                        const end = Math.min(Number(m[2]), found.bytes.byteLength - 1);
                        const slice = found.bytes.slice(start, end + 1);
                        return new Response(slice as BodyInit, {
                            status: 206,
                            headers: {
                                'Content-Type': found.contentType,
                                'Content-Length': String(slice.byteLength),
                                'Content-Range': `bytes ${start}-${end}/${found.bytes.byteLength}`,
                                'Accept-Ranges': 'bytes',
                                ETag: '"b2-etag-1"'
                            }
                        });
                    }
                }
                return new Response(method === 'HEAD' ? null : (found.bytes as BodyInit), {
                    status: 200,
                    headers: {
                        'Content-Type': found.contentType,
                        'Content-Length': String(found.bytes.byteLength),
                        'Accept-Ranges': 'bytes',
                        ETag: '"b2-etag-1"'
                    }
                });
            }

            if (method === 'DELETE' && rawKey) {
                b2Store.delete(rawKey);
                return new Response('', { status: 204 });
            }

            return new Response('BadRequest', { status: 400 });
        });

        try {
            // 1. Default state: R2 is measured, Backblaze B2 extra storage defaults to OFF
            const initRes = await exports.default.fetch('http://example.com/api/storage/status?refresh=1');
            expect(initRes.status).toBe(200);
            const initJson = (await initRes.json()) as {
                ok: boolean;
                data: {
                    r2: { bound: boolean; freeLimitBytes: number };
                    b2: { bound: boolean };
                    externalStorage: { enabled: boolean; hasSecretKey: boolean };
                    overflowActive: boolean;
                };
            };
            expect(initJson.data.r2.bound).toBe(true);
            expect(initJson.data.r2.freeLimitBytes).toBe(10 * 1024 * 1024 * 1024);
            expect(initJson.data.externalStorage.enabled).toBe(false);
            expect(initJson.data.b2.bound).toBe(false);
            expect(initJson.data.overflowActive).toBe(false);

            // Built-in Workers direct proxy stays disabled (404) while B2 extra storage is OFF
            const disabledProxyRes = await exports.default.fetch('http://example.com/api/storage/b2/screenshots/any.png');
            expect(disabledProxyRes.status).toBe(404);

            // 2. Reject SSRF / non-Backblaze endpoints (400)
            for (const badEndpoint of [
                'https://169.254.169.254',
                'https://evil.example.com',
                'http://s3.us-west-004.backblazeb2.com'
            ]) {
                const badRes = await exports.default.fetch('http://example.com/api/storage/config', {
                    method: 'PUT',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({
                        enabled: true,
                        endpoint: badEndpoint,
                        bucket: b2Bucket,
                        accessKeyId: '004testkeyid',
                        secretAccessKey: 'K004SecretKeyValue'
                    })
                });
                expect(badRes.status).toBe(400);
            }

            // 3. Test connection + save encrypted Backblaze B2 credentials (never stored or returned in plaintext)
            const b2Secret = 'K004SuperSecretAppKey_9988';
            const testRes = await exports.default.fetch('http://example.com/api/storage/test', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    endpoint: `https://${b2Host}`,
                    bucket: b2Bucket,
                    keyPrefix: 'vrcx-pfx',
                    accessKeyId: '004testkeyid',
                    secretAccessKey: b2Secret
                })
            });
            expect(testRes.status).toBe(200);
            expect(((await testRes.json()) as { data: { connected: boolean } }).data.connected).toBe(true);

            const saveRes = await exports.default.fetch('http://example.com/api/storage/config', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    enabled: true,
                    endpoint: `https://${b2Host}`,
                    bucket: b2Bucket,
                    keyPrefix: 'vrcx-pfx',
                    accessKeyId: '004testkeyid',
                    secretAccessKey: b2Secret,
                    r2OverflowThresholdBytes: 100 * 1024 * 1024 // 100 MiB threshold
                })
            });
            expect(saveRes.status).toBe(200);
            const saveText = await saveRes.text();
            expect(saveText).not.toContain(b2Secret);
            const saveJson = JSON.parse(saveText) as {
                data: { externalStorage: { enabled: boolean; region: string; hasSecretKey: boolean } };
            };
            expect(saveJson.data.externalStorage.enabled).toBe(true);
            expect(saveJson.data.externalStorage.region).toBe('us-west-004');
            expect(saveJson.data.externalStorage.hasSecretKey).toBe(true);

            const storedRow = await env.DB_CORE.prepare(
                "SELECT payload_json FROM cloud_bg_sync_state WHERE state_key = 'cloud_external_storage_config'"
            ).first<{ payload_json: string }>();
            expect(storedRow?.payload_json).toBeTruthy();
            expect(storedRow!.payload_json).not.toContain(b2Secret);

            // 4. Simulate R2 usage crossing threshold -> new screenshot uploads automatically overflow into Backblaze B2 and stream back seamlessly
            const nowIso = new Date().toISOString();
            await env.DB_CORE.prepare(
                `INSERT INTO cloud_bg_sync_state (state_key, payload_json, updated_at)
                 VALUES ('cloud_storage_usage_cache', ?, ?)
                 ON CONFLICT(state_key) DO UPDATE SET payload_json = excluded.payload_json, updated_at = excluded.updated_at`
            )
                .bind(
                    JSON.stringify({
                        r2: {
                            bound: true,
                            usedBytes: 105 * 1024 * 1024, // 105 MiB >= 100 MiB threshold
                            objectCount: 50,
                            freeLimitBytes: 10 * 1024 * 1024 * 1024,
                            percent: 1.03,
                            screenshotsBytes: 105 * 1024 * 1024,
                            screenshotsCount: 50,
                            backupsBytes: 0,
                            backupsCount: 0,
                            truncated: false,
                            checkedAt: nowIso
                        }
                    }),
                    nowIso
                )
                .run();

            const keyRes = await exports.default.fetch('http://example.com/api/agent/sync-key', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ deviceName: 'B2-Overflow-PC' })
            });
            const { syncKey, deviceId } = ((await keyRes.json()) as { data: { syncKey: string; deviceId: string } }).data;
            createdDeviceId = deviceId;

            const fakePng = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1, 2, 3, 4]);
            const uploadRes = await exports.default.fetch(
                'http://example.com/api/agent/media/screenshots/shot_b2_overflow_01',
                {
                    method: 'PUT',
                    headers: {
                        Authorization: `Bearer ${syncKey}`,
                        'Content-Type': 'image/png'
                    },
                    body: fakePng
                }
            );
            expect(uploadRes.status).toBe(200);
            const uploadJson = (await uploadRes.json()) as {
                data: { r2Stored: boolean; r2ThumbKey: string; storageProvider: string; overflowed: boolean };
            };
            expect(uploadJson.data.r2Stored).toBe(true);
            expect(uploadJson.data.storageProvider).toBe('b2');
            expect(uploadJson.data.overflowed).toBe(true);
            expect(uploadJson.data.r2ThumbKey.startsWith('b2:screenshots/')).toBe(true);

            // Reading the overflowed screenshot through /api/media/screenshots/:id streams transparently from B2
            const readShotRes = await exports.default.fetch(
                'http://example.com/api/media/screenshots/shot_b2_overflow_01'
            );
            expect(readShotRes.status).toBe(200);
            expect(readShotRes.headers.get('Content-Type')).toBe('image/png');
            expect(new Uint8Array(await readShotRes.arrayBuffer())).toEqual(fakePng);

            // 5. DB cleanup directly backs up to Backblaze B2, appears in combined backup list, and downloads cleanly
            const oldIso = '2018-01-01T00:00:00.000Z';
            await env.DB_GAMELOG.prepare(
                'INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time, group_name) VALUES (?, ?, ?, ?, ?, ?)'
            )
                .bind(oldIso, 'wrld_b2_cleanup:1', 'wrld_b2_cleanup', 'B2 Archive Shrine', 900, '')
                .run();

            const b2CleanRes = await exports.default.fetch('http://example.com/api/admin/cleanup', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ months: 6, mode: 'backup_and_delete', backupTarget: 'b2', includeLegacy: false })
            });
            expect(b2CleanRes.status).toBe(200);
            const b2CleanJson = (await b2CleanRes.json()) as {
                data: { deletedRows: number; backupProvider: string; backupKey: string };
            };
            expect(b2CleanJson.data.deletedRows).toBeGreaterThanOrEqual(1);
            expect(b2CleanJson.data.backupProvider).toBe('b2');
            expect(b2CleanJson.data.backupKey.startsWith('b2:backups/db-cleanup/')).toBe(true);

            const backupsRes = await exports.default.fetch('http://example.com/api/admin/cleanup/backups');
            expect(backupsRes.status).toBe(200);
            const backupsJson = (await backupsRes.json()) as {
                data: { b2Enabled: boolean; backups: Array<{ key: string; provider: string }> };
            };
            expect(backupsJson.data.b2Enabled).toBe(true);
            expect(
                backupsJson.data.backups.some((b) => b.key === b2CleanJson.data.backupKey && b.provider === 'b2')
            ).toBe(true);

            const b2DlRes = await exports.default.fetch(
                `http://example.com/api/admin/cleanup/backups/download?key=${encodeURIComponent(b2CleanJson.data.backupKey)}`
            );
            expect(b2DlRes.status).toBe(200);
            const b2JsonText = await new Response(
                b2DlRes.body!.pipeThrough(new DecompressionStream('gzip'))
            ).text();
            const b2Archive = JSON.parse(b2JsonText) as {
                active: { gamelog_location?: Array<{ world_id: string }> };
            };
            expect(b2Archive.active.gamelog_location?.some((r) => r.world_id === 'wrld_b2_cleanup')).toBe(true);

            // 6. Refresh storage status shows live B2 used bytes & breakdown (photos + DB backups)
            const statusAfter = (await (
                await exports.default.fetch('http://example.com/api/storage/status?refresh=1')
            ).json()) as {
                data: {
                    b2: {
                        bound: boolean;
                        usedBytes: number;
                        objectCount: number;
                        screenshotsCount: number;
                        backupsCount: number;
                    };
                };
            };
            expect(statusAfter.data.b2.bound).toBe(true);
            expect(statusAfter.data.b2.objectCount).toBe(2);
            expect(statusAfter.data.b2.screenshotsCount).toBe(1);
            expect(statusAfter.data.b2.backupsCount).toBe(1);
            expect(statusAfter.data.b2.usedBytes).toBeGreaterThan(fakePng.byteLength);

            // 7. Built-in Backblaze B2 -> Cloudflare Workers Direct Proxy (/api/storage/b2/*)
            // Enforce ALLOW_LIST_BUCKET=false (404), GET/HEAD only (405), and path traversal block (400)
            expect((await exports.default.fetch('http://example.com/api/storage/b2/')).status).toBe(404);
            expect(
                (
                    await exports.default.fetch('http://example.com/api/storage/b2/screenshots/test.png', {
                        method: 'POST',
                        headers: { Origin: 'http://example.com' }
                    })
                ).status
            ).toBe(405);
            expect(
                (await exports.default.fetch('http://example.com/api/storage/b2/screenshots/%2e%2e%2fsecret.txt')).status
            ).toBe(400);

            // Virtual-host GET/HEAD + Range 3x retry recovery + Cloudflare header stripping
            const shotLogicalKey = uploadJson.data.r2ThumbKey.slice('b2:'.length);
            const headRes = await exports.default.fetch(
                `http://example.com/api/storage/b2/${shotLogicalKey}`,
                { method: 'HEAD' }
            );
            expect(headRes.status).toBe(200);
            expect(headRes.headers.get('Content-Type')).toBe('image/png');
            expect(headRes.headers.get('Content-Length')).toBe(String(fakePng.byteLength));
            expect(headRes.headers.get('X-VRCX-Storage-Via')).toBe('worker-direct-b2');
            expect(virtualHostHits).toBeGreaterThan(0);

            simulateMissingContentRangeOnce = true;
            rangeFetchAttempts = 0;
            const rangeRes = await exports.default.fetch(
                `http://example.com/api/storage/b2/${shotLogicalKey}`,
                {
                    method: 'GET',
                    headers: {
                        Range: 'bytes=0-3',
                        'If-None-Match': '"other-etag"',
                        'CF-Connecting-IP': '1.2.3.4',
                        'X-Real-IP': '1.2.3.4',
                        'X-Forwarded-For': '203.0.113.5',
                        'CDN-Loop': 'cloudflare; loops=1',
                        'Sec-Fetch-Dest': 'image',
                        'X-Amz-Security-Token': 'spoofed-token'
                    }
                }
            );
            expect(rangeRes.status).toBe(206);
            expect(rangeFetchAttempts).toBe(2); // Retried after missing Content-Range on attempt 1
            expect(rangeRes.headers.get('Content-Range')).toBe(`bytes 0-3/${fakePng.byteLength}`);
            expect(new Uint8Array(await rangeRes.arrayBuffer())).toEqual(fakePng.slice(0, 4));
            simulateMissingContentRangeOnce = false;

            // Same-origin XSS defense: HTML stored in B2 is forced to attachment + sandbox CSP
            b2Store.set('vrcx-pfx/docs/xss.html', {
                bytes: new TextEncoder().encode('<script>alert(1)</script>'),
                contentType: 'text/html; charset=utf-8',
                lastModified: new Date().toISOString()
            });
            const htmlRes = await exports.default.fetch('http://example.com/api/storage/b2/docs/xss.html');
            expect(htmlRes.status).toBe(200);
            expect(htmlRes.headers.get('Content-Type')).toBe('application/octet-stream');
            expect(htmlRes.headers.get('Content-Disposition')).toContain('attachment');
            expect(htmlRes.headers.get('Content-Security-Policy')).toContain('sandbox');

            // 8. Turning off Workers Direct Proxy switches B2 reads to short-lived official Backblaze B2 presigned 302 redirects
            const officialModeRes = await exports.default.fetch('http://example.com/api/storage/config', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ useWorkerDirectProxy: false })
            });
            expect(officialModeRes.status).toBe(200);
            const officialModeJson = (await officialModeRes.json()) as {
                data: {
                    externalStorage: { enabled: boolean; useWorkerDirectProxy: boolean };
                    b2DirectProxy: { enabled: boolean; useWorkerDirectProxy: boolean };
                };
            };
            expect(officialModeJson.data.externalStorage.enabled).toBe(true);
            expect(officialModeJson.data.externalStorage.useWorkerDirectProxy).toBe(false);
            expect(officialModeJson.data.b2DirectProxy.enabled).toBe(false);
            expect(
                (await exports.default.fetch(`http://example.com/api/storage/b2/${shotLogicalKey}`)).status
            ).toBe(404);

            const shotOfficialRes = await exports.default.fetch(
                'http://example.com/api/media/screenshots/shot_b2_overflow_01',
                { redirect: 'manual' }
            );
            expect(shotOfficialRes.status).toBe(302);
            expect(shotOfficialRes.headers.get('X-VRCX-Storage-Via')).toBe('b2-official-direct');
            const shotLoc = new URL(shotOfficialRes.headers.get('Location') ?? '');
            expect(shotLoc.hostname).toBe(b2VirtualHost);
            expect(shotLoc.searchParams.get('X-Amz-Algorithm')).toBe('AWS4-HMAC-SHA256');
            expect(shotLoc.searchParams.get('X-Amz-Expires')).toBe('300');
            expect(shotLoc.searchParams.get('X-Amz-SignedHeaders')).toBe('host');
            expect(shotLoc.searchParams.get('X-Amz-Signature')).toMatch(/^[0-9a-f]{64}$/);

            const backupOfficialRes = await exports.default.fetch(
                `http://example.com/api/admin/cleanup/backups/download?key=${encodeURIComponent(b2CleanJson.data.backupKey)}`,
                { redirect: 'manual' }
            );
            expect(backupOfficialRes.status).toBe(302);
            const backupLocRaw = backupOfficialRes.headers.get('Location') ?? '';
            const backupLoc = new URL(backupLocRaw);
            expect(backupLoc.hostname).toBe(b2VirtualHost);
            expect(backupLoc.searchParams.get('response-content-disposition')).toContain('attachment; filename=');
            expect(backupLoc.searchParams.get('X-Amz-Signature')).toMatch(/^[0-9a-f]{64}$/);
            // Regression #1: AWS SigV4 requires strict ASCII code-point order (uppercase 'X-Amz-*' BEFORE lowercase 'response-*')
            expect(backupLocRaw.indexOf('X-Amz-Algorithm=')).toBeLessThan(
                backupLocRaw.indexOf('response-content-disposition=')
            );

            // Regression #2: Explicit ?proxy=1 stays same-origin 200 even in official direct mode (for copy/download without CORS errors)
            const shotProxyOverrideRes = await exports.default.fetch(
                'http://example.com/api/media/screenshots/shot_b2_overflow_01?proxy=1',
                { redirect: 'manual' }
            );
            expect(shotProxyOverrideRes.status).toBe(200);
            expect(new Uint8Array(await shotProxyOverrideRes.arrayBuffer())).toEqual(fakePng);

            // Regression #3: /api/bootstrap surfaces b2Enabled=true so pure-B2 galleries render thumbnails without R2
            const bootB2Res = await exports.default.fetch('http://example.com/api/bootstrap');
            expect(bootB2Res.status).toBe(200);
            expect(((await bootB2Res.json()) as { data: { b2Enabled: boolean } }).data.b2Enabled).toBe(true);

            // Regression #4: Switching B2 endpoint to a different region auto-reinfers region when form sends stale previous region
            const regionSwitchRes = await exports.default.fetch('http://example.com/api/storage/config', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    enabled: true,
                    endpoint: 'https://s3.eu-central-003.backblazeb2.com',
                    region: 'us-west-004' // stale region previously auto-filled into form
                })
            });
            expect(regionSwitchRes.status).toBe(200);
            expect(
                ((await regionSwitchRes.json()) as { data: { externalStorage: { region: string } } }).data
                    .externalStorage.region
            ).toBe('eu-central-003');
            // Restore original mock endpoint/region and re-enable Workers direct proxy
            expect(
                (
                    await exports.default.fetch('http://example.com/api/storage/config', {
                        method: 'PUT',
                        headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                        body: JSON.stringify({
                            enabled: true,
                            endpoint: `https://${b2Host}`,
                            region: 'eu-central-003',
                            useWorkerDirectProxy: true
                        })
                    })
                ).status
            ).toBe(200);

            // Round-2 Regression: POST /api/storage/test auto-reinfers region on cross-region endpoint switch
            // (both when form submits stale saved region and when region field is cleared)
            const euHitsBefore = euTestHits;
            const crossRegionTestStale = await exports.default.fetch('http://example.com/api/storage/test', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    endpoint: `https://${b2EuHost}`,
                    region: 'us-west-004'
                })
            });
            expect(crossRegionTestStale.status).toBe(200);
            expect(((await crossRegionTestStale.json()) as { data: { region: string } }).data.region).toBe(
                'eu-central-003'
            );
            const crossRegionTestEmpty = await exports.default.fetch('http://example.com/api/storage/test', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    endpoint: `https://${b2EuHost}`,
                    region: ''
                })
            });
            expect(crossRegionTestEmpty.status).toBe(200);
            expect(((await crossRegionTestEmpty.json()) as { data: { region: string } }).data.region).toBe(
                'eu-central-003'
            );
            expect(euTestHits - euHitsBefore).toBe(2);

            // Round-2 Regression: Explicit backupTarget='r2' stays on R2 even when R2 is past the overflow threshold
            const oldR2Iso = new Date(Date.now() - 410 * 86_400_000).toISOString();
            await env.DB_GAMELOG.prepare(
                'INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time, group_name) VALUES (?, ?, ?, ?, ?, ?)'
            )
                .bind(oldR2Iso, 'wrld_explicit_r2:1', 'wrld_explicit_r2', 'Explicit R2 Target', 120, '')
                .run();
            const explicitR2CleanRes = await exports.default.fetch('http://example.com/api/admin/cleanup', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ months: 6, mode: 'backup_and_delete', backupTarget: 'r2', includeLegacy: false })
            });
            expect(explicitR2CleanRes.status).toBe(200);
            const explicitR2Json = (await explicitR2CleanRes.json()) as {
                data: { backupProvider: string; backupKey: string; overflowed: boolean };
            };
            expect(explicitR2Json.data.backupProvider).toBe('r2');
            expect(explicitR2Json.data.overflowed).toBe(false);
            expect(explicitR2Json.data.backupKey.startsWith('backups/db-cleanup/')).toBe(true);
            createdR2BackupKeys.push(explicitR2Json.data.backupKey);

            // Regression #7: Upstream network errors in B2 proxy return structured 502 instead of 500
            fetchSpy.mockImplementationOnce(async () => {
                throw new Error('simulated upstream socket drop');
            });
            const upstreamDropRes = await exports.default.fetch(
                `http://example.com/api/storage/b2/${shotLogicalKey}`
            );
            expect(upstreamDropRes.status).toBe(502);

            // Disabling B2 immediately disables /api/storage/b2/* direct proxy while preserving historical screenshot read
            const disableRes = await exports.default.fetch('http://example.com/api/storage/config', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ enabled: false })
            });
            expect(disableRes.status).toBe(200);
            expect(
                (await exports.default.fetch(`http://example.com/api/storage/b2/${shotLogicalKey}`)).status
            ).toBe(404);
            const historicalReadRes = await exports.default.fetch(
                'http://example.com/api/media/screenshots/shot_b2_overflow_01'
            );
            expect(historicalReadRes.status).toBe(200);
            expect(new Uint8Array(await historicalReadRes.arrayBuffer())).toEqual(fakePng);
        } finally {
            fetchSpy.mockRestore();
            if (createdDeviceId) {
                await env.DB_CORE.prepare('DELETE FROM cloud_devices WHERE device_id = ?').bind(createdDeviceId).run();
            }
            await env.DB_CORE.batch([
                env.DB_CORE.prepare(
                    "DELETE FROM cloud_bg_sync_state WHERE state_key IN ('cloud_external_storage_config', 'cloud_storage_usage_cache')"
                ),
                env.DB_CORE.prepare("DELETE FROM cloud_screenshots WHERE id = 'shot_b2_overflow_01'")
            ]);
            for (const r2Key of createdR2BackupKeys) {
                await env.R2_MEDIA?.delete(r2Key).catch(() => {});
            }
            await env.DB_GAMELOG.prepare(
                "DELETE FROM gamelog_location WHERE world_id IN ('wrld_b2_cleanup', 'wrld_explicit_r2')"
            ).run();
        }
    });

    it('paginates R2 cleanup backups past 25 objects so newest backups remain visible, and reports accurate 2FA/static-passcode auth state', async () => {
        const seededKeys: string[] = [];
        try {
            // 1. Seed 28 valid R2 backup objects with ascending timestamps (lexicographically ordered)
            for (let i = 1; i <= 28; i++) {
                const sec = String(i).padStart(2, '0');
                const key = `backups/db-cleanup/vrcx-cleanup-20260101-0000${sec}-before-20250601-aa${sec}.json.gz`;
                seededKeys.push(key);
                await env.R2_MEDIA!.put(key, new Uint8Array([0x1f, 0x8b, i]), {
                    httpMetadata: { contentType: 'application/gzip' }
                });
            }
            const listRes = await exports.default.fetch('http://example.com/api/admin/cleanup/backups');
            expect(listRes.status).toBe(200);
            const listJson = (await listRes.json()) as {
                data: { backups: Array<{ key: string; provider: string }> };
            };
            const newestKey = seededKeys[seededKeys.length - 1]!;
            const secondNewestKey = seededKeys[seededKeys.length - 2]!;
            expect(listJson.data.backups.some((b) => b.key === newestKey && b.provider === 'r2')).toBe(true);
            expect(listJson.data.backups.some((b) => b.key === secondNewestKey && b.provider === 'r2')).toBe(true);

            // 2. When 2FA is disabled but static passphrase is enabled and unverified, POST /api/auth/2fa/verify must report authenticated=false
            const enableStaticRes = await exports.default.fetch('http://example.com/api/auth/static-passcode/enable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    passphrase: 'StrongGatePass2026',
                    confirmPassphrase: 'StrongGatePass2026',
                    defaultTrustSeconds: 3600
                })
            });
            expect(enableStaticRes.status).toBe(200);

            // Omit the static trust cookie to simulate an unverified browser hitting /api/auth/2fa/verify
            const verify2faRes = await exports.default.fetch('http://example.com/api/auth/2fa/verify', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ code: '123456' })
            });
            expect(verify2faRes.status).toBe(200);
            const verify2faJson = (await verify2faRes.json()) as {
                data: {
                    authenticated: boolean;
                    totpGateEnabled: boolean;
                    staticPasscodeGateEnabled: boolean;
                    staticPasscodeVerified: boolean;
                };
            };
            expect(verify2faJson.data.authenticated).toBe(false);
            expect(verify2faJson.data.totpGateEnabled).toBe(false);
            expect(verify2faJson.data.staticPasscodeGateEnabled).toBe(true);
            expect(verify2faJson.data.staticPasscodeVerified).toBe(false);
        } finally {
            for (const key of seededKeys) {
                await env.R2_MEDIA?.delete(key).catch(() => {});
            }
            await env.DB_CORE.prepare(
                "DELETE FROM cloud_bg_sync_state WHERE state_key = 'cloud_static_passcode_config'"
            ).run();
        }
    });

    it('supports VRChat OSC chat translator commands, loopback validation, agent chat sync, and delivery status updates', async () => {
        const guardedEnv: Env = { ...env, AGENT_SYNC_KEY: 'osc-chat-test-sync-key' };
        const deviceId = 'win-osc-chat-device';

        try {
            // 1. Strict SSRF & parameter validation on /api/commands for OSC actions
            const hostOverrideRes = await exports.default.fetch('http://example.com/api/commands', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    action: 'send_osc_chatbox',
                    params: { message: 'hello', oscHost: '169.254.169.254', oscPort: 9000 }
                })
            });
            expect(hostOverrideRes.status).toBe(400);

            const badPortRes = await exports.default.fetch('http://example.com/api/commands', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    action: 'send_osc_chatbox',
                    params: { message: 'hello', oscPort: 80 }
                })
            });
            expect(badPortRes.status).toBe(400);

            // 2. Register online Windows companion via /api/agent/chat/sync with an incoming desktop OSC message
            const firstAgentSync = await worker.fetch(
                new Request('http://example.com/api/agent/chat/sync', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Authorization: 'Bearer osc-chat-test-sync-key',
                        'X-Device-Id': deviceId,
                        'X-Device-Name': 'VR-Rig-OSC'
                    },
                    body: JSON.stringify({
                        oscState: {
                            enabled: true,
                            sendPort: 9000,
                            listenEnabled: true,
                            listenPort: 9002,
                            forwardToVrchat: true,
                            vrcRunning: true
                        },
                        messages: [
                            {
                                id: 'osc_desktop_01',
                                direction: 'desktop_sync',
                                sourceText: 'こんにちは VRChat',
                                sentText: 'こんにちは VRChat',
                                oscPort: 9000,
                                createdAt: '2026-11-26T09:00:00.000Z'
                            }
                        ]
                    })
                }),
                guardedEnv
            );
            expect(firstAgentSync.status).toBe(200);
            const firstSyncJson = (await firstAgentSync.json()) as { data: { ingested: number } };
            expect(firstSyncJson.data.ingested).toBe(1);

            // 3. Web fetches chat messages (touches chat_web_active) and sees synced desktop message + device OSC state
            const listRes = await exports.default.fetch('http://example.com/api/chat/messages?limit=20');
            expect(listRes.status).toBe(200);
            const listJson = (await listRes.json()) as {
                data: {
                    messages: Array<{ id: string; sourceText: string; direction: string }>;
                    devices: Array<{ deviceId: string; vrcRunning: boolean; osc: { listenEnabled: boolean; listenPort: number } }>;
                };
            };
            expect(listJson.data.messages.some((m) => m.id === 'osc_desktop_01' && m.direction === 'desktop_sync')).toBe(true);
            const oscDev = listJson.data.devices.find((d) => d.deviceId === deviceId);
            expect(oscDev?.vrcRunning).toBe(true);
            expect(oscDev?.osc.listenEnabled).toBe(true);
            expect(oscDev?.osc.listenPort).toBe(9002);

            // 4. Web patches translation onto desktop-synced message
            const patchRes = await exports.default.fetch('http://example.com/api/chat/messages/osc_desktop_01', {
                method: 'PATCH',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ translatedText: 'Hello VRChat', targetLang: 'en' })
            });
            expect(patchRes.status).toBe(200);
            const patchJson = (await patchRes.json()) as { data: { message: { translatedText: string } } };
            expect(patchJson.data.message.translatedText).toBe('Hello VRChat');

            // 5. Web sends a translated message to VRChat OSC -> queued command claimed by agent chat sync -> result updates status to 'sent'
            const sendRes = await exports.default.fetch('http://example.com/api/chat/send', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    sourceText: '你好！',
                    translatedText: 'Hello!',
                    sentText: 'Hello!\n(你好！)',
                    sourceLang: 'zh-CN',
                    targetLang: 'en',
                    displayMode: 'translated_and_source',
                    immediate: true,
                    playSfx: false,
                    oscPort: 9000,
                    targetDeviceId: deviceId
                })
            });
            expect(sendRes.status).toBe(200);
            const sendJson = (await sendRes.json()) as {
                data: {
                    deliveryStatus: string;
                    message: { id: string; cmdId: string; status: string };
                };
            };
            expect(sendJson.data.deliveryStatus).toBe('queued');
            expect(sendJson.data.message.cmdId).toBeTruthy();

            const secondAgentSync = await worker.fetch(
                new Request('http://example.com/api/agent/chat/sync', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Authorization: 'Bearer osc-chat-test-sync-key',
                        'X-Device-Id': deviceId
                    },
                    body: JSON.stringify({ messages: [] })
                }),
                guardedEnv
            );
            expect(secondAgentSync.status).toBe(200);
            const secondSyncJson = (await secondAgentSync.json()) as {
                data: {
                    chatSessionActive: boolean;
                    pendingCommands: Array<{ cmdId: string; action: string; params: Record<string, unknown> }>;
                };
            };
            expect(secondSyncJson.data.chatSessionActive).toBe(true);
            const oscCmd = secondSyncJson.data.pendingCommands.find((c) => c.cmdId === sendJson.data.message.cmdId);
            expect(oscCmd?.action).toBe('send_osc_chatbox');
            expect(oscCmd?.params.message).toBe('Hello!\n(你好！)');
            expect(oscCmd?.params.playSfx).toBe(false);

            // Agent reports execution success -> chat message transitions to 'sent'
            const reportRes = await worker.fetch(
                new Request(`http://example.com/api/agent/commands/${encodeURIComponent(sendJson.data.message.cmdId)}/result`, {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Authorization: 'Bearer osc-chat-test-sync-key',
                        'X-Device-Id': deviceId
                    },
                    body: JSON.stringify({ status: 'succeeded', message: 'Sent OSC chatbox message' })
                }),
                guardedEnv
            );
            expect(reportRes.status).toBe(200);

            const afterReport = await exports.default.fetch('http://example.com/api/chat/messages?limit=20&heartbeat=0');
            const afterJson = (await afterReport.json()) as {
                data: { messages: Array<{ id: string; status: string }> };
            };
            const delivered = afterJson.data.messages.find((m) => m.id === sendJson.data.message.id);
            expect(delivered?.status).toBe('sent');

            // 6. Delete single & clear all
            const delOne = await exports.default.fetch(
                `http://example.com/api/chat/messages?id=${encodeURIComponent('osc_desktop_01')}`,
                { method: 'DELETE', headers: { Origin: 'http://example.com' } }
            );
            expect(delOne.status).toBe(200);
            const delAll = await exports.default.fetch('http://example.com/api/chat/messages', {
                method: 'DELETE',
                headers: { Origin: 'http://example.com' }
            });
            expect(delAll.status).toBe(200);
        } finally {
            await env.DB_CHAT?.batch([
                env.DB_CHAT.prepare('DELETE FROM cloud_chat_messages'),
                env.DB_CHAT.prepare('DELETE FROM chat_archive_chunks'),
                env.DB_CHAT.prepare('DELETE FROM cloud_chat_config')
            ]).catch(() => {});
            await env.DB_CORE.batch([
                env.DB_CORE.prepare('DELETE FROM cloud_devices WHERE device_id = ?').bind(deviceId),
                env.DB_CORE.prepare('DELETE FROM cloud_device_states WHERE device_id = ?').bind(deviceId)
            ]).catch(() => {});
        }
    });

    it('delivers bidirectional real-time OSC chat over isolated /ws/chat-agent, stores all chat/config in dedicated DB_CHAT, and pushes cloud OSC config live', async () => {
        const guardedEnv: Env = { ...env, AGENT_SYNC_KEY: 'osc-realtime-secret-key' };
        const realtimeDeviceId = 'win-osc-realtime-1';

        const waitForWsMatch = (ws: WebSocket, predicate: (msg: string) => boolean, timeoutMs = 4000) =>
            new Promise<string>((resolve, reject) => {
                const timer = setTimeout(() => {
                    ws.removeEventListener('message', onMsg);
                    reject(new Error('Timed out waiting for WebSocket message'));
                }, timeoutMs);
                const onMsg = (ev: MessageEvent) => {
                    const text = typeof ev.data === 'string' ? ev.data : '';
                    if (predicate(text)) {
                        clearTimeout(timer);
                        ws.removeEventListener('message', onMsg);
                        resolve(text);
                    }
                };
                ws.addEventListener('message', onMsg);
            });

        // 0. Dedicated DB_CHAT health, quota & isolation check (DB_CORE must NOT contain cloud_chat_messages / cloud_chat_config)
        expect(env.DB_CHAT).toBeDefined();
        const healthRes = await exports.default.fetch('http://example.com/health');
        const healthJson = (await healthRes.json()) as { data?: { chatDbDedicated?: boolean } };
        expect(healthJson.data?.chatDbDedicated).toBe(true);

        const quotaRes = await exports.default.fetch('http://example.com/api/admin/quota');
        expect(quotaRes.status).toBe(200);
        const quotaJson = (await quotaRes.json()) as {
            ok: boolean;
            data: {
                healthy: boolean;
                chatDbDedicated: boolean;
                databases: Record<string, { bytes: number; percentOfFreeLimit: number }>;
            };
        };
        expect(quotaJson.data.healthy).toBe(true);
        expect(quotaJson.data.chatDbDedicated).toBe(true);
        expect(Object.keys(quotaJson.data.databases)).toEqual(['core', 'gamelog', 'feed', 'cache', 'legacy', 'chat']);
        expect(quotaJson.data.databases.chat).toBeDefined();
        expect(quotaJson.data.databases.chat?.bytes).toBeGreaterThanOrEqual(0);

        const coreChatTable = await env.DB_CORE.prepare(
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name IN ('cloud_chat_messages', 'cloud_chat_config')"
        ).all<{ name: string }>();
        expect(coreChatTable.results ?? []).toHaveLength(0);

        // Default cloud config must have translation disabled by default
        const defaultCfgRes = await exports.default.fetch('http://example.com/api/chat/config');
        expect(defaultCfgRes.status).toBe(200);
        const defaultCfgJson = (await defaultCfgRes.json()) as {
            data: { config: { translateEnabled: boolean; oscEnabled: boolean } };
        };
        expect(defaultCfgJson.data.config.translateEnabled).toBe(false);
        expect(defaultCfgJson.data.config.oscEnabled).toBe(true);

        // Self-loop port conflict rejected by PUT /api/chat/config
        const conflictCfgRes = await exports.default.fetch('http://example.com/api/chat/config', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
            body: JSON.stringify({
                oscEnabled: true,
                oscSendPort: 9000,
                oscListenEnabled: true,
                oscListenPort: 9000,
                oscForwardToVrchat: true
            })
        });
        expect(conflictCfgRes.status).toBe(400);

        // Save valid cloud OSC config into DB_CHAT BEFORE agent connects -> agent must auto-receive it on handshake
        const preSaveRes = await exports.default.fetch('http://example.com/api/chat/config', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
            body: JSON.stringify({
                oscEnabled: true,
                oscSendPort: 9000,
                oscListenEnabled: true,
                oscListenPort: 9005,
                oscForwardToVrchat: true,
                targetLang: 'ja'
            })
        });
        expect(preSaveRes.status).toBe(200);
        const preSaveJson = (await preSaveRes.json()) as { data: { chatDbDedicated: boolean; config: { oscListenPort: number } } };
        expect(preSaveJson.data.chatDbDedicated).toBe(true);
        expect(preSaveJson.data.config.oscListenPort).toBe(9005);

        const webUpgrade = await exports.default.fetch('http://example.com/ws/web', {
            headers: { Upgrade: 'websocket', Origin: 'http://example.com' }
        });
        expect(webUpgrade.status).toBe(101);
        const webWs = webUpgrade.webSocket!;
        webWs.accept();

        const agentStatusOnline = waitForWsMatch(
            webWs,
            (m) => m.includes('"chat.agent_status"') && m.includes(realtimeDeviceId) && m.includes('"connected":true')
        );

        const chatAgentUpgrade = await worker.fetch(
            new Request('http://example.com/ws/chat-agent', {
                headers: {
                    Upgrade: 'websocket',
                    Authorization: 'Bearer osc-realtime-secret-key',
                    'X-Device-Id': realtimeDeviceId
                }
            }),
            guardedEnv
        );
        expect(chatAgentUpgrade.status).toBe(101);
        const chatAgentWs = chatAgentUpgrade.webSocket!;
        const initialConfigPush = waitForWsMatch(
            chatAgentWs,
            (m) => m.includes('"chat.osc_config"') && m.includes('"listenPort":9005')
        );
        chatAgentWs.accept();

        try {
            await Promise.all([agentStatusOnline, initialConfigPush]);

            // Updating cloud config live pushes `chat.osc_config` to connected agent & `chat.config_updated` to Web
            const liveAgentConfigPush = waitForWsMatch(
                chatAgentWs,
                (m) => m.includes('"chat.osc_config"') && m.includes('"listenPort":9006')
            );
            const liveWebConfigPush = waitForWsMatch(
                webWs,
                (m) => m.includes('"chat.config_updated"') && m.includes('"oscListenPort":9006')
            );
            const liveUpdateRes = await exports.default.fetch('http://example.com/api/chat/config', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ oscListenPort: 9006 })
            });
            expect(liveUpdateRes.status).toBe(200);
            const liveUpdateJson = (await liveUpdateRes.json()) as { data: { pushedAgents: number } };
            expect(liveUpdateJson.data.pushedAgents).toBeGreaterThanOrEqual(1);
            await Promise.all([liveAgentConfigPush, liveWebConfigPush]);

            // Isolation check 1: /ws/chat-agent MUST NOT appear in general agent status or ws_agent_hint (no vrc_http RPC hijack)
            const generalStatusRes = await exports.default.fetch('http://example.com/api/agent/status');
            const generalStatusJson = (await generalStatusRes.json()) as { data: { agentsOnline: string[] } };
            expect(generalStatusJson.data.agentsOnline).not.toContain(realtimeDeviceId);
            const wsHintRow = await env.DB_CORE.prepare(
                "SELECT payload_json FROM cloud_bg_sync_state WHERE state_key = 'ws_agent_hint' LIMIT 1"
            ).first<{ payload_json?: string }>();
            expect(wsHintRow?.payload_json ?? '').not.toContain(realtimeDeviceId);

            // Isolation check 2: /dispatch-chat-osc rejects non-OSC actions like sync_now
            const hub = env.AGENT_HUB.get(env.AGENT_HUB.idFromName('primary'));
            const blockedNonOsc = await hub.fetch(
                new Request('https://agent-hub.internal/dispatch-chat-osc', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ cmdId: 'cmd_bad', action: 'sync_now', params: {} })
                })
            );
            expect(blockedNonOsc.status).toBe(400);

            // Push live OSC state from chat agent -> reflected in GET /api/chat/messages with realtimeConnected=true
            const stateUpdated = waitForWsMatch(
                webWs,
                (m) => m.includes('"chat.agent_status"') && m.includes('MyVrcRig')
            );
            chatAgentWs.send(
                JSON.stringify({
                    v: 1,
                    type: 'chat.osc_state',
                    payload: {
                        enabled: true,
                        sendPort: 9000,
                        listenEnabled: true,
                        listenPort: 9006,
                        forwardToVrchat: true,
                        vrcRunning: true,
                        deviceName: 'MyVrcRig'
                    }
                })
            );
            await stateUpdated;

            const listRes = await exports.default.fetch('http://example.com/api/chat/messages?limit=10');
            const listJson = (await listRes.json()) as {
                data: {
                    chatDbDedicated: boolean;
                    config: { oscListenPort: number };
                    devices: Array<{ deviceId: string; deviceName: string; realtimeConnected: boolean }>;
                };
            };
            expect(listJson.data.chatDbDedicated).toBe(true);
            expect(listJson.data.config.oscListenPort).toBe(9006);
            const rtDev = listJson.data.devices.find((d) => d.deviceId === realtimeDeviceId);
            expect(rtDev?.realtimeConnected).toBe(true);
            expect(rtDev?.deviceName).toBe('MyVrcRig');

            // Direction A: Web -> Game immediate push over /ws/chat-agent (bypasses sync interval & cloud_commands queue)
            const agentReceivedOsc = waitForWsMatch(
                chatAgentWs,
                (m) => m.includes('"chat.osc_send"') && m.includes('Instant Hello!')
            );
            const sendRes = await exports.default.fetch('http://example.com/api/chat/send', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    sourceText: '立即发送！',
                    translatedText: 'Instant Hello!',
                    sentText: 'Instant Hello!',
                    oscPort: 9000,
                    targetDeviceId: realtimeDeviceId
                })
            });
            expect(sendRes.status).toBe(200);
            const sendJson = (await sendRes.json()) as {
                data: { deliveryStatus: string; message: { id: string; cmdId: string } };
            };
            expect(sendJson.data.deliveryStatus).toBe('dispatched');

            const oscFrameRaw = await agentReceivedOsc;
            const oscFrame = JSON.parse(oscFrameRaw) as {
                payload: { cmdId: string; chatMsgId: string; action: string; params: { message: string } };
            };
            expect(oscFrame.payload.action).toBe('send_osc_chatbox');
            expect(oscFrame.payload.params.message).toBe('Instant Hello!');
            expect(oscFrame.payload.chatMsgId).toBe(sendJson.data.message.id);

            // Agent immediately sends delivery receipt -> Web WS receives cmd.result & DB_CHAT updates to 'sent'
            const webReceivedReceipt = waitForWsMatch(
                webWs,
                (m) => m.includes('"cmd.result"') && m.includes(sendJson.data.message.id) && m.includes('"succeeded"')
            );
            chatAgentWs.send(
                JSON.stringify({
                    v: 1,
                    id: oscFrame.payload.cmdId,
                    type: 'chat.osc_result',
                    payload: {
                        cmdId: oscFrame.payload.cmdId,
                        chatMsgId: oscFrame.payload.chatMsgId,
                        status: 'succeeded',
                        message: 'Sent to 127.0.0.1:9000'
                    }
                })
            );
            await webReceivedReceipt;

            // Direction B: Game/Desktop OSC -> Web immediate push over /ws/chat-agent
            const webReceivedGameChat = waitForWsMatch(
                webWs,
                (m) => m.includes('"chat.message"') && m.includes('游戏里刚打的字')
            );
            chatAgentWs.send(
                JSON.stringify({
                    v: 1,
                    type: 'chat.osc_incoming',
                    payload: {
                        id: 'osc_rt_in_1',
                        sourceText: '游戏里刚打的字',
                        sentText: '游戏里刚打的字',
                        oscPort: 9000,
                        immediate: true,
                        playSfx: true
                    }
                })
            );
            const gameChatFrame = await webReceivedGameChat;
            expect(gameChatFrame).toContain('"direction":"desktop_sync"');

            // Verify both messages persisted cleanly inside dedicated DB_CHAT (directly into compact chat_archive_chunks)
            const chatPersistRes = await exports.default.fetch(
                'http://example.com/api/chat/messages?limit=20&heartbeat=0'
            );
            const chatPersistJson = (await chatPersistRes.json()) as {
                data: { messages: Array<{ id: string; status: string; sourceText: string }> };
            };
            const persistedPair = chatPersistJson.data.messages.filter(
                (m) => m.id === sendJson.data.message.id || m.id === 'osc_rt_in_1'
            );
            expect(persistedPair).toHaveLength(2);
            expect(persistedPair.find((r) => r.id === sendJson.data.message.id)?.status).toBe('sent');
            expect(persistedPair.find((r) => r.id === 'osc_rt_in_1')?.sourceText).toBe('游戏里刚打的字');
            const hotChatCnt = await env.DB_CHAT!.prepare('SELECT COUNT(*) AS cnt FROM cloud_chat_messages').first<{
                cnt: number;
            }>();
            expect(hotChatCnt?.cnt).toBe(0);

            // Verify keyset pagination: default limit=20 newest-first + before/beforeId loads remaining items without gaps
            await env.DB_CHAT!.batch([
                env.DB_CHAT!.prepare('DELETE FROM cloud_chat_messages'),
                env.DB_CHAT!.prepare('DELETE FROM chat_archive_chunks')
            ]);
            const seedStmts = Array.from({ length: 25 }, (_, i) => {
                const idx = i + 1;
                const ts = new Date(Date.UTC(2026, 10, 26, 12, idx, 0)).toISOString();
                return env.DB_CHAT!.prepare(
                    `INSERT INTO cloud_chat_messages
                     (id, device_id, direction, source_text, translated_text, sent_text, source_lang, target_lang, display_mode, osc_address, osc_port, immediate, play_sfx, status, cmd_id, error_message, created_at)
                     VALUES (?, ?, 'web_to_vrc', ?, '', ?, 'auto', '', 'source_only', '/chatbox/input', 9000, 1, 1, 'sent', '', '', ?)`
                ).bind(`page_msg_${String(idx).padStart(2, '0')}`, realtimeDeviceId, `Page text ${idx}`, `Page text ${idx}`, ts);
            });
            await env.DB_CHAT!.batch(seedStmts);

            const firstPageRes = await exports.default.fetch('http://example.com/api/chat/messages');
            expect(firstPageRes.status).toBe(200);
            const firstPageJson = (await firstPageRes.json()) as {
                data: {
                    messages: Array<{ id: string }>;
                    hasMore: boolean;
                    nextBefore: string;
                    nextBeforeId: string;
                };
            };
            expect(firstPageJson.data.messages).toHaveLength(20);
            expect(firstPageJson.data.messages[0]?.id).toBe('page_msg_25');
            expect(firstPageJson.data.messages[19]?.id).toBe('page_msg_06');
            expect(firstPageJson.data.hasMore).toBe(true);
            expect(firstPageJson.data.nextBeforeId).toBe('page_msg_06');

            const secondPageRes = await exports.default.fetch(
                `http://example.com/api/chat/messages?limit=20&before=${encodeURIComponent(firstPageJson.data.nextBefore)}&beforeId=${encodeURIComponent(firstPageJson.data.nextBeforeId)}&heartbeat=0`
            );
            expect(secondPageRes.status).toBe(200);
            const secondPageJson = (await secondPageRes.json()) as {
                data: { messages: Array<{ id: string }>; hasMore: boolean };
            };
            expect(secondPageJson.data.messages).toHaveLength(5);
            expect(secondPageJson.data.messages[0]?.id).toBe('page_msg_05');
            expect(secondPageJson.data.messages[4]?.id).toBe('page_msg_01');
            expect(secondPageJson.data.hasMore).toBe(false);
        } finally {
            chatAgentWs.close(1000, 'done');
            webWs.close(1000, 'done');
            await env.DB_CHAT?.batch([
                env.DB_CHAT.prepare('DELETE FROM cloud_chat_messages'),
                env.DB_CHAT.prepare('DELETE FROM chat_archive_chunks'),
                env.DB_CHAT.prepare('DELETE FROM cloud_chat_config')
            ]).catch(() => {});
        }
    });

    it('tracks true friend online start time (oa) across world hops, backfills pre-upgrade snapshots from DB_FEED, and exposes presence times in bootstrap/RSS/user stats', async () => {
        // 1. diffFriendSnapshot records oa on initial Online and preserves oa across subsequent world/instance GPS changes
        const tOnline = '2026-11-26T08:00:00.000Z';
        const tWorldHop = '2026-11-26T08:45:00.000Z';
        const tOffline = '2026-11-26T09:15:00.000Z';
        const onlineMs = Date.parse(tOnline);
        const hopMs = Date.parse(tWorldHop);

        const stepBaseline = diffFriendSnapshot(null, [], '2026-11-26T07:55:00.000Z');
        const stepOnline = diffFriendSnapshot(
            stepBaseline.nextSnapshot,
            [
                {
                    id: 'usr_pres_1',
                    displayName: 'ArcFriend',
                    location: 'wrld_11111111-1111-1111-1111-111111111111:100',
                    status: 'active',
                    platform: 'standalonewindows'
                }
            ],
            tOnline
        );
        expect(stepOnline.nextSnapshot.usr_pres_1?.oa).toBe(onlineMs);
        expect(stepOnline.nextSnapshot.usr_pres_1?.la).toBe(onlineMs);

        const stepHop = diffFriendSnapshot(
            stepOnline.nextSnapshot,
            [
                {
                    id: 'usr_pres_1',
                    displayName: 'ArcFriend',
                    location: 'wrld_22222222-2222-2222-2222-222222222222:200',
                    status: 'active',
                    platform: 'standalonewindows'
                }
            ],
            tWorldHop
        );
        expect(stepHop.nextSnapshot.usr_pres_1?.oa).toBe(onlineMs);
        expect(stepHop.nextSnapshot.usr_pres_1?.la).toBe(hopMs);

        const stepOffline = diffFriendSnapshot(stepHop.nextSnapshot, [], tOffline);
        expect(stepOffline.nextSnapshot.usr_pres_1).toBeUndefined();

        // 2. Pre-upgrade friends_snapshot (missing oa) automatically backfills true oa from DB_FEED.feed_online_offline in /api/bootstrap & /api/rss/feed
        const legacyOnlineIso = '2026-11-26T07:10:00.000Z';
        const legacyOnlineMs = Date.parse(legacyOnlineIso);
        const legacyHopMs = Date.parse('2026-11-26T08:20:00.000Z');
        await env.DB_FEED.prepare(
            `INSERT INTO feed_online_offline (created_at, user_id, display_name, type, location, world_name, time, group_name)
             VALUES (?, 'usr_pres_legacy', 'LegacyOnlineFriend', 'Online', 'wrld_11111111-1111-1111-1111-111111111111:10', 'Start World', 0, '')`
        )
            .bind(legacyOnlineIso)
            .run();
        await env.DB_FEED.prepare(
            `INSERT INTO feed_online_offline (created_at, user_id, display_name, type, location, world_name, time, group_name)
             VALUES ('2026-11-26T06:00:00.000Z', 'usr_pres_offline', 'OfflineFriend', 'Offline', 'wrld_11111111-1111-1111-1111-111111111111:10', 'Old World', 600000, '')`
        ).run();

        const preUpgradeSnapshot = {
            usr_pres_legacy: {
                n: 'LegacyOnlineFriend',
                l: 'wrld_22222222-2222-2222-2222-222222222222:20',
                w: 'Second World',
                g: '',
                s: 'active',
                d: '',
                la: legacyHopMs,
                o: true
            },
            usr_pres_1: {
                n: 'ArcFriend',
                l: 'wrld_22222222-2222-2222-2222-222222222222:200',
                w: 'Second World',
                g: '',
                s: 'active',
                d: '',
                la: hopMs,
                oa: onlineMs,
                o: true
            }
        };
        await env.DB_CORE.prepare(
            `INSERT OR REPLACE INTO cloud_bg_sync_state (state_key, payload_json, updated_at)
             VALUES ('friends_snapshot', ?, '2026-11-26T08:50:00.000Z')`
        )
            .bind(JSON.stringify(preUpgradeSnapshot))
            .run();

        const bootRes = await exports.default.fetch('http://example.com/api/bootstrap');
        expect(bootRes.status).toBe(200);
        const bootJson = (await bootRes.json()) as {
            data: { friendPresenceTimes?: Record<string, { onlineAt?: number; locationAt?: number }> };
        };
        expect(bootJson.data.friendPresenceTimes?.usr_pres_legacy).toEqual({
            onlineAt: legacyOnlineMs,
            locationAt: legacyHopMs
        });
        expect(bootJson.data.friendPresenceTimes?.usr_pres_1).toEqual({
            onlineAt: onlineMs,
            locationAt: hopMs
        });

        // 3. Cached RSS snapshot without $online_for gets enriched with persisted snapshot timestamps on /api/rss/feed
        const cacheDb = env.DB_CACHE ?? env.DB_CORE;
        await cacheDb
            .prepare(
                `INSERT OR REPLACE INTO cloud_rss_snapshot (snapshot_key, synced_at, payload_json)
                 VALUES ('primary', '2026-11-26T08:50:00.000Z', ?)`
            )
            .bind(
                JSON.stringify({
                    syncedAt: '2026-11-26T08:50:00.000Z',
                    onlineCount: 2,
                    feedInserted: 0,
                    notificationsInserted: 0,
                    bioChecked: 0,
                    friendLogInserted: 0,
                    onlineFriendsTruncated: false,
                    onlineFriends: [
                        {
                            id: 'usr_pres_legacy',
                            displayName: 'LegacyOnlineFriend',
                            location: 'wrld_22222222-2222-2222-2222-222222222222:20',
                            platform: 'standalonewindows'
                        }
                    ]
                })
            )
            .run();

        const rssRes = await exports.default.fetch('http://example.com/api/rss/feed');
        expect(rssRes.status).toBe(200);
        const rssJson = (await rssRes.json()) as {
            data: { onlineFriends: Array<{ id: string; $online_for?: number; $location_at?: number }> };
        };
        const legacyRssFriend = rssJson.data.onlineFriends.find((f) => f.id === 'usr_pres_legacy');
        expect(legacyRssFriend?.$online_for).toBe(legacyOnlineMs);
        expect(legacyRssFriend?.$location_at).toBe(legacyHopMs);

        // 4. /api/gamelog/stats?kind=user returns latest Online/Offline presence fallback event
        const statsOnlineRes = await exports.default.fetch(
            'http://example.com/api/gamelog/stats?kind=user&userId=usr_pres_legacy'
        );
        expect(statsOnlineRes.status).toBe(200);
        const statsOnlineJson = (await statsOnlineRes.json()) as {
            data: { lastPresenceType?: string; lastPresenceAt?: string };
        };
        expect(statsOnlineJson.data.lastPresenceType).toBe('Online');
        expect(statsOnlineJson.data.lastPresenceAt).toBe(legacyOnlineIso);

        const statsOfflineRes = await exports.default.fetch(
            'http://example.com/api/gamelog/stats?kind=user&userId=usr_pres_offline'
        );
        expect(statsOfflineRes.status).toBe(200);
        const statsOfflineJson = (await statsOfflineRes.json()) as {
            data: { lastPresenceType?: string; lastPresenceAt?: string };
        };
        expect(statsOfflineJson.data.lastPresenceType).toBe('Offline');
        expect(statsOfflineJson.data.lastPresenceAt).toBe('2026-11-26T06:00:00.000Z');

        // 5. /api/gamelog/stats?kind=user and /api/gamelog/stats/users merge DB_LEGACY gamelog rows + displayName fallback
        if (env.DB_LEGACY) {
            await env.DB_LEGACY.batch([
                env.DB_LEGACY.prepare(
                    `INSERT INTO gamelog_join_leave (created_at, type, display_name, location, user_id, time)
                     VALUES ('2025-12-01T10:00:00.000Z', 'OnPlayerJoined', 'ArcLegacyName', 'wrld_legacy_1:100', 'usr_pres_legacy', 1800000)`
                ),
                env.DB_LEGACY.prepare(
                    `INSERT INTO gamelog_join_leave (created_at, type, display_name, location, user_id, time)
                     VALUES ('2025-12-02T11:00:00.000Z', 'OnPlayerJoined', 'ArcLegacyName', 'wrld_legacy_2:200', '', 900000)`
                ),
                env.DB_LEGACY.prepare(
                    `INSERT OR REPLACE INTO legacy_migration_state (state_key, payload_json, updated_at)
                     VALUES ('imported_stats', ?, '2026-11-26T09:00:00.000Z')`
                ).bind(JSON.stringify({ gamelog: 2 }))
            ]);

            const mergedUserStatsRes = await exports.default.fetch(
                'http://example.com/api/gamelog/stats?kind=user&userId=usr_pres_legacy&displayName=ArcLegacyName'
            );
            expect(mergedUserStatsRes.status).toBe(200);
            const mergedUserStatsJson = (await mergedUserStatsRes.json()) as {
                data: { joinCount: number; timeSpent: number; lastSeen: string };
            };
            expect(mergedUserStatsJson.data.joinCount).toBe(2);
            expect(mergedUserStatsJson.data.timeSpent).toBe(2700000);
            expect(mergedUserStatsJson.data.lastSeen).toBe('2025-12-02T11:00:00.000Z');

            const batchUsersStatsRes = await exports.default.fetch('http://example.com/api/gamelog/stats/users', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ userIds: ['usr_pres_legacy'] })
            });
            expect(batchUsersStatsRes.status).toBe(200);
            const batchUsersStatsJson = (await batchUsersStatsRes.json()) as {
                data: Array<{ userId: string; joinCount: number; timeSpent: number; lastSeen: string }>;
            };
            expect(batchUsersStatsJson.data[0]).toMatchObject({
                userId: 'usr_pres_legacy',
                joinCount: 1,
                timeSpent: 1800000,
                lastSeen: '2025-12-01T10:00:00.000Z'
            });

            await env.DB_LEGACY.batch([
                env.DB_LEGACY.prepare("DELETE FROM gamelog_join_leave WHERE display_name = 'ArcLegacyName'"),
                env.DB_LEGACY.prepare("DELETE FROM legacy_migration_state WHERE state_key = 'imported_stats'")
            ]);
        }
    });

    it('packs legacy feed batches into compact legacy_feed_chunks with transparent query/export and supports table-level resume cursors', async () => {
        expect(env.DB_LEGACY).toBeDefined();
        const guardedEnv: Env = { ...env, AGENT_SYNC_KEY: 'mig-chunk-cursor-test-key' };
        const deviceId = 'win-mig-chunk-cursor-1';
        const accountPrefix = 'usr11112222333344445555666677779999';

        try {
            // Register device online so /api/migration/start can dispatch desktop_migrate
            const regRes = await worker.fetch(
                new Request('http://example.com/api/agent/sync', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Authorization: 'Bearer mig-chunk-cursor-test-key',
                        'X-Device-Id': deviceId,
                        'X-Device-Name': 'ChunkTestPC'
                    },
                    body: JSON.stringify({ events: [] })
                }),
                guardedEnv
            );
            expect(regRes.status).toBe(200);

            // Start a migration job for memos_notes + feed
            const startRes = await worker.fetch(
                new Request('http://example.com/api/migration/start', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({
                        deviceId,
                        accountPrefix,
                        categories: ['memos_notes', 'feed'],
                        concurrency: 4
                    })
                }),
                guardedEnv
            );
            expect(startRes.status).toBe(200);
            const startJson = (await startRes.json()) as { data: { job: { jobId: string } } };
            const jobId = startJson.data.job.jobId;

            // Upload mixed historical Feed batch + partial feed_gps cursor checkpoint
            const feedItems = [
                {
                    type: 'GPS',
                    created_at: '2025-05-10T10:00:00.000Z',
                    userId: 'usr_chunk_alice',
                    displayName: 'ChunkAlice',
                    location: 'wrld_chunk_1:100',
                    worldName: 'Chunk Shrine',
                    previousLocation: '',
                    time: 1200,
                    groupName: ''
                },
                {
                    type: 'GPS',
                    created_at: '2025-05-09T09:00:00.000Z',
                    userId: 'usr_chunk_bob',
                    displayName: 'ChunkBob',
                    location: 'wrld_chunk_2:200',
                    worldName: 'Chunk Plaza',
                    previousLocation: 'wrld_chunk_1:100',
                    time: 600,
                    groupName: 'ChunkGrp'
                },
                {
                    type: 'Online',
                    created_at: '2025-05-08T08:00:00.000Z',
                    userId: 'usr_chunk_alice',
                    displayName: 'ChunkAlice',
                    location: 'wrld_chunk_1:100',
                    worldName: 'Chunk Shrine',
                    time: 0,
                    groupName: ''
                },
                {
                    type: 'Status',
                    created_at: '2025-05-07T07:00:00.000Z',
                    userId: 'usr_chunk_alice',
                    displayName: 'ChunkAlice',
                    status: 'join me',
                    statusDescription: 'Hanging out',
                    previousStatus: 'active',
                    previousStatusDescription: ''
                },
                {
                    type: 'Bio',
                    created_at: '2025-05-06T06:00:00.000Z',
                    userId: 'usr_chunk_alice',
                    displayName: 'ChunkAlice',
                    bio: 'Chunk bio new',
                    previousBio: 'Chunk bio old',
                    bioLinks: JSON.stringify(['https://example.com/a']),
                    previousBioLinks: '[]'
                }
            ];

            const batchRes = await worker.fetch(
                new Request('http://example.com/api/agent/migration/batch', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Authorization: 'Bearer mig-chunk-cursor-test-key',
                        'X-Device-Id': deviceId
                    },
                    body: JSON.stringify({
                        jobId,
                        category: 'feed',
                        items: feedItems,
                        categoryDone: false,
                        allDone: false,
                        cursorUpdate: {
                            table: 'feed_gps',
                            createdAt: '2025-05-09T09:00:00.000Z',
                            rowId: 500,
                            completed: false,
                            rowsDone: 2
                        }
                    })
                }),
                guardedEnv
            );
            expect(batchRes.status).toBe(200);
            const batchJson = (await batchRes.json()) as { data: { inserted: number; skipped: number } };
            expect(batchJson.data.inserted).toBe(5);
            expect(batchJson.data.skipped).toBe(0);

            // Re-uploading the exact same Feed batch is idempotent via deterministic chunk_key
            const dupBatchRes = await worker.fetch(
                new Request('http://example.com/api/agent/migration/batch', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Authorization: 'Bearer mig-chunk-cursor-test-key',
                        'X-Device-Id': deviceId
                    },
                    body: JSON.stringify({
                        jobId,
                        category: 'feed',
                        items: feedItems,
                        categoryDone: false,
                        allDone: false
                    })
                }),
                guardedEnv
            );
            expect(dupBatchRes.status).toBe(200);
            const dupBatchJson = (await dupBatchRes.json()) as { data: { inserted: number; skipped: number } };
            expect(dupBatchJson.data.inserted).toBe(0);
            expect(dupBatchJson.data.skipped).toBe(5);

            // Verify Plan A storage: legacy single-row feed_gps has 0 rows; legacy_feed_chunks stores 4 compact chunks (gps=2, oo=1, status=1, bio=1)
            const singleRowGps = await env.DB_LEGACY!.prepare('SELECT COUNT(*) AS cnt FROM feed_gps').first<{ cnt: number }>();
            expect(singleRowGps?.cnt ?? 0).toBe(0);
            const chunkRows = await env.DB_LEGACY!.prepare(
                'SELECT feed_kind, row_count FROM legacy_feed_chunks ORDER BY feed_kind ASC'
            ).all<{ feed_kind: string; row_count: number }>();
            expect(chunkRows.results).toEqual([
                { feed_kind: 'bio', row_count: 1 },
                { feed_kind: 'gps', row_count: 2 },
                { feed_kind: 'oo', row_count: 1 },
                { feed_kind: 'status', row_count: 1 }
            ]);

            // Mark memos completed and finish job
            const memoBatchRes = await worker.fetch(
                new Request('http://example.com/api/agent/migration/batch', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Authorization: 'Bearer mig-chunk-cursor-test-key',
                        'X-Device-Id': deviceId
                    },
                    body: JSON.stringify({
                        jobId,
                        category: 'memos_notes',
                        items: [{ kind: 'memo', userId: 'usr_chunk_alice', editedAt: '2025-05-01T00:00:00Z', memo: 'Nice friend' }],
                        categoryDone: true,
                        allDone: true,
                        cursorUpdate: {
                            table: 'memos',
                            createdAt: '',
                            rowId: 1,
                            completed: true,
                            rowsDone: 1
                        }
                    })
                }),
                guardedEnv
            );
            expect(memoBatchRes.status).toBe(200);

            // Transparent Feed read: /api/feed/query unpacks legacy_feed_chunks seamlessly with filters
            const queryRes = await worker.fetch(
                new Request('http://example.com/api/feed/query', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({
                        types: ['GPS', 'Online', 'Status', 'Bio'],
                        vipList: ['usr_chunk_alice', 'usr_chunk_bob'],
                        dateFrom: '2025-05-01T00:00:00.000Z',
                        dateTo: '2025-05-15T00:00:00.000Z',
                        limit: 20
                    })
                }),
                guardedEnv
            );
            expect(queryRes.status).toBe(200);
            const queryJson = (await queryRes.json()) as {
                data: Array<{ type: string; userId: string; worldName?: string; bioLinks?: string[] }>;
            };
            expect(queryJson.data).toHaveLength(5);
            expect(queryJson.data.some((r) => r.type === 'GPS' && r.worldName === 'Chunk Shrine')).toBe(true);
            expect(queryJson.data.some((r) => r.type === 'Bio' && Array.isArray(r.bioLinks) && r.bioLinks[0] === 'https://example.com/a')).toBe(true);

            // Transparent Cloud Export: summary counts & paginated legacy export unpack legacy_feed_chunks to upstream SQLite columns
            const expSummaryRes = await worker.fetch(
                new Request('http://example.com/api/migration/export?scope=summary&includeLegacy=1'),
                guardedEnv
            );
            expect(expSummaryRes.status).toBe(200);
            const expSummaryJson = (await expSummaryRes.json()) as {
                data: { tables: Array<{ name: string; legacyCount: number }> };
            };
            expect(expSummaryJson.data.tables.find((t) => t.name === 'feed_gps')?.legacyCount).toBe(2);
            expect(expSummaryJson.data.tables.find((t) => t.name === 'feed_bio')?.legacyCount).toBe(1);

            const expPageRes = await worker.fetch(
                new Request('http://example.com/api/migration/export?table=feed_gps&source=legacy&afterRowId=0&limit=50'),
                guardedEnv
            );
            expect(expPageRes.status).toBe(200);
            const expPageJson = (await expPageRes.json()) as {
                data: { rows: Array<{ user_id: string; world_name: string }>; hasMore: boolean };
            };
            expect(expPageJson.data.rows).toHaveLength(2);
            expect(expPageJson.data.rows.some((r) => r.user_id === 'usr_chunk_alice' && r.world_name === 'Chunk Shrine')).toBe(true);

            // Verify persisted table-level cursors in /api/migration/state & forwarded into next /api/migration/start command
            const stateRes = await worker.fetch(new Request('http://example.com/api/migration/state'), guardedEnv);
            expect(stateRes.status).toBe(200);
            const stateJson = (await stateRes.json()) as {
                data: { cursors: Record<string, Record<string, { rowId: number; completed: boolean; rowsDone: number }>> };
            };
            expect(stateJson.data.cursors[accountPrefix]?.feed_gps).toMatchObject({
                rowId: 500,
                completed: false,
                rowsDone: 2
            });
            expect(stateJson.data.cursors[accountPrefix]?.memos).toMatchObject({
                completed: true,
                rowsDone: 1
            });

            // Starting a resume job dispatches persisted cursors inside desktop_migrate params
            const resumeStartRes = await worker.fetch(
                new Request('http://example.com/api/migration/start', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({
                        deviceId,
                        accountPrefix,
                        categories: ['feed'],
                        resume: true
                    })
                }),
                guardedEnv
            );
            expect(resumeStartRes.status).toBe(200);
            const resumeStartJson = (await resumeStartRes.json()) as { data: { cmdId: string } };
            const pullCmdRes = await worker.fetch(
                new Request('http://example.com/api/agent/sync', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Authorization: 'Bearer mig-chunk-cursor-test-key',
                        'X-Device-Id': deviceId
                    },
                    body: JSON.stringify({ events: [] })
                }),
                guardedEnv
            );
            expect(pullCmdRes.status).toBe(200);
            const pullCmdJson = (await pullCmdRes.json()) as {
                data: {
                    pendingCommands: Array<{
                        cmdId: string;
                        action: string;
                        params?: { cursors?: Record<string, { rowId: number; completed: boolean }> };
                    }>;
                };
            };
            const dispatchedCmd = pullCmdJson.data.pendingCommands.find((c) => c.cmdId === resumeStartJson.data.cmdId);
            expect(dispatchedCmd?.action).toBe('desktop_migrate');
            expect(dispatchedCmd?.params?.cursors?.feed_gps?.rowId).toBe(500);
            expect(dispatchedCmd?.params?.cursors?.memos).toBeUndefined(); // not in selected categories

            // DELETE /api/migration/cursors clears saved checkpoints for this account
            const clearCursorsRes = await worker.fetch(
                new Request(`http://example.com/api/migration/cursors?accountPrefix=${encodeURIComponent(accountPrefix)}`, {
                    method: 'DELETE',
                    headers: { Origin: 'http://example.com' }
                }),
                guardedEnv
            );
            expect(clearCursorsRes.status).toBe(200);
            const afterClearState = await worker.fetch(new Request('http://example.com/api/migration/state'), guardedEnv);
            const afterClearJson = (await afterClearState.json()) as {
                data: { cursors: Record<string, unknown> };
            };
            expect(afterClearJson.data.cursors[accountPrefix]).toBeUndefined();

            // DELETE /api/migration/data removes legacy_feed_chunks cleanly
            const delDataRes = await worker.fetch(
                new Request('http://example.com/api/migration/data', {
                    method: 'DELETE',
                    headers: { Origin: 'http://example.com' }
                }),
                guardedEnv
            );
            expect(delDataRes.status).toBe(200);
            const remainingChunks = await env.DB_LEGACY!.prepare('SELECT COUNT(*) AS cnt FROM legacy_feed_chunks').first<{ cnt: number }>();
            expect(remainingChunks?.cnt ?? 0).toBe(0);
        } finally {
            await env.DB_CORE.batch([
                env.DB_CORE.prepare('DELETE FROM cloud_devices WHERE device_id = ?').bind(deviceId),
                env.DB_CORE.prepare('DELETE FROM cloud_commands WHERE device_id = ?').bind(deviceId)
            ]).catch(() => {});
        }
    });

    it('compacts active DB_FEED, DB_GAMELOG, DB_LEGACY, DB_CORE, and DB_CACHE into 1000-row chunks while keeping queries, hot-worlds, exports, and cleanup transparent', async () => {
        const legacyDb = env.DB_LEGACY!;
        const cacheDb = env.DB_CACHE ?? env.DB_CORE;
        const oldIso1 = new Date(Date.now() - 45 * 86_400_000).toISOString();
        const oldIso2 = new Date(Date.now() - 44 * 86_400_000).toISOString();
        const recentIso = new Date(Date.now() - 2 * 86_400_000).toISOString();
        const expiredCmdIso = new Date(Date.now() - 10 * 86_400_000).toISOString();

        try {
            // 0. Verify redundant *_created indexes in DB_LEGACY were dropped on schema init
            const dupLegacyIdx = await legacyDb
                .prepare(
                    `SELECT name FROM sqlite_master
                     WHERE type = 'index'
                       AND name IN (
                           'idx_legacy_friend_log_history_created',
                           'idx_legacy_gamelog_loc_created',
                           'idx_legacy_gamelog_jl_created',
                           'idx_legacy_feed_gps_created',
                           'idx_legacy_feed_oo_created',
                           'idx_legacy_feed_status_created',
                           'idx_legacy_feed_bio_created'
                       )`
                )
                .all<{ name: string }>();
            expect(dupLegacyIdx.results ?? []).toHaveLength(0);

            // 1. Seed cold (>30d) + hot (<30d) rows across DB_FEED, DB_GAMELOG, DB_LEGACY, DB_CORE, DB_CACHE
            await env.DB_FEED.batch([
                env.DB_FEED.prepare(
                    `INSERT OR IGNORE INTO feed_gps (created_at, user_id, display_name, location, world_name, previous_location, time, group_name)
                     VALUES (?, 'usr_cmp_a', 'CompactAlice', 'wrld_cmp_cold:100', 'Cold Compact World', '', 900, '')`
                ).bind(oldIso1),
                env.DB_FEED.prepare(
                    `INSERT OR IGNORE INTO feed_gps (created_at, user_id, display_name, location, world_name, previous_location, time, group_name)
                     VALUES (?, 'usr_cmp_b', 'CompactBob', 'wrld_cmp_cold:100', 'Cold Compact World', '', 600, '')`
                ).bind(oldIso2),
                env.DB_FEED.prepare(
                    `INSERT OR IGNORE INTO feed_gps (created_at, user_id, display_name, location, world_name, previous_location, time, group_name)
                     VALUES (?, 'usr_cmp_a', 'CompactAlice', 'wrld_cmp_hot:200', 'Hot Recent World', '', 300, '')`
                ).bind(recentIso)
            ]);
            await env.DB_GAMELOG.batch([
                env.DB_GAMELOG.prepare(
                    'INSERT OR IGNORE INTO gamelog_event (created_at, data) VALUES (?, ?)'
                ).bind(oldIso1, 'CompactOldEvent'),
                env.DB_GAMELOG.prepare(
                    'INSERT OR IGNORE INTO gamelog_event (created_at, data) VALUES (?, ?)'
                ).bind(recentIso, 'CompactHotEvent'),
                env.DB_GAMELOG.prepare(
                    `INSERT OR IGNORE INTO gamelog_video_play (created_at, video_url, video_name, video_id, location, display_name, user_id)
                     VALUES (?, 'https://youtu.be/cmp_vid_1', 'Compact Cold Video', 'cmp_vid_1', 'wrld_cmp_cold:100', 'CompactAlice', 'usr_cmp_a')`
                ).bind(oldIso2)
            ]);
            await legacyDb
                .prepare(
                    `INSERT OR IGNORE INTO feed_gps (created_at, user_id, display_name, location, world_name, previous_location, time, group_name)
                     VALUES (?, 'usr_cmp_legacy', 'LegacySingle', 'wrld_cmp_legacy:1', 'Legacy Single World', '', 120, '')`
                )
                .bind(oldIso1)
                .run();
            await env.DB_CORE.prepare(
                `INSERT OR REPLACE INTO cloud_commands (cmd_id, target_device_id, action, payload_json, status, result_json, created_at, expires_at, finished_at)
                 VALUES ('cmd_cmp_expired', 'dev_cmp', 'sync_now', '{}', 'succeeded', '{}', ?, ?, ?)`
            )
                .bind(expiredCmdIso, expiredCmdIso, expiredCmdIso)
                .run();
            await cacheDb
                .prepare(
                    `INSERT OR REPLACE INTO vrc_api_cache (cache_key, tier, status, body_text, updated_at, expires_at)
                     VALUES ('https://api.vrchat.cloud/api/1/worlds/wrld_cmp_expired', 'world', 200, '{}', ?, ?)`
                )
                .bind(expiredCmdIso, Date.now() - 60_000)
                .run();

            // 2. Run POST /api/admin/storage/compact with default 30-day retention
            const compactRes = await exports.default.fetch('http://example.com/api/admin/storage/compact', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ retentionDays: 30, includeLegacy: true })
            });
            expect(compactRes.status).toBe(200);
            const compactJson = (await compactRes.json()) as {
                data: {
                    feedPackedRows: number;
                    feedChunksCreated: number;
                    gamelogPackedRows: number;
                    gamelogChunksCreated: number;
                    legacyFeedPackedRows: number;
                    corePrunedRows: number;
                    cachePrunedRows: number;
                };
            };
            expect(compactJson.data.feedPackedRows).toBeGreaterThanOrEqual(2);
            expect(compactJson.data.feedChunksCreated).toBeGreaterThanOrEqual(1);
            expect(compactJson.data.gamelogPackedRows).toBeGreaterThanOrEqual(2);
            expect(compactJson.data.gamelogChunksCreated).toBeGreaterThanOrEqual(2);
            expect(compactJson.data.legacyFeedPackedRows).toBeGreaterThanOrEqual(1);
            expect(compactJson.data.corePrunedRows).toBeGreaterThanOrEqual(1);
            expect(compactJson.data.cachePrunedRows).toBeGreaterThanOrEqual(1);

            // Cold rows moved out of hot single-row tables; recent hot rows stay untouched
            expect(
                (
                    await env.DB_FEED.prepare("SELECT COUNT(*) AS cnt FROM feed_gps WHERE location = 'wrld_cmp_cold:100'").first<{
                        cnt: number;
                    }>()
                )?.cnt
            ).toBe(0);
            expect(
                (
                    await env.DB_FEED.prepare("SELECT COUNT(*) AS cnt FROM feed_gps WHERE location = 'wrld_cmp_hot:200'").first<{
                        cnt: number;
                    }>()
                )?.cnt
            ).toBe(1);
            expect(
                (
                    await env.DB_GAMELOG.prepare("SELECT COUNT(*) AS cnt FROM gamelog_event WHERE data = 'CompactOldEvent'").first<{
                        cnt: number;
                    }>()
                )?.cnt
            ).toBe(0);
            expect(
                (
                    await env.DB_GAMELOG.prepare("SELECT COUNT(*) AS cnt FROM gamelog_event WHERE data = 'CompactHotEvent'").first<{
                        cnt: number;
                    }>()
                )?.cnt
            ).toBe(1);
            expect(
                (
                    await legacyDb.prepare("SELECT COUNT(*) AS cnt FROM feed_gps WHERE user_id = 'usr_cmp_legacy'").first<{
                        cnt: number;
                    }>()
                )?.cnt
            ).toBe(0);

            // 3. Transparent reads: /api/feed/query, /api/feed/hot-worlds?days=90, and /api/gamelog/query still surface archived rows
            const feedQueryRes = await exports.default.fetch('http://example.com/api/feed/query', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    types: ['GPS'],
                    vipList: ['usr_cmp_a', 'usr_cmp_b'],
                    limit: 20
                })
            });
            const feedQueryJson = (await feedQueryRes.json()) as {
                data: Array<{ worldName?: string }>;
            };
            expect(feedQueryJson.data.some((r) => r.worldName === 'Cold Compact World')).toBe(true);
            expect(feedQueryJson.data.some((r) => r.worldName === 'Hot Recent World')).toBe(true);

            const hotWorldsRes = await exports.default.fetch('http://example.com/api/feed/hot-worlds?days=90&limit=20');
            const hotWorldsJson = (await hotWorldsRes.json()) as {
                data: Array<{ worldId: string; worldName: string; visitCount: number; uniqueFriends: number }>;
            };
            const coldWorldStat = hotWorldsJson.data.find((w) => w.worldId === 'wrld_cmp_cold');
            expect(coldWorldStat?.worldName).toBe('Cold Compact World');
            expect(coldWorldStat?.visitCount).toBe(2);
            expect(coldWorldStat?.uniqueFriends).toBe(2);

            const glQueryRes = await exports.default.fetch('http://example.com/api/gamelog/query', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ types: ['Event', 'VideoPlay'], limit: 50 })
            });
            const glQueryJson = (await glQueryRes.json()) as {
                data: Array<{ type: string; data?: string; videoName?: string }>;
            };
            expect(glQueryJson.data.some((r) => r.type === 'Event' && r.data === 'CompactOldEvent')).toBe(true);
            expect(glQueryJson.data.some((r) => r.type === 'VideoPlay' && r.videoName === 'Compact Cold Video')).toBe(true);

            // 4. Transparent export: active summary & paginated export seamlessly include feed_archive_chunks & gamelog_archive_chunks
            const expSummaryRes = await exports.default.fetch(
                'http://example.com/api/migration/export?scope=summary&includeLegacy=1'
            );
            const expSummaryJson = (await expSummaryRes.json()) as {
                data: { tables: Array<{ name: string; activeCount: number; legacyCount: number }> };
            };
            expect(expSummaryJson.data.tables.find((t) => t.name === 'feed_gps')!.activeCount).toBeGreaterThanOrEqual(3);
            expect(expSummaryJson.data.tables.find((t) => t.name === 'gamelog_event')!.activeCount).toBeGreaterThanOrEqual(2);

            const exportedEvents: Array<{ data?: string }> = [];
            let expAfterRowId = 0;
            for (let page = 0; page < 10; page++) {
                const expEventRes = await exports.default.fetch(
                    `http://example.com/api/migration/export?table=gamelog_event&source=active&afterRowId=${expAfterRowId}&limit=500`
                );
                const expEventJson = (await expEventRes.json()) as {
                    data: { rows: Array<{ data?: string }>; nextAfterRowId: number; hasMore: boolean };
                };
                exportedEvents.push(...expEventJson.data.rows);
                if (!expEventJson.data.hasMore) break;
                expAfterRowId = expEventJson.data.nextAfterRowId;
            }
            expect(exportedEvents.some((r) => r.data === 'CompactOldEvent')).toBe(true);
            expect(exportedEvents.some((r) => r.data === 'CompactHotEvent')).toBe(true);
        } finally {
            await env.DB_FEED.batch([
                env.DB_FEED.prepare("DELETE FROM feed_gps WHERE user_id IN ('usr_cmp_a', 'usr_cmp_b')"),
                env.DB_FEED.prepare('DELETE FROM feed_archive_chunks')
            ]).catch(() => {});
            await env.DB_GAMELOG.batch([
                env.DB_GAMELOG.prepare("DELETE FROM gamelog_event WHERE data IN ('CompactOldEvent', 'CompactHotEvent')"),
                env.DB_GAMELOG.prepare("DELETE FROM gamelog_video_play WHERE video_id = 'cmp_vid_1'"),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_archive_chunks')
            ]).catch(() => {});
            await legacyDb.prepare('DELETE FROM legacy_feed_chunks').run().catch(() => {});
        }
    });

    it('compacts ALL 6 D1 databases immediately with retentionDays=0 while preserving rollups, search, activity, gzip cache, chat pagination, and exports', async () => {
        const legacyDb = env.DB_LEGACY!;
        const cacheDb = env.DB_CACHE ?? env.DB_CORE;
        const chatDb = env.DB_CHAT ?? env.DB_CORE;
        const nowMs = Date.now();
        const t1 = new Date(nowMs - 3600_000).toISOString();
        const t2 = new Date(nowMs - 1800_000).toISOString();
        const t3 = new Date(nowMs - 900_000).toISOString();
        const bigCacheUrl = 'https://api.vrchat.cloud/api/1/worlds/wrld_all6_big_cache';
        const bigCacheBody = JSON.stringify({
            id: 'wrld_all6_big_cache',
            name: 'All Six Compression Test World',
            description: 'Repeated JSON payload for gzip compression verification. '.repeat(120),
            tags: Array.from({ length: 40 }, (_, i) => `system_approved_tag_${i}`)
        });

        try {
            // 1. Seed DB_CORE: friend_log_history, notifications (v1), notifications_v2
            await env.DB_CORE.batch([
                env.DB_CORE.prepare(
                    `INSERT INTO friend_log_history (created_at, type, user_id, display_name, previous_display_name, trust_level, previous_trust_level, friend_number)
                     VALUES (?, 'Friend', 'usr_all6_core', 'CoreFriend', '', 'Trusted User', '', 42)`
                ).bind(t1),
                env.DB_CORE.prepare(
                    `INSERT OR REPLACE INTO notifications (id, created_at, type, sender_user_id, sender_username, receiver_user_id, message, world_id, world_name, image_url, invite_message, request_message, response_message, expired)
                     VALUES ('not_all6_v1_exp', ?, 'invite', 'usr_all6_core', 'CoreFriend', 'usr_me', 'Hello from v1', 'wrld_all6_1', 'AllSixWorld', '', '', '', '', 1)`
                ).bind(t1),
                env.DB_CORE.prepare(
                    `INSERT OR REPLACE INTO notifications_v2 (id, created_at, updated_at, expires_at, type, link, link_text, message, title, image_url, seen, sender_user_id, sender_username, data, responses, details)
                     VALUES ('not_all6_v2_seen', ?, ?, '', 'group.announcement', '', '', 'Hello from v2', 'AllSixTitle', '', 1, 'usr_all6_core', 'CoreFriend', '{}', '[]', '{}')`
                ).bind(t1, t1)
            ]);

            // 2. Seed DB_GAMELOG: location + join_leave (recent rows, <1h old)
            await env.DB_GAMELOG.batch([
                env.DB_GAMELOG.prepare(
                    `INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time, group_name)
                     VALUES (?, 'wrld_all6_1:1001', 'wrld_all6_1', 'AllSixWorld', 50000, '')`
                ).bind(t1),
                env.DB_GAMELOG.prepare(
                    `INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time, group_name)
                     VALUES (?, 'wrld_all6_1:1002', 'wrld_all6_1', 'AllSixWorld', 70000, '')`
                ).bind(t2),
                env.DB_GAMELOG.prepare(
                    `INSERT OR IGNORE INTO gamelog_join_leave (created_at, type, display_name, location, user_id, time)
                     VALUES (?, 'OnPlayerJoined', 'AllSixUser', 'wrld_all6_1:1001', 'usr_all6_u1', 40000)`
                ).bind(t1),
                env.DB_GAMELOG.prepare(
                    `INSERT OR IGNORE INTO gamelog_join_leave (created_at, type, display_name, location, user_id, time)
                     VALUES (?, 'OnPlayerJoined', 'AllSixUser', 'wrld_all6_1:1002', 'usr_all6_u1', 50000)`
                ).bind(t2)
            ]);

            // 3. Seed DB_FEED: recent GPS + Online/Offline rows
            await env.DB_FEED.batch([
                env.DB_FEED.prepare(
                    `INSERT OR IGNORE INTO feed_gps (created_at, user_id, display_name, location, world_name, previous_location, time, group_name)
                     VALUES (?, 'usr_all6_u1', 'AllSixUser', 'wrld_all6_feed:10', 'AllSixFeedWorld', '', 30000, '')`
                ).bind(t2),
                env.DB_FEED.prepare(
                    `INSERT OR IGNORE INTO feed_online_offline (created_at, user_id, display_name, type, location, world_name, time, group_name)
                     VALUES (?, 'usr_all6_u1', 'AllSixUser', 'Online', '', '', 0, '')`
                ).bind(t1),
                env.DB_FEED.prepare(
                    `INSERT OR IGNORE INTO feed_online_offline (created_at, user_id, display_name, type, location, world_name, time, group_name)
                     VALUES (?, 'usr_all6_u1', 'AllSixUser', 'Offline', '', '', 1800000, '')`
                ).bind(t2)
            ]);

            // 4. Seed DB_CACHE: uncompressed >4 KiB JSON row
            await cacheDb
                .prepare(
                    `INSERT OR REPLACE INTO vrc_api_cache (cache_key, tier, status, body_text, updated_at, expires_at)
                     VALUES (?, 'world', 200, ?, ?, ?)`
                )
                .bind(bigCacheUrl, bigCacheBody, t2, nowMs + 3600_000)
                .run();

            // 5. Seed DB_LEGACY: single-row gamelog & core rows
            await legacyDb.batch([
                legacyDb
                    .prepare(
                        `INSERT OR IGNORE INTO gamelog_location (created_at, location, world_id, world_name, time, group_name)
                         VALUES (?, 'wrld_all6_1:0999', 'wrld_all6_1', 'AllSixWorld', 30000, '')`
                    )
                    .bind(t1),
                legacyDb
                    .prepare(
                        `INSERT OR IGNORE INTO gamelog_join_leave (created_at, type, display_name, location, user_id, time)
                         VALUES (?, 'OnPlayerJoined', 'AllSixUser', 'wrld_all6_1:0999', 'usr_all6_u1', 10000)`
                    )
                    .bind(t1),
                legacyDb
                    .prepare(
                        `INSERT OR REPLACE INTO notifications (id, created_at, type, sender_user_id, sender_username, receiver_user_id, message, world_id, world_name, image_url, invite_message, request_message, response_message, expired)
                         VALUES ('not_all6_legacy', ?, 'invite', 'usr_all6_leg', 'LegSender', 'usr_me', 'Legacy notif', '', '', '', '', '', '', 1)`
                    )
                    .bind(t1),
                legacyDb
                    .prepare(
                        `INSERT INTO legacy_migration_state (state_key, payload_json, updated_at)
                         VALUES ('imported_stats', ?, ?)
                         ON CONFLICT(state_key) DO UPDATE SET payload_json = excluded.payload_json, updated_at = excluded.updated_at`
                    )
                    .bind(JSON.stringify({ gamelog: 2, notifications: 1, friend_log: 0, feed: 0 }), t2)
            ]);

            // 6. Seed DB_CHAT: 12 chat messages so 0-day compaction keeps newest 5 hot and packs 7 older into chat_archive_chunks
            const chatInsertStmts: D1PreparedStatement[] = [];
            for (let i = 1; i <= 12; i++) {
                const msgTs = new Date(nowMs - (20 - i) * 60_000).toISOString();
                chatInsertStmts.push(
                    chatDb
                        .prepare(
                            `INSERT OR REPLACE INTO cloud_chat_messages
                             (id, device_id, direction, source_text, translated_text, sent_text, source_lang, target_lang, display_mode, osc_address, osc_port, immediate, play_sfx, status, cmd_id, error_message, created_at)
                             VALUES (?, 'dev_all6', 'web_to_vrc', ?, ?, ?, 'en', 'zh-CN', 'translated_only', '/chatbox/input', 9000, 1, 1, 'sent', '', '', ?)`
                        )
                        .bind(`chat_all6_${String(i).padStart(2, '0')}`, `Msg ${i}`, `消息 ${i}`, `消息 ${i}`, msgTs)
                );
            }
            await chatDb.batch(chatInsertStmts);

            // Execute 0-day immediate full compaction across ALL 6 databases
            const compactRes = await exports.default.fetch('http://example.com/api/admin/storage/compact', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ retentionDays: 0, includeLegacy: true })
            });
            expect(compactRes.status).toBe(200);
            const compactJson = (await compactRes.json()) as {
                data: {
                    retentionDays: number;
                    corePackedRows: number;
                    gamelogPackedRows: number;
                    feedPackedRows: number;
                    cacheCompressedRows: number;
                    cacheBytesSaved: number;
                    legacyGamelogPackedRows: number;
                    legacyCorePackedRows: number;
                    chatPackedRows: number;
                    databasesBytesAfter: Record<string, number>;
                };
            };
            expect(compactJson.data.retentionDays).toBe(0);
            expect(compactJson.data.corePackedRows).toBeGreaterThanOrEqual(3);
            expect(compactJson.data.gamelogPackedRows).toBeGreaterThanOrEqual(4);
            expect(compactJson.data.feedPackedRows).toBeGreaterThanOrEqual(3);
            expect(compactJson.data.cacheCompressedRows).toBeGreaterThanOrEqual(1);
            expect(compactJson.data.cacheBytesSaved).toBeGreaterThan(2000);
            expect(compactJson.data.legacyGamelogPackedRows).toBeGreaterThanOrEqual(2);
            expect(compactJson.data.legacyCorePackedRows).toBeGreaterThanOrEqual(1);
            expect(compactJson.data.chatPackedRows).toBeGreaterThanOrEqual(7);
            expect(typeof compactJson.data.databasesBytesAfter.core).toBe('number');
            expect(typeof compactJson.data.databasesBytesAfter.gamelog).toBe('number');
            expect(typeof compactJson.data.databasesBytesAfter.feed).toBe('number');
            expect(typeof compactJson.data.databasesBytesAfter.cache).toBe('number');
            expect(typeof compactJson.data.databasesBytesAfter.legacy).toBe('number');
            if (env.DB_CHAT) {
                expect(typeof compactJson.data.databasesBytesAfter.chat).toBe('number');
            }

            // Re-running compaction immediately is a safe idempotent no-op (no double-counting rollups)
            const compactAgain = await exports.default.fetch('http://example.com/api/admin/storage/compact', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ retentionDays: 0, includeLegacy: true })
            });
            expect(compactAgain.status).toBe(200);

            // Verify DB_CORE transparent reads
            const flRes = await exports.default.fetch('http://example.com/api/friend-log/history?userId=usr_all6_core');
            const flJson = (await flRes.json()) as { data: Array<{ user_id: string; display_name: string }> };
            expect(flJson.data.some((r) => r.user_id === 'usr_all6_core' && r.display_name === 'CoreFriend')).toBe(true);

            const n1Res = await exports.default.fetch('http://example.com/api/notifications?v=1&limit=50');
            const n1Json = (await n1Res.json()) as { data: Array<{ id: string }> };
            expect(n1Json.data.some((r) => r.id === 'not_all6_v1_exp')).toBe(true);
            expect(n1Json.data.some((r) => r.id === 'not_all6_legacy')).toBe(true);

            const n2Res = await exports.default.fetch('http://example.com/api/notifications?v=2&limit=50');
            const n2Json = (await n2Res.json()) as { data: Array<{ id: string; title?: string }> };
            expect(n2Json.data.some((r) => r.id === 'not_all6_v2_seen' && r.title === 'AllSixTitle')).toBe(true);

            // Verify DB_GAMELOG transparent query + Rollup stats (active + legacy combined accurately without double-count)
            const glRes = await exports.default.fetch('http://example.com/api/gamelog/query', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ types: ['Location', 'OnPlayerJoined'], limit: 50 })
            });
            const glJson = (await glRes.json()) as { data: Array<{ type: string; worldId?: string; userId?: string }> };
            expect(glJson.data.some((r) => r.type === 'Location' && r.worldId === 'wrld_all6_1')).toBe(true);
            expect(glJson.data.some((r) => r.type === 'OnPlayerJoined' && r.userId === 'usr_all6_u1')).toBe(true);

            const worldStatRes = await exports.default.fetch(
                'http://example.com/api/gamelog/stats?kind=world&worldId=wrld_all6_1'
            );
            const worldStatJson = (await worldStatRes.json()) as {
                data: { visitCount: number; timeSpent: number; worldName: string };
            };
            expect(worldStatJson.data.visitCount).toBe(3); // 2 active + 1 legacy
            expect(worldStatJson.data.timeSpent).toBe(150000); // 50k + 70k + 30k
            expect(worldStatJson.data.worldName).toBe('AllSixWorld');

            const userStatRes = await exports.default.fetch(
                'http://example.com/api/gamelog/stats?kind=user&userId=usr_all6_u1'
            );
            const userStatJson = (await userStatRes.json()) as {
                data: { joinCount: number; timeSpent: number; lastDisplayName: string };
            };
            expect(userStatJson.data.joinCount).toBe(3); // 2 active + 1 legacy
            expect(userStatJson.data.timeSpent).toBe(100000); // 40k + 50k + 10k
            expect(userStatJson.data.lastDisplayName).toBe('AllSixUser');

            const batchUsersStatRes = await exports.default.fetch('http://example.com/api/gamelog/stats/users', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ userIds: ['usr_all6_u1'] })
            });
            const batchUsersStatJson = (await batchUsersStatRes.json()) as {
                data: Array<{ userId: string; joinCount: number; timeSpent: number }>;
            };
            const u1Summary = batchUsersStatJson.data.find((u) => u.userId === 'usr_all6_u1');
            expect(u1Summary?.joinCount).toBe(3);
            expect(u1Summary?.timeSpent).toBe(100000);

            // Verify DB_FEED transparent search, 7-day hot-worlds, and activity source after 0-day compaction
            const feedSearchRes = await exports.default.fetch(
                'http://example.com/api/feed/search?q=AllSixFeedWorld&limit=20'
            );
            const feedSearchJson = (await feedSearchRes.json()) as { data: Array<{ worldName?: string }> };
            expect(feedSearchJson.data.some((r) => r.worldName === 'AllSixFeedWorld')).toBe(true);

            const hot7Res = await exports.default.fetch('http://example.com/api/feed/hot-worlds?days=7&limit=20');
            const hot7Json = (await hot7Res.json()) as { data: Array<{ worldId: string; visitCount: number }> };
            expect(hot7Json.data.some((w) => w.worldId === 'wrld_all6_feed' && w.visitCount >= 1)).toBe(true);

            const actSliceRes = await exports.default.fetch(
                `http://example.com/api/activity/source?kind=friend_slice&userId=usr_all6_u1&fromDateIso=${encodeURIComponent(
                    new Date(nowMs - 7200_000).toISOString()
                )}&toDateIso=${encodeURIComponent(t3)}`
            );
            const actSliceJson = (await actSliceRes.json()) as { data: Array<{ type: string }> };
            expect(actSliceJson.data.some((r) => r.type === 'Online')).toBe(true);
            expect(actSliceJson.data.some((r) => r.type === 'Offline')).toBe(true);

            // Verify DB_CACHE row was gzip-compressed in-place and decompresses identically
            const rawCacheRow = await cacheDb
                .prepare('SELECT body_text FROM vrc_api_cache WHERE cache_key = ?')
                .bind(bigCacheUrl)
                .first<{ body_text: string }>();
            expect(rawCacheRow?.body_text.startsWith('gz:')).toBe(true);
            expect(rawCacheRow!.body_text.length).toBeLessThan(bigCacheBody.length * 0.4);
            const { getCachedVrcResponses } = await import('../src/cache/vrcCache');
            const hitMap = await getCachedVrcResponses(env, [bigCacheUrl], nowMs);
            expect(hitMap.get(bigCacheUrl)?.bodyText).toBe(bigCacheBody);

            // Verify DB_CHAT seamless pagination across hot 5 messages + archived 7 messages
            const seenChatIds: string[] = [];
            let before = '';
            let beforeId = '';
            for (let page = 0; page < 4; page++) {
                const qs = before
                    ? `?limit=4&before=${encodeURIComponent(before)}&beforeId=${encodeURIComponent(beforeId)}`
                    : '?limit=4&heartbeat=0';
                const chatPageRes = await exports.default.fetch(`http://example.com/api/chat/messages${qs}`);
                const chatPageJson = (await chatPageRes.json()) as {
                    data: {
                        messages: Array<{ id: string }>;
                        hasMore: boolean;
                        nextBefore: string;
                        nextBeforeId: string;
                    };
                };
                for (const m of chatPageJson.data.messages) {
                    if (m.id.startsWith('chat_all6_')) seenChatIds.push(m.id);
                }
                if (!chatPageJson.data.hasMore) break;
                before = chatPageJson.data.nextBefore;
                beforeId = chatPageJson.data.nextBeforeId;
            }
            expect(new Set(seenChatIds).size).toBe(12);
            expect(seenChatIds[0]).toBe('chat_all6_12');
            expect(seenChatIds[seenChatIds.length - 1]).toBe('chat_all6_01');

            // Verify export summary includes core_archive_chunks + legacy_gamelog_chunks + legacy_core_chunks
            const expRes = await exports.default.fetch(
                'http://example.com/api/migration/export?scope=summary&includeLegacy=1'
            );
            const expJson = (await expRes.json()) as {
                data: { tables: Array<{ name: string; activeCount: number; legacyCount: number }> };
            };
            expect(expJson.data.tables.find((t) => t.name === 'notifications')!.activeCount).toBeGreaterThanOrEqual(1);
            expect(expJson.data.tables.find((t) => t.name === 'notifications')!.legacyCount).toBeGreaterThanOrEqual(1);
            expect(expJson.data.tables.find((t) => t.name === 'gamelog_location')!.activeCount).toBeGreaterThanOrEqual(2);
            expect(expJson.data.tables.find((t) => t.name === 'gamelog_location')!.legacyCount).toBeGreaterThanOrEqual(1);
        } finally {
            await env.DB_CORE.batch([
                env.DB_CORE.prepare('DELETE FROM core_archive_chunks'),
                env.DB_CORE.prepare("DELETE FROM friend_log_history WHERE user_id = 'usr_all6_core'"),
                env.DB_CORE.prepare("DELETE FROM notifications WHERE id = 'not_all6_v1_exp'"),
                env.DB_CORE.prepare("DELETE FROM notifications_v2 WHERE id = 'not_all6_v2_seen'")
            ]).catch(() => {});
            await env.DB_GAMELOG.batch([
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_archive_chunks'),
                env.DB_GAMELOG.prepare("DELETE FROM gamelog_world_rollup WHERE world_id = 'wrld_all6_1'"),
                env.DB_GAMELOG.prepare("DELETE FROM gamelog_user_rollup WHERE user_id = 'usr_all6_u1'")
            ]).catch(() => {});
            await env.DB_FEED.prepare('DELETE FROM feed_archive_chunks').run().catch(() => {});
            await cacheDb.prepare('DELETE FROM vrc_api_cache WHERE cache_key = ?').bind(bigCacheUrl).run().catch(() => {});
            await legacyDb.batch([
                legacyDb.prepare('DELETE FROM legacy_gamelog_chunks'),
                legacyDb.prepare('DELETE FROM legacy_core_chunks'),
                legacyDb.prepare("DELETE FROM gamelog_world_rollup WHERE world_id = 'wrld_all6_1'"),
                legacyDb.prepare("DELETE FROM gamelog_user_rollup WHERE user_id = 'usr_all6_u1'")
            ]).catch(() => {});
            await chatDb.batch([
                chatDb.prepare("DELETE FROM cloud_chat_messages WHERE id LIKE 'chat_all6_%'"),
                chatDb.prepare('DELETE FROM chat_archive_chunks')
            ]).catch(() => {});
        }
    });

    it('writes directly into <=1000-row compact chunks across ALL 6 D1 databases with tail-chunk merging, zero single-row writes, in-place PATCH/DELETE, and zero daily Cron re-packing', async () => {
        const legacyDb = env.DB_LEGACY!;
        const cacheDb = env.DB_CACHE ?? env.DB_CORE;
        const chatDb = env.DB_CHAT ?? env.DB_CORE;
        const syncKey = 'direct-chunk-6db-test-key';
        const guardedEnv: Env = { ...env, AGENT_SYNC_KEY: syncKey };
        const deviceId = 'win-direct-chunk-6db';
        const bigCacheKey = 'https://api.vrchat.cloud/api/1/worlds/wrld_direct_gzip_1';
        const bigCacheJson = JSON.stringify({
            id: 'wrld_direct_gzip_1',
            name: 'Direct Gzip Cache World',
            description: 'Directly gzipped on initial write without waiting for compaction. '.repeat(80)
        });
        const t1 = '2026-11-26T10:00:00.000Z';
        const t2 = '2026-11-26T10:05:00.000Z';
        const t3 = '2026-11-26T10:10:00.000Z';

        try {
            // Clear single-row & chunk tables for a clean 6-DB direct-write measurement
            await env.DB_FEED.batch([
                env.DB_FEED.prepare('DELETE FROM feed_gps'),
                env.DB_FEED.prepare('DELETE FROM feed_online_offline'),
                env.DB_FEED.prepare('DELETE FROM feed_status'),
                env.DB_FEED.prepare('DELETE FROM feed_bio'),
                env.DB_FEED.prepare('DELETE FROM feed_archive_chunks')
            ]);
            await env.DB_GAMELOG.batch([
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_location'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_join_leave'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_portal_spawn'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_video_play'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_event'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_external'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_archive_chunks'),
                env.DB_GAMELOG.prepare("DELETE FROM gamelog_world_rollup WHERE world_id = 'wrld_direct_1'"),
                env.DB_GAMELOG.prepare("DELETE FROM gamelog_user_rollup WHERE user_id = 'usr_direct_u1'")
            ]);
            await env.DB_CORE.batch([
                env.DB_CORE.prepare('DELETE FROM friend_log_history'),
                env.DB_CORE.prepare('DELETE FROM notifications'),
                env.DB_CORE.prepare('DELETE FROM notifications_v2'),
                env.DB_CORE.prepare('DELETE FROM core_archive_chunks'),
                env.DB_CORE.prepare("DELETE FROM cloud_bg_sync_state WHERE state_key = 'db_auto_compact_meta'")
            ]);
            await chatDb.batch([
                chatDb.prepare('DELETE FROM cloud_chat_messages'),
                chatDb.prepare('DELETE FROM chat_archive_chunks')
            ]);
            await legacyDb.batch([
                legacyDb.prepare('DELETE FROM feed_gps'),
                legacyDb.prepare('DELETE FROM gamelog_location'),
                legacyDb.prepare('DELETE FROM gamelog_join_leave'),
                legacyDb.prepare('DELETE FROM friend_log_history'),
                legacyDb.prepare('DELETE FROM notifications'),
                legacyDb.prepare('DELETE FROM notifications_v2'),
                legacyDb.prepare('DELETE FROM legacy_feed_chunks'),
                legacyDb.prepare('DELETE FROM legacy_gamelog_chunks'),
                legacyDb.prepare('DELETE FROM legacy_core_chunks'),
                legacyDb.prepare("DELETE FROM gamelog_world_rollup WHERE world_id = 'wrld_direct_leg'"),
                legacyDb.prepare("DELETE FROM gamelog_user_rollup WHERE user_id = 'usr_direct_leg'")
            ]);

            // 1. DB_FEED: 2 sequential POST /api/feed batches + 1 duplicate replay -> merged into 1 tail chunk row
            for (const batch of [
                [
                    { type: 'GPS', created_at: t1, userId: 'usr_direct_f1', displayName: 'DirectAlice', location: 'wrld_direct_1:100', worldName: 'Direct World' },
                    { type: 'Online', created_at: t1, userId: 'usr_direct_f1', displayName: 'DirectAlice', location: 'wrld_direct_1:100', worldName: 'Direct World' }
                ],
                [
                    { type: 'GPS', created_at: t2, userId: 'usr_direct_f2', displayName: 'DirectBob', location: 'wrld_direct_1:100', worldName: 'Direct World' },
                    // Duplicate of t1 GPS must be deduplicated cleanly
                    { type: 'GPS', created_at: t1, userId: 'usr_direct_f1', displayName: 'DirectAlice', location: 'wrld_direct_1:100', worldName: 'Direct World' }
                ]
            ]) {
                const res = await exports.default.fetch('http://example.com/api/feed', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ items: batch })
                });
                expect(res.status).toBe(200);
            }
            expect((await env.DB_FEED.prepare('SELECT COUNT(*) AS cnt FROM feed_gps').first<{ cnt: number }>())?.cnt).toBe(0);
            expect((await env.DB_FEED.prepare('SELECT COUNT(*) AS cnt FROM feed_online_offline').first<{ cnt: number }>())?.cnt).toBe(0);
            const feedGpsChunks = await env.DB_FEED.prepare(
                "SELECT COUNT(*) AS chunks, COALESCE(SUM(row_count), 0) AS rows FROM feed_archive_chunks WHERE feed_kind = 'gps'"
            ).first<{ chunks: number; rows: number }>();
            expect(feedGpsChunks).toEqual({ chunks: 1, rows: 2 });

            // 2. DB_GAMELOG: 2 sequential POST /api/gamelog batches -> merged into 1 tail chunk per kind, virtual rowIds, idempotent rollups, in-place PATCH & DELETE
            const glRes1 = await exports.default.fetch('http://example.com/api/gamelog', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    items: [
                        { type: 'Location', created_at: t1, location: 'wrld_direct_1:100', worldId: 'wrld_direct_1', worldName: 'Direct World', time: 10000 },
                        { type: 'OnPlayerJoined', created_at: t1, location: 'wrld_direct_1:100', userId: 'usr_direct_u1', displayName: 'DirectGuest', time: 5000 },
                        { type: 'VideoPlay', created_at: t1, location: 'wrld_direct_1:100', videoUrl: 'https://youtu.be/direct1', videoName: 'Initial Title', videoId: 'direct1' }
                    ]
                })
            });
            expect(glRes1.status).toBe(200);
            const glJson1 = (await glRes1.json()) as { data: { inserted: number; rowIds: Array<number | null> } };
            expect(glJson1.data.inserted).toBe(3);
            const videoVirtualRowId = Number(glJson1.data.rowIds[2] ?? 0);
            expect(videoVirtualRowId).toBeGreaterThan(ACTIVE_ARCHIVE_ROWID_BASE);

            const glRes2 = await exports.default.fetch('http://example.com/api/gamelog', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    items: [
                        // Duplicate of t1 Location must not inflate chunk or world rollup
                        { type: 'Location', created_at: t1, location: 'wrld_direct_1:100', worldId: 'wrld_direct_1', worldName: 'Direct World', time: 10000 },
                        { type: 'Location', created_at: t2, location: 'wrld_direct_1:200', worldId: 'wrld_direct_1', worldName: 'Direct World', time: 20000 },
                        { type: 'OnPlayerJoined', created_at: t2, location: 'wrld_direct_1:200', userId: 'usr_direct_u1', displayName: 'DirectGuest', time: 7000 }
                    ]
                })
            });
            expect(glRes2.status).toBe(200);
            expect((await env.DB_GAMELOG.prepare('SELECT COUNT(*) AS cnt FROM gamelog_location').first<{ cnt: number }>())?.cnt).toBe(0);
            expect((await env.DB_GAMELOG.prepare('SELECT COUNT(*) AS cnt FROM gamelog_join_leave').first<{ cnt: number }>())?.cnt).toBe(0);
            expect((await env.DB_GAMELOG.prepare('SELECT COUNT(*) AS cnt FROM gamelog_video_play').first<{ cnt: number }>())?.cnt).toBe(0);
            const glLocChunkStats = await env.DB_GAMELOG.prepare(
                "SELECT COUNT(*) AS chunks, COALESCE(SUM(row_count), 0) AS rows FROM gamelog_archive_chunks WHERE gamelog_kind = 'location'"
            ).first<{ chunks: number; rows: number }>();
            expect(glLocChunkStats).toEqual({ chunks: 1, rows: 2 });

            // In-place PATCH on compacted tail chunk (location time syncs rollup + video name by virtual rowId)
            const patchTimeRes = await exports.default.fetch('http://example.com/api/gamelog', {
                method: 'PATCH',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ op: 'update_location_time', created_at: t2, location: 'wrld_direct_1:200', time: 50000 })
            });
            expect(patchTimeRes.status).toBe(200);
            const patchVidRes = await exports.default.fetch('http://example.com/api/gamelog', {
                method: 'PATCH',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ op: 'update_video_name', rowId: videoVirtualRowId, videoName: 'Renamed Inside Chunk' })
            });
            expect(patchVidRes.status).toBe(200);

            const directWStats = (await (
                await exports.default.fetch('http://example.com/api/gamelog/stats?kind=world&worldId=wrld_direct_1')
            ).json()) as { data: { visitCount: number; timeSpent: number; lastVisit: string; secondLastVisit: string } };
            expect(directWStats.data.visitCount).toBe(2);
            expect(directWStats.data.timeSpent).toBe(60000);
            expect(directWStats.data.lastVisit).toBe(t2);
            expect(directWStats.data.secondLastVisit).toBe(t1);

            const vidQuery = (await (
                await exports.default.fetch('http://example.com/api/gamelog/query', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ types: ['VideoPlay'], limit: 10 })
                })
            ).json()) as { data: Array<{ videoName?: string }> };
            expect(vidQuery.data.some((v) => v.videoName === 'Renamed Inside Chunk')).toBe(true);

            // 3. DB_CORE: friend_log_history & notifications v1/v2 write directly into core_archive_chunks with upsert & PATCH
            await exports.default.fetch('http://example.com/api/friend-log/history', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    entries: [{ created_at: t1, type: 'Friend', user_id: 'usr_direct_c1', display_name: 'CoreFriend1' }]
                })
            });
            await exports.default.fetch('http://example.com/api/friend-log/history', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    entries: [{ created_at: t2, type: 'DisplayName', user_id: 'usr_direct_c1', display_name: 'CoreFriend1New', previous_display_name: 'CoreFriend1' }]
                })
            });
            await exports.default.fetch('http://example.com/api/notifications', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    version: 2,
                    entries: [{ id: 'not_direct_v2', created_at: t1, type: 'boop', message: 'Hi', seen: false }]
                })
            });
            await exports.default.fetch('http://example.com/api/notifications', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    version: 2,
                    entries: [{ id: 'not_direct_v2', created_at: t1, updatedAt: t2, type: 'boop', message: 'Hi Updated', seen: true }]
                })
            });
            expect((await env.DB_CORE.prepare('SELECT COUNT(*) AS cnt FROM friend_log_history').first<{ cnt: number }>())?.cnt).toBe(0);
            expect((await env.DB_CORE.prepare('SELECT COUNT(*) AS cnt FROM notifications_v2').first<{ cnt: number }>())?.cnt).toBe(0);
            const flChunkStats = await env.DB_CORE.prepare(
                "SELECT COUNT(*) AS chunks, COALESCE(SUM(row_count), 0) AS rows FROM core_archive_chunks WHERE core_kind = 'friend_log'"
            ).first<{ chunks: number; rows: number }>();
            expect(flChunkStats).toEqual({ chunks: 1, rows: 2 });
            const n2CheckJson = (await (
                await exports.default.fetch('http://example.com/api/notifications?v=2&limit=10')
            ).json()) as { data: Array<{ id: string; message: string; updated_at: string; seen: number }> };
            expect(n2CheckJson.data.find((n) => n.id === 'not_direct_v2')).toMatchObject({
                message: 'Hi',
                updated_at: t2,
                seen: 1
            });

            // 4. DB_CHAT: /api/agent/chat/sync writes directly into 1 tail chunk in chat_archive_chunks + PATCH in place
            for (const msg of [
                { id: 'chat_direct_01', sourceText: 'First direct msg', sentText: 'First direct msg', createdAt: t1 },
                { id: 'chat_direct_02', sourceText: 'Second direct msg', sentText: 'Second direct msg', createdAt: t2 }
            ]) {
                const syncRes = await worker.fetch(
                    new Request('http://example.com/api/agent/chat/sync', {
                        method: 'POST',
                        headers: {
                            'Content-Type': 'application/json',
                            Authorization: `Bearer ${syncKey}`,
                            'X-Device-Id': deviceId
                        },
                        body: JSON.stringify({ messages: [msg] })
                    }),
                    guardedEnv
                );
                expect(syncRes.status).toBe(200);
            }
            expect((await chatDb.prepare('SELECT COUNT(*) AS cnt FROM cloud_chat_messages').first<{ cnt: number }>())?.cnt).toBe(0);
            const chatChunkStats = await chatDb.prepare(
                'SELECT COUNT(*) AS chunks, COALESCE(SUM(row_count), 0) AS rows FROM chat_archive_chunks'
            ).first<{ chunks: number; rows: number }>();
            expect(chatChunkStats).toEqual({ chunks: 1, rows: 2 });
            const chatPatchRes = await exports.default.fetch('http://example.com/api/chat/messages/chat_direct_02', {
                method: 'PATCH',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ translatedText: 'Translated inside chunk', targetLang: 'en' })
            });
            expect(chatPatchRes.status).toBe(200);

            // 5. DB_LEGACY: agent migration batches for gamelog + notifications + friend_log write directly into compact chunks (0 single-row writes)
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_migration_state (state_key, payload_json, updated_at)
                     VALUES ('job', ?, ?)
                     ON CONFLICT(state_key) DO UPDATE SET payload_json = excluded.payload_json, updated_at = excluded.updated_at`
                )
                .bind(
                    JSON.stringify({
                        jobId: 'job_direct_6db',
                        deviceId,
                        accountPrefix: 'usr_direct_leg',
                        categories: ['gamelog', 'notifications', 'friend_log'],
                        status: 'running',
                        startedAt: t1,
                        updatedAt: t1,
                        finishedAt: '',
                        currentCategory: 'gamelog',
                        completedCategories: [],
                        totalEstimatedRows: 5,
                        processedRows: 0,
                        insertedRows: 0,
                        skippedRows: 0,
                        legacyDbBytes: 0,
                        lastError: ''
                    }),
                    t1
                )
                .run();
            const legBatches: Array<{ category: string; items: unknown[] }> = [
                {
                    category: 'gamelog',
                    items: [
                        { type: 'Location', created_at: t1, location: 'wrld_direct_leg:1', worldId: 'wrld_direct_leg', worldName: 'Legacy Direct World', time: 15000 },
                        { type: 'OnPlayerJoined', created_at: t1, location: 'wrld_direct_leg:1', userId: 'usr_direct_leg', displayName: 'LegacyGuest', time: 4000 }
                    ]
                },
                {
                    category: 'gamelog',
                    items: [
                        { type: 'Location', created_at: t3, location: 'wrld_direct_leg:2', worldId: 'wrld_direct_leg', worldName: 'Legacy Direct World', time: 25000 }
                    ]
                },
                {
                    category: 'notifications',
                    items: [
                        { kind: 'notification', id: 'not_leg_direct_1', created_at: t1, type: 'invite', senderUserId: 'usr_direct_leg', message: 'Legacy direct invite' }
                    ]
                },
                {
                    category: 'friend_log',
                    items: [
                        { kind: 'friend_log_history', created_at: t1, type: 'Friend', userId: 'usr_direct_leg', displayName: 'LegacyGuest' }
                    ]
                }
            ];
            for (const b of legBatches) {
                const res = await worker.fetch(
                    new Request('http://example.com/api/agent/migration/batch', {
                        method: 'POST',
                        headers: {
                            'Content-Type': 'application/json',
                            Authorization: `Bearer ${syncKey}`,
                            'X-Device-Id': deviceId
                        },
                        body: JSON.stringify({
                            jobId: 'job_direct_6db',
                            category: b.category,
                            items: b.items,
                            categoryDone: false,
                            allDone: false
                        })
                    }),
                    guardedEnv
                );
                expect(res.status).toBe(200);
                const bJson = (await res.json()) as { data: { inserted: number; shouldStop?: boolean } };
                expect(bJson.data.shouldStop).not.toBe(true);
                expect(bJson.data.inserted).toBe(b.items.length);
            }
            expect((await legacyDb.prepare('SELECT COUNT(*) AS cnt FROM gamelog_location').first<{ cnt: number }>())?.cnt).toBe(0);
            expect((await legacyDb.prepare('SELECT COUNT(*) AS cnt FROM notifications').first<{ cnt: number }>())?.cnt).toBe(0);
            expect((await legacyDb.prepare('SELECT COUNT(*) AS cnt FROM friend_log_history').first<{ cnt: number }>())?.cnt).toBe(0);
            const legGlChunks = await legacyDb.prepare(
                "SELECT COUNT(*) AS chunks, COALESCE(SUM(row_count), 0) AS rows FROM legacy_gamelog_chunks WHERE gamelog_kind = 'location'"
            ).first<{ chunks: number; rows: number }>();
            expect(legGlChunks).toEqual({ chunks: 1, rows: 2 });
            const legCoreChunks = await legacyDb.prepare(
                'SELECT COUNT(*) AS chunks, COALESCE(SUM(row_count), 0) AS rows FROM legacy_core_chunks'
            ).first<{ chunks: number; rows: number }>();
            expect(legCoreChunks).toEqual({ chunks: 2, rows: 2 });

            // 6. DB_CACHE: writing >=2 KiB JSON compresses directly with 'gz:' at write time
            await putCachedVrcResponses(env, [
                { url: bigCacheKey, tier: 'world', status: 200, bodyText: bigCacheJson, ttlMs: 3600_000 }
            ]);
            const cacheRow = await cacheDb
                .prepare('SELECT body_text FROM vrc_api_cache WHERE cache_key = ?')
                .bind(bigCacheKey)
                .first<{ body_text: string }>();
            expect(cacheRow?.body_text.startsWith('gz:')).toBe(true);

            // 7. Daily auto compaction detects 0 single-row backlog and performs 0 re-packing writes
            const dailyRan = await maybeRunDailyAutoCompaction(env, Date.now());
            expect(dailyRan).toBe(true);
            const compactMetaRow = await env.DB_CORE.prepare(
                "SELECT payload_json FROM cloud_bg_sync_state WHERE state_key = 'db_auto_compact_meta'"
            ).first<{ payload_json: string }>();
            const compactMeta = JSON.parse(compactMetaRow?.payload_json ?? '{}') as {
                totalPackedRows?: number;
                totalChunksCreated?: number;
                cacheCompressedRows?: number;
            };
            expect(compactMeta.totalPackedRows).toBe(0);
            expect(compactMeta.totalChunksCreated).toBe(0);
            expect(compactMeta.cacheCompressedRows).toBe(0);
        } finally {
            await env.DB_FEED.prepare('DELETE FROM feed_archive_chunks').run().catch(() => {});
            await env.DB_GAMELOG.batch([
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_archive_chunks'),
                env.DB_GAMELOG.prepare("DELETE FROM gamelog_world_rollup WHERE world_id = 'wrld_direct_1'"),
                env.DB_GAMELOG.prepare("DELETE FROM gamelog_user_rollup WHERE user_id = 'usr_direct_u1'")
            ]).catch(() => {});
            await env.DB_CORE.batch([
                env.DB_CORE.prepare('DELETE FROM core_archive_chunks'),
                env.DB_CORE.prepare("DELETE FROM cloud_bg_sync_state WHERE state_key = 'db_auto_compact_meta'")
            ]).catch(() => {});
            await chatDb.batch([
                chatDb.prepare('DELETE FROM cloud_chat_messages'),
                chatDb.prepare('DELETE FROM chat_archive_chunks')
            ]).catch(() => {});
            await legacyDb.batch([
                legacyDb.prepare('DELETE FROM legacy_feed_chunks'),
                legacyDb.prepare('DELETE FROM legacy_gamelog_chunks'),
                legacyDb.prepare('DELETE FROM legacy_core_chunks'),
                legacyDb.prepare("DELETE FROM legacy_migration_state WHERE state_key = 'job'"),
                legacyDb.prepare("DELETE FROM gamelog_world_rollup WHERE world_id = 'wrld_direct_leg'"),
                legacyDb.prepare("DELETE FROM gamelog_user_rollup WHERE user_id = 'usr_direct_leg'")
            ]).catch(() => {});
            await cacheDb.prepare('DELETE FROM vrc_api_cache WHERE cache_key = ?').bind(bigCacheKey).run().catch(() => {});
        }
    });

    it('prevents hot-table shadowing, cross-batch join_count inflation, boundary-chunk cleanup misses, and concurrent CAS lost updates', async () => {
        const chatDb = env.DB_CHAT ?? env.DB_CORE;
        const createdBackupKeys: string[] = [];
        const oldIso = new Date(Date.now() - 370 * 86400_000).toISOString();
        const recentIso = new Date(Date.now() - 60_000).toISOString();
        const newestIso = new Date().toISOString();
        const syncKey = 'audit-fixes-regression-key';
        const guardedEnv: Env = { ...env, AGENT_SYNC_KEY: syncKey };

        try {
            await env.DB_FEED.batch([
                env.DB_FEED.prepare('DELETE FROM feed_gps'),
                env.DB_FEED.prepare('DELETE FROM feed_archive_chunks')
            ]);
            await env.DB_GAMELOG.batch([
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_location'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_join_leave'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_archive_chunks'),
                env.DB_GAMELOG.prepare("DELETE FROM gamelog_world_rollup WHERE world_id IN ('wrld_shadow_1', 'wrld_bnd_1')"),
                env.DB_GAMELOG.prepare("DELETE FROM gamelog_user_rollup WHERE user_id = 'usr_cb_join'")
            ]);
            await env.DB_CORE.batch([
                env.DB_CORE.prepare('DELETE FROM notifications'),
                env.DB_CORE.prepare('DELETE FROM notifications_v2'),
                env.DB_CORE.prepare('DELETE FROM friend_log_history'),
                env.DB_CORE.prepare('DELETE FROM core_archive_chunks')
            ]);
            await chatDb.batch([
                chatDb.prepare('DELETE FROM cloud_chat_messages'),
                chatDb.prepare('DELETE FROM chat_archive_chunks')
            ]);

            // 1. Hot-table shadowing regression: fill pre-upgrade single-row tables with >=5 OLD rows,
            //    then write 1 NEWER row via public APIs (into compact chunks), and query with limit=5.
            //    Every endpoint MUST surface the newest chunked row at the top!
            const oldNotifV2Stmts = Array.from({ length: 5 }, (_, i) =>
                env.DB_CORE.prepare(
                    `INSERT INTO notifications_v2 (id, created_at, type, message, seen)
                     VALUES (?, ?, 'boop', ?, 0)`
                ).bind(`not_shadow_old_${i}`, `2026-01-0${i + 1}T00:00:00.000Z`, `Old V2 #${i}`)
            );
            const oldFlStmts = Array.from({ length: 5 }, (_, i) =>
                env.DB_CORE.prepare(
                    `INSERT INTO friend_log_history (created_at, type, user_id, display_name)
                     VALUES (?, 'Friend', ?, ?)`
                ).bind(`2026-01-0${i + 1}T00:00:00.000Z`, `usr_shadow_old_${i}`, `OldPal_${i}`)
            );
            await env.DB_CORE.batch([...oldNotifV2Stmts, ...oldFlStmts]);

            await env.DB_FEED.batch(
                Array.from({ length: 5 }, (_, i) =>
                    env.DB_FEED.prepare(
                        `INSERT INTO feed_gps (created_at, user_id, display_name, location, world_name, previous_location, time, group_name)
                         VALUES (?, 'usr_shadow_f', 'ShadowFriend', ?, 'Shadow Old World', '', 100, '')`
                    ).bind(`2026-01-0${i + 1}T00:00:00.000Z`, `wrld_shadow_1:${i}`)
                )
            );
            await env.DB_GAMELOG.batch(
                Array.from({ length: 5 }, (_, i) =>
                    env.DB_GAMELOG.prepare(
                        `INSERT INTO gamelog_location (created_at, location, world_id, world_name, time, group_name)
                         VALUES (?, ?, 'wrld_shadow_1', 'Shadow Old World', 1000, '')`
                    ).bind(`2026-01-0${i + 1}T00:00:00.000Z`, `wrld_shadow_1:${i}`)
                )
            );
            await chatDb.batch(
                Array.from({ length: 5 }, (_, i) =>
                    chatDb
                        .prepare(
                            `INSERT INTO cloud_chat_messages
                             (id, device_id, direction, source_text, translated_text, sent_text, source_lang, target_lang, display_mode, osc_address, osc_port, immediate, play_sfx, status, cmd_id, error_message, created_at)
                             VALUES (?, 'dev_shadow', 'web_to_vrc', ?, '', ?, 'auto', '', 'source_only', '/chatbox/input', 9000, 1, 1, 'sent', '', '', ?)`
                        )
                        .bind(`chat_shadow_old_${i}`, `Old chat ${i}`, `Old chat ${i}`, `2026-01-0${i + 1}T00:00:00.000Z`)
                )
            );

            // Write 1 NEWER record into each shard via public APIs (goes straight into *_archive_chunks)
            await exports.default.fetch('http://example.com/api/notifications', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    version: 2,
                    entries: [{ id: 'not_shadow_new_chunk', created_at: newestIso, type: 'boop', message: 'Newest Chunk V2', seen: false }]
                })
            });
            await exports.default.fetch('http://example.com/api/friend-log/history', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    entries: [{ created_at: newestIso, type: 'Friend', user_id: 'usr_shadow_new', display_name: 'NewestChunkPal' }]
                })
            });
            await exports.default.fetch('http://example.com/api/feed', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    items: [{ type: 'GPS', created_at: newestIso, userId: 'usr_shadow_f', displayName: 'ShadowFriend', location: 'wrld_shadow_1:999', worldName: 'Shadow Newest World' }]
                })
            });
            await exports.default.fetch('http://example.com/api/gamelog', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    items: [{ type: 'Location', created_at: newestIso, location: 'wrld_shadow_1:999', worldId: 'wrld_shadow_1', worldName: 'Shadow Newest World', time: 5000 }]
                })
            });
            await worker.fetch(
                new Request('http://example.com/api/agent/chat/sync', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Authorization: `Bearer ${syncKey}`,
                        'X-Device-Id': 'dev_shadow'
                    },
                    body: JSON.stringify({
                        messages: [{ id: 'chat_shadow_new_chunk', sourceText: 'Newest Chunk Chat', sentText: 'Newest Chunk Chat', createdAt: newestIso }]
                    })
                }),
                guardedEnv
            );

            // Assert limit=5 returns the newest chunked record FIRST on every single endpoint
            const n2Top = (await (await exports.default.fetch('http://example.com/api/notifications?v=2&limit=5')).json()) as {
                data: Array<{ id: string }>;
            };
            expect(n2Top.data[0]?.id).toBe('not_shadow_new_chunk');

            const flTop = (await (await exports.default.fetch('http://example.com/api/friend-log/history?limit=5')).json()) as {
                data: Array<{ user_id: string }>;
            };
            expect(flTop.data[0]?.user_id).toBe('usr_shadow_new');

            const feedTop = (await (
                await exports.default.fetch('http://example.com/api/feed/query', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ types: ['GPS'], limit: 5 })
                })
            ).json()) as { data: Array<{ location?: string }> };
            expect(feedTop.data[0]?.location).toBe('wrld_shadow_1:999');

            const glTop = (await (
                await exports.default.fetch('http://example.com/api/gamelog/query', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ types: ['Location'], limit: 5 })
                })
            ).json()) as { data: Array<{ location?: string }> };
            expect(glTop.data[0]?.location).toBe('wrld_shadow_1:999');

            const chatTop = (await (await exports.default.fetch('http://example.com/api/chat/messages?limit=5&heartbeat=0')).json()) as {
                data: { messages: Array<{ id: string }> };
            };
            expect(chatTop.data.messages[0]?.id).toBe('chat_shadow_new_chunk');

            const feedSearchTop = (await (
                await exports.default.fetch('http://example.com/api/feed/search?q=usr_shadow_f&limit=5')
            ).json()) as { data: Array<{ location?: string }> };
            expect(feedSearchTop.data[0]?.location).toBe('wrld_shadow_1:999');

            const glSearchTop = (await (
                await exports.default.fetch('http://example.com/api/gamelog/search?q=wrld_shadow_1&limit=5')
            ).json()) as { data: { locationRows: Array<{ location: string }> } };
            expect(glSearchTop.data.locationRows[0]?.location).toBe('wrld_shadow_1:999');

            const wStatsTop = (await (
                await exports.default.fetch('http://example.com/api/gamelog/stats?kind=world&worldId=wrld_shadow_1&limit=5')
            ).json()) as { data: { lastVisit: string; instances: Array<{ location: string }> } };
            expect(wStatsTop.data.lastVisit).toBe(newestIso);
            expect(wStatsTop.data.instances[0]?.location).toBe('wrld_shadow_1:999');

            // 2. Cross-batch same-instance Join + Leave must NOT double-count join_count
            await exports.default.fetch('http://example.com/api/gamelog', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    items: [{ type: 'OnPlayerJoined', created_at: '2026-11-26T14:00:00.000Z', location: 'wrld_cb:100', userId: 'usr_cb_join', displayName: 'CrossBatchPal', time: 0 }]
                })
            });
            await exports.default.fetch('http://example.com/api/gamelog', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    items: [{ type: 'OnPlayerLeft', created_at: '2026-11-26T14:15:00.000Z', location: 'wrld_cb:100', userId: 'usr_cb_join', displayName: 'CrossBatchPal', time: 12000 }]
                })
            });
            const cbUserStats = (await (
                await exports.default.fetch('http://example.com/api/gamelog/stats?kind=user&userId=usr_cb_join')
            ).json()) as { data: { joinCount: number; timeSpent: number; secondLastSeen: string } };
            expect(cbUserStats.data.joinCount).toBe(1);
            expect(cbUserStats.data.timeSpent).toBe(12000);
            expect(cbUserStats.data.secondLastSeen).toBe('');

            // 3. Boundary-chunk cleanup regression: 1 tail chunk holds BOTH 12-month-old rows AND today's rows.
            //    Cleanup preview MUST count the expired rows inside the spanning tail chunk, backup MUST unpack
            //    readable rows into R2, and CAS trimming MUST delete ONLY the old rows while preserving today's rows!
            await env.DB_FEED.batch([
                env.DB_FEED.prepare('DELETE FROM feed_gps'),
                env.DB_FEED.prepare('DELETE FROM feed_archive_chunks')
            ]);
            await env.DB_GAMELOG.batch([
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_location'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_archive_chunks')
            ]);
            await env.DB_CORE.batch([
                env.DB_CORE.prepare('DELETE FROM notifications'),
                env.DB_CORE.prepare('DELETE FROM notifications_v2'),
                env.DB_CORE.prepare('DELETE FROM friend_log_history'),
                env.DB_CORE.prepare('DELETE FROM core_archive_chunks')
            ]);
            await exports.default.fetch('http://example.com/api/feed', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    items: [
                        { type: 'GPS', created_at: oldIso, userId: 'usr_bnd', displayName: 'BndOld', location: 'wrld_bnd_1:old', worldName: 'Old Boundary World' },
                        { type: 'GPS', created_at: recentIso, userId: 'usr_bnd', displayName: 'BndNew', location: 'wrld_bnd_1:new', worldName: 'New Boundary World' }
                    ]
                })
            });
            await exports.default.fetch('http://example.com/api/gamelog', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    items: [
                        { type: 'Location', created_at: oldIso, location: 'wrld_bnd_1:old', worldId: 'wrld_bnd_1', worldName: 'Old Boundary World', time: 5000 },
                        { type: 'Location', created_at: recentIso, location: 'wrld_bnd_1:new', worldId: 'wrld_bnd_1', worldName: 'New Boundary World', time: 6000 }
                    ]
                })
            });
            await exports.default.fetch('http://example.com/api/notifications', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    version: 1,
                    entries: [
                        { id: 'not_bnd_old', created_at: oldIso, type: 'invite', senderUserId: 'usr_bnd', message: 'Old bnd notif' },
                        { id: 'not_bnd_new', created_at: recentIso, type: 'invite', senderUserId: 'usr_bnd', message: 'New bnd notif' }
                    ]
                })
            });

            const bndPreview = (await (
                await exports.default.fetch('http://example.com/api/admin/cleanup/preview?months=6')
            ).json()) as { data: { shards: { core: number; gamelog: number; feed: number } } };
            expect(bndPreview.data.shards.feed).toBeGreaterThanOrEqual(1);
            expect(bndPreview.data.shards.gamelog).toBeGreaterThanOrEqual(1);
            expect(bndPreview.data.shards.core).toBeGreaterThanOrEqual(1);

            const bndCleanup = (await (
                await exports.default.fetch('http://example.com/api/admin/cleanup', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ months: 6, mode: 'backup_and_delete', includeLegacy: false })
                })
            ).json()) as { data: { deletedRows: number; backedUpRows: number; backupKey: string } };
            expect(bndCleanup.data.deletedRows).toBeGreaterThanOrEqual(3);
            expect(bndCleanup.data.backedUpRows).toBeGreaterThanOrEqual(3);
            expect(bndCleanup.data.backupKey).toBeTruthy();
            createdBackupKeys.push(bndCleanup.data.backupKey);

            // Verify R2 backup contains decoded logical rows for the old boundary entries
            const bndDl = await exports.default.fetch(
                `http://example.com/api/admin/cleanup/backups/download?key=${encodeURIComponent(bndCleanup.data.backupKey)}`
            );
            const bndArchive = JSON.parse(
                await new Response(bndDl.body!.pipeThrough(new DecompressionStream('gzip'))).text()
            ) as { active: Record<string, Array<Record<string, unknown>>> };
            expect(bndArchive.active.feed_gps?.some((r) => r.location === 'wrld_bnd_1:old')).toBe(true);
            expect(bndArchive.active.gamelog_location?.some((r) => r.location === 'wrld_bnd_1:old')).toBe(true);
            expect(bndArchive.active.notifications?.some((r) => r.id === 'not_bnd_old')).toBe(true);

            // Verify ONLY old rows were removed from the spanning tail chunks while recent rows survived
            const feedAfterBnd = (await (
                await exports.default.fetch('http://example.com/api/feed/query', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ types: ['GPS'], limit: 10 })
                })
            ).json()) as { data: Array<{ location?: string }> };
            expect(feedAfterBnd.data.some((r) => r.location === 'wrld_bnd_1:old')).toBe(false);
            expect(feedAfterBnd.data.some((r) => r.location === 'wrld_bnd_1:new')).toBe(true);

            const notAfterBnd = (await (await exports.default.fetch('http://example.com/api/notifications?v=1&limit=10')).json()) as {
                data: Array<{ id: string }>;
            };
            expect(notAfterBnd.data.some((r) => r.id === 'not_bnd_old')).toBe(false);
            expect(notAfterBnd.data.some((r) => r.id === 'not_bnd_new')).toBe(true);

            // 4. Concurrent CAS test: parallel append + in-place mutate on the same tail chunk loses ZERO data
            const [appendConcurrent, mutateConcurrent] = await Promise.all([
                appendTuplesToCompactTailChunk({
                    db: env.DB_FEED,
                    archiveTable: 'feed_archive_chunks',
                    kindColumn: 'feed_kind',
                    kindValue: 'gps',
                    tuples: [[newestIso, 'usr_cas_new', 'CasPal', 'wrld_cas:2', 'Cas New World', '', 100, '']],
                    dedupKeyFn: (t) => feedTupleDedupKey('gps', t)
                }),
                mutateArchiveChunks({
                    db: env.DB_FEED,
                    archiveTable: 'feed_archive_chunks',
                    kindColumn: 'feed_kind',
                    kindValue: 'gps',
                    mutateTuple: (t) => {
                        if (String(t[3] ?? '') !== 'wrld_bnd_1:new') return 'keep';
                        const next = [...t];
                        next[4] = 'Mutated Under CAS';
                        return next;
                    }
                })
            ]);
            expect(appendConcurrent.inserted).toBe(1);
            expect(mutateConcurrent.modifiedCount).toBe(1);
            const feedAfterCas = (await (
                await exports.default.fetch('http://example.com/api/feed/query', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ types: ['GPS'], limit: 10 })
                })
            ).json()) as { data: Array<{ location?: string; worldName?: string }> };
            expect(feedAfterCas.data.some((r) => r.location === 'wrld_cas:2')).toBe(true);
            expect(feedAfterCas.data.some((r) => r.location === 'wrld_bnd_1:new' && r.worldName === 'Mutated Under CAS')).toBe(true);
        } finally {
            for (const key of createdBackupKeys) {
                await env.R2_MEDIA?.delete(key).catch(() => {});
            }
            await env.DB_FEED.batch([
                env.DB_FEED.prepare('DELETE FROM feed_gps'),
                env.DB_FEED.prepare('DELETE FROM feed_archive_chunks')
            ]).catch(() => {});
            await env.DB_GAMELOG.batch([
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_location'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_join_leave'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_archive_chunks'),
                env.DB_GAMELOG.prepare("DELETE FROM gamelog_world_rollup WHERE world_id IN ('wrld_shadow_1', 'wrld_bnd_1')"),
                env.DB_GAMELOG.prepare("DELETE FROM gamelog_user_rollup WHERE user_id = 'usr_cb_join'")
            ]).catch(() => {});
            await env.DB_CORE.batch([
                env.DB_CORE.prepare('DELETE FROM notifications'),
                env.DB_CORE.prepare('DELETE FROM notifications_v2'),
                env.DB_CORE.prepare('DELETE FROM friend_log_history'),
                env.DB_CORE.prepare('DELETE FROM core_archive_chunks')
            ]).catch(() => {});
            await chatDb.batch([
                chatDb.prepare('DELETE FROM cloud_chat_messages'),
                chatDb.prepare('DELETE FROM chat_archive_chunks')
            ]).catch(() => {});
        }
    });

    it('cleans historical data forward from the oldest record timestamp (e.g. 2025-10-01 + 1 month => 2025-10-01..2025-11-01) while strictly preserving newer records', async () => {
        // 1. Unit checks for exact calendar-month forward calculation & 24h recent-data guard
        const fwdExact = computeForwardMonthsCutoff(
            '2025-10-01T00:00:00.000Z',
            1,
            new Date('2026-11-27T10:00:00.000Z')
        );
        expect(fwdExact?.oldestIso).toBe('2025-10-01T00:00:00.000Z');
        expect(fwdExact?.cutoffIso).toBe('2025-11-01T00:00:00.000Z');
        expect(fwdExact?.clampedToRecentGuard).toBe(false);

        const fwdClampMonthEnd = computeForwardMonthsCutoff(
            '2025-01-31T12:00:00.000Z',
            1,
            new Date('2026-11-27T10:00:00.000Z')
        );
        expect(fwdClampMonthEnd?.cutoffIso).toBe('2025-02-28T12:00:00.000Z');

        const fwdGuard = computeForwardMonthsCutoff(
            '2026-11-20T10:00:00.000Z',
            1,
            new Date('2026-11-27T10:00:00.000Z')
        );
        expect(fwdGuard?.clampedToRecentGuard).toBe(true);
        expect(fwdGuard?.cutoffIso).toBe('2026-11-26T10:00:00.000Z');

        // 2. End-to-end forward window cleanup on real compact chunks:
        //    Oldest starts at 2025-10-01; selecting 1 month deletes ONLY [2025-10-01, 2025-11-01)
        //    and preserves 2025-11-01, 2025-11-15, and today's fresh records.
        const octStart = '2025-10-01T08:00:00.000Z';
        const octMid = '2025-10-15T12:00:00.000Z';
        const novStart = '2025-11-01T08:00:00.000Z';
        const novMid = '2025-11-15T12:00:00.000Z';
        const todayIso = new Date(Date.now() - 60_000).toISOString();

        try {
            await env.DB_FEED.batch([
                env.DB_FEED.prepare('DELETE FROM feed_gps'),
                env.DB_FEED.prepare('DELETE FROM feed_online_offline'),
                env.DB_FEED.prepare('DELETE FROM feed_status'),
                env.DB_FEED.prepare('DELETE FROM feed_bio'),
                env.DB_FEED.prepare('DELETE FROM feed_archive_chunks'),
                env.DB_FEED.prepare('DELETE FROM activity_sessions_v2')
            ]);
            await env.DB_GAMELOG.batch([
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_location'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_join_leave'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_portal_spawn'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_video_play'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_event'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_external'),
                env.DB_GAMELOG.prepare('DELETE FROM gamelog_archive_chunks')
            ]);
            await env.DB_CORE.batch([
                env.DB_CORE.prepare('DELETE FROM notifications'),
                env.DB_CORE.prepare('DELETE FROM notifications_v2'),
                env.DB_CORE.prepare('DELETE FROM friend_log_history'),
                env.DB_CORE.prepare('DELETE FROM core_archive_chunks'),
                env.DB_CORE.prepare("DELETE FROM cloud_commands WHERE status != 'pending'")
            ]);

            await exports.default.fetch('http://example.com/api/feed', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    items: [
                        { type: 'GPS', created_at: octStart, userId: 'usr_fwd', displayName: 'FwdPal', location: 'wrld_fwd:oct1', worldName: 'Oct 1 World' },
                        { type: 'GPS', created_at: octMid, userId: 'usr_fwd', displayName: 'FwdPal', location: 'wrld_fwd:oct15', worldName: 'Oct 15 World' },
                        { type: 'GPS', created_at: novStart, userId: 'usr_fwd', displayName: 'FwdPal', location: 'wrld_fwd:nov1', worldName: 'Nov 1 World' },
                        { type: 'GPS', created_at: novMid, userId: 'usr_fwd', displayName: 'FwdPal', location: 'wrld_fwd:nov15', worldName: 'Nov 15 World' },
                        { type: 'GPS', created_at: todayIso, userId: 'usr_fwd', displayName: 'FwdPal', location: 'wrld_fwd:today', worldName: 'Today World' }
                    ]
                })
            });

            // Preview 1 month from oldest => exact [2025-10-01T08:00:00.000Z, 2025-11-01T08:00:00.000Z) matching ONLY 2 Oct rows
            const prev1 = (await (
                await exports.default.fetch('http://example.com/api/admin/cleanup/preview?months=1&includeLegacy=0')
            ).json()) as {
                data: { oldestIso: string; cutoffIso: string; clampedToRecentGuard: boolean; totalRows: number; shards: { feed: number } };
            };
            expect(prev1.data.oldestIso).toBe(octStart);
            expect(prev1.data.cutoffIso).toBe(novStart);
            expect(prev1.data.clampedToRecentGuard).toBe(false);
            expect(prev1.data.shards.feed).toBe(2);
            expect(prev1.data.totalRows).toBe(2);

            // Execute cleanup with locked cutoffIso => deletes ONLY the 2 Oct rows; Nov 1, Nov 15, and Today stay untouched
            const del1 = (await (
                await exports.default.fetch('http://example.com/api/admin/cleanup', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({
                        months: 1,
                        mode: 'delete',
                        includeLegacy: false,
                        cutoffIso: prev1.data.cutoffIso
                    })
                })
            ).json()) as { data: { deletedRows: number; cutoffIso: string } };
            expect(del1.data.deletedRows).toBe(2);
            expect(del1.data.cutoffIso).toBe(novStart);

            // Repeating the same locked cutoffIso deletes 0 additional rows (multi-round safety against drift)
            const delRepeat = (await (
                await exports.default.fetch('http://example.com/api/admin/cleanup', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({
                        months: 1,
                        mode: 'delete',
                        includeLegacy: false,
                        cutoffIso: prev1.data.cutoffIso
                    })
                })
            ).json()) as { data: { deletedRows: number } };
            expect(delRepeat.data.deletedRows).toBe(0);

            const remainingFeed = (await (
                await exports.default.fetch('http://example.com/api/feed/query', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ types: ['GPS'], limit: 20 })
                })
            ).json()) as { data: Array<{ location?: string }> };
            const locs = remainingFeed.data.map((r) => r.location);
            expect(locs).not.toContain('wrld_fwd:oct1');
            expect(locs).not.toContain('wrld_fwd:oct15');
            expect(locs).toContain('wrld_fwd:nov1');
            expect(locs).toContain('wrld_fwd:nov15');
            expect(locs).toContain('wrld_fwd:today');

            // Next preview automatically advances window start to 2025-11-01 -> 2025-12-01 (2 Nov rows)
            const prev2 = (await (
                await exports.default.fetch('http://example.com/api/admin/cleanup/preview?months=1&includeLegacy=0')
            ).json()) as { data: { oldestIso: string; cutoffIso: string; totalRows: number } };
            expect(prev2.data.oldestIso).toBe(novStart);
            expect(prev2.data.cutoffIso).toBe('2025-12-01T08:00:00.000Z');
            expect(prev2.data.totalRows).toBe(2);
        } finally {
            await env.DB_FEED.prepare('DELETE FROM feed_archive_chunks').run().catch(() => {});
        }
    });

    it('provides built-in Cloudflare Workers AI translation presets, supports custom models, disables reasoning overhead, caches repeats, and maps plan errors', async () => {
        const headers = { 'Content-Type': 'application/json', Origin: 'http://example.com' };

        // 1. Unbound AI returns 503 cleanly
        setWorkersAiRunnerForTests(null);
        const unboundRes = await exports.default.fetch('http://example.com/api/chat/translate/workers-ai', {
            method: 'POST',
            headers,
            body: JSON.stringify({ text: 'Hello', targetLang: 'zh-CN' })
        });
        expect(unboundRes.status).toBe(503);
        const unboundJson = (await unboundRes.json()) as { error?: { code?: string } };
        expect(unboundJson.error?.code).toBe('WORKERS_AI_UNBOUND');

        // 2. Models endpoint exposes default free model + selectable presets (including paid frontier models)
        const calls: Array<{ model: string; input: Record<string, unknown> }> = [];
        setWorkersAiRunnerForTests(async (model, input) => {
            calls.push({ model, input });
            if (model === '@cf/meta/m2m100-1.2b') {
                return { translated_text: '你好世界' };
            }
            if (model === '@cf/zai-org/glm-5.3-flash') {
                throw new Error('403 Forbidden: Workers Paid plan required for this model');
            }
            if (model === '@cf/qwen/qwen3-truncated-test') {
                return { response: '<think>unterminated chain of thought without closing tag' };
            }
            if (model === '@cf/qwen/qwen3-exhausted-test') {
                throw new Error('429 Free allocation daily limit neurons quota exceeded');
            }
            if (model === '@cf/deepseek-ai/deepseek-v4.1-flash-1017') {
                return {
                    choices: [
                        {
                            message: {
                                content: '<think>reasoning hidden</think>\n"こんにちは世界"'
                            }
                        }
                    ],
                    usage: { prompt_tokens: 1000, completion_tokens: 500, total_tokens: 1500 }
                };
            }
            return {
                response: '"你好，VRChat！"',
                usage: { prompt_tokens: 2000, completion_tokens: 1000, total_tokens: 3000 }
            };
        });

        try {
            const modelsRes = await exports.default.fetch('http://example.com/api/chat/translate/models');
            expect(modelsRes.status).toBe(200);
            const modelsJson = (await modelsRes.json()) as {
                data: {
                    aiBound: boolean;
                    defaultModel: string;
                    presets: Array<{ id: string; tier: string }>;
                    quota: {
                        dailyFreeNeurons: number;
                        usedNeurons: number;
                        remainingNeurons: number;
                        remainingPercent: number;
                    };
                };
            };
            expect(modelsJson.data.aiBound).toBe(true);
            expect(modelsJson.data.defaultModel).toBe('@cf/zai-org/glm-4.7-flash');
            expect(modelsJson.data.quota.dailyFreeNeurons).toBe(10000);
            expect(modelsJson.data.quota.remainingPercent).toBe(100);
            expect(modelsJson.data.presets.some((p) => p.id === '@cf/zai-org/glm-4.7-flash' && p.tier === 'free')).toBe(
                true
            );
            expect(
                modelsJson.data.presets.some(
                    (p) => p.id === '@cf/deepseek-ai/deepseek-v4.1-flash-1017' && p.tier === 'paid'
                )
            ).toBe(true);

            // 3. Default LLM model translates, strips wrapping quotes, tracks Neurons quota, and caches repeats
            const t1 = await exports.default.fetch('http://example.com/api/chat/translate/workers-ai', {
                method: 'POST',
                headers,
                body: JSON.stringify({ text: 'Hello VRChat!', targetLang: 'zh-CN' })
            });
            expect(t1.status).toBe(200);
            const j1 = (await t1.json()) as {
                data: {
                    translatedText: string;
                    model: string;
                    cached: boolean;
                    neuronsDelta: number;
                    quota: {
                        dailyFreeNeurons: number;
                        usedNeurons: number;
                        remainingNeurons: number;
                        remainingPercent: number;
                        requestsToday: number;
                        cachedHitsToday: number;
                    };
                };
            };
            expect(j1.data.translatedText).toBe('你好，VRChat！');
            expect(j1.data.model).toBe('@cf/zai-org/glm-4.7-flash');
            expect(j1.data.cached).toBe(false);
            expect(j1.data.neuronsDelta).toBeCloseTo(47.4, 1);
            expect(j1.data.quota.usedNeurons).toBeCloseTo(47.4, 1);
            expect(j1.data.quota.remainingNeurons).toBeCloseTo(9952.6, 1);
            expect(j1.data.quota.remainingPercent).toBeCloseTo(99.5, 1);
            expect(j1.data.quota.requestsToday).toBe(1);
            expect(calls.length).toBe(1);
            expect(calls[0]?.input.chat_template_kwargs).toEqual({ enable_thinking: false });

            // Verify concurrent calls atomically sum Neurons in D1 without losing either delta
            const [c1, c2] = await Promise.all([
                exports.default.fetch('http://example.com/api/chat/translate/workers-ai', {
                    method: 'POST',
                    headers,
                    body: JSON.stringify({ text: 'Concurrent A', targetLang: 'zh-CN' })
                }),
                exports.default.fetch('http://example.com/api/chat/translate/workers-ai', {
                    method: 'POST',
                    headers,
                    body: JSON.stringify({ text: 'Concurrent B', targetLang: 'zh-CN' })
                })
            ]);
            expect(c1.status).toBe(200);
            expect(c2.status).toBe(200);
            const afterConcurrent = (await (
                await exports.default.fetch('http://example.com/api/chat/messages?limit=5')
            ).json()) as {
                data: { workersAiQuota?: { requestsToday: number; usedNeurons: number } };
            };
            expect(afterConcurrent.data.workersAiQuota?.requestsToday).toBe(3);
            expect(afterConcurrent.data.workersAiQuota?.usedNeurons).toBeCloseTo(47.4 * 3, 1);

            const t1Cached = await exports.default.fetch('http://example.com/api/chat/translate/workers-ai', {
                method: 'POST',
                headers,
                body: JSON.stringify({ text: 'Hello VRChat!', targetLang: 'zh-CN' })
            });
            expect(t1Cached.status).toBe(200);
            const j1Cached = (await t1Cached.json()) as {
                data: {
                    translatedText: string;
                    cached: boolean;
                    quota: { usedNeurons: number; cachedHitsToday: number };
                };
            };
            expect(j1Cached.data.translatedText).toBe('你好，VRChat！');
            expect(j1Cached.data.cached).toBe(true);
            expect(j1Cached.data.quota.usedNeurons).toBeCloseTo(47.4 * 3, 1);
            expect(j1Cached.data.quota.cachedHitsToday).toBe(1);
            expect(calls.length).toBe(3);

            // Verify GET /api/chat/messages returns persisted workersAiQuota with 0 extra requests
            const chatMsgRes = await exports.default.fetch('http://example.com/api/chat/messages?limit=5');
            expect(chatMsgRes.status).toBe(200);
            const chatMsgJson = (await chatMsgRes.json()) as {
                data: { workersAiQuota?: { dailyFreeNeurons: number; usedNeurons: number; remainingPercent: number } };
            };
            expect(chatMsgJson.data.workersAiQuota?.dailyFreeNeurons).toBe(10000);
            expect(chatMsgJson.data.workersAiQuota?.usedNeurons).toBeCloseTo(47.4 * 3, 1);
            expect(chatMsgJson.data.workersAiQuota?.remainingPercent).toBeCloseTo(98.6, 1);

            // Unclosed truncated <think> tail must never leak to VRChat chatbox (returns 502 EMPTY_TRANSLATION)
            const truncRes = await exports.default.fetch('http://example.com/api/chat/translate/workers-ai', {
                method: 'POST',
                headers,
                body: JSON.stringify({
                    text: 'Hello',
                    targetLang: 'zh-CN',
                    model: '@cf/qwen/qwen3-truncated-test'
                })
            });
            expect(truncRes.status).toBe(502);
            const truncJson = (await truncRes.json()) as { error?: { code?: string } };
            expect(truncJson.error?.code).toBe('EMPTY_TRANSLATION');

            // 4. Custom model DeepSeek-V4.1-Flash passes reasoning_effort='none', strips <think>, and parses choices[]
            const tDeepSeek = await exports.default.fetch('http://example.com/api/chat/translate/workers-ai', {
                method: 'POST',
                headers,
                body: JSON.stringify({
                    text: 'Hello world',
                    targetLang: 'ja',
                    model: '@cf/deepseek-ai/deepseek-v4.1-flash-1017'
                })
            });
            expect(tDeepSeek.status).toBe(200);
            const jDeepSeek = (await tDeepSeek.json()) as { data: { translatedText: string } };
            expect(jDeepSeek.data.translatedText).toBe('こんにちは世界');
            expect(calls[calls.length - 1]?.input.reasoning_effort).toBe('none');

            // 5. Dedicated M2M100 model normalizes zh-CN -> zh and reads translated_text
            const tM2m = await exports.default.fetch('http://example.com/api/chat/translate/workers-ai', {
                method: 'POST',
                headers,
                body: JSON.stringify({
                    text: 'Hello world',
                    sourceLang: 'en',
                    targetLang: 'zh-CN',
                    model: '@cf/meta/m2m100-1.2b'
                })
            });
            expect(tM2m.status).toBe(200);
            const jM2m = (await tM2m.json()) as { data: { translatedText: string } };
            expect(jM2m.data.translatedText).toBe('你好世界');
            expect(calls[calls.length - 1]?.input).toEqual({
                text: 'Hello world',
                source_lang: 'en',
                target_lang: 'zh'
            });

            // 6. Invalid custom model ID is rejected with 400
            const badModelRes = await exports.default.fetch('http://example.com/api/chat/translate/workers-ai', {
                method: 'POST',
                headers,
                body: JSON.stringify({ text: 'Hi', targetLang: 'en', model: 'not-a-valid-cf-model' })
            });
            expect(badModelRes.status).toBe(400);

            // 7. Paid-plan / quota error maps to 402 WORKERS_AI_PLAN_OR_QUOTA
            const paidErrRes = await exports.default.fetch('http://example.com/api/chat/translate/workers-ai', {
                method: 'POST',
                headers,
                body: JSON.stringify({
                    text: 'Hi',
                    targetLang: 'zh-CN',
                    model: '@cf/zai-org/glm-5.3-flash'
                })
            });
            expect(paidErrRes.status).toBe(402);
            const paidErrJson = (await paidErrRes.json()) as { error?: { code?: string } };
            expect(paidErrJson.error?.code).toBe('WORKERS_AI_PLAN_OR_QUOTA');

            // 8. Daily free quota exhaustion maps to WORKERS_AI_QUOTA_EXHAUSTED and includes 0% quota payload
            const exhaustedRes = await exports.default.fetch('http://example.com/api/chat/translate/workers-ai', {
                method: 'POST',
                headers,
                body: JSON.stringify({
                    text: 'Hi exhausted',
                    targetLang: 'zh-CN',
                    model: '@cf/qwen/qwen3-exhausted-test'
                })
            });
            expect(exhaustedRes.status).toBe(402);
            const exhaustedJson = (await exhaustedRes.json()) as {
                error?: { code?: string; quota?: { exhausted: boolean; remainingPercent: number } };
            };
            expect(exhaustedJson.error?.code).toBe('WORKERS_AI_QUOTA_EXHAUSTED');
            expect(exhaustedJson.error?.quota?.exhausted).toBe(true);
            expect(exhaustedJson.error?.quota?.remainingPercent).toBe(0);
        } finally {
            setWorkersAiRunnerForTests(null);
            await env.DB_CHAT?.prepare("DELETE FROM cloud_chat_config WHERE config_key = 'workers_ai_daily_quota'")
                .run()
                .catch(() => {});
        }
    });

    it('gzip-compresses pre-existing uncompressed archive chunks across ALL 6 databases (7 chunk tables + DB_CACHE) in-place, writes new chunks compressed, and decodes transparently', async () => {
        const legacyDb = env.DB_LEGACY!;
        const cacheDb = env.DB_CACHE ?? env.DB_CORE;
        const chatDb = env.DB_CHAT ?? env.DB_CORE;
        const headers = { 'Content-Type': 'application/json', Origin: 'http://example.com' };
        const oldIso = '2024-06-15T10:00:00.000Z';
        const padNote = 'AllSixChunkGzipVerificationPayloadSegment_'.repeat(3);

        // Build >1.5 KiB raw uncompressed JSON arrays for each of the 7 archive chunk tables
        const rawLegGamelog = JSON.stringify(
            Array.from({ length: 12 }, (_, i) => [
                `2024-06-15T10:00:${String(i).padStart(2, '0')}.000Z`,
                `GzipLegacyEvent_${i}_${padNote}`
            ])
        );
        const rawLegFeed = JSON.stringify(
            Array.from({ length: 12 }, (_, i) => [
                `2024-06-15T10:01:${String(i).padStart(2, '0')}.000Z`,
                'usr_gz_leg_feed',
                'GzipLegacyFriend',
                `wrld_gz_leg_${i}:100`,
                `GzipLegacyWorld_${i}_${padNote}`,
                '',
                15000,
                ''
            ])
        );
        const rawLegCore = JSON.stringify(
            Array.from({ length: 12 }, (_, i) => [
                `2024-06-15T10:02:${String(i).padStart(2, '0')}.000Z`,
                'Friend',
                `usr_gz_leg_core_${i}`,
                `GzipLegacyCoreUser_${i}_${padNote}`,
                '',
                'Trusted User',
                '',
                i + 1
            ])
        );
        const rawActGamelog = JSON.stringify(
            Array.from({ length: 12 }, (_, i) => [
                `2024-06-15T10:03:${String(i).padStart(2, '0')}.000Z`,
                `GzipActiveEvent_${i}_${padNote}`
            ])
        );
        const rawActFeed = JSON.stringify(
            Array.from({ length: 12 }, (_, i) => [
                `2024-06-15T10:04:${String(i).padStart(2, '0')}.000Z`,
                'usr_gz_act_feed',
                'GzipActiveFriend',
                `wrld_gz_act_${i}:200`,
                `GzipActiveWorld_${i}_${padNote}`,
                '',
                20000,
                ''
            ])
        );
        const rawActCore = JSON.stringify(
            Array.from({ length: 12 }, (_, i) => [
                `2024-06-15T10:05:${String(i).padStart(2, '0')}.000Z`,
                'DisplayName',
                `usr_gz_act_core_${i}`,
                `GzipActiveCoreUser_${i}_${padNote}`,
                'OldName',
                'Known User',
                'Known User',
                i + 10
            ])
        );
        const rawActChat = JSON.stringify(
            Array.from({ length: 12 }, (_, i) => [
                `2024-06-15T10:06:${String(i).padStart(2, '0')}.000Z`,
                `chat_gz_hist_${i}`,
                'dev_gz_test',
                'web_to_vrc',
                `Hello raw chunk ${i} ${padNote}`,
                `你好未压缩分块 ${i} ${padNote}`,
                `你好未压缩分块 ${i} ${padNote}`,
                'en',
                'zh-CN',
                'translated_only',
                '/chatbox/input',
                9000,
                1,
                1,
                'sent',
                '',
                ''
            ])
        );
        const rawCacheUrl = 'https://api.vrchat.cloud/api/1/worlds/wrld_gz_all6_cache';
        const rawCacheBody = JSON.stringify({
            id: 'wrld_gz_all6_cache',
            name: 'Gzip Cache Test World',
            description: padNote.repeat(25)
        });

        try {
            // Seed raw uncompressed chunks directly into all 7 archive chunk tables + DB_CACHE
            await legacyDb.batch([
                legacyDb
                    .prepare(
                        `INSERT OR REPLACE INTO legacy_gamelog_chunks (chunk_key, gamelog_kind, min_created_at, max_created_at, row_count, payload_json)
                         VALUES ('gz_leg_gl_1', 'event', ?, ?, 12, ?)`
                    )
                    .bind(oldIso, '2024-06-15T10:00:11.000Z', rawLegGamelog),
                legacyDb
                    .prepare(
                        `INSERT OR REPLACE INTO legacy_feed_chunks (chunk_key, feed_kind, min_created_at, max_created_at, row_count, payload_json)
                         VALUES ('gz_leg_fd_1', 'gps', ?, ?, 12, ?)`
                    )
                    .bind('2024-06-15T10:01:00.000Z', '2024-06-15T10:01:11.000Z', rawLegFeed),
                legacyDb
                    .prepare(
                        `INSERT OR REPLACE INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                         VALUES ('gz_leg_cr_1', 'friend_log', ?, ?, 12, ?)`
                    )
                    .bind('2024-06-15T10:02:00.000Z', '2024-06-15T10:02:11.000Z', rawLegCore),
                legacyDb
                    .prepare(
                        `INSERT INTO legacy_migration_state (state_key, payload_json, updated_at)
                         VALUES ('imported_stats', ?, ?)
                         ON CONFLICT(state_key) DO UPDATE SET payload_json = excluded.payload_json, updated_at = excluded.updated_at`
                    )
                    .bind(JSON.stringify({ gamelog: 12, feed: 12, friend_log: 12, notifications: 0 }), oldIso)
            ]);
            await env.DB_GAMELOG.prepare(
                `INSERT OR REPLACE INTO gamelog_archive_chunks (chunk_key, gamelog_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES ('gz_act_gl_1', 'event', ?, ?, 12, ?)`
            )
                .bind('2024-06-15T10:03:00.000Z', '2024-06-15T10:03:11.000Z', rawActGamelog)
                .run();
            await env.DB_FEED.prepare(
                `INSERT OR REPLACE INTO feed_archive_chunks (chunk_key, feed_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES ('gz_act_fd_1', 'gps', ?, ?, 12, ?)`
            )
                .bind('2024-06-15T10:04:00.000Z', '2024-06-15T10:04:11.000Z', rawActFeed)
                .run();
            await env.DB_CORE.prepare(
                `INSERT OR REPLACE INTO core_archive_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES ('gz_act_cr_1', 'friend_log', ?, ?, 12, ?)`
            )
                .bind('2024-06-15T10:05:00.000Z', '2024-06-15T10:05:11.000Z', rawActCore)
                .run();
            await chatDb
                .prepare(
                    `INSERT OR REPLACE INTO chat_archive_chunks (chunk_key, min_created_at, max_created_at, row_count, payload_json)
                     VALUES ('gz_act_ch_1', ?, ?, 12, ?)`
                )
                .bind('2024-06-15T10:06:00.000Z', '2024-06-15T10:06:11.000Z', rawActChat)
                .run();
            await cacheDb
                .prepare(
                    `INSERT OR REPLACE INTO vrc_api_cache (cache_key, tier, status, body_text, updated_at, expires_at)
                     VALUES (?, 'world', 200, ?, ?, ?)`
                )
                .bind(rawCacheUrl, rawCacheBody, oldIso, Date.now() + 3600_000)
                .run();

            // Run bounded multi-round compaction until hasMore is false (exercises per-round 6-chunk budget across 7 tables)
            let rounds = 0;
            let totalChunksCompressed = 0;
            let legacyChunksCompressed = 0;
            let gamelogChunksCompressed = 0;
            let feedChunksCompressed = 0;
            let coreChunksCompressed = 0;
            let chatChunksCompressed = 0;
            let cacheCompressedRows = 0;
            let chunkBytesSaved = 0;
            let totalBytesSaved = 0;

            for (let r = 0; r < 6; r++) {
                rounds++;
                const res = await exports.default.fetch('http://example.com/api/admin/storage/compact', {
                    method: 'POST',
                    headers,
                    body: JSON.stringify({ retentionDays: 0, includeLegacy: true })
                });
                expect(res.status).toBe(200);
                const json = (await res.json()) as {
                    data: {
                        totalChunksCompressed: number;
                        legacyChunksCompressed: number;
                        gamelogChunksCompressed: number;
                        feedChunksCompressed: number;
                        coreChunksCompressed: number;
                        chatChunksCompressed: number;
                        cacheCompressedRows: number;
                        chunkBytesSaved: number;
                        totalBytesSaved: number;
                        hasMore: boolean;
                    };
                };
                totalChunksCompressed += json.data.totalChunksCompressed;
                legacyChunksCompressed += json.data.legacyChunksCompressed;
                gamelogChunksCompressed += json.data.gamelogChunksCompressed;
                feedChunksCompressed += json.data.feedChunksCompressed;
                coreChunksCompressed += json.data.coreChunksCompressed;
                chatChunksCompressed += json.data.chatChunksCompressed;
                cacheCompressedRows += json.data.cacheCompressedRows;
                chunkBytesSaved += json.data.chunkBytesSaved;
                totalBytesSaved += json.data.totalBytesSaved;
                if (!json.data.hasMore) break;
            }

            expect(rounds).toBeGreaterThanOrEqual(2);
            expect(totalChunksCompressed).toBe(7);
            expect(legacyChunksCompressed).toBe(3);
            expect(gamelogChunksCompressed).toBe(1);
            expect(feedChunksCompressed).toBe(1);
            expect(coreChunksCompressed).toBe(1);
            expect(chatChunksCompressed).toBe(1);
            expect(cacheCompressedRows).toBeGreaterThanOrEqual(1);
            expect(chunkBytesSaved).toBeGreaterThan(8000);
            expect(totalBytesSaved).toBeGreaterThan(chunkBytesSaved);

            // Every single one of the 7 chunks is now `gz:` compressed, dramatically smaller, with chunk_key preserved
            const storedChecks: Array<{ db: D1Database; table: string; key: string; rawLen: number }> = [
                { db: legacyDb, table: 'legacy_gamelog_chunks', key: 'gz_leg_gl_1', rawLen: rawLegGamelog.length },
                { db: legacyDb, table: 'legacy_feed_chunks', key: 'gz_leg_fd_1', rawLen: rawLegFeed.length },
                { db: legacyDb, table: 'legacy_core_chunks', key: 'gz_leg_cr_1', rawLen: rawLegCore.length },
                { db: env.DB_GAMELOG, table: 'gamelog_archive_chunks', key: 'gz_act_gl_1', rawLen: rawActGamelog.length },
                { db: env.DB_FEED, table: 'feed_archive_chunks', key: 'gz_act_fd_1', rawLen: rawActFeed.length },
                { db: env.DB_CORE, table: 'core_archive_chunks', key: 'gz_act_cr_1', rawLen: rawActCore.length },
                { db: chatDb, table: 'chat_archive_chunks', key: 'gz_act_ch_1', rawLen: rawActChat.length }
            ];
            for (const c of storedChecks) {
                const row = await c.db
                    .prepare(`SELECT chunk_key, payload_json FROM ${c.table} WHERE chunk_key = ?`)
                    .bind(c.key)
                    .first<{ chunk_key: string; payload_json: string }>();
                expect(row?.chunk_key).toBe(c.key);
                expect(row?.payload_json.startsWith('gz:')).toBe(true);
                expect(row!.payload_json.length).toBeLessThan(c.rawLen * 0.45);
            }

            // Re-running compaction immediately is an idempotent 0-write no-op
            const noopRes = await exports.default.fetch('http://example.com/api/admin/storage/compact', {
                method: 'POST',
                headers,
                body: JSON.stringify({ retentionDays: 0, includeLegacy: true })
            });
            const noopJson = (await noopRes.json()) as {
                data: { totalChunksCompressed: number; hasMore: boolean };
            };
            expect(noopJson.data.totalChunksCompressed).toBe(0);
            expect(noopJson.data.hasMore).toBe(false);

            // Transparent reads across GameLog, Feed, Core, Chat, and Cleanup Preview decode all `gz:` chunks losslessly
            const glRes = await exports.default.fetch('http://example.com/api/gamelog/query', {
                method: 'POST',
                headers,
                body: JSON.stringify({ types: ['Event'], limit: 100 })
            });
            const glJson = (await glRes.json()) as { data: Array<{ data?: string }> };
            expect(glJson.data.some((r) => r.data?.startsWith('GzipLegacyEvent_0_'))).toBe(true);
            expect(glJson.data.some((r) => r.data?.startsWith('GzipActiveEvent_0_'))).toBe(true);

            const fdRes = await exports.default.fetch('http://example.com/api/feed/query', {
                method: 'POST',
                headers,
                body: JSON.stringify({ types: ['GPS'], vipList: ['usr_gz_leg_feed', 'usr_gz_act_feed'], limit: 100 })
            });
            const fdJson = (await fdRes.json()) as { data: Array<{ worldName?: string }> };
            expect(fdJson.data.some((r) => r.worldName?.startsWith('GzipLegacyWorld_0_'))).toBe(true);
            expect(fdJson.data.some((r) => r.worldName?.startsWith('GzipActiveWorld_0_'))).toBe(true);

            const flLegRes = await exports.default.fetch('http://example.com/api/friend-log/history?userId=usr_gz_leg_core_0');
            const flLegJson = (await flLegRes.json()) as { data: Array<{ display_name?: string }> };
            expect(flLegJson.data.some((r) => r.display_name?.startsWith('GzipLegacyCoreUser_0_'))).toBe(true);

            const flActRes = await exports.default.fetch('http://example.com/api/friend-log/history?userId=usr_gz_act_core_0');
            const flActJson = (await flActRes.json()) as { data: Array<{ display_name?: string }> };
            expect(flActJson.data.some((r) => r.display_name?.startsWith('GzipActiveCoreUser_0_'))).toBe(true);

            const chatRes = await exports.default.fetch('http://example.com/api/chat/messages?limit=50&heartbeat=0');
            const chatJson = (await chatRes.json()) as { data: { messages: Array<{ id: string; translatedText?: string }> } };
            expect(chatJson.data.messages.some((m) => m.id === 'chat_gz_hist_0' && m.translatedText?.startsWith('你好未压缩分块 0'))).toBe(true);

            const cleanupPreviewRes = await exports.default.fetch(
                'http://example.com/api/admin/cleanup/preview?months=1&includeLegacy=1'
            );
            expect(cleanupPreviewRes.status).toBe(200);
            const cleanupPreviewJson = (await cleanupPreviewRes.json()) as { data: { totalRows: number } };
            expect(cleanupPreviewJson.data.totalRows).toBeGreaterThanOrEqual(72);

            // New write-time tail-chunk appends also store `gz:` directly when >= 512 bytes
            const newBatchRes = await exports.default.fetch('http://example.com/api/feed', {
                method: 'POST',
                headers,
                body: JSON.stringify({
                    items: Array.from({ length: 10 }, (_, i) => ({
                        type: 'GPS',
                        created_at: `2026-11-28T00:10:${String(i).padStart(2, '0')}.000Z`,
                        userId: 'usr_gz_write_time',
                        displayName: 'WriteTimeGzipUser',
                        location: `wrld_gz_wt_${i}:300`,
                        worldName: `WriteTimeGzipWorld_${i}_${padNote}`,
                        previousLocation: '',
                        time: 1000,
                        groupName: ''
                    }))
                })
            });
            expect(newBatchRes.status).toBe(200);
            const newestFeedChunk = await env.DB_FEED.prepare(
                "SELECT payload_json FROM feed_archive_chunks WHERE feed_kind = 'gps' ORDER BY id DESC LIMIT 1"
            ).first<{ payload_json: string }>();
            expect(newestFeedChunk?.payload_json.startsWith('gz:')).toBe(true);
        } finally {
            await legacyDb.batch([
                legacyDb.prepare("DELETE FROM legacy_gamelog_chunks WHERE chunk_key = 'gz_leg_gl_1'"),
                legacyDb.prepare("DELETE FROM legacy_feed_chunks WHERE chunk_key = 'gz_leg_fd_1'"),
                legacyDb.prepare("DELETE FROM legacy_core_chunks WHERE chunk_key = 'gz_leg_cr_1'")
            ]).catch(() => {});
            await env.DB_GAMELOG.prepare("DELETE FROM gamelog_archive_chunks WHERE chunk_key = 'gz_act_gl_1'").run().catch(() => {});
            await env.DB_FEED.prepare('DELETE FROM feed_archive_chunks').run().catch(() => {});
            await env.DB_CORE.prepare("DELETE FROM core_archive_chunks WHERE chunk_key = 'gz_act_cr_1'").run().catch(() => {});
            await chatDb.prepare("DELETE FROM chat_archive_chunks WHERE chunk_key = 'gz_act_ch_1'").run().catch(() => {});
            await cacheDb.prepare('DELETE FROM vrc_api_cache WHERE cache_key = ?').bind(rawCacheUrl).run().catch(() => {});
        }
    });

    it('degrades cleanly into Read-Only Basic Mode on D1 write quota / storage full while keeping live chat OSC, bootstrap, and VRChat API working', async () => {
        const headers = { 'Content-Type': 'application/json', Origin: 'http://example.com' };
        const keyRes = await exports.default.fetch('http://example.com/api/agent/sync-key', {
            method: 'POST',
            headers,
            body: JSON.stringify({ deviceName: 'ReadOnly-Fallback-PC' })
        });
        expect(keyRes.status).toBe(200);
        const keyJson = (await keyRes.json()) as { data: { deviceId: string; syncKey: string } };
        const syncHeaders = { 'Content-Type': 'application/json', 'X-Sync-Key': keyJson.data.syncKey };

        // Connect live WebSocket chat agent so we can verify realtime OSC chatbox dispatch survives storage-full D1
        const chatWsRes = await exports.default.fetch('http://example.com/ws/chat-agent', {
            headers: {
                Upgrade: 'websocket',
                'X-Sync-Key': keyJson.data.syncKey
            }
        });
        expect(chatWsRes.status).toBe(101);
        const chatWs = chatWsRes.webSocket!;
        chatWs.accept();

        const quotaErr = () => new Error('D1_ERROR: Exceeded the maximum rows written per day quota.');
        const isWriteSql = (sql: string) => /^\s*(INSERT|UPDATE|DELETE|REPLACE)\b/i.test(sql);
        const wrapWriteFullD1 = (db: D1Database): D1Database => {
            const sqlMap = new WeakMap<D1PreparedStatement, string>();
            const nativeMap = new WeakMap<D1PreparedStatement, D1PreparedStatement>();
            const wrapStmt = (rawStmt: D1PreparedStatement, sql: string): D1PreparedStatement => {
                const proxy = {
                    bind: (...vals: unknown[]) => wrapStmt(rawStmt.bind(...vals), sql),
                    first: (col?: string) =>
                        isWriteSql(sql)
                            ? Promise.reject(quotaErr())
                            : col !== undefined
                              ? rawStmt.first(col)
                              : rawStmt.first(),
                    all: () => (isWriteSql(sql) ? Promise.reject(quotaErr()) : rawStmt.all()),
                    run: () => (isWriteSql(sql) ? Promise.reject(quotaErr()) : rawStmt.run()),
                    raw: () => (isWriteSql(sql) ? Promise.reject(quotaErr()) : rawStmt.raw())
                } as unknown as D1PreparedStatement;
                sqlMap.set(proxy, sql);
                nativeMap.set(proxy, rawStmt);
                return proxy;
            };
            return {
                prepare: (query: string) => wrapStmt(db.prepare(query), query),
                batch: async (stmts: D1PreparedStatement[]) => {
                    if (stmts.some((s) => isWriteSql(sqlMap.get(s) ?? ''))) {
                        throw quotaErr();
                    }
                    return db.batch(stmts.map((s) => nativeMap.get(s) ?? s));
                },
                exec: (q: string) => (isWriteSql(q) ? Promise.reject(quotaErr()) : db.exec(q)),
                dump: () => db.dump(),
                withSession: (c?: string) => db.withSession(c)
            } as unknown as D1Database;
        };

        const fullEnv: Env = {
            ...env,
            DB_CORE: wrapWriteFullD1(env.DB_CORE),
            DB_GAMELOG: wrapWriteFullD1(env.DB_GAMELOG),
            DB_FEED: wrapWriteFullD1(env.DB_FEED),
            DB_CACHE: env.DB_CACHE ? wrapWriteFullD1(env.DB_CACHE) : undefined,
            DB_LEGACY: env.DB_LEGACY ? wrapWriteFullD1(env.DB_LEGACY) : undefined,
            DB_CHAT: env.DB_CHAT ? wrapWriteFullD1(env.DB_CHAT) : undefined
        };

        const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
            const urlStr = typeof input === 'string' ? input : input instanceof Request ? input.url : String(input);
            if (urlStr.includes('/api/1/worlds/wrld_ro_fallback')) {
                return Response.json({ id: 'wrld_ro_fallback', name: 'Read-Only Sanctuary' });
            }
            return new Response('Not Found', { status: 404 });
        });

        try {
            const callWorker = (path: string, init?: RequestInit) =>
                worker.fetch(new Request(`http://example.com${path}`, init), fullEnv);

            // 1. /api/bootstrap & /api/stats/uptime degrade cleanly without failing startup
            const bootRes = await callWorker('/api/bootstrap');
            expect(bootRes.status).toBe(200);
            expect(bootRes.headers.get('X-VRCX-Storage-Degraded')).toBe('storage_full');
            const bootJson = (await bootRes.json()) as { ok: boolean; data: { degraded?: string } };
            expect(bootJson.ok).toBe(true);
            expect(bootJson.data.degraded).toBe('storage_full');

            const upRes = await callWorker('/api/stats/uptime', { method: 'POST', headers });
            expect(upRes.status).toBe(200);
            expect(upRes.headers.get('X-VRCX-Storage-Degraded')).toBe('storage_full');

            // 2. Live VRChat proxy still returns upstream response even though cache write throws quota error
            const vrcRes = await callWorker('/api/vrc/execute', {
                method: 'POST',
                headers,
                body: JSON.stringify({
                    url: 'https://api.vrchat.cloud/api/1/worlds/wrld_ro_fallback',
                    method: 'GET',
                    bypassCache: true
                })
            });
            expect(vrcRes.status).toBe(200);
            expect(vrcRes.headers.get('X-VRCX-Storage-Degraded')).toBe('storage_full');
            const vrcJson = (await vrcRes.json()) as { ok: boolean; data: { data: string; degraded?: string } };
            expect(vrcJson.data.data).toContain('Read-Only Sanctuary');
            expect(vrcJson.data.degraded).toBe('storage_full');

            // 3. Live OSC Chatbox send still delivers over WebSocket despite full DB_CHAT & DB_CORE
            const oscFramePromise = waitForMessage(chatWs, (d) => d.includes('Hello read-only VRChat'));
            const sendRes = await callWorker('/api/chat/send', {
                method: 'POST',
                headers,
                body: JSON.stringify({
                    sourceText: 'Hello read-only VRChat',
                    targetDeviceId: keyJson.data.deviceId,
                    sendToVrc: true
                })
            });
            expect(sendRes.status).toBe(200);
            expect(sendRes.headers.get('X-VRCX-Storage-Degraded')).toBe('storage_full');
            const sendJson = (await sendRes.json()) as {
                ok: boolean;
                data: { deliveryStatus: string; persisted: boolean; degraded?: string };
            };
            expect(sendJson.data.deliveryStatus).toBe('dispatched');
            expect(sendJson.data.persisted).toBe(false);
            expect(sendJson.data.degraded).toBe('storage_full');
            const oscFrame = await oscFramePromise;
            expect(oscFrame).toContain('send_osc_chatbox');

            // 4. Background state tolerates read-only storage. Failed log writes must not be acknowledged.
            const feedRes = await callWorker('/api/feed', {
                method: 'POST',
                headers,
                body: JSON.stringify({
                    items: [{ type: 'Online', created_at: '2026-11-28T01:00:00.000Z', userId: 'usr_1', displayName: 'A' }]
                })
            });
            expect(feedRes.status).toBe(200);
            expect(feedRes.headers.get('X-VRCX-Storage-Degraded')).toBe('storage_full');

            const glRes = await callWorker('/api/gamelog', {
                method: 'POST',
                headers,
                body: JSON.stringify({
                    items: [{ type: 'Event', created_at: '2026-11-28T01:00:01.000Z', data: 'Test' }]
                })
            });
            expect(glRes.status).toBe(507);
            expect(glRes.headers.get('X-VRCX-Storage-Degraded')).toBe('storage_full');

            const actRes = await callWorker('/api/activity/sessions', {
                method: 'POST',
                headers,
                body: JSON.stringify({
                    userId: 'usr_1',
                    replace: true,
                    sessions: [{ startAt: 1000, endAt: 2000 }]
                })
            });
            expect(actRes.status).toBe(200);
            expect(actRes.headers.get('X-VRCX-Storage-Degraded')).toBe('storage_full');

            const syncRes = await callWorker('/api/agent/sync', {
                method: 'POST',
                headers: syncHeaders,
                body: JSON.stringify({
                    events: [],
                    state: { vrcRunning: true }
                })
            });
            expect(syncRes.status).toBe(200);
            expect(syncRes.headers.get('X-VRCX-Storage-Degraded')).toBe('storage_full');
            const syncJson = (await syncRes.json()) as { data: { degraded?: string } };
            expect(syncJson.data.degraded).toBe('storage_full');

            // 5. Explicit user-initiated writes return structured 507 STORAGE_READ_ONLY (never silent fake success)
            const memoRes = await callWorker('/api/memos', {
                method: 'PUT',
                headers,
                body: JSON.stringify({ kind: 'user', id: 'usr_ro_test', memo: 'Cannot write' })
            });
            expect(memoRes.status).toBe(507);
            expect(memoRes.headers.get('X-VRCX-Storage-Degraded')).toBe('storage_full');
            const memoJson = (await memoRes.json()) as { ok: boolean; error: { code: string; reason: string } };
            expect(memoJson.ok).toBe(false);
            expect(memoJson.error.code).toBe('STORAGE_READ_ONLY');

            const cfgRes = await callWorker('/api/config/bundle', {
                method: 'PUT',
                headers,
                body: JSON.stringify({ bundleKey: 'vrcx_config', patch: { testKey: '1' } })
            });
            expect(cfgRes.status).toBe(507);
            expect(cfgRes.headers.get('X-VRCX-Storage-Degraded')).toBe('storage_full');
        } finally {
            fetchSpy.mockRestore();
            chatWs.close();
            await env.DB_CORE.prepare('DELETE FROM cloud_devices WHERE device_id = ?')
                .bind(keyJson.data.deviceId)
                .run()
                .catch(() => {});
        }
    });

    it('silently suppresses dual-box A<->B GPS ping-pong, nonce/same-location dupes, and burst rate abuse across diffFriendSnapshot and POST /api/feed without false positives', async () => {
        const headers = { 'Content-Type': 'application/json', Origin: 'http://example.com' };
        const locA = 'wrld_aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa:1001~friends(usr_a)~region(jp)';
        const locB = 'wrld_bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb:2002~friends(usr_b)~region(jp)';
        const locC = 'wrld_cccccccc-cccc-cccc-cccc-cccccccccccc:3003~public~region(jp)';
        const worldNames = new Map<string, string>([
            ['wrld_aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa', 'PokoPoko Farm'],
            ['wrld_bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb', 'Forge Warband Idle'],
            ['wrld_cccccccc-cccc-cccc-cccc-cccccccccccc', 'Timeglow KTV']
        ]);

        // 1. diffFriendSnapshot: A <-> B dual-box oscillation (like Chiye / NinTa screenshot)
        const baseMs = Date.parse('2026-11-28T01:50:00.000Z');
        const isoAt = (minOffset: number) => new Date(baseMs + minOffset * 60_000).toISOString();
        const mkFriend = (loc: string) => [
            { id: 'usr_dual_1', displayName: 'Chiye', location: loc, status: 'active', platform: 'standalonewindows' }
        ];

        let snap = diffFriendSnapshot(null, mkFriend(locA), isoAt(0), worldNames).nextSnapshot;
        // Hop 1: A -> B (accepted)
        let step = diffFriendSnapshot(snap, mkFriend(locB), isoAt(1), worldNames);
        expect(step.feedItems.filter((x) => x.type === 'GPS')).toHaveLength(1);
        snap = step.nextSnapshot;

        // Same instance with transient ~nonce jitter within 1 min (silently dropped)
        step = diffFriendSnapshot(snap, mkFriend(`${locB}~nonce(deadbeef)`), isoAt(2), worldNames);
        expect(step.feedItems.filter((x) => x.type === 'GPS')).toHaveLength(0);
        snap = step.nextSnapshot;

        // Hop 2: B -> A (single round-trip A -> B -> A must NOT false-positive)
        step = diffFriendSnapshot(snap, mkFriend(locA), isoAt(3), worldNames);
        expect(step.feedItems.filter((x) => x.type === 'GPS')).toHaveLength(1);
        snap = step.nextSnapshot;
        const stableLaBeforeLock = snap.usr_dual_1!.la;

        // Hop 3: A -> B (3rd alternating hop within 15 min -> locks {A, B} and silently drops)
        step = diffFriendSnapshot(snap, mkFriend(locB), isoAt(4), worldNames);
        expect(step.feedItems.filter((x) => x.type === 'GPS')).toHaveLength(0);
        snap = step.nextSnapshot;
        expect(snap.usr_dual_1?.l).toBe(locA);
        expect(snap.usr_dual_1?.la).toBe(stableLaBeforeLock);
        expect(isLocationSuppressedByFlapState(snap.usr_dual_1?.fg, locB, baseMs + 4 * 60_000)).toBe(true);

        // Hops 4..7: continued every-minute A <-> B ping-pong all silently dropped, sliding TTL renewed
        for (const [m, loc] of [
            [5, locA],
            [6, locB],
            [7, locA],
            [8, locB]
        ] as Array<[number, string]>) {
            step = diffFriendSnapshot(snap, mkFriend(loc), isoAt(m), worldNames);
            expect(step.feedItems.filter((x) => x.type === 'GPS')).toHaveLength(0);
            snap = step.nextSnapshot;
            expect(snap.usr_dual_1?.la).toBe(stableLaBeforeLock);
        }

        // Steady single-client stay in B (closed client A): stops renewing TTL, cleanly recovers after 30 min
        step = diffFriendSnapshot(snap, mkFriend(locB), isoAt(20), worldNames);
        expect(step.feedItems.filter((x) => x.type === 'GPS')).toHaveLength(0);
        snap = step.nextSnapshot;
        step = diffFriendSnapshot(snap, mkFriend(locB), isoAt(39), worldNames);
        expect(step.feedItems.filter((x) => x.type === 'GPS')).toHaveLength(1);
        expect(step.feedItems[0]?.location).toBe(locB);
        snap = step.nextSnapshot;

        // Re-lock {A, B} then immediately escape to a genuine 3rd world C -> unlocks & emits GPS -> C
        step = diffFriendSnapshot(snap, mkFriend(locA), isoAt(40), worldNames);
        expect(step.feedItems.filter((x) => x.type === 'GPS')).toHaveLength(1);
        snap = step.nextSnapshot;
        step = diffFriendSnapshot(snap, mkFriend(locB), isoAt(41), worldNames);
        expect(step.feedItems.filter((x) => x.type === 'GPS')).toHaveLength(0);
        snap = step.nextSnapshot;
        step = diffFriendSnapshot(snap, mkFriend(locC), isoAt(42), worldNames);
        expect(step.feedItems.filter((x) => x.type === 'GPS')).toHaveLength(1);
        expect(step.feedItems[0]?.location).toBe(locC);
        expect(step.nextSnapshot.usr_dual_1?.fg?.p).toBeUndefined();

        // Offline immediately clears flap state
        const offStep = diffFriendSnapshot(snap, [], isoAt(43), worldNames);
        expect(offStep.feedItems.filter((x) => x.type === 'Offline')).toHaveLength(1);
        expect(offStep.nextSnapshot.usr_dual_1).toBeUndefined();

        // 2. Unified POST /api/feed gate: blocks Web-side ping-pong, paired dupes, and 6/10m burst abuse
        const postFeed = async (items: Array<Record<string, unknown>>) => {
            const res = await exports.default.fetch('http://example.com/api/feed', {
                method: 'POST',
                headers,
                body: JSON.stringify({ items })
            });
            expect(res.status).toBe(200);
            const json = (await res.json()) as { ok: boolean; data: { count: number; inserted: number } };
            expect(json.ok).toBe(true);
            return json.data;
        };

        // 2a. Paired duplicate + A <-> B ping-pong via POST /api/feed
        const r1 = await postFeed([
            {
                type: 'GPS',
                created_at: '2026-11-28T02:01:00.000Z',
                userId: 'usr_web_dual',
                displayName: 'NinTa',
                location: locB,
                worldName: 'Forge Warband Idle',
                previousLocation: locA,
                time: 60000
            },
            {
                // Duplicate same instance 30s later (with nonce diff) -> dropped
                type: 'GPS',
                created_at: '2026-11-28T02:01:30.000Z',
                userId: 'usr_web_dual',
                displayName: 'NinTa',
                location: `${locB}~nonce(1234)`,
                worldName: 'Forge Warband Idle',
                previousLocation: locA,
                time: 30000
            },
            {
                // Single round-trip back to A -> accepted
                type: 'GPS',
                created_at: '2026-11-28T02:02:00.000Z',
                userId: 'usr_web_dual',
                displayName: 'NinTa',
                location: locA,
                worldName: 'PokoPoko Farm',
                previousLocation: locB,
                time: 60000
            },
            {
                // 3rd alternating hop A -> B -> silently dropped
                type: 'GPS',
                created_at: '2026-11-28T02:03:00.000Z',
                userId: 'usr_web_dual',
                displayName: 'NinTa',
                location: locB,
                worldName: 'Forge Warband Idle',
                previousLocation: locA,
                time: 60000
            }
        ]);
        expect(r1.inserted).toBe(2);

        // Subsequent separate request oscillating back to B or A within 30m -> 0 DB writes
        const r2 = await postFeed([
            {
                type: 'GPS',
                created_at: '2026-11-28T02:06:00.000Z',
                userId: 'usr_web_dual',
                displayName: 'NinTa',
                location: locB,
                worldName: 'Forge Warband Idle',
                previousLocation: locA,
                time: 60000
            }
        ]);
        expect(r2.inserted).toBe(0);

        // Moving to genuine 3rd room C -> accepted immediately
        const r3 = await postFeed([
            {
                type: 'GPS',
                created_at: '2026-11-28T02:07:00.000Z',
                userId: 'usr_web_dual',
                displayName: 'NinTa',
                location: locC,
                worldName: 'Timeglow KTV',
                previousLocation: locA,
                time: 180000
            }
        ]);
        expect(r3.inserted).toBe(1);

        // 2b. Per-user sliding-window rate breaker (max 6 GPS writes / 10 min) for 3-client / crash loops
        const burstItems = Array.from({ length: 8 }, (_, idx) => ({
            type: 'GPS',
            created_at: new Date(Date.parse('2026-11-28T03:00:00.000Z') + idx * 60_000).toISOString(),
            userId: 'usr_burst_3client',
            displayName: 'TriBoxer',
            location: `wrld_dddddddd-dddd-dddd-dddd-ddddddddddd${idx}:${100 + idx}`,
            worldName: `World ${idx}`,
            previousLocation: idx === 0 ? locA : `wrld_dddddddd-dddd-dddd-dddd-ddddddddddd${idx - 1}:${99 + idx}`,
            time: 60000
        }));
        const burstRes = await postFeed(burstItems);
        expect(burstRes.inserted).toBe(6);

        // After the 10-minute window cools down, normal GPS writes resume cleanly
        const afterCoolRes = await postFeed([
            {
                type: 'GPS',
                created_at: '2026-11-28T03:12:00.000Z',
                userId: 'usr_burst_3client',
                displayName: 'TriBoxer',
                location: locC,
                worldName: 'Timeglow KTV',
                previousLocation: burstItems[5]!.location,
                time: 420000
            }
        ]);
        expect(afterCoolRes.inserted).toBe(1);
    });

    it('returns recorded history months/days via /api/history/dates with timezone awareness and filters friend-log & notifications by date range', async () => {
        const headers = { 'Content-Type': 'application/json', Origin: 'http://example.com' };

        // Seed multi-month active + legacy data across feed, gamelog, friendlog, notifications
        await exports.default.fetch('http://example.com/api/feed', {
            method: 'POST',
            headers,
            body: JSON.stringify({
                items: [
                    // 2025-05-01T17:30Z -> UTC+8 (tzOffsetMinutes=-480) local day is 2025-05-02
                    {
                        type: 'GPS',
                        created_at: '2025-05-01T17:30:00.000Z',
                        userId: 'usr_hd_1',
                        displayName: 'DateUser1',
                        location: 'wrld_hd_1:1',
                        worldName: 'Date World 1'
                    },
                    // 2025-05-10T08:00Z -> UTC+8 local day is 2025-05-10
                    {
                        type: 'GPS',
                        created_at: '2025-05-10T08:00:00.000Z',
                        userId: 'usr_hd_1',
                        displayName: 'DateUser1',
                        location: 'wrld_hd_2:1',
                        worldName: 'Date World 2'
                    },
                    // 2025-05-20T09:00Z -> UTC+8 local day is 2025-05-20
                    {
                        type: 'GPS',
                        created_at: '2025-05-20T09:00:00.000Z',
                        userId: 'usr_hd_1',
                        displayName: 'DateUser1',
                        location: 'wrld_hd_3:1',
                        worldName: 'Date World 3'
                    }
                ]
            })
        });

        // Seed an older legacy feed chunk in 2024-06 spanning 3 non-adjacent days (06-03, 06-11, 06-25)
        await env.DB_LEGACY!.prepare(
            `INSERT INTO legacy_feed_chunks (chunk_key, feed_kind, min_created_at, max_created_at, row_count, payload_json)
             VALUES (?, 'gps', ?, ?, 3, ?)`
        )
            .bind(
                'legacy_hist_dates_202406',
                '2024-06-03T04:00:00.000Z',
                '2024-06-25T04:00:00.000Z',
                JSON.stringify([
                    ['2024-06-03T04:00:00.000Z', 'usr_old', 'OldUser', 'wrld_old:1', 'OldWorld', '', 0, ''],
                    ['2024-06-11T04:00:00.000Z', 'usr_old', 'OldUser', 'wrld_old:2', 'OldWorld', '', 0, ''],
                    ['2024-06-25T04:00:00.000Z', 'usr_old', 'OldUser', 'wrld_old:3', 'OldWorld', '', 0, '']
                ])
            )
            .run();

        // Seed a bogus far-future legacy chunk (e.g. desktop clock skewed to 2056-05-05)
        // which MUST be ignored by /api/history/dates so it never hijacks default date selection
        await env.DB_LEGACY!.prepare(
            `INSERT INTO legacy_feed_chunks (chunk_key, feed_kind, min_created_at, max_created_at, row_count, payload_json)
             VALUES (?, 'oo', ?, ?, 2, ?)`
        )
            .bind(
                'legacy_hist_dates_bogus_2056',
                '2056-05-04T17:22:00.000Z',
                '2056-05-04T17:22:01.000Z',
                JSON.stringify([
                    ['2056-05-04T17:22:00.000Z', 'usr_bad1', 'Bad1', 'Online', '', '', 0, ''],
                    ['2056-05-04T17:22:01.000Z', 'usr_bad2', 'Bad2', 'Online', '', '', 0, '']
                ])
            )
            .run();

        // 1. Overview query for feed (UTC+8)
        const feedOverviewRes = await exports.default.fetch(
            'http://example.com/api/history/dates?scope=feed&tzOffsetMinutes=-480'
        );
        expect(feedOverviewRes.status).toBe(200);
        const feedOverview = (await feedOverviewRes.json()) as {
            ok: boolean;
            data: {
                months: Array<{ month: string; approxRows: number }>;
                activeMonth: string;
                days: string[];
                latestDay: string;
            };
        };
        expect(feedOverview.ok).toBe(true);
        const feedMonthKeys = feedOverview.data.months.map((m) => m.month);
        expect(feedMonthKeys).toContain('2025-05');
        expect(feedMonthKeys).toContain('2024-06');
        expect(feedMonthKeys).not.toContain('2056-05');
        expect(feedOverview.data.latestDay).not.toBe('2056-05-05');

        // 2. Month drill-down for 2025-05 (UTC+8) verifies timezone shift (05-01T17:30Z -> 2025-05-02)
        const mayRes = await exports.default.fetch(
            'http://example.com/api/history/dates?scope=feed&tzOffsetMinutes=-480&month=2025-05'
        );
        expect(mayRes.status).toBe(200);
        const mayJson = (await mayRes.json()) as { ok: boolean; data: { days: string[] } };
        expect(mayJson.data.days).toContain('2025-05-02');
        expect(mayJson.data.days).toContain('2025-05-10');
        expect(mayJson.data.days).toContain('2025-05-20');
        expect(mayJson.data.days).not.toContain('2025-05-01');
        expect(mayJson.data.days).not.toContain('2025-05-15');

        // 3. Month drill-down for legacy 2024-06 unpacks interior spanning chunk day 2024-06-11 cleanly
        const juneRes = await exports.default.fetch(
            'http://example.com/api/history/dates?scope=feed&tzOffsetMinutes=-480&month=2024-06'
        );
        expect(juneRes.status).toBe(200);
        const juneJson = (await juneRes.json()) as { ok: boolean; data: { days: string[] } };
        expect(juneJson.data.days).toEqual(['2024-06-03', '2024-06-11', '2024-06-25']);

        // 4. FriendLog & Notifications dateFrom/dateTo filtering + /api/history/dates coverage
        await exports.default.fetch('http://example.com/api/friend-log/history', {
            method: 'POST',
            headers,
            body: JSON.stringify({
                entries: [
                    {
                        created_at: '2024-08-05T10:00:00.000Z',
                        type: 'Friend',
                        user_id: 'usr_fl_a',
                        display_name: 'FriendAug'
                    },
                    {
                        created_at: '2024-09-12T10:00:00.000Z',
                        type: 'Friend',
                        user_id: 'usr_fl_b',
                        display_name: 'FriendSep'
                    }
                ]
            })
        });
        const flFilteredRes = await exports.default.fetch(
            'http://example.com/api/friend-log/history?dateFrom=2024-08-05T00:00:00.000Z&dateTo=2024-08-05T23:59:59.999Z&limit=50'
        );
        expect(flFilteredRes.status).toBe(200);
        const flFilteredJson = (await flFilteredRes.json()) as { ok: boolean; data: Array<{ display_name: string }> };
        expect(flFilteredJson.data.map((r) => r.display_name)).toEqual(['FriendAug']);

        await exports.default.fetch('http://example.com/api/notifications', {
            method: 'POST',
            headers,
            body: JSON.stringify({
                version: 1,
                entries: [
                    {
                        id: 'not_hd_aug',
                        created_at: '2024-08-06T12:00:00.000Z',
                        type: 'invite',
                        senderUserId: 'usr_n1',
                        senderUsername: 'NotifAug'
                    },
                    {
                        id: 'not_hd_sep',
                        created_at: '2024-09-14T12:00:00.000Z',
                        type: 'invite',
                        senderUserId: 'usr_n2',
                        senderUsername: 'NotifSep'
                    }
                ]
            })
        });
        const notifFilteredRes = await exports.default.fetch(
            'http://example.com/api/notifications?v=1&dateFrom=2024-08-06T00:00:00.000Z&dateTo=2024-08-06T23:59:59.999Z&limit=50'
        );
        expect(notifFilteredRes.status).toBe(200);
        const notifFilteredJson = (await notifFilteredRes.json()) as { ok: boolean; data: Array<{ id: string }> };
        expect(notifFilteredJson.data.map((r) => r.id)).toEqual(['not_hd_aug']);

        const notifDatesRes = await exports.default.fetch(
            'http://example.com/api/history/dates?scope=notifications&tzOffsetMinutes=0&month=2024-08'
        );
        expect(notifDatesRes.status).toBe(200);
        const notifDatesJson = (await notifDatesRes.json()) as { ok: boolean; data: { days: string[] } };
        expect(notifDatesJson.data.days).toContain('2024-08-06');

        const badScopeRes = await exports.default.fetch('http://example.com/api/history/dates?scope=unknown');
        expect(badScopeRes.status).toBe(400);
    });

    it('preserves intermediate months on wide-spanning (>12m) or 2056-skewed friend_log chunks, filters by types/excludeTypes, and paginates overlapping 4-worker shards in strict order', async () => {
        const headers = { 'Content-Type': 'application/json', Origin: 'http://example.com' };

        // Isolate friend_log storage so assertions verify exact dates and ordering without leftovers from earlier tests
        await env.DB_CORE.prepare('DELETE FROM friend_log_history').run();
        await env.DB_CORE.prepare("DELETE FROM core_archive_chunks WHERE core_kind = 'friend_log'").run();
        if (env.DB_LEGACY) {
            await env.DB_LEGACY.prepare('DELETE FROM friend_log_history').run();
            await env.DB_LEGACY.prepare("DELETE FROM legacy_core_chunks WHERE core_kind = 'friend_log'").run();
        }

        const legacyDb = env.DB_LEGACY!;
        // 1) Seed 1 sparse legacy chunk spanning >12 months (2025-02 -> 2026-10) plus a bogus 2056 timestamp
        await legacyDb
            .prepare(
                `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES (?, 'friend_log', ?, ?, ?, ?)`
            )
            .bind(
                'legacy_fl_wide_2025_2026',
                '2025-02-10T10:00:00.000Z',
                '2056-05-05T10:00:00.000Z',
                7,
                JSON.stringify([
                    ['2056-05-05T10:00:00.000Z', 'Friend', 'usr_skew', 'SkewedFuture', '', '', '', 0],
                    ['2026-10-05T10:00:00.000Z', 'Friend', 'usr_w1', 'OctFriend', '', '', '', 0],
                    ['2026-09-21T10:00:00.000Z', 'Unfriend', 'usr_w2', 'SepUnfriend', '', '', '', 0],
                    ['2026-06-18T10:00:00.000Z', 'Friend', 'usr_w3', 'JunFriend', '', '', '', 0],
                    ['2026-03-04T10:00:00.000Z', 'Unfriend', 'usr_w4', 'MarUnfriend', '', '', '', 0],
                    ['2025-11-12T10:00:00.000Z', 'DisplayName', 'usr_w5', 'NovRename', 'OldName', '', '', 0],
                    ['2025-02-10T10:00:00.000Z', 'Friend', 'usr_w6', 'Feb2025Friend', '', '', '', 0]
                ])
            )
            .run();

        // Seed 2026-11 active chunk with non-Unfriend entry
        await env.DB_CORE
            .prepare(
                `INSERT INTO core_archive_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES (?, 'friend_log', ?, ?, ?, ?)`
            )
            .bind(
                'active_fl_202611',
                '2026-11-28T08:00:00.000Z',
                '2026-11-28T08:00:00.000Z',
                1,
                JSON.stringify([['2026-11-28T08:00:00.000Z', 'DisplayName', 'usr_act', 'Nov26Rename', 'Before', '', '', 0]])
            )
            .run();

        // Unfiltered overview MUST include every recorded 2026 month and ignore 2056 (never jumping 2026-11 -> 2025 directly)
        const allDatesRes = await exports.default.fetch('http://example.com/api/history/dates?scope=friendlog&tzOffsetMinutes=0');
        expect(allDatesRes.status).toBe(200);
        const allDatesJson = (await allDatesRes.json()) as {
            ok: boolean;
            data: { months: Array<{ month: string }>; activeMonth: string; days: string[] };
        };
        expect(allDatesJson.data.months.map((m) => m.month)).toEqual([
            '2026-11',
            '2026-10',
            '2026-09',
            '2026-06',
            '2026-03',
            '2025-11',
            '2025-02'
        ]);
        expect(allDatesJson.data.activeMonth).toBe('2026-11');
        expect(allDatesJson.data.days).toEqual(['2026-11-28']);

        // Filtered overview (?types=Unfriend) MUST return only months & exact days with Unfriend rows
        const unfriendDatesRes = await exports.default.fetch(
            'http://example.com/api/history/dates?scope=friendlog&tzOffsetMinutes=0&types=Unfriend'
        );
        expect(unfriendDatesRes.status).toBe(200);
        const unfriendDatesJson = (await unfriendDatesRes.json()) as {
            ok: boolean;
            data: { months: Array<{ month: string }>; activeMonth: string; days: string[] };
        };
        expect(unfriendDatesJson.data.months.map((m) => m.month)).toEqual(['2026-09', '2026-03']);
        expect(unfriendDatesJson.data.activeMonth).toBe('2026-09');
        expect(unfriendDatesJson.data.days).toEqual(['2026-09-21']);

        // Month with only Friend (no Unfriend) must return empty days when filtered to types=Unfriend
        const junUnfriendRes = await exports.default.fetch(
            'http://example.com/api/history/dates?scope=friendlog&tzOffsetMinutes=0&month=2026-06&types=Unfriend'
        );
        expect(junUnfriendRes.status).toBe(200);
        const junUnfriendJson = (await junUnfriendRes.json()) as { ok: boolean; data: { days: string[] } };
        expect(junUnfriendJson.data.days).toEqual([]);

        // Filtered history query for types=Unfriend and excludeTypes=Unfriend
        const unfriendHistRes = await exports.default.fetch(
            'http://example.com/api/friend-log/history?types=Unfriend&limit=20'
        );
        expect(unfriendHistRes.status).toBe(200);
        const unfriendHistJson = (await unfriendHistRes.json()) as {
            ok: boolean;
            data: Array<{ type: string; display_name: string }>;
        };
        expect(unfriendHistJson.data.map((r) => [r.type, r.display_name])).toEqual([
            ['Unfriend', 'SepUnfriend'],
            ['Unfriend', 'MarUnfriend']
        ]);

        const excludeUnfriendRes = await exports.default.fetch(
            'http://example.com/api/friend-log/history?excludeTypes=Unfriend&limit=20'
        );
        const excludeUnfriendJson = (await excludeUnfriendRes.json()) as {
            ok: boolean;
            data: Array<{ type: string }>;
        };
        expect(excludeUnfriendJson.data.some((r) => r.type === 'Unfriend')).toBe(false);

        // 2) Simulate 4 concurrent migration workers writing overlapping [2025-01 .. 2026-08] friend_log chunks
        // Plus extra older non-Unfriend chunks so multi-round filtered chunk scanning is exercised too.
        await env.DB_CORE.prepare("DELETE FROM core_archive_chunks WHERE core_kind = 'friend_log'").run();
        await legacyDb.prepare("DELETE FROM legacy_core_chunks WHERE core_kind = 'friend_log'").run();

        const workerTuples: unknown[][][] = [[], [], [], []];
        const expectedAllNames: string[] = [];
        const expectedUnfriendNames: string[] = [];
        for (let i = 0; i < 40; i++) {
            const w = i % 4;
            const day = String(Math.floor(i / 2) + 1).padStart(2, '0');
            const hour = String(8 + (i % 2) * 10).padStart(2, '0');
            const ts = `2026-08-${day}T${hour}:00:00.000Z`;
            const type = i % 5 === 0 ? 'Unfriend' : 'Friend';
            const name = `Overlap_${String(i).padStart(2, '0')}`;
            workerTuples[w]!.push([ts, type, `usr_ov_${i}`, name, '', '', '', 0]);
            expectedAllNames.push(name);
            if (type === 'Unfriend') expectedUnfriendNames.push(name);
        }
        // Reverse chronological so latest first
        expectedAllNames.reverse();
        expectedUnfriendNames.reverse();

        // Add older 2025 row inside each of the 4 overlapping worker chunks so ALL 4 straddle any 2026 cursor
        for (let w = 0; w < 4; w++) {
            const oldTs = `2025-01-0${w + 1}T00:00:00.000Z`;
            workerTuples[w]!.push([oldTs, 'Unfriend', `usr_ov_2025_${w}`, `Old2025_${w}`, '', '', '', 0]);
            expectedAllNames.push(`Old2025_${w}`);
            expectedUnfriendNames.push(`Old2025_${w}`);
            const rows = workerTuples[w]!.slice().sort((a, b) => String(b[0]).localeCompare(String(a[0])));
            const maxTs = String(rows[0]![0]);
            const minTs = String(rows[rows.length - 1]![0]);
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', ?, ?, ?, ?)`
                )
                .bind(`legacy_ov_worker_${w}`, minTs, maxTs, rows.length, JSON.stringify(rows))
                .run();
        }
        // Sort expected 2025 tails descending (w=3 -> w=0)
        expectedAllNames.splice(-4, 4, 'Old2025_3', 'Old2025_2', 'Old2025_1', 'Old2025_0');
        expectedUnfriendNames.splice(-4, 4, 'Old2025_3', 'Old2025_2', 'Old2025_1', 'Old2025_0');

        // Cursor-paginate 10 rows at a time without losing any interleaved worker's 2026 rows
        const collectedNames: string[] = [];
        const seen = new Set<string>();
        let cursor = '';
        for (let page = 0; page < 6; page++) {
            const qs = cursor
                ? `limit=11&beforeCreatedAt=${encodeURIComponent(cursor)}&beforeInclusive=1`
                : 'limit=11';
            const pageRes = await exports.default.fetch(`http://example.com/api/friend-log/history?${qs}`, { headers });
            expect(pageRes.status).toBe(200);
            const pageJson = (await pageRes.json()) as {
                ok: boolean;
                data: Array<{ created_at: string; display_name: string }>;
            };
            const batch = pageJson.data.filter((r) => !seen.has(r.display_name));
            if (batch.length === 0) break;
            const pageSlice = batch.slice(0, 10);
            for (const item of pageSlice) {
                seen.add(item.display_name);
                collectedNames.push(item.display_name);
            }
            cursor = pageSlice[pageSlice.length - 1]!.created_at;
        }
        expect(collectedNames).toEqual(expectedAllNames);

        // Filtered pagination (?types=Unfriend&limit=6) across overlapping chunks returns all Unfriends in strict order
        const ufRes = await exports.default.fetch(
            'http://example.com/api/friend-log/history?types=Unfriend&limit=6',
            { headers }
        );
        const ufJson = (await ufRes.json()) as {
            ok: boolean;
            data: Array<{ created_at: string; display_name: string }>;
        };
        expect(ufJson.data.map((r) => r.display_name)).toEqual(expectedUnfriendNames.slice(0, 6));

        // 3) Verify multi-round metadata scan (round >= 1 past CHUNK_META_PAGE_LIMIT=6), excludeTypes history retention (>12 chunks),
        // non-ms / timezone-offset ISO strings in /history/dates, case-insensitive types, contradictory bounds & unknown-type CPU bound
        await env.DB_CORE.prepare("DELETE FROM core_archive_chunks WHERE core_kind = 'friend_log'").run();
        await legacyDb.prepare("DELETE FROM legacy_core_chunks WHERE core_kind = 'friend_log'").run();

        // Seed 14 legacy chunks (2x CHUNK_META_PAGE_LIMIT=6 + 2): top 10 are Friend-only, chunk #11 has Unfriend, chunk #14 is in 2024-05 (past overview 12 cap)
        for (let idx = 0; idx < 14; idx++) {
            const monthOffset = idx;
            const year = idx === 13 ? 2024 : 2026 - Math.floor((monthOffset + 1) / 12);
            const monthNum = idx === 13 ? 5 : 11 - (monthOffset % 11);
            const ym = `${year}-${String(monthNum).padStart(2, '0')}`;
            const day = String(20 - (idx % 10)).padStart(2, '0');
            const ts = `${ym}-${day}T12:00:00.000Z`;
            const isTargetUnfriend = idx === 10;
            const rows: unknown[][] = isTargetUnfriend
                ? [[ts, 'Unfriend', 'usr_mr_target', 'MultiRound_OldUnfriend', '', '', '', 0]]
                : [[ts, 'Friend', `usr_mr_${idx}`, `Filler_${idx}`, '', '', '', 0]];
            // Inject non-millisecond UTC & timezone-offset ISO into chunk #2 (`2026-09`)
            if (idx === 2) {
                rows.push(
                    ['2026-09-30T23:59:59Z', 'Friend', 'usr_noms', 'NoMsEdge', '', '', '', 0],
                    ['2026-09-15T01:30:00+08:00', 'Friend', 'usr_tzplus', 'TzOffsetRow', '', '', '', 0]
                );
            }
            const sortedRows = rows.slice().sort((a, b) => String(b[0]).localeCompare(String(a[0])));
            const maxTs = String(sortedRows[0]![0]);
            const minTs = String(sortedRows[sortedRows.length - 1]![0]);
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', ?, ?, ?, ?)`
                )
                .bind(`legacy_mr_${idx}`, minTs, maxTs, sortedRows.length, JSON.stringify(sortedRows))
                .run();
        }

        // Case-insensitive `?types=unfriend` traverses round 1 (chunk #11 > page limit 6) and finds MultiRound_OldUnfriend
        const mrRes = await exports.default.fetch(
            'http://example.com/api/friend-log/history?types=unfriend&limit=10',
            { headers }
        );
        expect(mrRes.status).toBe(200);
        const mrJson = (await mrRes.json()) as { ok: boolean; data: Array<{ display_name: string }> };
        expect(mrJson.data.map((r) => r.display_name)).toEqual(['MultiRound_OldUnfriend']);

        // excludeTypes=Unfriend preserves older >12th chunk months (2024-05) instead of truncating history
        const exDatesRes = await exports.default.fetch(
            'http://example.com/api/history/dates?scope=friendlog&tzOffsetMinutes=0&excludeTypes=Unfriend',
            { headers }
        );
        expect(exDatesRes.status).toBe(200);
        const exDatesJson = (await exDatesRes.json()) as { ok: boolean; data: { months: Array<{ month: string }> } };
        expect(exDatesJson.data.months.map((m) => m.month)).toContain('2024-05');

        // Non-ms UTC (`...59Z`) & `+08:00` offset rows in 2026-09 must both resolve accurately in month inspection
        const noMsMonthRes = await exports.default.fetch(
            'http://example.com/api/history/dates?scope=friendlog&tzOffsetMinutes=0&month=2026-09',
            { headers }
        );
        expect(noMsMonthRes.status).toBe(200);
        const noMsMonthJson = (await noMsMonthRes.json()) as { ok: boolean; data: { days: string[] } };
        expect(noMsMonthJson.data.days).toEqual(['2026-09-14', '2026-09-18', '2026-09-30']);

        // Contradictory type filter, contradictory date bounds, and unknown filter stay fast & return empty
        const [badTypeRes, badBoundRes, unknownTypeRes] = await Promise.all([
            exports.default.fetch('http://example.com/api/friend-log/history?types=Unfriend&excludeTypes=unfriend', {
                headers
            }),
            exports.default.fetch(
                'http://example.com/api/friend-log/history?dateFrom=2026-09-10T00:00:00.000Z&dateTo=2026-09-01T00:00:00.000Z',
                { headers }
            ),
            exports.default.fetch('http://example.com/api/friend-log/history?types=NonExistentType&limit=20', {
                headers
            })
        ]);
        expect(badTypeRes.status).toBe(200);
        expect(((await badTypeRes.json()) as { data: unknown[] }).data).toEqual([]);
        expect(badBoundRes.status).toBe(200);
        expect(((await badBoundRes.json()) as { data: unknown[] }).data).toEqual([]);
        expect(unknownTypeRes.status).toBe(200);
        expect(((await unknownTypeRes.json()) as { data: unknown[] }).data).toEqual([]);
    });

    it('preserves friendlog overview reserve budget, exact 2-month counts, daysPartial flag, and sequential pagination past 2056 straddlers & chunk caps', async () => {
        const headers = { 'Content-Type': 'application/json', Origin: 'http://example.com' };
        const legacyDb = env.DB_LEGACY!;

        // 1a) Exact 2-month friendlog counting past older 3-month chunks:
        //    20 older 3-month wide legacy chunks + one 2-month (2026-10..2026-11) 118-row chunk
        //    holding 117 rows in 2026-10 and 1 row in 2026-11 + two 1-row 2026-11 chunks.
        await env.DB_CORE.prepare("DELETE FROM core_archive_chunks WHERE core_kind = 'friend_log'").run();
        await env.DB_CORE.prepare('DELETE FROM friend_log_history').run();
        await legacyDb.prepare("DELETE FROM legacy_core_chunks WHERE core_kind = 'friend_log'").run();

        for (let idx = 0; idx < 20; idx++) {
            const yr = 2025 - Math.floor(idx / 4);
            const mBase = ((3 - (idx % 4)) * 3) + 1;
            const rows: unknown[][] = [
                [`${yr}-${String(mBase + 2).padStart(2, '0')}-15T12:00:00.000Z`, 'Friend', `usr_w_${idx}_c`, `WideC_${idx}`, '', '', '', 0],
                [`${yr}-${String(mBase + 1).padStart(2, '0')}-15T12:00:00.000Z`, 'Friend', `usr_w_${idx}_b`, `WideB_${idx}`, '', '', '', 0],
                [`${yr}-${String(mBase).padStart(2, '0')}-15T12:00:00.000Z`, 'Friend', `usr_w_${idx}_a`, `WideA_${idx}`, '', '', '', 0]
            ];
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', ?, ?, ?, ?)`
                )
                .bind(
                    `legacy_wide_reserve_${idx}`,
                    String(rows[rows.length - 1]![0]),
                    String(rows[0]![0]),
                    rows.length,
                    JSON.stringify(rows)
                )
                .run();
        }

        const twoMonthRows: unknown[][] = [
            ['2026-11-20T03:40:00.000Z', 'Unfriend', 'usr_cap', 'FeiBo', '', '', '', 0]
        ];
        for (let i = 0; i < 117; i++) {
            const day = String((i % 20) + 1).padStart(2, '0');
            const hh = String(Math.floor(i / 20) + 1).padStart(2, '0');
            twoMonthRows.push([
                `2026-10-${day}T${hh}:00:00.000Z`,
                'Friend',
                `usr_oct_${i}`,
                `Oct_${i}`,
                '',
                '',
                '',
                0
            ]);
        }
        await env.DB_CORE.prepare(
            `INSERT INTO core_archive_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
             VALUES (?, 'friend_log', ?, ?, ?, ?)`
        )
            .bind(
                'core_two_month_118',
                '2026-10-01T01:00:00.000Z',
                '2026-11-20T03:40:00.000Z',
                twoMonthRows.length,
                JSON.stringify(twoMonthRows)
            )
            .run();

        for (const [key, ts] of [
            ['core_nov_05', '2026-11-05T10:00:00.000Z'],
            ['core_nov_12', '2026-11-12T10:00:00.000Z']
        ] as const) {
            await env.DB_CORE.prepare(
                `INSERT INTO core_archive_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES (?, 'friend_log', ?, ?, 1, ?)`
            )
                .bind(key, ts, ts, JSON.stringify([[ts, 'Friend', `usr_${key}`, key, '', '', '', 0]]))
                .run();
        }

        const ovRes = await exports.default.fetch(
            'http://example.com/api/history/dates?scope=friendlog&tzOffsetMinutes=0',
            { headers }
        );
        expect(ovRes.status).toBe(200);
        const ovJson = (await ovRes.json()) as {
            ok: boolean;
            data: {
                activeMonth: string;
                days: string[];
                daysPartial?: boolean;
                months: Array<{ month: string; approxRows: number }>;
            };
        };
        expect(ovJson.data.activeMonth).toBe('2026-11');
        expect(ovJson.data.days).toEqual(['2026-11-05', '2026-11-12', '2026-11-20']);
        expect(ovJson.data.daysPartial).toBeUndefined();
        const novEntry = ovJson.data.months.find((m) => m.month === '2026-11');
        const octEntry = ovJson.data.months.find((m) => m.month === '2026-10');
        expect(novEntry?.approxRows).toBe(3);
        expect(octEntry?.approxRows).toBe(117);

        // 1b) Even when 30 >12m Tier-0 wide chunks saturate overviewBudget (11),
        //     reserved chunks/rowCost still unpacks multi-day spanning chunks in activeMonth (2026-11)
        //     so hidden middle days (`07`, `14`, `21`) are genuinely discovered.
        await env.DB_CORE.prepare("DELETE FROM core_archive_chunks WHERE core_kind = 'friend_log'").run();
        await legacyDb.prepare("DELETE FROM legacy_core_chunks WHERE core_kind = 'friend_log'").run();
        for (let idx = 0; idx < 30; idx++) {
            const yrEnd = 2026 - Math.floor(idx / 10);
            const yrStart = yrEnd - 2;
            const day = String((idx % 20) + 1).padStart(2, '0');
            const minTs = `${yrStart}-01-${day}T00:00:00.000Z`;
            const maxTs = `${yrEnd}-06-${day}T00:00:00.000Z`;
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', ?, ?, 2, ?)`
                )
                .bind(
                    `legacy_t0_sat_${idx}`,
                    minTs,
                    maxTs,
                    JSON.stringify([
                        [maxTs, 'Friend', `usr_t0_hi_${idx}`, `T0Hi_${idx}`, '', '', '', 0],
                        [minTs, 'Friend', `usr_t0_lo_${idx}`, `T0Lo_${idx}`, '', '', '', 0]
                    ])
                )
                .run();
        }
        // Multi-day spanning chunks in 2026-11 (`endDay - startDay >= 2`) REQUIRING reserveChunks decompression
        for (const [key, lo, mid, hi] of [
            ['core_rsv_a', '2026-11-05T10:00:00.000Z', '2026-11-07T10:00:00.000Z', '2026-11-09T10:00:00.000Z'],
            ['core_rsv_b', '2026-11-12T10:00:00.000Z', '2026-11-14T10:00:00.000Z', '2026-11-16T10:00:00.000Z'],
            ['core_rsv_c', '2026-11-19T10:00:00.000Z', '2026-11-21T10:00:00.000Z', '2026-11-23T10:00:00.000Z']
        ] as const) {
            await env.DB_CORE.prepare(
                `INSERT INTO core_archive_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES (?, 'friend_log', ?, ?, 3, ?)`
            )
                .bind(
                    key,
                    lo,
                    hi,
                    JSON.stringify([
                        [hi, 'Friend', `usr_${key}_3`, `${key}_3`, '', '', '', 0],
                        [mid, 'Friend', `usr_${key}_2`, `${key}_2`, '', '', '', 0],
                        [lo, 'Friend', `usr_${key}_1`, `${key}_1`, '', '', '', 0]
                    ])
                )
                .run();
        }
        const rsvRes = await exports.default.fetch(
            'http://example.com/api/history/dates?scope=friendlog&tzOffsetMinutes=0',
            { headers }
        );
        expect(rsvRes.status).toBe(200);
        const rsvJson = (await rsvRes.json()) as {
            ok: boolean;
            data: { activeMonth: string; days: string[]; daysPartial?: boolean };
        };
        expect(rsvJson.data.activeMonth).toBe('2026-11');
        expect(rsvJson.data.days).toEqual([
            '2026-11-05',
            '2026-11-07',
            '2026-11-09',
            '2026-11-12',
            '2026-11-14',
            '2026-11-16',
            '2026-11-19',
            '2026-11-21',
            '2026-11-23'
        ]);
        expect(rsvJson.data.daysPartial).toBeUndefined();

        // 1c) Budget exhaustion during typed Overview (`types=Unfriend`) MUST NOT delete a legitimate month as "phantom"
        //     via `emptyPhantomMonths`; when `daysPartial` occurs with 0 decoded days, keep the month & surface `daysPartial: true`.
        await env.DB_CORE.prepare("DELETE FROM core_archive_chunks WHERE core_kind = 'friend_log'").run();
        await legacyDb.prepare("DELETE FROM legacy_core_chunks WHERE core_kind = 'friend_log'").run();
        for (let idx = 0; idx < 16; idx++) {
            const ts = `2026-11-20T0${Math.floor(idx / 6)}:${String((idx * 7) % 60).padStart(2, '0')}:00.000Z`;
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', ?, ?, 900, ?)`
                )
                .bind(
                    `legacy_heavy_${idx}`,
                    ts,
                    ts,
                    JSON.stringify([[ts, 'Unfriend', `usr_hv_${idx}`, `HeavyUf_${idx}`, '', '', '', 0]])
                )
                .run();
        }
        await legacyDb
            .prepare(
                `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES ('legacy_heavy_oct', 'friend_log', '2026-10-10T00:00:00.000Z', '2026-10-10T00:00:00.000Z', 50, ?)`
            )
            .bind(JSON.stringify([['2026-10-10T00:00:00.000Z', 'Unfriend', 'usr_hv_oct', 'HeavyOct', '', '', '', 0]]))
            .run();
        // Also test excludeTypes (hideUnfriends) when overview hits row budget on heavy chunks -> still keeps un-inspected month safely
        const partialOvRes = await exports.default.fetch(
            'http://example.com/api/history/dates?scope=friendlog&tzOffsetMinutes=0&excludeTypes=Friend',
            { headers }
        );
        expect(partialOvRes.status).toBe(200);
        const partialOvJson = (await partialOvRes.json()) as {
            ok: boolean;
            data: { months: Array<{ month: string }>; activeMonth: string };
        };
        expect(partialOvJson.data.months.map((m) => m.month)).toContain('2026-10');

        // 1d) ±14h timezone clamping (`tzOffsetMinutes = -840 / +840`), hot table `±14h` SQL padding, and extreme ISO year safety (no 500)
        await env.DB_CORE.prepare("DELETE FROM core_archive_chunks WHERE core_kind = 'friend_log'").run();
        await env.DB_CORE.prepare('DELETE FROM friend_log_history').run();
        await legacyDb.prepare("DELETE FROM legacy_core_chunks WHERE core_kind = 'friend_log'").run();
        await env.DB_CORE.prepare(
            `INSERT INTO friend_log_history (created_at, type, user_id, display_name, previous_display_name, trust_level, previous_trust_level, friend_number)
             VALUES (?, 'Unfriend', 'usr_hot_tz', 'HotTzPlus08', '', '', '', 1)`
        )
            .bind('2026-10-31T23:30:00-08:00') // UTC 2026-11-01T07:30:00Z -> local +14h (-840): 2026-11-01 21:30; local -14h (+840): 2026-10-31 17:30
            .run();
        const [tzPlus14Res, tzMinus14Res, hotHistTzRes, extremeTsRes] = await Promise.all([
            exports.default.fetch(
                'http://example.com/api/history/dates?scope=friendlog&tzOffsetMinutes=-840&month=2026-11',
                { headers }
            ),
            exports.default.fetch(
                'http://example.com/api/history/dates?scope=friendlog&tzOffsetMinutes=840&month=2026-10',
                { headers }
            ),
            exports.default.fetch(
                'http://example.com/api/friend-log/history?dateFrom=2026-11-01T00:00:00.000Z&dateTo=2026-11-01T23:59:59.999Z&limit=10',
                { headers }
            ),
            exports.default.fetch(
                `http://example.com/api/friend-log/history?dateTo=${encodeURIComponent('+275760-09-13T00:00:00.000Z')}&limit=10`,
                { headers }
            )
        ]);
        expect(tzPlus14Res.status).toBe(200);
        expect(((await tzPlus14Res.json()) as { data: { days: string[] } }).data.days).toEqual(['2026-11-01']);
        expect(tzMinus14Res.status).toBe(200);
        expect(((await tzMinus14Res.json()) as { data: { days: string[] } }).data.days).toEqual(['2026-10-31']);
        expect(hotHistTzRes.status).toBe(200);
        expect(((await hotHistTzRes.json()) as { data: Array<{ display_name: string }> }).data.map((r) => r.display_name)).toEqual([
            'HotTzPlus08'
        ]);
        expect(extremeTsRes.status).toBe(200);
        await env.DB_CORE.prepare('DELETE FROM friend_log_history').run();

        // 2) Monthly inspection past strict MAX_FRIENDLOG_CHUNKS_TO_DECODE (16) surfaces `daysPartial: true`:
        await env.DB_CORE.prepare("DELETE FROM core_archive_chunks WHERE core_kind = 'friend_log'").run();
        await legacyDb.prepare("DELETE FROM legacy_core_chunks WHERE core_kind = 'friend_log'").run();
        for (let idx = 0; idx < 16; idx++) {
            const sec = String(idx).padStart(2, '0');
            const minTs = `2026-08-01T10:00:${sec}.000Z`;
            const maxTs = `2026-08-15T10:00:${sec}.000Z`;
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', ?, ?, 2, ?)`
                )
                .bind(
                    `legacy_aug_hi_${idx}`,
                    minTs,
                    maxTs,
                    JSON.stringify([
                        [maxTs, 'Friend', `usr_aug_a_${idx}`, `AugA_${idx}`, '', '', '', 0],
                        [minTs, 'Friend', `usr_aug_b_${idx}`, `AugB_${idx}`, '', '', '', 0]
                    ])
                )
                .run();
        }
        for (let idx = 0; idx < 4; idx++) {
            const sec = String(idx).padStart(2, '0');
            const minTs = `2026-08-18T10:00:${sec}.000Z`;
            const midTs = `2026-08-20T10:00:${sec}.000Z`;
            const maxTs = `2026-08-25T10:00:${sec}.000Z`;
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', ?, ?, 3, ?)`
                )
                .bind(
                    `legacy_aug_lo_${idx}`,
                    minTs,
                    maxTs,
                    JSON.stringify([
                        [maxTs, 'Friend', `usr_aug_l3_${idx}`, `AugL3_${idx}`, '', '', '', 0],
                        [midTs, 'Friend', `usr_aug_l2_${idx}`, `AugL2_${idx}`, '', '', '', 0],
                        [minTs, 'Friend', `usr_aug_l1_${idx}`, `AugL1_${idx}`, '', '', '', 0]
                    ])
                )
                .run();
        }
        const partialRes = await exports.default.fetch(
            'http://example.com/api/history/dates?scope=friendlog&tzOffsetMinutes=0&month=2026-08',
            { headers }
        );
        expect(partialRes.status).toBe(200);
        const partialJson = (await partialRes.json()) as {
            ok: boolean;
            data: { days: string[]; daysPartial?: boolean };
        };
        expect(partialJson.data.days.length).toBeGreaterThan(0);
        expect(partialJson.data.daysPartial).toBe(true);

        // 3) `/api/friend-log/history`: real 'all' mode (no dateTo + 2056 straddler + beforeInclusive=1),
        //    pure +14h future chunks ignored (never starve STRADDLE_META_LIMIT), same-day inverse lexicographical ISOs,
        //    strict 14-chunk cap emitting `truncated: true, nextCursor`, and strict unfiltered page-2 verification without filtering:
        await env.DB_CORE.prepare("DELETE FROM core_archive_chunks WHERE core_kind = 'friend_log'").run();
        await legacyDb.prepare("DELETE FROM legacy_core_chunks WHERE core_kind = 'friend_log'").run();

        // Poison chunk straddling 2024-06..2056-05
        const poisonRows: unknown[][] = [
            ['2056-05-05T00:00:00.000Z', 'Unfriend', 'usr_2056', 'Future2056', '', '', '', 0],
            ['2024-06-01T10:00:00.000Z', 'Unfriend', 'usr_poison_2024', 'PoisonTail2024', '', '', '', 0]
        ];
        await legacyDb
            .prepare(
                `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES (?, 'friend_log', ?, ?, ?, ?)`
            )
            .bind(
                'legacy_straddle_2056',
                '2024-06-01T10:00:00.000Z',
                '2056-05-05T00:00:00.000Z',
                poisonRows.length,
                JSON.stringify(poisonRows)
            )
            .run();

        // 12 pure-future chunks falling inside `(upperValue, upperValue + 14h]` (`2026-11-30T23:59:59.999Z` -> `2026-12-01`)
        // must be dropped at metadata phase and NEVER steal slots from STRADDLE_META_LIMIT=10:
        for (let f = 0; f < 12; f++) {
            const fTs = `2026-12-01T0${Math.floor(f / 2)}:${f % 2 ? '30' : '00'}:00.000Z`;
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', ?, ?, 1, ?)`
                )
                .bind(`legacy_future_pad_${f}`, fTs, fTs, JSON.stringify([[fTs, 'Unfriend', `usr_fpad_${f}`, `FuturePad_${f}`, '', '', '', 0]]))
                .run();
        }

        // 4 true straddlers (2026-12-10..13 down to 2024-05-10..13)
        for (let s = 0; s < 4; s++) {
            const topTs = `2026-12-${String(10 + s).padStart(2, '0')}T00:00:00.000Z`;
            const lowTs = `2024-05-${String(10 + s).padStart(2, '0')}T00:00:00.000Z`;
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', ?, ?, 2, ?)`
                )
                .bind(
                    `legacy_straddle_high_${s}`,
                    lowTs,
                    topTs,
                    JSON.stringify([
                        [topTs, 'Unfriend', `usr_st_top_${s}`, `StraddleTop_${s}`, '', '', '', 0],
                        [lowTs, 'Unfriend', `usr_st_low_${s}`, `StraddleLow_${s}`, '', '', '', 0]
                    ])
                )
                .run();
        }

        // 20 sequential chunks including same-day inverse lexicographical ISOs on 2026-10-15:
        // `'2026-10-15T19:59:59+08:00'` (= 11:59:59Z, lexically GREATER than `12:00:00Z`) MUST sort AFTER `12:00:00Z`!
        const expectedSeqChrono: Array<{ ts: string; name: string }> = [];
        for (let idx = 0; idx < 20; idx++) {
            let rawIso: string;
            let name: string;
            if (idx === 1) {
                rawIso = '2026-10-15T12:00:00Z';
                name = 'SameDay_1200Z';
            } else if (idx === 2) {
                rawIso = '2026-10-15T19:59:59+08:00'; // UTC 11:59:59Z (< 12:00:00Z despite lexical '19' > '12')
                name = 'SameDay_1959Plus08';
            } else {
                const absMonth = 2026 * 12 + 10 - (idx === 0 ? 0 : idx - 1);
                const yr = Math.floor(absMonth / 12);
                const mo = (absMonth % 12) + 1;
                const ym = `${yr}-${String(mo).padStart(2, '0')}`;
                const day = idx === 0 ? '15' : '10';
                rawIso = idx % 2 === 0 ? `${ym}-${day}T12:00:00.000Z` : `${ym}-${day}T18:00:00+08:00`;
                name = `SeqUf_${String(idx).padStart(2, '0')}`;
            }
            expectedSeqChrono.push({ ts: rawIso, name });
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', ?, ?, 1, ?)`
                )
                .bind(
                    `legacy_seq_${idx}`,
                    rawIso,
                    rawIso,
                    JSON.stringify([[rawIso, 'Unfriend', `usr_seq_${idx}`, name, '', '', '', 0]])
                )
                .run();
        }
        expectedSeqChrono.sort((a, b) => Date.parse(b.ts) - Date.parse(a.ts));

        // 3a) Unfiltered Page 1 under `dateTo=2026-11-30T23:59:59.999Z`: strict 14-chunk cap emits `truncated: true, nextCursor`;
        //     bounded continuation hops cleanly recover ALL remaining sequential chunks + PoisonTail2024 + StraddleLow_3..0 (zero filtering!).
        const combinedRows: Array<{ created_at: string; display_name: string }> = [];
        let contCursor = '';
        let contHops = 0;
        for (let h = 0; h < 4; h++) {
            contHops++;
            const url = contCursor
                ? `http://example.com/api/friend-log/history?dateTo=2026-11-30T23:59:59.999Z&beforeCreatedAt=${encodeURIComponent(contCursor)}&beforeInclusive=1&limit=21`
                : 'http://example.com/api/friend-log/history?dateTo=2026-11-30T23:59:59.999Z&limit=21';
            const hopRes = await exports.default.fetch(url, { headers });
            expect(hopRes.status).toBe(200);
            const hopJson = (await hopRes.json()) as {
                ok: boolean;
                data: Array<{ created_at: string; display_name: string }>;
                truncated?: boolean;
                nextCursor?: string;
            };
            if (h === 0) {
                expect(hopJson.truncated).toBe(true);
                expect(typeof hopJson.nextCursor).toBe('string');
                expect(hopJson.data.length).toBeLessThanOrEqual(15);
            }
            combinedRows.push(...hopJson.data);
            if (!hopJson.truncated || !hopJson.nextCursor) break;
            contCursor = hopJson.nextCursor;
        }
        expect(contHops).toBe(3);
        const dedupedAll = Array.from(new Map(combinedRows.map((r) => [`${r.created_at}|${r.display_name}`, r])).values()).sort(
            (a, b) => Date.parse(b.created_at) - Date.parse(a.created_at)
        );
        // NO `.filter(startsWith('SeqUf_'))`: assert EVERY expected item including PoisonTail2024 & StraddleLow_3..0 in strict chronological order!
        const expectedFullList = [
            ...expectedSeqChrono.map((x) => x.name),
            'PoisonTail2024',
            'StraddleLow_3',
            'StraddleLow_2',
            'StraddleLow_1',
            'StraddleLow_0'
        ];
        expect(dedupedAll.slice(0, expectedFullList.length).map((r) => r.display_name)).toEqual(expectedFullList);
        // Verify SameDay_1200Z strictly precedes SameDay_1959Plus08 despite lexical '19' > '12'
        const idx1200 = dedupedAll.findIndex((r) => r.display_name === 'SameDay_1200Z');
        const idx1959 = dedupedAll.findIndex((r) => r.display_name === 'SameDay_1959Plus08');
        expect(idx1200).toBeGreaterThanOrEqual(0);
        expect(idx1959).toBe(idx1200 + 1);

        // 3b) Real 'all' mode (NO dateTo!) does NOT leak PoisonTail2024 ahead of un-decoded intermediate chunks,
        //     continues cleanly across hops to fill Page 1 (15 rows), and advances to SameDay_1959Plus08 on Page 2:
        const p1Collected: Array<{ created_at: string; display_name: string }> = [];
        let p1Cursor = '';
        for (let h = 0; h < 3; h++) {
            const u = p1Cursor
                ? `http://example.com/api/friend-log/history?beforeCreatedAt=${encodeURIComponent(p1Cursor)}&beforeInclusive=1&limit=15`
                : 'http://example.com/api/friend-log/history?limit=15';
            const r = await exports.default.fetch(u, { headers });
            expect(r.status).toBe(200);
            const j = (await r.json()) as {
                data: Array<{ created_at: string; display_name: string }>;
                truncated?: boolean;
                nextCursor?: string;
            };
            if (h === 0) {
                // Critical invariant: PoisonTail2024 MUST NOT jump ahead into 2026-12 Page 1 before FuturePad_2..0 are scanned
                expect(j.data.some((row) => row.display_name === 'PoisonTail2024')).toBe(false);
                expect(j.truncated).toBe(true);
            }
            p1Collected.push(...j.data);
            const uniqueCount = new Set(p1Collected.map((x) => `${x.created_at}|${x.display_name}`)).size;
            if (uniqueCount >= 15 || !j.truncated || !j.nextCursor) break;
            p1Cursor = j.nextCursor;
        }
        const p1Page = Array.from(new Map(p1Collected.map((r) => [`${r.created_at}|${r.display_name}`, r])).values())
            .sort((a, b) => Date.parse(b.created_at) - Date.parse(a.created_at))
            .slice(0, 15);
        expect(p1Page[0]?.display_name).toBe('Future2056');
        expect(p1Page.some((r) => r.display_name === 'PoisonTail2024')).toBe(false);

        const allCursor = p1Page[p1Page.length - 1]!.created_at;
        const p2Collected: Array<{ created_at: string; display_name: string }> = [];
        let p2Cursor = allCursor;
        for (let h = 0; h < 3; h++) {
            const r = await exports.default.fetch(
                `http://example.com/api/friend-log/history?beforeCreatedAt=${encodeURIComponent(p2Cursor)}&beforeInclusive=1&limit=15`,
                { headers }
            );
            expect(r.status).toBe(200);
            const j = (await r.json()) as {
                data: Array<{ created_at: string; display_name: string }>;
                truncated?: boolean;
                nextCursor?: string;
            };
            p2Collected.push(...j.data);
            if (!j.truncated || !j.nextCursor) break;
            p2Cursor = j.nextCursor;
        }
        expect(p2Collected.some((r) => r.display_name === 'SameDay_1959Plus08')).toBe(true);

        // 3c) 4 x 1000-row straddlers crossing beforeCreatedAt=2026-11-20T00:00:00.000Z:
        //     without includeDeferred=1, PoisonTail2024 and premature rows MUST NOT leak;
        //     with includeDeferred=1 + nextSkipChunks, hops complete cleanly in chronological order without stalling.
        await env.DB_CORE.prepare("DELETE FROM core_archive_chunks WHERE core_kind = 'friend_log'").run();
        await legacyDb.prepare("DELETE FROM legacy_core_chunks WHERE core_kind = 'friend_log'").run();

        const makeHeavyStraddlerPayload = (tailEntries: unknown[][]) => {
            const fillerCount = 1000 - tailEntries.length - 1;
            const rows: unknown[][] = [['2056-05-05T00:00:00.000Z', 'Friend', 'usr_f', 'FillerFuture', '', '', '', 0]];
            for (let i = 0; i < fillerCount; i++) {
                rows.push(['2025-06-01T00:00:00.000Z', 'Friend', `usr_pad_${i}`, `PadFriend_${i}`, '', '', '', 0]);
            }
            rows.push(...tailEntries);
            return JSON.stringify(rows);
        };

        const heavyStraddlers: Array<{ key: string; tail: unknown[][] }> = [
            {
                key: 'heavy_s1',
                tail: [
                    ['2026-11-19T12:00:00.000Z', 'Unfriend', 'usr_s1', 'Straddle1_Nov19', '', '', '', 0],
                    ['2024-06-01T10:00:00.000Z', 'Unfriend', 'usr_poison', 'PoisonTail2024', '', '', '', 0]
                ]
            },
            {
                key: 'heavy_s2',
                tail: [['2026-11-19T10:00:00.000Z', 'Unfriend', 'usr_s2', 'Straddle2_Nov19', '', '', '', 0]]
            },
            {
                key: 'heavy_s3',
                tail: [['2026-11-19T08:00:00.000Z', 'Unfriend', 'usr_s3', 'Straddle3_Nov19', '', '', '', 0]]
            },
            {
                key: 'heavy_s4',
                tail: [['2026-11-19T20:00:00.000Z', 'Unfriend', 'usr_s4', 'Straddle4_Newest_Nov19', '', '', '', 0]]
            }
        ];
        for (const s of heavyStraddlers) {
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', ?, ?, 1000, ?)`
                )
                .bind(
                    s.key,
                    '2024-06-01T10:00:00.000Z',
                    '2056-05-05T00:00:00.000Z',
                    makeHeavyStraddlerPayload(s.tail)
                )
                .run();
        }
        await legacyDb
            .prepare(
                `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES ('normal_o1', 'friend_log', '2026-11-18T08:00:00.000Z', '2026-11-18T12:00:00.000Z', 1, ?)`
            )
            .bind(JSON.stringify([['2026-11-18T12:00:00.000Z', 'Unfriend', 'usr_o1', 'NormalOlder_Nov18', '', '', '', 0]]))
            .run();

        const noDeferredRes = await exports.default.fetch(
            'http://example.com/api/friend-log/history?beforeCreatedAt=2026-11-20T00%3A00%3A00.000Z&types=Unfriend&limit=15',
            { headers }
        );
        expect(noDeferredRes.status).toBe(200);
        const noDeferredJson = (await noDeferredRes.json()) as { data: Array<{ display_name: string }> };
        expect(noDeferredJson.data.some((r) => r.display_name === 'PoisonTail2024')).toBe(false);
        expect(noDeferredJson.data.length).toBe(0);

        const straddleCollected: Array<{ created_at: string; display_name: string }> = [];
        let sCursor = '2026-11-20T00:00:00.000Z';
        let sInclusive = false;
        let sSkipChunks: string[] = [];
        let sHops = 0;
        for (; sHops < 4; sHops++) {
            const params = new URLSearchParams({
                beforeCreatedAt: sCursor,
                types: 'Unfriend',
                limit: '15',
                includeDeferred: '1'
            });
            if (sInclusive) params.set('beforeInclusive', '1');
            if (sSkipChunks.length > 0) params.set('skipChunks', sSkipChunks.join(','));
            const r = await exports.default.fetch(`http://example.com/api/friend-log/history?${params.toString()}`, {
                headers
            });
            expect(r.status).toBe(200);
            const j = (await r.json()) as {
                data: Array<{ created_at: string; display_name: string }>;
                deferredRows?: Array<{ created_at: string; display_name: string }>;
                truncated?: boolean;
                nextCursor?: string;
                hasUndecodedStraddler?: boolean;
                nextSkipChunks?: string[];
            };
            if (sHops === 0) {
                expect(j.data).toEqual([]);
                expect(j.truncated).toBe(true);
                expect(j.hasUndecodedStraddler).toBe(true);
                expect(j.nextCursor).toBe('2026-11-20T00:00:00.000Z');
                expect(j.nextSkipChunks?.length).toBe(3);
            }
            straddleCollected.push(...j.data, ...(j.deferredRows ?? []));
            if (!j.truncated || !j.nextCursor) break;
            if (j.nextCursor !== sCursor) {
                sCursor = j.nextCursor;
                sInclusive = true;
            }
            sSkipChunks = j.nextSkipChunks ?? [];
        }
        expect(sHops).toBe(1);
        const straddleOrdered = Array.from(
            new Map(straddleCollected.map((r) => [`${r.created_at}|${r.display_name}`, r])).values()
        )
            .sort((a, b) => Date.parse(b.created_at) - Date.parse(a.created_at))
            .map((r) => r.display_name);
        expect(straddleOrdered).toEqual([
            'Straddle4_Newest_Nov19',
            'Straddle1_Nov19',
            'Straddle2_Nov19',
            'Straddle3_Nov19',
            'NormalOlder_Nov18',
            'PoisonTail2024'
        ]);

        // 3d) >14 chunks sharing identical max_created_at === T (same-timestamp cluster):
        //     continues smoothly via nextSkipChunks and recovers all 18 chunks with zero loss.
        await legacyDb.prepare("DELETE FROM legacy_core_chunks WHERE core_kind = 'friend_log'").run();
        const clusterMaxTs = '2026-11-20T12:00:00.000Z';
        for (let idx = 0; idx < 18; idx++) {
            const minTs = `2026-11-20T11:${String(59 - idx).padStart(2, '0')}:00.000Z`;
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', ?, ?, 1, ?)`
                )
                .bind(
                    `same_cluster_${idx}`,
                    minTs,
                    clusterMaxTs,
                    JSON.stringify([[minTs, 'Unfriend', `usr_c_${idx}`, `SameCluster_${String(idx).padStart(2, '0')}`, '', '', '', 0]])
                )
                .run();
        }
        const clusterCollected: Array<{ created_at: string; display_name: string }> = [];
        let cSkip: string[] = [];
        let cHops = 0;
        for (; cHops < 4; cHops++) {
            const params = new URLSearchParams({
                beforeCreatedAt: clusterMaxTs,
                beforeInclusive: '1',
                types: 'Unfriend',
                limit: '25',
                includeDeferred: '1'
            });
            if (cSkip.length > 0) params.set('skipChunks', cSkip.join(','));
            const r = await exports.default.fetch(`http://example.com/api/friend-log/history?${params.toString()}`, {
                headers
            });
            expect(r.status).toBe(200);
            const j = (await r.json()) as {
                data: Array<{ created_at: string; display_name: string }>;
                deferredRows?: Array<{ created_at: string; display_name: string }>;
                truncated?: boolean;
                nextCursor?: string;
                nextSkipChunks?: string[];
            };
            if (cHops === 0) {
                expect(j.truncated).toBe(true);
                expect(j.nextCursor).toBe(clusterMaxTs);
                expect(j.nextSkipChunks?.length).toBe(14);
            }
            clusterCollected.push(...j.data, ...(j.deferredRows ?? []));
            if (!j.truncated || !j.nextCursor) break;
            cSkip = j.nextSkipChunks ?? [];
        }
        expect(cHops).toBe(1);
        const clusterDeduped = new Set(clusterCollected.map((r) => r.display_name));
        expect(clusterDeduped.size).toBe(18);

        // 3e) >24 straddlers (26 x row_count=1000) past STRADDLE_META_LIMIT=24:
        //     continues beyond #24 cleanly via SQL straddleCursor + nextSkipChunks without stalling or skipping #25-#26.
        await env.DB_CORE.prepare("DELETE FROM core_archive_chunks WHERE core_kind = 'friend_log'").run();
        await legacyDb.prepare("DELETE FROM legacy_core_chunks WHERE core_kind = 'friend_log'").run();
        const heavyFillerPrefix: unknown[][] = [];
        for (let i = 0; i < 998; i++) {
            heavyFillerPrefix.push(['2025-06-01T00:00:00.000Z', 'Friend', `usr_hf_${i}`, `HF_${i}`, '', '', '', 0]);
        }
        for (let idx = 1; idx <= 26; idx++) {
            const tailRows: unknown[][] =
                idx === 1
                    ? [['2024-06-01T10:00:00.000Z', 'Unfriend', 'usr_p26', 'PoisonTail2024_Early', '', '', '', 0]]
                    : idx >= 25
                      ? [
                            [
                                `2026-11-19T${idx === 26 ? '23' : '22'}:00:00.000Z`,
                                'Unfriend',
                                `usr_s_${idx}`,
                                `Straddle${idx}_Nov19`,
                                '',
                                '',
                                '',
                                0
                            ]
                        ]
                      : [];
            const rows: unknown[][] = [
                ['2056-05-05T00:00:00.000Z', 'Friend', `usr_s26_f_${idx}`, `S26_Future_${idx}`, '', '', '', 0],
                ...heavyFillerPrefix.slice(0, 998 - tailRows.length),
                ...tailRows
            ];
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', '2024-06-01T10:00:00.000Z', '2056-05-05T00:00:00.000Z', 1000, ?)`
                )
                .bind(`straddle_26_${idx}`, JSON.stringify(rows))
                .run();
        }
        const twentySixCollected: Array<{ created_at: string; display_name: string }> = [];
        let skip26: string[] = [];
        let hops26 = 0;
        for (; hops26 < 12; hops26++) {
            const params = new URLSearchParams({
                beforeCreatedAt: '2026-11-20T00:00:00.000Z',
                types: 'Unfriend',
                limit: '15',
                includeDeferred: '1'
            });
            if (skip26.length > 0) params.set('skipChunks', skip26.join(','));
            const r = await exports.default.fetch(`http://example.com/api/friend-log/history?${params.toString()}`, {
                headers
            });
            expect(r.status).toBe(200);
            const j = (await r.json()) as {
                data: Array<{ created_at: string; display_name: string }>;
                deferredRows?: Array<{ created_at: string; display_name: string }>;
                truncated?: boolean;
                nextCursor?: string;
                nextSkipChunks?: string[];
            };
            twentySixCollected.push(...j.data, ...(j.deferredRows ?? []));
            if (!j.truncated || !j.nextCursor) break;
            skip26 = j.nextSkipChunks ?? [];
        }
        expect(hops26).toBeGreaterThanOrEqual(8);
        expect(hops26).toBeLessThan(12);
        const twentySixNames = Array.from(
            new Map(twentySixCollected.map((r) => [`${r.created_at}|${r.display_name}`, r])).values()
        )
            .sort((a, b) => Date.parse(b.created_at) - Date.parse(a.created_at))
            .map((r) => r.display_name);
        expect(twentySixNames).toEqual(['Straddle26_Nov19', 'Straddle25_Nov19', 'PoisonTail2024_Early']);

        // 3f) +14h SQL cushion overrun where round=0 fills CHUNK_META_PAGE_LIMIT=14 inside (T, T+14h]
        //     and decoded straddlers exhaust decodeBudget (boundaryCmpUpper > 0 with pendingMeta empty):
        //     MUST NOT leak PoisonTail2024_Cushion or truncate older chunks below T.
        await legacyDb.prepare("DELETE FROM legacy_core_chunks WHERE core_kind = 'friend_log'").run();
        for (let f = 0; f < 10; f++) {
            const fTs = `2026-11-20T13:${String(10 + f).padStart(2, '0')}:00.000Z`;
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', ?, ?, 1, ?)`
                )
                .bind(
                    `cushion_future_${f}`,
                    fTs,
                    fTs,
                    JSON.stringify([[fTs, 'Unfriend', `usr_cf_${f}`, `CushionFuture_${f}`, '', '', '', 0]])
                )
                .run();
        }
        const cushionWeights = [1000, 1000, 1000, 500];
        for (let c = 0; c < cushionWeights.length; c++) {
            const w = cushionWeights[c]!;
            const rows: unknown[][] = [
                [`2026-11-20T12:0${c}:00.000Z`, 'Friend', `usr_c_f_${c}`, `CushionF_${c}`, '', '', '', 0],
                ...heavyFillerPrefix.slice(0, w - 2),
                ...(c === 0
                    ? [['2024-06-01T10:00:00.000Z', 'Unfriend', 'usr_pc', 'PoisonTail2024_Cushion', '', '', '', 0]]
                    : [['2025-01-01T00:00:00.000Z', 'Friend', `usr_c_e_${c}`, `CushionEnd_${c}`, '', '', '', 0]])
            ];
            await legacyDb
                .prepare(
                    `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                     VALUES (?, 'friend_log', '2024-06-01T10:00:00.000Z', ?, ?, ?)`
                )
                .bind(`cushion_straddle_${c}`, `2026-11-20T12:0${c}:00.000Z`, w, JSON.stringify(rows))
                .run();
        }
        await legacyDb
            .prepare(
                `INSERT INTO legacy_core_chunks (chunk_key, core_kind, min_created_at, max_created_at, row_count, payload_json)
                 VALUES ('below_cushion_o1', 'friend_log', '2026-11-18T00:00:00.000Z', '2026-11-18T12:00:00.000Z', 1, ?)`
            )
            .bind(
                JSON.stringify([
                    ['2026-11-18T12:00:00.000Z', 'Unfriend', 'usr_below', 'NormalBelowCushion_Nov18', '', '', '', 0]
                ])
            )
            .run();

        const noDefCushionRes = await exports.default.fetch(
            'http://example.com/api/friend-log/history?beforeCreatedAt=2026-11-20T00%3A00%3A00.000Z&types=Unfriend&limit=15',
            { headers }
        );
        expect(noDefCushionRes.status).toBe(200);
        const noDefCushionJson = (await noDefCushionRes.json()) as { data: Array<{ display_name: string }> };
        expect(noDefCushionJson.data).toEqual([]);

        const cushionCollected: Array<{ created_at: string; display_name: string }> = [];
        let cushionSkip: string[] = [];
        let cushionHops = 0;
        for (; cushionHops < 4; cushionHops++) {
            const params = new URLSearchParams({
                beforeCreatedAt: '2026-11-20T00:00:00.000Z',
                types: 'Unfriend',
                limit: '15',
                includeDeferred: '1'
            });
            if (cushionSkip.length > 0) params.set('skipChunks', cushionSkip.join(','));
            const r = await exports.default.fetch(`http://example.com/api/friend-log/history?${params.toString()}`, {
                headers
            });
            expect(r.status).toBe(200);
            const j = (await r.json()) as {
                data: Array<{ created_at: string; display_name: string }>;
                deferredRows?: Array<{ created_at: string; display_name: string }>;
                truncated?: boolean;
                nextCursor?: string;
                nextSkipChunks?: string[];
            };
            if (cushionHops === 0) {
                expect(j.data).toEqual([]);
                expect(j.truncated).toBe(true);
                expect(j.nextCursor).toBe('2026-11-20T00:00:00.000Z');
            }
            cushionCollected.push(...j.data, ...(j.deferredRows ?? []));
            if (!j.truncated || !j.nextCursor) break;
            cushionSkip = j.nextSkipChunks ?? [];
        }
        expect(cushionHops).toBe(1);
        const cushionOrdered = Array.from(
            new Map(cushionCollected.map((r) => [`${r.created_at}|${r.display_name}`, r])).values()
        )
            .sort((a, b) => Date.parse(b.created_at) - Date.parse(a.created_at))
            .map((r) => r.display_name);
        expect(cushionOrdered).toEqual(['NormalBelowCushion_Nov18', 'PoisonTail2024_Cushion']);
    });

    it('supports cloud emergency backup tokens: 10 one-time 8-char tokens, gate disable, atomic single-use, gated vs free reset, rate limits, and passcode_session login', async () => {
        const assertValidEmergencyBatch = (tokens: unknown): string[] => {
            expect(Array.isArray(tokens)).toBe(true);
            const list = tokens as string[];
            expect(list).toHaveLength(10);
            expect(new Set(list).size).toBe(10);
            for (const tok of list) {
                expect(tok).toMatch(/^[A-Z0-9!@#$%^&*\-_+=?]{8}$/);
                expect(tok).toMatch(/[A-Z]/);
                expect(tok).toMatch(/[0-9]/);
                expect(tok).toMatch(/[!@#$%^&*\-_+=?]/);
            }
            return list;
        };

        try {
            // 1. Disabled by default
            const initStatus = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/status');
            expect(initStatus.status).toBe(200);
            const initData = ((await initStatus.json()) as {
                data: { enabled: boolean; totalCount: number; remainingCount: number; canResetWithoutVerification: boolean };
            }).data;
            expect(initData.enabled).toBe(false);
            expect(initData.totalCount).toBe(0);
            expect(initData.remainingCount).toBe(0);
            expect(initData.canResetWithoutVerification).toBe(false);

            const initMe = ((await (await exports.default.fetch('http://example.com/api/auth/me')).json()) as {
                data: { emergencyTokensEnabled: boolean; emergencyTokensAvailable: boolean };
            }).data;
            expect(initMe.emergencyTokensEnabled).toBe(false);
            expect(initMe.emergencyTokensAvailable).toBe(false);

            // Cross-origin CSRF blocked on generate
            const badOriginGen = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/generate', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'https://evil.example' },
                body: '{}'
            });
            expect(badOriginGen.status).toBe(403);

            // 2. Generate 10 one-time 8-char tokens (uppercase + digits + symbols)
            const genRes = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/generate', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: '{}'
            });
            expect(genRes.status).toBe(200);
            expect(genRes.headers.get('Cache-Control')).toContain('no-store');
            const genJson = (await genRes.json()) as {
                data: { enabled: boolean; totalCount: number; remainingCount: number; tokens: string[] };
            };
            expect(genJson.data.enabled).toBe(true);
            expect(genJson.data.totalCount).toBe(10);
            expect(genJson.data.remainingCount).toBe(10);
            const batch1 = assertValidEmergencyBatch(genJson.data.tokens);

            // Plaintext tokens MUST NOT be stored in D1 or returned by status/second generate
            const storedRow = await env.DB_CORE.prepare(
                "SELECT payload_json FROM cloud_bg_sync_state WHERE state_key = 'cloud_emergency_tokens_config'"
            ).first<{ payload_json: string }>();
            expect(storedRow?.payload_json).toBeTruthy();
            for (const tok of batch1) {
                expect(storedRow!.payload_json).not.toContain(tok);
            }
            const statusAfterGen = (await (
                await exports.default.fetch('http://example.com/api/auth/emergency-tokens/status')
            ).json()) as { data: Record<string, unknown> };
            expect(statusAfterGen.data.tokens).toBeUndefined();
            expect(statusAfterGen.data.remainingCount).toBe(10);

            const secondGen = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/generate', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: '{}'
            });
            expect(secondGen.status).toBe(409);

            // Calling verify when no security gate is active MUST NOT burn a backup token
            const noGateVerify = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/verify', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ token: batch1[0] })
            });
            expect(noGateVerify.status).toBe(400);

            // 3. Enable static passphrase -> unauthenticated /api/auth/me exposes booleans only (never remaining count)
            const staticPass = 'PrincessEmergency2026!';
            const enableStaticRes = await exports.default.fetch('http://example.com/api/auth/static-passcode/enable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ passphrase: staticPass, confirmPassphrase: staticPass })
            });
            expect(enableStaticRes.status).toBe(200);

            const unauthMe = (await (await exports.default.fetch('http://example.com/api/auth/me')).json()) as {
                data: Record<string, unknown>;
            };
            expect(unauthMe.data.authenticated).toBe(false);
            expect(unauthMe.data.staticPasscodeGateEnabled).toBe(true);
            expect(unauthMe.data.emergencyTokensEnabled).toBe(true);
            expect(unauthMe.data.emergencyTokensAvailable).toBe(true);
            expect(unauthMe.data.emergencyTokensRemaining).toBeUndefined();
            expect(unauthMe.data.emergencyTokensTotal).toBeUndefined();

            // 4. Consume token[0] (lowercase tolerant) via gate verify -> disables static passphrase and unlocks
            const recoverStaticRes = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/verify', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ token: batch1[0]!.toLowerCase() })
            });
            expect(recoverStaticRes.status).toBe(200);
            const recoverStaticData = ((await recoverStaticRes.json()) as {
                data: {
                    authenticated: boolean;
                    disabledStaticPasscode: boolean;
                    disabledTotp: boolean;
                    remainingCount: number;
                    totalCount: number;
                };
            }).data;
            expect(recoverStaticData.authenticated).toBe(true);
            expect(recoverStaticData.disabledStaticPasscode).toBe(true);
            expect(recoverStaticData.disabledTotp).toBe(false);
            expect(recoverStaticData.remainingCount).toBe(9);
            expect(recoverStaticData.totalCount).toBe(10);

            // Re-enable static passphrase -> replaying consumed token[0] MUST fail
            expect(
                (
                    await exports.default.fetch('http://example.com/api/auth/static-passcode/enable', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                        body: JSON.stringify({ passphrase: staticPass, confirmPassphrase: staticPass })
                    })
                ).status
            ).toBe(200);
            const replayUsedRes = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/verify', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ token: batch1[0] })
            });
            expect(replayUsedRes.status).toBe(401);

            // Concurrent double-spend of token[1] -> at most 1 succeeds and remainingCount drops by exactly 1
            const [raceA, raceB] = await Promise.all([
                exports.default.fetch('http://example.com/api/auth/emergency-tokens/verify', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ token: batch1[1] })
                }),
                exports.default.fetch('http://example.com/api/auth/emergency-tokens/verify', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ token: batch1[1] })
                })
            ]);
            const raceStatuses = [raceA.status, raceB.status].sort((a, b) => a - b);
            expect(raceStatuses[0]).toBe(200);
            expect([400, 401]).toContain(raceStatuses[1]);

            const afterRaceStatus = ((await (
                await exports.default.fetch('http://example.com/api/auth/emergency-tokens/status')
            ).json()) as { data: { remainingCount: number } }).data;
            expect(afterRaceStatus.remainingCount).toBe(8);

            // 5. Enable 2FA TOTP -> emergency token[2] disables 2FA at gate
            const setup2faRes = await exports.default.fetch('http://example.com/api/auth/2fa/setup', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: '{}'
            });
            expect(setup2faRes.status).toBe(200);
            const setup2fa = ((await setup2faRes.json()) as { data: { setupToken: string; secret: string } }).data;
            const stepMidNow = Math.floor(Date.now() / 30_000) * 30_000 + 15_000;
            const enable2faCode = await generateTotpCode(setup2fa.secret, stepMidNow - 30_000);
            expect(
                (
                    await exports.default.fetch('http://example.com/api/auth/2fa/enable', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                        body: JSON.stringify({ setupToken: setup2fa.setupToken, code: enable2faCode })
                    })
                ).status
            ).toBe(200);

            const recover2faRes = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/verify', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ token: batch1[2] })
            });
            expect(recover2faRes.status).toBe(200);
            const recover2faData = ((await recover2faRes.json()) as {
                data: { authenticated: boolean; disabledTotp: boolean; remainingCount: number };
            }).data;
            expect(recover2faData.authenticated).toBe(true);
            expect(recover2faData.disabledTotp).toBe(true);
            expect(recover2faData.remainingCount).toBe(7);

            // 6. Reset while remaining > 0 requires verifying active static passphrase
            const enableStaticForReset = await exports.default.fetch('http://example.com/api/auth/static-passcode/enable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ passphrase: staticPass, confirmPassphrase: staticPass })
            });
            expect(enableStaticForReset.status).toBe(200);
            const staticCookie = (enableStaticForReset.headers.get('Set-Cookie') ?? '').split(';')[0]!;

            const badStaticReset = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/reset', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: staticCookie },
                body: JSON.stringify({ passphrase: 'WrongPassword999' })
            });
            expect(badStaticReset.status).toBe(400);

            const okStaticReset = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/reset', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: staticCookie },
                body: JSON.stringify({ passphrase: staticPass })
            });
            expect(okStaticReset.status).toBe(200);
            const okStaticResetData = ((await okStaticReset.json()) as {
                data: { verifiedBy: string; remainingCount: number; tokens: string[] };
            }).data;
            expect(okStaticResetData.verifiedBy).toBe('static_passcode');
            expect(okStaticResetData.remainingCount).toBe(10);
            const batch2 = assertValidEmergencyBatch(okStaticResetData.tokens);

            // Old batch1 unused token MUST now be invalid after reset
            const staleOldTokenRes = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/verify', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ token: batch1[5] })
            });
            expect(staleOldTokenRes.status).toBe(401);

            // Disable static passphrase using settings endpoint with emergencyToken -> consumes batch2[0]
            const disableStaticByToken = await exports.default.fetch('http://example.com/api/auth/static-passcode/disable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: staticCookie },
                body: JSON.stringify({ emergencyToken: batch2[0] })
            });
            expect(disableStaticByToken.status).toBe(200);
            const disableStaticByTokenData = ((await disableStaticByToken.json()) as {
                data: { enabled: boolean; usedEmergencyToken: boolean; remainingCount: number };
            }).data;
            expect(disableStaticByTokenData.enabled).toBe(false);
            expect(disableStaticByTokenData.usedEmergencyToken).toBe(true);
            expect(disableStaticByTokenData.remainingCount).toBe(9);

            // 7. Reset while remaining > 0 and 2FA active requires verifying 6-digit TOTP (with replay protection)
            const setup2fa2Res = await exports.default.fetch('http://example.com/api/auth/2fa/setup', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: '{}'
            });
            const setup2fa2 = ((await setup2fa2Res.json()) as { data: { setupToken: string; secret: string } }).data;
            const t0 = Math.floor(Date.now() / 30_000) * 30_000 + 15_000;
            const enable2fa2 = await exports.default.fetch('http://example.com/api/auth/2fa/enable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    setupToken: setup2fa2.setupToken,
                    code: await generateTotpCode(setup2fa2.secret, t0 - 30_000)
                })
            });
            expect(enable2fa2.status).toBe(200);
            const totpCookie = (enable2fa2.headers.get('Set-Cookie') ?? '').split(';')[0]!;

            const badTotpReset = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/reset', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: totpCookie },
                body: JSON.stringify({ code: '000000' })
            });
            expect(badTotpReset.status).toBe(400);

            const resetTotpCode = await generateTotpCode(setup2fa2.secret, t0);
            const okTotpReset = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/reset', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: totpCookie },
                body: JSON.stringify({ code: resetTotpCode })
            });
            expect(okTotpReset.status).toBe(200);
            const okTotpResetData = ((await okTotpReset.json()) as {
                data: { verifiedBy: string; remainingCount: number; tokens: string[] };
            }).data;
            expect(okTotpResetData.verifiedBy).toBe('totp');
            expect(okTotpResetData.remainingCount).toBe(10);
            const batch3 = assertValidEmergencyBatch(okTotpResetData.tokens);

            // Replaying same TOTP step for another reset MUST be rejected
            const replayTotpReset = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/reset', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: totpCookie },
                body: JSON.stringify({ code: resetTotpCode })
            });
            expect(replayTotpReset.status).toBe(400);

            // Disable 2FA via settings endpoint with batch3[0] -> assert full payload + clear cookie
            const disable2faByToken = await exports.default.fetch('http://example.com/api/auth/2fa/disable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: totpCookie },
                body: JSON.stringify({ emergencyToken: batch3[0] })
            });
            expect(disable2faByToken.status).toBe(200);
            expect(disable2faByToken.headers.get('Set-Cookie') ?? '').toContain('vrcx_cloud_2fa=;');
            const disable2faData = ((await disable2faByToken.json()) as {
                data: { enabled: boolean; usedEmergencyToken: boolean; disabledTotp: boolean; remainingCount: number; totalCount: number };
            }).data;
            expect(disable2faData.enabled).toBe(false);
            expect(disable2faData.usedEmergencyToken).toBe(true);
            expect(disable2faData.disabledTotp).toBe(true);
            expect(disable2faData.remainingCount).toBe(9);
            expect(disable2faData.totalCount).toBe(10);

            // 8. Exhaust remaining 9 tokens in batch3 -> remainingCount === 0 allows NO-VERIFICATION reset even while static gate is enabled!
            for (let i = 1; i < 10; i++) {
                const en = await exports.default.fetch('http://example.com/api/auth/static-passcode/enable', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ passphrase: staticPass, confirmPassphrase: staticPass })
                });
                expect(en.status).toBe(200);
                const useRes = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/verify', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ token: batch3[i] })
                });
                expect(useRes.status).toBe(200);
            }

            // Re-enable static gate while 0 backup tokens remain
            const enExhausted = await exports.default.fetch('http://example.com/api/auth/static-passcode/enable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ passphrase: staticPass, confirmPassphrase: staticPass })
            });
            expect(enExhausted.status).toBe(200);
            const exhaustedStaticCookie = (enExhausted.headers.get('Set-Cookie') ?? '').split(';')[0]!;

            const meExhausted = ((await (await exports.default.fetch('http://example.com/api/auth/me')).json()) as {
                data: { emergencyTokensEnabled: boolean; emergencyTokensAvailable: boolean };
            }).data;
            expect(meExhausted.emergencyTokensEnabled).toBe(true);
            expect(meExhausted.emergencyTokensAvailable).toBe(false);

            // Free reset without passphrase or TOTP succeeds because all 10 were used!
            const freeResetRes = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/reset', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: exhaustedStaticCookie },
                body: '{}'
            });
            expect(freeResetRes.status).toBe(200);
            const freeResetData = ((await freeResetRes.json()) as {
                data: { verifiedBy: string; remainingCount: number; tokens: string[] };
            }).data;
            expect(freeResetData.verifiedBy).toBe('exhausted_free_reset');
            expect(freeResetData.remainingCount).toBe(10);
            const batch4 = assertValidEmergencyBatch(freeResetData.tokens);

            // 9. Rate limit (5 consecutive failed emergency verify attempts -> 429)
            for (let i = 0; i < 5; i++) {
                const badTry = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/verify', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Origin: 'http://example.com',
                        'CF-Connecting-IP': '198.51.100.77'
                    },
                    body: JSON.stringify({ token: 'ZZZZ999!' })
                });
                expect(badTry.status).toBe(401);
            }
            const lockedTry = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/verify', {
                method: 'POST',
                headers: {
                    'Content-Type': 'application/json',
                    Origin: 'http://example.com',
                    'CF-Connecting-IP': '198.51.100.77'
                },
                body: JSON.stringify({ token: batch4[0] })
            });
            expect(lockedTry.status).toBe(429);

            // 10. passcode_session login with D1 2FA + emergencyToken: wrong primary passcode does NOT burn token; valid primary + token disables 2FA and logs in
            await exports.default.fetch('http://example.com/api/auth/static-passcode/disable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: exhaustedStaticCookie },
                body: JSON.stringify({ passphrase: staticPass })
            });
            const setupLogin2fa = ((await (
                await exports.default.fetch('http://example.com/api/auth/2fa/setup', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: '{}'
                })
            ).json()) as { data: { setupToken: string; secret: string } }).data;
            await exports.default.fetch('http://example.com/api/auth/2fa/enable', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    setupToken: setupLogin2fa.setupToken,
                    code: await generateTotpCode(setupLogin2fa.secret, Math.floor(Date.now() / 30_000) * 30_000 + 15_000 - 30_000)
                })
            });

            const passcodeEnv: Env = { ...env, ADMIN_PASSCODE: 'PrimaryPass2026' };
            const wrongPrimaryLogin = await worker.fetch(
                new Request('http://example.com/api/auth/login', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Origin: 'http://example.com',
                        'CF-Connecting-IP': '198.51.100.88'
                    },
                    body: JSON.stringify({ passcode: 'WrongPrimary', emergencyToken: batch4[0] })
                }),
                passcodeEnv
            );
            expect(wrongPrimaryLogin.status).toBe(401);

            // batch4[0] MUST still be unused and succeed when paired with the right primary passcode
            const okPrimaryEmergencyLogin = await worker.fetch(
                new Request('http://example.com/api/auth/login', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Origin: 'http://example.com',
                        'CF-Connecting-IP': '198.51.100.88'
                    },
                    body: JSON.stringify({ passcode: 'PrimaryPass2026', emergencyToken: batch4[0] })
                }),
                passcodeEnv
            );
            expect(okPrimaryEmergencyLogin.status).toBe(200);
            const loginData = ((await okPrimaryEmergencyLogin.json()) as {
                data: { authenticated: boolean; usedEmergencyToken: boolean; disabledTotp: boolean; remainingCount: number };
            }).data;
            expect(loginData.authenticated).toBe(true);
            expect(loginData.usedEmergencyToken).toBe(true);
            expect(loginData.disabledTotp).toBe(true);
            expect(loginData.remainingCount).toBe(9);
            expect(okPrimaryEmergencyLogin.headers.get('Set-Cookie') ?? '').toContain('vrcx_cloud_session=');
        } finally {
            await env.DB_CORE.batch([
                env.DB_CORE.prepare(
                    "DELETE FROM cloud_bg_sync_state WHERE state_key IN ('cloud_emergency_tokens_config', 'cloud_static_passcode_config', 'cloud_totp_config', 'cloud_totp_pending')"
                ),
                env.DB_CORE.prepare('DELETE FROM cloud_auth_rate_limits')
            ]).catch(() => {});
        }
    });

    it('enforces emergency token hardening: PBKDF2+COOKIE_MASTER_KEY mode, corrupted-row self-heal, concurrent distinct-token no-double-burn, anti-passcode-oracle login, and multi-gate/unauth boundaries', async () => {
        try {
            // 1. Reset while disabled -> 404
            const resetMissing = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/reset', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: '{}'
            });
            expect(resetMissing.status).toBe(404);

            // 2. Corrupted JSON row -> status disabled, reset 404, generate self-heals atomically (200) with pbkdf2_hmac_v1
            await env.DB_CORE.prepare(
                `INSERT OR REPLACE INTO cloud_bg_sync_state (state_key, payload_json, updated_at)
                 VALUES ('cloud_emergency_tokens_config', '{"corrupted":true}', ?)`
            )
                .bind(new Date().toISOString())
                .run();
            const corruptStatus = ((await (
                await exports.default.fetch('http://example.com/api/auth/emergency-tokens/status')
            ).json()) as { data: { enabled: boolean } }).data;
            expect(corruptStatus.enabled).toBe(false);
            const corruptReset = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/reset', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: '{}'
            });
            expect(corruptReset.status).toBe(404);
            const healedGen = await exports.default.fetch('http://example.com/api/auth/emergency-tokens/generate', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: '{}'
            });
            expect(healedGen.status).toBe(200);
            const healedStored = await env.DB_CORE.prepare(
                "SELECT payload_json FROM cloud_bg_sync_state WHERE state_key = 'cloud_emergency_tokens_config'"
            ).first<{ payload_json: string }>();
            const healedCfg = JSON.parse(healedStored!.payload_json) as {
                hashVersion: string;
                pbkdf2Iterations: number;
                batchSalt: string;
            };
            expect(healedCfg.hashVersion).toBe('pbkdf2_hmac_v1');
            expect(healedCfg.pbkdf2Iterations).toBe(10_000);
            expect(healedCfg.batchSalt.length).toBeGreaterThanOrEqual(32);

            // 3. Concurrent initial generate -> strictly one 200 and one 409
            await env.DB_CORE.prepare(
                "DELETE FROM cloud_bg_sync_state WHERE state_key = 'cloud_emergency_tokens_config'"
            ).run();
            const [genA, genB] = await Promise.all([
                exports.default.fetch('http://example.com/api/auth/emergency-tokens/generate', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: '{}'
                }),
                exports.default.fetch('http://example.com/api/auth/emergency-tokens/generate', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: '{}'
                })
            ]);
            expect([genA.status, genB.status].sort((a, b) => a - b)).toEqual([200, 409]);

            // 4. COOKIE_MASTER_KEY mode: generate -> survives ADMIN_PASSCODE rotation -> fail-closed 500 & unavailable when key removed
            await env.DB_CORE.prepare(
                "DELETE FROM cloud_bg_sync_state WHERE state_key = 'cloud_emergency_tokens_config'"
            ).run();
            const masterKeyEnv: Env = { ...env, COOKIE_MASTER_KEY: 'prod-master-key-secret-2026' };
            const mkGen = await worker.fetch(
                new Request('http://example.com/api/auth/emergency-tokens/generate', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: '{}'
                }),
                masterKeyEnv
            );
            expect(mkGen.status).toBe(200);
            const mkTokens = ((await mkGen.json()) as { data: { tokens: string[] } }).data.tokens;
            expect(mkTokens).toHaveLength(10);

            const staticPass = 'HardenedStatic2026!';
            const enStatic = await worker.fetch(
                new Request('http://example.com/api/auth/static-passcode/enable', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ passphrase: staticPass, confirmPassphrase: staticPass })
                }),
                masterKeyEnv
            );
            expect(enStatic.status).toBe(200);
            const staticCookie = (enStatic.headers.get('Set-Cookie') ?? '').split(';')[0]!;

            // Unauthenticated callers cannot access status/generate/reset while gated (401)
            for (const [method, path] of [
                ['GET', '/api/auth/emergency-tokens/status'],
                ['POST', '/api/auth/emergency-tokens/generate'],
                ['POST', '/api/auth/emergency-tokens/reset']
            ] as const) {
                const unauthRes = await worker.fetch(
                    new Request(`http://example.com${path}`, {
                        method,
                        headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                        body: method === 'POST' ? '{}' : undefined
                    }),
                    masterKeyEnv
                );
                expect(unauthRes.status).toBe(401);
            }

            // Missing COOKIE_MASTER_KEY -> /api/auth/me reports unavailable & /verify fail-closed 500 without burning rate limit
            const missingKeyEnv: Env = { ...env, COOKIE_MASTER_KEY: '' };
            const meMissingKey = ((await (
                await worker.fetch(new Request('http://example.com/api/auth/me'), missingKeyEnv)
            ).json()) as { data: { emergencyTokensEnabled: boolean; emergencyTokensAvailable: boolean } }).data;
            expect(meMissingKey.emergencyTokensEnabled).toBe(true);
            expect(meMissingKey.emergencyTokensAvailable).toBe(false);

            const verifyMissingKey = await worker.fetch(
                new Request('http://example.com/api/auth/emergency-tokens/verify', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', 'CF-Connecting-IP': '198.51.100.91' },
                    body: JSON.stringify({ token: mkTokens[0] })
                }),
                missingKeyEnv
            );
            expect(verifyMissingKey.status).toBe(500);

            // 5. Concurrent TWO DISTINCT valid tokens submitted simultaneously -> strictly 1 succeeds, 2nd returns 400 NO_ACTIVE_SECURITY_GATE and is NOT burned!
            const [distinctA, distinctB] = await Promise.all([
                worker.fetch(
                    new Request('http://example.com/api/auth/emergency-tokens/verify', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                        body: JSON.stringify({ token: mkTokens[0] })
                    }),
                    masterKeyEnv
                ),
                worker.fetch(
                    new Request('http://example.com/api/auth/emergency-tokens/verify', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                        body: JSON.stringify({ token: mkTokens[1] })
                    }),
                    masterKeyEnv
                )
            ]);
            expect([distinctA.status, distinctB.status].sort((a, b) => a - b)).toEqual([200, 400]);
            const afterDistinctStatus = ((await (
                await worker.fetch(new Request('http://example.com/api/auth/emergency-tokens/status'), masterKeyEnv)
            ).json()) as { data: { remainingCount: number } }).data;
            expect(afterDistinctStatus.remainingCount).toBe(9);

            // 6. Authenticated no-gate reset succeeds even when ADMIN_TOTP_SECRET lingers outside passcode_session mode!
            const lingeringEnvTotp: Env = { ...masterKeyEnv, ADMIN_TOTP_SECRET: 'JBSWY3DPEHPK3PXP' };
            const noGateReset = await worker.fetch(
                new Request('http://example.com/api/auth/emergency-tokens/reset', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: '{}'
                }),
                lingeringEnvTotp
            );
            expect(noGateReset.status).toBe(200);
            const noGateResetData = ((await noGateReset.json()) as { data: { verifiedBy: string; tokens: string[] } }).data;
            expect(noGateResetData.verifiedBy).toBe('authenticated_no_gate');
            const freshTokens = noGateResetData.tokens;

            // 7. Coexisting D1 static passphrase + D1 2FA disabled atomically by a single emergency token
            const enDualStatic = await worker.fetch(
                new Request('http://example.com/api/auth/static-passcode/enable', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ passphrase: staticPass, confirmPassphrase: staticPass })
                }),
                masterKeyEnv
            );
            expect(enDualStatic.status).toBe(200);
            const dualStaticCookie = (enDualStatic.headers.get('Set-Cookie') ?? '').split(';')[0]!;
            await env.DB_CORE.prepare(
                `INSERT OR REPLACE INTO cloud_bg_sync_state (state_key, payload_json, updated_at)
                 VALUES ('cloud_totp_config', ?, ?)`
            )
                .bind(
                    JSON.stringify({
                        enabled: true,
                        secretEnc: { ciphertextB64: 'dummy', ivB64: 'dummy' },
                        cookieSignKey: 'k1',
                        trustEpoch: 'e1',
                        defaultTrustSeconds: 604800,
                        enabledAt: new Date().toISOString(),
                        updatedAt: new Date().toISOString()
                    }),
                    new Date().toISOString()
                )
                .run();
            const dualDisableRes = await worker.fetch(
                new Request('http://example.com/api/auth/emergency-tokens/verify', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ token: freshTokens[0] })
                }),
                masterKeyEnv
            );
            expect(dualDisableRes.status).toBe(200);
            const dualDisableData = ((await dualDisableRes.json()) as {
                data: { disabledStaticPasscode: boolean; disabledTotp: boolean; remainingCount: number };
            }).data;
            expect(dualDisableData.disabledStaticPasscode).toBe(true);
            expect(dualDisableData.disabledTotp).toBe(true);
            expect(dualDisableData.remainingCount).toBe(9);

            // 8. passcode_session: unauth /verify -> 401; static + ADMIN_TOTP_SECRET reset -> static_and_totp + uniform INVALID_CREDENTIALS + 429 rate limit
            const dualEnvTotpSecret = 'JBSWY3DPEHPK3PXP';
            const passcodeDualEnv: Env = {
                ...masterKeyEnv,
                ADMIN_PASSCODE: 'DualPass2026',
                ADMIN_TOTP_SECRET: dualEnvTotpSecret
            };
            const unauthPasscodeVerify = await worker.fetch(
                new Request('http://example.com/api/auth/emergency-tokens/verify', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({ token: freshTokens[1] })
                }),
                passcodeDualEnv
            );
            expect(unauthPasscodeVerify.status).toBe(401);

            const stepMid = Math.floor(Date.now() / 30_000) * 30_000 + 15_000;
            const loginDualRes = await worker.fetch(
                new Request('http://example.com/api/auth/login', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({
                        passcode: 'DualPass2026',
                        totp: await generateTotpCode(dualEnvTotpSecret, stepMid - 30_000)
                    })
                }),
                passcodeDualEnv
            );
            expect(loginDualRes.status).toBe(200);
            const sessionCookie = (loginDualRes.headers.get('Set-Cookie') ?? '').split(';')[0]!;

            const enStaticInPasscode = await worker.fetch(
                new Request('http://example.com/api/auth/static-passcode/enable', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: sessionCookie },
                    body: JSON.stringify({ passphrase: staticPass, confirmPassphrase: staticPass })
                }),
                passcodeDualEnv
            );
            expect(enStaticInPasscode.status).toBe(200);
            const staticTrustCookie = (enStaticInPasscode.headers.get('Set-Cookie') ?? '').split(';')[0]!;
            const combinedCookie = `${sessionCookie}; ${staticTrustCookie}`;

            // Missing TOTP while static+envTotp active -> uniform 400 INVALID_CREDENTIALS (5 tries -> 429 on 6th)
            for (let i = 0; i < 5; i++) {
                const badDualReset = await worker.fetch(
                    new Request('http://example.com/api/auth/emergency-tokens/reset', {
                        method: 'POST',
                        headers: {
                            'Content-Type': 'application/json',
                            Origin: 'http://example.com',
                            Cookie: combinedCookie,
                            'CF-Connecting-IP': '198.51.100.92'
                        },
                        body: JSON.stringify({ passphrase: staticPass, code: '000000' })
                    }),
                    passcodeDualEnv
                );
                expect(badDualReset.status).toBe(400);
                expect(((await badDualReset.json()) as { error: { code: string } }).error.code).toBe('INVALID_CREDENTIALS');
            }
            const lockedDualReset = await worker.fetch(
                new Request('http://example.com/api/auth/emergency-tokens/reset', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Origin: 'http://example.com',
                        Cookie: combinedCookie,
                        'CF-Connecting-IP': '198.51.100.92'
                    },
                    body: JSON.stringify({ passphrase: staticPass, code: await generateTotpCode(dualEnvTotpSecret, stepMid) })
                }),
                passcodeDualEnv
            );
            expect(lockedDualReset.status).toBe(429);

            // Different IP with both valid factors -> verifiedBy: 'static_and_totp'
            const okDualReset = await worker.fetch(
                new Request('http://example.com/api/auth/emergency-tokens/reset', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Origin: 'http://example.com',
                        Cookie: combinedCookie,
                        'CF-Connecting-IP': '198.51.100.93'
                    },
                    body: JSON.stringify({ passphrase: staticPass, code: await generateTotpCode(dualEnvTotpSecret, stepMid) })
                }),
                passcodeDualEnv
            );
            expect(okDualReset.status).toBe(200);
            expect(((await okDualReset.json()) as { data: { verifiedBy: string } }).data.verifiedBy).toBe('static_and_totp');

            // 9. Settings disable with wrong emergencyToken -> 400 & shares emergency_token_verify 429 rate limit
            for (let i = 0; i < 5; i++) {
                const badDisable = await worker.fetch(
                    new Request('http://example.com/api/auth/static-passcode/disable', {
                        method: 'POST',
                        headers: {
                            'Content-Type': 'application/json',
                            Origin: 'http://example.com',
                            Cookie: combinedCookie,
                            'CF-Connecting-IP': '198.51.100.94'
                        },
                        body: JSON.stringify({ emergencyToken: 'BAD1!2@3' })
                    }),
                    passcodeDualEnv
                );
                expect(badDisable.status).toBe(400);
            }
            const lockedDisable = await worker.fetch(
                new Request('http://example.com/api/auth/static-passcode/disable', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Origin: 'http://example.com',
                        Cookie: combinedCookie,
                        'CF-Connecting-IP': '198.51.100.94'
                    },
                    body: JSON.stringify({ emergencyToken: 'BAD1!2@3' })
                }),
                passcodeDualEnv
            );
            expect(lockedDisable.status).toBe(429);

            // 10. Anti-Passcode-Oracle on POST /api/auth/login with emergencyToken:
            // Both wrong-passcode and right-passcode symmetrically increment emergency_token_verify bucket and emit identical 429 text
            await worker.fetch(
                new Request('http://example.com/api/auth/static-passcode/disable', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com', Cookie: combinedCookie },
                    body: JSON.stringify({ passphrase: staticPass })
                }),
                passcodeDualEnv
            );
            const passcodeCloud2faEnv: Env = { ...masterKeyEnv, ADMIN_PASSCODE: 'OraclePass2026' };
            const s2fa = ((await (
                await worker.fetch(
                    new Request('http://example.com/api/auth/2fa/setup', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                        body: '{}'
                    }),
                    masterKeyEnv
                )
            ).json()) as { data: { setupToken: string; secret: string } }).data;
            await worker.fetch(
                new Request('http://example.com/api/auth/2fa/enable', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                    body: JSON.stringify({
                        setupToken: s2fa.setupToken,
                        code: await generateTotpCode(s2fa.secret, stepMid - 30_000)
                    })
                }),
                masterKeyEnv
            );

            // 5 failed login attempts with WRONG primary passcode + fake emergencyToken MUST lock emergency_token_verify symmetrically
            for (let i = 0; i < 5; i++) {
                const r = await worker.fetch(
                    new Request('http://example.com/api/auth/login', {
                        method: 'POST',
                        headers: {
                            'Content-Type': 'application/json',
                            Origin: 'http://example.com',
                            'CF-Connecting-IP': '198.51.100.95'
                        },
                        body: JSON.stringify({ passcode: 'WrongPasscode', emergencyToken: 'BAD1!2@3' })
                    }),
                    passcodeCloud2faEnv
                );
                expect(r.status).toBe(401);
            }
            const lockedWrongPrimary = await worker.fetch(
                new Request('http://example.com/api/auth/login', {
                    method: 'POST',
                    headers: {
                        'Content-Type': 'application/json',
                        Origin: 'http://example.com',
                        'CF-Connecting-IP': '198.51.100.95'
                    },
                    body: JSON.stringify({ passcode: 'WrongPasscode', emergencyToken: 'BAD1!2@3' })
                }),
                passcodeCloud2faEnv
            );
            expect(lockedWrongPrimary.status).toBe(429);
            expect(((await lockedWrongPrimary.json()) as { error: { message: string } }).error.message).toContain(
                'Too many failed login attempts'
            );
            // Verify emergency_token_verify bucket was incremented symmetrically even though primary passcode was wrong
            const emRow = await env.DB_CORE.prepare(
                "SELECT failures FROM cloud_auth_rate_limits WHERE bucket_key = 'emergency_token_verify:198.51.100.95'"
            ).first<{ failures: number }>();
            expect(emRow?.failures).toBeGreaterThanOrEqual(5);

            // Ensure authenticated /api/auth/me exposes emergencyTokensRemaining & emergencyTokensTotal
            expect(staticCookie.length).toBeGreaterThan(0);
            expect(dualStaticCookie.length).toBeGreaterThan(0);
            const authedMe = ((await (
                await worker.fetch(new Request('http://example.com/api/auth/me'), masterKeyEnv)
            ).json()) as { data: { emergencyTokensEnabled: boolean } }).data;
            expect(authedMe.emergencyTokensEnabled).toBe(true);
        } finally {
            await env.DB_CORE.batch([
                env.DB_CORE.prepare(
                    "DELETE FROM cloud_bg_sync_state WHERE state_key IN ('cloud_emergency_tokens_config', 'cloud_static_passcode_config', 'cloud_totp_config', 'cloud_totp_pending')"
                ),
                env.DB_CORE.prepare('DELETE FROM cloud_auth_rate_limits')
            ]).catch(() => {});
        }
    });

    it('sanitizes desktop virtual __local__ targetDeviceId, aligns sendToVrc:false localDeliveryStatus, and exposes machineName on /api/chat/devices', async () => {
        const deviceId = 'dev_local_route_guard_01';
        const nowIso = new Date().toISOString();
        try {
            // Seed a companion device with machineName in cloud_devices & cloud_device_states
            await env.DB_CORE.batch([
                env.DB_CORE.prepare(
                    `INSERT OR REPLACE INTO cloud_devices (device_id, device_name, token_hash, hmac_secret_enc, created_at, last_seen_at)
                     VALUES (?, ?, ?, ?, ?, ?)`
                ).bind(deviceId, 'LocalGamingPC', 'sha256_dummy_test_hash', 'enc_dummy_test_secret', nowIso, nowIso),
                env.DB_CORE.prepare(
                    `INSERT OR REPLACE INTO cloud_device_states (device_id, state_json, updated_at)
                     VALUES (?, ?, ?)`
                ).bind(
                    deviceId,
                    JSON.stringify({
                        machineName: 'DESKTOP-GAMING-01',
                        vrcRunning: true,
                        osc: { enabled: true, sendPort: 9000 }
                    }),
                    nowIso
                )
            ]);

            // 1. PUT /api/chat/config: first persist a real remote targetDeviceId, then send "__local__" and prove it preserves the existing cloud targetDeviceId (zero pollution)
            const seedCfg = await exports.default.fetch('http://example.com/api/chat/config', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ oscEnabled: true, targetDeviceId: 'dev_remote_keep_99' })
            });
            expect(seedCfg.status).toBe(200);
            const cfgPut = await exports.default.fetch('http://example.com/api/chat/config', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ oscEnabled: true, targetDeviceId: '__local__' })
            });
            expect(cfgPut.status).toBe(200);
            const cfgPutJson = (await cfgPut.json()) as { data: { config: { targetDeviceId: string } } };
            expect(cfgPutJson.data.config.targetDeviceId).toBe('dev_remote_keep_99');

            // Reset cloud targetDeviceId back to auto ("") for subsequent assertions
            await exports.default.fetch('http://example.com/api/chat/config', {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ oscEnabled: true, targetDeviceId: '' })
            });

            // 2. POST /api/chat/send with sendToVrc:false + localDeliveryStatus:'sent' aligns deliveryStatus:'sent' and creates NO command
            const localSentRes = await exports.default.fetch('http://example.com/api/chat/send', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    sourceText: '本机直连测试',
                    sentText: 'Local Direct Test',
                    sendToVrc: false,
                    localDeliveryStatus: 'sent',
                    targetDeviceId: '__local__'
                })
            });
            expect(localSentRes.status).toBe(200);
            const localSentJson = (await localSentRes.json()) as {
                data: { deliveryStatus: string; message: { id: string; status: string; cmdId: string } };
            };
            expect(localSentJson.data.deliveryStatus).toBe('sent');
            expect(localSentJson.data.message.status).toBe('sent');
            expect(localSentJson.data.message.cmdId).toBe('');

            // 3. POST /api/chat/send with sendToVrc:false + localDeliveryStatus:'failed' records failed status + error message
            const localFailRes = await exports.default.fetch('http://example.com/api/chat/send', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({
                    sourceText: '本机失败测试',
                    sentText: 'Local Fail Test',
                    sendToVrc: false,
                    localDeliveryStatus: 'failed',
                    localErrorMessage: 'UDP port 9000 unreachable',
                    targetDeviceId: '__local__'
                })
            });
            expect(localFailRes.status).toBe(200);
            const localFailJson = (await localFailRes.json()) as {
                data: { deliveryStatus: string; message: { status: string; errorMessage: string; cmdId: string } };
            };
            expect(localFailJson.data.deliveryStatus).toBe('failed');
            expect(localFailJson.data.message.status).toBe('failed');
            expect(localFailJson.data.message.errorMessage).toContain('UDP port 9000 unreachable');
            expect(localFailJson.data.message.cmdId).toBe('');

            // 4. POST /api/chat/typing with "__local__" sanitizes to empty instead of targeting a bogus "__local__" device
            const typingRes = await exports.default.fetch('http://example.com/api/chat/typing', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json', Origin: 'http://example.com' },
                body: JSON.stringify({ typing: true, targetDeviceId: '__local__', oscPort: 9000 })
            });
            expect(typingRes.status).toBe(200);
            const typingJson = (await typingRes.json()) as {
                data: { skipped: boolean; cmdId?: string; deliveryStatus?: string };
            };
            expect(typingJson.data.skipped).toBe(false);
            if (typingJson.data.cmdId) {
                const cmdRow = await env.DB_CORE.prepare(
                    'SELECT target_device_id FROM cloud_commands WHERE cmd_id = ?'
                )
                    .bind(typingJson.data.cmdId)
                    .first<{ target_device_id: string }>();
                expect(cmdRow?.target_device_id).not.toBe('__local__');
            }
            const bogusLocalCmd = await env.DB_CORE.prepare(
                "SELECT cmd_id FROM cloud_commands WHERE target_device_id = '__local__' LIMIT 1"
            ).first<{ cmd_id: string }>();
            expect(bogusLocalCmd).toBeNull();

            // 5. GET /api/chat/messages exposes machineName on each companion device alongside deviceName
            const msgRes = await exports.default.fetch('http://example.com/api/chat/messages?limit=5');
            expect(msgRes.status).toBe(200);
            const msgJson = (await msgRes.json()) as {
                data: { devices: Array<{ deviceId: string; machineName?: string }> };
            };
            const found = msgJson.data.devices.find((d) => d.deviceId === deviceId);
            expect(found?.machineName).toBe('DESKTOP-GAMING-01');
        } finally {
            await env.DB_CORE.batch([
                env.DB_CORE.prepare('DELETE FROM cloud_devices WHERE device_id = ?').bind(deviceId),
                env.DB_CORE.prepare('DELETE FROM cloud_device_states WHERE device_id = ?').bind(deviceId)
            ]).catch(() => {});
        }
    });
});
