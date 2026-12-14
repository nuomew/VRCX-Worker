<template>
    <div class="x-container x-container--auto-height" ref="playerListRef">
        <div class="flex h-full min-h-0 flex-col overflow-y-auto overflow-x-hidden">
            <div v-if="historyRoom" class="mb-1 text-sm text-muted-foreground">
                {{ t('view.player_list.last_room') }} · {{ formatDateFilter(historyRoom.created_at, 'long') }}
            </div>
            <div
                v-if="currentInstanceWorld.ref.id && (!isWeb || lastLocation.location || historyRoom)"
                ref="playerListHeaderRef"
                style="display: flex; min-height: 120px; overflow-x: auto"
                class="mb-7">
                <img
                    v-if="!worldImageError && currentInstanceWorld.ref.thumbnailImageUrl"
                    :src="currentInstanceWorld.ref.thumbnailImageUrl"
                    class="cursor-pointer"
                    style="flex: none; width: 160px; height: 120px; border-radius: var(--radius-md)"
                    @click="showFullscreenImageDialog(currentInstanceWorld.ref.imageUrl)"
                    @error="worldImageError = true"
                    loading="lazy" />
                <div
                    v-else
                    class="flex items-center justify-center bg-muted"
                    style="flex: none; width: 160px; height: 120px; border-radius: var(--radius-md)">
                    <Image class="size-8 text-muted-foreground" />
                </div>
                <div class="ml-2" style="display: flex; flex-direction: column; min-width: 320px; width: 100%">
                    <div class="flex items-center">
                        <span
                            class="cursor-pointer"
                            style="
                                font-weight: bold;
                                overflow: hidden;
                                text-overflow: ellipsis;
                                display: -webkit-box;
                                -webkit-box-orient: vertical;
                                line-clamp: 1;
                            "
                            @click="showWorldDialog(currentInstanceWorld.ref.id)">
                            <Home
                                v-if="
                                    currentUser.$homeLocation &&
                                    currentUser.$homeLocation.worldId === currentInstanceWorld.ref.id
                                "
                                class="inline-block" />
                            {{ currentInstanceWorld.ref.name || currentInstanceWorld.ref.id }}
                        </span>
                    </div>
                    <div>
                        <span
                            class="cursor-pointer x-grey font-mono"
                            @click="showUserDialog(currentInstanceWorld.ref.authorId)"
                            v-text="currentInstanceWorld.ref.authorName || currentInstanceWorld.ref.authorId"></span>
                    </div>
                    <div class="mt-1.5">
                        <Badge class="mr-1.5" v-if="currentInstanceWorld.ref.$isLabs" variant="outline">
                            {{ t('dialog.world.tags.labs') }}
                        </Badge>
                        <Badge
                            class="mr-1.5"
                            v-else-if="currentInstanceWorld.ref.releaseStatus === 'public'"
                            variant="outline">
                            {{ t('dialog.world.tags.public') }}
                        </Badge>
                        <Badge
                            class="mr-1.5"
                            v-else-if="currentInstanceWorld.ref.releaseStatus === 'private'"
                            variant="outline">
                            {{ t('dialog.world.tags.private') }}
                        </Badge>
                        <TooltipWrapper v-if="currentInstanceWorld.isPC" side="top" content="PC">
                            <Badge class="text-platform-pc border-platform-pc! mr-1.5" variant="outline"
                                ><Monitor class="h-4 w-4" />
                                <span
                                    v-if="currentInstanceWorld.fileAnalysis.standalonewindows?._fileSize"
                                    class="x-grey text-platform-pc border-l-[0.8px] border-solid ml-1.5 pl-1.5 pb-px"
                                    >{{ currentInstanceWorld.fileAnalysis.standalonewindows._fileSize }}</span
                                >
                            </Badge>
                        </TooltipWrapper>
                        <TooltipWrapper v-if="currentInstanceWorld.isQuest" side="top" content="Android">
                            <Badge class="text-platform-quest border-platform-quest! mr-1.5" variant="outline"
                                ><Smartphone class="h-4 w-4" />
                                <span
                                    v-if="currentInstanceWorld.fileAnalysis.android?._fileSize"
                                    class="x-grey text-platform-quest border-l-[0.8px] border-solid ml-1.5 pl-1.5 pb-px"
                                    >{{ currentInstanceWorld.fileAnalysis.android._fileSize }}</span
                                >
                            </Badge>
                        </TooltipWrapper>
                        <TooltipWrapper v-if="currentInstanceWorld.isIos" side="top" content="iOS">
                            <Badge class="text-platform-ios border-platform-ios mr-1.5" variant="outline"
                                ><Apple class="h-4 w-4 text-platform-ios" />
                                <span
                                    v-if="currentInstanceWorld.fileAnalysis.ios?._fileSize"
                                    class="x-grey text-platform-ios border-platform-ios border-l-[0.8px] border-solid ml-1.5 pl-1.5 pb-px"
                                    >{{ currentInstanceWorld.fileAnalysis.ios._fileSize }}</span
                                >
                            </Badge>
                        </TooltipWrapper>
                        <Badge
                            class="mr-1.5 mt-1.5"
                            v-if="currentInstanceWorld.avatarScalingDisabled"
                            variant="outline">
                            {{ t('dialog.world.tags.avatar_scaling_disabled') }}
                        </Badge>
                        <Badge class="mr-1.5" v-if="currentInstanceWorld.inCache" variant="outline">
                            <span>{{ currentInstanceWorld.cacheSize }} {{ t('dialog.world.tags.cache') }}</span>
                        </Badge>
                    </div>
                    <div class="mt-1.5">
                        <LocationWorld
                            :locationobject="currentInstanceLocation"
                            :currentuserid="currentUser.id"
                            class="w-fit" />
                        <span class="ml-1.5" v-if="!historyRoom && lastLocation.playerList.size > 0">
                            {{ isWeb ? displayedPlayers.length : lastLocation.playerList.size }}
                            <template v-if="lastLocation.friendList.size > 0"
                                >({{ lastLocation.friendList.size }})</template
                            >
                            &nbsp;&horbar; <Timer v-if="lastLocation.date" :epoch="lastLocation.date" />
                        </span>
                    </div>
                    <div class="mt-1.5">
                        <span
                            v-show="currentInstanceWorld.ref.name !== currentInstanceWorld.ref.description"
                            class="inline-block max-w-full align-middle text-xs break-words"
                            v-text="currentInstanceWorld.ref.description"></span>
                    </div>
                </div>
                <div v-if="currentInstanceWorld.ref.capacity != null" class="ml-5" style="display: flex; flex-direction: column">
                    <div class="box-border flex items-center p-1.5 text-[13px] cursor-default">
                        <div class="flex-1 overflow-hidden">
                            <span class="block truncate font-medium leading-[18px]">{{
                                t('dialog.world.info.capacity')
                            }}</span>
                            <span class="block truncate text-xs"
                                >{{ commaNumber(currentInstanceWorld.ref.recommendedCapacity) }} ({{
                                    commaNumber(currentInstanceWorld.ref.capacity)
                                }})</span
                            >
                        </div>
                    </div>
                    <div class="box-border flex items-center p-1.5 text-[13px] cursor-default">
                        <div class="flex-1 overflow-hidden">
                            <span class="block truncate font-medium leading-[18px]">{{
                                t('dialog.world.info.last_updated')
                            }}</span>
                            <span class="block truncate text-xs">{{
                                formatDateFilter(
                                    currentInstanceWorld.fileAnalysis.standalonewindows?.created_at,
                                    'long'
                                )
                            }}</span>
                        </div>
                    </div>
                    <div class="box-border flex items-center p-1.5 text-[13px] cursor-default">
                        <div class="flex-1 overflow-hidden">
                            <span class="block truncate font-medium leading-[18px]">{{
                                t('dialog.world.info.created')
                            }}</span>
                            <span class="block truncate text-xs">{{
                                formatDateFilter(currentInstanceWorld.ref.created_at, 'long')
                            }}</span>
                        </div>
                    </div>
                </div>
            </div>

            <div class="mb-2" v-if="photonLoggingEnabled" ref="playerListPhotonRef">
                <PhotonEventTable @show-chatbox-blacklist="showChatboxBlacklistDialog" />
            </div>

            <div v-if="waitingForRoster" role="status" class="mb-2 text-sm text-muted-foreground">
                {{ t('view.player_list.waiting_for_roster') }}
            </div>
            <div class="current-instance-table flex min-h-0 min-w-0 flex-1">
                <DataTableLayout
                    class="[&_th]:px-2.5! [&_th]:py-0.75! [&_td]:px-2.5! [&_td]:py-0.75! [&_tr]:h-7!"
                    :table="playerListTable"
                    auto-height
                    :loading="false"
                    :show-pagination="false"
                    :on-row-click="handlePlayerListRowClick" />
            </div>
        </div>
        <ChatboxBlacklistDialog
            :chatbox-blacklist-dialog="chatboxBlacklistDialog"
            @delete-chatbox-user-blacklist="deleteChatboxUserBlacklist" />
    </div>
</template>

<script setup>
    import { computed, onActivated, onBeforeUnmount, onDeactivated, onMounted, ref, watch } from 'vue';
    import { Apple, Home, Image, Monitor, Smartphone } from 'lucide-vue-next';
    import { storeToRefs } from 'pinia';
    import { useI18n } from 'vue-i18n';

    import {
        useAppearanceSettingsStore,
        useGalleryStore,
        useGameStore,
        useInstanceStore,
        useLocationStore,
        usePhotonStore,
        useUserStore
    } from '../../stores';
    import { commaNumber, formatDateFilter, getAvailablePlatforms, parseLocation } from '../../shared/utils';
    import { worldRequest } from '../../api';
    import { Badge } from '../../components/ui/badge';
    import { DataTableLayout } from '../../components/ui/data-table';
    import { createColumns } from './columns.jsx';
    import { useVrcxVueTable } from '../../lib/table/useVrcxVueTable';

    import ChatboxBlacklistDialog from './dialogs/ChatboxBlacklistDialog.vue';
    import Timer from '../../components/Timer.vue';
    import { showUserDialog, lookupUser } from '../../coordinators/userCoordinator';
    import { showWorldDialog } from '../../coordinators/worldCoordinator';
    import { tryLoadPlayerList } from '../../coordinators/gameLogCoordinator';

    import PhotonEventTable from './components/PhotonEventTable.vue';
    import { useUserDisplay } from '../../composables/useUserDisplay';

    const { randomUserColours } = storeToRefs(useAppearanceSettingsStore());
    const { userImage } = useUserDisplay();
    const photonStore = usePhotonStore();
    const { photonLoggingEnabled, chatboxUserBlacklist } = storeToRefs(photonStore);
    const { saveChatboxUserBlacklist } = photonStore;

    const { lastLocation, previousRoom } = storeToRefs(useLocationStore());
    const {
        currentInstanceLocation: liveLocation,
        currentInstanceWorld: liveWorld,
        currentInstanceUsersData
    } = storeToRefs(useInstanceStore());
    const { currentUser } = storeToRefs(useUserStore());
    const isWeb = typeof WEB !== 'undefined' && WEB;
    const game = useGameStore();
    const showSelf = computed(() => isWeb && game.isGameRunning && !!currentUser.value?.id);
    const historyRoom = computed(() =>
        showSelf.value && !lastLocation.value.location && previousRoom.value?.accountId === currentUser.value.id
            ? previousRoom.value
            : null
    );
    const currentInstanceLocation = computed(() => {
        if (historyRoom.value) return parseLocation(historyRoom.value.location);
        const tag = lastLocation.value.location;
        if (isWeb && tag?.startsWith('wrld_') && tag !== liveLocation.value.tag) return parseLocation(tag);
        return liveLocation.value;
    });
    const previousWorld = ref(null);
    watch(
        () => historyRoom.value && currentInstanceLocation.value.worldId,
        async (worldId, _, onCleanup) => {
            previousWorld.value = null;
            if (!worldId) return;
            let cancelled = false;
            onCleanup(() => { cancelled = true; });
            const result = await worldRequest.getWorld({ worldId }).catch(() => null);
            if (!cancelled) previousWorld.value = result?.ref;
        },
        { immediate: true }
    );
    const currentInstanceWorld = computed(() => {
        const id = currentInstanceLocation.value.worldId;
        if (!historyRoom.value && (!isWeb || !id || liveWorld.value.ref.id === id)) return liveWorld.value;
        const world = historyRoom.value && previousWorld.value?.id === id
            ? previousWorld.value
            : { id, name: historyRoom.value?.worldName || lastLocation.value.name };
        return { ref: world, fileAnalysis: {}, ...getAvailablePlatforms(world.unityPackages || []) };
    });

    const worldImageError = ref(false);

    watch(
        () => currentInstanceWorld.value?.ref?.id,
        () => {
            worldImageError.value = false;
        }
    );
    const { getCurrentInstanceUserList } = useInstanceStore();
    const { showFullscreenImageDialog } = useGalleryStore();
    const playerListRef = ref(null);
    const playerListHeaderRef = ref(null);
    const playerListPhotonRef = ref(null);

    const { t } = useI18n();

    const chatboxBlacklistDialog = ref({
        visible: false,
        loading: false
    });

    function showChatboxBlacklistDialog() {
        const D = chatboxBlacklistDialog.value;
        D.visible = true;
    }

    /**
     * @param val
     */
    function selectCurrentInstanceRow(val) {
        if (val === null) {
            return;
        }
        const ref = val.ref;
        if (ref.id) {
            showUserDialog(ref.id);
        } else {
            lookupUser(ref);
        }
    }

    /**
     * @param userId
     */
    async function deleteChatboxUserBlacklist(userId) {
        chatboxUserBlacklist.value.delete(userId);
        await saveChatboxUserBlacklist();
        getCurrentInstanceUserList();
    }

    /**
     * @param user
     */
    async function addChatboxUserBlacklist(user) {
        chatboxUserBlacklist.value.set(user.id, user.displayName);
        await saveChatboxUserBlacklist();
        getCurrentInstanceUserList();
    }

    /**
     * @param a
     * @param b
     * @param field
     */
    function sortAlphabetically(a, b, field) {
        if (!a[field] || !b[field]) return 0;
        return a[field].toLowerCase().localeCompare(b[field].toLowerCase());
    }

    const playerListColumns = computed(() =>
        createColumns({
            randomUserColours,
            chatboxUserBlacklist,
            onBlockChatbox: addChatboxUserBlacklist,
            onUnblockChatbox: deleteChatboxUserBlacklist,
            sortAlphabetically,
            userImage
        })
    );

    const waitingForRoster = computed(
        () => showSelf.value && (!lastLocation.value.location || !lastLocation.value.playerList.size)
    );
    const displayedPlayers = computed(() => {
        const rows = currentInstanceUsersData.value;
        if (!showSelf.value) return rows;
        const self = currentUser.value;
        const confirmed = waitingForRoster.value ? [] : rows;
        if (confirmed.some((row) => row.ref?.id ? row.ref.id === self.id : row.displayName === self.displayName)) {
            return confirmed;
        }
        // Keep the provisional row local to this view. It must never generate a join or leave.
        const timer = waitingForRoster.value ? game.cloudVrcStartedAt : 0;
        return [{ ref: self, displayName: self.displayName, timer }, ...confirmed];
    });

    const { table: playerListTable } = useVrcxVueTable({
        persistKey: 'playerList',
        get data() {
            return displayedPlayers.value;
        },
        columns: playerListColumns,
        enablePagination: false,
        getRowId: (row) => `${row?.ref?.id ?? ''}:${row?.displayName ?? ''}`
    });

    watch(
        playerListColumns,
        (next) => {
            playerListTable.setOptions((prev) => ({
                ...prev,
                columns: next
            }));
        },
        { immediate: true }
    );

    watch(
        photonLoggingEnabled,
        (enabled) => {
            const column = playerListTable?.getColumn?.('photonId');
            if (!column) {
                return;
            }
            column.toggleVisibility(Boolean(enabled));
        },
        { immediate: true }
    );

    const playerListTotalItems = computed(() => playerListTable.getRowModel().rows.length);

    const handlePlayerListRowClick = (row) => {
        selectCurrentInstanceRow(row?.original ?? null);
    };

    let webPlayerListRefreshTimer = null;

    function refreshVisibleRoom() {
        if (document.visibilityState === 'visible') tryLoadPlayerList();
    }

    function startWebPlayerListRefresh() {
        if (!isWeb) return;
        stopWebPlayerListRefresh();
        document.addEventListener('visibilitychange', refreshVisibleRoom);
        webPlayerListRefreshTimer = setInterval(refreshVisibleRoom, 30_000);
    }

    function stopWebPlayerListRefresh() {
        if (webPlayerListRefreshTimer !== null) {
            document.removeEventListener('visibilitychange', refreshVisibleRoom);
            clearInterval(webPlayerListRefreshTimer);
            webPlayerListRefreshTimer = null;
        }
    }

    onMounted(() => {
        getCurrentInstanceUserList();
        if (isWeb) {
            tryLoadPlayerList();
            startWebPlayerListRefresh();
        }
    });

    onActivated(() => {
        getCurrentInstanceUserList();
        if (isWeb) {
            tryLoadPlayerList();
            startWebPlayerListRefresh();
        }
    });

    onDeactivated(() => {
        stopWebPlayerListRefresh();
    });

    onBeforeUnmount(() => {
        stopWebPlayerListRefresh();
    });
</script>
