// Admin-created links: let the next SSO sign-in claim an existing Jellyfin account.
import { el, esc, gval, sval } from './dom.js';
import { STRINGS } from './strings.js';

var LINKS_PATH = 'sso/OIDC/Config/IdentityMap';

function options(items, placeholder) {
    return el('option', { value: '' }, esc(placeholder)) + items.map(function (item) {
        return el('option', { value: item.value }, esc(item.label));
    }).join('');
}

function setStatus(view, text) {
    view.querySelector('#linkStatus').textContent = text;
}

function listMessage(view, text) {
    view.querySelector('#linkPendingList').innerHTML = el('div', { class: 'fieldDescription' }, esc(text));
}

// Names go in through a function so a '$' in one isn't read as a replacement pattern.
function fill(template, values) {
    return template.replace(/\{(\w+)\}/g, function (match, key) { return values[key]; });
}

function selectedLabel(view, id) {
    var select = view.querySelector('#' + id);
    return select.options[select.selectedIndex].textContent;
}

function fetchLinks() {
    return ApiClient.getJSON(ApiClient.getUrl(LINKS_PATH));
}

function loadFailed(view, err) {
    console.error('OIDC RBAC: failed to load account links', err);
    listMessage(view, err && err.status === 503 ? STRINGS.links.mapUnreadable : STRINGS.links.loadFailed);
}

function whileDisabled(button, work) {
    button.disabled = true;
    var enable = function () { button.disabled = false; };
    work().then(enable, enable);
}

function renderLinks(view, links) {
    if (!links.length) return listMessage(view, STRINGS.links.empty);
    view.querySelector('#linkPendingList').innerHTML = links.map(function (link) {
        var state = link.Claimed ? STRINGS.links.linked : link.AdminLinked ? STRINGS.links.waiting : STRINGS.links.oldEntry;
        if (link.ExpectedUsername) state += ' ' + STRINGS.links.waitingAs + ' ' + link.ExpectedUsername;
        return el('div', { class: 'oidc-inline-row oidc-mt-xs' },
            el('span', null, esc(link.Username + ' \u2192 ' + link.ProviderId + ' (' + state + ')')) +
            el('button', {
                type: 'button', class: 'oidc-btn-secondary', 'data-unlink-user': link.Username,
                'data-unlink-id': link.UserId || '', 'data-unlink-provider': link.ProviderId,
                'aria-label': fill(STRINGS.links.removeLabel, { user: link.Username, provider: link.ProviderId })
            }, esc(STRINGS.links.removeBtn)));
    }).join('');
}

function loadLinkList(view) {
    return fetchLinks().then(function (links) {
        renderLinks(view, links || []);
    }).catch(function (err) {
        loadFailed(view, err);
    });
}

// The IdP username belongs to one account at one provider, so it goes when either changes.
function forgetName(view) {
    sval(view, 'linkExpectedUsername', '');
}

export function loadLinks(view, providers) {
    forgetName(view);
    setStatus(view, '');
    listMessage(view, STRINGS.links.loading);
    view.querySelector('#linkProvider').innerHTML = options(providers.filter(function (p) { return p.ProviderId; })
        .map(function (p) { return { value: p.ProviderId, label: p.DisplayName || p.ProviderId }; }), STRINGS.links.pickProvider);

    // Both or neither: a list beside an empty user dropdown would look like it had worked.
    return Promise.all([ApiClient.getUsers(), fetchLinks()]).then(function (results) {
        view.querySelector('#linkUser').innerHTML = options((results[0] || []).map(function (u) {
            return { value: u.Id, label: u.Name };
        }), STRINGS.links.pickUser);
        renderLinks(view, results[1] || []);
    }).catch(function (err) {
        loadFailed(view, err);
    });
}

function send(view, request, done, onConflict) {
    return ApiClient.ajax(request)
        .then(function () {
            if (request.type === 'POST') forgetName(view);
            setStatus(view, done);
            return loadLinkList(view);
        })
        .catch(function (err) {
            setStatus(view, '');
            if (onConflict && err && err.status === 409) return onConflict(err);
            if (err && err.status === 428) return suggestName(view, err, JSON.parse(request.data));
            if (err && err.status === 507) {
                Dashboard.alert(STRINGS.links.notSaved);
                return loadLinkList(view);
            }
            console.error('OIDC RBAC: account link request failed', err);
            Dashboard.alert(err && err.status === 422 ? STRINGS.links.nameTaken : STRINGS.links.failed);
            // Already gone, for instance removed from another tab.
            if (err && err.status === 404) return loadLinkList(view);
        });
}

// The IdP knows this account by another name: fill it in for the admin to confirm.
function suggestName(view, response, asked) {
    return response.json().then(function (body) {
        if (gval(view, 'linkUser') !== asked.UserId || gval(view, 'linkProvider') !== asked.ProviderId) return;
        sval(view, 'linkExpectedUsername', body.IdpUsername);
        // A string alert is a plain-text toast, so no escaping here.
        Dashboard.alert(STRINGS.links.nameDiffers + ' ' + body.IdpUsername);
    });
}

function createLink(view, userId, providerId, expected, replace) {
    var user = selectedLabel(view, 'linkUser');
    var done = fill(STRINGS.links.done, { user: user });
    return send(view, {
        type: 'POST',
        url: ApiClient.getUrl(LINKS_PATH),
        contentType: 'application/json',
        data: JSON.stringify({
            UserId: userId, ProviderId: providerId, ExpectedUsername: expected || undefined, Replace: replace
        })
    }, done, replace ? null : function (response) {
        return response.json().then(function (body) {
            var lines = [];
            if (body.Replaces !== null && body.Replaces !== undefined) {
                lines.push(fill(STRINGS.links.confirmReplace, { user: user, provider: body.Replaces }));
            }
            if (body.MovesFrom) {
                lines.push(fill(STRINGS.links.confirmMove, { user: user, name: body.IdpUsername, other: body.MovesFrom }));
            }
            lines.push(STRINGS.links.confirmContinue);
            if (window.confirm(lines.join('\n\n'))) return createLink(view, userId, providerId, expected, true);
        });
    });
}

export function wireLinks(view) {
    ['#linkUser', '#linkProvider'].forEach(function (id) {
        view.querySelector(id).addEventListener('change', function () {
            forgetName(view);
            setStatus(view, '');
        });
    });

    var button = view.querySelector('#btnLinkAccount');
    button.addEventListener('click', function () {
        var userId = gval(view, 'linkUser');
        var providerId = gval(view, 'linkProvider');
        var expected = gval(view, 'linkExpectedUsername').trim();
        if (!userId || !providerId) {
            setStatus(view, STRINGS.links.pickBoth);
            view.querySelector(userId ? '#linkProvider' : '#linkUser').focus();
            return;
        }

        setStatus(view, STRINGS.links.saving);
        whileDisabled(button, function () { return createLink(view, userId, providerId, expected, false); });
    });

    view.querySelector('#linkPendingList').addEventListener('click', function (e) {
        var btn = e.target.closest('[data-unlink-user]');
        if (!btn) return;
        var userId = btn.getAttribute('data-unlink-id');
        var username = btn.getAttribute('data-unlink-user');
        var providerId = btn.getAttribute('data-unlink-provider');
        if (!window.confirm(fill(STRINGS.links.confirmRemove, { user: username, provider: providerId }))) return;

        whileDisabled(btn, function () {
            return send(view, {
                type: 'DELETE',
                url: ApiClient.getUrl(LINKS_PATH) +
                    '?providerId=' + encodeURIComponent(providerId) +
                    (userId ? '&userId=' + encodeURIComponent(userId) : '&username=' + encodeURIComponent(username))
            }, STRINGS.links.removed);
        });
    });
}
