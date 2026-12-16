import { expect, it, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { computed, reactive } from 'vue';
import { useUserStore } from '../user';

vi.mock('vue-i18n', () => ({ useI18n: () => ({ t: (key) => key }) }));
vi.mock('../settings/appearance', () => ({ useAppearanceSettingsStore: () => ({}) }));
vi.mock('../friend', () => ({ useFriendStore: () => ({}) }));
vi.mock('../location', () => ({ useLocationStore: () => ({}) }));
vi.mock('../instance', () => ({ useInstanceStore: () => ({}) }));
vi.mock('../modal', () => ({ useModalStore: () => ({}) }));
vi.mock('../ui', () => ({ useUiStore: () => ({}) }));
vi.mock('../../api', () => ({}));
vi.mock('../../shared/utils', () => ({}));
vi.mock('../../services/database', () => ({}));
vi.mock('../../services/request', () => ({}));
vi.mock('../../services/appConfig', () => ({}));
vi.mock('../../coordinators/memoCoordinator', () => ({}));
vi.mock('../../coordinators/locationCoordinator', () => ({}));
vi.mock('../../coordinators/searchIndexCoordinator', () => ({}));

it('updates existing player list references when the language dictionary arrives after login', () => {
    setActivePinia(createPinia());
    const users = useUserStore();
    users.setCurrentUser({ id: 'self', tags: ['language_zho'] });
    const self = reactive({ id: 'self', tags: ['language_zho'] });
    const other = reactive({ id: 'other', tags: ['language_jpn', 'system_supporter', 'language_eng'] });
    for (const player of [self, other]) {
        users.applyUserLanguage(player);
        users.setCachedUser(player);
    }
    const flags = computed(() => other.$languages.map(({ key }) => key));
    expect(flags.value).toEqual([]);

    users.setSubsetOfLanguages({ zho: '中文', jpn: '日本語', eng: 'English' });
    expect(self.$languages).toEqual([{ key: 'zho', value: '中文' }]);
    expect(users.currentUser.$languages).toEqual(self.$languages);
    expect(flags.value).toEqual(['jpn', 'eng']);
    const late = { tags: ['language_eng'] };
    users.applyUserLanguage(late);
    expect(late.$languages).toEqual([{ key: 'eng', value: 'English' }]);
    const untagged = { tags: [] };
    users.applyUserLanguage(untagged);
    expect(untagged.$languages).toEqual([]);
    users.setSubsetOfLanguages({ eng: 'English' });
    expect(flags.value).toEqual(['eng']);
    expect(self.$languages).toEqual([]);
});
