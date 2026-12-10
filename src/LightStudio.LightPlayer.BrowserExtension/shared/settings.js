// Settings, storage keys and link constants shared by the background and the extension pages.
(() => {
    const api = globalThis.browser ?? globalThis.chrome;

    const defaultPort = 47833;
    const subprotocol = 'lightplayer.browser-link.v1';
    const keys = {
        port: 'port',
        token: 'token',
        pairing: 'pairing',
        capabilities: 'capabilities',
        readySites: 'readySites',
    };

    // Sites whose pages are kept ready to switch a video to the application and back without a
    // reload, until the user edits the list.
    const defaultReadySites = Object.freeze(['youtube.com', 'youtube-nocookie.com', 'bilibili.com']);
    const maxReadySites = 200;
    const hostPattern = /^(?=.{1,253}$)[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*$/;

    function endpoint(port) {
        return `ws://127.0.0.1:${port}/browser-link/v1`;
    }

    function isValidPort(port) {
        return Number.isInteger(port) && port >= 1 && port <= 65535;
    }

    async function load() {
        const stored = await api.storage.local.get([keys.port, keys.token, keys.pairing, keys.capabilities]);
        const port = Number(stored[keys.port]);
        return {
            port: isValidPort(port) ? port : defaultPort,
            token: typeof stored[keys.token] === 'string' && stored[keys.token] ? stored[keys.token] : null,
            pairing: stored[keys.pairing] ?? null,
            capabilities: stored[keys.capabilities] ?? null,
        };
    }

    // The site an entry names, such as "youtube.com" for "www.youtube.com" or an address on it, or
    // null. A site covers its subdomains.
    function normalizeSite(input) {
        let value = String(input ?? '').trim().toLowerCase().replace(/^\*\./, '');
        if (!value) {
            return null;
        }
        if (!/^[a-z][a-z0-9+.-]*:\/\//.test(value)) {
            value = `http://${value}`;
        }
        let host;
        try {
            const url = new URL(value);
            if (url.protocol !== 'http:' && url.protocol !== 'https:') {
                return null;
            }
            host = url.hostname;
        } catch {
            return null;
        }
        host = host.replace(/\.$/, '').replace(/^www\./, '');
        return hostPattern.test(host) ? host : null;
    }

    function normalizeSites(list) {
        const sites = [];
        for (const item of Array.isArray(list) ? list : []) {
            const site = normalizeSite(item);
            if (site && !sites.includes(site)) {
                sites.push(site);
            }
        }
        return sites.slice(0, maxReadySites);
    }

    function isAddress(site) {
        return /^\d+(?:\.\d+){3}$/.test(site) || !site.includes('.');
    }

    // Match patterns of a site: the host and its subdomains on any scheme and port.
    function sitePatterns(site) {
        return [isAddress(site) ? `*://${site}/*` : `*://*.${site}/*`];
    }

    // Whether an origin such as "https://www.youtube.com" belongs to one of the sites.
    function isReadyOrigin(origin, sites) {
        let host;
        try {
            host = new URL(origin).hostname;
        } catch {
            return false;
        }
        return sites.some((site) => host === site || (!isAddress(site) && host.endsWith(`.${site}`)));
    }

    async function loadReadySites() {
        const stored = await api.storage.local.get(keys.readySites);
        const value = stored[keys.readySites];
        return Array.isArray(value) ? normalizeSites(value) : defaultReadySites.slice();
    }

    async function saveReadySites(sites) {
        await api.storage.local.set({ [keys.readySites]: normalizeSites(sites) });
    }

    async function resetReadySites() {
        await api.storage.local.remove(keys.readySites);
    }

    async function savePort(port) {
        await api.storage.local.set({ [keys.port]: port });
    }

    async function savePairing(token, appVersion) {
        await api.storage.local.set({
            [keys.token]: token,
            [keys.pairing]: { state: 'paired', appVersion, pairedAt: Date.now() },
        });
    }

    async function clearPairing(state) {
        await api.storage.local.remove([keys.token, keys.capabilities]);
        if (state) {
            await api.storage.local.set({ [keys.pairing]: { state } });
        } else {
            await api.storage.local.remove(keys.pairing);
        }
    }

    async function saveCapabilities(ready) {
        await api.storage.local.set({ [keys.capabilities]: ready });
    }

    function extensionVersion() {
        return api.runtime.getManifest().version;
    }

    // A name for the application's paired-browsers list, such as "Google Chrome on Linux".
    async function browserName() {
        let name = null;
        if (typeof api.runtime.getBrowserInfo === 'function') {
            const info = await api.runtime.getBrowserInfo();
            name = info.name;
        } else if (globalThis.navigator?.userAgentData) {
            const brands = navigator.userAgentData.brands
                .map((brand) => brand.brand)
                .filter((brand) => !/not.?a.?brand/i.test(brand));
            name = brands.find((brand) => brand !== 'Chromium') ?? brands[0] ?? 'Chromium';
        }
        name ??= 'Browser';
        const platform = globalThis.navigator?.userAgentData?.platform
            || (typeof api.runtime.getPlatformInfo === 'function' ? platformName((await api.runtime.getPlatformInfo()).os) : '');
        return platform ? `${name} on ${platform}` : name;
    }

    function platformName(os) {
        switch (os) {
            case 'win': return 'Windows';
            case 'mac': return 'macOS';
            case 'linux': return 'Linux';
            case 'cros': return 'ChromeOS';
            case 'openbsd': return 'OpenBSD';
            default: return os ?? '';
        }
    }

    globalThis.LightPlayerSettings = Object.freeze({
        defaultPort,
        subprotocol,
        keys,
        endpoint,
        isValidPort,
        defaultReadySites,
        normalizeSite,
        sitePatterns,
        isReadyOrigin,
        loadReadySites,
        saveReadySites,
        resetReadySites,
        load,
        savePort,
        savePairing,
        clearPairing,
        saveCapabilities,
        extensionVersion,
        browserName,
    });
})();
