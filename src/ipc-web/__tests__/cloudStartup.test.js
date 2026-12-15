import { webcrypto } from 'node:crypto';
import { afterEach, expect, it, vi } from 'vitest';
import { encryptAesGcm, sha256Hex } from '../../../cloud/src/crypto/vault';
import { getWebStartup, getRssAggregatedFeed, prepareFriendLogChanges } from '../../../cloud/src/sync/backgroundFeedSync';

// The direct D1 fixture never opens a Worker-only external MySQL socket.
vi.mock('../../../cloud/src/db/externalMysql', () => ({}));

afterEach(() => vi.unstubAllGlobals());

async function prepareSnapshot() {
    vi.stubGlobal('crypto', webcrypto);
    vi.stubGlobal('fetch', vi.fn(() => { throw new Error('Unexpected upstream read'); }));
    const key = crypto.randomUUID();
    const auth = crypto.randomUUID();
    const { ciphertextB64, ivB64 } = await encryptAesGcm(key, JSON.stringify({ auth }));
    const syncedAt = new Date(Date.now() - 1000).toISOString();
    const meta = { lastStatus: 'ok', lastSuccessAt: syncedAt, lastRunAt: syncedAt };
    const owner = {
        userId: 'usr_self', sessionHash: await sha256Hex(auth),
        viewer: {
            id: 'usr_self', displayName: 'Alice', email: 'private', presence: { platform: 'web', extra: true },
            isAdult: false, hasSharedConnectionsOptOut: true
        }
    };
    const rss = { syncedAt, onlineFriends: [{ id: 'usr_friend', platform: 'web' }] };
    const friends = [{ user_id: 'usr_friend', display_name: 'Friend', friend_number: 1 }];
    const db = {
        prepare(sql) {
            return {
                sql,
                bind(...values) { this.values = values; return this; },
                async all() { return { results: [] }; },
                async first() {
                    return sql.includes('cloud_rss_snapshot') ? { payload_json: JSON.stringify(rss) } : null;
                }
            };
        },
        async batch(statements) {
            return statements.map(({ sql }) => {
                if (sql.includes('FROM friend_log_current')) return { results: friends };
                if (sql.includes('cloud_cookie_vault')) {
                    return { results: [{ ciphertext_b64: ciphertextB64, iv_b64: ivB64, updated_at: syncedAt }] };
                }
                if (sql.includes('cloud_bg_sync_state')) {
                    return { results: [
                        { state_key: 'poller_meta', payload_json: JSON.stringify(meta) },
                        { state_key: 'friend_log_owner', payload_json: JSON.stringify(owner) }
                    ] };
                }
                return { results: [] };
            });
        }
    };
    return { env: { COOKIE_MASTER_KEY: key, DB_CORE: db, DB_FEED: db, DB_GAMELOG: db }, rss, meta, owner, friends };
}

it('backfills one offline page per tick, keeps images through backoff and stops on the final page', async () => {
    const { env, owner } = await prepareSnapshot();
    const rows = Array.from({ length: 101 }, (_, i) => ({ user_id: 'usr_' + i }));
    const tick = async (minutes) => {
        const ms = Date.now() + minutes * 60_000;
        const at = new Date(ms).toISOString();
        const changes = await prepareFriendLogChanges(env, [], {}, at, ms, at, false, rows, owner, owner.sessionHash);
        const write = changes.dbStmts.find((stmt) => stmt.values[0] === 'friend_log_owner');
        if (write) Object.assign(owner, JSON.parse(write.values[1]));
        expect(changes.historyTuples).toEqual([]);
        return changes.offlineAvatarsChanged;
    };
    const first = rows.slice(0, 100).map(({ user_id }, i) => ({
        id: user_id, currentAvatarImageUrl: 'https://api.vrchat.cloud/api/1/image/file_abc/' + i + '/256'
    }));
    first[0].userIcon = 'https://api.vrchat.cloud/api/1/file/file_def/4/file?ignored=1';
    fetch.mockResolvedValueOnce(new Response(JSON.stringify(first)));
    expect(await tick(0)).toBe(true);
    expect(owner.avatarFiles.usr_0).toBe('file_def/4');
    expect(owner.avatarOffset).toBe(100);
    fetch.mockResolvedValueOnce(new Response('', { status: 429 }));
    expect(await tick(1)).toBe(false);
    expect(owner.avatarFiles.usr_99).toBe('file_abc/99');
    await tick(2);
    expect(fetch).toHaveBeenCalledTimes(2);
    fetch.mockResolvedValueOnce(new Response(JSON.stringify([
        { id: 'usr_100', userIcon: 'https://other.invalid/file/file_123/3', currentAvatarImageUrl: first[2].currentAvatarImageUrl },
        { id: 'usr_removed', currentAvatarImageUrl: first[0].currentAvatarImageUrl }
    ])));
    expect(await tick(12)).toBe(true);
    expect(fetch.mock.calls.map(([url]) => new URL(url).search)).toEqual([
        '?offline=true&n=100&offset=0', '?offline=true&n=100&offset=100', '?offline=true&n=100&offset=100'
    ]);
    expect(owner.avatarFiles.usr_100).toBe('file_abc/2');
    expect(owner.avatarFiles.usr_removed).toBeUndefined();
    expect(await tick(13)).toBe(false);
    expect(fetch).toHaveBeenCalledTimes(3);
});

it('keeps online images for the next offline startup and discards them on account switch', async () => {
    const { env, owner, friends, rss } = await prepareSnapshot();
    const ms = Date.now();
    const at = new Date(ms).toISOString();
    const online = [{ id: 'usr_friend', displayName: 'Friend', currentAvatarImageUrl: 'https://api.vrchat.cloud/api/1/image/file_abc/1/256' }];
    const result = await prepareFriendLogChanges(env, online, {}, at, ms, at, false, friends, owner, owner.sessionHash);
    expect(result.offlineAvatarsChanged).toBe(false);
    expect(fetch).not.toHaveBeenCalled();
    Object.assign(owner, JSON.parse(result.dbStmts.find((s) => s.values[0] === 'friend_log_owner').values[1]));
    rss.onlineFriends = [];
    expect((await getWebStartup(env)).friends[0].avatar_url).toContain('file_abc/1/');
    fetch.mockResolvedValueOnce(new Response(JSON.stringify({ id: 'usr_other', friends: [] })));
    const switched = await prepareFriendLogChanges(env, [], {}, at, ms, at, true, friends, owner, 'new');
    expect(JSON.parse(switched.dbStmts[1].values[1])).toEqual({ userId: 'usr_other' });
    expect(fetch).toHaveBeenCalledTimes(1);
});

it('includes only current friend images in startup and catch-up without contacting VRChat', async () => {
    const { env, owner, friends, meta, rss } = await prepareSnapshot();
    friends.push({ user_id: 'usr_off', display_name: 'Offline', friend_number: 2 });
    owner.avatarFiles = { usr_off: 'file_abcdef/3', usr_removed: 'file_aaaa/4' };
    const startup = await getWebStartup(env);
    expect(startup.friends[1].avatar_url).toBe('https://api.vrchat.cloud/api/1/image/file_abcdef/3/256');
    expect(JSON.stringify(startup)).not.toContain('file_aaaa');
    owner.avatarFiles.usr_off = 'file_abcdef/7';
    meta.lastRosterChangeAt = rss.syncedAt = meta.lastSuccessAt = new Date().toISOString();
    const delta = await getRssAggregatedFeed(env, {
        viewerId: owner.userId, since: startup.syncedAt, onlineRevision: startup.onlineRevision
    });
    expect(delta.roster[1].avatar_url).toContain('/7/256');
    expect(fetch).not.toHaveBeenCalled();
});

it('distinguishes an uninitialized roster from a verified empty account and catches up after a skipped change', async () => {
    const { env, rss, meta, owner, friends } = await prepareSnapshot();
    friends.length = 0;
    rss.onlineFriends = [];
    expect((await getWebStartup(env)).status).toBe('unavailable');
    owner.confirmedEmpty = true;
    const startup = await getWebStartup(env);
    expect(startup).toMatchObject({ status: 'ready', friends: [] });
    friends.push({ user_id: 'usr_new', display_name: 'New', friend_number: 1 });
    meta.lastRosterChangeAt = new Date(Date.now() - 500).toISOString();
    rss.syncedAt = meta.lastSuccessAt = new Date().toISOString();
    const delta = await getRssAggregatedFeed(env, {
        viewerId: owner.userId, since: startup.syncedAt, onlineRevision: startup.onlineRevision
    });
    expect(delta.roster).toEqual(friends);
    expect(delta.onlineUnchanged).toBe(false);
    expect(fetch).not.toHaveBeenCalled();
});

it('restores only display data and omits unchanged online rows without reaching VRChat', async () => {
    const { env, rss } = await prepareSnapshot();
    const data = await getWebStartup(env);
    expect(data.status).toBe('ready');
    expect(data.viewer).toEqual({
        id: 'usr_self', displayName: 'Alice', presence: { platform: 'web' },
        isAdult: false, hasSharedConnectionsOptOut: true
    });
    const options = { viewerId: data.viewer.id, onlineRevision: data.onlineRevision };
    expect(await getRssAggregatedFeed(env, options)).toMatchObject({ onlineUnchanged: true, onlineFriends: [] });
    rss.onlineFriends = [];
    expect(await getRssAggregatedFeed(env, options)).toMatchObject({ onlineUnchanged: false, onlineFriends: [] });
    expect(fetch).not.toHaveBeenCalled();
});

it('rejects mismatched sessions, expired sessions, incomplete rosters and inconsistent commits', async () => {
    const { env, meta, owner, rss } = await prepareSnapshot();
    rss.onlineFriendsTruncated = true;
    expect((await getWebStartup(env)).status).toBe('unavailable');
    rss.onlineFriendsTruncated = false;
    rss.syncedAt = new Date(0).toISOString();
    expect((await getWebStartup(env)).status).toBe('unavailable');
    rss.syncedAt = meta.lastSuccessAt;
    owner.sessionHash = await sha256Hex(crypto.randomUUID());
    expect((await getWebStartup(env)).status).toBe('unavailable');
    expect(await getRssAggregatedFeed(env, { viewerId: owner.userId, forceSync: true })).toMatchObject({
        hasVrcSession: false, changed: false, onlineFriends: []
    });
    expect(await getRssAggregatedFeed(env, { viewerId: owner.userId })).toMatchObject({
        hasVrcSession: false, changed: false, onlineFriends: []
    });
    meta.lastStatus = 'auth_expired';
    expect((await getWebStartup(env)).status).toBe('signed_out');
    expect(fetch).not.toHaveBeenCalled();
});
