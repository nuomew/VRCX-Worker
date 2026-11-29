import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { mount } from '@vue/test-utils';

const mocks = vi.hoisted(() => {
    const { ref } = require('vue');
    return {
        makeRef: (value) => ({ value, __v_isRef: true }),
        hideUnfriends: ref(false),
        friendLogTable: null,
        pagination: null,
        configSetString: vi.fn(),
        deleteFriendLogHistory: vi.fn(),
        applyFriendLogFilters: vi.fn(),
        setFriendLogPageSize: vi.fn(),
        removeFromArray: vi.fn((arr, row) => {
            const idx = arr.indexOf(row);
            if (idx !== -1) {
                arr.splice(idx, 1);
            }
        })
    };
});

mocks.friendLogTable = mocks.makeRef({
    loading: false,
    data: [],
    filters: [{ value: [] }, { value: '' }, { value: false }]
});
mocks.pagination = mocks.makeRef({
    pageIndex: 3,
    pageSize: 10
});

vi.mock('pinia', () => ({
    storeToRefs: (store) => store
}));

vi.mock('vue-i18n', () => ({
    useI18n: () => ({
        t: (key) => key,
        locale: require('vue').ref('en')
    })
}));

vi.mock('../../../stores', () => ({
    useAppearanceSettingsStore: () => ({
        tablePageSizes: [10, 25, 50],
        tablePageSize: 25,
        hideUnfriends: mocks.hideUnfriends
    }),
    useFriendStore: () => ({
        friendLogTable: mocks.friendLogTable,
        applyFriendLogFilters: (...args) => mocks.applyFriendLogFilters(...args),
        setFriendLogPageSize: (...args) => mocks.setFriendLogPageSize(...args)
    }),
    useModalStore: () => ({
        confirm: vi.fn().mockResolvedValue({ ok: true })
    }),
    useVrcxStore: () => ({
        maxTableSize: 100
    })
}));

vi.mock('../../../lib/table/useVrcxVueTable', () => ({
    useVrcxVueTable: (options) => ({
        table: {
            getFilteredRowModel: () => ({ rows: options.data })
        },
        pagination: mocks.pagination
    })
}));

vi.mock('../columns.jsx', () => ({
    createColumns: () => []
}));

vi.mock('../../../components/ui/data-table', () => ({
    DataTableLayout: {
        props: ['totalItems', 'onPageSizeChange'],
        template:
            '<div data-testid="friend-log-layout">' +
            '<slot name="toolbar" />' +
            '<button data-testid="page-size-50" @click="onPageSizeChange?.(50)">page-size</button>' +
            '<span data-testid="total-items">{{ totalItems }}</span>' +
            '</div>'
    }
}));

vi.mock('../../../components/ui/select', () => ({
    Select: {
        emits: ['update:modelValue'],
        template:
            '<div><button data-testid="set-type-filter" @click="$emit(\'update:modelValue\', [\'Friend\'])">set-filter</button><slot /></div>'
    },
    SelectContent: { template: '<div><slot /></div>' },
    SelectGroup: { template: '<div><slot /></div>' },
    SelectItem: {
        props: ['disabled', 'value'],
        template: '<div :data-item-value="value" :data-disabled="String(Boolean(disabled))"><slot /></div>'
    },
    SelectTrigger: { template: '<div><slot /></div>' },
    SelectValue: { template: '<div><slot /></div>' }
}));

vi.mock('../../../components/ui/input-group', () => ({
    InputGroupField: {
        props: ['modelValue'],
        emits: ['update:modelValue'],
        template: '<input :value="modelValue" @input="$emit(\'update:modelValue\', $event.target.value)" />'
    }
}));

vi.mock('../../../services/config', () => ({
    default: {
        setString: (...args) => mocks.configSetString(...args)
    }
}));

vi.mock('../../../services/database', () => ({
    database: {
        deleteFriendLogHistory: (...args) => mocks.deleteFriendLogHistory(...args)
    }
}));

vi.mock('../../../shared/utils', () => ({
    removeFromArray: (...args) => mocks.removeFromArray(...args)
}));

import FriendLog from '../FriendLog.vue';

describe('FriendLog.vue', () => {
    const activeWrappers = [];
    const mountFriendLog = () => {
        const w = mount(FriendLog);
        activeWrappers.push(w);
        return w;
    };

    beforeEach(() => {
        mocks.hideUnfriends.value = false;
        mocks.friendLogTable.value = {
            loading: false,
            data: [],
            filters: [{ value: [] }, { value: '' }, { value: false }]
        };
        mocks.pagination.value = {
            pageIndex: 3,
            pageSize: 10
        };
        mocks.configSetString.mockReset();
        mocks.deleteFriendLogHistory.mockReset();
        mocks.applyFriendLogFilters.mockReset();
        mocks.setFriendLogPageSize.mockReset();
        mocks.removeFromArray.mockClear();
    });

    afterEach(() => {
        while (activeWrappers.length > 0) {
            activeWrappers.pop()?.unmount();
        }
    });

    test('syncs hideUnfriends setting on mount without duplicate applyFriendLogFilters call and disables Unfriend option', () => {
        mocks.hideUnfriends.value = true;
        const wrapper = mountFriendLog();

        expect(mocks.friendLogTable.value.filters[2].value).toBe(true);
        expect(mocks.applyFriendLogFilters).not.toHaveBeenCalled();
        expect(wrapper.get('[data-item-value="Unfriend"]').attributes('data-disabled')).toBe('true');
        expect(mocks.setFriendLogPageSize).toHaveBeenCalledWith(10);
    });

    test('filters and sorts friend log data', () => {
        mocks.friendLogTable.value.data = [
            {
                rowId: 1,
                type: 'Friend',
                displayName: 'Alice',
                created_at: '2026-03-08T00:00:00.000Z'
            },
            {
                rowId: 2,
                type: 'Friend',
                displayName: 'Bob',
                created_at: '2026-03-09T00:00:00.000Z'
            },
            {
                rowId: 3,
                type: 'Unfriend',
                displayName: 'Alice2',
                created_at: '2026-03-10T00:00:00.000Z'
            }
        ];
        mocks.friendLogTable.value.filters = [{ value: ['Friend'] }, { value: 'ali' }, { value: true }];
        const wrapper = mountFriendLog();

        expect(wrapper.vm.friendLogDisplayData).toEqual([
            {
                rowId: 1,
                type: 'Friend',
                displayName: 'Alice',
                created_at: '2026-03-08T00:00:00.000Z'
            }
        ]);
    });

    test('updates type filter, resets pagination to page 1, persists filter selection, and re-applies backend filters', async () => {
        const wrapper = mountFriendLog();
        expect(mocks.pagination.value.pageIndex).toBe(3);

        await wrapper.get('[data-testid="set-type-filter"]').trigger('click');

        expect(mocks.friendLogTable.value.filters[0].value).toEqual(['Friend']);
        expect(mocks.configSetString).toHaveBeenCalledWith('VRCX_friendLogTableFilters', JSON.stringify(['Friend']));
        expect(mocks.pagination.value.pageIndex).toBe(0);
        expect(mocks.applyFriendLogFilters).toHaveBeenCalledTimes(1);
    });

    test('re-applies backend filters and resets page index when hideUnfriends toggles', async () => {
        const wrapper = mountFriendLog();
        expect(mocks.applyFriendLogFilters).not.toHaveBeenCalled();

        mocks.hideUnfriends.value = true;
        await wrapper.vm.$nextTick();

        expect(mocks.friendLogTable.value.filters[2].value).toBe(true);
        expect(mocks.pagination.value.pageIndex).toBe(0);
        expect(mocks.applyFriendLogFilters).toHaveBeenCalledTimes(1);
    });

    test('resets page index without duplicate applyFriendLogFilters call when store watcher already synced filters[2]', async () => {
        const wrapper = mountFriendLog();
        expect(mocks.pagination.value.pageIndex).toBe(3);

        // Simulate store watcher updating filters[2].value before component watcher runs
        mocks.friendLogTable.value.filters[2].value = true;
        mocks.hideUnfriends.value = true;
        await wrapper.vm.$nextTick();

        expect(mocks.pagination.value.pageIndex).toBe(0);
        expect(mocks.applyFriendLogFilters).not.toHaveBeenCalled();
    });

    test('deletes friend log row and writes to database', () => {
        const row = { rowId: 55 };
        mocks.friendLogTable.value.data = [row];
        const wrapper = mountFriendLog();

        wrapper.vm.deleteFriendLog(row);

        expect(mocks.removeFromArray).toHaveBeenCalledWith(mocks.friendLogTable.value.data, row);
        expect(mocks.deleteFriendLogHistory).toHaveBeenCalledWith(row);
    });

    test('resets page index and notifies store when page size changes', async () => {
        mocks.friendLogTable.value.pageSize = 10;
        const wrapper = mountFriendLog();
        mocks.setFriendLogPageSize.mockClear();

        await wrapper.get('[data-testid="page-size-50"]').trigger('click');

        expect(mocks.pagination.value).toEqual({
            pageIndex: 0,
            pageSize: 50
        });
        expect(mocks.setFriendLogPageSize).toHaveBeenCalledWith(50);
    });
});
