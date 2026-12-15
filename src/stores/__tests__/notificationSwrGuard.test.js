import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { ref } from 'vue';

const notifMocks = vi.hoisted(() => {
    const { reactive: vueReactive } = require('vue');
    return {
        watchState: vueReactive({
            isLoggedIn: true,
            isFriendsLoaded: true
        }),
        dbVars: { userId: 'usr_owner', userPrefix: 'u_owner' },
        database: {
            supportsHistoryCursorPagination: true,
            supportsHistoryDateNavigation: true,
            getHistoryDates: vi.fn(),
            getNotifications: vi.fn(async () => []),
            getNotificationsV2: vi.fn(async () => [])
        },
        configRepository: {
            getString: vi.fn(async (_k, def = '') => def),
            getBool: vi.fn(async (_k, def = false) => Boolean(def)),
            getInt: vi.fn(async (_k, def = 0) => Number(def ?? 0)),
            setString: vi.fn(async () => {}),
            setBool: vi.fn(async () => {}),
            setInt: vi.fn(async () => {})
        }
    };
});

vi.mock('vue-sonner', () => ({ toast: { error: vi.fn(), warning: vi.fn(), info: vi.fn(), success: vi.fn() } }));
vi.mock('vue-i18n', () => ({ useI18n: () => ({ t: (k) => k, locale: ref('en') }) }));
vi.mock('../../coordinators/memoCoordinator', () => ({ getUserMemo: vi.fn() }));
vi.mock('../../api', () => ({
    friendRequest: {},
    instanceRequest: {},
    inventoryRequest: {},
    marketplaceRequest: {},
    notificationRequest: {
        getNotifications: vi.fn(async () => ({ json: [] })),
        getNotificationsV2: vi.fn(async () => ({ json: [] })),
        getHiddenFriendRequests: vi.fn(async () => ({ json: [] }))
    },
    queryRequest: {}
}));
vi.mock('../../shared/constants', async (importOriginal) => {
    const actual = await importOriginal();
    return { ...actual };
});
vi.mock('../../services/database', () => ({ database: notifMocks.database, dbVars: notifMocks.dbVars }));
vi.mock('../../services/watchState', () => ({ watchState: notifMocks.watchState }));
vi.mock('../../services/appConfig', () => ({ AppDebug: {} }));
vi.mock('../../services/config', () => ({ default: notifMocks.configRepository }));
vi.mock('../notification/overlayDispatch', () => ({ createOverlayDispatch: () => ({}) }));
vi.mock('../settings/advanced', () => ({ useAdvancedSettingsStore: () => ({}) }));
vi.mock('../favorite', () => ({ useFavoriteStore: () => ({}) }));
vi.mock('../friend', () => ({ useFriendStore: () => ({ friends: new Map() }) }));
vi.mock('../../coordinators/friendRelationshipCoordinator', () => ({ handleFriendAdd: vi.fn() }));
vi.mock('../game', () => ({ useGameStore: () => ({}) }));
vi.mock('../settings/general', () => ({ useGeneralSettingsStore: () => ({}) }));
vi.mock('../../coordinators/groupCoordinator', () => ({ showGroupDialog: vi.fn() }));
vi.mock('../../coordinators/userCoordinator', () => ({ showUserDialog: vi.fn() }));
vi.mock('../instance', () => ({ useInstanceStore: () => ({}) }));
vi.mock('../location', () => ({ useLocationStore: () => ({}) }));
vi.mock('../modal', () => ({ useModalStore: () => ({}) }));
vi.mock('../settings/notifications', () => ({
    useNotificationsSettingsStore: () => ({ notificationLayout: 'everything', notificationPosition: 'topCenter' })
}));
vi.mock('../sharedFeed', () => ({ useSharedFeedStore: () => ({ addTag: vi.fn() }) }));
vi.mock('../ui', () => ({ useUiStore: () => ({}) }));
vi.mock('../user', () => ({ useUserStore: () => ({ currentUser: { id: 'usr_owner' }, cachedUsers: new Map() }) }));
vi.mock('../settings/wristOverlay', () => ({ useWristOverlaySettingsStore: () => ({}) }));

import { cloudState } from '../../ipc-web/cloudState.js';
import { notificationRequest } from '../../api';
import { resetWebSwrCacheHandleForTest, writeCachedTablePage } from '../../ipc-web/webSwrCache.js';
import { useNotificationStore } from '../notification/index.js';

function createMemoryIndexedDbMock() {
    const store = new Map();
    const db = {
        objectStoreNames: { contains: (name) => name === 'kv' },
        createObjectStore: () => ({}),
        close: () => {},
        onversionchange: null,
        transaction: () => {
            const tx = {
                oncomplete: null,
                onerror: null,
                onabort: null,
                objectStore: () => ({
                    get: (key) => {
                        const raw = store.get(key);
                        const req = {
                            result: raw !== undefined ? structuredClone(raw) : undefined,
                            onsuccess: null,
                            onerror: null
                        };
                        queueMicrotask(() => req.onsuccess?.({ target: req }));
                        return req;
                    },
                    put: (val, key) => {
                        const req = { onsuccess: null, onerror: null };
                        store.set(key, structuredClone(val));
                        queueMicrotask(() => {
                            req.onsuccess?.({ target: req });
                            tx.oncomplete?.();
                        });
                        return req;
                    },
                    getAllKeys: () => {
                        const req = { result: Array.from(store.keys()), onsuccess: null, onerror: null };
                        queueMicrotask(() => req.onsuccess?.({ target: req }));
                        return req;
                    },
                    delete: (key) => {
                        store.delete(key);
                        queueMicrotask(() => tx.oncomplete?.());
                    }
                })
            };
            return tx;
        }
    };
    return {
        store,
        factory: {
            open: () => {
                const req = { result: db, onupgradeneeded: null, onsuccess: null, onerror: null, onblocked: null };
                queueMicrotask(() => {
                    req.onupgradeneeded?.({ target: req });
                    req.onsuccess?.({ target: req });
                });
                return req;
            }
        }
    };
}

describe('Notification SWR error preservation & date-navigation isolation', () => {
    let activePinia;
    /** @type {Map<string, any>} */
    let mockStore;

    beforeEach(() => {
        activePinia = createPinia();
        setActivePinia(activePinia);
        vi.clearAllMocks();
        resetWebSwrCacheHandleForTest();
        const mock = createMemoryIndexedDbMock();
        mockStore = mock.store;
        vi.stubGlobal('indexedDB', mock.factory);
        vi.stubGlobal('WEB', true);
        cloudState.authenticated = true;
        cloudState.subject = 'sub_alice';
        notifMocks.watchState.isLoggedIn = true;
        notifMocks.dbVars.userId = 'usr_owner';
        notifMocks.database.getHistoryDates.mockResolvedValue({
            months: [],
            days: [],
            latestDay: '',
            earliestDay: '',
            activeMonth: ''
        });
    });

    afterEach(() => {
        activePinia?._e?.stop();
        vi.unstubAllGlobals();
        resetWebSwrCacheHandleForTest();
    });

    it('restores only confirmed unexpired unread notifications without a VRChat fetch', async () => {
        cloudState.startupViewerId = notifMocks.dbVars.userId;
        notifMocks.database.getNotificationsV2.mockResolvedValue([
            { id: 'unread', seen: false },
            { id: 'seen', seen: true },
            { id: 'expired', seen: false, expiresAt: '2000-01-01T00:00:00Z' }
        ]);
        notifMocks.database.getNotifications.mockResolvedValue([{ id: 'legacy' }]);
        try {
            const store = useNotificationStore();
            await store.initNotifications();
            expect(store.unseenNotifications).toEqual(['unread']);
            expect(notificationRequest.getNotifications).not.toHaveBeenCalled();
            expect(notificationRequest.getNotificationsV2).not.toHaveBeenCalled();
        } finally {
            cloudState.startupViewerId = '';
            notifMocks.database.getNotificationsV2.mockResolvedValue([]);
            notifMocks.database.getNotifications.mockResolvedValue([]);
        }
    });

    it('preserves existing notification SWR cache when database queries throw instead of overwriting with empty array', async () => {
        // Pre-seed valid notification cache
        await writeCachedTablePage('sub_alice', 'notification', 'usr_owner|20|default', {
            rows: [{ id: 'not_valid', type: 'friendRequest', senderUsername: 'Friend1', created_at: '2026-11-29T10:00:00Z' }],
            hasMore: false,
            historyExpanded: false
        });

        notifMocks.watchState.isLoggedIn = false;
        const store = useNotificationStore();

        notifMocks.database.getNotifications.mockRejectedValue(new Error('D1 transient 503'));
        notifMocks.database.getNotificationsV2.mockResolvedValue([]);
        notifMocks.watchState.isLoggedIn = true;

        await store.initNotifications().catch(() => {});
        await new Promise((r) => setTimeout(r, 25));

        const retained = mockStore.get('table_page:notification');
        expect(retained?.rows).toHaveLength(1);
        expect(retained?.rows[0].id).toBe('not_valid');

        // Also ensure date navigation active never overwrites default SWR table_page
        notifMocks.database.getHistoryDates.mockResolvedValueOnce({
            months: [{ month: '2026-10', approxRows: 5 }],
            days: ['2026-10-01'],
            latestDay: '2026-10-01',
            earliestDay: '2026-10-01',
            activeMonth: '2026-10'
        });
        await store.notificationDateNav.ensureInitialized();
        notifMocks.database.getNotifications.mockResolvedValue([]);
        await store.setNotificationPageSize(50);
        await new Promise((r) => setTimeout(r, 25));
        expect(mockStore.get('table_page:notification')?.rows).toHaveLength(1);
    });
});
