import {
    clamp2faTrustSeconds,
    clearCloudStorageDegraded,
    cloudState,
    markCloudStorageDegraded,
    setWsAutoConnectHandler,
    syncGameRunningBridge
} from './cloudState.js';

/** @type {WebSocket | null} */
let hubSocket = null;
/** @type {ReturnType<typeof setInterval> | null} */
let pingTimer = null;
/** @type {ReturnType<typeof setTimeout> | null} */
let reconnectTimer = null;
let reconnectDelayMs = 2000;
let consecutiveWsFailures = 0;

/** @type {Array<(event: any) => void>} */
const gameLogListeners = [];
/** @type {Array<(msg: any) => void>} */
const commandResultListeners = [];
/** @type {Array<(msg: any) => void>} */
const chatEventListeners = [];
/** @type {Array<() => void>} */
const unauthorizedListeners = [];

export function onCloudUnauthorized(listener) {
    unauthorizedListeners.push(listener);
    return () => {
        const idx = unauthorizedListeners.indexOf(listener);
        if (idx >= 0) unauthorizedListeners.splice(idx, 1);
    };
}

export function onCloudGameLogEvent(listener) {
    gameLogListeners.push(listener);
    return () => {
        const idx = gameLogListeners.indexOf(listener);
        if (idx >= 0) gameLogListeners.splice(idx, 1);
    };
}

export function onCloudCommandResult(listener) {
    commandResultListeners.push(listener);
    return () => {
        const idx = commandResultListeners.indexOf(listener);
        if (idx >= 0) commandResultListeners.splice(idx, 1);
    };
}

export function onCloudChatEvent(listener) {
    chatEventListeners.push(listener);
    return () => {
        const idx = chatEventListeners.indexOf(listener);
        if (idx >= 0) chatEventListeners.splice(idx, 1);
    };
}

function applyAuthMeSnapshot(authData) {
    if (!authData || typeof authData !== 'object') return;
    if (authData.authMode) cloudState.authMode = authData.authMode;
    if (authData.primaryAuthenticated !== undefined) {
        cloudState.primaryAuthenticated = Boolean(authData.primaryAuthenticated);
    }
    cloudState.requiresTotp = Boolean(authData.requiresTotp);
    if (authData.totpGateEnabled !== undefined) {
        cloudState.totpGateEnabled = Boolean(authData.totpGateEnabled);
    }
    if (authData.totpVerified !== undefined) {
        cloudState.totpVerified = Boolean(authData.totpVerified);
    }
    if (authData.envTotpConfigured !== undefined) {
        cloudState.envTotpConfigured = Boolean(authData.envTotpConfigured);
    }
    if (authData.defaultTrustSeconds !== undefined) {
        cloudState.default2faTrustSeconds = clamp2faTrustSeconds(authData.defaultTrustSeconds);
    }
    if (authData.trustExpiresAt !== undefined) {
        cloudState.totpTrustExpiresAt = typeof authData.trustExpiresAt === 'string' ? authData.trustExpiresAt : '';
    }
    if (authData.staticPasscodeGateEnabled !== undefined) {
        cloudState.staticPasscodeGateEnabled = Boolean(authData.staticPasscodeGateEnabled);
    }
    if (authData.staticPasscodeVerified !== undefined) {
        cloudState.staticPasscodeVerified = Boolean(authData.staticPasscodeVerified);
    }
    if (authData.staticPasscodeDefaultTrustSeconds !== undefined) {
        cloudState.staticPasscodeDefaultTrustSeconds = clamp2faTrustSeconds(authData.staticPasscodeDefaultTrustSeconds);
    }
    if (authData.staticPasscodeTrustExpiresAt !== undefined) {
        cloudState.staticPasscodeTrustExpiresAt =
            typeof authData.staticPasscodeTrustExpiresAt === 'string' ? authData.staticPasscodeTrustExpiresAt : '';
    }
    if (authData.emergencyTokensEnabled !== undefined) {
        cloudState.emergencyTokensEnabled = Boolean(authData.emergencyTokensEnabled);
    }
    if (authData.emergencyTokensAvailable !== undefined) {
        cloudState.emergencyTokensAvailable = Boolean(authData.emergencyTokensAvailable);
    }
    if (typeof authData.emergencyTokensRemaining === 'number') {
        cloudState.emergencyTokensRemaining = authData.emergencyTokensRemaining;
    }
    if (typeof authData.emergencyTokensTotal === 'number') {
        cloudState.emergencyTokensTotal = authData.emergencyTokensTotal;
    }
}

let unauthorizedProbeInFlight = false;

function probeAuthStateAfterUnauthorized() {
    if (unauthorizedProbeInFlight || typeof fetch !== 'function') return;
    unauthorizedProbeInFlight = true;
    fetch('/api/auth/me', {
        credentials: 'include',
        cache: 'no-store',
        redirect: 'manual'
    })
        .then(async (res) => {
            if (res.type === 'opaqueredirect' || (res.status >= 300 && res.status < 400)) {
                cloudState.authMode = 'cloudflare_access';
                cloudState.primaryAuthenticated = false;
                return;
            }
            const json = await res.json().catch(() => null);
            if (json?.data) {
                applyAuthMeSnapshot(json.data);
            }
        })
        .catch(() => {
            // Non-fatal: unlock overlay still shows with last known state
        })
        .finally(() => {
            unauthorizedProbeInFlight = false;
        });
}

function handleCloudUnauthorized(probeAuth = false) {
    cloudState.authenticated = false;
    cloudState.authCheckFailed = false;
    cloudState.authCheckError = '';
    cloudState.hubDialogOpen = false;
    cloudState.emergencyTokensRemaining = 0;
    cloudState.emergencyTokensTotal = 0;
    clearCloudStorageDegraded();
    cloudState.agentsOnline = [];
    cloudState.wsAgentsOnline = [];
    cloudState.deviceLastSeen = {};
    cloudState.deviceStates = {};
    disconnectCloudHubWs();
    syncGameRunningBridge();
    for (const fn of unauthorizedListeners) {
        try {
            fn();
        } catch {
            // Ignore listener cleanup errors
        }
    }
    if (probeAuth) {
        probeAuthStateAfterUnauthorized();
    }
}

/**
 * Same-origin authenticated JSON API call to the Cloudflare Worker backend.
 *
 * @template [T=any]
 * @param {string} path
 * @param {RequestInit & { json?: unknown; rawEnvelope?: boolean }} [options]
 * @returns {Promise<T>}
 */
export async function cloudFetch(path, options = {}) {
    const { json: jsonPayload, rawEnvelope = false, ...restOptions } = options;
    const headers = new Headers(restOptions.headers || {});
    let body = restOptions.body;
    if (jsonPayload !== undefined) {
        headers.set('Content-Type', 'application/json');
        body = JSON.stringify(jsonPayload);
    }

    /** @type {RequestInit} */
    const fetchInit = {
        ...restOptions,
        headers,
        body,
        credentials: 'include',
        redirect: 'manual'
    };

    const res = await fetch(path, fetchInit);

    // Worker API routes never emit 3xx redirects; any redirect or opaqueredirect (including on /api/auth/me)
    // indicates an outer Cloudflare Access login gate intercepting the request.
    if (res.type === 'opaqueredirect' || (res.status >= 300 && res.status < 400)) {
        cloudState.authMode = 'cloudflare_access';
        handleCloudUnauthorized();
        const err = new Error('Cloudflare Access authentication required');
        // @ts-ignore attach error code for callers
        err.code = 'CLOUDFLARE_ACCESS_REQUIRED';
        // @ts-ignore
        err.status = res.status || 302;
        throw err;
    }

    if (res.status === 401 && !path.startsWith('/api/auth/')) {
        handleCloudUnauthorized(true);
        throw new Error('Cloud authentication required');
    }

    const degradedHeader = res.headers?.get?.('X-VRCX-Storage-Degraded') || '';
    const requestMethod = String(options.method || 'GET').toUpperCase();
    if (degradedHeader) {
        markCloudStorageDegraded(degradedHeader);
    }

    const text = await res.text();
    let parsed;
    try {
        parsed = text ? JSON.parse(text) : {};
    } catch {
        throw new Error(`Invalid JSON from ${path} (HTTP ${res.status})`);
    }

    if (res.status === 507 || parsed?.error?.code === 'STORAGE_READ_ONLY') {
        markCloudStorageDegraded(parsed?.error?.reason || degradedHeader || 'storage_full');
    } else if (
        res.ok &&
        !degradedHeader &&
        requestMethod !== 'GET' &&
        requestMethod !== 'HEAD' &&
        !path.startsWith('/api/vrc/') &&
        !path.startsWith('/api/auth/') &&
        !path.startsWith('/api/stats/uptime')
    ) {
        clearCloudStorageDegraded();
    }

    if (!res.ok || parsed?.ok === false) {
        const msg = parsed?.error?.message || `Request failed (${res.status})`;
        const err = new Error(msg);
        // @ts-ignore attach error code for callers
        err.code = parsed?.error?.code || `HTTP_${res.status}`;
        // @ts-ignore
        err.status = res.status;
        if (parsed?.error?.quota && typeof parsed.error.quota === 'object') {
            // @ts-ignore attach latest quota snapshot on quota-related errors
            err.quota = parsed.error.quota;
        }
        throw err;
    }

    if (rawEnvelope) {
        return parsed;
    }
    return parsed.data;
}

function dispatchLiveGameState() {
    syncGameRunningBridge();
}

export function connectCloudHubWs() {
    if (typeof window === 'undefined' || !cloudState.authenticated) {
        return;
    }
    if (hubSocket && (hubSocket.readyState === WebSocket.OPEN || hubSocket.readyState === WebSocket.CONNECTING)) {
        return;
    }

    const proto = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
    const wsUrl = `${proto}//${window.location.host}/ws/web`;

    try {
        const ws = new WebSocket(wsUrl);
        hubSocket = ws;
        let wasOpened = false;

        ws.onopen = () => {
            wasOpened = true;
            consecutiveWsFailures = 0;
            cloudState.wsConnected = true;
            reconnectDelayMs = 2000;
            if (pingTimer) clearInterval(pingTimer);
            // Matches AgentHubDO setWebSocketAutoResponse("ping", "pong") — reduced to 120s to minimize WS messages.
            pingTimer = setInterval(() => {
                if (
                    ws.readyState === WebSocket.OPEN &&
                    (typeof document === 'undefined' || document.visibilityState === 'visible')
                ) {
                    ws.send('ping');
                }
            }, 120_000);
        };

        ws.onmessage = (event) => {
            if (event.data === 'pong' || typeof event.data !== 'string') {
                return;
            }
            let msg;
            try {
                msg = JSON.parse(event.data);
            } catch {
                return;
            }

            if (msg.type === 'agent.online' && msg.payload?.deviceId) {
                const deviceId = msg.payload.deviceId;
                cloudState.deviceLastSeen[deviceId] = Date.now();
                if (!cloudState.wsAgentsOnline.includes(deviceId)) {
                    cloudState.wsAgentsOnline.push(deviceId);
                }
                if (!cloudState.agentsOnline.includes(deviceId)) {
                    cloudState.agentsOnline.push(deviceId);
                }
                dispatchLiveGameState();
            } else if (msg.type === 'agent.offline' && msg.payload?.deviceId) {
                const deviceId = msg.payload.deviceId;
                cloudState.wsAgentsOnline = cloudState.wsAgentsOnline.filter((id) => id !== deviceId);
                delete cloudState.deviceLastSeen[deviceId];
                delete cloudState.deviceStates[deviceId];
                cloudState.agentsOnline = cloudState.agentsOnline.filter((id) => id !== deviceId);
                dispatchLiveGameState();
            } else if (msg.type === 'agent.state' && msg.payload?.deviceId) {
                const { deviceId, ...rest } = msg.payload;
                cloudState.deviceStates[deviceId] = {
                    state: rest,
                    updatedAt: new Date().toISOString()
                };
                cloudState.deviceLastSeen[deviceId] = Date.now();
                if (!cloudState.agentsOnline.includes(deviceId)) {
                    cloudState.agentsOnline.push(deviceId);
                }
                // Only WS-connected agents can serve /rpc/vrc-http; HTTP periodic sync agents must not wake DO on VRChat calls.
                if (rest.syncMode !== 'http' && !cloudState.wsAgentsOnline.includes(deviceId)) {
                    cloudState.wsAgentsOnline.push(deviceId);
                }
                dispatchLiveGameState();
            } else if (msg.type === 'gamelog.batch' && Array.isArray(msg.payload?.events)) {
                for (const ev of msg.payload.events) {
                    for (const fn of gameLogListeners) {
                        try {
                            fn(ev);
                        } catch (err) {
                            console.error('[cloud] gameLog listener error', err);
                        }
                    }
                }
            } else if (msg.type === 'cmd.result') {
                for (const fn of commandResultListeners) {
                    try {
                        fn(msg);
                    } catch (err) {
                        console.error('[cloud] cmd result listener error', err);
                    }
                }
            } else if (
                msg.type === 'chat.message' ||
                msg.type === 'chat.deleted' ||
                msg.type === 'chat.cleared' ||
                msg.type === 'chat.agent_status' ||
                msg.type === 'chat.config_updated'
            ) {
                for (const fn of chatEventListeners) {
                    try {
                        fn(msg);
                    } catch (err) {
                        console.error('[cloud] chat event listener error', err);
                    }
                }
            }
        };

        ws.onclose = async () => {
            cloudState.wsConnected = false;
            if (pingTimer) {
                clearInterval(pingTimer);
                pingTimer = null;
            }
            if (hubSocket === ws) {
                hubSocket = null;
            }
            if (!cloudState.authenticated) {
                return;
            }
            if (!wasOpened) {
                consecutiveWsFailures += 1;
                // Browser WebSocket hides HTTP 401/302 upgrade status; probe /api/auth/me with redirect:'manual'
                // so expired passcode sessions (401 / authenticated:false) AND expired Cloudflare Access sessions
                // (302 opaqueredirect to Access login) transition cleanly to the unlock screen.
                try {
                    const authRes = await fetch('/api/auth/me', {
                        credentials: 'include',
                        cache: 'no-store',
                        redirect: 'manual'
                    });
                    if (
                        authRes.type === 'opaqueredirect' ||
                        (authRes.status >= 300 && authRes.status < 400)
                    ) {
                        cloudState.authMode = 'cloudflare_access';
                        handleCloudUnauthorized();
                        return;
                    }
                    if (authRes.status === 401) {
                        handleCloudUnauthorized();
                        return;
                    }
                    const authJson = await authRes.json().catch(() => null);
                    const authData = authJson?.data;
                    if (authData && authData.authenticated === false) {
                        applyAuthMeSnapshot(authData);
                        handleCloudUnauthorized();
                        return;
                    }
                } catch {
                    // Transient network failure; fall through to bounded backoff reconnect below
                }
                // Stop endless reconnect loops after 6 consecutive unopened handshake failures;
                // future presence heartbeats or manual actions can call connectCloudHubWs() again.
                if (consecutiveWsFailures >= 6) {
                    return;
                }
            }
            if (cloudState.authenticated && !hubSocket) {
                if (reconnectTimer) clearTimeout(reconnectTimer);
                const delay = reconnectDelayMs;
                reconnectTimer = setTimeout(() => {
                    reconnectDelayMs = Math.min(reconnectDelayMs * 2, 30_000);
                    connectCloudHubWs();
                }, delay);
            }
        };

        ws.onerror = () => {
            try {
                ws.close();
            } catch {
                // Ignore
            }
        };
    } catch (err) {
        console.warn('[cloud] Failed to connect AgentHub WS:', err);
    }
}

export function disconnectCloudHubWs() {
    if (reconnectTimer) {
        clearTimeout(reconnectTimer);
        reconnectTimer = null;
    }
    if (pingTimer) {
        clearInterval(pingTimer);
        pingTimer = null;
    }
    if (hubSocket) {
        const sock = hubSocket;
        hubSocket = null;
        sock.onopen = null;
        sock.onmessage = null;
        sock.onclose = null;
        sock.onerror = null;
        try {
            sock.close(1000, 'logout');
        } catch {
            // Ignore
        }
    }
    cloudState.wsConnected = false;
    consecutiveWsFailures = 0;
}

setWsAutoConnectHandler(connectCloudHubWs);
