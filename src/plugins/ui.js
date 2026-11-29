import {
    applyAppCjkFontPack,
    applyAppFontFamily,
    changeAppThemeStyle,
    changeHtmlLangAttribute,
    getThemeMode,
    initThemeColor,
    refreshCustomCss
} from '../shared/utils/base/ui';
import { APP_CJK_FONT_PACK_DEFAULT_KEY, APP_FONT_DEFAULT_KEY } from '../shared/constants';
import { isBootstrapSwrPreview } from '../ipc-web/bootstrapCache';
import { cloudState, normalizePublicUiPreferences } from '../ipc-web/cloudState';
import { readCachedUiPreferences, writeCachedUiPreferences } from '../ipc-web/webSwrCache';
import { i18n, loadLocalizedStrings, resolveSystemLocale } from './i18n';

import configRepository from '../services/config';

/**
 * Starts loading the cached/system locale in parallel with auth/bootstrap calls on Web startup
 * so `initUi()` resolves without waiting for an extra locale JSON round-trip.
 */
export function prewarmUiLocale() {
    if (typeof WEB === 'undefined' || !WEB) return;
    const cachedPrefs = readCachedUiPreferences();
    const language = cachedPrefs?.appLanguage || resolveSystemLocale();
    void loadLocalizedStrings(language).catch(() => {});
}

/**
 * Applies theme mode, accent color, and locale from authoritative configs (preferring live
 * `/api/auth/me` `uiPreferences` while `bootstrapCache` is still in SWR preview state so
 * stale cache entries never overwrite authoritative UI preferences).
 */
export async function syncUiFromBootstrap() {
    const isWebMode = typeof WEB !== 'undefined' && WEB;
    const isSwrPreview = isWebMode && isBootstrapSwrPreview();
    const savedLanguage = await configRepository.getString('VRCX_appLanguage', '');
    const authLang = isSwrPreview ? cloudState.uiPreferences.appLanguage : '';
    const language = authLang || savedLanguage || resolveSystemLocale();
    const [, themeMeta] = await Promise.all([
        loadLocalizedStrings(language).catch((err) => {
            console.warn('[ui] Failed to load locale bundle:', err);
        }),
        getThemeMode(configRepository),
        initThemeColor()
    ]);
    const effectiveThemeMode =
        (isSwrPreview && cloudState.uiPreferences.themeMode) || themeMeta.initThemeMode;

    if (i18n.global.locale.value !== language) {
        i18n.global.locale.value = language;
        changeHtmlLangAttribute(language);
    }
    changeAppThemeStyle(effectiveThemeMode);
    if (isWebMode && !isSwrPreview) {
        const themeColor = await configRepository.getString('VRCX_themeColor', '');
        const normalized = normalizePublicUiPreferences({
            themeMode: effectiveThemeMode,
            themeColor,
            appLanguage: language
        });
        writeCachedUiPreferences(normalized);
    }
}

export async function initUi() {
    try {
        await syncUiFromBootstrap();
    } catch (error) {
        console.error('Error initializing locale and theme:', error);
    }

    refreshCustomCss();
}

export async function initUiForVrOverlay() {
    try {
        const [savedLanguage, fontFamily, customFontFamily, cjkFontPack] = await Promise.all([
            configRepository.getString('VRCX_appLanguage', ''),
            configRepository.getString('VRCX_fontFamily', APP_FONT_DEFAULT_KEY),
            configRepository.getString('VRCX_customFontFamily', ''),
            configRepository.getString('VRCX_cjkFontPack', APP_CJK_FONT_PACK_DEFAULT_KEY)
        ]);

        const language = savedLanguage || resolveSystemLocale();
        await loadLocalizedStrings(language);
        i18n.global.locale.value = language;
        changeHtmlLangAttribute(language);
        applyAppFontFamily(fontFamily, customFontFamily);
        applyAppCjkFontPack(cjkFontPack);
    } catch (error) {
        console.error('Error initializing VR locale and fonts:', error);
    }
}
