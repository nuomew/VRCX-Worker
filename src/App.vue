<template>
    <TooltipProvider>
        <MacOSTitleBar v-if="!isWeb"></MacOSTitleBar>

        <div
            id="x-app"
            class="flex w-screen h-screen overflow-hidden cursor-default [&>.x-container]:pt-[15px]"
            :class="{ 'pt-7': isMacOS }">
            <RouterView></RouterView>
            <Toaster position="top-center" :theme="theme"></Toaster>

            <AlertDialogModal></AlertDialogModal>
            <OpenExternalLinkDialog></OpenExternalLinkDialog>
            <PromptDialogModal></PromptDialogModal>
            <OtpDialogModal></OtpDialogModal>
            <DatabaseUpgradeDialog></DatabaseUpgradeDialog>

            <VRCXUpdateDialog></VRCXUpdateDialog>
            <CloudGateAndHub v-if="isWeb"></CloudGateAndHub>
        </div>
        <div id="x-dialog-portal" class="x-dialog-portal"></div>
    </TooltipProvider>
</template>

<script setup>
    import { computed, defineAsyncComponent, onBeforeMount, onMounted, onUnmounted } from 'vue';

    import { addGameLogEvent, getGameLogTable, tryLoadPlayerList } from './coordinators/gameLogCoordinator';
    import { getAllUserMemos } from './coordinators/memoCoordinator';
    import {
        getLocalAvatarFavorites,
        getLocalFriendFavorites,
        getLocalWorldFavorites
    } from './coordinators/favoriteCoordinator';
    import {
        runCheckVRChatDebugLoggingFlow,
        runUpdateCloudGameStartTimesFlow,
        runUpdateIsGameRunningFlow,
        runUpdateIsHmdAfkFlow
    } from './coordinators/gameCoordinator';
    import { watchState } from './services/watchState';
    import { onBootstrapBackgroundRefreshed } from './ipc-web/bootstrapCache';
    import { cloudState } from './ipc-web/cloudState';
    import { syncUiFromBootstrap } from './plugins/ui';
    import { Toaster } from './components/ui/sonner';
    import { TooltipProvider } from './components/ui/tooltip';
    import { createGlobalStores } from './stores';
    import { initNoty } from './plugins/noty';

    import AlertDialogModal from './components/ui/alert-dialog/AlertDialogModal.vue';
    import CloudGateAndHub from './components/cloud/CloudGateAndHub.vue';
    import MacOSTitleBar from './components/MacOSTitleBar.vue';
    import OpenExternalLinkDialog from './components/dialogs/OpenExternalLinkDialog.vue';
    import OtpDialogModal from './components/ui/dialog/OtpDialogModal.vue';
    import PromptDialogModal from './components/ui/dialog/PromptDialogModal.vue';

    const DatabaseUpgradeDialog = defineAsyncComponent(
        () => import('./components/dialogs/DatabaseUpgradeDialog.vue')
    );
    const VRCXUpdateDialog = defineAsyncComponent(() => import('./components/dialogs/VRCXUpdateDialog.vue'));

    import '@/styles/globals.css';

    const isWeb = typeof WEB !== 'undefined' && WEB;
    console.log(`isLinux: ${LINUX}, isWeb: ${isWeb}`);

    const isMacOS = computed(() => !isWeb && navigator.platform.includes('Mac'));

    const theme = computed(() => {
        return store.appearanceSettings.isDarkMode ? 'dark' : 'light';
    });

    initNoty();

    const store = createGlobalStores();

    const coordinatorModules = import.meta.glob('./coordinators/*.js', { eager: true });
    const coordinators = Object.fromEntries(
        Object.entries(coordinatorModules).map(([path, module]) => [
            path.replace('./coordinators/', '').replace('Coordinator.js', ''),
            module
        ])
    );

    if (typeof window !== 'undefined') {
        window.$pinia = store;
        window.$coordinators = coordinators;
        window.$bridge = {
            updateCloudGameStartTimes: runUpdateCloudGameStartTimesFlow,
            updateIsGameRunning: runUpdateIsGameRunningFlow,
            updateIsHmdAfk: runUpdateIsHmdAfkFlow,
            refreshCloudPlayerList: () => {
                if (watchState.isFriendsLoaded) {
                    tryLoadPlayerList();
                }
            },
            addGameLogEvent
        };
        if (isWeb && typeof AppApi !== 'undefined' && typeof AppApi.CheckGameRunning === 'function') {
            AppApi.CheckGameRunning();
        }
    }

    onBeforeMount(() => {
        store.updateLoop.updateLoop();
    });

    /** @type {(() => void) | null} */
    let unsubBootstrapRefresh = null;

    onMounted(async () => {
        if (isWeb) {
            unsubBootstrapRefresh = onBootstrapBackgroundRefreshed(
                () => {
                    void (async () => {
                        await syncUiFromBootstrap();
                        await Promise.all([
                            store.appearanceSettings.initAppearanceSettings(),
                            store.generalSettings.initGeneralSettings(),
                            store.notificationsSettings.initNotificationsSettings()
                        ]);
                        if (watchState.isLoggedIn) {
                            getLocalWorldFavorites();
                            getLocalAvatarFavorites();
                            getLocalFriendFavorites();
                            await getAllUserMemos();
                            await store.user.initUserNotes({ cacheOnly: true });
                        }
                    })();
                },
                { replayLatest: true }
            );
        }
        if (isWeb && !cloudState.authenticated) {
            store.auth.setRestoringSession(false);
            return;
        }
        try {
            if (await store.vrcx.waitForDatabaseInit()) {
                getGameLogTable();
                await store.auth.migrateStoredUsers();
                store.auth.autoLoginAfterMounted();
                if (!isWeb) {
                    store.vrcx.checkAutoBackupRestoreVrcRegistry();
                }
            } else {
                store.auth.setRestoringSession(false);
            }
        } catch (err) {
            store.auth.setRestoringSession(false);
            console.error('[app] Startup initialization failed:', err);
        }

        if (!isWeb) {
            runCheckVRChatDebugLoggingFlow();
        }
    });

    onUnmounted(() => {
        unsubBootstrapRefresh?.();
        unsubBootstrapRefresh = null;
    });
</script>
