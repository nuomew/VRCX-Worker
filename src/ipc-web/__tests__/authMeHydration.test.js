import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cloudFetch } from '../apiClient.js';
import { cloudState } from '../cloudState.js';

describe('apiClient 401 unauthorized /api/auth/me snapshot hydration', () => {
    const originalFetch = globalThis.fetch;

    beforeEach(() => {
        cloudState.authenticated = true;
        cloudState.primaryAuthenticated = true;
        cloudState.staticPasscodeGateEnabled = false;
        cloudState.staticPasscodeVerified = true;
        cloudState.staticPasscodeDefaultTrustSeconds = 604800;
        cloudState.staticPasscodeTrustExpiresAt = '2026-12-01T00:00:00.000Z';
        cloudState.emergencyTokensEnabled = false;
        cloudState.emergencyTokensAvailable = false;
        cloudState.emergencyTokensRemaining = 7;
        cloudState.emergencyTokensTotal = 10;
    });

    afterEach(() => {
        globalThis.fetch = originalFetch;
        vi.restoreAllMocks();
    });

    it('clears authenticated counts on 401 and hydrates staticPasscode + emergencyTokens gate booleans from /api/auth/me', async () => {
        const fetchMock = vi.fn(async (url) => {
            if (url === '/api/bootstrap') {
                return new Response(JSON.stringify({ ok: false, error: { code: 'UNAUTHORIZED' } }), {
                    status: 401,
                    headers: { 'Content-Type': 'application/json' }
                });
            }
            if (url === '/api/auth/me') {
                return new Response(
                    JSON.stringify({
                        ok: true,
                        data: {
                            authenticated: false,
                            primaryAuthenticated: true,
                            authMode: 'open_setup',
                            requiresTotp: false,
                            totpGateEnabled: false,
                            totpVerified: true,
                            staticPasscodeGateEnabled: true,
                            staticPasscodeVerified: false,
                            staticPasscodeDefaultTrustSeconds: 86400,
                            staticPasscodeTrustExpiresAt: '',
                            emergencyTokensEnabled: true,
                            emergencyTokensAvailable: true
                        }
                    }),
                    {
                        status: 200,
                        headers: { 'Content-Type': 'application/json' }
                    }
                );
            }
            throw new Error(`Unexpected fetch URL: ${url}`);
        });
        globalThis.fetch = fetchMock;

        await expect(cloudFetch('/api/bootstrap')).rejects.toThrow('Cloud authentication required');
        // Allow background probeAuthStateAfterUnauthorized() promise chain to resolve
        await new Promise((resolve) => setTimeout(resolve, 20));

        expect(fetchMock).toHaveBeenCalledWith(
            '/api/auth/me',
            expect.objectContaining({ credentials: 'include', cache: 'no-store' })
        );
        expect(cloudState.authenticated).toBe(false);
        expect(cloudState.staticPasscodeGateEnabled).toBe(true);
        expect(cloudState.staticPasscodeVerified).toBe(false);
        expect(cloudState.staticPasscodeDefaultTrustSeconds).toBe(86400);
        expect(cloudState.staticPasscodeTrustExpiresAt).toBe('');
        expect(cloudState.emergencyTokensEnabled).toBe(true);
        expect(cloudState.emergencyTokensAvailable).toBe(true);
        // Must have been cleared on 401 (unauthenticated /api/auth/me omits remaining/total counts)
        expect(cloudState.emergencyTokensRemaining).toBe(0);
        expect(cloudState.emergencyTokensTotal).toBe(0);
    });
});
