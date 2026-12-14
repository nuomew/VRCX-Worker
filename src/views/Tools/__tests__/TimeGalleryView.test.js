import { expect, test, vi } from 'vitest';
import { mount, flushPromises } from '@vue/test-utils';
import { cloudFetch } from '../../../ipc-web/apiClient';
import TimeGallery from '../TimeGallery.vue';

vi.mock('vue-router', () => ({ useRouter: () => ({}) }));
vi.mock('../../../stores', () => ({
    useUserStore: () => ({ currentUser: { id: 'me', friends: [] } }),
    useFriendStore: () => ({ friends: new Map() })
}));
vi.mock('../../../ipc-web/apiClient', () => ({ cloudFetch: vi.fn() }));
vi.mock('../../../ipc-web/cloudState', () => ({ cloudState: { authenticated: true } }));
vi.mock('../../../ipc-web/bootstrapCache', () => ({
    bootstrapCache: { loaded: true, storage: {} },
    onBootstrapBackgroundRefreshed: () => () => {},
    persistBootstrapSwrSnapshot: vi.fn()
}));

test.each(['收藏', '保存标注'])('%s respects a photo made private on another device', async (action) => {
    const key = 'timeGallery:me:photo:p1';
    const storage = {};
    const writes = [];
    cloudFetch.mockImplementation(async (path, options) => {
        if (path.startsWith('/api/bootstrap')) return { storage };
        if (path.startsWith('/api/screenshots')) return [{ id: 'p1', taken_at: '2026-12-13T10:00:00Z' }];
        if (path === '/api/config/bundle') writes.push(JSON.parse(options.json.patch[key]));
        return [];
    });
    const page = mount(TimeGallery);
    const dialog = page.get('dialog').element;
    dialog.showModal = () => (dialog.open = true);
    dialog.close = () => (dialog.open = false);
    async function click(label) {
        await page.findAll('button').find((b) => b.text() === label).trigger('click');
        await flushPromises();
    }
    try {
        await flushPromises();
        await click('智能相册');
        await page.get('.photos.album button').trigger('click');
        if (action === '保存标注') await click('编辑');
        const changed = { private: true, labels: 'edited elsewhere' };
        storage[key] = JSON.stringify(changed);
        await click(action);
        expect(writes).toEqual([]);
        expect(page.find('.photos.album button').exists()).toBe(false);
        await click('私密相册');
        await page.get('.photos.album button').trigger('click');
        await click('收藏');
        expect(writes).toEqual([{ ...changed, favorite: true }]);
    } finally {
        page.unmount();
    }
});
