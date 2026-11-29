import { cloudState, syncGameRunningBridge } from './cloudState.js';

let listenersBound = false;

/**
 * Returns true only when hosted inside the Windows lightweight VRCX.Desktop shell
 * (zero overhead / zero requests in normal browsers).
 *
 * @returns {boolean}
 */
export function isDesktopShellHost() {
    if (typeof window === 'undefined') return false;
    return Boolean(window.__VRCX_DESKTOP_BRIDGE__);
}

/**
 * Authenticated local loopback call to the VRCX.Desktop C# gateway (`/desktop-bridge/*`).
 *
 * @template [T=any]
 * @param {string} path
 * @param {RequestInit & { json?: unknown }} [options]
 * @returns {Promise<T>}
 */
async function desktopBridgeFetch(path, options = {}) {
    const headers = new Headers(options.headers || {});
    const bridgeToken =
        typeof window !== 'undefined' && typeof window.__VRCX_DESKTOP_TOKEN__ === 'string'
            ? window.__VRCX_DESKTOP_TOKEN__
            : '';
    if (bridgeToken) {
        headers.set('X-Desktop-Bridge-Token', bridgeToken);
    }
    let body = options.body;
    if (options.json !== undefined) {
        headers.set('Content-Type', 'application/json');
        body = JSON.stringify(options.json);
    }
    const res = await fetch(path, {
        ...options,
        headers,
        body,
        cache: 'no-store'
    });
    const text = await res.text();
    let parsed = {};
    try {
        parsed = text ? JSON.parse(text) : {};
    } catch {
        throw new Error(`Invalid JSON from desktop bridge (${res.status})`);
    }
    if (!res.ok || parsed?.ok === false) {
        throw new Error(parsed?.error?.message || `Desktop bridge failed (${res.status})`);
    }
    return parsed.data;
}

function applyLocalGameStateSnapshot(gameState) {
    if (!gameState || typeof gameState !== 'object') return;
    cloudState.desktop.localVrcRunning = Boolean(gameState.vrcRunning);
    cloudState.desktop.localSteamVrRunning = Boolean(gameState.steamVrRunning);
    const vrcMs = typeof gameState.vrcStartedAt === 'string' && gameState.vrcStartedAt ? Date.parse(gameState.vrcStartedAt) : 0;
    const steamMs =
        typeof gameState.steamVrStartedAt === 'string' && gameState.steamVrStartedAt
            ? Date.parse(gameState.steamVrStartedAt)
            : 0;
    cloudState.desktop.localVrcStartedAtMs = Number.isFinite(vrcMs) && vrcMs > 0 ? vrcMs : 0;
    cloudState.desktop.localSteamVrStartedAtMs = Number.isFinite(steamMs) && steamMs > 0 ? steamMs : 0;
    if (gameState.cacheSizeBytes !== undefined) {
        cloudState.desktop.localCacheSizeBytes = Math.max(0, Number(gameState.cacheSizeBytes) || 0);
    }
    if (typeof gameState.cacheLocation === 'string') {
        cloudState.desktop.localCacheLocation = gameState.cacheLocation;
    }
    syncGameRunningBridge();
}

/**
 * Applies a status snapshot returned by the local VRCX.Desktop host into `cloudState.desktop`.
 *
 * @param {Record<string, any> | null | undefined} status
 */
export function applyDesktopStatusSnapshot(status) {
    if (!status || typeof status !== 'object') return;
    cloudState.desktop.active = true;
    cloudState.desktop.configured = Boolean(status.configured);
    cloudState.desktop.cloudUrl = typeof status.cloudUrl === 'string' ? status.cloudUrl : '';
    cloudState.desktop.deviceId = typeof status.deviceId === 'string' ? status.deviceId : '';
    cloudState.desktop.deviceName = typeof status.deviceName === 'string' ? status.deviceName : '';
    cloudState.desktop.syncMode =
        status.syncMode === 'background_autostart' ? 'background_autostart' : 'on_open';
    if (status.localDirectVrcApi !== undefined) {
        cloudState.desktop.localDirectVrcApi = Boolean(status.localDirectVrcApi);
    }
    if (status.minimizeToTrayOnClose !== undefined) {
        cloudState.desktop.minimizeToTrayOnClose = Boolean(status.minimizeToTrayOnClose);
    }
    if (status.writePngMetadata !== undefined) {
        cloudState.desktop.writePngMetadata = Boolean(status.writePngMetadata);
    }
    cloudState.desktop.pluginRunning = Boolean(status.pluginRunning);
    cloudState.desktop.pluginAutoStartRegistered = Boolean(status.pluginAutoStartRegistered);
    cloudState.desktop.proxyEnabled = Boolean(status.proxyEnabled);
    cloudState.desktop.proxyAddress = typeof status.proxyAddress === 'string' ? status.proxyAddress : '';
    cloudState.desktop.lastUploadAt = typeof status.lastUploadAt === 'string' ? status.lastUploadAt : '';
    cloudState.desktop.lastPullAt = typeof status.lastPullAt === 'string' ? status.lastPullAt : '';
    cloudState.desktop.lastRssSyncedAt =
        typeof status.lastRssSyncedAt === 'string' ? status.lastRssSyncedAt : cloudState.desktop.lastRssSyncedAt;
    cloudState.desktop.rssCachedChunks = Number(status.rssCachedChunks ?? 0) || 0;
    cloudState.desktop.lastError = typeof status.lastError === 'string' ? status.lastError : '';
    if (status.localGameState) {
        applyLocalGameStateSnapshot(status.localGameState);
    }
}

/**
 * Initializes the Desktop host bridge when running inside VRCX.Desktop WebView2.
 * Returns null immediately in normal web browsers without making any network requests.
 *
 * @returns {Promise<Record<string, any> | null>}
 */
export async function initDesktopBridge() {
    if (!isDesktopShellHost()) {
        cloudState.desktop.active = false;
        return null;
    }
    cloudState.desktop.active = true;
    if (!listenersBound && typeof window !== 'undefined') {
        listenersBound = true;
        window.addEventListener('vrcx-desktop-open-settings', () => {
            cloudState.desktop.dialogOpen = true;
            refreshDesktopBridgeStatus().catch(() => {});
        });
    }
    return refreshDesktopBridgeStatus();
}

export async function refreshDesktopBridgeStatus() {
    if (!isDesktopShellHost()) return null;
    const status = await desktopBridgeFetch('/desktop-bridge/status');
    applyDesktopStatusSnapshot(status);
    return status;
}

export async function testDesktopCloudConnection(payload) {
    return desktopBridgeFetch('/desktop-bridge/test-connection', {
        method: 'POST',
        json: payload
    });
}

export async function saveDesktopCloudConfig(payload) {
    const status = await desktopBridgeFetch('/desktop-bridge/config', {
        method: 'POST',
        json: payload
    });
    applyDesktopStatusSnapshot(status);
    return status;
}

export async function updateDesktopSyncMode(syncMode) {
    const status = await desktopBridgeFetch('/desktop-bridge/sync-mode', {
        method: 'POST',
        json: { syncMode }
    });
    applyDesktopStatusSnapshot(status);
    return status;
}

export async function triggerDesktopSyncNow() {
    const status = await desktopBridgeFetch('/desktop-bridge/sync-now', {
        method: 'POST',
        json: {}
    });
    applyDesktopStatusSnapshot(status);
    return status;
}

export async function desktopVrcExecute(options) {
    return desktopBridgeFetch('/desktop-bridge/vrc/execute', {
        method: 'POST',
        json: options
    });
}

export async function desktopVrcGetCookies() {
    const data = await desktopBridgeFetch('/desktop-bridge/vrc/cookies');
    return typeof data?.cookies === 'string' ? data.cookies : '';
}

export async function desktopVrcSetCookies(cookies) {
    return desktopBridgeFetch('/desktop-bridge/vrc/cookies', {
        method: 'PUT',
        json: { cookies: cookies || '' }
    });
}

export async function desktopVrcClearCookies() {
    return desktopBridgeFetch('/desktop-bridge/vrc/cookies', {
        method: 'DELETE'
    });
}

export async function desktopNativeUpdateDiscord(payload) {
    return desktopBridgeFetch('/desktop-bridge/native/discord', {
        method: 'POST',
        json: payload
    });
}

export async function desktopNativeProbeGameState(forceCacheScan = false) {
    if (!isDesktopShellHost()) return null;
    const qs = forceCacheScan ? '?forceCacheScan=1' : '';
    const state = await desktopBridgeFetch(`/desktop-bridge/native/game-state${qs}`);
    applyLocalGameStateSnapshot(state);
    return state;
}

export async function desktopNativeLaunchVrc(launchUrl, desktopMode = false) {
    return desktopBridgeFetch('/desktop-bridge/native/launch-vrc', {
        method: 'POST',
        json: { launchUrl, desktopMode: Boolean(desktopMode) }
    });
}

export async function desktopNativeQuitVrc() {
    return desktopBridgeFetch('/desktop-bridge/native/quit-vrc', {
        method: 'POST',
        json: {}
    });
}

export async function desktopNativeClearCache(scope = 'all', itemId = '', variant = '') {
    const data = await desktopBridgeFetch('/desktop-bridge/native/clear-cache', {
        method: 'POST',
        json: { scope, itemId, variant }
    });
    if (data?.remainingBytes !== undefined) {
        cloudState.desktop.localCacheSizeBytes = Math.max(0, Number(data.remainingBytes) || 0);
    }
    return data;
}

export async function desktopNativeOpenFolder(kind) {
    return desktopBridgeFetch('/desktop-bridge/native/open-folder', {
        method: 'POST',
        json: { kind }
    });
}

export async function desktopNativeWindowAction(action, value = undefined) {
    return desktopBridgeFetch('/desktop-bridge/native/window-action', {
        method: 'POST',
        json: value === undefined ? { action } : { action, value }
    });
}
