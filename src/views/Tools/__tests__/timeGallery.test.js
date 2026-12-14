import { describe, expect, test } from 'vitest';
import { albumMarks, dayKey, newHistory, makeTimeline, readHistory, summarize, monthlyTime } from '../timeGallery';

const day = '2026-10-02';
const location = 'wrld_a:42~private(usr_hidden)';
const friends = new Map([
    ['a', '小葵'],
    ['b', '北屿']
]);
const entry = (time, type, userId, extra = {}) => ({ location, created_at: '2026-10-' + time, type, userId, ...extra });
function build(logs, photos = [], changes = []) {
    return makeTimeline({ logs, photos, changes }, 'self', friends);
}
describe('time gallery', () => {
    test('splits stays and actual attendance at local midnight, excludes self and other rooms', () => {
        const data = build([
            entry('01T23:30:00', 'Location', '', { time: 3600000 }),
            entry('01T23:35:00', 'OnPlayerJoined', 'a'),
            entry('01T23:50:00', 'OnPlayerLeft', 'a'),
            entry('01T23:55:00', 'OnPlayerJoined', 'b'),
            entry('02T00:10:00', 'OnPlayerLeft', 'b'),
            entry('02T00:12:00', 'OnPlayerJoined', 'self'),
            entry('02T00:15:00', 'OnPlayerJoined', 'a', { location: 'wrld_b:7' })
        ]);
        const report = summarize(data, day, day);
        expect(report.ms).toBe(30 * 60000);
        expect(report.friends.map((f) => [f.id, f.ms])).toEqual([['b', 10 * 60000]]);
        expect(data.visits[0].players.size).toBe(2);
        expect(data.days.get(day).ids).toEqual(new Set(['b']));
        expect(data.people.get('a').time).toBe(15 * 60000);
    });
    test('deduplicates photos, checks instance and never treats presence as a portrait', () => {
        const photo = {
            id: 'photo001',
            world_id: 'wrld_a',
            taken_at: day + 'T20:10:00',
            instance_id: '42',
            players_json: '[{"userId":"a","displayName":"小葵"}]'
        };
        const data = build(
            [entry('02T20:00:00', 'Location', '', { time: 3600000 })],
            [photo, photo, { ...photo, id: 'photo002', instance_id: '43', players_json: 'bad' }]
        );
        expect(data.photos.length).toBe(2);
        expect(data.visits[0].photos.map((p) => p.id)).toEqual(['photo001']);
        expect(data.visits[0].players.size).toBe(0);
        const linked = data.photos.find((p) => p.id === 'photo001');
        expect(linked.players[0].name).toBe('小葵');
        expect(linked.tags).toBeUndefined();
        expect(data.photos.find((p) => p.id === 'photo002').players).toEqual([]);
    });
    test('does not count an offline gap, tracks revisits and former names', () => {
        const data = build(
            [
                entry('01T15:00:00', 'Location', ''),
                entry('01T15:02:00', 'OnPlayerJoined', 'a'),
                entry('01T15:30:00', 'OnPlayerLeft', 'a'),
                entry('02T10:00:00', 'Location', '', { time: 120000 })
            ],
            [],
            [
                {
                    user_id: 'a',
                    previous_display_name: '青葵',
                    display_name: '小葵',
                    created_at: day + 'T10:00:00',
                    type: 'DisplayName'
                }
            ]
        );
        const r = summarize(data, '2026-10-01', day);
        expect(r.ms).toBe(32 * 60000);
        expect(r.worlds[0].count).toBe(2);
        expect(data.people.get('a').names.has('青葵')).toBe(true);
    });
    test('hides private and unreadable photos outside their owner’s private album', () => {
        const marks = {
            'timeGallery:a:photo:p1': '{"private":true}',
            'timeGallery:b:photo:p2': '{"private":true}',
            'timeGallery:b:photo:p3': '{"private":false}',
            'timeGallery:a:photo:p4': 'bad',
            'timeGallery:b:photo:p5': 'null'
        };
        expect([...albumMarks(marks).hiddenIds]).toEqual(['p1', 'p2', 'p4', 'p5']);
        const owner = albumMarks(marks, 'timeGallery:a:');
        expect([...owner.hiddenIds]).toEqual(['p2', 'p4', 'p5']);
        expect(owner.values['photo:p1'].private).toBe(true);
        expect(() => albumMarks(null)).toThrow();
    });
    test('keeps Worker object references distinct from standalone files and metadata-only records', () => {
        const photos = ['b2:screenshots/2026-10/a.webp', 'screenshots/2026-10/b.webp', 'local0001.jpg', ''].map(
            (key, i) => ({
                id: 'photo00' + i,
                taken_at: day + 'T20:0' + i + ':00',
                r2_thumb_key: key,
                thumb_bytes: 1024
            })
        );
        const model = build([], photos);
        expect(model.photos.map((p) => p.storage)).toEqual(['仅元数据', '服务器本地', 'R2', 'B2']);
        expect(model.photos.map((p) => p.bytes)).toEqual([0, 1024, 1024, 1024]);
        expect(model.photos.some((p) => p.url.includes('screenshots/2026-10'))).toBe(false);
    });
    test('ignores unverified late photos when computing duration', () => {
        const data = build(
            [entry('01T23:30:00', 'Location', ''), entry('01T23:34:00', 'OnPlayerJoined', 'a')],
            [{ id: 'late', world_id: 'wrld_a', taken_at: day + 'T05:30:00' }]
        );
        expect(data.visits[0].photos).toHaveLength(0);
        expect(data.people.get('a').time).toBe(0);
        expect(data.days.get(day).ms).toBe(0);
    });
    test('buckets intervals by attendance, not room entry month', () => {
        const data = build([
            { ...entry('01T00:00:00', 'Location', '', { time: 2 * 3600000 }), created_at: '2026-09-30T23:30:00' },
            entry('01T00:15:00', 'OnPlayerJoined', 'a'),
            entry('01T00:45:00', 'OnPlayerLeft', 'a')
        ]);
        const person = data.people.get('a');
        expect(dayKey(person.visits[0].start)).toBe('2026-10-01');
        expect(monthlyTime(person.visits, new Date(2026, 9, 7)).slice(-2)).toEqual([0, 1800000]);
        const yesterday = data.days.get('2026-09-30').visits[0];
        expect(yesterday.ms).toBe(1800000);
        expect(yesterday.players.size).toBe(0);
        expect(yesterday.events).toHaveLength(0);
    });
    test('continues through an empty archive page and merges deferred events once', async () => {
        const a = entry('01T02:00:00', 'Friend', 'a'),
            b = entry('01T01:00:00', 'Friend', 'b');
        const page = await readHistory(
            newHistory(),
            async (path, opts) => {
                if (!path.includes('friend-log')) return [];
                const q = new URL(path, 'https://test.invalid').searchParams;
                if (!opts.rawEnvelope || !q.get('includeDeferred')) return [];
                if (!q.has('beforeCreatedAt'))
                    return {
                        data: [],
                        deferredRows: [a],
                        truncated: true,
                        nextCursor: a.created_at,
                        nextSkipChunks: ['one']
                    };
                if (q.get('beforeCreatedAt') === a.created_at && q.get('skipChunks') === 'one') return { data: [a, b] };
                throw new Error('incorrect cursor');
            },
            new AbortController().signal
        );
        expect(page.changes).toEqual([a, b]);
        expect(page.more.changes).toBe(false);
    });
    test('preserves concurrent join events at the log cursor and photos at the ID cursor', async () => {
        const logs = Array.from({ length: 202 }, (_, i) =>
            entry('02T20:00:00', 'OnPlayerJoined', String(i), {
                created_at: new Date(1790963600000 - Math.floor(i / 3) * 1000).toISOString()
            })
        );
        const photos = logs.map((r, i) => ({ id: 'p' + (900 - i), taken_at: day + 'T20:00:00' }));
        const rows = await readHistory(
            newHistory(),
            async (path, options) => {
                if (path.includes('friend-log')) return [];
                if (path.includes('screenshots')) {
                    const id = new URL(path, 'https://test.invalid').searchParams.get('beforeId');
                    return photos.filter((p) => !id || p.id < id).slice(0, 200);
                }
                const { beforeCreatedAt, beforeInclusive } = options.json;
                return logs
                    .filter(
                        (e) =>
                            !beforeCreatedAt ||
                            e.created_at < beforeCreatedAt ||
                            (beforeInclusive && e.created_at === beforeCreatedAt)
                    )
                    .slice(0, Math.min(100, options.json.limit));
            },
            new AbortController().signal
        );
        expect(rows.photos).toEqual(photos);
        expect(rows.logs).toEqual(logs);
        expect(dayKey(Date.parse(photos[0].taken_at))).toBe(day);
    });
});
