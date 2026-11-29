<template>
    <div class="x-container x-container--auto-height" ref="friendLogRef">
        <DataTableLayout
            :table="table"
            :loading="friendLogTable.loading"
            auto-height
            :page-sizes="pageSizes"
            :total-items="totalItems"
            :on-page-size-change="handlePageSizeChange"
            :can-load-more="friendLogTable.hasMore"
            :loading-more="friendLogTable.loadingMore"
            :on-load-more="loadMoreFriendLogHistory"
            :history-date-nav="friendLogDateNav">
            <template #toolbar>
                <div class="mt-0 mx-0 mb-2" style="display: flex; align-items: center">
                    <Select
                        multiple
                        :model-value="
                            Array.isArray(friendLogTable.filters?.[0]?.value) ? friendLogTable.filters[0].value : []
                        "
                        @update:modelValue="handleFriendLogFilterChange">
                        <SelectTrigger class="w-full" style="flex: 1">
                            <SelectValue :placeholder="t('view.friend_log.filter_placeholder')" />
                        </SelectTrigger>
                        <SelectContent>
                            <SelectGroup>
                                <SelectItem
                                    v-for="type in [
                                        'Friend',
                                        'Unfriend',
                                        'FriendRequest',
                                        'CancelFriendRequest',
                                        'DisplayName',
                                        'TrustLevel'
                                    ]"
                                    :key="type"
                                    :disabled="type === 'Unfriend' && Boolean(hideUnfriends)"
                                    :value="type">
                                    {{ t('view.friend_log.filters.' + type) }}
                                </SelectItem>
                            </SelectGroup>
                        </SelectContent>
                    </Select>
                    <InputGroupField
                        class="ml-2"
                        v-model="friendLogTable.filters[1].value"
                        :placeholder="t('view.friend_log.search_placeholder')"
                        style="flex: 0.4" />
                </div>
            </template>
        </DataTableLayout>
    </div>
</template>

<script setup>
    import { computed, ref, watch } from 'vue';
    import { storeToRefs } from 'pinia';
    import { useI18n } from 'vue-i18n';

    import dayjs from 'dayjs';

    import {
        Select,
        SelectContent,
        SelectGroup,
        SelectItem,
        SelectTrigger,
        SelectValue
    } from '../../components/ui/select';
    import { useAppearanceSettingsStore, useFriendStore, useModalStore, useVrcxStore } from '../../stores';
    import { DataTableLayout } from '../../components/ui/data-table';
    import { InputGroupField } from '../../components/ui/input-group';
    import { createColumns } from './columns.jsx';
    import { database } from '../../services/database';
    import { removeFromArray } from '../../shared/utils';
    import { useVrcxVueTable } from '../../lib/table/useVrcxVueTable';

    import configRepository from '../../services/config';

    const appearanceSettingsStore = useAppearanceSettingsStore();
    const vrcxStore = useVrcxStore();
    const modalStore = useModalStore();
    const { hideUnfriends } = storeToRefs(appearanceSettingsStore);
    const friendStore = useFriendStore();
    const { friendLogTable } = storeToRefs(friendStore);
    const { loadMoreFriendLogHistory, friendLogDateNav } = friendStore;

    const friendLogRef = ref(null);

    const friendLogDisplayData = computed(() => {
        const data = friendLogTable.value.data;
        const typeFilter = friendLogTable.value.filters?.[0]?.value ?? [];
        const searchFilter = friendLogTable.value.filters?.[1]?.value ?? '';
        const hideUnfriendsFilter = friendLogTable.value.filters?.[2]?.value;
        const typeSet = Array.isArray(typeFilter)
            ? new Set(typeFilter.map((value) => String(value).toLowerCase()))
            : null;
        const searchValue = String(searchFilter).trim().toLowerCase();

        const filtered = data.filter((row) => {
            if (hideUnfriendsFilter && row.type === 'Unfriend') {
                return false;
            }
            if (typeSet && typeSet.size > 0) {
                const rowType = String(row.type ?? '').toLowerCase();
                if (!typeSet.has(rowType)) {
                    return false;
                }
            }
            if (searchValue) {
                const displayName = row.displayName;
                if (
                    displayName === undefined ||
                    displayName === null ||
                    !String(displayName).toLowerCase().includes(searchValue)
                ) {
                    return false;
                }
            }
            return true;
        });

        return filtered.slice().sort((a, b) => {
            const aTime = typeof a?.created_at === 'string' ? a.created_at : '';
            const bTime = typeof b?.created_at === 'string' ? b.created_at : '';
            const aTs = dayjs(aTime).valueOf();
            const bTs = dayjs(bTime).valueOf();
            if (Number.isFinite(aTs) && Number.isFinite(bTs) && aTs !== bTs) {
                return bTs - aTs;
            }

            const aId = typeof a?.rowId === 'number' ? a.rowId : 0;
            const bId = typeof b?.rowId === 'number' ? b.rowId : 0;
            return bId - aId;
        });
    });

    const { t } = useI18n();
    function saveTableFilters() {
        configRepository.setString('VRCX_friendLogTableFilters', JSON.stringify(friendLogTable.value.filters[0].value));
    }
    /**
     * @param value
     */
    function handleFriendLogFilterChange(value) {
        friendLogTable.value.filters[0].value = Array.isArray(value) ? value : [];
        saveTableFilters();
        if (pagination.value && pagination.value.pageIndex !== 0) {
            pagination.value = {
                ...pagination.value,
                pageIndex: 0
            };
        }
        if (typeof friendStore.applyFriendLogFilters === 'function') {
            friendStore.applyFriendLogFilters();
        }
    }
    /**
     * @param row
     */
    function deleteFriendLogPrompt(row) {
        modalStore
            .confirm({
                description: t('confirm.delete_log'),
                title: 'Confirm'
            })
            .then(({ ok }) => ok && deleteFriendLog(row))
            .catch(() => {});
    }
    /**
     * @param row
     */
    function deleteFriendLog(row) {
        removeFromArray(friendLogTable.value.data, row);
        database.deleteFriendLogHistory(row);
    }

    const columns = createColumns({
        onDelete: deleteFriendLog,
        onDeletePrompt: deleteFriendLogPrompt
    });

    const pageSizes = computed(() => appearanceSettingsStore.tablePageSizes);

    const { table, pagination } = useVrcxVueTable({
        persistKey: 'friendLog',
        get data() {
            return friendLogDisplayData.value;
        },
        columns,
        getRowId: (row) => `${row.type}:${row.rowId ?? row.userId ?? row.created_at ?? ''}`,
        initialSorting: [],
        initialPagination: {
            pageIndex: 0,
            pageSize: appearanceSettingsStore.tablePageSize
        },
        tableOptions: {
            autoResetPageIndex: false
        }
    });

    const initialPageSize = Number(pagination.value?.pageSize);
    if (
        friendLogTable.value &&
        Number.isFinite(initialPageSize) &&
        initialPageSize > 0 &&
        friendLogTable.value.pageSize !== initialPageSize
    ) {
        if (typeof friendStore.setFriendLogPageSize === 'function') {
            friendStore.setFriendLogPageSize(initialPageSize);
        } else {
            friendLogTable.value.pageSize = initialPageSize;
        }
    }

    let hideUnfriendsWatchReady = false;
    watch(
        () => hideUnfriends.value,
        (newValue) => {
            const next = Boolean(newValue);
            const changed = friendLogTable.value.filters[2].value !== next;
            friendLogTable.value.filters[2].value = next;
            if (hideUnfriendsWatchReady) {
                if (pagination.value && pagination.value.pageIndex !== 0) {
                    pagination.value = {
                        ...pagination.value,
                        pageIndex: 0
                    };
                }
                if (changed && typeof friendStore.applyFriendLogFilters === 'function') {
                    friendStore.applyFriendLogFilters();
                }
            }
            hideUnfriendsWatchReady = true;
        },
        { immediate: true }
    );

    const totalItems = computed(() => {
        return table.getFilteredRowModel().rows.length;
    });

    const handlePageSizeChange = (size) => {
        const prevSize = pagination.value?.pageSize;
        pagination.value = {
            ...pagination.value,
            pageIndex: 0,
            pageSize: size
        };
        if (size !== prevSize) {
            if (typeof friendStore.setFriendLogPageSize === 'function') {
                friendStore.setFriendLogPageSize(size);
            } else if (friendLogTable.value) {
                friendLogTable.value.pageSize = size;
            }
        }
    };
</script>
