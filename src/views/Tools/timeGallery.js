const pad = (n) => String(n).padStart(2, '0');
export function dayKey(t) {
    const d = new Date(t);
    return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate());
}
export const midnight = (day) => new Date(day + 'T00:00:00').getTime();
export function shift(day, n) {
    const d = new Date(midnight(day));
    return dayKey(d.setDate(d.getDate() + n));
}
export function clock(t) {
    const d = new Date(t);
    return pad(d.getHours()) + ':' + pad(d.getMinutes());
}
export function duration(ms) {
    if (!ms) return '暂无时长';
    const m = Math.floor(ms / 60000);
    return m ? (m >= 60 ? Math.floor(m / 60) + ' 小时 ' : '') + (m % 60 ? (m % 60) + ' 分钟' : '') : '不足 1 分钟';
}
const at = (r) => r.created_at || r.createdAt || r.dt;
const uid = (r) => String(r.userId || r.user_id || '');
const name = (r) => String(r.displayName || r.display_name || '');
const dateOrder = (a, b) => a.t - b.t;
const kind = (r) => String(r.type || '');
function changeKey(r) {
    return JSON.stringify([at(r), uid(r), kind(r), name(r), r.previousDisplayName || r.previous_display_name]);
}
export function newHistory() {
    return { logs: [], changes: [], photos: [], more: { logs: true, changes: true, photos: true } };
}

// Repeat the boundary timestamp for logs; one join burst can straddle two pages.
export async function readHistory(previous, request, signal) {
    const next = { ...previous, more: { ...previous.more } };
    await Promise.all(
        Object.keys(next.more).map(async (key) => {
            if (!next.more[key]) return;
            const items = (next[key] = previous[key].slice());
            const photo = key === 'photos';
            const changes = key === 'changes';
            // Worker fan-out caps each hot table at 100 rows for a mixed log query.
            const limit = key === 'logs' ? 100 : 200;
            const seen = changes ? new Set(items.map(changeKey)) : null;
            for (let page = 0; page < 8; page++) {
                if (signal.aborted) throw new Error('已取消');
                const last = items.at(-1);
                const before = changes ? next.changeCursor : last && at(last);
                let rows;
                if (key === 'logs') {
                    rows = await request('/api/gamelog/query', {
                        method: 'POST',
                        signal,
                        json: {
                            types: ['Location', 'OnPlayerJoined', 'OnPlayerLeft'],
                            limit,
                            beforeCreatedAt: before,
                            beforeInclusive: Boolean(before)
                        }
                    });
                } else {
                    const params = new URLSearchParams({ limit: String(limit) });
                    if (photo && last) {
                        params.set('before', last.taken_at);
                        params.set('beforeId', last.id);
                    }
                    if (changes) {
                        params.set('includeDeferred', '1');
                        if (before) {
                            params.set('beforeCreatedAt', before);
                            params.set('beforeInclusive', '1');
                        }
                        if (next.skip?.length) params.set('skipChunks', next.skip.join(','));
                    }
                    const response = await request(
                        (photo ? '/api/screenshots?' : '/api/friend-log/history?') + params,
                        { signal, rawEnvelope: changes }
                    );
                    rows = Array.isArray(response) ? response : response?.data;
                    if (changes && Array.isArray(rows)) {
                        for (const row of [...rows, ...(response.deferredRows || [])]) {
                            const id = changeKey(row);
                            if (!seen.has(id)) {
                                seen.add(id);
                                items.push(row);
                            }
                        }
                        if (!response.truncated && rows.length < limit) {
                            next.more[key] = false;
                            break;
                        }
                        const cursor = response.truncated ? response.nextCursor : at(rows.at(-1));
                        const skip = response.nextSkipChunks || [];
                        const advanced = skip.some((id) => !next.skip?.includes(id));
                        if (!cursor || (before && cursor >= before && !advanced)) {
                            next.incomplete = true;
                            next.more[key] = false;
                            break;
                        }
                        next.changeCursor = cursor;
                        next.skip = skip;
                        continue;
                    }
                }
                if (!Array.isArray(rows)) throw new Error('记录格式无效');
                if (before && !photo && rows.some((row) => at(row) === before)) {
                    while (items.length && at(items.at(-1)) === before) items.pop();
                }
                items.push(...rows);
                if (rows.length < limit) {
                    next.more[key] = false;
                    break;
                }
                const tail = items.at(-1);
                if (last && (photo ? tail.id === last.id : at(tail) === before)) {
                    next.more[key] = false;
                    next.incomplete = true;
                    break;
                }
            }
        })
    );
    next.changes.sort((a, b) => Date.parse(at(b)) - Date.parse(at(a)));
    return next;
}

function parsePlayers(row) {
    let list = row.players_json || row.players || [];
    if (typeof list === 'string') {
        try {
            list = JSON.parse(list);
        } catch {
            return [];
        }
    }
    return Array.isArray(list)
        ? list
              .filter((p) => p && typeof p === 'object')
              .map((p) => ({ id: uid(p) || String(p.id || ''), name: name(p) || String(p.name || '') }))
              .filter((p) => p.id || p.name)
        : [];
}
// Outside the owner's private album, hide every private or malformed photo mark.
export function albumMarks(storage, prefix = '') {
    if (!storage || typeof storage !== 'object' || Array.isArray(storage)) throw new Error('未能读取照片权限');
    const hiddenIds = new Set(),
        values = Object.create(null);
    for (const [key, encoded] of Object.entries(storage)) {
        if (!key.startsWith('timeGallery:')) continue;
        const photo = key.match(/^timeGallery:[^:]+:photo:(.+)$/);
        const mine = Boolean(prefix) && key.startsWith(prefix);
        if (!mine && !photo) continue;
        try {
            const value = JSON.parse(encoded);
            if (photo && (!value || typeof value !== 'object' || Array.isArray(value))) throw new Error('标注格式错误');
            if (mine) values[key.slice(prefix.length)] = value;
            else if (photo && value.private) hiddenIds.add(photo[1]);
        } catch {
            if (photo) hiddenIds.add(photo[1]);
        }
    }
    return { hiddenIds, values };
}

export function photoStorage(row) {
    const key = String(row.r2_thumb_key ?? row.r2ThumbKey ?? '');
    if (row.storageProvider === 'local') return '服务器本地';
    if (key.startsWith('b2:') || row.storageProvider === 'b2') return 'B2';
    if (key.startsWith('screenshots/') || row.storageProvider === 'r2') return 'R2';
    return key ? '服务器本地' : '仅元数据';
}

export function makeTimeline(raw, self, friends) {
    const people = new Map(),
        visits = [],
        photos = [],
        changes = [],
        seen = new Set();
    function addPerson(id, display) {
        if (!id || id === self) return;
        let person = people.get(id);
        if (!person) {
            person = { id, name: display || id, names: new Set(), visits: [], changes: [], time: 0, longest: 0 };
            people.set(id, person);
        }
        if (display) {
            person.names.add(display);
            person.name = display;
        }
        return person;
    }
    for (const r of raw.changes.slice().reverse()) {
        const id = uid(r),
            t = Date.parse(at(r));
        if (!Number.isFinite(t) || !id || id === self) continue;
        const previous = r.previousDisplayName || r.previous_display_name;
        const p = addPerson(id, name(r));
        if (previous) p.names.add(previous);
        const event = { id, t, type: kind(r), name: name(r), previous };
        changes.push(event);
        p.changes.push(event);
    }
    for (const r of raw.photos) {
        const t = Date.parse(r.taken_at || r.takenAt);
        if (!Number.isFinite(t) || !r.id || seen.has(r.id)) continue;
        seen.add(r.id);
        const players = parsePlayers(r);
        for (const p of players) {
            const person = addPerson(p.id, p.name);
            if (person) person.captured = true;
        }
        const storage = photoStorage(r);
        photos.push({
            id: String(r.id),
            t,
            day: dayKey(t),
            world: r.world_id || r.worldId || '',
            room: r.instance_id || r.instanceId || '',
            title: r.world_name || r.worldName || '未记录世界',
            players,
            storage,
            bytes: storage === '仅元数据' ? 0 : Number(r.thumb_bytes) || 0,
            url: '/api/media/screenshots/' + encodeURIComponent(r.id)
        });
    }
    photos.sort(dateOrder);
    // Compare room numbers only, never show the raw instance access string.
    const room = (s) =>
        String(s || '')
            .split(':')
            .at(-1)
            .split('~')[0];
    const logs = raw.logs
        .map((r) => ({ ...r, t: Date.parse(at(r)) }))
        .filter((r) => Number.isFinite(r.t))
        .sort((a, b) => dateOrder(a, b) || Number(b.type === 'Location') - Number(a.type === 'Location'));
    let active;
    for (const r of logs) {
        const t = r.t,
            loc = r.location || '',
            ms =
                Number.isSafeInteger(Number(r.time)) && Number(r.time) > 0 && Number(r.time) < 31536000000
                    ? Number(r.time)
                    : 0;
        if (r.type === 'Location') {
            if (active?.start === t && active.loc === loc) continue;
            active = {
                start: t,
                end: t + ms,
                known: ms > 0,
                loc,
                world: r.worldId || r.world_id || loc.split(':')[0],
                title: r.worldName || r.world_name || '未记录世界',
                players: new Map(),
                events: [],
                photos: []
            };
            visits.push(active);
            continue;
        }
        const id = uid(r);
        if (
            !active ||
            !id ||
            id === self ||
            (loc && active.loc && loc !== active.loc) ||
            (active.known && t > active.end)
        )
            continue;
        const p = addPerson(id, name(r));
        const join = r.type === 'OnPlayerJoined';
        const player = active.players.get(id) || { id, ms: 0, intervals: [] };
        if (join) {
            player.from ??= t;
        } else {
            const from = player.from ?? Math.max(active.start, t - ms);
            player.intervals.push([from, t]);
            delete player.from;
        }
        active.players.set(id, player);
        active.events.push({ t, id, join, name: name(r) || p.name });
        if (!active.known) active.end = Math.max(active.end, t);
    }
    let pos = -1;
    for (const photo of photos) {
        while (pos + 1 < visits.length && visits[pos + 1].start <= photo.t) pos++;
        const v = visits[pos];
        if (
            !v ||
            !photo.world ||
            photo.world !== v.world ||
            (photo.room && room(photo.room) !== room(v.loc)) ||
            photo.t > v.end
        )
            continue;
        v.photos.push(photo);
        photo.visit = v;
    }
    for (const [i, v] of visits.entries()) {
        const after = visits[i + 1];
        if (after && after.start < v.end) v.end = after.start;
        v.ms = v.end - v.start;
        v.key = v.world + '@' + v.start;
        for (const player of v.players.values()) {
            if (player.from != null) player.intervals.push([player.from, v.end]);
            player.ms = overlap(player, v.start, v.end);
            const p = people.get(player.id);
            p.visits.push({ v, ms: player.ms, start: player.intervals[0][0], intervals: player.intervals });
            p.time += player.ms;
            p.longest = Math.max(p.longest, player.ms);
        }
        v.events.push(...v.photos.map((photo) => ({ photo, t: photo.t })));
        v.events.sort(dateOrder);
    }
    for (const [id, display] of friends) addPerson(id, display);
    const companions = Array.from(people.values())
        .filter((p) => friends.has(p.id) && (p.visits.length || p.changes.length || p.captured))
        .sort((a, b) => b.time - a.time || b.visits.length - a.visits.length);
    const days = new Map();
    function day(d) {
        if (!days.has(d)) days.set(d, { date: d, visits: [], photos: [], ms: 0, ids: new Set() });
        return days.get(d);
    }
    for (const v of visits) {
        let t = v.start;
        do {
            const d = day(dayKey(t));
            const end = Math.min(v.end, midnight(shift(d.date, 1)));
            d.ms += end - t;
            const players = new Map([...v.players].filter(([, p]) => present(p, t, end)));
            const slice = {
                ...v,
                players,
                start: t,
                end,
                ms: end - t,
                continued: t > v.start,
                known: v.known && v.end === end,
                photos: v.photos.filter((p) => p.day === d.date),
                events: v.events.filter((e) => dayKey(e.t) === d.date)
            };
            d.visits.push(slice);
            for (const id of players.keys()) if (friends.has(id)) d.ids.add(id);
            t = end;
        } while (t < v.end);
    }
    for (const photo of photos) day(photo.day).photos.push(photo);
    return {
        friends,
        visits,
        days,
        photos: photos.reverse(),
        people,
        companions,
        changes,
        dates: [...days.keys()].sort().reverse()
    };
}

function overlap(player, start, end) {
    return player.intervals.reduce((sum, [a, b]) => sum + Math.max(0, Math.min(b, end) - Math.max(a, start)), 0);
}
function present(player, start, end) {
    return (
        player.intervals.some(([a, b]) => b >= start && a < end && (b > start || a === start || start === end)) ||
        (start === end && player.intervals.some(([a]) => a === start))
    );
}
export function monthlyTime(visits, now = new Date()) {
    const result = Array(12).fill(0);
    for (const { intervals, v } of visits) {
        for (const [start, stop] of intervals) {
            let t = start;
            while (t < Math.min(stop, v.end)) {
                const d = new Date(t);
                const end = Math.min(stop, v.end, new Date(d.getFullYear(), d.getMonth() + 1, 1).getTime());
                const index = 11 - ((now.getFullYear() - d.getFullYear()) * 12 + now.getMonth() - d.getMonth());
                if (index >= 0 && index < 12) result[index] += end - t;
                t = end;
            }
        }
    }
    return result;
}

export function topWorlds(visits) {
    const map = new Map();
    for (const v of visits) {
        const key = v.world || v.title;
        const entry = map.get(key) || { title: v.title, count: 0, v };
        entry.count++;
        map.set(key, entry);
    }
    return Array.from(map.values()).sort((a, b) => b.count - a.count);
}

export function summarize(data, from, to) {
    const start = midnight(from),
        end = midnight(shift(to, 1));
    const days = Array.from(data.days.values()).filter((d) => d.date >= from && d.date <= to && d.visits.length);
    const visits = data.visits.filter((v) => v.start < end && (v.end > start || v.start >= start));
    const photos = data.photos.filter((p) => p.t >= start && p.t < end);
    const changes = data.changes.filter((c) => c.t >= start && c.t < end);
    const worlds = topWorlds(visits);
    const ms = days.reduce((n, d) => n + d.ms, 0);
    const pals = new Map(),
        hours = Array(24).fill(0);
    let longest = 0;
    for (const v of visits) {
        if (v.start >= start) hours[new Date(v.start).getHours()]++;
        const length = Math.min(end, v.end) - Math.max(start, v.start);
        longest = Math.max(longest, length);
        for (const p of v.players.values()) {
            if (!data.friends.has(p.id) || !present(p, start, end)) continue;
            const entry = pals.get(p.id) || { id: p.id, name: data.people.get(p.id).name, count: 0, ms: 0 };
            entry.count++;
            entry.ms += overlap(p, Math.max(start, v.start), Math.min(end, v.end));
            pals.set(p.id, entry);
        }
    }
    const peak = hours.indexOf(Math.max(...hours));
    return {
        visits,
        days,
        photos,
        changes,
        worlds,
        ms,
        longest,
        friends: [...pals.values()].sort((a, b) => b.ms - a.ms || b.count - a.count),
        added: changes.filter((c) => c.type === 'Friend').length,
        removed: changes.filter((c) => c.type === 'Unfriend').length,
        peak: hours[peak] ? pad(peak) + ':00 – ' + pad((peak + 1) % 24) + ':00' : '暂无记录',
        title: !visits.length
            ? '等待下一次出发'
            : worlds.length >= 10
              ? '世界旅行家'
              : photos.length >= visits.length
                ? '光影收藏家'
                : pals.size > 2
                  ? '聚会召集人'
                  : '时光漫游者'
    };
}
