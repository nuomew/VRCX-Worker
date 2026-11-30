import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { flushPromises, mount } from '@vue/test-utils';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';

const mocks = vi.hoisted(() => ({
    cloudFetch: vi.fn(),
    refreshCloudAuthAndBootstrap: vi.fn(async () => true),
    saveCloudSyncIntervalSeconds: vi.fn(async (v) => v),
    toast: { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }
}));

vi.mock('vue-sonner', () => ({ toast: mocks.toast }));
vi.mock('vue-i18n', () => ({
    useI18n: () => ({
        t: (key, params) => (params ? `${key}:${JSON.stringify(params)}` : key),
        locale: { value: 'zh-CN' }
    })
}));
vi.mock('@/ipc-web/apiClient', async (importOriginal) => {
    const actual = await importOriginal();
    return {
        ...actual,
        cloudFetch: (...args) => mocks.cloudFetch(...args)
    };
});
vi.mock('../../../ipc-web/apiClient', async (importOriginal) => {
    const actual = await importOriginal();
    return {
        ...actual,
        cloudFetch: (...args) => mocks.cloudFetch(...args)
    };
});
vi.mock('../../../ipc-web/index', () => ({
    refreshCloudAuthAndBootstrap: (...args) => mocks.refreshCloudAuthAndBootstrap(...args)
}));
vi.mock('../../../ipc-web/bootstrapCache', () => ({
    saveCloudSyncIntervalSeconds: (...args) => mocks.saveCloudSyncIntervalSeconds(...args)
}));
vi.mock('../../../plugins/i18n', () => ({
    i18n: { global: { t: (k) => k } },
    loadLocalizedStrings: vi.fn(async () => {})
}));
vi.mock('../../../shared/utils/base/ui', () => ({
    applyThemeColor: vi.fn(async () => {}),
    changeAppThemeStyle: vi.fn(),
    changeHtmlLangAttribute: vi.fn()
}));

import { cloudState, validateEmergencyTokenFormat } from '@/ipc-web/cloudState';
import CloudGateAndHub from '../CloudGateAndHub.vue';
import CloudEmergencyTokensSettings from '../CloudEmergencyTokensSettings.vue';
import CloudStaticPasscodeSettings from '../CloudStaticPasscodeSettings.vue';
import CloudTwoFactorSettings from '../CloudTwoFactorSettings.vue';

function resetCloudState() {
    cloudState.initialized = true;
    cloudState.authenticated = false;
    cloudState.primaryAuthenticated = true;
    cloudState.authCheckFailed = false;
    cloudState.authCheckError = '';
    cloudState.authMode = 'open_setup';
    cloudState.requiresTotp = false;
    cloudState.totpGateEnabled = false;
    cloudState.totpVerified = true;
    cloudState.envTotpConfigured = false;
    cloudState.staticPasscodeGateEnabled = false;
    cloudState.staticPasscodeVerified = true;
    cloudState.emergencyTokensEnabled = false;
    cloudState.emergencyTokensAvailable = false;
    cloudState.emergencyTokensRemaining = 0;
    cloudState.emergencyTokensTotal = 0;
    cloudState.desktop.active = false;
    cloudState.hubDialogOpen = false;
}

describe('cloud emergency backup tokens UI & format validation', () => {
    const mountedWrappers = [];
    const mountTracked = (comp, options = {}) => {
        const w = mount(comp, options);
        mountedWrappers.push(w);
        return w;
    };

    beforeEach(() => {
        globalThis.WEB = true;
        mocks.cloudFetch.mockReset();
        mocks.refreshCloudAuthAndBootstrap.mockClear();
        mocks.toast.success.mockClear();
        mocks.toast.error.mockClear();
        sessionStorage.clear();
        resetCloudState();
    });

    afterEach(() => {
        while (mountedWrappers.length > 0) {
            mountedWrappers.pop().unmount();
        }
        document.body.innerHTML = '';
        sessionStorage.clear();
        vi.restoreAllMocks();
    });

    it('validates 8-character uppercase + digit + symbol emergency tokens strictly', () => {
        expect(validateEmergencyTokenFormat('AB12!@CD')).toEqual({ valid: true, normalized: 'AB12!@CD' });
        expect(validateEmergencyTokenFormat('  ab12!@cd  ')).toEqual({ valid: true, normalized: 'AB12!@CD' });
        expect(validateEmergencyTokenFormat('AB12CD34').valid).toBe(false); // missing symbol
        expect(validateEmergencyTokenFormat('ABCD!@#$').valid).toBe(false); // missing digit
        expect(validateEmergencyTokenFormat('1234!@#$').valid).toBe(false); // missing letter
        expect(validateEmergencyTokenFormat('AB12!@C').valid).toBe(false); // 7 chars
        expect(validateEmergencyTokenFormat('AB12!@CDE').valid).toBe(false); // 9 chars
        expect(validateEmergencyTokenFormat('AB12 !CD').valid).toBe(false); // whitespace
    });

    it('renders "未启用" / "备用令牌已用完" / "忘记口令？" on static & 2FA gates, validates client format, clears error on input, and preserves sessionStorage notice until reload', async () => {
        cloudState.staticPasscodeGateEnabled = true;
        cloudState.staticPasscodeVerified = false;
        cloudState.emergencyTokensEnabled = false;
        cloudState.emergencyTokensAvailable = false;

        mountTracked(CloudGateAndHub, {
            attachTo: document.body,
            global: {
                stubs: {
                    DesktopConnectionDialog: true
                }
            }
        });

        let toggleBtn = document.body.querySelector('form button[type="button"]');
        expect(toggleBtn).not.toBeNull();
        expect(toggleBtn.textContent).toContain('cloud_hub.unlock.emergency_not_enabled_btn');
        expect(toggleBtn.disabled).toBe(true);

        // Exhausted state -> disabled exhausted label
        cloudState.emergencyTokensEnabled = true;
        cloudState.emergencyTokensAvailable = false;
        await flushPromises();
        toggleBtn = document.body.querySelector('form button[type="button"]');
        expect(toggleBtn.textContent).toContain('cloud_hub.unlock.emergency_exhausted_btn');
        expect(toggleBtn.disabled).toBe(true);

        // Enabled with remaining slots -> active "忘记口令？"
        cloudState.emergencyTokensAvailable = true;
        await flushPromises();
        toggleBtn = document.body.querySelector('form button[type="button"]');
        expect(toggleBtn.textContent).toContain('cloud_hub.unlock.forgot_passcode_btn');
        expect(toggleBtn.disabled).toBe(false);

        // Switch to emergency mode & verify "back to passcode" round-trip
        toggleBtn.click();
        await flushPromises();
        const tokenInput = document.body.querySelector('#cloud-gate-emergency-token');
        expect(tokenInput).not.toBeNull();
        expect(Number(tokenInput.getAttribute('maxlength'))).toBeGreaterThan(8);

        // Invalid format blocked client-side without calling cloudFetch, then cleared on input
        tokenInput.value = 'INVALID1';
        tokenInput.dispatchEvent(new Event('input'));
        document.body.querySelector('form').dispatchEvent(new Event('submit', { cancelable: true }));
        await flushPromises();
        expect(mocks.cloudFetch).not.toHaveBeenCalled();
        expect(document.body.querySelector('[role="alert"]')?.textContent).toContain(
            'cloud_hub.unlock.emergency_invalid_format'
        );
        expect(tokenInput.getAttribute('aria-invalid')).toBe('true');

        tokenInput.value = ' A1!B2@C3 ';
        tokenInput.dispatchEvent(new Event('input'));
        await flushPromises();
        expect(document.body.querySelector('[role="alert"]')).toBeNull();
        expect(tokenInput.getAttribute('aria-invalid')).toBe('false');

        // Clicking back button restores normal gate inputs
        document.body.querySelector('form button[type="button"]').click();
        await flushPromises();
        expect(document.body.querySelector('#cloud-gate-emergency-token')).toBeNull();
        expect(document.body.querySelector('#cloud-gate-static-passphrase')).not.toBeNull();

        // Re-enter emergency mode on standalone 2FA gate and submit padded valid token
        cloudState.staticPasscodeGateEnabled = false;
        cloudState.staticPasscodeVerified = true;
        cloudState.totpGateEnabled = true;
        cloudState.totpVerified = false;
        await flushPromises();
        document.body.querySelector('form button[type="button"]').click();
        await flushPromises();

        mocks.cloudFetch.mockResolvedValueOnce({
            authenticated: false,
            disabledStaticPasscode: false,
            disabledTotp: true,
            remainingCount: 9,
            totalCount: 10
        });
        const gateInput2 = document.body.querySelector('#cloud-gate-emergency-token');
        gateInput2.value = '  a1!b2@c3  ';
        gateInput2.dispatchEvent(new Event('input'));
        document.body.querySelector('form').dispatchEvent(new Event('submit', { cancelable: true }));
        await flushPromises();

        expect(mocks.cloudFetch).toHaveBeenCalledWith('/api/auth/emergency-tokens/verify', {
            method: 'POST',
            json: { token: 'A1!B2@C3' }
        });
        expect(mocks.refreshCloudAuthAndBootstrap).toHaveBeenCalledTimes(1);
        expect(cloudState.totpGateEnabled).toBe(false);
        expect(cloudState.emergencyTokensRemaining).toBe(9);
        expect(sessionStorage.getItem('vrcx_cloud_emergency_recovery_notice')).toContain('"remainingCount":9');
    });

    it('handles passcode_session + D1 2FA emergency login via /api/auth/login, hides button when envTotpConfigured=true, and preserves sessionStorage across reload', async () => {
        cloudState.primaryAuthenticated = false;
        cloudState.authMode = 'passcode_session';
        cloudState.requiresTotp = true;
        cloudState.totpGateEnabled = true;
        cloudState.totpVerified = false;
        cloudState.envTotpConfigured = true;
        cloudState.emergencyTokensEnabled = true;
        cloudState.emergencyTokensAvailable = true;

        const reloadSpy = vi.fn();
        const originalLocation = window.location;
        Object.defineProperty(window, 'location', {
            configurable: true,
            value: { ...originalLocation, reload: reloadSpy }
        });

        try {
            const wrapper = mountTracked(CloudGateAndHub, {
                attachTo: document.body,
                global: {
                    stubs: {
                        DesktopConnectionDialog: true
                    }
                }
            });

            // When envTotpConfigured=true, emergency toggle MUST stay hidden
            expect(document.body.querySelector('form button[type="button"]')).toBeNull();

            // Switch to D1 2FA only (envTotpConfigured=false) -> toggle appears & submits /api/auth/login
            cloudState.envTotpConfigured = false;
            await flushPromises();
            const toggleBtn = document.body.querySelector('form button[type="button"]');
            expect(toggleBtn).not.toBeNull();
            toggleBtn.click();
            await flushPromises();

            const passInput = document.body.querySelector('#cloud-gate-passcode');
            const emInput = document.body.querySelector('#cloud-gate-emergency-token');
            expect(passInput).not.toBeNull();
            expect(emInput).not.toBeNull();

            mocks.cloudFetch.mockResolvedValueOnce({
                authenticated: true,
                usedEmergencyToken: true,
                disabledTotp: true,
                disabledStaticPasscode: false,
                remainingCount: 8,
                totalCount: 10
            });
            passInput.value = 'PrimarySecret2026';
            passInput.dispatchEvent(new Event('input'));
            emInput.value = 'A1!B2@C3';
            emInput.dispatchEvent(new Event('input'));
            document.body.querySelector('form').dispatchEvent(new Event('submit', { cancelable: true }));
            await flushPromises();

            expect(mocks.cloudFetch).toHaveBeenCalledWith('/api/auth/login', {
                method: 'POST',
                json: {
                    passcode: 'PrimarySecret2026',
                    emergencyToken: 'A1!B2@C3'
                }
            });
            expect(reloadSpy).toHaveBeenCalledTimes(1);
            // Notice MUST NOT be prematurely deleted by the watcher microtask before page reload completes!
            expect(sessionStorage.getItem('vrcx_cloud_emergency_recovery_notice')).toContain('"remainingCount":8');
            expect(mocks.toast.success).not.toHaveBeenCalled();
            wrapper.unmount();

            // Simulated post-reload mount with authenticated=true flushes notice once via toast
            cloudState.authenticated = true;
            mountTracked(CloudGateAndHub, {
                attachTo: document.body,
                global: {
                    stubs: {
                        DesktopConnectionDialog: true
                    }
                }
            });
            await flushPromises();
            expect(mocks.toast.success).toHaveBeenCalledTimes(1);
            expect(sessionStorage.getItem('vrcx_cloud_emergency_recovery_notice')).toBeNull();
        } finally {
            Object.defineProperty(window, 'location', {
                configurable: true,
                value: originalLocation
            });
        }
    });

    it('renders 2FA verification field when resetting remaining tokens under 2FA, and supports backup-token disable in both 2FA & static passphrase settings', async () => {
        cloudState.authenticated = true;
        cloudState.staticPasscodeGateEnabled = false;
        cloudState.totpGateEnabled = true;
        cloudState.emergencyTokensEnabled = true;
        cloudState.emergencyTokensAvailable = true;
        cloudState.emergencyTokensRemaining = 6;
        cloudState.emergencyTokensTotal = 10;

        // 1. CloudEmergencyTokensSettings under 2FA asks for TOTP only when resetting remaining > 0
        mocks.cloudFetch.mockResolvedValueOnce({
            enabled: true,
            totalCount: 10,
            usedCount: 4,
            remainingCount: 6,
            canResetWithoutVerification: false,
            staticPasscodeGateEnabled: false,
            totpGateEnabled: true,
            envTotpConfigured: false
        });
        const emergencyWrapper = mount(CloudEmergencyTokensSettings, {
            global: { stubs: { SettingsItem: { template: '<div><slot /></div>' } } }
        });
        await flushPromises();

        const resetBtn = emergencyWrapper
            .findAll('button')
            .find((b) => b.text().includes('cloud_hub.emergency_tokens.reset_btn'));
        await resetBtn.trigger('click');
        expect(emergencyWrapper.find('#emergency-reset-static-passphrase').exists()).toBe(false);
        expect(emergencyWrapper.find('#emergency-reset-totp-code').exists()).toBe(true);
        mocks.cloudFetch.mockResolvedValueOnce({
            enabled: true,
            totalCount: 10,
            usedCount: 0,
            remainingCount: 10,
            canResetWithoutVerification: false,
            tokens: ['A1!B2@C3', 'D4#E5$F6', 'G7%H8^J9', 'K0&L1*M2', 'N3-P4_Q5', 'R6+S7=T8', 'U9?V0!W1', 'X2@Y3#Z4', 'A5$B6%C7', 'D8^E9&F0']
        });
        await emergencyWrapper.find('#emergency-reset-totp-code').setValue('123456');
        await emergencyWrapper.find('form').trigger('submit');
        await flushPromises();
        expect(mocks.cloudFetch).toHaveBeenLastCalledWith('/api/auth/emergency-tokens/reset', {
            method: 'POST',
            json: { code: '123456' }
        });
        // Switching away from Security tab (active=false) MUST immediately clear one-time plaintext tokens!
        expect(emergencyWrapper.text()).toContain('A1!B2@C3');
        await emergencyWrapper.setProps({ active: false });
        await flushPromises();
        expect(emergencyWrapper.text()).not.toContain('A1!B2@C3');
        emergencyWrapper.unmount();

        // 2. CloudTwoFactorSettings disable form supports switching via "忘记口令？" to emergencyToken
        mocks.cloudFetch.mockResolvedValueOnce({
            enabled: true,
            defaultTrustSeconds: 604800,
            trustExpiresAt: '',
            envTotpConfigured: false
        });
        const totpWrapper = mount(CloudTwoFactorSettings, {
            global: { stubs: { SettingsItem: { template: '<div><slot /></div>' } } }
        });
        await flushPromises();
        const openDisable2fa = totpWrapper
            .findAll('button')
            .find((b) => b.text().includes('cloud_hub.two_factor.disable_btn'));
        await openDisable2fa.trigger('click');
        const forgot2fa = totpWrapper
            .findAll('button')
            .find((b) => b.text().includes('cloud_hub.unlock.forgot_passcode_btn'));
        expect(forgot2fa).toBeDefined();
        await forgot2fa.trigger('click');
        mocks.cloudFetch.mockResolvedValueOnce({
            enabled: false,
            usedEmergencyToken: true,
            disabledTotp: true,
            disabledStaticPasscode: false,
            remainingCount: 9,
            totalCount: 10
        });
        await totpWrapper.find('input[name="emergencyToken"]').setValue('A1!B2@C3');
        await totpWrapper.find('form').trigger('submit');
        await flushPromises();
        expect(mocks.cloudFetch).toHaveBeenLastCalledWith('/api/auth/2fa/disable', {
            method: 'POST',
            json: { emergencyToken: 'A1!B2@C3' }
        });
        expect(cloudState.totpGateEnabled).toBe(false);
        totpWrapper.unmount();

        // 3. CloudStaticPasscodeSettings: "未启用" disabled when off, and full "忘记口令？" -> /api/auth/static-passcode/disable when enabled
        cloudState.staticPasscodeGateEnabled = true;
        cloudState.emergencyTokensEnabled = false;
        cloudState.emergencyTokensAvailable = false;
        mocks.cloudFetch.mockResolvedValueOnce({
            enabled: true,
            defaultTrustSeconds: 604800,
            trustExpiresAt: ''
        });
        const staticWrapper = mount(CloudStaticPasscodeSettings, {
            global: { stubs: { SettingsItem: { template: '<div><slot /></div>' } } }
        });
        await flushPromises();
        const openDisableStatic = staticWrapper
            .findAll('button')
            .find((b) => b.text().includes('cloud_hub.static_passcode.disable_btn'));
        await openDisableStatic.trigger('click');
        const notEnabledStaticBtn = staticWrapper
            .findAll('button')
            .find((b) => b.text().includes('cloud_hub.unlock.emergency_not_enabled_btn'));
        expect(notEnabledStaticBtn).toBeDefined();
        expect(notEnabledStaticBtn.attributes('disabled')).toBeDefined();

        // Enable emergency tokens -> switch to backup token & submit invalid then valid token
        cloudState.emergencyTokensEnabled = true;
        cloudState.emergencyTokensAvailable = true;
        await flushPromises();
        const forgotStaticBtn = staticWrapper
            .findAll('button')
            .find((b) => b.text().includes('cloud_hub.unlock.forgot_passcode_btn'));
        await forgotStaticBtn.trigger('click');

        await staticWrapper.find('input[name="emergencyToken"]').setValue('BAD');
        await staticWrapper.find('form').trigger('submit');
        await flushPromises();
        expect(staticWrapper.find('[role="alert"]').text()).toContain('cloud_hub.unlock.emergency_invalid_format');

        await staticWrapper.find('input[name="emergencyToken"]').setValue('D4#E5$F6');
        expect(staticWrapper.find('[role="alert"]').exists()).toBe(false);
        mocks.cloudFetch.mockResolvedValueOnce({
            enabled: false,
            usedEmergencyToken: true,
            disabledStaticPasscode: true,
            disabledTotp: false,
            remainingCount: 8,
            totalCount: 10
        });
        await staticWrapper.find('form').trigger('submit');
        await flushPromises();
        expect(mocks.cloudFetch).toHaveBeenLastCalledWith('/api/auth/static-passcode/disable', {
            method: 'POST',
            json: { emergencyToken: 'D4#E5$F6' }
        });
        expect(cloudState.staticPasscodeGateEnabled).toBe(false);
        expect(cloudState.emergencyTokensRemaining).toBe(8);
        staticWrapper.unmount();
    });

    it('supports one-time 10-token generation, logout plaintext clearing, gated static reset, and no-verification reset when exhausted', async () => {
        cloudState.authenticated = true;
        cloudState.staticPasscodeGateEnabled = true;
        cloudState.totpGateEnabled = false;

        const sampleBatch1 = [
            'A1!B2@C3',
            'D4#E5$F6',
            'G7%H8^J9',
            'K0&L1*M2',
            'N3-P4_Q5',
            'R6+S7=T8',
            'U9?V0!W1',
            'X2@Y3#Z4',
            'A5$B6%C7',
            'D8^E9&F0'
        ];
        const sampleBatch2 = sampleBatch1.map((tok, i) => `${tok.slice(0, 7)}${i}`);

        // 1. Initial status disabled
        mocks.cloudFetch.mockResolvedValueOnce({
            enabled: false,
            totalCount: 0,
            usedCount: 0,
            remainingCount: 0,
            canResetWithoutVerification: false,
            staticPasscodeGateEnabled: true,
            totpGateEnabled: false,
            envTotpConfigured: false
        });

        const wrapper = mount(CloudEmergencyTokensSettings, {
            global: {
                stubs: {
                    SettingsItem: { template: '<div><slot /></div>' }
                }
            }
        });
        await flushPromises();

        // 2. Generate 10 tokens -> displayed once, then cleared when clicking Hide
        mocks.cloudFetch.mockResolvedValueOnce({
            enabled: true,
            totalCount: 10,
            usedCount: 0,
            remainingCount: 10,
            canResetWithoutVerification: false,
            tokens: sampleBatch1
        });
        const enableBtn = wrapper.findAll('button').find((b) => b.text().includes('cloud_hub.emergency_tokens.enable_btn'));
        expect(enableBtn).toBeDefined();
        await enableBtn.trigger('click');
        await flushPromises();

        expect(wrapper.text()).toContain(sampleBatch1[0]);
        expect(wrapper.text()).toContain(sampleBatch1[9]);

        const hideBtn = wrapper.findAll('button').find((b) => b.text().includes('cloud_hub.emergency_tokens.saved_hide_btn'));
        await hideBtn.trigger('click');
        expect(wrapper.text()).not.toContain(sampleBatch1[0]);

        // 3. Remaining > 0 with static passphrase enabled -> reset form asks for static passphrase only
        const resetBtn = wrapper.findAll('button').find((b) => b.text().includes('cloud_hub.emergency_tokens.reset_btn'));
        await resetBtn.trigger('click');
        expect(wrapper.find('#emergency-reset-static-passphrase').exists()).toBe(true);
        expect(wrapper.find('#emergency-reset-totp-code').exists()).toBe(false);

        mocks.cloudFetch.mockResolvedValueOnce({
            enabled: true,
            totalCount: 10,
            usedCount: 0,
            remainingCount: 10,
            canResetWithoutVerification: false,
            tokens: sampleBatch2
        });
        await wrapper.find('#emergency-reset-static-passphrase').setValue('PrincessStatic2026');
        await wrapper.find('form').trigger('submit');
        await flushPromises();

        expect(mocks.cloudFetch).toHaveBeenLastCalledWith('/api/auth/emergency-tokens/reset', {
            method: 'POST',
            json: { passphrase: 'PrincessStatic2026' }
        });
        expect(wrapper.text()).toContain(sampleBatch2[0]);

        // Logout MUST immediately clear revealed plaintext tokens
        cloudState.authenticated = false;
        await flushPromises();
        expect(wrapper.text()).not.toContain(sampleBatch2[0]);
        cloudState.authenticated = true;
        await flushPromises();

        // 4. Exhausted (remaining === 0) -> free reset renders NO passphrase/TOTP input and posts {}
        cloudState.emergencyTokensRemaining = 0;
        cloudState.emergencyTokensAvailable = false;
        await flushPromises();

        const freeResetOpenBtn = wrapper
            .findAll('button')
            .find((b) => b.text().includes('cloud_hub.emergency_tokens.free_reset_btn'));
        expect(freeResetOpenBtn).toBeDefined();
        await freeResetOpenBtn.trigger('click');
        expect(wrapper.find('#emergency-reset-static-passphrase').exists()).toBe(false);
        expect(wrapper.find('#emergency-reset-totp-code').exists()).toBe(false);

        mocks.cloudFetch.mockResolvedValueOnce({
            enabled: true,
            totalCount: 10,
            usedCount: 0,
            remainingCount: 10,
            canResetWithoutVerification: false,
            tokens: sampleBatch1
        });
        await wrapper.find('form').trigger('submit');
        await flushPromises();

        expect(mocks.cloudFetch).toHaveBeenLastCalledWith('/api/auth/emergency-tokens/reset', {
            method: 'POST',
            json: {}
        });
        wrapper.unmount();
    });

    it('keeps zh-CN, en, and zh-TW emergency token and unlock i18n keys 100% symmetric with exact labels', () => {
        const root = resolve(import.meta.dirname, '../../../../');
        const zhCn = JSON.parse(readFileSync(resolve(root, 'src/localization/zh-CN.json'), 'utf8'));
        const en = JSON.parse(readFileSync(resolve(root, 'src/localization/en.json'), 'utf8'));
        const zhTw = JSON.parse(readFileSync(resolve(root, 'src/localization/zh-TW.json'), 'utf8'));

        expect(zhCn.cloud_hub.unlock.forgot_passcode_btn).toBe('忘记口令？');
        expect(zhCn.cloud_hub.unlock.emergency_not_enabled_btn).toBe('未启用');

        expect(Object.keys(zhCn.cloud_hub.unlock).sort()).toEqual(Object.keys(en.cloud_hub.unlock).sort());
        expect(Object.keys(zhCn.cloud_hub.unlock).sort()).toEqual(Object.keys(zhTw.cloud_hub.unlock).sort());
        expect(Object.keys(zhCn.cloud_hub.emergency_tokens).sort()).toEqual(
            Object.keys(en.cloud_hub.emergency_tokens).sort()
        );
        expect(Object.keys(zhCn.cloud_hub.emergency_tokens).sort()).toEqual(
            Object.keys(zhTw.cloud_hub.emergency_tokens).sort()
        );
    });
});
