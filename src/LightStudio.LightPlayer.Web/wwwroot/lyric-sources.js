// Each source runs in a worker started by a sandboxed frame: an opaque origin keeps scripts away from the
// app's storage, cookies and page, and a call that is canceled or times out terminates the worker.
const sources = new Map();
const requests = new Map();
const workers = new Map();
let nextSourceId = 1;
let nextRequestId = 1;
let nextWorkerId = 1;
let frame;

function lyricWorker() {
    let script;
    let failure;
    self.onmessage = ({ ports: [port] }) => {
        port.onmessage = async ({ data }) => {
            if ("content" in data) {
                try {
                    script = new Function(`${data.content}\n
                        return {
                            getSourceInfo: () => typeof getSourceInfo === "function" ? getSourceInfo() : [],
                            lookup: (title, artist, signal) => lookupLrcAsync(title, artist, signal),
                            download: (candidateJson, signal) => downloadLrcAsync(JSON.parse(candidateJson), signal)
                        };
                    `)();
                } catch (error) {
                    failure = error;
                }
                return;
            }

            try {
                if (failure) {
                    throw failure;
                }
                const value = await script[data.operation](...data.args, new AbortController().signal);
                port.postMessage({ json: JSON.stringify(value) });
            } catch (error) {
                const stack = typeof error?.stack === "string"
                    ? error.stack.replaceAll(location.href, "lyric-source-worker")
                    : undefined;
                port.postMessage({ error: String(error?.message ?? error), stack });
            }
        };
    };
    self.postMessage("started");
}

function lyricFrame(workerUrl) {
    const workers = new Map();
    addEventListener("message", ({ source, data, ports }) => {
        if (source !== parent) {
            return;
        }
        if (data.type === "stop") {
            workers.get(data.id)?.terminate();
            workers.delete(data.id);
            return;
        }

        let started = false;
        const fail = message => {
            if (!started) {
                parent.postMessage({ id: data.id, error: message }, "*");
            }
        };
        try {
            const worker = new Worker(workerUrl);
            worker.onmessage = () => started = true;
            worker.onerror = event => fail(event.message || "The lyric source worker could not start.");
            worker.postMessage(null, [ports[0]]);
            workers.set(data.id, worker);
        } catch (error) {
            fail(String(error));
        }
    });
}

function getFrame() {
    frame ??= new Promise(resolve => {
        const element = document.createElement("iframe");
        const workerUrl = `data:text/javascript,${encodeURIComponent(`(${lyricWorker})()`)}`;
        element.setAttribute("sandbox", "allow-scripts");
        element.hidden = true;
        element.srcdoc = `<script>(${lyricFrame})(${JSON.stringify(workerUrl)})</script>`;
        element.addEventListener("load", () => resolve(element.contentWindow), { once: true });
        addEventListener("message", ({ source, data }) => {
            const worker = source === element.contentWindow ? workers.get(data?.id) : undefined;
            if (worker) {
                settle(worker, { error: String(data.error) });
                stopWorker(worker.source);
            }
        });
        document.body.append(element);
    });
    return frame;
}

function settle(worker, data) {
    const pending = worker.pending;
    worker.pending = undefined;
    if (!pending) {
        return;
    }
    if (typeof data?.error === "string") {
        const error = new Error(data.error);
        if (typeof data.stack === "string") {
            error.stack = data.stack;
        }
        pending.reject(error);
    } else if (typeof data?.json === "string" || data?.json === undefined) {
        pending.resolve(data?.json);
    } else {
        pending.reject(new Error("The lyric source sent an invalid result."));
    }
}

function startWorker(source) {
    const { port1, port2 } = new MessageChannel();
    const worker = { id: nextWorkerId++, source, port: port1, pending: undefined };
    workers.set(worker.id, worker);
    port1.onmessage = ({ data }) => settle(worker, data);
    port1.postMessage({ content: source.content });
    getFrame().then(frameWindow => frameWindow.postMessage({ type: "start", id: worker.id }, "*", [port2]));
    return worker;
}

function stopWorker(source) {
    const worker = source.worker;
    if (worker) {
        source.worker = undefined;
        workers.delete(worker.id);
        worker.port.close();
        frame.then(frameWindow => frameWindow.postMessage({ type: "stop", id: worker.id }, "*"));
    }
}

function call(source, operation, args) {
    const worker = source.worker ??= startWorker(source);
    return new Promise((resolve, reject) => {
        worker.pending = { resolve, reject };
        worker.port.postMessage({ operation, args });
    });
}

export function create(content) {
    const sourceId = nextSourceId++;
    sources.set(sourceId, { content, worker: undefined, pending: Promise.resolve(), requests: new Set() });
    return sourceId;
}

function getSource(sourceId) {
    const source = sources.get(sourceId);
    if (!source) {
        throw new Error("Lyric source has been disposed.");
    }
    return source;
}

// Startup waits for this, so it gives up well before a lookup would.
export async function readSourceInfo(content) {
    const sourceId = create(content);
    const requestId = beginRequest(sourceId);
    const timeout = setTimeout(() => requests.get(requestId)?.controller.abort(
        new DOMException("Lyric source information timed out after 10 seconds.", "TimeoutError")), 10_000);
    try {
        return await invoke(requestId, "getSourceInfo", []);
    } finally {
        clearTimeout(timeout);
        endRequest(requestId);
        dispose(sourceId);
    }
}

export function beginRequest(sourceId) {
    const source = getSource(sourceId);
    const requestId = nextRequestId++;
    requests.set(requestId, { source, controller: new AbortController() });
    source.requests.add(requestId);
    return requestId;
}

async function invoke(requestId, operation, args) {
    const { source, controller } = requests.get(requestId);
    const signal = controller.signal;
    let onAbort;
    const aborted = new Promise((resolve, reject) => {
        onAbort = () => reject(signal.reason);
        signal.addEventListener("abort", onAbort, { once: true });
        if (signal.aborted) {
            onAbort();
        }
    });
    const result = source.pending.then(async () => {
        signal.throwIfAborted();
        const timeout = setTimeout(() => controller.abort(
            new DOMException("Lyric source timed out after 120 seconds.", "TimeoutError")), 120_000);
        try {
            return await Promise.race([call(source, operation, args), aborted]);
        } finally {
            clearTimeout(timeout);
            if (signal.aborted) {
                stopWorker(source);
            }
        }
    });
    source.pending = result.then(() => undefined, () => undefined);
    try {
        return await Promise.race([result, aborted]);
    } finally {
        signal.removeEventListener("abort", onAbort);
    }
}

export function lookup(requestId, title, artist) {
    return invoke(requestId, "lookup", [title, artist]);
}

export function download(requestId, candidateJson) {
    return invoke(requestId, "download", [candidateJson]);
}

export function cancel(requestId) {
    requests.get(requestId)?.controller.abort();
}

export function endRequest(requestId) {
    const request = requests.get(requestId);
    if (request) {
        request.source.requests.delete(requestId);
        requests.delete(requestId);
    }
}

export function dispose(sourceId) {
    const source = sources.get(sourceId);
    if (source) {
        for (const requestId of source.requests) {
            cancel(requestId);
        }
        stopWorker(source);
        sources.delete(sourceId);
    }
}
