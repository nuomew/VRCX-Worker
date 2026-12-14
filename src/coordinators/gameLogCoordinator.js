import dayjs from 'dayjs';

import {
    createJoinLeaveEntry,
    createLocationEntry,
    createPortalSpawnEntry,
    createResourceLoadEntry,
    findUserByDisplayName,
    parseLocation,
    parseInventoryFromUrl,
    parsePrintFromUrl,
    replaceBioSymbols
} from '../shared/utils';
import { i18n } from '../plugins/i18n';
import { AppDebug, logWebRequest } from '../services/appConfig';
import { database } from '../services/database';
import { setSuppressCloudGameLogWrites } from '../services/database/cloud/index.js';
import { runLastLocationResetFlow, runUpdateCurrentUserLocationFlow } from './locationCoordinator';
import { getGroupName } from '../shared/utils';
import { userRequest } from '../api';
import { watchState } from '../services/watchState';
import { getCloudInstanceRevision, getAuthSessionEpoch } from '../ipc-web/cloudState';
import { toast } from 'vue-sonner';

import { useAdvancedSettingsStore } from '../stores/settings/advanced';
import { useFriendStore } from '../stores/friend';
import { useGalleryStore } from '../stores/gallery';
import { useGameStore } from '../stores/game';
import { useGameLogStore } from '../stores/gameLog';
import { useGeneralSettingsStore } from '../stores/settings/general';
import { useInstanceStore } from '../stores/instance';
import { useLocationStore } from '../stores/location';
import { useModalStore } from '../stores/modal';
import { useNotificationStore } from '../stores/notification';
import { usePhotonStore } from '../stores/photon';
import { useSharedFeedStore } from '../stores/sharedFeed';
import { useUserStore } from '../stores/user';
import { useVrStore } from '../stores/vr';
import { useVrcxStore } from '../stores/vrcx';

import gameLogService from '../services/gameLog.js';

import * as workerTimers from 'worker-timers';

let inFlightPlayerListLoad = null;
let liveEventRevision = 0;

/**
 * Loads the player list from game log history and syncs it to
 * locationStore, instanceStore, vrStore, and userStore.
 */
export async function tryLoadPlayerList() {
    if (inFlightPlayerListLoad) {
        return inFlightPlayerListLoad;
    }
    let refreshAfterLoad = false;
    inFlightPlayerListLoad = (async () => {
        const gameStore = useGameStore();
        const locationStore = useLocationStore();
        const userStore = useUserStore();
        const friendStore = useFriendStore();
        const instanceStore = useInstanceStore();
        const vrStore = useVrStore();

        const isWebMode = typeof WEB !== 'undefined' && WEB;
        if (!gameStore.isGameRunning && !isWebMode) {
            return;
        }
        console.log('Loading player list from game log...');
        let ctx;
        let i;
        const running = gameStore.isGameRunning;
        const epoch = isWebMode && getAuthSessionEpoch();
        const accountId = userStore.currentUser?.id;
        const roomRevision = isWebMode && getCloudInstanceRevision();
        const eventsAtStart = liveEventRevision;
        const data = running ? await database.getGamelogDatabase() : [];
        if (isWebMode) {
            if (epoch !== getAuthSessionEpoch() || accountId !== userStore.currentUser?.id) return;
            if (running !== gameStore.isGameRunning || roomRevision !== getCloudInstanceRevision()) {
                // An agent changed rooms or membership while this request was in flight.
                refreshAfterLoad = true;
                return;
            }
            // A live join/leave already updated the displayed room while this older response was pending.
            if (eventsAtStart !== liveEventRevision || !Array.isArray(data)) return;
            locationStore.setPreviousRoom(running && data[0]?.type === 'LastRoom' ? { ...data[0], accountId } : null);
        }
        let lastLocationIndex = -1;
        if (Array.isArray(data) && data.length > 0) {
            for (i = data.length - 1; i > -1; i--) {
                ctx = data[i];
                if (ctx.type === 'Location') {
                    locationStore.setLastLocation({
                        date: Date.parse(ctx.created_at),
                        ...(isWebMode && ctx.rosterAt ? { rosterAt: Date.parse(ctx.rosterAt) } : {}),
                        location: ctx.location,
                        name: ctx.worldName,
                        playerList: new Map(),
                        friendList: new Map()
                    });
                    lastLocationIndex = i;
                    break;
                }
            }
        }
        if (lastLocationIndex >= 0) {
            for (i = lastLocationIndex + 1; i < data.length; i++) {
                ctx = data[i];
                if (ctx.type === 'OnPlayerJoined') {
                    if (!ctx.userId) {
                        ctx.userId =
                            findUserByDisplayName(
                                userStore.cachedUsers,
                                ctx.displayName,
                                userStore.cachedUserIdsByDisplayName
                            )?.id ?? '';
                    }
                    const playerKey = ctx.userId || ctx.displayName;
                    if (!playerKey) {
                        continue;
                    }
                    const userMap = {
                        displayName: ctx.displayName,
                        userId: ctx.userId,
                        joinTime: Date.parse(ctx.created_at),
                        lastAvatar: ''
                    };
                    locationStore.lastLocation.playerList.set(playerKey, userMap);
                    if (ctx.userId && friendStore.friends.has(ctx.userId)) {
                        locationStore.lastLocation.friendList.set(ctx.userId, userMap);
                    }
                }
                if (ctx.type === 'OnPlayerLeft') {
                    const playerKey = ctx.userId || ctx.displayName;
                    const deleted = playerKey ? locationStore.lastLocation.playerList.delete(playerKey) : false;
                    if (ctx.userId) {
                        locationStore.lastLocation.friendList.delete(ctx.userId);
                    }
                    if (!deleted && ctx.displayName) {
                        for (const [k, v] of locationStore.lastLocation.playerList.entries()) {
                            if (v.displayName === ctx.displayName) {
                                locationStore.lastLocation.playerList.delete(k);
                                locationStore.lastLocation.friendList.delete(k);
                            }
                        }
                    }
                }
            }
        } else if (
            isWebMode && !running && userStore.currentUser?.$locationTag &&
            typeof userStore.currentUser.$webAfterExit !== 'boolean'
        ) {
            const apiLoc = parseLocation(userStore.currentUser.$locationTag);
            if (apiLoc.isRealInstance) {
                const selfLocAt = Number(userStore.currentUser.$location_at) || Date.now();
                locationStore.setLastLocation({
                    date: selfLocAt,
                    location: userStore.currentUser.$locationTag,
                    name: '',
                    playerList: new Map(),
                    friendList: new Map()
                });
                if (userStore.currentUser.id) {
                    locationStore.lastLocation.playerList.set(userStore.currentUser.id, {
                        displayName: userStore.currentUser.displayName || '',
                        userId: userStore.currentUser.id,
                        joinTime: selfLocAt,
                        lastAvatar: ''
                    });
                }
                lastLocationIndex = 0;
            }
        }

        if (lastLocationIndex >= 0) {
            // Only agentless play needs inferred membership. Friend location snapshots can lag behind leaves.
            if (isWebMode && !running) {
                const activeLoc = locationStore.lastLocation.location || '';
                const parsedActive = parseLocation(activeLoc);
                if (parsedActive.isRealInstance) {
                    for (const friend of friendStore.friends.values()) {
                        const fRef = friend?.ref;
                        if (
                            !fRef ||
                            !fRef.id ||
                            fRef.id === userStore.currentUser.id ||
                            friend.state !== 'online' ||
                            fRef.location !== activeLoc
                        ) {
                            continue;
                        }
                        if (!locationStore.lastLocation.playerList.has(fRef.id)) {
                            const fMap = {
                                displayName: fRef.displayName || friend.name || '',
                                userId: fRef.id,
                                joinTime: Number(fRef.$location_at) || Date.now(),
                                lastAvatar: ''
                            };
                            locationStore.lastLocation.playerList.set(fRef.id, fMap);
                            locationStore.lastLocation.friendList.set(fRef.id, fMap);
                        }
                    }
                }
            }
            if (!isWebMode) {
                locationStore.lastLocation.playerList.forEach((ref1) => {
                    if (ref1.userId && typeof ref1.userId === 'string') {
                        if (!userStore.cachedUsers.has(ref1.userId)) {
                            userRequest.getUser({ userId: ref1.userId });
                        }
                        if (!userStore.cachedProfiles.has(ref1.userId)) {
                            userRequest.getPublicProfile({ userId: ref1.userId });
                        }
                    }
                });
            }

            runUpdateCurrentUserLocationFlow();
            instanceStore.updateCurrentInstanceWorld();
            vrStore.updateVRLastLocation();
            instanceStore.getCurrentInstanceUserList();
            userStore.applyUserDialogLocation();
            instanceStore.applyWorldDialogInstances();
            instanceStore.applyGroupDialogInstances();
        } else if (
            isWebMode &&
            (locationStore.lastLocation.location || locationStore.lastLocation.playerList.size > 0)
        ) {
            // In Web mode (e.g. Quest / agentless), clear stale room & player list once user leaves or goes offline
            locationStore.setLastLocation({
                date: 0,
                location: '',
                name: '',
                playerList: new Map(),
                friendList: new Map()
            });
            runUpdateCurrentUserLocationFlow();
            vrStore.updateVRLastLocation();
            instanceStore.getCurrentInstanceUserList();
            userStore.applyUserDialogLocation();
        }
    })().finally(() => {
        inFlightPlayerListLoad = null;
        if (refreshAfterLoad) return tryLoadPlayerList();
    });
    return inFlightPlayerListLoad;
}

/**
 * Core game log entry processor. Dispatches game log events to the
 * appropriate stores based on type.
 *
 * @param {object} gameLog
 * @param {string} location
 */
export async function addGameLogEntry(gameLog, location) {
    const gameLogStore = useGameLogStore();
    const locationStore = useLocationStore();
    const instanceStore = useInstanceStore();
    const userStore = useUserStore();
    const friendStore = useFriendStore();
    const vrStore = useVrStore();
    const gameStore = useGameStore();
    const vrcxStore = useVrcxStore();
    const advancedSettingsStore = useAdvancedSettingsStore();
    const generalSettingsStore = useGeneralSettingsStore();
    const galleryStore = useGalleryStore();
    const photonStore = usePhotonStore();
    const sharedFeedStore = useSharedFeedStore();
    const notificationStore = useNotificationStore();

    let entry = undefined;
    let persistedEntryPromise;
    if (advancedSettingsStore.gameLogDisabled) {
        return;
    }
    let userId = String(gameLog.userId || '');
    if (!userId && gameLog.displayName) {
        userId =
            findUserByDisplayName(userStore.cachedUsers, gameLog.displayName, userStore.cachedUserIdsByDisplayName)
                ?.id ?? '';
    }
    switch (gameLog.type) {
        case 'location-destination':
            if (gameStore.isGameRunning) {
                gameLogStore.addGameLog({
                    created_at: gameLog.dt,
                    type: 'LocationDestination',
                    location: gameLog.location
                });
                await runLastLocationResetFlow(gameLog.dt);
                locationStore.setLastLocationLocation('traveling');
                locationStore.setLastLocationDestination(gameLog.location);
                locationStore.setLastLocationDestinationTime(Date.parse(gameLog.dt));
                gameLogStore.state.lastLocationAvatarList.clear();
                instanceStore.removeQueuedInstance(gameLog.location);
                runUpdateCurrentUserLocationFlow();
                gameLogStore.clearNowPlaying();
                gameLogStore.resetNowPlayingProducers();
                instanceStore.updateCurrentInstanceWorld();
                userStore.applyUserDialogLocation();
                instanceStore.applyWorldDialogInstances();
                instanceStore.applyGroupDialogInstances();
            }
            break;
        case 'location':
            const worldName = replaceBioSymbols(gameLog.worldName);
            if (!gameLog.historyOnly) instanceStore.addInstanceJoinHistory(locationStore.lastLocation.location, gameLog.dt);
            if (gameStore.isGameRunning && !gameLog.historyOnly) {
                await runLastLocationResetFlow(gameLog.dt);
                gameLogStore.clearNowPlaying();
                gameLogStore.resetNowPlayingProducers();
                locationStore.setLastLocation({
                    date: Date.parse(gameLog.dt),
                    location: gameLog.location,
                    name: worldName,
                    playerList: new Map(),
                    friendList: new Map()
                });
                instanceStore.removeQueuedInstance(gameLog.location);
                runUpdateCurrentUserLocationFlow();
                vrStore.updateVRLastLocation();
                instanceStore.updateCurrentInstanceWorld();
                userStore.applyUserDialogLocation();
                instanceStore.applyWorldDialogInstances();
                instanceStore.applyGroupDialogInstances();
            }
            if (!gameLog.historyOnly) instanceStore.addInstanceJoinHistory(gameLog.location, gameLog.dt);
            const L = parseLocation(gameLog.location);
            entry = createLocationEntry(gameLog.dt, gameLog.location, L.worldId, worldName);
            getGroupName(gameLog.location).then((groupName) => {
                entry.groupName = groupName;
            });
            persistedEntryPromise = gameLogStore.addGamelogLocationToDatabase(entry);
            break;
        case 'player-joined':
            if (gameLog.historyOnly) {
                entry = createJoinLeaveEntry('OnPlayerJoined', gameLog.dt, gameLog.displayName, location, userId);
                persistedEntryPromise = database.addGamelogJoinLeaveToDatabase(entry);
                break;
            }
            const joinTime = Date.parse(gameLog.dt);
            const playerKey = userId || gameLog.displayName;
            const userMap = {
                displayName: gameLog.displayName,
                userId,
                joinTime,
                lastAvatar: ''
            };
            if (playerKey) {
                locationStore.lastLocation.playerList.set(playerKey, userMap);
            }
            const ref = userId ? userStore.cachedUsers.get(userId) : undefined;
            if (!userId) {
                console.error('Missing userId:', gameLog.displayName);
            } else if (userId === userStore.currentUser.id) {
                // skip
            } else if (friendStore.friends.has(userId) && typeof ref !== 'undefined') {
                locationStore.lastLocation.friendList.set(userId, userMap);
                friendStore.updateFriendLastSeen(userId, gameLog.dt);
                if (
                    ref.location !== locationStore.lastLocation.location &&
                    ref.travelingToLocation !== locationStore.lastLocation.location
                ) {
                    ref.$location_at = joinTime;
                }
            } else if (typeof ref !== 'undefined') {
                ref.$location_at = joinTime;
            } else {
                if (AppDebug.debugGameLog || AppDebug.debugWebRequests) {
                    console.log('Fetching user from gameLog:', userId);
                }
                userRequest.getUser({ userId });
                userRequest.getPublicProfile({ userId });
            }
            vrStore.updateVRLastLocation();
            instanceStore.getCurrentInstanceUserList();
            entry = createJoinLeaveEntry('OnPlayerJoined', gameLog.dt, gameLog.displayName, location, userId);
            persistedEntryPromise = database.addGamelogJoinLeaveToDatabase(entry);
            break;
        case 'player-left':
            if (gameLog.historyOnly) {
                entry = createJoinLeaveEntry('OnPlayerLeft', gameLog.dt, gameLog.displayName, location, userId);
                persistedEntryPromise = database.addGamelogJoinLeaveToDatabase(entry);
                break;
            }
            let leftPlayerKey = userId || gameLog.displayName;
            let ref1 = leftPlayerKey ? locationStore.lastLocation.playerList.get(leftPlayerKey) : undefined;
            if (typeof ref1 === 'undefined' && gameLog.displayName) {
                for (const [k, v] of locationStore.lastLocation.playerList.entries()) {
                    if (v.displayName === gameLog.displayName) {
                        leftPlayerKey = k;
                        ref1 = v;
                        break;
                    }
                }
            }
            if (typeof ref1 === 'undefined') {
                // After reconnect the server may have the leave even though the live roster missed the join.
                if (typeof WEB !== 'undefined' && WEB) {
                    void gameLogStore.refreshActiveGameLogView({ forceDateRefresh: true });
                }
                break;
            }
            const time = dayjs(gameLog.dt).valueOf() - ref1.joinTime;
            locationStore.lastLocation.playerList.delete(leftPlayerKey);
            if (userId) {
                locationStore.lastLocation.friendList.delete(userId);
                friendStore.updateFriendLastSeen(userId, gameLog.dt);
                photonStore.photonLobbyAvatars.delete(userId);
            } else {
                locationStore.lastLocation.friendList.delete(leftPlayerKey);
            }
            gameLogStore.state.lastLocationAvatarList.delete(gameLog.displayName);
            vrStore.updateVRLastLocation();
            instanceStore.getCurrentInstanceUserList();
            entry = createJoinLeaveEntry('OnPlayerLeft', gameLog.dt, gameLog.displayName, location, userId, time);
            persistedEntryPromise = database.addGamelogJoinLeaveToDatabase(entry);
            break;
        case 'portal-spawn':
            if (vrcxStore.ipcEnabled && gameStore.isGameRunning) {
                break;
            }
            entry = createPortalSpawnEntry(gameLog.dt, location);
            persistedEntryPromise = database.addGamelogPortalSpawnToDatabase(entry);
            break;
        case 'nowplaying':
            await gameLogStore.handleNowPlayingEvent(gameLog, location);
            break;
        case 'video-play':
            if (gameLogStore.hasNowPlayingProducer()) {
                break;
            }
            gameLog.videoUrl = decodeURI(gameLog.videoUrl);
            if (gameLogStore.lastVideoUrl === gameLog.videoUrl) {
                break;
            }
            gameLogStore.setLastVideoUrl(gameLog.videoUrl);
            await gameLogStore.addGameLogVideo(gameLog, location, userId);
            break;
        case 'video-sync':
            const timestamp = gameLog.timestamp.replace(/,/g, '');
            if (gameLogStore.nowPlaying.playing) {
                gameLogStore.nowPlaying.offset = parseInt(timestamp, 10);
            }
            break;
        case 'resource-load-string':
        case 'resource-load-image':
            if (!generalSettingsStore.logResourceLoad || gameLogStore.lastResourceloadUrl === gameLog.resourceUrl) {
                break;
            }
            gameLogStore.setLastResourceloadUrl(gameLog.resourceUrl);
            entry = createResourceLoadEntry(gameLog.type, gameLog.dt, gameLog.resourceUrl, location);
            persistedEntryPromise = database.addGamelogResourceLoadToDatabase(entry);
            break;
        case 'screenshot':
            vrcxStore.processScreenshot(gameLog.screenshotPath);
            break;
        case 'api-request':
            logWebRequest('[GAMELOG API]', gameLog.url);
            if (advancedSettingsStore.saveInstanceEmoji) {
                const inv = parseInventoryFromUrl(gameLog.url);
                if (inv) {
                    galleryStore.queueCheckInstanceInventory(inv.inventoryId, inv.userId);
                }
            }
            if (advancedSettingsStore.saveInstancePrints) {
                const printId = parsePrintFromUrl(gameLog.url);
                if (printId) {
                    galleryStore.queueSavePrintToFile(printId);
                }
            }
            break;
        case 'avatar-change':
            if (!gameStore.isGameRunning) {
                break;
            }
            let avatarName = gameLogStore.state.lastLocationAvatarList.get(gameLog.displayName);
            if (photonStore.photonLoggingEnabled || avatarName === gameLog.avatarName) {
                break;
            }
            if (!avatarName) {
                avatarName = gameLog.avatarName;
                gameLogStore.state.lastLocationAvatarList.set(gameLog.displayName, avatarName);
                break;
            }
            avatarName = gameLog.avatarName;
            gameLogStore.state.lastLocationAvatarList.set(gameLog.displayName, avatarName);
            entry = {
                created_at: gameLog.dt,
                type: 'AvatarChange',
                userId,
                name: avatarName,
                displayName: gameLog.displayName
            };
            break;
        case 'vrcx':
            const type = gameLog.data.substr(0, gameLog.data.indexOf(' '));
            if (type === 'VideoPlay(VRDancing)') {
                await gameLogStore.addGameLogVRDancing(gameLog, location);
            } else if (type === 'LSMedia') {
                await gameLogStore.addGameLogLSMedia(gameLog, location);
            } else if (type === 'VideoPlay(PopcornPalace)') {
                await gameLogStore.addGameLogPopcornPalace(gameLog, location);
            }
            break;
        case 'photon-id':
            if (!gameStore.isGameRunning || !watchState.isFriendsLoaded) {
                break;
            }
            const photonId = parseInt(gameLog.photonId, 10);
            const ref2 = photonStore.photonLobby.get(photonId);
            if (typeof ref2 === 'undefined') {
                const foundUser = findUserByDisplayName(
                    userStore.cachedUsers,
                    gameLog.displayName,
                    userStore.cachedUserIdsByDisplayName
                );
                if (foundUser) {
                    photonStore.photonLobby.set(photonId, foundUser);
                    photonStore.photonLobbyCurrent.set(photonId, foundUser);
                }
                const ctx1 = {
                    displayName: gameLog.displayName
                };
                photonStore.photonLobby.set(photonId, ctx1);
                photonStore.photonLobbyCurrent.set(photonId, ctx1);
                instanceStore.getCurrentInstanceUserList();
            }
            break;
        case 'notification':
            break;
        case 'event':
            entry = {
                created_at: gameLog.dt,
                type: 'Event',
                data: gameLog.event
            };
            persistedEntryPromise = database.addGamelogEventToDatabase(entry);
            if (gameStore.isGameRunning && gameLog.event.startsWith('VideoError: ')) {
                checkYoutubeBotError(gameLog.event);
            }
            break;
        case 'vrc-quit':
            if (!gameStore.isGameRunning) {
                break;
            }
            if (advancedSettingsStore.vrcQuitFix) {
                const bias = Date.parse(gameLog.dt) + 3000;
                if (bias < Date.now()) {
                    console.log('QuitFix: Bias too low, not killing VRC');
                    break;
                }
                AppApi.QuitGame().then((processCount) => {
                    if (processCount > 1) {
                        console.log('QuitFix: More than 1 process running, not killing VRC');
                    } else if (processCount === 1) {
                        console.log('QuitFix: Killed VRC');
                    } else {
                        console.log('QuitFix: Nothing to kill, no VRC process running');
                    }
                });
            }
            break;
        case 'openvr-init':
            gameStore.setIsGameNoVR(false);
            configRepository.setBool('isGameNoVR', gameStore.isGameNoVR);
            vrStore.updateOpenVR();
            break;
        case 'desktop-mode':
            gameStore.setIsGameNoVR(true);
            configRepository.setBool('isGameNoVR', gameStore.isGameNoVR);
            vrStore.updateOpenVR();
            break;
        case 'udon-exception':
            if (generalSettingsStore.udonExceptionLogging) {
                console.log('UdonException', gameLog.data);
            }
            break;
        case 'sticker-spawn':
            if (!advancedSettingsStore.saveInstanceStickers) {
                break;
            }
            galleryStore.trySaveStickerToFile(gameLog.displayName, gameLog.userId, gameLog.inventoryId);
            break;
    }
    if (typeof entry !== 'undefined') {
        sharedFeedStore.addEntry(entry);
        notificationStore.queueGameLogNoty(entry);
        if (persistedEntryPromise) {
            const persistedEntry = await persistedEntryPromise;
            if (persistedEntry) {
                gameLogStore.addGameLog(persistedEntry);
            }
        } else {
            gameLogStore.addGameLog(entry);
        }
    }
}

let youtubeBotErrorPrompted = false;

/**
 * @param {string} videoError
 */
async function checkYoutubeBotError(videoError) {
    if (youtubeBotErrorPrompted || !videoError.includes('Sign in to confirm')) {
        return;
    }
    youtubeBotErrorPrompted = true;
    if (await configRepository.getBool('VRCX_hideYoutubeBotErrorPrompt', false)) {
        return;
    }
    const t = i18n.global.t;
    const { ok, checked } = await useModalStore().confirm({
        description: t('confirm.youtube_bot_error'),
        title: t('confirm.youtube_bot_error_title'),
        checkboxLabel: t('dialog.alertdialog.dont_show_again')
    });
    if (checked) {
        configRepository.setBool('VRCX_hideYoutubeBotErrorPrompt', true);
    }
    if (ok) {
        AppApi.OpenSteamStorePage(4296960);
    }
}

let gameLogQueue = Promise.resolve();

/**
 * Runs game log work one task at a time, in call order.
 *
 * @param {() => Promise<void>} task
 * @returns {Promise<void>}
 */
function enqueueGameLogTask(task) {
    gameLogQueue = gameLogQueue.then(task).catch(console.error);
    return gameLogQueue;
}

/**
 * Queues raw game log JSON so entries are processed in order.
 * Called from C# / updateLoop.
 *
 * @param {string} json
 * @returns {Promise<void>}
 */
export function addGameLogEvent(json) {
    return enqueueGameLogTask(() => processGameLogEvent(json));
}

/**
 * Parses raw game log JSON and delegates to addGameLogEntry.
 *
 * @param {string} json
 */
async function processGameLogEvent(json) {
    const locationStore = useLocationStore();

    const rawLogs = JSON.parse(json);
    const gameLog = gameLogService.parseRawGameLog(rawLogs[1], rawLogs[2], rawLogs.slice(3));
    if (
        AppDebug.debugGameLog &&
        gameLog.type !== 'photon-id' &&
        gameLog.type !== 'api-request' &&
        gameLog.type !== 'udon-exception'
    ) {
        console.log('gameLog:', gameLog);
    }
    const room = locationStore.lastLocation;
    let location = room.location;
    if (typeof WEB !== 'undefined' && WEB && rawLogs[0] === 'cloud') {
        const membership = gameLog.type === 'player-joined' || gameLog.type === 'player-left';
        if (membership && rawLogs[5]) location = rawLogs[5];
        // Replayed batches still belong in GameLog, but cannot mutate a newer or different room.
        if (membership || gameLog.type === 'location') {
            const timestamp = Date.parse(gameLog.dt);
            gameLog.historyOnly = !useGameStore().isGameRunning ||
                !Number.isFinite(timestamp) ||
                timestamp <= (room.rosterAt || 0) ||
                timestamp < (room.date || 0) ||
                (membership && location !== room.location);
            if (!gameLog.historyOnly && membership) {
                // Keep leave timestamps too, until a new full roster replaces this room.
                const key = gameLog.userId || gameLog.displayName;
                const latest = room.playerEventTimes ??= new Map();
                if (timestamp < (latest.get(key) || 0)) gameLog.historyOnly = true;
                else latest.set(key, timestamp);
            }
            if (!gameLog.historyOnly) liveEventRevision++;
        }
    }
    await addGameLogEntry(gameLog, location);
}

/**
 * Starts game log processing from the database tail.
 */
export async function getGameLogTable() {
    const dateTill = await database.getLastDateGameLogDatabase();
    await updateGameLog(dateTill);
}

/**
 * Fetches all game log entries since dateTill and processes them.
 *
 * @param {string} dateTill
 */
async function updateGameLog(dateTill) {
    await gameLogService.setDateTill(dateTill);
    await new Promise((resolve) => {
        workerTimers.setTimeout(resolve, 10000);
    });
    const isWebMode = typeof WEB !== 'undefined' && WEB;
    const locationStore = useLocationStore();
    await enqueueGameLogTask(async () => {
        let location = isWebMode ? locationStore.lastLocation.location || '' : '';
        if (isWebMode) {
            setSuppressCloudGameLogWrites(true);
        }
        try {
            for (const gameLog of await gameLogService.getAll()) {
                if (gameLog.type === 'location') {
                    location = gameLog.location;
                }
                await addGameLogEntry(gameLog, location);
            }
        } finally {
            if (isWebMode) {
                setSuppressCloudGameLogWrites(false);
            }
        }
    });
}

/**
 * Shows confirmation dialog before toggling the game log disabled setting.
 */
export async function disableGameLogDialog() {
    const gameStore = useGameStore();
    const advancedSettingsStore = useAdvancedSettingsStore();
    const modalStore = useModalStore();
    const t = i18n.global.t;

    if (gameStore.isGameRunning) {
        toast.error(t('message.gamelog.vrchat_must_be_closed'));
        return;
    }
    if (!advancedSettingsStore.gameLogDisabled) {
        modalStore
            .confirm({
                description: t('confirm.disable_gamelog'),
                title: t('confirm.title')
            })
            .then(({ ok }) => {
                if (!ok) return;
                advancedSettingsStore.setGameLogDisabled();
            })
            .catch(() => {});
    } else {
        advancedSettingsStore.setGameLogDisabled();
    }
}

import configRepository from '../services/config';
