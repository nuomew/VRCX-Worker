import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const uiMocks = vi.hoisted(() => ({
    applyAppCjkFontPack: vi.fn(),
    applyAppFontFamily: vi.fn(),
    changeAppThemeStyle: vi.fn(),
    changeHtmlLangAttribute: vi.fn(),
    getThemeMode: vi.fn(async () => ({ initThemeMode: 'dark' })),
    initThemeColor: vi.fn(async () => {}),
    refreshCustomCss: vi.fn(),
    loadLocalizedStrings: vi.fn(async () => {}),
    resolveSystemLocale: vi.fn(() => 'en'),
    configGetString: vi.fn(async () => ''),
    localeRef: { value: 'en' }
}));

vi.mock('../../shared/utils/base/ui', () => ({
    applyAppCjkFontPack: uiMocks.applyAppCjkFontPack,
    applyAppFontFamily: uiMocks.applyAppFontFamily,
    changeAppThemeStyle: uiMocks.changeAppThemeStyle,
    changeHtmlLangAttribute: uiMocks.changeHtmlLangAttribute,
    getThemeMode: uiMocks.getThemeMode,
    initThemeColor: uiMocks.initThemeColor,
    refreshCustomCss: uiMocks.refreshCustomCss
}));

vi.mock('../../services/config', () => ({
    default: {
        getString: uiMocks.configGetString
    }
}));

vi.mock('../i18n', () => ({
    i18n: { global: { locale: uiMocks.localeRef } },
    loadLocalizedStrings: uiMocks.loadLocalizedStrings,
    resolveSystemLocale: uiMocks.resolveSystemLocale
}));

import { cloudState } from '../../ipc-web/cloudState.js';
import {
    bootstrapCache,
    hydrateBootstrapFromSwrCache,
    loadBootstrap,
    resetBootstrapCache
} from '../../ipc-web/bootstrapCache.js';
import {
    readCachedUiPreferences,
    resetWebSwrCacheHandleForTest,
    writeCachedBootstrapSnapshot,
    writeCachedUiPreferences
} from '../../ipc-web/webSwrCache.js';
import { prewarmUiLocale, syncUiFromBootstrap } from '../ui.js';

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
                        const req = { result: store.get(key), onsuccess: null, onerror: null };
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
                    }
                })
            };
            return tx;
        }
    };
    return {
        open: () => {
            const req = { result: db, onupgradeneeded: null, onsuccess: null, onerror: null, onblocked: null };
            queueMicrotask(() => {
                req.onupgradeneeded?.({ target: req });
                req.onsuccess?.({ target: req });
            });
            return req;
        }
    };
}

describe('plugins/ui SWR preview & authoritative preference precedence', () => {
    beforeEach(() => {
        vi.clearAllMocks();
        resetWebSwrCacheHandleForTest();
        resetBootstrapCache();
        vi.stubGlobal('WEB', true);
        vi.stubGlobal('indexedDB', createMemoryIndexedDbMock());
        window.localStorage?.clear?.();
        uiMocks.localeRef.value = 'en';
        cloudState.authenticated = true;
        cloudState.subject = 'sub_alice';
        cloudState.uiPreferences = { themeMode: '', themeColor: '', appLanguage: '' };
    });

    afterEach(() => {
        vi.unstubAllGlobals();
        resetWebSwrCacheHandleForTest();
        resetBootstrapCache();
        window.localStorage?.clear?.();
    });

    it('prewarms cached locale on startup and prioritizes authoritative /api/auth/me uiPreferences over stale SWR preview without overwriting localStorage', async () => {
        writeCachedUiPreferences({ themeMode: 'archive', themeColor: 'blue', appLanguage: 'zh-CN' });
        prewarmUiLocale();
        expect(uiMocks.loadLocalizedStrings).toHaveBeenCalledWith('zh-CN');

        await writeCachedBootstrapSnapshot('sub_alice', {
            configs: { 'config:vrcx_thememode': 'dark', 'config:vrcx_applanguage': 'ja' }
        });
        await hydrateBootstrapFromSwrCache('sub_alice');

        // Stale SWR has dark/ja, but live /api/auth/me specifies archive/ko
        cloudState.uiPreferences = { themeMode: 'archive', themeColor: 'blue', appLanguage: 'ko' };
        uiMocks.getThemeMode.mockResolvedValue({ initThemeMode: 'dark' });
        uiMocks.configGetString.mockImplementation(async (key) => {
            if (key === 'VRCX_appLanguage') return 'ja';
            return '';
        });

        await syncUiFromBootstrap();
        expect(uiMocks.loadLocalizedStrings).toHaveBeenCalledWith('ko');
        expect(uiMocks.changeAppThemeStyle).toHaveBeenCalledWith('archive');
        // Must NOT overwrite localStorage cached prefs during SWR preview
        expect(readCachedUiPreferences().appLanguage).toBe('zh-CN');

        // When authoritative live bootstrap finishes, isSwrPreview becomes false and syncUiFromBootstrap persists public UI prefs
        vi.spyOn(globalThis, 'fetch').mockImplementation(async (url) => {
            if (String(url) === '/api/bootstrap?part=core') {
                return new Response(
                    JSON.stringify({
                        ok: true,
                        data: {
                            part: 'core',
                            nextParts: [],
                            configs: { 'config:vrcx_thememode': 'lookbook', 'config:vrcx_applanguage': 'ja' },
                            syncIntervalSeconds: 60
                        }
                    }),
                    { status: 200, headers: { 'Content-Type': 'application/json' } }
                );
            }
            throw new Error(`Unexpected url: ${url}`);
        });

        await loadBootstrap();
        uiMocks.getThemeMode.mockResolvedValue({ initThemeMode: 'lookbook' });
        uiMocks.configGetString.mockImplementation(async (key) => {
            if (key === 'VRCX_appLanguage') return 'ja';
            if (key === 'VRCX_themeColor') return 'rose';
            return '';
        });

        await syncUiFromBootstrap();
        expect(readCachedUiPreferences()).toMatchObject({
            themeMode: 'lookbook',
            themeColor: 'rose',
            appLanguage: 'ja'
        });
    });

    it('clears pendingNavigationPath when /social route guard aborts so preloadError reload does not redirect to /social', async () => {
        const { initRouter, router } = await import('../router.js');
        const originalLocation = window.location;
        const reloadSpy = vi.fn();
        Object.defineProperty(window, 'location', {
            configurable: true,
            value: { ...originalLocation, hash: '#/feed', reload: reloadSpy }
        });
        window.sessionStorage.clear();

        try {
            initRouter({ use: vi.fn() });
            await router.push('/social').catch(() => {});
            window.dispatchEvent(new CustomEvent('vite:preloadError', { cancelable: true }));

            const guardRecord = JSON.parse(window.sessionStorage.getItem('vrcx:chunk-reload-guard') || '{}');
            expect(guardRecord.path).toBe('');
            expect(window.location.hash).toBe('#/feed');
            expect(reloadSpy).toHaveBeenCalledTimes(1);
        } finally {
            Object.defineProperty(window, 'location', {
                configurable: true,
                value: originalLocation
            });
            window.sessionStorage.clear();
        }
    });
});
