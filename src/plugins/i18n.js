import { createI18n } from 'vue-i18n';

import { getLocalizedStrings, resolveSystemLanguage } from '../localization';
import { languageCodes } from '../localization/locales';

const FALLBACK_LOCALE = 'en';

/**
 * Resolves the best supported app locale from Windows host `CultureInfo` (`__VRCX_SYSTEM_LOCALE__`)
 * and browser `navigator.languages` / `navigator.language`, delegating tag/region rules to
 * `resolveSystemLanguage` before falling back to `'en'`.
 *
 * @param {string[] | null} [explicitCandidates]
 * @returns {string}
 */
function resolveSystemLocale(explicitCandidates = null) {
    /** @type {string[]} */
    const candidates = [];
    if (Array.isArray(explicitCandidates)) {
        candidates.push(...explicitCandidates);
    } else {
        if (typeof window !== 'undefined' && typeof (/** @type {any} */ (window)).__VRCX_SYSTEM_LOCALE__ === 'string') {
            candidates.push((/** @type {any} */ (window)).__VRCX_SYSTEM_LOCALE__);
        }
        if (typeof navigator !== 'undefined') {
            if (Array.isArray(navigator.languages)) {
                candidates.push(...navigator.languages);
            }
            if (typeof navigator.language === 'string') {
                candidates.push(navigator.language);
            }
        }
    }

    for (const raw of candidates) {
        if (typeof raw !== 'string') continue;
        const normalized = raw.trim().replace(/_/g, '-');
        if (!normalized) continue;
        const matched = resolveSystemLanguage(normalized, languageCodes);
        if (matched) {
            return matched;
        }
    }

    return FALLBACK_LOCALE;
}

const i18n = createI18n({
    locale: FALLBACK_LOCALE,
    fallbackLocale: FALLBACK_LOCALE,
    legacy: false,
    globalInjection: false,
    missingWarn: false,
    warnHtmlMessage: false,
    fallbackWarn: false
});

const loadedLocalePromises = new Map();

async function ensureSingleLocaleLoaded(locale, force = false) {
    if (!force && loadedLocalePromises.has(locale)) {
        return loadedLocalePromises.get(locale);
    }
    const promise = (async () => {
        const messages = await getLocalizedStrings(locale);
        i18n.global.setLocaleMessage(locale, messages);
        return messages;
    })().catch((err) => {
        if (loadedLocalePromises.get(locale) === promise) {
            loadedLocalePromises.delete(locale);
        }
        throw err;
    });
    loadedLocalePromises.set(locale, promise);
    return promise;
}

async function loadLocalizedStrings(code, options = {}) {
    const force = Boolean(options?.force);
    const localesToLoad = code === FALLBACK_LOCALE ? [FALLBACK_LOCALE] : [FALLBACK_LOCALE, code];

    const results = await Promise.allSettled(
        localesToLoad.map((locale) => ensureSingleLocaleLoaded(locale, force))
    );
    const rejected = results.find((r) => r.status === 'rejected');
    if (rejected && rejected.status === 'rejected') {
        throw rejected.reason;
    }
}

export function resetLocaleCacheForTest() {
    loadedLocalePromises.clear();
}

async function updateLocalizedStrings() {
    await loadLocalizedStrings(i18n.global.locale.value, { force: true });
}

/**
 * Translate a single key using a specific locale without switching global UI language.
 *
 * @param {string} locale
 * @param {string} key
 * @param {import('vue-i18n').NamedValue=} params
 * @returns {Promise<string>}
 */
async function tForLocale(locale, key, params = {}) {
    await loadLocalizedStrings(locale);
    return i18n.global.t(key, params, { locale });
}

export { i18n, loadLocalizedStrings, resolveSystemLocale, tForLocale, updateLocalizedStrings };
