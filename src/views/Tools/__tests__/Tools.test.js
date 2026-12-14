import { beforeEach, describe, expect, test, vi } from 'vitest';
import { effectScope, ref } from 'vue';
import { flushPromises, mount } from '@vue/test-utils';

const push = vi.fn();
const showGalleryPage = vi.fn();
const showVRChatConfig = vi.fn();
const showLaunchOptions = vi.fn();
const showRegistryBackupDialog = vi.fn();
const getString = vi.fn();
const setString = vi.fn();
const friends = ref([]);
let routeName = 'not-tools';

vi.mock('vue-router', async (importOriginal) => {
    const actual = await importOriginal();
    return {
        ...actual,
        useRouter: () => ({ push }),
        useRoute: () => ({
            get name() {
                return routeName;
            }
        })
    };
});

vi.mock('vue-i18n', () => ({
    useI18n: () => ({ t: (key) => key })
}));

vi.mock('pinia', async (importOriginal) => {
    const actual = await importOriginal();
    return {
        ...actual,
        storeToRefs: (store) => store
    };
});

vi.mock('../../../stores', () => ({
    useFriendStore: () => ({ friends }),
    useGalleryStore: () => ({ showGalleryPage }),
    useToolsStore: () => ({ openDialog: vi.fn() }),
    useAdvancedSettingsStore: () => ({ showVRChatConfig }),
    useLaunchStore: () => ({ showLaunchOptions }),
    useVrcxStore: () => ({ showRegistryBackupDialog })
}));

vi.mock('../../../composables/useToolNavPinning', () => ({
    useToolNavPinning: () => ({
        pinToolToNav: vi.fn(),
        pinnedToolKeys: new Set(),
        refreshPinnedState: vi.fn().mockResolvedValue(undefined),
        unpinToolFromNav: vi.fn()
    })
}));

vi.mock('../../../services/config.js', () => ({
    default: {
        getString: (...args) => getString(...args),
        setString: (...args) => setString(...args)
    }
}));

vi.mock('../dialogs/AutoChangeStatusDialog.vue', () => ({
    default: { template: '<div />' }
}));

vi.mock('../../../components/ui/tooltip', () => ({
    TooltipWrapper: {
        template: '<div><slot /></div>',
        props: ['content', 'disabled', 'side']
    }
}));

import Tools from '../Tools.vue';
import { useNavLayout } from '../../../components/nav-menu/composables/useNavLayout';

function findToolItemByTitle(wrapper, titleKey) {
    return wrapper.findAllComponents({ name: 'ToolItem' }).find((component) => component.text().includes(titleKey));
}

function findCategoryHeaderByTitle(wrapper, titleKey) {
    return wrapper.findAll('div.cursor-pointer').find((node) => node.text().includes(titleKey));
}

describe('Tools.vue', () => {
    beforeEach(() => {
        vi.clearAllMocks();
        routeName = 'not-tools';
        getString.mockResolvedValue('{}');
    });

    test('clicking screenshot tool navigates to screenshot metadata', async () => {
        const wrapper = mount(Tools);
        await flushPromises();

        const screenshotItem = findToolItemByTitle(wrapper, 'view.tools.pictures.screenshot');

        expect(screenshotItem).toBeTruthy();
        await screenshotItem.trigger('click');

        expect(push).toHaveBeenCalledWith({ name: 'screenshot-metadata' });
    });

    test('clicking gallery tool calls showGalleryPage', async () => {
        const wrapper = mount(Tools);
        await flushPromises();

        const galleryItem = findToolItemByTitle(wrapper, 'view.tools.pictures.gallery');

        expect(galleryItem).toBeTruthy();
        await galleryItem.trigger('click');

        expect(push).toHaveBeenCalledWith({ name: 'gallery' });
    });

    test('opens the time gallery route from the image group', async () => {
        const wrapper = mount(Tools);
        await flushPromises();
        const item = findToolItemByTitle(wrapper, 'view.tools.pictures.time_gallery');
        await item.trigger('click');
        expect(push).toHaveBeenCalledWith({ name: 'time-gallery' });
    });

    test('toggle category persists collapsed state', async () => {
        const wrapper = mount(Tools);
        await flushPromises();

        const imageCategoryHeader = findCategoryHeaderByTitle(wrapper, 'view.tools.pictures.header');

        expect(imageCategoryHeader).toBeTruthy();
        await imageCategoryHeader.trigger('click');

        expect(setString).toHaveBeenCalledWith('VRCX_toolsCategoryCollapsed', expect.stringContaining('"image":true'));
    });

    test('loads stored collapsed state before toggling category', async () => {
        getString.mockResolvedValue('{"image":true}');

        const wrapper = mount(Tools);
        await flushPromises();

        const imageCategoryHeader = findCategoryHeaderByTitle(wrapper, 'view.tools.pictures.header');

        expect(imageCategoryHeader).toBeTruthy();
        await imageCategoryHeader.trigger('click');

        expect(setString).toHaveBeenCalledWith('VRCX_toolsCategoryCollapsed', expect.stringContaining('"image":false'));
    });

    test('renders avatar category and navigates to avatar search tool', async () => {
        const wrapper = mount(Tools);
        await flushPromises();

        const avatarCategoryHeader = findCategoryHeaderByTitle(wrapper, 'view.tools.avatar.header');
        expect(avatarCategoryHeader).toBeTruthy();

        const avatarSearchItem = findToolItemByTitle(wrapper, 'view.tools.avatar.search');
        expect(avatarSearchItem).toBeTruthy();

        await avatarSearchItem.trigger('click');
        expect(push).toHaveBeenCalledWith({ name: 'avatar-search' });
    });

    test('renders chat translator under system tools and navigates to chat-translator route', async () => {
        const wrapper = mount(Tools);
        await flushPromises();

        const systemHeader = findCategoryHeaderByTitle(wrapper, 'view.tools.system_tools.header');
        expect(systemHeader).toBeTruthy();

        const chatTranslatorItem = findToolItemByTitle(wrapper, 'view.tools.system_tools.chat_translator');
        expect(chatTranslatorItem).toBeTruthy();

        await chatTranslatorItem.trigger('click');
        expect(push).toHaveBeenCalledWith({ name: 'chat-translator' });
    });

    test('useNavLayout preserves non-feed reload target routes instead of redirecting to first nav item', async () => {
        const memStore = new Map();
        getString.mockImplementation(async (key, fallback = null) =>
            memStore.has(key) ? memStore.get(key) : fallback
        );
        setString.mockImplementation(async (key, value) => {
            memStore.set(key, value);
        });

        const scope1 = effectScope();
        try {
            const navPush = vi.fn();
            const mockRouter = {
                currentRoute: ref({ name: 'avatar-search', params: {} }),
                push: navPush
            };
            const layoutApi = scope1.run(() =>
                useNavLayout({
                    t: (key) => key,
                    locale: ref('en'),
                    router: mockRouter,
                    dashboardStore: {
                        getDashboardNavDefinitions: () => [],
                        dashboardNavKeys: new Set()
                    },
                    dashboards: ref([]),
                    directAccessPaste: vi.fn(),
                    triggerTool: vi.fn()
                })
            );

            await layoutApi.loadNavMenuConfig();
            expect(navPush).not.toHaveBeenCalled();
        } finally {
            scope1.stop();
        }

        // Landing on default feed when first custom nav entry is different still redirects normally
        memStore.set(
            'VRCX_customNavMenuLayoutList',
            JSON.stringify({ layout: [{ type: 'item', key: 'friends-locations' }], hiddenKeys: [] })
        );
        const scope2 = effectScope();
        try {
            const feedNavPush = vi.fn();
            const feedRouter = {
                currentRoute: ref({ name: 'feed', params: {} }),
                push: feedNavPush
            };
            const feedLayoutApi = scope2.run(() =>
                useNavLayout({
                    t: (key) => key,
                    locale: ref('en'),
                    router: feedRouter,
                    dashboardStore: {
                        getDashboardNavDefinitions: () => [],
                        dashboardNavKeys: new Set()
                    },
                    dashboards: ref([]),
                    directAccessPaste: vi.fn(),
                    triggerTool: vi.fn()
                })
            );

            await feedLayoutApi.loadNavMenuConfig();
            expect(feedNavPush).toHaveBeenCalledWith({ name: 'friends-locations' });
        } finally {
            scope2.stop();
        }
    });
});
