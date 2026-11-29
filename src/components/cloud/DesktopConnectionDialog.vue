<template>
    <Teleport to="body">
        <div
            v-if="showDialog"
            class="fixed inset-0 z-[20050] flex items-center justify-center bg-background/90 backdrop-blur-sm p-4">
            <div
                class="flex max-h-[88vh] w-full max-w-xl flex-col overflow-hidden rounded-xl border border-border bg-card text-foreground shadow-2xl">
                <div class="flex items-center justify-between gap-3 border-b border-border px-5 py-3.5">
                    <div class="flex items-center gap-2.5 min-w-0">
                        <span
                            class="inline-block size-2.5 shrink-0 rounded-full"
                            :class="
                                cloudState.authenticated && cloudState.desktop.configured
                                    ? 'bg-status-online'
                                    : 'bg-status-offline-alt'
                            " />
                        <h2 class="truncate text-sm font-semibold">
                            {{ t('cloud_hub.desktop.title') }}
                        </h2>
                    </div>
                    <div class="flex items-center gap-2 shrink-0">
                        <select
                            :value="locale"
                            aria-label="Language"
                            class="rounded-md border border-input bg-background px-2 py-1 text-[11px] text-foreground dark:[color-scheme:dark]"
                            @change="onLanguageChange">
                            <option class="bg-card text-foreground" value="zh-CN">简体中文</option>
                            <option class="bg-card text-foreground" value="zh-TW">繁體中文</option>
                            <option class="bg-card text-foreground" value="en">English</option>
                            <option class="bg-card text-foreground" value="ja">日本語</option>
                            <option class="bg-card text-foreground" value="ko">한국어</option>
                        </select>
                        <button
                            v-if="canClose"
                            type="button"
                            class="whitespace-nowrap shrink-0 rounded px-2.5 py-1 text-xs text-muted-foreground hover:bg-accent hover:text-foreground"
                            @click="closeDialog">
                            {{ t('cloud_hub.close') }}
                        </button>
                    </div>
                </div>

                <div class="flex-1 overflow-y-auto p-5 space-y-4 text-xs">
                    <p class="text-muted-foreground leading-relaxed">
                        {{ t('cloud_hub.desktop.desc') }}
                    </p>

                    <div
                        v-if="!cloudState.authenticated && cloudState.desktop.configured"
                        class="rounded-lg border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-destructive">
                        {{ cloudState.authCheckError || t('cloud_hub.desktop.auth_invalid_hint') }}
                    </div>

                    <!-- 1. Cloud URL & Sync Key Connection -->
                    <div class="rounded-lg border border-border bg-background/50 p-4 space-y-3">
                        <div class="font-medium text-foreground">{{ t('cloud_hub.desktop.conn_heading') }}</div>

                        <div class="space-y-1">
                            <label class="block text-[11px] font-medium text-muted-foreground">
                                {{ t('cloud_hub.desktop.url_label') }}
                            </label>
                            <input
                                v-model="cloudUrlInput"
                                type="url"
                                autocomplete="url"
                                :placeholder="t('cloud_hub.desktop.url_placeholder')"
                                class="w-full rounded-md border border-input bg-background px-3 py-2 font-mono text-xs text-foreground" />
                        </div>

                        <div class="space-y-1">
                            <label class="block text-[11px] font-medium text-muted-foreground">
                                {{ t('cloud_hub.desktop.key_label') }}
                            </label>
                            <input
                                v-model="syncSecretInput"
                                type="password"
                                autocomplete="off"
                                :placeholder="
                                    cloudState.desktop.configured
                                        ? t('cloud_hub.desktop.key_keep_placeholder')
                                        : t('cloud_hub.desktop.key_placeholder')
                                "
                                class="w-full rounded-md border border-input bg-background px-3 py-2 font-mono text-xs text-foreground" />
                        </div>

                        <div class="flex items-center justify-between gap-3 pt-1">
                            <div class="space-y-0.5 min-w-0">
                                <div class="font-medium text-foreground">{{ t('cloud_hub.desktop.proxy_label') }}</div>
                                <div class="text-[11px] text-muted-foreground">
                                    {{ t('cloud_hub.desktop.proxy_desc') }}
                                </div>
                            </div>
                            <Switch
                                :model-value="proxyEnabledInput"
                                :aria-label="t('cloud_hub.desktop.proxy_label')"
                                @update:model-value="(val) => (proxyEnabledInput = Boolean(val))" />
                        </div>

                        <div v-if="proxyEnabledInput" class="space-y-1">
                            <input
                                v-model="proxyAddressInput"
                                type="text"
                                autocomplete="off"
                                :placeholder="t('cloud_hub.desktop.proxy_placeholder')"
                                class="w-full rounded-md border border-input bg-background px-3 py-2 font-mono text-xs text-foreground" />
                        </div>

                        <div class="flex flex-wrap items-center gap-2 pt-1">
                            <button
                                type="button"
                                :disabled="testing || saving"
                                class="whitespace-nowrap shrink-0 rounded-md border border-border px-3 py-1.5 font-medium text-foreground hover:bg-accent disabled:opacity-50"
                                @click="runTestConnection">
                                {{ testing ? t('cloud_hub.desktop.testing') : t('cloud_hub.desktop.test_btn') }}
                            </button>
                            <button
                                type="button"
                                :disabled="testing || saving"
                                class="whitespace-nowrap shrink-0 rounded-md bg-primary px-3.5 py-1.5 font-medium text-primary-foreground hover:opacity-90 disabled:opacity-50"
                                @click="saveConnection">
                                {{ saving ? t('cloud_hub.desktop.saving') : t('cloud_hub.desktop.save_btn') }}
                            </button>
                        </div>

                        <p
                            v-if="statusNotice"
                            class="text-[11px] leading-relaxed break-words"
                            :class="statusIsError ? 'text-destructive' : 'text-status-online'">
                            {{ statusNotice }}
                        </p>
                    </div>

                    <!-- 2. Dual Sync Mode (On-Open vs Built-in Background Plugin Auto-Start) -->
                    <div class="rounded-lg border border-border bg-background/50 p-4 space-y-3">
                        <div class="flex items-center justify-between gap-3">
                            <div class="space-y-0.5 min-w-0">
                                <div class="font-medium text-foreground">
                                    {{ t('cloud_hub.desktop.bg_plugin_heading') }}
                                </div>
                                <div class="text-[11px] text-muted-foreground leading-relaxed">
                                    {{
                                        backgroundSyncEnabled
                                            ? t('cloud_hub.desktop.mode_background_desc')
                                            : t('cloud_hub.desktop.mode_on_open_desc')
                                    }}
                                </div>
                            </div>
                            <Switch
                                :model-value="backgroundSyncEnabled"
                                :disabled="switchingMode"
                                :aria-label="t('cloud_hub.desktop.bg_plugin_heading')"
                                @update:model-value="handleBackgroundSyncToggle" />
                        </div>

                        <div class="grid grid-cols-2 gap-2 text-[11px]">
                            <div class="rounded-md border border-border/70 bg-muted/30 px-3 py-2 space-y-0.5">
                                <div class="text-muted-foreground">{{ t('cloud_hub.desktop.plugin_status_label') }}</div>
                                <div class="font-medium text-foreground">
                                    {{
                                        cloudState.desktop.pluginRunning
                                            ? t('cloud_hub.desktop.plugin_running')
                                            : t('cloud_hub.desktop.plugin_stopped')
                                    }}
                                </div>
                            </div>
                            <div class="rounded-md border border-border/70 bg-muted/30 px-3 py-2 space-y-0.5">
                                <div class="text-muted-foreground">{{ t('cloud_hub.desktop.autostart_label') }}</div>
                                <div class="font-medium text-foreground">
                                    {{
                                        cloudState.desktop.pluginAutoStartRegistered
                                            ? t('cloud_hub.desktop.autostart_on')
                                            : t('cloud_hub.desktop.autostart_off')
                                    }}
                                </div>
                            </div>
                            <div class="rounded-md border border-border/70 bg-muted/30 px-3 py-2 space-y-0.5">
                                <div class="text-muted-foreground">{{ t('cloud_hub.desktop.last_upload_label') }}</div>
                                <div class="font-mono text-foreground truncate">
                                    {{ formatTimestamp(cloudState.desktop.lastUploadAt) }}
                                </div>
                            </div>
                            <div class="rounded-md border border-border/70 bg-muted/30 px-3 py-2 space-y-0.5">
                                <div class="text-muted-foreground">{{ t('cloud_hub.desktop.rss_cache_label') }}</div>
                                <div class="font-mono text-foreground truncate">
                                    {{
                                        t('cloud_hub.desktop.rss_chunks_value', {
                                            count:
                                                cloudState.desktop.rssCachedChunks ||
                                                cloudState.desktop.lastRssChunksFetched ||
                                                0
                                        })
                                    }}
                                </div>
                            </div>
                        </div>

                        <div v-if="cloudState.desktop.configured" class="flex items-center justify-between gap-2 pt-1">
                            <span class="text-[11px] text-muted-foreground truncate">
                                {{
                                    cloudState.desktop.deviceName
                                        ? t('cloud_hub.desktop.bound_device', { name: cloudState.desktop.deviceName })
                                        : t('cloud_hub.desktop.split_channel_hint')
                                }}
                            </span>
                            <button
                                type="button"
                                :disabled="syncingNow"
                                class="whitespace-nowrap shrink-0 rounded-md border border-border px-3 py-1.5 font-medium text-foreground hover:bg-accent disabled:opacity-50"
                                @click="runSyncNow">
                                {{ syncingNow ? t('cloud_hub.desktop.syncing_now') : t('cloud_hub.desktop.sync_now_btn') }}
                            </button>
                        </div>
                    </div>

                    <!-- 3. Native Windows Desktop Capabilities -->
                    <div class="rounded-lg border border-border bg-background/50 p-4 space-y-3">
                        <div class="font-medium text-foreground">
                            {{ t('cloud_hub.desktop.native_heading') }}
                        </div>

                        <div class="flex items-center justify-between gap-3">
                            <div class="space-y-0.5 min-w-0">
                                <div class="font-medium text-foreground">
                                    {{ t('cloud_hub.desktop.local_direct_label') }}
                                </div>
                                <div class="text-[11px] text-muted-foreground leading-relaxed">
                                    {{ t('cloud_hub.desktop.local_direct_desc') }}
                                </div>
                            </div>
                            <Switch
                                :model-value="localDirectVrcApiInput"
                                :disabled="savingNative"
                                :aria-label="t('cloud_hub.desktop.local_direct_label')"
                                @update:model-value="(val) => handleNativeOptionToggle('localDirectVrcApi', Boolean(val))" />
                        </div>

                        <div class="flex items-center justify-between gap-3">
                            <div class="space-y-0.5 min-w-0">
                                <div class="font-medium text-foreground">
                                    {{ t('cloud_hub.desktop.minimize_tray_label') }}
                                </div>
                                <div class="text-[11px] text-muted-foreground leading-relaxed">
                                    {{ t('cloud_hub.desktop.minimize_tray_desc') }}
                                </div>
                            </div>
                            <Switch
                                :model-value="minimizeToTrayInput"
                                :disabled="savingNative"
                                :aria-label="t('cloud_hub.desktop.minimize_tray_label')"
                                @update:model-value="(val) => handleNativeOptionToggle('minimizeToTrayOnClose', Boolean(val))" />
                        </div>

                        <div class="flex items-center justify-between gap-3">
                            <div class="space-y-0.5 min-w-0">
                                <div class="font-medium text-foreground">
                                    {{ t('cloud_hub.desktop.png_meta_label') }}
                                </div>
                                <div class="text-[11px] text-muted-foreground leading-relaxed">
                                    {{ t('cloud_hub.desktop.png_meta_desc') }}
                                </div>
                            </div>
                            <Switch
                                :model-value="writePngMetadataInput"
                                :disabled="savingNative"
                                :aria-label="t('cloud_hub.desktop.png_meta_label')"
                                @update:model-value="(val) => handleNativeOptionToggle('writePngMetadata', Boolean(val))" />
                        </div>

                        <div class="flex flex-wrap items-center gap-2 pt-1 border-t border-border/60">
                            <button
                                type="button"
                                class="whitespace-nowrap shrink-0 rounded-md border border-border px-2.5 py-1 text-[11px] font-medium text-foreground hover:bg-accent"
                                @click="openFolder('vrchat_photos')">
                                {{ t('cloud_hub.desktop.open_vrc_photos') }}
                            </button>
                            <button
                                type="button"
                                class="whitespace-nowrap shrink-0 rounded-md border border-border px-2.5 py-1 text-[11px] font-medium text-foreground hover:bg-accent"
                                @click="openFolder('vrchat_logs')">
                                {{ t('cloud_hub.desktop.open_vrc_logs') }}
                            </button>
                            <button
                                type="button"
                                class="whitespace-nowrap shrink-0 rounded-md border border-border px-2.5 py-1 text-[11px] font-medium text-foreground hover:bg-accent"
                                @click="openFolder('vrcx_data')">
                                {{ t('cloud_hub.desktop.open_desktop_data') }}
                            </button>
                        </div>
                    </div>
                </div>
            </div>
        </div>
    </Teleport>
</template>

<script setup>
    import { computed, ref, watch } from 'vue';
    import { useI18n } from 'vue-i18n';

    import { Switch } from '@/components/ui/switch';
    import { cloudState } from '@/ipc-web/cloudState';
    import { pollCloudRssFeed } from '@/ipc-web/cloudRssSync';
    import {
        desktopNativeOpenFolder,
        refreshDesktopBridgeStatus,
        saveDesktopCloudConfig,
        testDesktopCloudConnection,
        triggerDesktopSyncNow,
        updateDesktopSyncMode
    } from '@/ipc-web/desktopBridge';
    import { refreshCloudAuthAndBootstrap } from '@/ipc-web';
    import { loadLocalizedStrings } from '@/plugins/i18n';
    import { changeHtmlLangAttribute } from '@/shared/utils/base/ui';

    const { t, locale } = useI18n();

    async function onLanguageChange(event) {
        const nextLang = event?.target?.value;
        if (!nextLang) return;
        await loadLocalizedStrings(nextLang);
        locale.value = nextLang;
        changeHtmlLangAttribute(nextLang);
    }

    const cloudUrlInput = ref('');
    const syncSecretInput = ref('');
    const proxyEnabledInput = ref(false);
    const proxyAddressInput = ref('');
    const localDirectVrcApiInput = ref(true);
    const minimizeToTrayInput = ref(false);
    const writePngMetadataInput = ref(true);
    const testing = ref(false);
    const saving = ref(false);
    const savingNative = ref(false);
    const switchingMode = ref(false);
    const syncingNow = ref(false);
    const statusNotice = ref('');
    const statusIsError = ref(false);

    const showDialog = computed(
        () =>
            cloudState.desktop.active &&
            (cloudState.desktop.dialogOpen || !cloudState.desktop.configured || !cloudState.authenticated)
    );
    const canClose = computed(() => cloudState.desktop.configured && cloudState.authenticated);
    const backgroundSyncEnabled = computed(() => cloudState.desktop.syncMode === 'background_autostart');

    function hydrateFormFromState() {
        cloudUrlInput.value = cloudState.desktop.cloudUrl || '';
        proxyEnabledInput.value = Boolean(cloudState.desktop.proxyEnabled);
        proxyAddressInput.value = cloudState.desktop.proxyAddress || '';
        localDirectVrcApiInput.value = cloudState.desktop.localDirectVrcApi !== false;
        minimizeToTrayInput.value = Boolean(cloudState.desktop.minimizeToTrayOnClose);
        writePngMetadataInput.value = cloudState.desktop.writePngMetadata !== false;
        syncSecretInput.value = '';
    }

    watch(
        showDialog,
        (visible) => {
            if (visible) {
                statusNotice.value = '';
                statusIsError.value = false;
                hydrateFormFromState();
                refreshDesktopBridgeStatus()
                    .then(() => hydrateFormFromState())
                    .catch(() => {});
            }
        },
        { immediate: true }
    );

    function formatTimestamp(iso) {
        if (!iso) return '—';
        const ms = Date.parse(iso);
        if (!Number.isFinite(ms)) return iso;
        return new Date(ms).toLocaleTimeString();
    }

    function closeDialog() {
        if (canClose.value) {
            cloudState.desktop.dialogOpen = false;
        }
    }

    async function runTestConnection() {
        if (testing.value) return;
        testing.value = true;
        statusNotice.value = '';
        statusIsError.value = false;
        try {
            const res = await testDesktopCloudConnection({
                cloudUrl: cloudUrlInput.value.trim(),
                syncSecret: syncSecretInput.value.trim(),
                proxyEnabled: proxyEnabledInput.value,
                proxyAddress: proxyAddressInput.value.trim()
            });
            statusNotice.value = res?.message || t('cloud_hub.desktop.test_ok');
        } catch (err) {
            statusIsError.value = true;
            statusNotice.value = err?.message || t('cloud_hub.desktop.test_failed');
        } finally {
            testing.value = false;
        }
    }

    async function saveConnection() {
        if (saving.value) return;
        saving.value = true;
        statusNotice.value = '';
        statusIsError.value = false;
        try {
            await saveDesktopCloudConfig({
                cloudUrl: cloudUrlInput.value.trim(),
                syncSecret: syncSecretInput.value.trim(),
                proxyEnabled: proxyEnabledInput.value,
                proxyAddress: proxyAddressInput.value.trim(),
                syncMode: cloudState.desktop.syncMode,
                localDirectVrcApi: localDirectVrcApiInput.value,
                minimizeToTrayOnClose: minimizeToTrayInput.value,
                writePngMetadata: writePngMetadataInput.value
            });
            const ok = await refreshCloudAuthAndBootstrap();
            if (ok && cloudState.authenticated) {
                cloudState.desktop.dialogOpen = false;
                window.location.reload();
                return;
            }
            statusIsError.value = true;
            statusNotice.value = cloudState.authCheckError || t('cloud_hub.desktop.auth_invalid_hint');
        } catch (err) {
            statusIsError.value = true;
            statusNotice.value = err?.message || t('cloud_hub.desktop.save_failed');
        } finally {
            saving.value = false;
        }
    }

    async function handleBackgroundSyncToggle(enabled) {
        if (switchingMode.value) return;
        switchingMode.value = true;
        statusNotice.value = '';
        statusIsError.value = false;
        const targetMode = enabled ? 'background_autostart' : 'on_open';
        try {
            await updateDesktopSyncMode(targetMode);
            statusNotice.value = enabled
                ? t('cloud_hub.desktop.mode_switched_bg')
                : t('cloud_hub.desktop.mode_switched_on_open');
        } catch (err) {
            statusIsError.value = true;
            statusNotice.value = err?.message || t('cloud_hub.desktop.save_failed');
        } finally {
            switchingMode.value = false;
        }
    }

    async function handleNativeOptionToggle(key, enabled) {
        if (key === 'localDirectVrcApi') localDirectVrcApiInput.value = enabled;
        if (key === 'minimizeToTrayOnClose') minimizeToTrayInput.value = enabled;
        if (key === 'writePngMetadata') writePngMetadataInput.value = enabled;
        if (!cloudState.desktop.configured || savingNative.value) return;

        savingNative.value = true;
        statusNotice.value = '';
        statusIsError.value = false;
        try {
            await saveDesktopCloudConfig({
                cloudUrl: cloudState.desktop.cloudUrl,
                syncSecret: '',
                proxyEnabled: cloudState.desktop.proxyEnabled,
                proxyAddress: cloudState.desktop.proxyAddress,
                syncMode: cloudState.desktop.syncMode,
                localDirectVrcApi: localDirectVrcApiInput.value,
                minimizeToTrayOnClose: minimizeToTrayInput.value,
                writePngMetadata: writePngMetadataInput.value
            });
            statusNotice.value = t('cloud_hub.desktop.native_saved');
        } catch (err) {
            statusIsError.value = true;
            statusNotice.value = err?.message || t('cloud_hub.desktop.save_failed');
            hydrateFormFromState();
        } finally {
            savingNative.value = false;
        }
    }

    async function openFolder(kind) {
        try {
            await desktopNativeOpenFolder(kind);
        } catch (err) {
            statusIsError.value = true;
            statusNotice.value = err?.message || t('cloud_hub.desktop.open_folder_failed');
        }
    }

    async function runSyncNow() {
        if (syncingNow.value) return;
        syncingNow.value = true;
        statusNotice.value = '';
        statusIsError.value = false;
        try {
            await triggerDesktopSyncNow();
            await pollCloudRssFeed({ forceSync: false }).catch(() => {});
            await refreshDesktopBridgeStatus().catch(() => {});
            statusNotice.value = t('cloud_hub.desktop.sync_now_ok');
        } catch (err) {
            statusIsError.value = true;
            statusNotice.value = err?.message || t('cloud_hub.desktop.sync_now_failed');
        } finally {
            syncingNow.value = false;
        }
    }
</script>
