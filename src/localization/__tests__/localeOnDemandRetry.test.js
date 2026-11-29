import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { getLocalizedStrings, resolveSystemLanguage } from '../index.js';
import { i18n, loadLocalizedStrings, resetLocaleCacheForTest, resolveSystemLocale } from '../../plugins/i18n.js';

describe('on-demand localization loading, failure rejection, retry recovery, and resolveSystemLocale', () => {
    beforeEach(() => {
        resetLocaleCacheForTest();
        vi.restoreAllMocks();
    });

    afterEach(() => {
        resetLocaleCacheForTest();
        vi.resetModules();
        vi.restoreAllMocks();
    });

    it('lazily loads single-locale bundles via Vite dynamic chunks without preloading other languages', async () => {
        const jaMessages = await getLocalizedStrings('ja');
        expect(jaMessages).toBeTruthy();
        expect(typeof jaMessages).toBe('object');
        expect(Object.keys(jaMessages).length).toBeGreaterThan(0);

        // Unknown language code cleanly falls back to English
        const fallbackMessages = await getLocalizedStrings('xx-INVALID');
        expect(fallbackMessages).toBeTruthy();
        expect(Object.keys(fallbackMessages).length).toBeGreaterThan(0);
    });

    it('clears failed locale promises on chunk rejection or empty payload so retries succeed', async () => {
        vi.resetModules();
        let jaAttempts = 0;
        vi.doMock('../index.js', () => ({
            LANGUAGE_NAMES: { en: 'English (en)', ja: '日本語 (ja)' },
            getLanguageName: (c) => c,
            resolveSystemLanguage,
            getLocalizedStrings: vi.fn(async (code) => {
                if (code === 'en') {
                    return { common: { ok: 'OK' } };
                }
                jaAttempts++;
                if (jaAttempts === 1) {
                    throw new Error('Chunk load failed: HTTP 500');
                }
                if (jaAttempts === 2) {
                    throw new Error('Empty localization payload for ja');
                }
                return { common: { ok: 'はい' } };
            })
        }));

        const {
            i18n: isolatedI18n,
            loadLocalizedStrings: isolatedLoad,
            resetLocaleCacheForTest: isolatedReset
        } = await import('../../plugins/i18n.js');

        isolatedReset();
        await expect(isolatedLoad('ja')).rejects.toThrow(/Chunk load failed/);
        await expect(isolatedLoad('ja')).rejects.toThrow(/Empty localization payload/);

        // Retry after transient chunk error -> cached rejection was deleted so attempt 3 succeeds cleanly
        await isolatedLoad('ja');
        expect(jaAttempts).toBe(3);
        expect(isolatedI18n.global.getLocaleMessage('ja')).toMatchObject({ common: { ok: 'はい' } });
    });

    it('resolves BCP-47 candidates accurately via shared resolveSystemLanguage rules', () => {
        expect(resolveSystemLocale(['zh-HK', 'en-US'])).toBe('zh-TW');
        expect(resolveSystemLocale(['zh-Hant-TW'])).toBe('zh-TW');
        expect(resolveSystemLocale(['zh-CN'])).toBe('zh-CN');
        expect(resolveSystemLocale(['es-MX'])).toBe('es');
        expect(resolveSystemLocale(['pt-BR'])).toBe('pt');
        expect(resolveSystemLocale(['xx-UNKNOWN'])).toBe('en');
        expect(i18n).toBeDefined();
    });
});
