<template>
    <div class="space-y-3">
        <!-- Main status & primary action -->
        <SettingsItem
            :label="t('cloud_hub.emergency_tokens.title')"
            :description="t('cloud_hub.emergency_tokens.desc')">
            <div class="flex flex-col items-end gap-1.5 sm:flex-row sm:items-center sm:gap-2">
                <span
                    class="inline-flex items-center gap-1.5 whitespace-nowrap rounded-full border px-2.5 py-0.5 text-xs font-medium"
                    :class="statusBadgeClass">
                    <span class="inline-block size-1.5 rounded-full" :class="statusDotClass" />
                    {{ statusBadgeText }}
                </span>

                <Button
                    v-if="!enabled"
                    size="sm"
                    type="button"
                    class="whitespace-nowrap"
                    :disabled="loadingStatus || generating"
                    @click="generateTokens">
                    {{
                        generating
                            ? t('cloud_hub.two_factor.generating')
                            : t('cloud_hub.emergency_tokens.enable_btn')
                    }}
                </Button>
                <Button
                    v-else-if="!showResetPanel"
                    size="sm"
                    type="button"
                    variant="outline"
                    class="whitespace-nowrap"
                    :disabled="loadingStatus"
                    @click="openResetPanel">
                    {{
                        canResetWithoutVerification
                            ? t('cloud_hub.emergency_tokens.free_reset_btn')
                            : t('cloud_hub.emergency_tokens.reset_btn')
                    }}
                </Button>
            </div>
        </SettingsItem>

        <!-- One-time plaintext token reveal card (shown strictly once right after generate or reset) -->
        <div
            v-if="revealedTokens.length > 0"
            class="rounded-lg border border-amber-500/50 bg-amber-500/5 p-4 space-y-3.5 text-xs"
            role="region"
            :aria-label="t('cloud_hub.emergency_tokens.reveal_heading')">
            <div class="space-y-1">
                <div class="text-sm font-semibold text-foreground">
                    {{ t('cloud_hub.emergency_tokens.reveal_heading') }}
                </div>
                <p class="text-amber-600 dark:text-amber-400 font-medium leading-relaxed">
                    {{ t('cloud_hub.emergency_tokens.reveal_once_warning') }}
                </p>
            </div>

            <div class="grid grid-cols-1 gap-2 min-[400px]:grid-cols-2">
                <div
                    v-for="(token, idx) in revealedTokens"
                    :key="idx"
                    class="flex min-w-0 items-center justify-between gap-2 rounded-md border border-border bg-background/90 px-3 py-2 font-mono text-xs">
                    <span class="shrink-0 text-[10px] text-muted-foreground select-none">
                        {{ String(idx + 1).padStart(2, '0') }}
                    </span>
                    <code class="whitespace-nowrap font-semibold tracking-wide text-foreground select-all">{{ token }}</code>
                </div>
            </div>

            <div class="flex flex-wrap items-center gap-2 pt-1">
                <Button size="sm" type="button" class="whitespace-nowrap" @click="copyAllTokens">
                    {{
                        copiedAll
                            ? t('cloud_hub.devices.copied')
                            : t('cloud_hub.emergency_tokens.copy_all_btn')
                    }}
                </Button>
                <Button size="sm" type="button" variant="outline" class="whitespace-nowrap" @click="downloadTokensTxt">
                    {{ t('cloud_hub.emergency_tokens.download_txt_btn') }}
                </Button>
                <Button size="sm" type="button" variant="outline" class="whitespace-nowrap" @click="hideRevealedTokens">
                    {{ t('cloud_hub.emergency_tokens.saved_hide_btn') }}
                </Button>
            </div>
        </div>

        <!-- Enabled state details & reset flow -->
        <div v-if="enabled" class="rounded-lg border border-border bg-card/50 p-4 space-y-3.5 text-xs">
            <div class="flex flex-wrap items-center justify-between gap-2 text-muted-foreground">
                <span>
                    {{
                        t('cloud_hub.emergency_tokens.usage_summary', {
                            remaining: remainingCount,
                            total: totalCount,
                            used: usedCount
                        })
                    }}
                </span>
                <span v-if="generatedAtLabel" class="text-[11px]">
                    {{ t('cloud_hub.emergency_tokens.generated_at', { time: generatedAtLabel }) }}
                </span>
            </div>

            <p class="text-[11px] text-muted-foreground leading-relaxed">
                {{
                    canResetWithoutVerification
                        ? t('cloud_hub.emergency_tokens.exhausted_reset_hint')
                        : t('cloud_hub.emergency_tokens.active_reset_rule_hint')
                }}
            </p>

            <!-- Reset form -->
            <form
                v-if="showResetPanel"
                class="space-y-3 border-t border-border/60 pt-3"
                @submit.prevent="confirmReset">
                <div class="space-y-1">
                    <div class="font-medium text-foreground">
                        {{
                            canResetWithoutVerification
                                ? t('cloud_hub.emergency_tokens.free_reset_heading')
                                : t('cloud_hub.emergency_tokens.reset_heading')
                        }}
                    </div>
                    <p class="text-[11px] text-muted-foreground leading-relaxed">
                        <template v-if="canResetWithoutVerification">
                            {{ t('cloud_hub.emergency_tokens.free_reset_desc') }}
                        </template>
                        <template v-else-if="needsStaticForReset && needsTotpForReset">
                            {{ t('cloud_hub.emergency_tokens.reset_verify_both_desc') }}
                        </template>
                        <template v-else-if="needsStaticForReset">
                            {{ t('cloud_hub.emergency_tokens.reset_verify_static_desc') }}
                        </template>
                        <template v-else-if="needsTotpForReset">
                            {{ t('cloud_hub.emergency_tokens.reset_verify_totp_desc') }}
                        </template>
                        <template v-else>
                            {{ t('cloud_hub.emergency_tokens.reset_no_gate_desc') }}
                        </template>
                    </p>
                </div>

                <div
                    v-if="!canResetWithoutVerification && (needsStaticForReset || needsTotpForReset)"
                    class="flex flex-wrap items-end gap-3">
                    <div v-if="needsStaticForReset" class="w-full space-y-1 sm:w-auto">
                        <label
                            for="emergency-reset-static-passphrase"
                            class="block font-medium text-muted-foreground">
                            {{ t('cloud_hub.static_passcode.current_passphrase_label') }}
                        </label>
                        <input
                            id="emergency-reset-static-passphrase"
                            v-model="resetStaticPassphrase"
                            name="passphrase"
                            type="password"
                            autocomplete="current-password"
                            maxlength="128"
                            :aria-invalid="actionError ? 'true' : 'false'"
                            :aria-describedby="actionError ? 'emergency-tokens-action-error' : undefined"
                            :placeholder="t('cloud_hub.unlock.static_passcode_placeholder')"
                            class="w-full max-w-full rounded-md border border-input bg-background px-3 py-1.5 text-xs text-foreground aria-[invalid=true]:border-destructive sm:w-60"
                            required
                            @input="actionError = ''" />
                    </div>

                    <div v-if="needsTotpForReset" class="w-full space-y-1 sm:w-auto">
                        <label for="emergency-reset-totp-code" class="block font-medium text-muted-foreground">
                            {{ t('cloud_hub.unlock.totp_placeholder') }}
                        </label>
                        <input
                            id="emergency-reset-totp-code"
                            v-model="resetTotpCode"
                            name="code"
                            type="text"
                            inputmode="numeric"
                            autocomplete="one-time-code"
                            autocorrect="off"
                            autocapitalize="none"
                            spellcheck="false"
                            maxlength="6"
                            :aria-invalid="actionError ? 'true' : 'false'"
                            :aria-describedby="actionError ? 'emergency-tokens-action-error' : undefined"
                            :placeholder="t('cloud_hub.unlock.totp_placeholder')"
                            class="w-full max-w-full rounded-md border border-input bg-background px-3 py-1.5 text-center font-mono text-sm tracking-widest text-foreground aria-[invalid=true]:border-destructive sm:w-40"
                            required
                            @input="actionError = ''" />
                    </div>
                </div>

                <div class="flex flex-wrap items-center gap-2">
                    <Button size="sm" type="submit" class="whitespace-nowrap" :disabled="submittingReset">
                        {{
                            submittingReset
                                ? t('cloud_hub.unlock.verifying')
                                : canResetWithoutVerification
                                  ? t('cloud_hub.emergency_tokens.confirm_free_reset_btn')
                                  : t('cloud_hub.emergency_tokens.confirm_reset_btn')
                        }}
                    </Button>
                    <Button size="sm" type="button" variant="outline" class="whitespace-nowrap" @click="cancelResetPanel">
                        {{ t('cloud_hub.two_factor.cancel_btn') }}
                    </Button>
                </div>
            </form>

            <p v-if="actionError" id="emergency-tokens-action-error" role="alert" class="text-[11px] text-destructive">
                {{ actionError }}
            </p>
        </div>

        <p v-else-if="actionError" id="emergency-tokens-action-error" role="alert" class="text-[11px] text-destructive">
            {{ actionError }}
        </p>
    </div>
</template>

<script setup>
    import { computed, onActivated, onBeforeUnmount, onDeactivated, onMounted, ref, watch } from 'vue';
    import { useI18n } from 'vue-i18n';
    import { toast } from 'vue-sonner';
    import { Button } from '@/components/ui/button';
    import { cloudFetch } from '@/ipc-web/apiClient';
    import { cloudState } from '@/ipc-web/cloudState';
    import SettingsItem from '@/views/Settings/components/SettingsItem.vue';

    const props = defineProps({
        active: {
            type: Boolean,
            default: true
        }
    });

    const { t } = useI18n();

    const loadingStatus = ref(false);
    const enabled = ref(Boolean(cloudState.emergencyTokensEnabled));
    const totalCount = ref(Number(cloudState.emergencyTokensTotal) || 0);
    const remainingCount = ref(Number(cloudState.emergencyTokensRemaining) || 0);
    const generatedAt = ref('');
    const envTotpConfigured = ref(Boolean(cloudState.envTotpConfigured && cloudState.authMode === 'passcode_session'));

    const generating = ref(false);
    const revealedTokens = ref([]);
    const copiedAll = ref(false);
    let copiedResetTimer = null;

    const showResetPanel = ref(false);
    const resetStaticPassphrase = ref('');
    const resetTotpCode = ref('');
    const submittingReset = ref(false);
    const actionError = ref('');

    const usedCount = computed(() => Math.max(0, totalCount.value - remainingCount.value));
    const canResetWithoutVerification = computed(() => enabled.value && remainingCount.value === 0);
    const needsStaticForReset = computed(() => Boolean(cloudState.staticPasscodeGateEnabled));
    const needsTotpForReset = computed(() => Boolean(cloudState.totpGateEnabled || envTotpConfigured.value));

    const statusBadgeClass = computed(() => {
        if (!enabled.value) {
            return 'border-border bg-muted/50 text-muted-foreground';
        }
        if (remainingCount.value === 0) {
            return 'border-amber-500/50 bg-amber-500/10 text-amber-600 dark:text-amber-400';
        }
        return 'border-status-online/40 bg-status-online/10 text-foreground';
    });

    const statusDotClass = computed(() => {
        if (!enabled.value) return 'bg-muted-foreground/60';
        if (remainingCount.value === 0) return 'bg-amber-500';
        return 'bg-status-online';
    });

    const statusBadgeText = computed(() => {
        if (!enabled.value) {
            return t('cloud_hub.emergency_tokens.status_disabled');
        }
        if (remainingCount.value === 0) {
            return t('cloud_hub.emergency_tokens.status_exhausted', { total: totalCount.value });
        }
        return t('cloud_hub.emergency_tokens.status_enabled_remaining', {
            remaining: remainingCount.value,
            total: totalCount.value
        });
    });

    const generatedAtLabel = computed(() => {
        if (!generatedAt.value) return '';
        const dt = new Date(generatedAt.value);
        if (Number.isNaN(dt.getTime())) return '';
        const pad = (n) => String(n).padStart(2, '0');
        return `${dt.getFullYear()}-${pad(dt.getMonth() + 1)}-${pad(dt.getDate())} ${pad(dt.getHours())}:${pad(dt.getMinutes())}`;
    });

    function syncCloudStateFromSummary(data) {
        const nextEnabled = Boolean(data?.enabled);
        const nextTotal = Number(data?.totalCount) || 0;
        const nextRemaining = Number(data?.remainingCount) || 0;
        enabled.value = nextEnabled;
        totalCount.value = nextTotal;
        remainingCount.value = nextRemaining;
        generatedAt.value = typeof data?.generatedAt === 'string' ? data.generatedAt : '';
        if (data?.envTotpConfigured !== undefined) {
            envTotpConfigured.value = Boolean(data.envTotpConfigured);
        }
        if (data?.staticPasscodeGateEnabled !== undefined) {
            cloudState.staticPasscodeGateEnabled = Boolean(data.staticPasscodeGateEnabled);
        }
        if (data?.totpGateEnabled !== undefined) {
            cloudState.totpGateEnabled = Boolean(data.totpGateEnabled);
        }
        cloudState.emergencyTokensEnabled = nextEnabled;
        cloudState.emergencyTokensAvailable =
            data?.hasUsableTokens !== undefined ? Boolean(data.hasUsableTokens) : nextEnabled && nextRemaining > 0;
        cloudState.emergencyTokensRemaining = nextRemaining;
        cloudState.emergencyTokensTotal = nextTotal;
    }

    async function loadStatus() {
        if (!cloudState.authenticated) return;
        loadingStatus.value = true;
        actionError.value = '';
        try {
            const data = await cloudFetch('/api/auth/emergency-tokens/status');
            syncCloudStateFromSummary(data);
        } catch (err) {
            actionError.value = err?.message || String(err);
        } finally {
            loadingStatus.value = false;
        }
    }

    async function generateTokens() {
        if (generating.value) return;
        generating.value = true;
        actionError.value = '';
        try {
            const res = await cloudFetch('/api/auth/emergency-tokens/generate', {
                method: 'POST',
                json: {}
            });
            syncCloudStateFromSummary(res);
            revealedTokens.value = Array.isArray(res?.tokens) ? res.tokens : [];
            copiedAll.value = false;
            toast.success(t('cloud_hub.emergency_tokens.generated_toast'));
        } catch (err) {
            actionError.value = err?.message || String(err);
            toast.error(actionError.value);
        } finally {
            generating.value = false;
        }
    }

    function openResetPanel() {
        showResetPanel.value = true;
        resetStaticPassphrase.value = '';
        resetTotpCode.value = '';
        actionError.value = '';
    }

    function cancelResetPanel() {
        showResetPanel.value = false;
        resetStaticPassphrase.value = '';
        resetTotpCode.value = '';
        actionError.value = '';
    }

    async function confirmReset() {
        if (submittingReset.value) return;
        submittingReset.value = true;
        actionError.value = '';
        try {
            const payload = {};
            if (!canResetWithoutVerification.value) {
                if (needsStaticForReset.value) {
                    payload.passphrase = resetStaticPassphrase.value;
                }
                if (needsTotpForReset.value) {
                    payload.code = (resetTotpCode.value || '').replace(/\s+/g, '');
                }
            }
            const res = await cloudFetch('/api/auth/emergency-tokens/reset', {
                method: 'POST',
                json: payload
            });
            syncCloudStateFromSummary(res);
            revealedTokens.value = Array.isArray(res?.tokens) ? res.tokens : [];
            copiedAll.value = false;
            cancelResetPanel();
            toast.success(t('cloud_hub.emergency_tokens.reset_toast'));
        } catch (err) {
            actionError.value = err?.message || String(err);
        } finally {
            submittingReset.value = false;
        }
    }

    function markCopiedTemporarily() {
        copiedAll.value = true;
        if (copiedResetTimer) clearTimeout(copiedResetTimer);
        copiedResetTimer = setTimeout(() => {
            copiedAll.value = false;
            copiedResetTimer = null;
        }, 2000);
    }

    async function copyAllTokens() {
        if (revealedTokens.value.length === 0) return;
        const text = revealedTokens.value.join('\n');
        try {
            if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
                await navigator.clipboard.writeText(text);
                markCopiedTemporarily();
                return;
            }
        } catch {
            // Fall through to execCommand fallback
        }
        try {
            if (typeof document !== 'undefined') {
                const ta = document.createElement('textarea');
                ta.value = text;
                ta.setAttribute('readonly', '');
                ta.style.position = 'fixed';
                ta.style.opacity = '0';
                document.body.appendChild(ta);
                ta.select();
                const ok = document.execCommand('copy');
                document.body.removeChild(ta);
                if (ok) {
                    markCopiedTemporarily();
                    return;
                }
            }
        } catch {
            // Fall through to error toast
        }
        toast.error(t('cloud_hub.emergency_tokens.copy_failed_toast'));
    }

    function downloadTokensTxt() {
        if (revealedTokens.value.length === 0 || typeof document === 'undefined') return;
        const lines = [
            'VRCXD Cloud Emergency Backup Tokens (Single-Use)',
            `Generated: ${generatedAt.value || new Date().toISOString()}`,
            '',
            ...revealedTokens.value.map((token, idx) => `${String(idx + 1).padStart(2, '0')}. ${token}`)
        ];
        try {
            const blob = new Blob([lines.join('\n') + '\n'], { type: 'text/plain;charset=utf-8' });
            const url = URL.createObjectURL(blob);
            const a = document.createElement('a');
            a.href = url;
            a.download = 'vrcxd-cloud-emergency-tokens.txt';
            document.body.appendChild(a);
            a.click();
            document.body.removeChild(a);
            // Delay object URL revocation so Safari / iOS WebKit and Firefox complete starting the download.
            setTimeout(() => {
                URL.revokeObjectURL(url);
            }, 1000);
        } catch {
            toast.error(t('cloud_hub.emergency_tokens.download_failed_toast'));
        }
    }

    function hideRevealedTokens() {
        revealedTokens.value = [];
        copiedAll.value = false;
        if (copiedResetTimer) {
            clearTimeout(copiedResetTimer);
            copiedResetTimer = null;
        }
    }

    function clearSensitiveTransientState() {
        hideRevealedTokens();
        cancelResetPanel();
    }

    // Keep counts live-synced when sibling security cards consume an emergency token to disable a gate.
    watch(
        () => [cloudState.emergencyTokensEnabled, cloudState.emergencyTokensRemaining, cloudState.emergencyTokensTotal],
        ([nextEnabled, nextRemaining, nextTotal]) => {
            enabled.value = Boolean(nextEnabled);
            if (typeof nextTotal === 'number' && nextTotal >= 0) {
                totalCount.value = nextTotal;
            }
            if (typeof nextRemaining === 'number' && nextRemaining >= 0) {
                remainingCount.value = nextRemaining;
            }
        }
    );

    watch(
        () => cloudState.authenticated,
        (authed) => {
            if (!authed) {
                clearSensitiveTransientState();
            }
        }
    );

    // Clear one-time plaintext tokens immediately whenever the user switches away from the Security tab.
    watch(
        () => props.active,
        (isActive) => {
            if (!isActive) {
                clearSensitiveTransientState();
            } else {
                loadStatus();
            }
        }
    );

    const handlePageHide = () => {
        clearSensitiveTransientState();
    };

    onMounted(() => {
        if (props.active) {
            loadStatus();
        }
        if (typeof window !== 'undefined') {
            window.addEventListener('pagehide', handlePageHide);
        }
    });

    // Settings.vue lives inside <KeepAlive>, so leaving Settings triggers onDeactivated instead of unmount.
    onDeactivated(() => {
        clearSensitiveTransientState();
    });

    onActivated(() => {
        if (props.active) {
            loadStatus();
        }
    });

    onBeforeUnmount(() => {
        clearSensitiveTransientState();
        if (typeof window !== 'undefined') {
            window.removeEventListener('pagehide', handlePageHide);
        }
    });
</script>
