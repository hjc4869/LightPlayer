let sentinel = null;
let pending = null;
let wanted = false;

async function acquire() {
    // One request at a time, so overlapping calls cannot each take a lock that nothing releases.
    while (pending) {
        await pending;
    }

    if (!wanted || sentinel) {
        return;
    }

    const wakeLock = globalThis.navigator?.wakeLock;
    if (!wakeLock || globalThis.document.visibilityState !== 'visible') {
        return;
    }

    pending = request(wakeLock).finally(() => { pending = null; });
    await pending;
}

async function request(wakeLock) {
    let lock;
    try {
        lock = await wakeLock.request('screen');
    } catch {
        // Insecure context, a policy that forbids it, or a browser without the API: the display
        // keeps its own idle behavior.
        return;
    }

    if (!wanted) {
        await release(lock);
        return;
    }

    sentinel = lock;
    lock.addEventListener('release', () => {
        if (sentinel === lock) {
            sentinel = null;
        }
    });
}

async function release(lock) {
    try {
        await lock.release();
    } catch {
        // Already gone.
    }
}

// The browser releases the lock whenever the tab is hidden and never gives it back on its own.
globalThis.document.addEventListener('visibilitychange', () => { void acquire(); });

export async function setKeepScreenOn(value) {
    wanted = value;
    if (value) {
        await acquire();
        return;
    }

    const held = sentinel;
    sentinel = null;
    if (held) {
        await release(held);
    }
}
