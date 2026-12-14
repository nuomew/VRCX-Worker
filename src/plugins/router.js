import { createRouter, createWebHashHistory } from 'vue-router';

import { watchState } from '../services/watchState';

const AvatarSearch = () => import('./../views/Tools/AvatarSearch.vue');
const Blacklist = () => import('./../views/Moderation/Blacklist.vue');
const ChatTranslator = () => import('./../views/Tools/ChatTranslator.vue');
const Dashboard = () => import('./../views/Dashboard/Dashboard.vue');
const FavoritesAvatar = () => import('./../views/Favorites/FavoritesAvatar.vue');
const FavoritesFriend = () => import('./../views/Favorites/FavoritesFriend.vue');
const FavoritesWorld = () => import('./../views/Favorites/FavoritesWorld.vue');
const Feed = () => import('./../views/Feed/Feed.vue');
const FriendList = () => import('./../views/FriendList/FriendList.vue');
const FriendLog = () => import('./../views/FriendLog/FriendLog.vue');
const FriendsLocations = () => import('./../views/FriendsLocations/FriendsLocations.vue');
const Gallery = () => import('./../views/Tools/Gallery.vue');
const GameLog = () => import('./../views/GameLog/GameLog.vue');
const HotWorlds = () => import('./../views/Charts/components/HotWorlds.vue');
const InstanceActivity = () => import('./../views/Charts/components/InstanceActivity.vue');
const Login = () => import('./../views/Login/Login.vue');
const MainLayout = () => import('../views/Layout/MainLayout.vue');
const Moderation = () => import('./../views/Moderation/Moderation.vue');
const MutualFriends = () => import('./../views/Charts/components/MutualFriends.vue');
const MyAvatars = () => import('./../views/MyAvatars/MyAvatars.vue');
const Notification = () => import('./../views/Notifications/Notification.vue');
const PlayerList = () => import('./../views/PlayerList/PlayerList.vue');
const ScreenshotMetadata = () => import('./../views/Tools/ScreenshotMetadata.vue');
const Search = () => import('./../views/Search/Search.vue');
const Settings = () => import('./../views/Settings/Settings.vue');
const Tools = () => import('./../views/Tools/Tools.vue');
const VRChatStore = () => import('./../views/Tools/VRChatStore.vue');

const routes = [
    {
        path: '/login',
        name: 'login',
        component: Login,
        meta: { public: true }
    },
    {
        path: '/',
        component: MainLayout,
        meta: { requiresAuth: true },
        children: [
            { path: '', redirect: { name: 'feed' } },
            { path: 'feed', name: 'feed', component: Feed },
            {
                path: 'friends-locations',
                name: 'friends-locations',
                component: FriendsLocations
            },
            { path: 'game-log', name: 'game-log', component: GameLog },
            { path: 'player-list', name: 'player-list', component: PlayerList },
            { path: 'search', name: 'search', component: Search },
            {
                path: 'dashboard/:id',
                name: 'dashboard',
                component: Dashboard,
                props: true,
                meta: { navKey: 'dashboard' }
            },
            {
                path: 'favorites/friends',
                name: 'favorite-friends',
                component: FavoritesFriend
            },
            {
                path: 'favorites/worlds',
                name: 'favorite-worlds',
                component: FavoritesWorld
            },
            {
                path: 'favorites/avatars',
                name: 'favorite-avatars',
                component: FavoritesAvatar
            },
            {
                path: 'social/friend-log',
                name: 'friend-log',
                component: FriendLog
            },
            {
                path: 'social/moderation',
                name: 'moderation',
                component: Moderation
            },
            {
                path: 'social/blacklist',
                name: 'blacklist',
                component: Blacklist
            },
            {
                path: 'my-avatars',
                name: 'my-avatars',
                component: MyAvatars
            },
            {
                path: 'notification',
                name: 'notification',
                component: Notification
            },
            {
                path: 'social/friend-list',
                name: 'friend-list',
                component: FriendList
            },
            {
                path: 'charts',
                name: 'charts',
                redirect: { name: 'charts-instance' }
            },
            {
                path: 'charts/instance',
                name: 'charts-instance',
                component: InstanceActivity
            },
            {
                path: 'charts/mutual',
                name: 'charts-mutual',
                component: MutualFriends
            },
            {
                path: 'charts/hot-worlds',
                name: 'charts-hot-worlds',
                component: HotWorlds
            },
            { path: 'tools', name: 'tools', component: Tools },
            {
                path: 'tools/gallery',
                name: 'gallery',
                component: Gallery,
                meta: { navKeys: ['tool-gallery', 'tools'] }
            },
            {
                path: 'tools/time-gallery',
                name: 'time-gallery',
                component: () => import('../views/Tools/TimeGallery.vue'),
                meta: { navKeys: ['tool-time-gallery', 'tools'] }
            },
            {
                path: 'tools/avatar-search',
                name: 'avatar-search',
                component: AvatarSearch,
                meta: { navKeys: ['tool-avatar-search', 'tools'] }
            },
            {
                path: 'tools/chat-translator',
                name: 'chat-translator',
                component: ChatTranslator,
                meta: { navKeys: ['tool-chat-translator', 'tools'] }
            },
            {
                path: 'tools/screenshot-metadata',
                name: 'screenshot-metadata',
                component: ScreenshotMetadata,
                meta: { navKeys: ['tool-screenshot-metadata', 'tools'] }
            },
            {
                path: 'tools/vrchat-store',
                name: 'vrchat-store',
                component: VRChatStore,
                meta: { navKeys: ['tool-vrchat-store', 'tools'] }
            },
            {
                path: 'settings',
                name: 'settings',
                component: Settings,
                meta: { navKey: 'manage', hidesActiveMenuItem: true }
            }
        ]
    }
];

export const router = createRouter({
    history: createWebHashHistory(),
    // @ts-ignore
    routes
});

const CHUNK_RELOAD_GUARD_KEY = 'vrcx:chunk-reload-guard';
const CHUNK_RELOAD_COOLDOWN_MS = 15000;

/**
 * Detects stale hashed dynamic chunk load errors after a new Web deployment.
 *
 * @param {unknown} error
 * @returns {boolean}
 */
export function isChunkLoadError(error) {
    const rawMsg = error && typeof error === 'object' && 'message' in error ? error.message : error;
    const message = String(rawMsg || '');
    return (
        message.includes('Failed to fetch dynamically imported module') ||
        message.includes('Importing a module script failed') ||
        message.includes('error loading dynamically imported module') ||
        message.includes('Unable to preload CSS')
    );
}

/**
 * Reloads once with a short cooldown when a stale async chunk fails to load,
 * preventing silent dead clicks after Cloudflare Workers redeploys.
 *
 * @param {string} [targetFullPath]
 * @returns {boolean}
 */
export function recoverFromChunkLoadError(targetFullPath = '') {
    if (typeof window === 'undefined') {
        return false;
    }
    try {
        const now = Date.now();
        const raw = window.sessionStorage?.getItem(CHUNK_RELOAD_GUARD_KEY);
        if (raw) {
            const prev = JSON.parse(raw);
            if (prev && now - Number(prev.ts || 0) < CHUNK_RELOAD_COOLDOWN_MS) {
                return false;
            }
        }
        window.sessionStorage?.setItem(CHUNK_RELOAD_GUARD_KEY, JSON.stringify({ ts: now, path: targetFullPath }));
    } catch {
        // Ignore storage restrictions and still attempt reload once.
    }
    if (targetFullPath && typeof window.location?.hash === 'string') {
        const nextHash = targetFullPath.startsWith('#') ? targetFullPath : `#${targetFullPath}`;
        if (window.location.hash !== nextHash) {
            window.location.hash = nextHash;
        }
    }
    window.location.reload();
    return true;
}

let preloadErrorListenerAttached = false;
let pendingNavigationPath = '';

export function initRouter(app) {
    app.use(router);
    if (!preloadErrorListenerAttached && typeof window !== 'undefined') {
        preloadErrorListenerAttached = true;
        window.addEventListener('vite:preloadError', (event) => {
            if (recoverFromChunkLoadError(pendingNavigationPath)) {
                event.preventDefault();
            }
        });
    }
}

router.onError((error, to) => {
    pendingNavigationPath = '';
    if (isChunkLoadError(error)) {
        recoverFromChunkLoadError(to?.fullPath || '');
    }
});

router.afterEach(() => {
    pendingNavigationPath = '';
});

router.beforeEach((to) => {
    pendingNavigationPath = to?.fullPath || '';
    if (to.path === '/social') {
        pendingNavigationPath = '';
        return false;
    }

    if (to.name === 'login' && watchState.isLoggedIn) {
        return { name: 'feed' };
    }

    const requiresAuth = to.matched.some((record) => record.meta?.requiresAuth);
    if (requiresAuth && !watchState.isLoggedIn) {
        const redirect = to.fullPath;
        if (redirect && redirect !== '/feed') {
            return { name: 'login', query: { redirect } };
        }
        return { name: 'login' };
    }

    return true;
});
