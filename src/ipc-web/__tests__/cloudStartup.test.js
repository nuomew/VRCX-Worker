import { webcrypto } from 'node:crypto';
import { afterEach, expect, it, vi } from 'vitest';
import { encryptAesGcm, sha256Hex } from '../../../cloud/src/crypto/vault';
import { getWebStartup, getRssAggregatedFeed } from '../../../cloud/src/sync/backgroundFeedSync';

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
                bind() { return this; },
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
