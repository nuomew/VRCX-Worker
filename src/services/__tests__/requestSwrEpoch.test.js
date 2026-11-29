import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';

const reqMocks = vi.hoisted(() => ({
    handleAutoLogin: vi.fn(),
    twoFactorAuthDialogVisible: false,
    webApiExecute: vi.fn(),
    toastError: vi.fn(),
    getCurrentUser: vi.fn(),
    watchState: { isLoggedIn: true }
}));

vi.mock('vue-sonner', () => ({
    toast: {
        error: reqMocks.toastError,
        warning: vi.fn(),
        success: vi.fn(),
        info: vi.fn(),
        dismiss: vi.fn()
    }
}));

vi.mock('../../stores', () => ({
    useAuthStore: () => ({
        handleAutoLogin: reqMocks.handleAutoLogin,
        twoFactorAuthDialogVisible: reqMocks.twoFactorAuthDialogVisible
    }),
    useModalStore: () => ({ alert: vi.fn() }),
    useNotificationStore: () => ({}),
    useUpdateLoopStore: () => ({})
}));

vi.mock('../../coordinators/userCoordinator', () => ({
    getCurrentUser: reqMocks.getCurrentUser
}));

vi.mock('../appConfig.js', () => ({
    AppDebug: { endpointDomain: 'https://api.vrchat.cloud/api/1' },
    isApiLogSuppressed: () => true,
    logWebRequest: vi.fn()
}));

vi.mock('../../plugins/i18n', () => ({
    i18n: { global: { t: (k) => k } }
}));

vi.mock('../watchState', () => ({
    watchState: reqMocks.watchState
}));

vi.mock('../webapi.js', () => ({
    default: {
        execute: (...args) => reqMocks.webApiExecute(...args)
    }
}));

vi.mock('../../plugins/router.js', () => ({
    router: { beforeEach: vi.fn(), push: vi.fn() },
    initRouter: vi.fn()
}));

import { bumpAuthSessionEpoch, setSwrSessionRevalidating } from '../../ipc-web/cloudState.js';
import { request } from '../request.js';

describe('request.js authSessionEpoch & SWR revalidation 401 guard', () => {
    beforeEach(() => {
        vi.clearAllMocks();
        reqMocks.watchState.isLoggedIn = true;
        reqMocks.twoFactorAuthDialogVisible = false;
        setSwrSessionRevalidating(false);
    });

    afterEach(() => {
        setSwrSessionRevalidating(false);
    });

    test('discards stale in-flight anonymous request when authSessionEpoch advances before response resolves', async () => {
        let resolveExecute;
        reqMocks.webApiExecute.mockImplementationOnce(
            () =>
                new Promise((resolve) => {
                    resolveExecute = resolve;
                })
        );

        const pendingReq = request('users/usr_stale');
        // Simulate logout / account switch / 2FA fallback mid-flight
        bumpAuthSessionEpoch();
        resolveExecute({
            status: 200,
            data: JSON.stringify({ id: 'usr_stale', displayName: 'ShouldBeIgnored' })
        });

        await expect(pendingReq).rejects.toMatch(/API request discarded after session reset/);
    });

    test('does not discard explicit Authorization header login request across epoch changes', async () => {
        let resolveExecute;
        reqMocks.webApiExecute.mockImplementationOnce(
            () =>
                new Promise((resolve) => {
                    resolveExecute = resolve;
                })
        );

        const loginReq = request('auth/user', {
            headers: { Authorization: 'Basic dXNlcjpwYXNz' }
        });
        bumpAuthSessionEpoch();
        resolveExecute({
            status: 200,
            data: JSON.stringify({ id: 'usr_explicit' })
        });

        const res = await loginReq;
        expect(res.id).toBe('usr_explicit');
    });

    test('suppresses handleAutoLogin loop on Missing Credentials 401 while SWR session revalidation is in progress', async () => {
        reqMocks.webApiExecute.mockImplementation(async () => ({
            status: 401,
            data: JSON.stringify({ error: { message: '"Missing Credentials"', status_code: 401 } })
        }));

        setSwrSessionRevalidating(true);
        await expect(request('auth/user')).rejects.toThrow();
        expect(reqMocks.handleAutoLogin).not.toHaveBeenCalled();

        setSwrSessionRevalidating(false);
        await expect(request('auth/user')).rejects.toThrow();
        expect(reqMocks.handleAutoLogin).toHaveBeenCalledTimes(1);
    });

    test('isolates pendingGetRequests by authSessionEpoch so session reset does not poison new-session GETs', async () => {
        let resolveOld;
        let resolveNew;
        reqMocks.webApiExecute
            .mockImplementationOnce(
                () =>
                    new Promise((resolve) => {
                        resolveOld = resolve;
                    })
            )
            .mockImplementationOnce(
                () =>
                    new Promise((resolve) => {
                        resolveNew = resolve;
                    })
            );

        const oldReq = request('users/usr_shared_url');
        bumpAuthSessionEpoch();
        const newReq = request('users/usr_shared_url');

        expect(reqMocks.webApiExecute).toHaveBeenCalledTimes(2);

        resolveOld({ status: 200, data: JSON.stringify({ id: 'usr_old' }) });
        resolveNew({ status: 200, data: JSON.stringify({ id: 'usr_new' }) });

        await expect(oldReq).rejects.toMatch(/API request discarded after session reset/);
        const freshRes = await newReq;
        expect(freshRes.id).toBe('usr_new');
    });

    test('bypasses anonymous pendingGetRequests dedup pool when explicit Authorization header is provided', async () => {
        let resolveAnon;
        let resolveAuth;
        reqMocks.webApiExecute
            .mockImplementationOnce(
                () =>
                    new Promise((resolve) => {
                        resolveAnon = resolve;
                    })
            )
            .mockImplementationOnce(
                () =>
                    new Promise((resolve) => {
                        resolveAuth = resolve;
                    })
            );

        const anonReq = request('auth/user');
        const loginReq = request('auth/user', {
            headers: { Authorization: 'Basic dXNlcjpwYXNz' }
        });

        expect(reqMocks.webApiExecute).toHaveBeenCalledTimes(2);

        resolveAnon({ status: 200, data: JSON.stringify({ id: 'usr_anon' }) });
        resolveAuth({ status: 200, data: JSON.stringify({ id: 'usr_auth_login' }) });

        expect((await anonReq).id).toBe('usr_anon');
        expect((await loginReq).id).toBe('usr_auth_login');
    });
});
