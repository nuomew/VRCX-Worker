const localizedStringsLoaders = import.meta.glob('./*.json', {
    import: 'default'
});

const LANGUAGE_NAMES = {
    cs: 'Čeština (cs)',
    en: 'English (en)',
    es: 'Español (es)',
    fr: 'Français (fr)',
    hu: 'Magyar (hu)',
    ja: '日本語 (ja)',
    ko: '한국어 (ko)',
    pl: 'Polski (pl)',
    pt: 'Português Brasileiro (pt-br)',
    ru: 'Русский (ru)',
    th: 'ภาษาไทย (th)',
    vi: 'Tiếng Việt (vi)',
    'zh-CN': '简体中文 (zh-CN)',
    'zh-TW': '繁體中文 (zh-TW)'
};

/**
 * Retrieves localized strings for the specified language code lazily via Vite chunk import.
 * Rejects on chunk failure or empty object so caller promise caching never locks an empty `{}` map.
 *
 * @param {string} code - The language code
 * @returns {Promise<Object>} A promise that resolves to the localized strings
 */
async function getLocalizedStrings(code) {
    const targetCode = LANGUAGE_NAMES[code] ? code : 'en';
    const loader = localizedStringsLoaders[`./${targetCode}.json`] || localizedStringsLoaders['./en.json'];
    if (typeof loader !== 'function') {
        throw new Error(`Missing localization loader for ${targetCode}`);
    }

    const data = await loader();
    if (!data || typeof data !== 'object' || Array.isArray(data) || Object.keys(data).length === 0) {
        throw new Error(`Empty localization payload for ${targetCode}`);
    }
    return data;
}

/**
 * Retrieves the name of the specified language code
 *
 * @param {string} code - The language code
 * @returns {string} The language name
 */
function getLanguageName(code) {
    return String(LANGUAGE_NAMES[code] ?? code);
}

/**
 * Resolves the system language to a supported language code
 *
 * @param {string} systemLanguage - BCP-47 code from AppApi.CurrentLanguage()
 * @param {string[]} codes - Supported language codes
 * @returns {string | null} Matched language code, or null
 */
function resolveSystemLanguage(systemLanguage, codes) {
    if (!systemLanguage) return null;

    // Exact match (e.g. zh-CN → zh-CN)
    if (codes.includes(systemLanguage)) {
        return systemLanguage;
    }

    const lang = systemLanguage.split('-')[0];

    // Chinese: script-tag and region-aware mapping
    // BCP-47 forms: zh-CN, zh-TW, zh-Hant, zh-Hans, zh-Hant-HK, zh-Hans-CN, etc.
    if (lang === 'zh') {
        const parts = systemLanguage.split('-').slice(1); // everything after 'zh'
        const hasHant = parts.includes('Hant');
        const hasHans = parts.includes('Hans');
        const traditionalRegions = ['TW', 'HK', 'MO'];
        const hasTraditionalRegion = parts.some((p) => traditionalRegions.includes(p));

        if (hasHant || hasTraditionalRegion) {
            return codes.includes('zh-TW') ? 'zh-TW' : null;
        }
        if (hasHans) {
            return codes.includes('zh-CN') ? 'zh-CN' : null;
        }
        // Bare 'zh' or unknown region (e.g. zh-SG) → simplified
        return codes.includes('zh-CN') ? 'zh-CN' : null;
    }

    // Generic prefix match (e.g. ja-JP → ja)
    return codes.find((code) => code.split('-')[0] === lang) ?? null;
}

export * from './locales';
export { getLanguageName, getLocalizedStrings, resolveSystemLanguage };
