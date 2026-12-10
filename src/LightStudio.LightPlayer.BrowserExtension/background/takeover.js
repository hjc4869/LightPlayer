// Armed tabs for takeover, and the page-world scripts. Frames of sites kept ready always run
// `takeover/ready.js`; other frames run `takeover/page.js`, registered only while some tab is armed
// by reloading. Each frame of a tab armed that way carries the armed flag and the capability list in
// its session storage, which the page-world script reads synchronously at document start. A tab is
// armed without a reload when a frame of a site kept ready switches a video to the application.
(() => {
    const api = globalThis.browser ?? globalThis.chrome;
    const settings = globalThis.LightPlayerSettings;
    const sessions = globalThis.LightPlayerSessions;

    const storageKey = 'takeoverTabs';
    const flagKey = 'lightplayer.takeover';
    const scriptId = 'lightplayer-takeover';
    const readyScriptId = 'lightplayer-ready';

    function pageScript(id, file, matches, excludeMatches, persist) {
        const script = {
            id,
            js: [file],
            matches,
            allFrames: true,
            runAt: 'document_start',
            world: 'MAIN',
            matchOriginAsFallback: true,
            persistAcrossSessions: persist,
        };
        if (excludeMatches.length) {
            script.excludeMatches = excludeMatches;
        }
        return script;
    }

    let changes = Promise.resolve();

    // Changes to the armed tabs and the registration run one at a time, so concurrent arming,
    // disarming and closing neither lose each other's writes nor register the script twice.
    function serialized(task) {
        const result = changes.then(task);
        changes = result.catch(() => {});
        return result;
    }

    function failure(reason) {
        const error = new Error(reason);
        error.reason = reason;
        return error;
    }

    async function armedTabs() {
        const stored = await api.storage.session.get(storageKey);
        return stored[storageKey] ?? {};
    }

    // Whether the tab was armed by reloading, so its frames carry the flag.
    const flagged = (entry) => entry.flagged !== false;

    // Whether frames of `origin` in the tab are armed: those of the origins that received the flag
    // when the tab was armed. A null origin asks whether the tab is armed at all.
    async function isArmed(tabId, origin) {
        const entry = Number.isInteger(tabId) ? (await armedTabs())[String(tabId)] : undefined;
        return !!entry && (origin === null || (Array.isArray(entry.origins) && entry.origins.includes(origin)));
    }

    // The part of `ready` the page sees: what the application decodes, without versions or budgets.
    function pageCapabilities(ready) {
        return {
            containers: Array.isArray(ready?.containers) ? ready.containers : [],
            video: Array.isArray(ready?.video) ? ready.video : [],
            audio: Array.isArray(ready?.audio) ? ready.audio : [],
            hdr: ready?.hdr === true,
        };
    }

    async function capabilities() {
        let ready = await sessions.cachedCapabilities();
        if (!ready) {
            const status = await sessions.probe();
            if (!status.reachable) {
                throw failure('unreachable');
            }
            if (!status.paired) {
                throw failure('notPaired');
            }
            ready = await sessions.cachedCapabilities();
        }
        if (!ready) {
            throw failure('unreachable');
        }
        return pageCapabilities(ready);
    }

    // The ready script exists while sites are kept ready, and persists across browser sessions so
    // that it runs before the background starts. The takeover script exists while a tab is armed by
    // reloading, and leaves the sites kept ready to the ready script.
    async function updateRegistration(armed) {
        const patterns = (await settings.loadReadySites()).flatMap(settings.sitePatterns);
        const wanted = [];
        if (patterns.length) {
            wanted.push(pageScript(readyScriptId, 'takeover/ready.js', patterns, [], true));
        }
        if (Object.values(armed).some(flagged)) {
            wanted.push(pageScript(scriptId, 'takeover/page.js', ['<all_urls>'], patterns, false));
        }
        const key = (script) => [script.js?.join(), (script.matches ?? []).join(), (script.excludeMatches ?? []).join()].join('|');
        const registered = await api.scripting.getRegisteredContentScripts({ ids: [scriptId, readyScriptId] });
        const kept = new Set(registered.filter((script) => wanted.some((w) => w.id === script.id && key(w) === key(script))).map((script) => script.id));
        const stale = registered.map((script) => script.id).filter((id) => !kept.has(id));
        if (stale.length) {
            await api.scripting.unregisterContentScripts({ ids: stale });
        }
        const added = wanted.filter((script) => !kept.has(script.id));
        if (added.length) {
            await api.scripting.registerContentScripts(added);
        }
    }

    // Writes or removes the flag in every frame of the tab and returns the origins of the frames that
    // took it; frames with opaque origins have no session storage and stay native.
    async function setFlags(tabId, value) {
        try {
            const results = await api.scripting.executeScript({
                target: { tabId, allFrames: true },
                func: (key, flag) => {
                    try {
                        if (flag === null) {
                            sessionStorage.removeItem(key);
                        } else {
                            sessionStorage.setItem(key, flag);
                        }
                        return self.origin;
                    } catch (error) {
                        if (error?.name === 'SecurityError') {
                            return null;
                        }
                        throw error;
                    }
                },
                args: [flagKey, value === null ? null : JSON.stringify(value)],
            });
            return results.map((result) => result.result).filter((origin) => typeof origin === 'string');
        } catch (error) {
            // A tab showing a browser page or a store accepts no scripts.
            console.warn('Light Media Center: the takeover flag could not be written into the tab', error);
            return [];
        }
    }

    // Arms the tab and reloads it. Rejects with `unreachable` or `notPaired` when the application
    // does not answer now: the reloaded page's player would otherwise fail with nothing to play in.
    async function arm(tabId) {
        const status = await sessions.probe();
        if (!status.reachable) {
            throw failure('unreachable');
        }
        if (!status.paired) {
            throw failure('notPaired');
        }
        const caps = await capabilities();
        const origins = await setFlags(tabId, { v: 1, capabilities: caps });
        await serialized(async () => {
            const armed = await armedTabs();
            const previous = armed[String(tabId)]?.origins ?? [];
            armed[String(tabId)] = { at: Date.now(), origins: [...new Set([...previous, ...origins])], flagged: true };
            await api.storage.session.set({ [storageKey]: armed });
            await updateRegistration(armed);
        });
        await api.tabs.reload(tabId);
    }

    // Arms frames of `origin` in the tab without a reload, for a frame of a site kept ready that
    // switches a video to the application, and resolves with the page's capability list.
    async function armReady(tabId, origin) {
        if (!Number.isInteger(tabId) || typeof origin !== 'string' || !settings.isReadyOrigin(origin, await settings.loadReadySites())) {
            throw failure('error');
        }
        const status = await sessions.probe();
        if (!status.reachable) {
            throw failure('unreachable');
        }
        if (!status.paired) {
            throw failure('notPaired');
        }
        const caps = await capabilities();
        await serialized(async () => {
            const armed = await armedTabs();
            const previous = armed[String(tabId)];
            armed[String(tabId)] = {
                at: Date.now(),
                origins: [...new Set([...(previous?.origins ?? []), origin])],
                flagged: previous ? flagged(previous) : false,
            };
            await api.storage.session.set({ [storageKey]: armed });
        });
        return caps;
    }

    async function disarm(tabId, reload) {
        await serialized(async () => {
            const armed = await armedTabs();
            if (Object.hasOwn(armed, String(tabId))) {
                delete armed[String(tabId)];
                await api.storage.session.set({ [storageKey]: armed });
            }
            await updateRegistration(armed);
        });
        if (reload) {
            await setFlags(tabId, null);
            await api.tabs.reload(tabId);
        }
    }

    // State for frames of `origin` in the tab, or for the tab when it is null: whether they are
    // armed, and the page's capability list if so; whether the tab was armed without a reload
    // (`ready`), and whether the origin is of a site kept ready (`readySite`).
    async function state(tabId, origin) {
        const readySite = origin !== null && settings.isReadyOrigin(origin, await settings.loadReadySites());
        if (!await isArmed(tabId, origin)) {
            return { armed: false, readySite };
        }
        const entry = (await armedTabs())[String(tabId)];
        const ready = !!entry && !flagged(entry);
        let caps = null;
        try {
            caps = await capabilities();
        } catch (error) {
            if (!error.reason) {
                throw error;
            }
        }
        return { armed: true, ready, readySite, capabilities: caps };
    }

    api.tabs.onRemoved.addListener((tabId) => {
        disarm(tabId, false).catch((error) => console.error('Light Media Center: disarming a closed tab failed', error));
    });

    function register() {
        serialized(async () => updateRegistration(await armedTabs())).catch((error) => console.error('Light Media Center: updating the takeover registration failed', error));
    }

    api.storage.onChanged.addListener((changes, area) => {
        if (area === 'local' && changes[settings.keys.readySites]) {
            register();
        }
    });

    // The takeover registration does not outlive the browser session, while armed tabs in session
    // storage can outlive the background context, and the list of sites kept ready can change while
    // the background is away; they are brought in line when it starts.
    register();

    globalThis.LightPlayerTakeoverTabs = Object.freeze({ arm, armReady, disarm, isArmed, state });
})();
