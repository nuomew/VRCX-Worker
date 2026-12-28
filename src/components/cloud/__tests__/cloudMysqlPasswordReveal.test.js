import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { flushPromises, mount } from '@vue/test-utils';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';

const mocks = vi.hoisted(() => ({
    cloudFetch: vi.fn(),
    toast: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }
}));

vi.mock('vue-sonner', () => ({ toast: mocks.toast }));
vi.mock('vue-i18n', () => ({
    useI18n: () => ({
        t: (key, params) => (params ? `${key}:${JSON.stringify(params)}` : key),
        locale: { value: 'zh-CN' }
    })
}));
vi.mock('@/ipc-web/apiClient', async (importOriginal) => {
    const actual = await importOriginal();
    return {
        ...actual,
        cloudFetch: (...args) => mocks.cloudFetch(...args)
    };
});

import { cloudState } from '@/ipc-web/cloudState';
import CloudStorageSettings from '../CloudStorageSettings.vue';

function buildDefaultCloudFetch({ hasPassword = true, revealedPassword = 'SavedMysqlSecret!99', revealError = null } = {}) {
    return vi.fn(async (path, options = {}) => {
        if (path.startsWith('/api/storage/mysql/status')) {
            return {
                config: {
                    enabled: true,
                    provider: 'mysql',
                    mode: 'new_writes_only',
                    connectionType: 'direct',
                    hyperdriveBound: false,
                    host: 'db.example.com',
                    port: 3306,
                    database: 'vrcx_cloud',
                    username: 'vrcx',
                    hasPassword,
                    sslMode: 'disabled',
                    tablePrefix: 'vrcx_',
                    updatedAt: '2026-12-28T00:00:00.000Z'
                },
                migration: null,
                d1Pending: null,
                mysqlUsage: null
            };
        }
        if (path === '/api/storage/mysql/reveal-password' && options.method === 'POST') {
            if (revealError) {
                throw revealError;
            }
            return {
                hasPassword,
                password: hasPassword ? revealedPassword : ''
            };
        }
        if (path.startsWith('/api/storage/quota')) {
            return { databases: [], totalBytes: 0 };
        }
        if (path.startsWith('/api/storage/cleanup/preview')) {
            return { months: 6, estimatedRows: 0 };
        }
        if (path.startsWith('/api/storage/cleanup/backups')) {
            return { backups: [] };
        }
        if (path.startsWith('/api/storage/status')) {
            return { r2: { bound: false }, b2: { enabled: false } };
        }
        return {};
    });
}

describe('CloudStorageSettings external MySQL saved password reveal', () => {
    const mountedWrappers = [];

    const mountComponent = async () => {
        const wrapper = mount(CloudStorageSettings, {
            global: {
                stubs: {
                    SettingsGroup: { template: '<div><slot /></div>' },
                    Switch: {
                        props: ['modelValue', 'disabled'],
                        template: '<button type="button" role="switch" :aria-checked="modelValue" />'
                    }
                }
            }
        });
        mountedWrappers.push(wrapper);
        await flushPromises();
        return wrapper;
    };

    beforeEach(() => {
        globalThis.WEB = true;
        cloudState.authenticated = true;
        mocks.cloudFetch.mockReset();
        mocks.toast.success.mockClear();
        mocks.toast.error.mockClear();
    });

    afterEach(() => {
        while (mountedWrappers.length > 0) {
            mountedWrappers.pop().unmount();
        }
    });

    it('fetches and displays the saved password on demand, then clears it when hidden without edits', async () => {
        const impl = buildDefaultCloudFetch({ hasPassword: true, revealedPassword: 'SavedMysqlSecret!99' });
        mocks.cloudFetch.mockImplementation(impl);

        const wrapper = await mountComponent();
        const input = wrapper.find('#cloud-mysql-password');
        const toggleBtn = wrapper.find('[data-testid="mysql-password-toggle"]');

        expect(input.exists()).toBe(true);
        expect(input.attributes('type')).toBe('password');
        expect(input.element.value).toBe('');
        expect(toggleBtn.attributes('aria-pressed')).toBe('false');
        expect(toggleBtn.attributes('aria-label')).toBe('cloud_hub.storage.mysql_password_reveal_saved');

        // Reveal saved password
        await toggleBtn.trigger('click');
        await flushPromises();

        expect(mocks.cloudFetch).toHaveBeenCalledWith('/api/storage/mysql/reveal-password', { method: 'POST' });
        expect(input.attributes('type')).toBe('text');
        expect(input.element.value).toBe('SavedMysqlSecret!99');
        expect(toggleBtn.attributes('aria-pressed')).toBe('true');
        expect(toggleBtn.attributes('aria-label')).toBe('cloud_hub.storage.mysql_password_hide');

        // Hide again without editing -> clears plaintext back to empty so placeholder returns to saved state
        await toggleBtn.trigger('click');
        await flushPromises();

        expect(input.attributes('type')).toBe('password');
        expect(input.element.value).toBe('');
        expect(toggleBtn.attributes('aria-pressed')).toBe('false');
    });

    it('keeps a user-edited password masked instead of clearing when hiding after reveal', async () => {
        mocks.cloudFetch.mockImplementation(
            buildDefaultCloudFetch({ hasPassword: true, revealedPassword: 'OldPassword123' })
        );

        const wrapper = await mountComponent();
        const input = wrapper.find('#cloud-mysql-password');
        const toggleBtn = wrapper.find('[data-testid="mysql-password-toggle"]');

        await toggleBtn.trigger('click');
        await flushPromises();
        expect(input.element.value).toBe('OldPassword123');

        await input.setValue('NewEditedPassword456');
        await toggleBtn.trigger('click');
        await flushPromises();

        expect(input.attributes('type')).toBe('password');
        expect(input.element.value).toBe('NewEditedPassword456');
    });

    it('toggles local visibility without hitting reveal-password when no password is saved', async () => {
        mocks.cloudFetch.mockImplementation(buildDefaultCloudFetch({ hasPassword: false }));

        const wrapper = await mountComponent();
        const input = wrapper.find('#cloud-mysql-password');
        const toggleBtn = wrapper.find('[data-testid="mysql-password-toggle"]');

        expect(toggleBtn.attributes('aria-label')).toBe('cloud_hub.storage.mysql_password_show');
        await toggleBtn.trigger('click');
        await flushPromises();

        expect(mocks.cloudFetch).not.toHaveBeenCalledWith('/api/storage/mysql/reveal-password', expect.anything());
        expect(input.attributes('type')).toBe('text');
        expect(toggleBtn.attributes('aria-pressed')).toBe('true');
    });

    it('shows localized error toast and keeps input masked when saved password cannot be decrypted', async () => {
        const err = Object.assign(new Error('Saved MySQL password could not be decrypted'), {
            code: 'SAVED_PASSWORD_UNREADABLE'
        });
        mocks.cloudFetch.mockImplementation(buildDefaultCloudFetch({ hasPassword: true, revealError: err }));

        const wrapper = await mountComponent();
        const input = wrapper.find('#cloud-mysql-password');
        const toggleBtn = wrapper.find('[data-testid="mysql-password-toggle"]');

        await toggleBtn.trigger('click');
        await flushPromises();

        expect(input.attributes('type')).toBe('password');
        expect(input.element.value).toBe('');
        expect(mocks.toast.error).toHaveBeenCalledWith('cloud_hub.storage.mysql_err_saved_password_unreadable');
    });

    it('keeps MySQL password reveal i18n keys symmetric across zh-CN, zh-TW, and en locales', () => {
        const keys = ['mysql_password_show', 'mysql_password_hide', 'mysql_password_reveal_saved'];
        for (const file of ['zh-CN.json', 'zh-TW.json', 'en.json']) {
            const json = JSON.parse(readFileSync(resolve(process.cwd(), 'src/localization', file), 'utf8'));
            for (const key of keys) {
                expect(typeof json.cloud_hub?.storage?.[key]).toBe('string');
                expect(json.cloud_hub.storage[key].trim().length).toBeGreaterThan(0);
            }
        }
    });
});
