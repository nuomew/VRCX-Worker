import { useGameStore, useUserStore } from '../stores';
import {
    resolveWebPresence,
    userImage as userImagePure,
    userImageFull as userImageFullPure,
    userStatusClass as userStatusClassPure
} from '../shared/utils/user';

/**
 * Composable that provides store-aware user display functions.
 * Delegates to the pure utility functions after resolving store data.
 */
export function useUserDisplay() {
    const userStore = useUserStore();
    const gameStore = typeof WEB !== 'undefined' && WEB ? useGameStore() : null;

    function userPresence(user) {
        if (gameStore) return resolveWebPresence(user, userStore.currentUser, gameStore.isGameRunning);
    }

    function userStatusClass(user, pendingOffline = false) {
        return userStatusClassPure(user, pendingOffline, userStore.currentUser, userPresence(user));
    }

    function userImage(user, isIcon = false, resolution = '128') {
        return userImagePure(user, isIcon, resolution);
    }

    function userImageFull(user) {
        return userImageFullPure(user);
    }

    return { userStatusClass, userPresence, userImage, userImageFull };
}
