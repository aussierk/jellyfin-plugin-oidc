// Shared by CallbackPage.html and LocalLogin.html: how jellyfin-web expects a sign-in to be stored.
function getDeviceId(data) {
    // randomUUID only exists on https and localhost.
    const deviceId = localStorage.getItem(data.deviceIdKey)
        || (crypto.randomUUID ? crypto.randomUUID() : String(Date.now()));
    localStorage.setItem(data.deviceIdKey, deviceId);
    return deviceId;
}

// appRoot is the Jellyfin app's URL, ending in '/'.
function saveCredentials(data, auth, appRoot) {
    localStorage.setItem(data.credentialsKey, JSON.stringify({
        Servers: [{
            Id: auth.ServerId,
            ManualAddress: appRoot.slice(0, -1),
            AccessToken: auth.AccessToken,
            UserId: auth.User.Id,
            DateLastAccessed: Date.now()
        }]
    }));
}
