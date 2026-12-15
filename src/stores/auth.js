import { reactive, ref, watch } from 'vue';
import { defineStore } from 'pinia';
import { toast } from 'vue-sonner';
import { useI18n } from 'vue-i18n';

import Noty from 'noty';

import { runLoginSuccessFlow, runLogoutFlow } from '../coordinators/authCoordinator';
import { AppDebug } from '../services/appConfig';
import { authRequest } from '../api';
import { database } from '../services/database';
import { escapeTag } from '../shared/utils';
import { links } from '../shared/constants/link';
import { initWebsocket } from '../services/websocket';
import { request } from '../services/request';
import { runHandleAutoLoginFlow } from '../coordinators/authAutoLoginCoordinator';
import { getCurrentUser } from '../coordinators/userCoordinator';
import { useAdvancedSettingsStore } from './settings/advanced';
import { useGeneralSettingsStore } from './settings/general';
import { useModalStore } from './modal';
import { useUpdateLoopStore } from './updateLoop';
import { useUserStore } from './user';
import { useVrcxStore } from './vrcx';
import { watchState } from '../services/watchState';

import configRepository from '../services/config';
import { bootstrapCache } from '../ipc-web/bootstrapCache.js';
import { cloudFetch } from '../ipc-web/apiClient.js';
import {
    bumpAuthSessionEpoch,
    cloudState,
    getAuthSessionEpoch,
    isTwoFactorFallbackActive,
    setSwrSessionRevalidating,
    setTwoFactorFallbackActive
} from '../ipc-web/cloudState.js';
import { clearUserScopedSwrCache, readCachedSessionUser } from '../ipc-web/webSwrCache.js';
import { resetCloudDatabaseState } from '../services/database/cloud/index.js';
import security from '../services/security';
import webApiService from '../services/webapi';

import * as workerTimers from 'worker-timers';
import { useActivityStore } from './activity';

export const useAuthStore = defineStore('Auth', () => {
    const advancedSettingsStore = useAdvancedSettingsStore();
    const generalSettingsStore = useGeneralSettingsStore();
    const userStore = useUserStore();
    const updateLoopStore = useUpdateLoopStore();
    const modalStore = useModalStore();
    const vrcxStore = useVrcxStore();
    const activityStore = useActivityStore();

    const { t } = useI18n();
    const autoLoginAttempts = ref(new Set());
    let pendingStartup = null;
    let projectedUser = null;

    function takeCloudStartup(userId) {
        const data = pendingStartup;
        pendingStartup = null;
        return data?.viewer.id === userId && data.epoch === getAuthSessionEpoch() ? data : null;
    }

    const loginForm = ref({
        loading: false,
        username: '',
        password: '',
        endpoint: '',
        websocket: '',
        saveCredentials: true,
        lastUserLoggedIn: ''
    });

    const enablePrimaryPasswordDialog = ref({
        visible: false,
        password: '',
        rePassword: '',
        beforeClose(done) {
            // $app._data.enablePrimaryPassword = false;
            done();
        }
    });

    const credentialsToSave = ref(null);

    const twoFactorAuthDialogVisible = ref(false);

    /** @type {import('vue').Ref<any>} */
    const cachedConfig = ref({});

    // fallback defaults
    const cachedPermissions = ref({
        maxUserStickers: 18,
        maxUserEmoji: 18,
        maxUserGallery: 64,
        maxUserIcons: 18,
        maxUserPrints: 64
    });

    const enableCustomEndpoint = ref(false);

    const attemptingAutoLogin = ref(false);
    const isWebRuntime = typeof WEB !== 'undefined' && WEB;
    const initialWebLastUser =
        isWebRuntime && cloudState.authenticated ? bootstrapCache.configs['config:lastuserloggedin'] : '';
    const restoringSession = ref(
        Boolean(isWebRuntime && cloudState.authenticated && initialWebLastUser && initialWebLastUser !== 'undefined')
    );
    let restoringSessionGuardTimer = null;
    let lastLoginGreetingUserId = '';

    function clearRestoringSessionGuard() {
        if (restoringSessionGuardTimer) {
            clearTimeout(restoringSessionGuardTimer);
            restoringSessionGuardTimer = null;
        }
    }

    function setRestoringSession(value) {
        clearRestoringSessionGuard();
        restoringSession.value = Boolean(value);
    }

    const loginNetworkIssueHintState = reactive({
        hinted: false,
        timestamps: [],
        lastAttemptFingerprint: ''
    });
    const loginNetworkIssueHintToastId = ref(null);
    const loginNetworkIssueHintWindowMs = 90000;
    const loginNetworkIssueHintThreshold = 3;

    watch(
        [() => watchState.isLoggedIn, () => userStore.currentUser],
        ([isLoggedIn, currentUser], [wasLoggedIn]) => {
            twoFactorAuthDialogVisible.value = false;
            if (!isLoggedIn) {
                lastLoginGreetingUserId = '';
                if (wasLoggedIn) {
                    pendingStartup = null;
                    cloudState.startupViewerId = '';
                }
                return;
            }
            setRestoringSession(false);
            resetLoginNetworkIssueHintState();
            // A display-only projection must never replace a saved account.
            if (cloudState.startupViewerId === currentUser?.id) projectedUser = currentUser;
            else updateStoredUser(currentUser);
            const uid = currentUser?.id || '';
            if (uid && lastLoginGreetingUserId === uid) {
                return;
            }
            lastLoginGreetingUserId = uid;
            new Noty({
                type: 'success',
                text: t('message.auth.login_greeting', {
                    name: `<strong>${escapeTag(currentUser.displayName)}</strong>`
                })
            }).show();
        },
        { flush: 'sync' }
    );

    watch([() => loginForm.value.username, () => loginForm.value.password], resetLoginNetworkIssueHintState);

    watch(
        () => watchState.isFriendsLoaded,
        (isFriendsLoaded) => {
            if (isFriendsLoaded) {
                initWebsocket();
                AppApi.IPCAnnounceStart();
            }
        },
        { flush: 'sync' }
    );

    async function init() {
        const [lastUserLoggedIn, savedEnableCustomEndpoint] = await Promise.all([
            configRepository.getString('lastUserLoggedIn', ''),
            configRepository.getBool('VRCX_enableCustomEndpoint', false)
        ]);
        loginForm.value.lastUserLoggedIn = lastUserLoggedIn;
        enableCustomEndpoint.value = savedEnableCustomEndpoint;
    }

    init();

    async function getAllSavedCredentials() {
        let savedCredentials = {};
        try {
            savedCredentials = JSON.parse(await configRepository.getString('savedCredentials', '{}'));
            let edited = false;
            for (const userId in savedCredentials) {
                // fix goofy typo
                if (savedCredentials[userId].loginParmas) {
                    savedCredentials[userId].loginParams = savedCredentials[userId].loginParmas;
                    delete savedCredentials[userId].loginParmas;
                    edited = true;
                }
                // fix missing fields
                if (!savedCredentials[userId].loginParams.endpoint) {
                    savedCredentials[userId].loginParams.endpoint = '';
                    edited = true;
                }
                if (!savedCredentials[userId].loginParams.websocket) {
                    savedCredentials[userId].loginParams.websocket = '';
                    edited = true;
                }
            }
            if (edited) {
                await configRepository.setString('savedCredentials', JSON.stringify(savedCredentials));
            }
        } catch (e) {
            console.error('Failed to get saved credentials:', e);
        }
        return savedCredentials;
    }

    /**
     * @param userId
     */
    async function getSavedCredentials(userId) {
        const savedCredentials = await getAllSavedCredentials();
        return savedCredentials[userId];
    }

    async function handleLogoutEvent() {
        await runLogoutFlow();
    }

    /**
     * Automatically logs in the last user after the app is mounted.
     *
     * @returns {Promise<void>}
     */
    async function autoLoginAfterMounted() {
        const canAutoLogin = await vrcxStore.waitForDatabaseInit();
        if (!canAutoLogin) {
            setRestoringSession(false);
            console.warn(
                'Skipping auto-login after mount because database initialization did not complete successfully.'
            );
            return;
        }
        const isWeb = typeof WEB !== 'undefined' && WEB;
        const lastUser = await configRepository.getString('lastUserLoggedIn');
        if ((isWeb || !advancedSettingsStore.enablePrimaryPassword) && lastUser !== null && lastUser !== '') {
            let startup;
            if (isWeb && cloudState.authenticated && !cloudState.desktop.active &&
                !generalSettingsStore.autoLoginDelayEnabled && !isTwoFactorFallbackActive()) {
                const epoch = getAuthSessionEpoch();
                const subject = cloudState.subject;
                startup = await cloudFetch('/api/rss/startup').catch(() => null);
                if (epoch !== getAuthSessionEpoch() || !cloudState.authenticated || cloudState.subject !== subject ||
                    isTwoFactorFallbackActive() || twoFactorAuthDialogVisible.value || watchState.isLoggedIn) {
                    return;
                }
                if (startup?.status === 'signed_out') {
                    setRestoringSession(false);
                    await clearUserScopedSwrCache();
                    return;
                }
                if (startup?.status === 'ready' && startup.viewer?.id === lastUser &&
                    Array.isArray(startup.friends) && Array.isArray(startup.onlineFriends) && startup.syncedAt) {
                    const friends = new Set(startup.friends.map((row) => row.user_id));
                    for (const f of startup.onlineFriends) if (f.id) friends.add(f.id);
                    friends.delete(lastUser);
                    pendingStartup = { ...startup, epoch };
                    cloudState.startupViewerId = lastUser;
                    // Restore SDK, language and image settings through the static GET cache without delaying friends.
                    void authRequest.getConfig().catch(() => {
                        console.warn('[auth] Static VRChat configuration unavailable');
                    });
                    runLoginSuccessFlow({ ...startup.viewer, friends: [...friends] }, { fromSwrCache: true });
                    return;
                }
            }
            const user = await getSavedCredentials(loginForm.value.lastUserLoggedIn || lastUser);
            if (!isWeb && user?.loginParams?.endpoint) {
                AppDebug.endpointDomain = user.loginParams.endpoint;
                AppDebug.websocketDomain = user.loginParams.websocket;
            }
            if (isWeb && cloudState.authenticated && !startup && !generalSettingsStore.autoLoginDelayEnabled) {
                const cachedUser = await readCachedSessionUser(cloudState.subject, lastUser);
                if (cachedUser?.id) {
                    setTwoFactorFallbackActive(false);
                    setSwrSessionRevalidating(true);
                    setRestoringSession(false);
                    runLoginSuccessFlow(cachedUser, { fromSwrCache: true });
                    // Revalidate real VRChat session & config asynchronously without blocking UI mount.
                    void (async () => {
                        try {
                            const [, userRes] = await Promise.allSettled([authRequest.getConfig(), getCurrentUser()]);
                            if (userRes.status === 'rejected') {
                                throw userRes.reason;
                            }
                            if (watchState.isLoggedIn && userStore.currentUser?.id) {
                                await updateStoredUser(userStore.currentUser);
                            }
                        } catch (err) {
                            const status = Number(err?.status ?? 0);
                            if (status === 401) {
                                await runLogoutFlow({ silent: true, clearCookies: false });
                                setRestoringSession(false);
                                return;
                            }
                            updateLoopStore.setNextCurrentUserRefresh(60); // 1min
                            console.error(err);
                        } finally {
                            setSwrSessionRevalidating(false);
                        }
                    })();
                    return;
                }
            }
            if (isWeb) {
                setRestoringSession(true);
            }
            await applyAutoLoginDelay();
            // login at startup
            loginForm.value.loading = true;
            try {
                if (isWeb) {
                    const [, userResult] = await Promise.allSettled([authRequest.getConfig(), getCurrentUser()]);
                    if (userResult.status === 'rejected') {
                        updateLoopStore.setNextCurrentUserRefresh(60); // 1min
                        console.error(userResult.reason);
                    }
                } else {
                    await authRequest.getConfig();
                    try {
                        await getCurrentUser();
                    } catch (err) {
                        updateLoopStore.setNextCurrentUserRefresh(60); // 1min
                        console.error(err);
                    }
                }
            } finally {
                loginForm.value.loading = false;
                if (isWeb && !watchState.isLoggedIn) {
                    if (userStore.currentUser?.id && !twoFactorAuthDialogVisible.value) {
                        // Allow async loginComplete() -> initUserTables() to flip watchState.isLoggedIn without flashing login form.
                        clearRestoringSessionGuard();
                        restoringSessionGuardTimer = setTimeout(() => {
                            setRestoringSession(false);
                        }, 3000);
                    } else {
                        setRestoringSession(false);
                    }
                }
            }
        } else {
            setRestoringSession(false);
        }
    }

    async function clearCookiesTryLogin() {
        const isWebMode = typeof WEB !== 'undefined' && WEB;
        if (loginForm.value.lastUserLoggedIn) {
            const user = await getSavedCredentials(loginForm.value.lastUserLoggedIn);
            if (isWebMode && !user?.loginParams?.password) {
                // In Web mode passwords are never stored in cloud configs; avoid clearing the active
                // pre-2FA cookie and deleting the saved account card on a failed 2FA attempt.
                toast.error(t('message.auth.saved_credentials_invalid'));
                return;
            }
            await webApiService.clearCookies();
            if (user) {
                delete user.cookies;
                await relogin(user, {
                    shouldTrackLoginNetworkIssueHint: false
                });
            }
            return;
        }
        await webApiService.clearCookies();
    }

    async function resendEmail2fa() {
        if (loginForm.value.lastUserLoggedIn) {
            const user = await getSavedCredentials(loginForm.value.lastUserLoggedIn);
            if (user?.loginParams?.password) {
                await webApiService.clearCookies();
                delete user.cookies;
                relogin(user, {
                    shouldTrackLoginNetworkIssueHint: false
                })
                    .then(() => {
                        toast.success(t('message.auth.email_2fa_resent'));
                    })
                    .catch((err) => {
                        console.error('[auth] Failed to resend email 2FA:', err);
                    });
                return;
            }
        }
        toast.error(t('message.auth.email_2fa_no_credentials'));
        if (typeof WEB !== 'undefined' && WEB) {
            // Re-open the Email OTP prompt so the user can still enter an already-received code
            // instead of being stranded with a dismissed 2FA modal.
            promptEmailOTP();
        }
    }

    function resetLoginNetworkIssueHintState() {
        if (loginNetworkIssueHintToastId.value) {
            toast.dismiss(loginNetworkIssueHintToastId.value);
            loginNetworkIssueHintToastId.value = null;
        }
        loginNetworkIssueHintState.hinted = false;
        loginNetworkIssueHintState.timestamps = [];
        loginNetworkIssueHintState.lastAttemptFingerprint = '';
    }

    /**
     * @param {{ username?: string; password?: string; endpoint?: string; websocket?: string }} [params]
     * @returns {string}
     */
    function buildLoginNetworkIssueAttemptFingerprint(params = {}) {
        return [params.username ?? '', params.password ?? '', params.endpoint ?? '', params.websocket ?? ''].join(
            '\u0000'
        );
    }

    /**
     * @param {{ username?: string; password?: string; endpoint?: string; websocket?: string }} params
     */
    function resetLoginNetworkIssueHintStateIfCredentialsChanged(params) {
        const fingerprint = buildLoginNetworkIssueAttemptFingerprint(params);
        if (
            loginNetworkIssueHintState.lastAttemptFingerprint &&
            loginNetworkIssueHintState.lastAttemptFingerprint !== fingerprint
        ) {
            resetLoginNetworkIssueHintState();
        }
        loginNetworkIssueHintState.lastAttemptFingerprint = fingerprint;
    }

    /**
     * @param {Error & { status?: number; endpoint?: string }} err
     * @returns {boolean}
     */
    function shouldCountLoginFailureForNetworkHint(err) {
        if (!err || err.endpoint !== 'auth/user') {
            return false;
        }
        if (typeof err.message === 'string' && err.message.includes('Invalid Username/Email or Password')) {
            return false;
        }
        return [401].includes(err.status);
    }

    function maybeShowLoginNetworkIssueHint() {
        const now = Date.now();
        loginNetworkIssueHintState.timestamps = loginNetworkIssueHintState.timestamps.filter(
            (timestamp) => timestamp > now - loginNetworkIssueHintWindowMs
        );
        loginNetworkIssueHintState.timestamps.push(now);
        if (
            loginNetworkIssueHintState.hinted ||
            loginNetworkIssueHintState.timestamps.length < loginNetworkIssueHintThreshold
        ) {
            return;
        }
        loginNetworkIssueHintState.hinted = true;
        loginNetworkIssueHintToastId.value = toast.warning(t('message.auth.login_network_issue_hint_title'), {
            description: t('message.auth.login_network_issue_hint_description'),
            duration: Infinity,
            action: {
                label: t('common.actions.open'),
                onClick: () => AppApi.OpenLink(links.troubleshootingAuthUserConnectionIssues)
            }
        });
    }

    function enablePrimaryPasswordChange() {
        advancedSettingsStore.setEnablePrimaryPassword(!advancedSettingsStore.enablePrimaryPassword);

        enablePrimaryPasswordDialog.value.password = '';
        enablePrimaryPasswordDialog.value.rePassword = '';
        if (advancedSettingsStore.enablePrimaryPassword) {
            enablePrimaryPasswordDialog.value.visible = true;
        } else {
            modalStore
                .prompt({
                    title: t('prompt.primary_password.header'),
                    description: t('prompt.primary_password.description'),
                    inputType: 'password',
                    pattern: /[\s\S]{1,32}/
                })
                .then(async ({ ok, value }) => {
                    if (!ok) {
                        advancedSettingsStore.setEnablePrimaryPassword(true);
                        advancedSettingsStore.setEnablePrimaryPasswordConfigRepository(true);
                        return;
                    }

                    const savedCredentials = JSON.parse(await configRepository.getString('savedCredentials', '{}'));
                    for (const userId in savedCredentials) {
                        if (!savedCredentials[userId].loginParams.password) continue;
                        security
                            .decrypt(savedCredentials[userId].loginParams.password, value)
                            .then(async (pt) => {
                                credentialsToSave.value = {
                                    username: savedCredentials[userId].loginParams.username,
                                    password: pt
                                };
                                await updateStoredUser(savedCredentials[userId].user);
                                await configRepository.setBool('enablePrimaryPassword', false);
                            })
                            .catch(async () => {
                                advancedSettingsStore.setEnablePrimaryPassword(true);
                                advancedSettingsStore.setEnablePrimaryPasswordConfigRepository(true);
                            });
                    }
                })
                .catch((err) => {
                    console.error(err);
                    advancedSettingsStore.setEnablePrimaryPassword(true);
                    advancedSettingsStore.setEnablePrimaryPasswordConfigRepository(true);
                });
        }
    }
    async function setPrimaryPassword() {
        await configRepository.setBool('enablePrimaryPassword', advancedSettingsStore.enablePrimaryPassword);
        enablePrimaryPasswordDialog.value.visible = false;
        if (advancedSettingsStore.enablePrimaryPassword) {
            const key = enablePrimaryPasswordDialog.value.password;
            const savedCredentials = await getAllSavedCredentials();
            for (const userId in savedCredentials) {
                if (!savedCredentials[userId].loginParams.password) continue;
                security.encrypt(savedCredentials[userId].loginParams.password, key).then((ct) => {
                    credentialsToSave.value = {
                        username: savedCredentials[userId].loginParams.username,
                        password: ct
                    };
                    updateStoredUser(savedCredentials[userId].user);
                });
            }
        }
    }

    /**
     * @param user
     */
    async function updateStoredUser(user) {
        // Logout clears session flags before calling this method. Keep the guard on the object itself.
        if (user && user === projectedUser) return;
        const isWeb = typeof WEB !== 'undefined' && WEB;
        const savedCredentials = await getAllSavedCredentials();
        if (credentialsToSave.value) {
            const nextLoginParams = {
                username: '',
                password: '',
                endpoint: '',
                websocket: '',
                ...savedCredentials[user.id]?.loginParams,
                ...credentialsToSave.value
            };
            if (isWeb) {
                // Never persist plaintext VRChat passwords or cookies in unencrypted cloud config_bundles;
                // WEB sessions are persisted solely by the server-side AES-256-GCM cloud_cookie_vault.
                nextLoginParams.password = '';
            }
            savedCredentials[user.id] = {
                user,
                loginParams: nextLoginParams
            };
            credentialsToSave.value = null;
        } else if (typeof savedCredentials[user.id] !== 'undefined') {
            savedCredentials[user.id].user = user;
            if (isWeb) {
                delete savedCredentials[user.id].cookies;
                if (savedCredentials[user.id].loginParams) {
                    savedCredentials[user.id].loginParams.password = '';
                }
            } else {
                savedCredentials[user.id].cookies = await webApiService.getCookies();
            }
        }
        if (isWeb) {
            for (const entry of Object.values(savedCredentials)) {
                if (!entry || typeof entry !== 'object') continue;
                delete entry.cookies;
                if (entry.loginParams && typeof entry.loginParams === 'object') {
                    entry.loginParams.password = '';
                }
            }
        }
        const jsonCredentialsArray = JSON.stringify(savedCredentials);
        await configRepository.setString('savedCredentials', jsonCredentialsArray);
        loginForm.value.lastUserLoggedIn = user.id;
        await configRepository.setString('lastUserLoggedIn', user.id);
    }

    function queueSaveCredentials() {
        if (loginForm.value.saveCredentials) {
            credentialsToSave.value = {};
        }
    }

    async function migrateStoredUsers() {
        const savedCredentials = await getAllSavedCredentials();
        for (const name in savedCredentials) {
            const userId = savedCredentials[name]?.user?.id;
            if (userId && userId !== name) {
                savedCredentials[userId] = savedCredentials[name];
                delete savedCredentials[name];
            }
        }
        await configRepository.setString('savedCredentials', JSON.stringify(savedCredentials));
    }

    /**
     * @param args
     */
    function checkPrimaryPassword(args) {
        return new Promise((resolve, reject) => {
            if (!advancedSettingsStore.enablePrimaryPassword) {
                resolve(args.password);
                return;
            }
            modalStore
                .prompt({
                    title: t('prompt.primary_password.header'),
                    description: t('prompt.primary_password.description'),
                    inputType: 'password',
                    pattern: /[\s\S]{1,32}/
                })
                .then(({ ok, value }) => {
                    if (!ok) {
                        reject(new Error('primary password prompt cancelled'));
                        return;
                    }
                    security.decrypt(args.password, value).then(resolve).catch(reject);
                })
                .catch(reject);
        });
    }

    async function toggleCustomEndpoint() {
        await configRepository.setBool('VRCX_enableCustomEndpoint', enableCustomEndpoint.value);
        loginForm.value.endpoint = '';
        loginForm.value.websocket = '';
    }

    function logout() {
        modalStore
            .confirm({
                description: t('confirm.logout'),
                title: 'Confirm'
            })
            .then(({ ok }) => {
                if (!ok) return;
                const existingStyle = document.getElementById('login-container-style');
                if (existingStyle) {
                    existingStyle.parentNode.removeChild(existingStyle);
                }
                handleLogoutEvent().catch((err) => {
                    console.error('[auth] Logout flow failed:', err);
                });
            })
            .catch(() => {});
    }

    /**
     * @param user
     */
    async function relogin(user, { shouldTrackLoginNetworkIssueHint = !attemptingAutoLogin.value } = {}) {
        const { loginParams } = user;
        if (user.cookies) {
            await webApiService.setCookies(user.cookies);
        }
        loginForm.value.lastUserLoggedIn = user.user.id; // for resend email 2fa
        const isWebMode = typeof WEB !== 'undefined' && WEB;
        if (!isWebMode && loginParams.endpoint) {
            AppDebug.endpointDomain = loginParams.endpoint;
            AppDebug.websocketDomain = loginParams.websocket;
        } else {
            AppDebug.endpointDomain = AppDebug.endpointDomainVrchat;
            AppDebug.websocketDomain = AppDebug.websocketDomainVrchat;
        }

        loginForm.value.loading = true;
        try {
            let password = loginParams.password;
            if (shouldTrackLoginNetworkIssueHint) {
                resetLoginNetworkIssueHintStateIfCredentialsChanged({
                    username: loginParams.username,
                    password,
                    endpoint: loginParams.endpoint,
                    websocket: loginParams.websocket
                });
            }
            if (advancedSettingsStore.enablePrimaryPassword && password) {
                try {
                    password = await checkPrimaryPassword(loginParams);
                } catch (err) {
                    toast.error(t('message.auth.incorrect_primary_password'));
                    throw err;
                }
            }

            await authRequest.getConfig();
            const isWebMode = typeof WEB !== 'undefined' && WEB;
            try {
                if (password) {
                    await authLogin({
                        username: loginParams.username,
                        password,
                        endpoint: loginParams.endpoint,
                        websocket: loginParams.websocket
                    });
                } else {
                    if (isWebMode) {
                        // Web mode strips plaintext passwords & per-account cookies from savedCredentials.
                        // Probe /auth/user via WebApi directly (bypassing request.js's 401 handleAutoLogin side-effects)
                        // so we verify the active cloud cookie vault belongs to the selected account before reusing it.
                        let activeUserId = '';
                        let probeStatus = 0;
                        try {
                            const endpointBase = String(
                                AppDebug.endpointDomain || AppDebug.endpointDomainVrchat || 'https://api.vrchat.cloud/api/1'
                            ).replace(/\/+$/, '');
                            const rawProbe = await window.WebApi?.ExecuteJson?.(
                                JSON.stringify({
                                    url: `${endpointBase}/auth/user`,
                                    method: 'GET',
                                    bypassCache: true
                                })
                            );
                            const parsedProbe = typeof rawProbe === 'string' ? JSON.parse(rawProbe) : rawProbe;
                            probeStatus = Number(parsedProbe?.status || 0);
                            if (probeStatus >= 200 && probeStatus < 300 && parsedProbe?.message) {
                                const userJson = JSON.parse(parsedProbe.message);
                                activeUserId = typeof userJson?.id === 'string' ? userJson.id : '';
                            }
                        } catch {
                            probeStatus = 0;
                        }
                        if (
                            probeStatus === 401 ||
                            (probeStatus >= 200 && probeStatus < 300 && (!activeUserId || activeUserId !== user.user.id))
                        ) {
                            const mismatchErr = Object.assign(
                                new Error('Saved account requires password re-entry in Web mode'),
                                { status: 401, isWebAccountMismatch: true }
                            );
                            throw mismatchErr;
                        }
                        if (probeStatus < 200 || probeStatus >= 300) {
                            throw Object.assign(
                                new Error(`Unable to verify Web session (HTTP ${probeStatus || 'network error'})`),
                                { status: probeStatus || 0 }
                            );
                        }
                    }
                    // stops the 401 from starting a second auto login
                    attemptingAutoLogin.value = true;
                    try {
                        await getCurrentUser();
                    } finally {
                        attemptingAutoLogin.value = false;
                    }
                }
            } catch (err) {
                if (err?.isWebAccountMismatch) {
                    if (watchState.isLoggedIn) {
                        await handleLogoutEvent();
                    }
                    throw err;
                }
                if (shouldTrackLoginNetworkIssueHint && shouldCountLoginFailureForNetworkHint(err)) {
                    maybeShowLoginNetworkIssueHint();
                }
                if (err.message.includes('Check your email')) {
                    toast.error(t('message.auth.check_your_email'));
                }
                await handleLogoutEvent();
                throw err;
            }
        } catch (err) {
            const isWebMode = typeof WEB !== 'undefined' && WEB;
            const sessionExpired = !loginParams.password && err.status === 401;
            if (sessionExpired && isWebMode) {
                // Web mode strips plaintext passwords & cookies from cloud savedCredentials; prefill username
                // and ask the user to re-enter their password instead of permanently deleting the saved account.
                loginForm.value.username = loginParams.username || user.user?.username || '';
                toast.error(t('message.auth.saved_credentials_invalid'));
            } else if (sessionExpired || err.message?.includes('Invalid Username/Email or Password')) {
                toast.error(t('message.auth.saved_credentials_invalid'));
                await deleteSavedLogin(user.user.id);
            }
            throw err;
        } finally {
            loginForm.value.loading = false;
        }
    }

    /**
     * @param userId
     */
    async function deleteSavedLogin(userId) {
        const savedCredentials = await getAllSavedCredentials();
        delete savedCredentials[userId];
        // Disable primary password when no account is available.
        if (Object.keys(savedCredentials).length === 0) {
            advancedSettingsStore.setEnablePrimaryPassword(false);
            advancedSettingsStore.setEnablePrimaryPasswordConfigRepository(false);
        }
        await configRepository.setString('savedCredentials', JSON.stringify(savedCredentials));
        toast.success(t('message.auth.account_removed'));
    }

    async function login() {
        // TODO: remove/refactor saveCredentials & primaryPassword (security)
        await webApiService.clearCookies();
        if (!loginForm.value.loading) {
            loginForm.value.loading = true;
            resetLoginNetworkIssueHintStateIfCredentialsChanged({
                username: loginForm.value.username,
                password: loginForm.value.password,
                endpoint: loginForm.value.endpoint,
                websocket: loginForm.value.websocket
            });
            const isWeb = typeof WEB !== 'undefined' && WEB;
            if (!isWeb && loginForm.value.endpoint) {
                AppDebug.endpointDomain = loginForm.value.endpoint;
                AppDebug.websocketDomain = loginForm.value.websocket;
            } else {
                AppDebug.endpointDomain = AppDebug.endpointDomainVrchat;
                AppDebug.websocketDomain = AppDebug.websocketDomainVrchat;
            }
            try {
                await authRequest.getConfig();
                if (!isWeb && loginForm.value.saveCredentials && advancedSettingsStore.enablePrimaryPassword) {
                    try {
                        const { ok, value } = await modalStore.prompt({
                            title: t('prompt.primary_password.header'),
                            description: t('prompt.primary_password.description'),
                            inputType: 'password',
                            pattern: /[\s\S]{1,32}/
                        });
                        if (ok) {
                            const rawSaved = await configRepository.getString('savedCredentials');
                            const parsedSaved = rawSaved ? JSON.parse(rawSaved) : {};
                            const savedCredentials =
                                parsedSaved && typeof parsedSaved === 'object' ? parsedSaved : {};
                            const saveCredential = Object.values(savedCredentials).find(
                                (credential) => credential?.loginParams?.password
                            );
                            if (saveCredential) {
                                await security.decrypt(saveCredential.loginParams.password, value);
                            }
                            const pwd = await security.encrypt(loginForm.value.password, value);
                            try {
                                await authLogin({
                                    username: loginForm.value.username,
                                    password: loginForm.value.password,
                                    endpoint: loginForm.value.endpoint,
                                    websocket: loginForm.value.websocket,
                                    saveCredentials: loginForm.value.saveCredentials,
                                    cipher: pwd
                                });
                            } catch (err) {
                                if (shouldCountLoginFailureForNetworkHint(err)) {
                                    maybeShowLoginNetworkIssueHint();
                                }
                                throw err;
                            }
                        }
                    } catch {
                        // prompt cancelled or crypto failed
                    }
                } else {
                    try {
                        await authLogin({
                            username: loginForm.value.username,
                            password: loginForm.value.password,
                            endpoint: loginForm.value.endpoint,
                            websocket: loginForm.value.websocket,
                            saveCredentials: loginForm.value.saveCredentials
                        });
                    } catch (err) {
                        if (shouldCountLoginFailureForNetworkHint(err)) {
                            maybeShowLoginNetworkIssueHint();
                        }
                        if (err.message.includes('Check your email')) {
                            toast.error(t('message.auth.check_your_email'));
                        }
                        throw err;
                    }
                }
            } finally {
                loginForm.value.loading = false;
            }
        }
    }

    function promptTOTP() {
        if (twoFactorAuthDialogVisible.value) {
            return;
        }
        setRestoringSession(false);
        AppApi.FlashWindow();
        twoFactorAuthDialogVisible.value = true;
        modalStore
            .otpPrompt({
                title: t('prompt.totp.header'),
                description: t('prompt.totp.description'),
                mode: 'totp',
                cancelText: t('prompt.totp.use_otp'),
                confirmText: t('prompt.totp.verify')
            })
            .then(({ ok, reason, value }) => {
                twoFactorAuthDialogVisible.value = false;

                if (reason === 'cancel') {
                    promptOTP();
                    return;
                }
                if (!ok) return;

                authRequest
                    .verifyTOTP({
                        code: value.trim()
                    })
                    .then(() => {
                        getCurrentUser();
                    })
                    .catch((err) => {
                        console.error(err);
                        if (typeof WEB !== 'undefined' && WEB) {
                            promptTOTP();
                        } else {
                            clearCookiesTryLogin();
                        }
                    });
            })
            .catch(() => {
                twoFactorAuthDialogVisible.value = false;
            });
    }

    function promptOTP() {
        if (twoFactorAuthDialogVisible.value) {
            return;
        }
        setRestoringSession(false);
        twoFactorAuthDialogVisible.value = true;
        modalStore
            .otpPrompt({
                title: t('prompt.otp.header'),
                description: t('prompt.otp.description'),
                mode: 'otp',
                cancelText: t('prompt.otp.use_totp'),
                confirmText: t('prompt.otp.verify')
            })
            .then(({ ok, reason, value }) => {
                twoFactorAuthDialogVisible.value = false;

                if (reason === 'cancel') {
                    promptTOTP();
                    return;
                }
                if (!ok) return;

                authRequest
                    .verifyOTP({
                        code: `${value.slice(0, 4)}-${value.slice(4)}`
                    })
                    .then(() => {
                        getCurrentUser();
                    })
                    .catch((err) => {
                        console.error(err);
                        if (typeof WEB !== 'undefined' && WEB) {
                            promptOTP();
                        } else {
                            clearCookiesTryLogin();
                        }
                    });
            })
            .catch(() => {
                twoFactorAuthDialogVisible.value = false;
            });
    }

    function promptEmailOTP() {
        if (twoFactorAuthDialogVisible.value) {
            return;
        }
        setRestoringSession(false);
        AppApi.FlashWindow();
        twoFactorAuthDialogVisible.value = true;
        modalStore
            .otpPrompt({
                title: t('prompt.email_otp.header'),
                description: t('prompt.email_otp.description'),
                mode: 'emailOtp',
                cancelText: t('prompt.email_otp.resend'),
                confirmText: t('prompt.email_otp.verify')
            })
            .then(({ ok, reason, value }) => {
                twoFactorAuthDialogVisible.value = false;

                if (reason === 'cancel') {
                    resendEmail2fa();
                    return;
                }
                if (!ok) return;

                authRequest
                    .verifyEmailOTP({
                        code: value.trim()
                    })
                    .then(() => {
                        getCurrentUser();
                    })
                    .catch((err) => {
                        console.error(err);
                        promptEmailOTP();
                    });
            })
            .catch(() => {
                twoFactorAuthDialogVisible.value = false;
            });
    }

    /**
     * @param {{
     *     username: string;
     *     password: string;
     *     endpoint: string;
     *     websocket: string;
     *     saveCredentials?: any;
     *     cipher?: string;
     * }} params
     *   credential to login
     * @returns {Promise<{ origin: boolean; json: any }>}
     */
    function authLogin(params) {
        let { username, password, endpoint, websocket, saveCredentials, cipher } = params;
        const auth = btoa(`${encodeURIComponent(username)}:${encodeURIComponent(password)}`);
        if (saveCredentials) {
            params.saveCredentials = false;
            if (cipher) {
                password = cipher;
            }
            credentialsToSave.value = {
                username,
                password,
                endpoint,
                websocket
            };
        }
        return request('auth/user', {
            method: 'GET',
            headers: {
                Authorization: `Basic ${auth}`
            }
        }).then((json) => {
            const args = {
                json,
                origin: true
            };
            handleCurrentUserUpdate(json);
            return args;
        });
    }

    /**
     * @param json
     */
    async function handleCurrentUserUpdate(json) {
        pendingStartup = null;
        cloudState.startupViewerId = '';
        if (json.requiresTwoFactorAuth) {
            setTwoFactorFallbackActive(true);
            bumpAuthSessionEpoch();
            if (watchState.isLoggedIn) {
                watchState.isLoggedIn = false;
                watchState.isFriendsLoaded = false;
                watchState.isFavoritesLoaded = false;
                if (typeof WEB !== 'undefined' && WEB) {
                    resetCloudDatabaseState({ clearUserVars: true });
                    await clearUserScopedSwrCache();
                }
            }
            if (json.requiresTwoFactorAuth.includes('emailOtp')) {
                promptEmailOTP();
            } else {
                promptTOTP();
            }
            return;
        }
        setTwoFactorFallbackActive(false);
        const currentLoggedInId = userStore.currentUser?.id || '';
        if (watchState.isLoggedIn && currentLoggedInId && json?.id && json.id !== currentLoggedInId) {
            // Backend cookie switched to a different VRChat account than the browser SWR cache:
            // wipe local memory & SWR state (preserving the active server cookie & keeping account switch clean),
            // then run the full first-login initialization for the new user ID.
            await runLogoutFlow({ silent: true, clearCookies: false, clearLastUser: false });
        }
        projectedUser = null;
        runLoginSuccessFlow(json);
    }

    async function handleAutoLogin() {
        const canAutoLogin = await vrcxStore.waitForDatabaseInit();
        if (!canAutoLogin) {
            console.warn('Skipping auto-login because database initialization did not complete successfully.');
            return;
        }
        await runHandleAutoLoginFlow();
    }

    async function applyAutoLoginDelay() {
        if (!generalSettingsStore.autoLoginDelayEnabled) {
            return;
        }
        const seconds = generalSettingsStore.autoLoginDelaySeconds;
        if (!seconds || seconds <= 0) {
            return;
        }
        let toastId = null;
        for (let remaining = seconds; remaining > 0; remaining--) {
            if (toastId) {
                toast.dismiss(toastId);
            }
            toastId = toast.info(
                t('message.auto_login_delay_countdown', {
                    seconds: remaining
                }),
                { duration: Infinity }
            );
            await new Promise((resolve) => {
                workerTimers.setTimeout(resolve, 1000);
            });
        }
        if (toastId) {
            toast.dismiss(toastId);
        }
    }

    async function loginComplete() {
        if (!userStore.currentUser?.id) {
            console.error('No current user after login complete, aborting post-login flow.');
            return;
        }
        await database.initUserTables(userStore.currentUser.id);
        advancedSettingsStore.runAvatarAutoCleanup(userStore.currentUser.id);
        watchState.isLoggedIn = true;
        AppApi.CheckGameRunning(); // restore state from hot-reload

        // Avoid full 10-year activity history D1 rebuild on every Web page reload; Activity page builds on demand.
        if (typeof WEB === 'undefined' || !WEB) {
            activityStore.startFullCacheBuild(userStore.currentUser.id);
        }
    }

    /**
     * @param {object} value Latest config payload.
     */
    function setCachedConfig(value) {
        cachedConfig.value = value;
    }

    /**
     * @param {boolean} value Auto-login attempt flag.
     */
    function setAttemptingAutoLogin(value) {
        attemptingAutoLogin.value = value;
    }

    async function getPermissions() {
        const permissions = await authRequest.getPermissions();
        if (permissions['permission-user-stickers']?.max) {
            cachedPermissions.value.maxUserStickers = permissions['permission-user-stickers'].max;
        }
        if (permissions['permission-user-emoji']?.max) {
            cachedPermissions.value.maxUserEmoji = permissions['permission-user-emoji'].max;
        }
        if (permissions['permission-user-gallery']?.max) {
            cachedPermissions.value.maxUserGallery = permissions['permission-user-gallery'].max;
        }
        if (permissions['permission-user-icons']?.max) {
            cachedPermissions.value.maxUserIcons = permissions['permission-user-icons'].max;
        }
        if (permissions['permission-user-prints']?.max) {
            cachedPermissions.value.maxUserPrints = permissions['permission-user-prints'].max;
        }
    }

    return {
        takeCloudStartup,
        autoLoginAttempts,
        loginForm,
        enablePrimaryPasswordDialog,
        credentialsToSave,
        twoFactorAuthDialogVisible,
        cachedConfig,
        cachedPermissions,
        enableCustomEndpoint,
        attemptingAutoLogin,
        restoringSession,

        clearCookiesTryLogin,
        setRestoringSession,
        resendEmail2fa,
        enablePrimaryPasswordChange,
        setPrimaryPassword,
        updateStoredUser,
        queueSaveCredentials,
        migrateStoredUsers,
        checkPrimaryPassword,
        autoLoginAfterMounted,
        toggleCustomEndpoint,
        logout,
        relogin,
        deleteSavedLogin,
        login,
        handleAutoLogin,
        handleLogoutEvent,
        handleCurrentUserUpdate,
        loginComplete,
        getAllSavedCredentials,
        getSavedCredentials,
        setCachedConfig,
        setAttemptingAutoLogin,
        getPermissions
    };
});
