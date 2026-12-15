// Integration test for the page controller (index.js's default export) - the one thing the
// per-module unit tests in oidcrbac.test.js can't cover, since index.js only exports default.
// Loads the *real* configPage.html markup into jsdom, mocks Jellyfin's ApiClient/Dashboard
// globals, and drives the actual view lifecycle events (viewshow, clicks) a real page load
// would fire, to catch wiring bugs the module split could introduce (wrong id, an event
// listener attached before its target exists, a state setter never called, etc.).
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import initPage from './index.js';
import { __setTestState } from './state.js';

const __dirname = dirname(fileURLToPath(import.meta.url));
const configPageHtml = readFileSync(join(__dirname, '..', 'configPage.html'), 'utf8');

function makeConfig(overrides) {
    return Object.assign({
        Providers: [],
        RoleMappings: [],
        AutoCreateUsers: true,
        MigrateLocalUsers: false,
        BlockPrivateNetworkAuthorities: false,
        AllowedGroups: [],
        RequireVerifiedEmail: false,
        AllowedEmailDomains: [],
        AllowedEmails: [],
        LinkExistingUsersByEmail: false,
        ManageUserPolicy: true,
        EnableLibraryAccessManagement: true,
        ManageLoginButtonBranding: true,
        HideManualLogin: false,
        LoginTitle: '',
        LoginSubtitle: '',
        DefaultRoleName: ''
    }, overrides);
}

// Minimal stand-ins for the Jellyfin dashboard globals oidcrbac.js calls directly (not passed
// in as parameters) - ApiClient for server calls, Dashboard for the loading spinner/alerts.
function installJellyfinGlobals(config) {
    const alerts = [];
    global.ApiClient = {
        getUrl: (path) => 'https://jellyfin.test/' + path,
        getJSON: vi.fn((url) => {
            if (url.includes('Config/Libraries')) return Promise.resolve({});
            if (url.includes('Config/Ratings')) return Promise.resolve([]);
            if (url.includes('LoginButtonSnippet')) return Promise.resolve({ Html: '', Css: '' });
            return Promise.resolve({});
        }),
        getPluginConfiguration: vi.fn(() => Promise.resolve(config)),
        updatePluginConfiguration: vi.fn(() => Promise.resolve({})),
        getNamedConfiguration: vi.fn(() => Promise.resolve({})),
        updateNamedConfiguration: vi.fn(() => Promise.resolve({})),
        ajax: vi.fn(() => Promise.resolve({ Success: false, Error: 'not used in these tests' })),
        getUsers: vi.fn(() => Promise.resolve([{ Id: 'u1', Name: 'alice' }])),
        serverAddress: () => 'https://jellyfin.test'
    };
    global.Dashboard = {
        showLoadingMsg: vi.fn(),
        hideLoadingMsg: vi.fn(),
        alert: vi.fn((opts) => alerts.push(opts)),
        processPluginConfigurationUpdateResult: vi.fn()
    };
    // jsdom doesn't implement window.confirm; the "unpinned providers" save warning uses it.
    global.confirm = vi.fn(() => true);
    window.confirm = global.confirm;
    return { alerts };
}

async function flushMicrotasks() {
    // The viewshow handler chains several .then()s; a handful of empty microtask turns is
    // enough for jsdom + real Promises to settle without resorting to fake timers.
    for (let i = 0; i < 10; i++) {
        await Promise.resolve();
    }
}

describe('index.js default export (full page controller)', () => {
    let view;

    beforeEach(() => {
        __setTestState({ cfg: null, libs: {}, ratings: [] });
        document.body.innerHTML = configPageHtml;
        view = document.body;
    });

    afterEach(() => {
        delete global.ApiClient;
        delete global.Dashboard;
        vi.restoreAllMocks();
    });

    it('wires up without throwing against the real configPage.html markup', () => {
        installJellyfinGlobals(makeConfig());
        expect(() => initPage(view)).not.toThrow();
    });

    it('loads config on viewshow and renders providers/roles into the real markup', async () => {
        installJellyfinGlobals(makeConfig({
            Providers: [{ ProviderId: 'keycloak', DisplayName: 'Keycloak', Enabled: true, ClientId: 'jf', Authority: 'https://idp.example.com' }],
            RoleMappings: [{ RoleName: 'admins', IsAdmin: true }],
            LoginTitle: 'Welcome'
        }));
        initPage(view);

        view.dispatchEvent(new Event('viewshow'));
        await flushMicrotasks();

        expect(view.querySelectorAll('#providerList .oidc-item-card')).toHaveLength(1);
        expect(view.querySelector('#providerList h4').textContent).toBe('Keycloak');
        expect(view.querySelectorAll('#roleMappingList .oidc-item-card')).toHaveLength(1);
        expect(view.querySelector('#loginTitle').value).toBe('Welcome');
        expect(Dashboard.showLoadingMsg).toHaveBeenCalled();
        expect(Dashboard.hideLoadingMsg).toHaveBeenCalled();
    });

    it('switches tabs on tabchange, showing the target panel and hiding the others', async () => {
        // emby-tabs is a real Jellyfin custom element that only upgrades in a browser with its
        // webcomponents-lite polyfill loaded (absent in jsdom), so a plain .click() on a tab
        // button here wouldn't fire its internal handling. Dispatch the tabchange event it fires
        // on click instead, to test our own listener - the part this test suite actually owns.
        installJellyfinGlobals(makeConfig());
        initPage(view);
        view.dispatchEvent(new Event('viewshow'));
        await flushMicrotasks();

        view.querySelector('.oidc-tabs').dispatchEvent(new CustomEvent('tabchange', { detail: { selectedTabIndex: 2 } }));

        expect(view.querySelector('#tab-roles').classList.contains('is-active')).toBe(true);
        expect(view.querySelector('#tab-general').classList.contains('is-active')).toBe(false);
        expect(view.querySelector('.emby-tab-button[data-tab="roles"]').getAttribute('aria-selected')).toBe('true');
        expect(view.querySelector('.emby-tab-button[data-tab="general"]').getAttribute('aria-selected')).toBe('false');
    });

    it('adds a new provider card when "+ Add Provider" is clicked', async () => {
        installJellyfinGlobals(makeConfig());
        initPage(view);
        view.dispatchEvent(new Event('viewshow'));
        await flushMicrotasks();

        expect(view.querySelectorAll('#providerList .oidc-item-card')).toHaveLength(0);
        view.querySelector('#btnAddProvider').click();

        expect(view.querySelectorAll('#providerList .oidc-item-card')).toHaveLength(1);
        expect(view.querySelector('#providerList h4').textContent).toBe('New Provider');
    });

    it('adds a new role mapping card when "+ Add Role Mapping" is clicked', async () => {
        installJellyfinGlobals(makeConfig());
        initPage(view);
        view.dispatchEvent(new Event('viewshow'));
        await flushMicrotasks();

        view.querySelector('#btnAddRoleMapping').click();

        expect(view.querySelectorAll('#roleMappingList .oidc-item-card')).toHaveLength(1);
    });

    it('blocks Save and alerts when two providers share a Provider ID', async () => {
        installJellyfinGlobals(makeConfig({
            Providers: [
                { ProviderId: 'dup', DisplayName: 'A', Enabled: true, ClientId: 'a', Authority: 'https://a.example.com' },
                { ProviderId: 'dup', DisplayName: 'B', Enabled: true, ClientId: 'b', Authority: 'https://b.example.com' }
            ]
        }));
        initPage(view);
        view.dispatchEvent(new Event('viewshow'));
        await flushMicrotasks();

        view.querySelector('#btnSave').click();

        expect(Dashboard.alert).toHaveBeenCalledWith(expect.objectContaining({ title: 'Duplicate Provider ID' }));
        expect(ApiClient.updatePluginConfiguration).not.toHaveBeenCalled();
    });

    it('saves successfully when the form is valid', async () => {
        installJellyfinGlobals(makeConfig({
            Providers: [{
                ProviderId: 'keycloak', DisplayName: 'Keycloak', Enabled: true, ClientId: 'jf',
                Authority: 'https://idp.example.com', PinnedIssuer: 'https://idp.example.com'
            }]
        }));
        initPage(view);
        view.dispatchEvent(new Event('viewshow'));
        await flushMicrotasks();

        view.querySelector('#btnSave').click();
        await flushMicrotasks();

        expect(ApiClient.updatePluginConfiguration).toHaveBeenCalledTimes(1);
        const [, savedConfig] = ApiClient.updatePluginConfiguration.mock.calls[0];
        expect(savedConfig.Providers).toHaveLength(1);
        expect(Dashboard.alert).not.toHaveBeenCalled();
    });

    async function openLinks(links = () => Promise.resolve([])) {
        installJellyfinGlobals(makeConfig({ Providers: [{ ProviderId: 'keycloak', DisplayName: 'Keycloak' }] }));
        const getJSON = ApiClient.getJSON;
        ApiClient.getJSON = vi.fn((url) => url.includes('Config/IdentityMap') ? links() : getJSON(url));
        initPage(view);
        view.dispatchEvent(new Event('viewshow'));
        await flushMicrotasks();
    }

    async function linkAccount(expected) {
        view.querySelector('#linkUser').value = 'u1';
        view.querySelector('#linkProvider').value = 'keycloak';
        if (expected) view.querySelector('#linkExpectedUsername').value = expected;
        view.querySelector('#btnLinkAccount').click();
        await flushMicrotasks();
    }

    it('links the chosen account to the chosen provider and lists pending links', async () => {
        await openLinks(() => Promise.resolve([{ Username: 'alice', ProviderId: 'keycloak', Claimed: false, AdminLinked: true }]));
        await linkAccount();

        const post = ApiClient.ajax.mock.calls[0][0];
        expect(post.type).toBe('POST');
        expect(JSON.parse(post.data)).toEqual({ UserId: 'u1', ProviderId: 'keycloak', Replace: false });
        expect(view.querySelector('#linkPendingList').textContent).toContain('alice');

        view.querySelector('[data-unlink-user]').click();
        await flushMicrotasks();

        expect(ApiClient.ajax.mock.calls[1][0].url)
            .toBe('https://jellyfin.test/sso/OIDC/Config/IdentityMap?providerId=keycloak&username=alice');
    });

    it('sends the IdP username, and removes a link by user id', async () => {
        await openLinks(() => Promise.resolve([{
            UserId: 'u1', Username: 'John Doe', ProviderId: 'keycloak', ExpectedUsername: 'jdoe',
            Claimed: false, AdminLinked: true
        }]));
        await linkAccount(' jdoe ');

        expect(JSON.parse(ApiClient.ajax.mock.calls[0][0].data).ExpectedUsername).toBe('jdoe');
        expect(view.querySelector('#linkExpectedUsername').value).toBe('');
        expect(view.querySelector('#linkPendingList').textContent).toContain('as jdoe');

        view.querySelector('[data-unlink-user]').click();
        await flushMicrotasks();

        expect(ApiClient.ajax.mock.calls[1][0].url)
            .toBe('https://jellyfin.test/sso/OIDC/Config/IdentityMap?providerId=keycloak&userId=u1');
    });

    it('fills in the IdP username the server already knows', async () => {
        await openLinks();
        ApiClient.ajax = vi.fn(() => Promise.reject({ status: 428, json: () => Promise.resolve({ IdpUsername: 'jdoe' }) }));
        await linkAccount();

        expect(view.querySelector('#linkExpectedUsername').value).toBe('jdoe');
        expect(Dashboard.alert).toHaveBeenCalledWith(expect.stringContaining('jdoe'));
    });

    it('forgets the IdP username when another account or provider is picked', async () => {
        await openLinks();
        const box = view.querySelector('#linkExpectedUsername');

        for (const id of ['#linkUser', '#linkProvider']) {
            box.value = 'jdoe';
            view.querySelector(id).dispatchEvent(new Event('change'));
            expect(box.value).toBe('');
        }
    });

    it('does not fill in a suggestion for a selection that has moved on', async () => {
        await openLinks();
        ApiClient.ajax = vi.fn(() => Promise.reject({ status: 428, json: () => Promise.resolve({ IdpUsername: 'jdoe' }) }));

        view.querySelector('#linkUser').value = 'u1';
        view.querySelector('#linkProvider').value = 'keycloak';
        view.querySelector('#btnLinkAccount').click();
        view.querySelector('#linkUser').value = '';
        await flushMicrotasks();

        expect(view.querySelector('#linkExpectedUsername').value).toBe('');
        expect(Dashboard.alert).not.toHaveBeenCalled();
    });

    it('explains a refused IdP username', async () => {
        await openLinks();
        ApiClient.ajax = vi.fn(() => Promise.reject({ status: 422 }));
        await linkAccount();

        expect(Dashboard.alert).toHaveBeenCalledWith(expect.stringContaining('already waiting'));
    });

    it('asks before replacing an existing identity, then resends with Replace', async () => {
        await openLinks();
        ApiClient.ajax = vi.fn()
            .mockImplementationOnce(() => Promise.reject({
                status: 409, json: () => Promise.resolve({ Replaces: 'old-idp', MovesFrom: 'samuel', IdpUsername: 'sam' })
            }))
            .mockImplementation(() => Promise.resolve());
        await linkAccount();

        const asked = window.confirm.mock.calls[0][0];
        expect(asked).toContain('old-idp');
        expect(asked).toContain('samuel');
        expect(JSON.parse(ApiClient.ajax.mock.calls[1][0].data).Replace).toBe(true);
    });

    it('reloads the list when the link to change is already gone', async () => {
        vi.spyOn(console, 'error').mockImplementation(() => {});
        await openLinks(() => Promise.resolve([{ UserId: 'u1', Username: 'alice', ProviderId: 'keycloak', AdminLinked: true }]));
        ApiClient.ajax = vi.fn(() => Promise.reject({ status: 404 }));
        ApiClient.getJSON.mockClear();
        view.querySelector('[data-unlink-user]').click();
        await flushMicrotasks();

        expect(ApiClient.getJSON).toHaveBeenCalled();
    });

    it('leaves a link alone when removal is not confirmed', async () => {
        await openLinks(() => Promise.resolve([{ UserId: 'u1', Username: 'alice', ProviderId: 'keycloak', AdminLinked: true }]));
        window.confirm.mockReturnValue(false);

        view.querySelector('[data-unlink-user]').click();
        await flushMicrotasks();

        expect(window.confirm).toHaveBeenCalledWith(expect.stringContaining("Remove alice's link to keycloak?"));
        expect(ApiClient.ajax).not.toHaveBeenCalled();
    });

    it('says what is missing, then reports the link it made', async () => {
        await openLinks();
        const status = view.querySelector('#linkStatus');
        const button = view.querySelector('#btnLinkAccount');

        button.click();
        expect(status.textContent).toBe('Choose a user and a provider.');
        expect(ApiClient.ajax).not.toHaveBeenCalled();

        view.querySelector('#linkUser').value = 'u1';
        view.querySelector('#linkProvider').value = 'keycloak';
        button.click();
        expect(button.disabled).toBe(true);
        await flushMicrotasks();

        expect(button.disabled).toBe(false);
        expect(status.textContent).toContain('will be linked at their next sign-in');
    });

    it.each([
        ['there are no links', () => Promise.resolve([]), 'No links yet'],
        ['loading fails', () => Promise.reject(new Error('down')), "Couldn't load links"]
    ])('says so when %s', async (_, links, message) => {
        vi.spyOn(console, 'error').mockImplementation(() => {});
        await openLinks(links);

        expect(view.querySelector('#linkPendingList').textContent).toContain(message);
    });

    it('says a change that could not be saved is still in effect', async () => {
        await openLinks();
        ApiClient.ajax = vi.fn(() => Promise.reject({ status: 507 }));
        await linkAccount();

        expect(Dashboard.alert).toHaveBeenCalledWith(expect.stringContaining('in effect'));
    });

    it('escapes what the provider sent in the Test Connection dialog', async () => {
        installJellyfinGlobals(makeConfig({
            Providers: [{ ProviderId: 'keycloak', DisplayName: 'Keycloak', Authority: 'https://idp.test' }]
        }));
        ApiClient.ajax = vi.fn(() => Promise.resolve({
            Success: true, Issuer: 'https://idp.test', TokenEndpoint: '<img src=//evil>'
        }));
        initPage(view);
        view.dispatchEvent(new Event('viewshow'));
        await flushMicrotasks();

        view.querySelector('[data-action="test-provider"]').click();
        await flushMicrotasks();

        const message = Dashboard.alert.mock.calls[0][0].message;
        expect(message).toContain('&lt;img src=//evil&gt;');
        expect(message).not.toContain('<img');
    });
});
