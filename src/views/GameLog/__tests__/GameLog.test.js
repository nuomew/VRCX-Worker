import { describe, expect, it, vi } from 'vitest';
import { mount } from '@vue/test-utils';
import { defineComponent, h, KeepAlive, nextTick, ref } from 'vue';

const mocks = vi.hoisted(() => ({
    lookup: vi.fn(),
    refreshActive: vi.fn(),
    makeRef: (value) => ({ value, __v_isRef: true }),
    setSessionsViewMode: vi.fn(),
    table: { value: { vip: false, filter: [], search: '', pageIndex: 0 } },
    sessionsViewMode: { value: 'table', __v_isRef: true },
    pagination: null
}));

vi.mock('pinia', async (i) => ({ ...(await i()), storeToRefs: (s) => s }));
vi.mock('vue-i18n', () => ({ useI18n: () => ({ t: (k) => k }) }));
vi.mock('../../../stores', () => ({
    useGameLogStore: () => ({
        gameLogTableLookup: (...a) => mocks.lookup(...a),
        refreshActiveGameLogView: (...a) => mocks.refreshActive(...a),
        setSessionsViewMode: (...a) => mocks.setSessionsViewMode(...a),
        gameLogTable: mocks.table,
        gameLogTableData: ref([]),
        sessionsViewMode: mocks.sessionsViewMode
    }),
    useAppearanceSettingsStore: () => ({
        tablePageSizes: [20, 50],
        tablePageSize: 20
    }),
    useVrcxStore: () => ({ maxTableSize: 500 }),
    useModalStore: () => ({ confirm: vi.fn() })
}));
vi.mock('../../../components/ui/data-table', () => ({
    DataTableLayout: { template: '<div><slot name="toolbar" /></div>' }
}));
vi.mock('../../../components/ui/tooltip', () => ({
    TooltipWrapper: { template: '<div><slot /></div>' }
}));
vi.mock('../../../components/ui/input-group', () => ({
    InputGroupField: { template: '<input />' }
}));
vi.mock('@/components/ui/select', () => ({
    Select: {
        emits: ['update:modelValue'],
        template: '<button data-testid="sel" @click="$emit(\'update:modelValue\', [\'Event\'])"><slot /></button>'
    },
    SelectTrigger: { template: '<div><slot /></div>' },
    SelectValue: { template: '<div><slot /></div>' },
    SelectContent: { template: '<div><slot /></div>' },
    SelectGroup: { template: '<div><slot /></div>' },
    SelectItem: { template: '<div><slot /></div>' }
}));
vi.mock('@/components/ui/toggle', () => ({
    Toggle: { template: '<button><slot /></button>' }
}));
vi.mock('@/components/ui/toggle-group', () => ({
    ToggleGroup: {
        emits: ['update:model-value'],
        template: '<div><slot /></div>'
    },
    ToggleGroupItem: {
        props: ['value'],
        template: '<button :data-value="value"><slot /></button>'
    }
}));
vi.mock('lucide-vue-next', () => ({
    Star: { template: '<i />' },
    Logs: { template: '<i />' },
    Table2: { template: '<i />' }
}));
vi.mock('../components/GameLogSessions.vue', () => ({
    default: { template: '<div />' }
}));
vi.mock('../../../services/database', () => ({
    database: { deleteGameLogEntry: vi.fn() }
}));
vi.mock('../../../shared/utils', () => ({ removeFromArray: vi.fn() }));
vi.mock('../../../lib/table/useVrcxVueTable', () => ({
    useVrcxVueTable: () => {
        const pagination = ref({ pageIndex: 0, pageSize: 20 });
        mocks.pagination = pagination;
        return {
            table: { getFilteredRowModel: () => ({ rows: [] }) },
            pagination
        };
    }
}));
vi.mock('../columns.jsx', () => ({ createColumns: () => [] }));

import GameLog from '../GameLog.vue';

describe('GameLog.vue', () => {
    it('updates filter and triggers lookup when filter changes', async () => {
        const wrapper = mount(GameLog);
        await wrapper.get('[data-testid="sel"]').trigger('click');

        expect(mocks.lookup).toHaveBeenCalled();
        expect(mocks.table.value.filter).toEqual(['Event']);
        wrapper.unmount();
    });

    it('runs periodic visible-tab refresh in Web mode, skips hidden/non-web, syncs pageIndex, and handles KeepAlive without duplicate activation calls', async () => {
        vi.useFakeTimers();
        const prevWeb = globalThis.WEB;
        const visDescriptor = Object.getOwnPropertyDescriptor(document, 'visibilityState');
        let currentVis = 'visible';
        Object.defineProperty(document, 'visibilityState', {
            configurable: true,
            get: () => currentVis
        });
        try {
            // 1. Non-Web mode must NOT start 30s interval
            globalThis.WEB = false;
            mocks.refreshActive.mockClear();
            const desktopWrapper = mount(GameLog);
            await vi.advanceTimersByTimeAsync(90_000);
            expect(mocks.refreshActive).not.toHaveBeenCalled();
            desktopWrapper.unmount();

            // 2. Web mode inside KeepAlive: activation does NOT trigger a redundant sync call (route watcher handles initial load),
            //    visible ticks refresh every 30s, hidden ticks skip, pageIndex syncs to store, and deactivated stops timer.
            globalThis.WEB = true;
            mocks.refreshActive.mockClear();
            const show = ref(true);
            const Host = defineComponent({
                setup() {
                    return () => h(KeepAlive, null, () => (show.value ? h(GameLog) : null));
                }
            });
            const wrapper = mount(Host);
            expect(mocks.refreshActive).not.toHaveBeenCalled();

            // Page index syncs reactively into store
            mocks.pagination.value = { pageIndex: 2, pageSize: 20 };
            await nextTick();
            expect(mocks.table.value.pageIndex).toBe(2);

            await vi.advanceTimersByTimeAsync(30_000);
            expect(mocks.refreshActive).toHaveBeenCalledTimes(1);

            // Hidden tab skips refresh
            currentVis = 'hidden';
            await vi.advanceTimersByTimeAsync(60_000);
            expect(mocks.refreshActive).toHaveBeenCalledTimes(1);
            currentVis = 'visible';

            // Deactivating KeepAlive stops timer; reactivating restarts timer without redundant immediate call
            show.value = false;
            await nextTick();
            await vi.advanceTimersByTimeAsync(60_000);
            expect(mocks.refreshActive).toHaveBeenCalledTimes(1);

            show.value = true;
            await nextTick();
            expect(mocks.refreshActive).toHaveBeenCalledTimes(1);
            await vi.advanceTimersByTimeAsync(30_000);
            expect(mocks.refreshActive).toHaveBeenCalledTimes(2);

            wrapper.unmount();
            await vi.advanceTimersByTimeAsync(60_000);
            expect(mocks.refreshActive).toHaveBeenCalledTimes(2);
        } finally {
            globalThis.WEB = prevWeb;
            if (visDescriptor) {
                Object.defineProperty(document, 'visibilityState', visDescriptor);
            }
            vi.useRealTimers();
        }
    });
});
