<template>
    <template v-if="watchState.isLoggedIn">
        <LookbookLayout v-if="themeMode === 'lookbook'" />
        <ArchiveLayout v-else-if="themeMode === 'archive'" />
        <div v-else class="flex flex-col flex-1 h-full min-h-0 min-w-0 overflow-hidden">
            <SidebarProvider
                :open="sidebarOpen"
                :width="navWidth"
                :width-icon="48"
                class="relative flex-1 h-full min-w-0 min-h-0"
                @update:open="handleSidebarOpenChange">
                <NavMenu />

                <div
                    v-show="sidebarOpen"
                    class="hidden min-[769px]:block absolute top-0 bottom-0 z-30 w-1 cursor-ew-resize select-none"
                    :style="{ left: 'var(--sidebar-width)' }"
                    @pointerdown.prevent="startNavResize" />

                <SidebarInset class="min-w-0 bg-sidebar">
                    <div
                        v-if="isWeb"
                        class="flex min-[769px]:hidden items-center justify-between gap-2 h-10 px-2 border-b border-border bg-sidebar shrink-0">
                        <div class="flex items-center gap-2 min-w-0">
                            <SidebarTrigger class="shrink-0" />
                            <span class="text-xs font-semibold truncate">{{ t('cloud_hub.mobile_title') }}</span>
                        </div>
                        <div class="flex items-center gap-1.5 shrink-0">
                            <Button
                                v-if="isSideBarTabShow"
                                variant="ghost"
                                size="sm"
                                class="h-7 px-2 text-xs"
                                @click="toggleMobileFriendsAside">
                                {{
                                    (isMobileViewport ? !mobileFriendsOpen : isAsideCollapsedStatic)
                                        ? t('cloud_hub.mobile_friends')
                                        : t('cloud_hub.mobile_hide')
                                }}
                            </Button>
                            <Button
                                variant="outline"
                                size="sm"
                                class="h-7 px-2 text-xs"
                                @click="cloudState.hubDialogOpen = true">
                                {{ t('cloud_hub.short_label') }}
                            </Button>
                        </div>
                    </div>
                    <div
                        v-if="isWeb && cloudState.storageDegraded.active && !cloudState.storageDegraded.dismissed"
                        class="flex flex-wrap items-center justify-between gap-2 px-3 py-1.5 text-xs border-b border-amber-500/40 bg-amber-500/10 text-amber-800 dark:text-amber-200 shrink-0">
                        <span class="min-w-0 truncate">
                            {{
                                cloudState.storageDegraded.reason === 'external_db_unavailable'
                                    ? t('cloud_hub.storage_degraded.banner_mysql_down')
                                    : t('cloud_hub.storage_degraded.banner_full')
                            }}
                        </span>
                        <div class="flex items-center gap-1.5 shrink-0">
                            <Button
                                size="sm"
                                variant="outline"
                                class="h-6 px-2 text-[11px]"
                                @click="router.push({ name: 'settings', query: { tab: 'storage' } })">
                                {{ t('cloud_hub.storage_degraded.open_storage_btn') }}
                            </Button>
                            <Button
                                size="sm"
                                variant="ghost"
                                class="h-6 w-6 p-0 text-xs"
                                :aria-label="t('cloud_hub.storage_degraded.dismiss_btn')"
                                @click="cloudState.storageDegraded.dismissed = true">
                                ×
                            </Button>
                        </div>
                    </div>
                    <ResizablePanelGroup
                        direction="horizontal"
                        auto-save-id="vrcx-main-layout-right-sidebar"
                        :storage="asideLayoutStorage"
                        :class="[
                            'group/main-layout flex-1 h-full min-w-0',
                            { 'aside-collapsed': isAsideCollapsedStatic }
                        ]"
                        @layout="handleLayout">
                        <template #default="{ layout }">
                            <ResizablePanel :default-size="isWeb && isMobileViewport ? 100 : mainDefaultSize" :order="1">
                                <RouterView v-slot="{ Component }">
                                    <KeepAlive exclude="ChartsInstance, ChartsMutual">
                                        <component :is="Component" />
                                    </KeepAlive>
                                </RouterView>
                            </ResizablePanel>

                            <ResizableHandle v-if="!(isWeb && isMobileViewport)" class="z-20 opacity-0"></ResizableHandle>
                            <ResizablePanel
                                v-if="!(isWeb && isMobileViewport)"
                                ref="asidePanelRef"
                                :default-size="asideDefaultSize"
                                :min-size="asideMinSize"
                                :collapsed-size="0"
                                collapsible
                                :order="2"
                                :style="{ maxWidth: `${asideMaxPx}px` }">
                                <Sidebar></Sidebar>
                            </ResizablePanel>
                        </template>
                    </ResizablePanelGroup>
                    <div
                        v-if="isWeb && isMobileViewport && isSideBarTabShow && mobileFriendsOpen"
                        class="fixed inset-0 z-40 flex justify-end bg-black/50"
                        @click.self="mobileFriendsOpen = false">
                        <div class="flex h-full w-[min(85vw,340px)] max-w-full flex-col bg-sidebar border-l border-border shadow-xl">
                            <Sidebar></Sidebar>
                        </div>
                    </div>
                    <TooltipWrapper
                        v-if="showAsideExpandButton && !(isWeb && isMobileViewport)"
                        side="left"
                        :content="t('nav_tooltip.expand_sidebar')">
                        <Button
                            variant="outline"
                            size="icon-sm"
                            class="absolute right-0 top-1/2 z-30 -translate-y-1/2 rounded-r-none"
                            :aria-label="t('nav_tooltip.expand_sidebar')"
                            @click="asidePanelRef?.expand()">
                            <ChevronLeft />
                        </Button>
                    </TooltipWrapper>
                </SidebarInset>
            </SidebarProvider>
            <StatusBar />
        </div>

        <!-- ## Dialogs ## -->
        <MainDialogContainer />
        <InviteGroupDialog />
        <GroupEditDialog />
        <GroupEventEditDialog />
        <FullscreenImagePreview />
        <LaunchDialog />
        <LaunchOptionsDialog />
        <FriendImportDialog />
        <WorldImportDialog />
        <AvatarImportDialog />
        <ChooseFavoriteGroupDialog />
        <VRChatConfigDialog />
        <PrimaryPasswordDialog />
        <SendBoopDialog />
        <InventoryBundleDialog />
        <FreeStoreItemDialog />
        <ModerationReportDialog />
        <GlobalToolsDialogs />
        <ChangelogDialog />
        <WhatsNewDialog />
        <SpotlightDialog />
    </template>
</template>

<script setup>
    import { computed, defineAsyncComponent, nextTick, onMounted, onUnmounted, ref, watch } from 'vue';
    import { storeToRefs } from 'pinia';
    import { useRouter } from 'vue-router';
    import { useI18n } from 'vue-i18n';
    import { ChevronLeft } from 'lucide-vue-next';

    import { Button } from '../../components/ui/button';
    import { ResizableHandle, ResizablePanel, ResizablePanelGroup } from '../../components/ui/resizable';
    import { SidebarInset, SidebarProvider, SidebarTrigger } from '../../components/ui/sidebar';
    import { useAppearanceSettingsStore } from '../../stores';
    import { useMainLayoutResizable } from '../../composables/useMainLayoutResizable';
    import { watchState } from '../../services/watchState';
    import { cloudState } from '../../ipc-web/cloudState';

    import AvatarImportDialog from '../Favorites/dialogs/AvatarImportDialog.vue';
    import ChangelogDialog from '../Settings/dialogs/ChangelogDialog.vue';
    import ChooseFavoriteGroupDialog from '../../components/dialogs/ChooseFavoriteGroupDialog.vue';
    import FreeStoreItemDialog from '../../components/dialogs/FreeStoreItemDialog.vue';
    import FriendImportDialog from '../Favorites/dialogs/FriendImportDialog.vue';
    import FullscreenImagePreview from '../../components/FullscreenImagePreview.vue';
    import GlobalToolsDialogs from '../Tools/components/GlobalToolsDialogs.vue';
    import GroupEditDialog from '../../components/dialogs/GroupDialog/GroupEditDialog.vue';
    import GroupEventEditDialog from '../../components/dialogs/GroupDialog/GroupEventEditDialog.vue';
    import InventoryBundleDialog from '../../components/dialogs/InventoryBundleDialog.vue';
    import InviteGroupDialog from '../../components/dialogs/InviteGroupDialog.vue';
    import LaunchDialog from '../../components/dialogs/LaunchDialog.vue';
    import LaunchOptionsDialog from '../Settings/dialogs/LaunchOptionsDialog.vue';
    import MainDialogContainer from '../../components/dialogs/MainDialogContainer.vue';
    import ModerationReportDialog from '../../components/dialogs/ModerationReportDialog.vue';
    import NavMenu from '../../components/nav-menu/NavMenu.vue';
    import PrimaryPasswordDialog from '../Settings/dialogs/PrimaryPasswordDialog.vue';
    import SendBoopDialog from '../../components/dialogs/SendBoopDialog.vue';
    import Sidebar from '../Sidebar/Sidebar.vue';
    import StatusBar from '../../components/StatusBar.vue';
    import VRChatConfigDialog from '../Settings/dialogs/VRChatConfigDialog.vue';
    import WorldImportDialog from '../Favorites/dialogs/WorldImportDialog.vue';
    import WhatsNewDialog from '../../components/onboarding/WhatsNewDialog.vue';
    import SpotlightDialog from '../../components/onboarding/SpotlightDialog.vue';

    import { isChunkLoadError, recoverFromChunkLoadError } from '../../plugins/router';

    function createThemeLayoutAsync(loader) {
        return defineAsyncComponent({
            loader,
            onError(error, _retry, fail) {
                if (isChunkLoadError(error)) {
                    recoverFromChunkLoadError();
                }
                fail();
            }
        });
    }

    const ArchiveLayout = createThemeLayoutAsync(() => import('./ArchiveLayout.vue'));
    const LookbookLayout = createThemeLayoutAsync(() => import('./LookbookLayout.vue'));

    const router = useRouter();
    const { t } = useI18n();

    const appearanceSettingsStore = useAppearanceSettingsStore();
    const { navWidth, isNavCollapsed, themeMode } = storeToRefs(appearanceSettingsStore);

    const sidebarOpen = computed(() => !isNavCollapsed.value);

    const handleSidebarOpenChange = (open) => {
        appearanceSettingsStore.setNavCollapsed(!open);
    };

    let isResizingNav = false;
    let cleanupNavResize = null;

    const startNavResize = (event) => {
        if (!sidebarOpen.value) {
            return;
        }

        isResizingNav = true;
        const prevUserSelect = document.body.style.userSelect;
        const prevCursor = document.body.style.cursor;
        document.body.style.userSelect = 'none';
        document.body.style.cursor = 'col-resize';

        const handleMove = (e) => {
            if (!isResizingNav) {
                return;
            }
            appearanceSettingsStore.setNavWidth(e.clientX);
        };

        const handleUp = () => {
            isResizingNav = false;
            document.body.style.userSelect = prevUserSelect;
            document.body.style.cursor = prevCursor;
            window.removeEventListener('pointermove', handleMove);
            window.removeEventListener('pointerup', handleUp);
            cleanupNavResize = null;
        };

        window.addEventListener('pointermove', handleMove);
        window.addEventListener('pointerup', handleUp);
        cleanupNavResize = handleUp;
        appearanceSettingsStore.setNavWidth(event.clientX);
    };

    onUnmounted(() => {
        cleanupNavResize?.();
    });

    const {
        asideDefaultSize,
        asideMinSize,
        asideMaxPx,
        mainDefaultSize,
        handleLayout,
        isAsideCollapsedStatic,
        isSideBarTabShow
    } = useMainLayoutResizable();

    const asidePanelRef = ref(null);
    const showAsideExpandButton = computed(() => isSideBarTabShow.value && isAsideCollapsedStatic.value);
    let restoreAsideAfterHiddenRoute = false;

    const isWeb = typeof WEB !== 'undefined' && WEB;
    const isMobileViewport = ref(typeof window !== 'undefined' && window.innerWidth <= 768);
    const mobileFriendsOpen = ref(false);

    const asideLayoutStorage = {
        getItem: (name) => localStorage.getItem(name),
        setItem: (name, value) => {
            if (isSideBarTabShow.value && !(isWeb && isMobileViewport.value)) {
                localStorage.setItem(name, value);
            }
        }
    };

    watch(isSideBarTabShow, async (show) => {
        if (!show) {
            mobileFriendsOpen.value = false;
            restoreAsideAfterHiddenRoute = asidePanelRef.value?.isCollapsed === false;
        }

        await nextTick();
        if (show) {
            if (restoreAsideAfterHiddenRoute && !(isWeb && isMobileViewport.value)) {
                asidePanelRef.value?.expand();
            }
        } else {
            asidePanelRef.value?.collapse();
        }
    });

    function updateMobileViewport() {
        const nextMobile = typeof window !== 'undefined' && window.innerWidth <= 768;
        isMobileViewport.value = nextMobile;
        if (!nextMobile) {
            mobileFriendsOpen.value = false;
        }
    }

    function toggleMobileFriendsAside() {
        if (isWeb && isMobileViewport.value) {
            mobileFriendsOpen.value = !mobileFriendsOpen.value;
            return;
        }
        if (!asidePanelRef.value) return;
        if (asidePanelRef.value.isCollapsed) {
            asidePanelRef.value.expand();
        } else {
            asidePanelRef.value.collapse();
        }
    }

    onMounted(() => {
        updateMobileViewport();
        if (isWeb && typeof window !== 'undefined') {
            window.addEventListener('resize', updateMobileViewport);
        }
    });

    onUnmounted(() => {
        if (isWeb && typeof window !== 'undefined') {
            window.removeEventListener('resize', updateMobileViewport);
        }
    });

    watch(
        () => watchState.isLoggedIn,
        (isLoggedIn) => {
            if (!isLoggedIn) {
                router.replace({ name: 'login' });
            }
        },
        { immediate: true }
    );
</script>
