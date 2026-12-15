import { toast } from 'vue-sonner';

import { AppDebug } from '../services/appConfig';
import { migrateMemos } from './memoCoordinator';
import { syncFriendSearchIndex } from './searchIndexCoordinator';
import { reconnectWebSocket } from '../services/websocket';
import { useAuthStore } from '../stores/auth';
import { useFriendStore } from '../stores/friend';
import { useUpdateLoopStore } from '../stores/updateLoop';
import { useUserStore } from '../stores/user';
import { getCurrentUser } from './userCoordinator';
import { watchState } from '../services/watchState';
import { getAuthSessionEpoch, isTwoFactorFallbackActive } from '../ipc-web/cloudState';

import configRepository from '../services/config';
import { applyCloudRssSnapshot, pollCloudRssFeed } from '../ipc-web/cloudRssSync';

/**
 * Runs friend list refresh orchestration.
 */
export async function runRefreshFriendsListFlow() {
    const updateLoopStore = useUpdateLoopStore();
    const friendStore = useFriendStore();

    if (typeof WEB !== 'undefined' && WEB) {
        friendStore.setIsRefreshFriendsLoading(true);
        try {
            await pollCloudRssFeed({ forceSync: true });
        } finally {
            friendStore.setIsRefreshFriendsLoading(false);
        }
        return;
    }

    // If we just got user less then 2 min before code call, don't call it again
    if (updateLoopStore.nextCurrentUserRefresh < 300) {
        await getCurrentUser();
    }
    await friendStore.refreshFriends();
    reconnectWebSocket();
}

/**
 * Runs full friend list initialization orchestration.
 *
 * @param t
 */
export async function runInitFriendsListFlow(t) {
    const userStore = useUserStore();
    const friendStore = useFriendStore();
    const authStore = useAuthStore();

    const startAuthEpoch = getAuthSessionEpoch();
    const userId = userStore.currentUser.id;
    const startup = typeof WEB !== 'undefined' && WEB && authStore.takeCloudStartup(userId);
    friendStore.setIsRefreshFriendsLoading(true);
    watchState.isFriendsLoaded = false;
    friendStore.resetFriendLog();

    try {
        const currentUser = userStore.currentUser;
        if (startup) {
            applyCloudRssSnapshot({ ...startup, changed: true });
            friendStore.setIsRefreshFriendsLoading(false);
            watchState.isFriendsLoaded = true;
        } else if (await configRepository.getBool(`friendLogInit_${userId}`)) {
            await friendStore.getFriendLog(currentUser);
        } else {
            await friendStore.initFriendLog(currentUser);
        }
    } catch (err) {
        const staleOrTwoFactor =
            startAuthEpoch !== getAuthSessionEpoch() ||
            isTwoFactorFallbackActive() ||
            authStore.twoFactorAuthDialogVisible;
        if (!staleOrTwoFactor && !AppDebug.dontLogMeOut) {
            toast.error(t('message.friend.load_failed'));
            authStore.handleLogoutEvent();
            throw err;
        }
        return;
    }

    // bulk sync friends to search index after initial load
    for (const ctx of friendStore.friends.values()) {
        syncFriendSearchIndex(ctx);
    }

    if (!startup) friendStore.tryApplyFriendOrder();
    friendStore.getAllUserStats(); // joinCount, lastSeen, timeSpent

    // remove old data from json file and migrate to SQLite (July 2021)
    if (await VRCXStorage.Get(`${userId}_friendLogUpdatedAt`)) {
        VRCXStorage.Remove(`${userId}_feedTable`);
        migrateMemos();
        friendStore.migrateFriendLog(userId);
    }
}
