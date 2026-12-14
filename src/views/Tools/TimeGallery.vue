<template>
    <main id="chart" ref="page" class="x-container time">
        <header class="row">
            <button class="back" @click="router.push({ name: 'tools' })"><i class="ri-arrow-left-line" /> 工具</button>
            <small>/</small>
            <h1>时光馆</h1>
            <button class="box push" aria-label="刷新记录" :disabled="pending || saving || !owner" @click="load()">
                <i class="ri-refresh-line" />
            </button>
        </header>
        <nav>
            <button v-for="(t, i) in tabs" :key="t" :class="{ on: tab === i }" @click="go(i)">
                <i :class="'ri-' + icons[i] + '-line'" />{{ t }}
            </button>
        </nav>
        <section v-if="!owner" class="card center">请先登录 VRChat 账号。</section>
        <template v-else>
            <section v-if="error" class="card row" role="alert">
                {{ error }}<button class="box" @click="load(ready)">重试</button>
            </section>
            <section v-if="!ready && pending" class="card center" role="status">正在整理游玩记录和照片…</section>
            <template v-if="ready">
                <section v-if="more || raw.incomplete || pending" class="row warning" role="status">
                    <span v-if="pending">正在读取记录 · {{ raw.logs.length }} 条日志</span>
                    <span v-else
                        >仅统计已加载的记录。{{
                            raw.incomplete ? '有同一时刻的大量记录，部分历史无法完整分页。' : ''
                        }}</span
                    >
                    <button v-if="more && !pending" class="link" @click="load(true)">加载更早记录</button>
                    <button v-if="more && !pending" class="link" @click="load(true, true)">读取全部历史</button>
                </section>
                <section v-if="!dates.length && tab !== 3 && !raw.changes.length" class="card center">
                    <h2>暂时没有游玩记录</h2>
                    <p>请在 Windows 伴侣开启日志和截图同步，再刷新时光馆。</p>
                    <button class="box" @click="load()">刷新</button>
                </section>
                <div v-else-if="tab === 0" class="split">
                    <aside class="stack">
                        <section class="card">
                            <div class="row">
                                <h2>{{ month.slice(0, 4) }} 年 {{ +month.slice(5) }} 月</h2>
                                <button class="box push" aria-label="上个月" @click="move(-1)">‹</button
                                ><button class="box" aria-label="下个月" @click="move(1)">›</button>
                            </div>
                            <div class="days">
                                <small v-for="s in '一二三四五六日'" :key="s">{{ s }}</small>
                                <button
                                    v-for="d in calendar"
                                    :key="d"
                                    :aria-label="d"
                                    :class="{
                                        off: !d.startsWith(month),
                                        active: selected === d,
                                        marked: data.days.has(d)
                                    }"
                                    @click="selectDay(d)">
                                    {{ +d.slice(-2) }}
                                </button>
                            </div>
                            <div class="row rule">
                                <small>● 有游玩记录或照片</small
                                ><button v-if="dates.length" class="link push" @click="selectDay(dates[0])">
                                    <i class="ri-history-line" /> 最近一次
                                </button>
                            </div>
                        </section>
                        <section class="card stack calendar-summary">
                            <h3>本月足迹</h3>
                            <div class="stats">
                                <div>
                                    活跃天数<b>{{ monthly.days.length }} 天</b>
                                </div>
                                <div>
                                    访问世界<b>{{ monthly.worlds.length }} 个</b>
                                </div>
                                <div>
                                    拍摄照片<b>{{ monthly.photos.length }} 张</b>
                                </div>
                            </div>
                            <div class="row">
                                <span class="pile"
                                    ><button
                                        v-for="p in monthly.friends.slice(0, 5)"
                                        :key="p.id"
                                        class="face"
                                        :title="p.name"
                                        @click="showFriend(p.id)">
                                        {{ p.name.slice(0, 1) }}
                                    </button></span
                                ><button class="link push" @click="monthReport">查看月报 →</button>
                            </div>
                        </section>
                    </aside>
                    <article v-if="day" class="stack">
                        <button class="hero" @click="replay(day.visits[0])">
                            <img v-if="cover" :src="cover.url" alt="" @error="hideImage" />
                            <span class="badge"><i class="ri-movie-2-line" /> 聚会回放</span>
                            <span
                                >{{ selected }}　星期{{ '日一二三四五六'[new Date(midnight(selected)).getDay()] }}</span
                            >
                            <strong>{{ cover?.title || day.visits[0]?.title || '当天足迹' }}</strong>
                            <span class="row"
                                ><span><i class="ri-time-line" /> {{ duration(day.ms) }}</span
                                ><span>◉ {{ activeWorlds.length }} 个世界</span
                                ><span>{{ day.ids.size }} 位好友</span></span
                            >
                        </button>
                        <section class="card">
                            <div class="row">
                                <h3>当天行程</h3>
                                <button class="link push" @click="editNote('day:' + selected)">
                                    <i class="ri-quill-pen-line" /> 写回忆
                                </button>
                            </div>
                            <p class="memo">{{ marks['day:' + selected] }}</p>
                            <button v-for="v in day.visits" :key="v.key" class="line row" @click="replay(v)">
                                <time>{{ clock(v.start) }}</time
                                ><img
                                    v-if="visitImage(v)"
                                    :src="visitImage(v)"
                                    class="thumb"
                                    alt=""
                                    @error="hideImage" /><i v-else class="ri-earth-line placeholder" />
                                <span class="grow"
                                    ><b>{{ v.title }}</b
                                    ><small>{{ duration(v.ms) }}</small></span
                                >
                                <span class="pile"
                                    ><span
                                        v-for="id in visitFriends(v).slice(0, 4)"
                                        :key="id"
                                        class="face"
                                        :title="personName(id)"
                                        >{{ personName(id).slice(0, 1) }}</span
                                    ></span
                                >
                                ›
                            </button>
                            <small v-if="!day.visits.length">当天只有照片，未同步世界访问记录。</small>
                        </section>
                        <div class="row">
                            <h3>当天照片 · {{ activePhotos.length }}</h3>
                            <button class="link push" @click="openAlbum(selected)">进入相册 →</button>
                        </div>
                        <div class="photos">
                            <button v-for="p in activePhotos.slice(0, 6)" :key="p.id" @click="showPhoto(p)">
                                <img v-if="p.storage !== '仅元数据'" loading="lazy" :src="p.url" :alt="p.title" />
                            </button>
                        </div>
                    </article>
                    <section v-else class="card center">
                        <h2>{{ selected }} 没有记录</h2>
                        <small>请选择标有圆点的日期。</small>
                    </section>
                </div>
                <div v-else-if="tab === 1" class="split">
                    <aside class="stack">
                        <section class="card stack">
                            <h2>同行好友 {{ companions.length }}</h2>
                            <input v-model="friendQuery" type="search" placeholder="搜索好友或曾用名" />
                            <div class="scroll">
                                <button
                                    v-for="p in companions"
                                    :key="p.id"
                                    class="person row"
                                    :class="{ selected: p === companion }"
                                    @click="friendId = p.id">
                                    <img
                                        v-if="profile(p.id)"
                                        :src="profile(p.id)"
                                        alt=""
                                        class="face"
                                        loading="lazy"
                                        @error="hideImage" /><span v-else class="face">{{ p.name.slice(0, 1) }}</span>
                                    <span class="grow"
                                        ><b>{{ p.name }}</b
                                        ><small v-if="p.visits.length"
                                            >最近同游　{{ dayKey(p.visits.at(-1).start) }}</small
                                        ></span
                                    >
                                    <span>{{ p.visits.length }} 次</span>
                                </button>
                            </div>
                        </section>
                        <section v-if="anniversary" class="card">
                            <h3>相识纪念日</h3>
                            <p>{{ anniversary }}</p>
                            <small>按首次记录的同游日期计算</small>
                        </section>
                    </aside>
                    <article v-if="companion" class="stack">
                        <section class="card stack">
                            <div class="row">
                                <div class="grow">
                                    <h2>{{ companion.name }}</h2>
                                    <small v-if="companion.visits.length"
                                        >首次同游记录　{{ dayKey(companion.visits[0].start) }}</small
                                    >
                                </div>
                                <button class="box" @click="editNote('pal:' + companion.id)">写回忆</button>
                            </div>
                            <div class="stats">
                                <div>
                                    一起玩过<b>{{ companion.visits.length }} 次</b>
                                </div>
                                <div>
                                    共同游玩<b>{{ duration(companion.time) }}</b>
                                </div>
                                <div>
                                    共同探索<b>{{ frequent.length }} 个世界</b>
                                </div>
                            </div>
                            <p v-if="frequent.length">
                                常去 {{ frequent[0].title }} 　最长同游 {{ duration(companion.longest) }}
                            </p>
                            <p v-if="marks['pal:' + companion.id]" class="memo">{{ marks['pal:' + companion.id] }}</p>
                        </section>
                        <section class="card stack">
                            <div class="row">
                                <h3>近十二个月共同游玩时长</h3>
                                <button
                                    v-if="companion.visits.length"
                                    class="link push"
                                    @click="replay(companion.visits.at(-1).v, companion.visits.at(-1).start)">
                                    查看聚会 →
                                </button>
                            </div>
                            <div class="plot">
                                <div v-for="b in bars" :key="b.label" :title="b.label + ' · ' + duration(b.n)">
                                    <div :style="{ height: b.height + '%' }" />
                                    <small>{{ b.label }}</small>
                                </div>
                            </div>
                        </section>
                        <div class="row">
                            <h3>共同照片 · {{ joint.length }}</h3>
                            <button v-if="joint.length" class="link push" @click="openAlbum('', companion.id)">
                                筛选合影 →</button
                            ><button v-else class="link push" @click="openAlbum()">去标注合影 →</button>
                        </div>
                        <div class="photos">
                            <button v-for="p in joint.slice(0, 6)" :key="p.id" @click="showPhoto(p)">
                                <img :src="p.url" :alt="p.title" />
                            </button>
                        </div>
                        <section class="card">
                            <h3>相识时间线</h3>
                            <div class="scroll">
                                <div v-for="(e, i) in history" :key="i" class="line row">
                                    <small>{{ dayKey(e.t) }}</small
                                    ><button v-if="e.v" class="link" @click="replay(e.v, e.t)">{{ e.text }}</button
                                    ><span v-else>{{ e.text }}</span>
                                </div>
                            </div>
                        </section>
                    </article>
                    <section v-else class="card center">没有找到对应的好友记录</section>
                </div>
                <div v-else-if="tab === 2" class="split">
                    <aside class="stack">
                        <section class="card stack">
                            <div class="row wrap">
                                <h2>聚会回放</h2>
                                <select
                                    class="push"
                                    aria-label="回放日期"
                                    :value="selected"
                                    @change="selectDay($event.target.value)">
                                    <option v-for="d in dates" :key="d">{{ d }}</option>
                                </select>
                            </div>
                            <div v-if="day?.visits.length">
                                <b>{{ clock(day.visits[0].start) }} — {{ clock(day.visits.at(-1).end) }}</b
                                ><small>来自世界记录、进出日志和截图</small>
                            </div>
                            <div class="stats">
                                <div>
                                    世界<b>{{ activeWorlds.length }} 个</b>
                                </div>
                                <div>
                                    好友<b>{{ day?.ids.size || 0 }} 人</b>
                                </div>
                                <div>
                                    照片<b>{{ activePhotos.length }} 张</b>
                                </div>
                            </div>
                            <p v-if="marks['day:' + selected]" class="memo">{{ marks['day:' + selected] }}</p>
                        </section>
                        <h3>当天照片</h3>
                        <div class="photos">
                            <button v-for="p in activePhotos" :key="p.id" @click="showPhoto(p)">
                                <img v-if="p.storage !== '仅元数据'" loading="lazy" :src="p.url" :alt="p.title" />
                            </button>
                        </div>
                        <small
                            >仅回放有记录的事件，不包含语音或录像。未记录离开时间时，时长计算至最后一个已知事件。</small
                        >
                    </aside>
                    <article class="stack rail">
                        <section v-if="!day?.visits.length" class="card center">请选择有世界访问记录的日期。</section>
                        <section v-for="v in day?.visits" :key="v.key" class="card stop">
                            <button
                                class="row full"
                                :aria-expanded="v.key === activeVisit"
                                @click="activeVisit = activeVisit === v.key ? '' : v.key">
                                <img
                                    v-if="visitImage(v)"
                                    class="thumb"
                                    :src="visitImage(v)"
                                    alt=""
                                    @error="hideImage" /><i v-else class="ri-earth-line placeholder" />
                                <span class="grow"
                                    ><b>{{ v.title }}</b
                                    ><small
                                        >{{ clock(v.start) }} — {{ clock(v.end) }} · {{ duration(v.ms) }}</small
                                    ></span
                                ><i :class="activeVisit === v.key ? 'ri-arrow-up-s-line' : 'ri-arrow-down-s-line'" />
                            </button>
                            <template v-if="activeVisit === v.key">
                                <div class="row rule">
                                    <b>当时在场</b
                                    ><a
                                        v-if="worldUrl(v)"
                                        class="link push"
                                        :href="worldUrl(v)"
                                        rel="noreferrer"
                                        target="_blank"
                                        >查看世界 ↗</a
                                    >
                                </div>
                                <div class="row wrap">
                                    <button
                                        v-for="id in v.players.keys()"
                                        :key="id"
                                        class="chip"
                                        :disabled="!directory.has(id)"
                                        @click="showFriend(id)">
                                        {{ personName(id) }}
                                    </button>
                                </div>
                                <div class="line row">
                                    <time>{{ clock(v.start) }}</time
                                    >{{ v.continued ? '延续前一天的游玩' : '进入世界' }}
                                </div>
                                <template v-for="(e, i) in v.events" :key="i">
                                    <button
                                        v-if="e.photo && !meta(e.photo).private && e.photo.storage !== '仅元数据'"
                                        class="line row link"
                                        @click="showPhoto(e.photo)">
                                        <time>{{ clock(e.t) }}</time
                                        ><i class="ri-camera-line" /> 查看照片
                                    </button>
                                    <div v-else-if="!e.photo" class="line row">
                                        <time>{{ clock(e.t) }}</time
                                        >{{ e.name }} {{ e.join ? '加入' : '离开' }}
                                    </div>
                                </template>
                                <div v-if="v.known" class="line row">
                                    <time>{{ clock(v.end) }}</time
                                    >离开世界
                                </div>
                                <div class="row rule">
                                    <p class="memo grow">{{ marks['visit:' + v.key] || '暂未添加私人回忆' }}</p>
                                    <button class="link" @click="editNote('visit:' + v.key)">写回忆</button>
                                </div>
                            </template>
                        </section>
                    </article>
                </div>

                <section v-else-if="tab === 3" class="stack">
                    <div class="row wrap">
                        <button
                            v-for="(label, i) in ['全部照片', '我的收藏', '私密相册']"
                            :key="label"
                            class="filter"
                            :class="{ selected: albumMode === i }"
                            @click="
                                albumMode = i;
                                peopleFilter = [];
                                query = '';
                            ">
                            {{ label }}
                        </button>
                        <input v-model="query" class="push" type="search" placeholder="搜索世界、好友或标签" />
                        <input v-model="albumDate" aria-label="拍摄日期" type="date" />
                    </div>
                    <div class="row wrap">
                        <b>同框人物</b>
                        <label
                            v-for="id in taggedPeople"
                            :key="id"
                            class="chip"
                            :class="{ selected: peopleFilter.includes(id) }">
                            <input v-model="peopleFilter" type="checkbox" :value="id" /> {{ personName(id) }}
                        </label>
                        <button class="link" @click="openAlbum()">重置</button>
                        <button class="box push" @click="popup('manage')"><i class="ri-stack-line" /> 整理照片</button>
                    </div>
                    <small>多选只显示同时标注这些人物的照片。同一世界的在场记录不计入合影。打开照片可编辑标注。</small>
                    <div v-if="filtered.length" class="photos album">
                        <button v-for="p in filtered.slice(0, take)" :key="p.id" @click="showPhoto(p)">
                            <img v-if="p.storage !== '仅元数据'" loading="lazy" :src="p.url" :alt="p.title" />
                            <i v-if="meta(p).favorite" class="ri-heart-fill badge" />
                            <span
                                ><b>{{ p.title }}</b
                                >{{ p.day }} · {{ clock(p.t) }} · {{ p.storage }}</span
                            >
                        </button>
                    </div>
                    <div v-else class="card center">
                        {{ data.photos.length ? '没有符合条件的照片。' : '请在 Windows 伴侣中启用截图同步。' }}
                    </div>
                    <button v-if="filtered.length > take" class="box" @click="take += 36">
                        显示更多 · 还有 {{ filtered.length - take }} 张
                    </button>
                </section>
                <section v-else-if="tab === 4" class="stack">
                    <div class="row wrap">
                        <button
                            v-for="(label, i) in periods"
                            :key="label"
                            class="filter"
                            :class="{ selected: span === i }"
                            @click="period(i)">
                            {{ label }}
                        </button>
                        <button
                            class="primary push"
                            :disabled="
                                !report ||
                                (!report.visits.length && !report.photos.length && !report.changes.length) ||
                                pending
                            "
                            @click="
                                anonymous = true;
                                popup('export');
                            ">
                            <i class="ri-download-line" /> 导出报告
                        </button>
                    </div>
                    <div v-if="span === 3" class="row wrap">
                        <input v-model="from" type="date" aria-label="开始日期" /> 至
                        <input v-model="to" type="date" aria-label="结束日期" />
                    </div>
                    <div v-if="!report" class="card center">请选择有效的起止日期。</div>
                    <div
                        v-else-if="!report.visits.length && !report.photos.length && !report.changes.length"
                        class="card center">
                        该时间段暂无记录，请切换日期或加载更早记录。
                    </div>
                    <template v-else>
                        <div class="hero recap">
                            <img
                                v-if="reportPhotos.length"
                                :key="reportPhotos[0].id"
                                :src="reportPhotos[0].url"
                                alt=""
                                @error="hideImage" />
                            <span>{{ from }} — {{ to }}</span
                            ><strong>{{ reportTitle }}</strong
                            ><span
                                >走过 {{ report.worlds.length }} 个世界　·　留下 {{ report.photos.length }} 张照片</span
                            >
                        </div>
                        <div class="split">
                            <aside class="card chapters">
                                <button
                                    v-for="(name, i) in chapters"
                                    :key="name"
                                    class="row person"
                                    :class="{ selected: i === chapter }"
                                    @click="chapter = i">
                                    <small>0{{ i + 1 }}</small
                                    >{{ name }}<span class="push">›</span>
                                </button>
                            </aside>
                            <article class="card stack">
                                <h3>{{ chapters[chapter] }}</h3>
                                <template v-if="chapter === 0">
                                    <div class="stats">
                                        <div>
                                            游玩时长<b>{{ duration(report.ms) }}</b>
                                        </div>
                                        <div>
                                            活跃天数<b>{{ report.days.length }} 天</b>
                                        </div>
                                        <div>
                                            探索世界<b>{{ report.worlds.length }} 个</b>
                                        </div>
                                    </div>
                                    <b>游玩日历</b>
                                    <div class="heat">
                                        <button
                                            v-for="d in heat"
                                            :key="d.d"
                                            :aria-label="d.d"
                                            :title="d.d + ' · ' + duration(d.ms)"
                                            @click="
                                                selectDay(d.d);
                                                go(0);
                                            ">
                                            <span :style="{ opacity: d.opacity }" />
                                        </button>
                                    </div>
                                    <small>颜色越深，游玩时间越长 · {{ heat[0]?.d }} 至 {{ heat.at(-1)?.d }}</small>
                                </template>
                                <div v-else-if="chapter === 1" class="scroll">
                                    <button
                                        v-for="p in report.friends"
                                        :key="p.id"
                                        class="row line"
                                        @click="showFriend(p.id)">
                                        <b class="grow">{{ p.name }}</b
                                        >{{ p.count }} 次 · {{ duration(p.ms) }}
                                    </button>
                                    <small v-if="!report.friends.length">暂无共同游玩记录</small>
                                </div>
                                <div v-else-if="chapter === 2" class="scroll">
                                    <button
                                        v-for="w in report.worlds"
                                        :key="w.v.key"
                                        class="row line"
                                        @click="replay(w.v, Math.max(w.v.start, midnight(from)))">
                                        <b class="grow">{{ w.title }}</b
                                        >{{ w.count }} 次
                                    </button>
                                    <small v-if="!report.worlds.length">暂无世界记录</small>
                                </div>
                                <template v-else-if="chapter === 3">
                                    <p>新增好友 {{ report.added }} 位 · 解除好友 {{ report.removed }} 位</p>
                                    <div class="scroll">
                                        <div v-for="(e, i) in report.changes" :key="i" class="line row">
                                            <small>{{ dayKey(e.t) }}</small
                                            >{{ e.name }} · {{ changeText(e) }}
                                        </div>
                                    </div>
                                </template>
                                <template v-else-if="chapter === 4"
                                    ><p>最常进入世界的时段　{{ report.peak }}</p>
                                    <p>最长单次停留　{{ duration(report.longest) }}</p></template
                                >
                                <template v-else-if="chapter === 5"
                                    ><div class="photos">
                                        <button
                                            v-for="p in reportPhotos.slice(0, 24)"
                                            :key="p.id"
                                            @click="showPhoto(p)">
                                            <img
                                                v-if="p.storage !== '仅元数据'"
                                                loading="lazy"
                                                :src="p.url"
                                                :alt="p.title" />
                                        </button>
                                    </div>
                                    <small>{{ reportPhotos.length }} 张非私密照片</small></template
                                >
                                <template v-else
                                    ><h2>{{ report.title }}</h2>
                                    <p>
                                        访问 {{ report.worlds.length }} 个世界，与
                                        {{ report.friends.length }} 位好友同行。
                                    </p></template
                                >
                                <div class="row rule">
                                    <small>仅依据已加载记录</small
                                    ><button class="link push" @click="chapter = (chapter + 1) % 7">
                                        {{ chapter === 6 ? '回到开头' : '下一章' }} →
                                    </button>
                                </div>
                            </article>
                        </div>
                    </template>
                </section>
            </template>
        </template>
        <dialog
            ref="modal"
            :class="{ light: dialog === 'photo' }"
            @cancel="dialog = ''"
            @keydown.left="dialog === 'photo' && flip(-1)"
            @keydown.right="dialog === 'photo' && flip(1)">
            <div class="row">
                <h2>
                    {{
                        {
                            note: '写下回忆',
                            photo: '照片详情',
                            mark: '编辑照片标注',
                            manage: '整理照片',
                            export: '导出时光报告'
                        }[dialog]
                    }}
                </h2>
                <button aria-label="关闭" class="box push" @click="close()">×</button>
            </div>
            <div v-if="dialog === 'note'" class="stack">
                <textarea v-model="note" maxlength="2000" rows="6" placeholder="记下这段时光…" />
                <small>私人回忆不会包含在报告中。清空后保存可移除。</small>
                <button class="primary" :disabled="saving" @click="save(noteKey, note.trim(), close)">保存回忆</button>
            </div>
            <div v-if="dialog === 'photo' && shot" class="stack">
                <div class="stage">
                    <img v-if="shot.storage !== '仅元数据'" :key="shot.id" :src="shot.url" :alt="shot.title" />
                    <p v-else class="p-8 text-center">仅保存了照片信息，请配置 R2 或 B2 并从伴侣重新同步原文件。</p>
                    <button v-if="slides.length > 1" class="prev" aria-label="上一张" @click="flip(-1)">‹</button>
                    <button v-if="slides.length > 1" class="next" aria-label="下一张" @click="flip(1)">›</button>
                </div>
                <div class="row wrap">
                    <div class="grow">
                        <small>{{ shot.day }}　{{ clock(shot.t) }} · {{ shot.storage }}</small>
                        <a v-if="worldUrl(shot)" class="link" :href="worldUrl(shot)" rel="noreferrer" target="_blank"
                            >{{ shot.title }} ↗</a
                        ><b v-else>{{ shot.title }}</b>
                    </div>
                    <button class="box" :disabled="saving" @click="favorite(shot)">
                        {{ meta(shot).favorite ? '取消收藏' : '收藏' }}
                    </button>
                    <button class="box" :disabled="saving || shot.storage === '仅元数据'" @click="download([shot])">
                        下载已同步照片
                    </button>
                </div>
                <div class="row wrap">
                    <b>照片标注</b
                    ><button v-for="id in tagged(shot)" :key="id" class="chip" @click="showFriend(id)">
                        {{ personName(id) }}</button
                    >{{ meta(shot).labels }}<button class="link" @click="mark">编辑</button>
                </div>
                <small
                    >当时在场 ·
                    {{
                        shot.players.map((p) => p.name || personName(p.id)).join('、') || '未记录'
                    }}。在场不代表出现在照片里。</small
                >
                <button v-if="shot.visit" class="primary" @click="replay(shot.visit, shot.t)">查看这次聚会</button>
            </div>
            <div v-if="dialog === 'mark' && shot" class="stack">
                <p>仅勾选确认出现在画面中的人物。已选择 {{ tagIds.length }} 人。</p>
                <input v-model="tagQuery" type="search" placeholder="搜索在场玩家或好友" />
                <div class="scroll wrap row">
                    <label v-for="id in candidates" :key="id" class="chip"
                        ><input v-model="tagIds" type="checkbox" :value="id" /> {{ personName(id) }}</label
                    >
                </div>
                <label>标签　<input v-model="labels" maxlength="120" placeholder="旅行、聚会…" /></label>
                <label><input v-model="hidden" type="checkbox" /> 设为私密，仅在私密相册显示</label>
                <button class="primary" :disabled="saving" @click="saveTags">保存标注</button>
            </div>
            <div v-if="dialog === 'manage'" class="stack">
                <p>已索引 {{ data.photos.length }} 张 · 已同步文件 {{ storageSize }} MB · {{ storageSummary }}</p>
                <p>已标注人物 {{ data.photos.filter((p) => tagged(p).length).length }} 张 · 按照片编号去重</p>
                <small>批量下载当前筛选结果。浏览器可能询问是否允许下载多个文件。</small>
                <button
                    class="box"
                    :disabled="pending || saving"
                    @click="
                        close();
                        load(false, true);
                    ">
                    重新建立索引
                </button>
                <button class="primary" :disabled="!downloadable.length || saving" @click="download(downloadable)">
                    批量下载 {{ downloadable.length }} 张 {{ progress }}
                </button>
            </div>
            <div v-if="dialog === 'export' && report" class="stack">
                <div class="hero">
                    <span>{{ from }} — {{ to }}</span
                    ><strong>走过 {{ report.worlds.length }} 个世界</strong
                    ><span>{{
                        anonymous ? '已隐藏身份、世界名称与照片' : '包含真实昵称、世界名称和最多六张公开照片'
                    }}</span>
                </div>
                <div class="row wrap">
                    <button
                        v-for="(f, i) in formats"
                        :key="f"
                        class="filter"
                        :class="{ selected: format === i }"
                        @click="format = i">
                        {{ f }}
                    </button>
                </div>
                <label><input v-model="anonymous" type="checkbox" /> 隐藏好友昵称、世界名称和照片</label>
                <small
                    >始终排除私密照片和私人笔记。{{ format === 1 ? '在打印窗口选择“另存为 PDF”。' : ''
                    }}{{ more || raw.incomplete ? '仅含已加载的记录。' : '' }}</small
                >
                <button class="primary" :disabled="saving" @click="share">
                    {{ saving ? '正在生成…' : '导出' + formats[format] }}
                </button>
            </div>
            <p v-if="feedback" role="status">{{ feedback }}</p>
        </dialog>
        <div v-if="feedback && !dialog" class="toast" role="status">{{ feedback }}</div>
    </main>
</template>

<script setup>
    import { computed, ref, shallowRef, watch, onBeforeUnmount, nextTick } from 'vue';
    import { useRouter } from 'vue-router';
    import { useUserStore, useFriendStore } from '../../stores';
    import { cloudFetch } from '../../ipc-web/apiClient';
    import {
        bootstrapCache,
        onBootstrapBackgroundRefreshed,
        persistBootstrapSwrSnapshot
    } from '../../ipc-web/bootstrapCache';
    import { cloudState } from '../../ipc-web/cloudState';
    import {
        dayKey,
        shift,
        midnight,
        clock,
        duration,
        newHistory,
        albumMarks,
        readHistory,
        makeTimeline,
        summarize,
        monthlyTime,
        topWorlds
    } from './timeGallery';
    import { downloadPhoto, exportRecap } from './timeGalleryExport';

    const router = useRouter(),
        users = useUserStore(),
        friends = useFriendStore();
    const tabs = ['回忆日历', '好友回忆', '聚会回放', '智能相册', '时光报告'];
    const icons = ['calendar-2', 'user-heart', 'movie-2', 'image-2', 'book-open'];
    const tab = ref(0),
        page = ref(),
        modal = ref(),
        dialog = ref(''),
        error = ref(''),
        pending = ref(false),
        saving = ref(false),
        feedback = ref('');
    const today = dayKey(Date.now()),
        selected = ref(today),
        month = ref(today.slice(0, 7));
    const raw = shallowRef(newHistory()),
        marks = ref({}),
        ready = ref(false);
    const owner = computed(() => (cloudState.authenticated && users.currentUser?.id) || '');
    const prefix = computed(() => 'timeGallery:' + owner.value + ':');
    let controller, noticeTimer;
    function notify(text) {
        feedback.value = text;
        clearTimeout(noticeTimer);
        noticeTimer = setTimeout(() => (feedback.value = ''), 3600);
    }
    const more = computed(() => Object.values(raw.value.more).some(Boolean));
    const directory = computed(() => {
        const list = new Map();
        for (const id of users.currentUser?.friends || []) list.set(id, '');
        for (const [id, p] of friends.friends) list.set(id, p.ref?.displayName || p.name || '');
        return list;
    });
    const restricted = shallowRef(new Set());
    const data = computed(() =>
        makeTimeline(
            { ...raw.value, photos: raw.value.photos.filter((p) => !restricted.value.has(p.id)) },
            owner.value,
            directory.value
        )
    );
    // Screenshots are shared by the installation. Exclude private files belonging to other profiles.
    function acceptStorage(storage) {
        const { hiddenIds, values } = albumMarks(storage, prefix.value);
        restricted.value = hiddenIds;
        marks.value = values;
    }
    async function readMarks(signal) {
        const fresh = await cloudFetch('/api/bootstrap?part=storage', { signal, cache: 'no-store' });
        if (signal.aborted) throw new Error('已切换账号');
        acceptStorage(fresh?.storage);
    }
    const stopRefresh = onBootstrapBackgroundRefreshed(() => {
        if (owner.value && !saving.value) {
            acceptStorage(bootstrapCache.storage);
            if ((dialog.value === 'mark' || dialog.value === 'photo') && !shot.value) close();
        }
    });
    const day = computed(() => data.value.days.get(selected.value));
    const activePhotos = computed(
        () => day.value?.photos.filter((p) => !meta(p).private && p.storage !== '仅元数据') || []
    );
    const cover = computed(() => activePhotos.value[0]);
    const activeWorlds = computed(() => topWorlds(day.value?.visits || []));
    const dates = computed(() => data.value.dates);
    const activeVisit = ref('');
    const friendId = ref(''),
        friendQuery = ref(''),
        query = ref(''),
        albumDate = ref(''),
        albumMode = ref(0),
        peopleFilter = ref([]),
        take = ref(36);
    const focused = ref(''),
        note = ref(''),
        noteKey = ref(''),
        labels = ref(''),
        tagIds = ref([]),
        hidden = ref(false),
        tagQuery = ref('');
    const span = ref(2),
        from = ref(today.slice(0, 4) + '-01-01'),
        to = ref(today),
        chapter = ref(0),
        anonymous = ref(true),
        format = ref(0);
    const periods = ['本周', '本月', '今年', '自定义'],
        chapters = ['游玩足迹', '同行好友', '常去世界', '社交变化', '上线习惯', '时光影集', '年度称号'];
    const formats = ['长图', 'PDF', '交互网页'];
    async function load(append = false, all = false) {
        if (!owner.value || pending.value || saving.value) return;
        pending.value = true;
        error.value = '';
        const token = controller;
        try {
            await readMarks(token.signal);
            do {
                const result = await readHistory(append ? raw.value : newHistory(), cloudFetch, token.signal);
                if (token !== controller || token.signal.aborted) return;
                raw.value = result;
                append = true;
                if (!ready.value) {
                    ready.value = true;
                    selectDay(dates.value[0] || today);
                }
            } while (all && more.value);
        } catch (e) {
            if (token === controller && !token.signal.aborted)
                error.value =
                    '读取时光记录失败' + (e.status ? '（HTTP ' + e.status + '）' : '') + '，请检查登录和同步状态。';
        } finally {
            if (token === controller) pending.value = false;
        }
    }
    function selectDay(value) {
        selected.value = value;
        month.value = value.slice(0, 7);
        activeVisit.value = day.value?.visits[0]?.key || '';
    }
    function go(i) {
        tab.value = i;
        page.value?.scrollTo?.(0, 0);
    }
    function replay(v, at = v?.start) {
        close();
        if (v) {
            selectDay(dayKey(at));
            activeVisit.value = v.key;
        }
        go(2);
    }
    function showFriend(id) {
        if (!directory.value.has(id)) return;
        close();
        friendQuery.value = '';
        friendId.value = id;
        go(1);
    }
    function openAlbum(d = '', id = '') {
        query.value = '';
        albumDate.value = d;
        albumMode.value = 0;
        peopleFilter.value = id ? [id] : [];
        go(3);
    }
    function close() {
        modal.value?.close();
        dialog.value = '';
    }
    async function popup(type) {
        dialog.value = type;
        await nextTick();
        if (dialog.value && !modal.value?.open) modal.value?.showModal();
    }
    function meta(photo) {
        return marks.value['photo:' + photo.id] || {};
    }
    function tagged(photo) {
        const tags = meta(photo).people;
        return Array.isArray(tags) ? tags : [];
    }
    function personName(id) {
        return data.value.people.get(id)?.name || directory.value.get(id) || id;
    }
    function profile(id) {
        return (
            friends.friends.get(id)?.ref?.profilePicOverride ||
            friends.friends.get(id)?.ref?.currentAvatarThumbnailImageUrl
        );
    }
    function visitImage(v) {
        return v.photos.find((p) => !meta(p).private && p.storage !== '仅元数据')?.url;
    }
    function hideImage(event) {
        event.target.hidden = true;
    }
    function visitFriends(v) {
        return [...v.players.keys()].filter((id) => directory.value.has(id));
    }
    function worldUrl(v) {
        return /^wrld_[\w-]+$/.test(v?.world) ? 'https://vrchat.com/home/world/' + v.world : '';
    }
    function changeText(change) {
        return change.previous
            ? change.previous + ' → ' + change.name
            : { Friend: '成为好友', Unfriend: '解除好友', DisplayName: '昵称变更', TrustLevel: '信任等级变更' }[
                  change.type
              ] || change.type;
    }
    // A photo patch replaces the whole value, including privacy changes from other clients.
    let editBaseline;
    function photoBaseline(key) {
        return JSON.stringify(marks.value[key] ?? null);
    }
    async function save(key, value, done, baseline = photoBaseline(key)) {
        if (!owner.value || saving.value || !bootstrapCache.loaded) return notify('账号尚未就绪，请稍后重试');
        const token = controller,
            k = prefix.value + key,
            text = value ? JSON.stringify(value) : null;
        saving.value = true;
        try {
            if (key.startsWith('photo:')) {
                await readMarks(token.signal);
                if (token !== controller || token.signal.aborted) return;
                if (restricted.value.has(key.slice(6)) || photoBaseline(key) !== baseline) {
                    close();
                    notify('照片标注已在其他设备更改，请重新确认。');
                    return;
                }
            }
            await cloudFetch('/api/config/bundle', {
                method: 'PUT',
                json: { bundleKey: 'vrcx_storage', patch: { [k]: text } },
                signal: token.signal
            });
            if (token !== controller || token.signal.aborted) return;
            if (text) {
                bootstrapCache.storage[k] = text;
                marks.value[key] = value;
            } else {
                delete bootstrapCache.storage[k];
                delete marks.value[key];
            }
            void persistBootstrapSwrSnapshot();
            done?.();
            notify('已保存');
        } catch {
            if (token === controller) notify('保存失败，请重试');
        } finally {
            if (token === controller) saving.value = false;
        }
    }
    function editNote(key) {
        noteKey.value = key;
        note.value = marks.value[key] || '';
        popup('note');
    }
    const calendar = computed(() => {
        const start = month.value + '-01',
            first = shift(start, -((new Date(midnight(start)).getDay() + 6) % 7));
        const cells = Array.from({ length: 42 }, (_, i) => shift(first, i));
        while (cells.at(-7).slice(0, 7) > month.value) cells.splice(-7);
        return cells;
    });
    function move(n) {
        const d = new Date(midnight(month.value + '-01'));
        d.setMonth(d.getMonth() + n);
        const m = dayKey(d).slice(0, 7);
        selectDay(dates.value.find((k) => k.startsWith(m)) || m + '-01');
    }
    function lastDay(m) {
        return dayKey(new Date(+m.slice(0, 4), +m.slice(5), 0));
    }
    const monthly = computed(() => summarize(data.value, month.value + '-01', lastDay(month.value)));
    const companions = computed(() => {
        const known = new Set([
            ...data.value.photos.filter((p) => !meta(p).private).flatMap(tagged),
            ...data.value.companions.map((p) => p.id)
        ]);
        return Array.from(known, (id) => data.value.people.get(id))
            .filter((p) => p && directory.value.has(p.id) && matches(p, friendQuery.value))
            .sort((a, b) => b.time - a.time || b.visits.length - a.visits.length);
    });
    const companion = computed(() => companions.value.find((p) => p.id === friendId.value) || companions.value[0]);
    function matches(p, q) {
        return !q.trim() || [p.id, ...p.names].some((n) => n.toLowerCase().includes(q.trim().toLowerCase()));
    }
    const frequent = computed(() => topWorlds((companion.value?.visits || []).map((e) => e.v)));
    const joint = computed(() =>
        data.value.photos.filter(
            (p) => !meta(p).private && p.storage !== '仅元数据' && tagged(p).includes(companion.value?.id)
        )
    );
    const history = computed(() => {
        const p = companion.value;
        if (!p) return [];
        return [
            ...p.changes.map((c) => ({ t: c.t, text: changeText(c) })),
            ...p.visits.map(({ v, ms, start }) => ({ t: start, text: v.title + ' · ' + duration(ms), v }))
        ].sort((a, b) => b.t - a.t);
    });
    const anniversary = computed(() => {
        const p = companion.value,
            first = p?.visits[0]?.start;
        if (!first) return '';
        const md = dayKey(first).slice(5);
        const next = Number(today.slice(0, 4)) + (today.slice(5) > md ? 1 : 0) + '-' + md;
        const days = Math.round((midnight(today) - midnight(dayKey(first))) / 86400000);
        if (days === 0) return '今天第一次同游，明年今日是相识纪念日';
        return '同游已有 ' + days + ' 天 · ' + (next === today ? '今天是纪念日' : dayKey(midnight(next)) + ' 再次纪念');
    });
    const bars = computed(() => {
        const result = monthlyTime(companion.value?.visits || []);
        return result.map((n, i) => ({
            n,
            label: ((new Date().getMonth() + i + 1) % 12) + 1 + '月',
            height: n ? Math.max(4, (n / Math.max(...result)) * 100) : 1
        }));
    });
    function visible(p) {
        const m = meta(p);
        return albumMode.value === 2 ? Boolean(m.private) : !m.private && (albumMode.value !== 1 || m.favorite);
    }
    const taggedPeople = computed(() => [...new Set(data.value.photos.filter(visible).flatMap(tagged))]);
    watch(taggedPeople, (ids) => {
        if (peopleFilter.value.some((id) => !ids.includes(id)))
            peopleFilter.value = peopleFilter.value.filter((id) => ids.includes(id));
    });
    const filtered = computed(() =>
        data.value.photos.filter((p) => {
            const m = meta(p),
                ids = tagged(p);
            if (!visible(p)) return false;
            if (albumDate.value && albumDate.value !== p.day) return false;
            return (
                peopleFilter.value.every((id) => ids.includes(id)) &&
                [p.title, p.world, m.labels, ...ids.map(personName)]
                    .join(' ')
                    .toLowerCase()
                    .includes(query.value.trim().toLowerCase())
            );
        })
    );
    watch([albumMode, query, albumDate, peopleFilter], () => (take.value = 36), { deep: true });
    const downloadable = computed(() => filtered.value.filter((p) => p.storage !== '仅元数据'));
    const slides = computed(() =>
        tab.value === 1
            ? joint.value
            : tab.value === 3
              ? filtered.value
              : tab.value === 4
                ? reportPhotos.value
                : activePhotos.value
    );
    const shot = computed(() => slides.value.find((p) => p.id === focused.value));
    function showPhoto(p) {
        focused.value = p.id;
        popup('photo');
    }
    function flip(n) {
        const list = slides.value;
        if (list.length) focused.value = list[(list.indexOf(shot.value) + n + list.length) % list.length].id;
    }
    function favorite(p) {
        save('photo:' + p.id, { ...meta(p), favorite: !meta(p).favorite }, () => {
            if (!shot.value) close();
        });
    }
    function mark() {
        const p = shot.value;
        editBaseline = photoBaseline('photo:' + p.id);
        tagIds.value = tagged(p).slice();
        tagQuery.value = '';
        hidden.value = Boolean(meta(p).private);
        labels.value = meta(p).labels || '';
        popup('mark');
    }
    const storageSummary = computed(() => {
        const counts = new Map();
        for (const { storage } of data.value.photos) counts.set(storage, (counts.get(storage) || 0) + 1);
        return [...counts].map(([provider, count]) => provider + ' ' + count + ' 张').join(' · ') || '暂未同步';
    });
    const storageSize = computed(() => (data.value.photos.reduce((n, p) => n + p.bytes, 0) / 1048576).toFixed(2));
    const candidates = computed(() => {
        const ids = new Set([
            ...tagIds.value,
            ...(shot.value?.players || []).map((p) => p.id),
            ...(shot.value?.visit?.players.keys() || []),
            ...directory.value.keys()
        ]);
        return [...ids]
            .filter(
                (id) =>
                    id &&
                    id !== owner.value &&
                    personName(id).toLowerCase().includes(tagQuery.value.trim().toLowerCase())
            )
            .slice(0, 100);
    });
    function saveTags() {
        const p = shot.value;
        save(
            'photo:' + p.id,
            { ...meta(p), people: tagIds.value.slice(), private: hidden.value, labels: labels.value.trim() },
            () => (shot.value ? popup('photo') : close()),
            editBaseline
        );
    }
    function period(index) {
        span.value = index;
        chapter.value = 0;
        if (index === 3) return;
        to.value = today;
        from.value = [
            shift(today, -((new Date().getDay() + 6) % 7)),
            today.slice(0, 7) + '-01',
            today.slice(0, 4) + '-01-01'
        ][index];
    }
    function monthReport() {
        period(3);
        from.value = month.value + '-01';
        to.value = lastDay(month.value);
        go(4);
    }
    const report = computed(() =>
        from.value && to.value && from.value <= to.value ? summarize(data.value, from.value, to.value) : null
    );
    const reportPhotos = computed(
        () => report.value?.photos.filter((p) => !meta(p).private && p.storage !== '仅元数据') || []
    );
    const reportTitle = computed(() => (span.value === 2 ? today.slice(0, 4) + ' 年度回忆报告' : '时光报告'));
    const heat = computed(() => {
        if (!report.value) return [];
        const start = from.value;
        const result = [];
        for (let d = start; d <= to.value && result.length < 366; d = shift(d, 1)) {
            const ms = data.value.days.get(d)?.ms || 0;
            result.push({ d, ms, opacity: ms ? Math.min(1, 0.28 + ms / 14400000) : 0 });
        }
        return result;
    });
    const progress = ref('');
    async function run(task) {
        const token = controller;
        if (saving.value) return;
        saving.value = true;
        try {
            await task(token.signal);
            if (token === controller) close();
        } catch {
            if (token === controller) notify('操作失败，请检查照片同步和浏览器下载权限');
        } finally {
            if (token === controller) {
                saving.value = false;
                progress.value = '';
            }
        }
    }
    function download(list) {
        const privateMode = tab.value === 3 && albumMode.value === 2;
        run(async (signal) => {
            await readMarks(signal);
            const batch = list.filter((p) => !restricted.value.has(p.id) && Boolean(meta(p).private) === privateMode);
            if (!batch.length) throw new Error('已更改可见范围');
            for (const [i, p] of batch.entries()) {
                progress.value = i + 1 + ' / ' + batch.length;
                await downloadPhoto(p, signal);
            }
        });
    }
    function share() {
        const r = report.value,
            hide = anonymous.value;
        if (!r) return;
        const sections = [
            ['游玩足迹', [duration(r.ms), '活跃 ' + r.days.length + ' 天', '探索 ' + r.worlds.length + ' 个世界']],
            [
                '同行好友',
                hide
                    ? [r.friends.length + ' 位好友']
                    : r.friends.slice(0, 12).map((p) => p.name + ' · ' + p.count + ' 次 · ' + duration(p.ms))
            ],
            [
                '常去世界',
                hide ? ['世界名称已隐藏'] : r.worlds.slice(0, 10).map((v) => v.title + ' · ' + v.count + ' 次')
            ],
            ['社交变化', ['新增 ' + r.added + ' 位好友', '解除好友 ' + r.removed + ' 位']],
            ['游玩习惯', ['常进入世界的时段 ' + r.peak, '最长停留 ' + duration(r.longest)]],
            ['时光影集', [reportPhotos.value.length + ' 张非私密照片']],
            ['本期称号', [r.title]]
        ];
        run(async (signal) => {
            await readMarks(signal);
            sections[5][1] = [reportPhotos.value.length + ' 张非私密照片'];
            await exportRecap(
                {
                    title: reportTitle.value,
                    range: from.value + ' — ' + to.value,
                    sections,
                    photos: hide ? [] : reportPhotos.value.slice(0, 6)
                },
                format.value,
                signal
            );
        });
    }
    function reset() {
        controller?.abort();
        controller = new AbortController();
        close();
        saving.value = false;
        pending.value = false;
        ready.value = false;
        raw.value = newHistory();
        marks.value = {};
        tab.value = 0;
        selectDay(today);
        friendId.value = '';
        friendQuery.value = '';
        query.value = '';
        peopleFilter.value = [];
        albumMode.value = 0;
        albumDate.value = '';
        focused.value = '';
        editBaseline = undefined;
        note.value = '';
        tagIds.value = [];
        labels.value = '';
        tagQuery.value = '';
        feedback.value = '';
        error.value = '';
        anonymous.value = true;
        period(2);
        if (!owner.value) return;
        restricted.value = new Set();
        load();
    }
    watch(owner, reset, { immediate: true, flush: 'sync' });
    onBeforeUnmount(() => {
        stopRefresh();
        controller?.abort();
        clearTimeout(noticeTimer);
    });
</script>

<style scoped>
    .time {
        --paper: var(--background, #faf7f2);
        --ink: var(--foreground, #251e19);
        --surface: var(--card, #fffefa);
        --muted: var(--muted-foreground, #786a60);
        --edge: var(--border, #e6ddd3);
        --key: #ab462b;
        --tint: color-mix(in srgb, var(--key) 11%, var(--surface));
        --faint: color-mix(in srgb, var(--ink) 6%, var(--surface));
        color: var(--ink);
        font-size: 14px;
        line-height: 1.55;
        padding: 22px 26px 36px;
        overflow: auto;
        display: block;
        min-width: 0;
        height: 100%;
    }
    :global(.dark .time) {
        --key: #ffab87;
    }
    .time * {
        box-sizing: border-box;
        min-width: 0;
    }
    h1,
    h2,
    h3,
    p {
        margin: 0;
        overflow-wrap: anywhere;
    }
    h1 {
        font-size: 24px;
        font-weight: 700;
    }
    h2 {
        font-size: 19px;
        font-weight: 650;
    }
    h3 {
        font-size: 15px;
        font-weight: 650;
    }
    small,
    time {
        font-size: 12px;
        color: var(--muted);
        display: block;
    }
    time {
        min-width: 35px;
    }
    small,
    .grow,
    .memo,
    .line,
    .chip {
        overflow-wrap: anywhere;
    }
    .row,
    nav,
    .filter,
    .box,
    .primary {
        display: flex;
        gap: 11px;
        align-items: center;
    }
    .wrap {
        flex-wrap: wrap;
    }
    .stack {
        display: grid;
        gap: 16px;
        align-content: start;
        grid-template-columns: minmax(0, 1fr);
    }
    .grow {
        flex: 1;
    }
    .push {
        margin-left: auto;
    }
    .full,
    .person,
    .line {
        width: 100%;
        text-align: left;
    }
    button,
    a,
    label,
    select {
        cursor: pointer;
    }
    button {
        color: inherit;
        line-height: 1.5;
        border-radius: 9px;
    }
    button:disabled {
        cursor: default;
        opacity: 0.65;
    }
    input:not([type='checkbox']),
    select,
    textarea,
    .box,
    .primary {
        padding: 7px 12px;
        border: 1px solid var(--edge);
        border-radius: 9px;
        background: var(--surface);
        color: var(--ink);
        max-width: 100%;
        font-size: 13px;
    }
    input[type='checkbox'] {
        accent-color: var(--key);
        vertical-align: middle;
    }
    .primary,
    .box {
        justify-content: center;
        gap: 6px;
        min-height: 35px;
        font-weight: 550;
    }
    .primary,
    .days .active {
        color: white;
        background: #a84227;
        border-color: #a84227;
    }
    .box:enabled:hover,
    .filter:hover,
    .person:hover,
    .selected,
    .days button:not(.active):hover {
        background: var(--tint);
        color: var(--key);
    }
    .link,
    .back {
        font-size: 13px;
        font-weight: 600;
        color: var(--key);
        padding: 4px 0;
    }
    .link:hover,
    .back:hover {
        text-decoration: underline;
    }
    .back {
        color: var(--muted);
    }
    header {
        margin-bottom: 14px;
    }
    nav {
        gap: 30px;
        border-bottom: 1px solid var(--edge);
        margin-bottom: 19px;
    }
    nav button {
        display: flex;
        align-items: center;
        gap: 6px;
        padding: 8px 3px 12px;
        color: var(--muted);
        font-weight: 600;
        border-radius: 0;
        border-bottom: 3px solid transparent;
    }
    nav i {
        font-size: 18px;
    }
    nav .on {
        color: var(--key);
        border-color: currentColor;
    }
    .card,
    dialog {
        background: var(--surface);
        color: var(--ink);
        border: 1px solid var(--edge);
        box-shadow: 0 3px 12px #22140008;
        border-radius: 16px;
        padding: 19px 21px;
    }
    .split {
        display: grid;
        grid-template-columns: minmax(306px, 34fr) minmax(0, 66fr);
        gap: 18px;
        align-items: start;
    }
    .days {
        display: grid;
        gap: 3px;
        grid-template-columns: repeat(7, minmax(0, 1fr));
        margin-top: 12px;
        text-align: center;
    }
    .days small {
        padding: 4px 0;
    }
    .days button {
        height: 42px;
        position: relative;
        padding-bottom: 3px;
    }
    .days .marked:after {
        position: absolute;
        content: '';
        height: 4px;
        width: 4px;
        border-radius: 50%;
        background: currentColor;
        bottom: 4px;
        left: calc(50% - 2px);
    }
    .off {
        opacity: 0.4;
    }
    .rule {
        margin-top: 12px;
        border-top: 1px solid var(--edge);
        padding-top: 13px;
    }
    .stats {
        display: grid;
        grid-template-columns: repeat(3, minmax(0, 1fr));
        gap: 10px;
        font-size: 12px;
        color: var(--muted);
    }
    .stats > div + div {
        border-left: 1px solid var(--edge);
        padding-left: 12px;
    }
    .stats b {
        display: block;
        font-size: clamp(16px, 1.7vw, 22px);
        font-family: Georgia, serif;
        color: var(--ink);
    }
    .pile {
        display: flex;
        align-items: center;
        padding-left: 6px;
    }
    .face {
        width: 34px;
        height: 34px;
        background: var(--tint);
        color: var(--ink);
        display: inline-grid;
        place-items: center;
        border-radius: 50%;
        font-weight: 600;
        object-fit: cover;
    }
    .pile .face {
        width: 29px;
        height: 29px;
        margin-left: -6px;
        border: 2px solid var(--surface);
        font-size: 12px;
    }
    .face:nth-child(even) {
        background: color-mix(in srgb, #508ead 26%, var(--surface));
    }
    .hero {
        isolation: isolate;
        position: relative;
        background:
            radial-gradient(circle at 84% 24%, #ffdfa2 0 5%, transparent 5.3%),
            linear-gradient(157deg, #61506d, #cb7470 65%, #543c58 65%, #271f3f);
        padding: 20px 24px;
        border-radius: 15px;
        min-height: 203px;
        display: flex;
        flex-direction: column;
        align-items: flex-start;
        justify-content: flex-end;
        gap: 7px;
        overflow: hidden;
        color: #fff;
        text-align: left;
        font-size: 13px;
    }
    .hero:before,
    .hero img,
    .album button:after {
        position: absolute;
        content: '';
        inset: 0;
        width: 100%;
        height: 100%;
        object-fit: cover;
        object-position: 50% 36%;
        z-index: -2;
    }
    .hero:before {
        z-index: -1;
        background: linear-gradient(90deg, #170e29d9, transparent 89%), linear-gradient(0deg, #190f2a7a, transparent);
    }
    .hero strong {
        font-size: 27px;
        overflow-wrap: anywhere;
    }
    .recap strong {
        font-size: 32px;
    }
    .badge {
        position: absolute;
        right: 14px;
        top: 14px;
        color: white;
        font-size: 12px;
        border-radius: 30px;
        background: #15111ca1;
        padding: 6px 12px;
    }
    .line {
        padding: 12px 0;
        border-bottom: 1px solid var(--edge);
        font-size: 13px;
    }
    .line:last-child {
        border: 0;
        padding-bottom: 0;
    }
    .line:hover b {
        color: var(--key);
    }
    .thumb,
    .placeholder {
        width: 78px;
        height: 50px;
        object-fit: cover;
        border-radius: 8px;
        background: var(--tint);
        display: grid;
        place-items: center;
        font-size: 20px;
        color: var(--key);
    }
    .photos {
        display: grid;
        grid-template-columns: repeat(3, minmax(0, 1fr));
        gap: 10px;
    }
    .photos button {
        position: relative;
        overflow: hidden;
        aspect-ratio: 1.62;
        background: var(--faint);
        isolation: isolate;
    }
    .photos img {
        width: 100%;
        height: 100%;
        object-fit: cover;
        transition: transform 0.23s ease;
    }
    .photos button:hover img {
        transform: scale(1.035);
    }
    .album button {
        aspect-ratio: 1.4;
    }
    .album button:after {
        background: linear-gradient(0deg, #100e18ec, transparent 54%);
        z-index: 0;
    }
    .album span {
        position: absolute;
        inset: auto 13px 11px;
        z-index: 1;
        color: white;
        font-size: 12px;
        text-align: left;
    }
    .album b {
        display: block;
        font-size: 15px;
        white-space: nowrap;
        text-overflow: ellipsis;
        overflow: hidden;
    }
    .person {
        padding: 12px;
        border-radius: 10px;
        font-size: 13px;
    }
    .scroll {
        max-height: 450px;
        overflow: auto;
    }
    .memo {
        white-space: pre-wrap;
        font-size: 13px;
    }
    .center {
        display: grid;
        place-content: center;
        text-align: center;
        justify-items: center;
        gap: 15px;
        min-height: 260px;
    }
    .plot {
        height: 100px;
        display: flex;
        gap: 8px;
        padding-bottom: 21px;
    }
    .plot > div {
        flex: 1;
        display: flex;
        flex-direction: column;
        justify-content: flex-end;
        position: relative;
    }
    .plot > div > div {
        background: var(--tint);
        border-radius: 6px 6px 0 0;
    }
    .plot > div:last-child > div {
        background: var(--key);
    }
    .plot small {
        position: absolute;
        top: 100%;
        text-align: center;
        width: 100%;
        font-size: 11px;
    }
    .rail {
        padding-left: 24px;
    }
    .stop {
        position: relative;
    }
    .stop:before {
        content: '';
        position: absolute;
        width: 14px;
        height: 14px;
        border-radius: 50%;
        left: -26px;
        top: 13px;
        background: var(--key);
        border: 2px solid var(--paper);
        outline: 1px solid var(--key);
    }
    .stop:not(:last-child):after {
        content: '';
        position: absolute;
        top: 30px;
        left: -19px;
        height: calc(100% - 3px);
        border-left: 1px dashed var(--key);
    }
    .chip,
    .filter {
        display: inline-flex;
        gap: 6px;
        align-items: center;
        border-radius: 16px;
        padding: 7px 12px;
        font-size: 13px;
    }
    .chip {
        background: var(--faint);
        border-radius: 8px;
    }
    .chip.selected {
        background: var(--tint);
    }
    .rule + .wrap {
        margin-top: 12px;
    }
    .heat {
        display: grid;
        grid-auto-flow: column;
        grid-template-rows: repeat(7, 1fr);
        gap: 3px;
        justify-content: start;
        grid-auto-columns: min(1.45%, 14px);
    }
    .heat button {
        aspect-ratio: 1;
        border-radius: 2px;
        background: var(--faint);
    }
    .heat span {
        display: block;
        height: 100%;
        background: var(--key);
        border-radius: 2px;
    }
    dialog {
        margin: auto;
        width: min(510px, 95vw);
        max-height: 90dvh;
        overflow: auto;
    }
    dialog::backdrop {
        background: #100d1b9c;
        backdrop-filter: blur(4px);
    }
    dialog > .row {
        margin-bottom: 16px;
    }
    dialog.light {
        width: min(880px, 95vw);
    }
    dialog .scroll {
        max-height: 31vh;
    }
    .stage {
        position: relative;
        background: #141218;
        color: white;
        border-radius: 12px;
        overflow: hidden;
    }
    .stage img {
        width: 100%;
        height: min(50vh, 560px);
        object-fit: contain;
    }
    .prev,
    .next {
        position: absolute;
        top: 45%;
        font-size: 24px;
        background: #16141e99;
        width: 42px;
        height: 42px;
        border-radius: 50%;
    }
    .prev {
        left: 12px;
    }
    .next {
        right: 12px;
    }
    .warning {
        margin-bottom: 14px;
        padding: 9px 14px;
        background: var(--tint);
        font-size: 13px;
        border-radius: 10px;
        flex-wrap: wrap;
    }
    .toast {
        position: fixed;
        bottom: 24px;
        left: 50%;
        transform: translateX(-50%);
        padding: 10px 18px;
        z-index: 8;
        background: var(--ink);
        color: var(--surface);
        border-radius: 12px;
    }
    @media (max-width: 1100px) {
        .split {
            grid-template-columns: minmax(270px, 34fr) minmax(0, 66fr);
        }
        .card {
            padding: 15px;
        }
        .plot {
            gap: 4px;
        }
        .time {
            padding: 15px;
        }
        .hero {
            padding: 16px;
        }
        nav {
            gap: 16px;
        }
        .stats {
            gap: 5px;
        }
        .stats > div + div {
            padding-left: 6px;
        }
    }
    @media (max-width: 850px) {
        .time {
            padding: 14px 12px 26px;
        }
        .split {
            grid-template-columns: minmax(0, 1fr);
            gap: 14px;
        }
        .stack {
            gap: 13px;
        }
        h1 {
            font-size: 21px;
        }
        nav {
            display: grid;
            grid-template-columns: repeat(5, 1fr);
            gap: 0;
            margin-bottom: 14px;
        }
        nav button {
            flex-direction: column;
            gap: 2px;
            font-size: clamp(12px, 3.35vw, 14px);
            padding: 3px 0 9px;
            white-space: nowrap;
        }
        .days button {
            height: 34px;
        }
        .days {
            margin-top: 6px;
        }
        .hero strong {
            font-size: 22px;
        }
        .hero {
            min-height: 182px;
            font-size: 12px;
        }
        .album {
            grid-template-columns: 1fr 1fr;
        }
        .album button {
            aspect-ratio: 1.12;
        }
        .row {
            gap: 7px;
        }
        .pile .face {
            width: 23px;
            height: 23px;
        }
        .thumb,
        .placeholder {
            width: 56px;
            height: 44px;
        }
        .stats b {
            font-size: clamp(12px, 3.3vw, 16px);
            text-wrap: balance;
        }
        .heat {
            gap: 1px;
        }
        .filter,
        .primary,
        .box {
            padding: 7px 9px;
            font-size: 12px;
        }
        .photos {
            gap: 7px;
        }
        .scroll {
            max-height: 285px;
        }
        .plot small {
            font-size: 10px;
        }
        .person {
            padding: 9px;
        }
        .stack .push[type='search'] {
            width: 100%;
        }
        dialog {
            padding: 14px;
        }
        .stage img {
            height: 36vh;
        }
        .rail {
            padding-left: 22px;
        }
        .calendar-summary {
            display: none;
        }
    }
    @media (prefers-reduced-motion: reduce) {
        .photos img {
            transition: none;
        }
    }
</style>
