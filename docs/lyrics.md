# Lyrics source extensions

Light Media Center loads lyrics sources from JavaScript files in its application-data
`Scripts` directory. Desktop, Android, server, and `lrctest` run scripts with
[Jint](https://github.com/sebastienros/jint); the web client uses the browser's
JavaScript engine. A script must define the two async functions below. It may also define `getSourceInfo`
to provide text and links for source-selection interfaces. See
[`lrclib.js`](../src/LightStudio.LightPlayer/Resource/lrclib.js) for the bundled
implementation.

Scripts are trusted code. The web client runs each source in a worker of its own
with an opaque origin, so a script there cannot reach the app's storage, cookies,
or page; on the installed heads it runs inside the app. Only install extensions from
sources you trust. Each source keeps its own function scope and state between calls.

## Interface

```js
function getSourceInfo() {
    return [
        { text: "Provider information" },
        { text: "Terms of use", url: "https://example.com/terms" }
    ];
}

async function lookupLrcAsync(title, artist, signal) {
    // Return an array of lyric candidates.
}

async function downloadLrcAsync(lrcInfo, signal) {
    // Return the selected lyric content and type.
}
```

`getSourceInfo` is optional. It returns an array of JSON-serializable items. Each
item must contain display `text`; adding an absolute `url` renders that text as
an external link. Scripts without this function return no source information.

`lookupLrcAsync` receives the requested title and artist as strings. It must
return an array of JSON-serializable objects with this shape:

```js
{
    opaque: {},          // Optional source-specific, JSON-serializable data
    title: "Track title",
    artist: "Artist",
    album: "Album",
    duration: 240.5,     // Seconds
    instrumental: false
}
```

Missing properties receive their .NET defaults. Light Media Center adds the source
name itself. Use `opaque` to carry IDs, URLs, or already-fetched lyrics into
`downloadLrcAsync`; its value is serialized to JSON between calls.

`downloadLrcAsync` receives one candidate and must return:

```js
{ content: "[00:01.00]Lyrics", type: "synced" }
```

`type` is `"synced"` for timestamped LRC. Every other value is treated as
plain lyrics. Empty or whitespace-only `content` means that no lyrics are
available.

Synced lines start with one or more time tags: `[mm:ss]`, `[mm:ss.xx]` with
one to three fraction digits, `[mm:ss:xx]`, or `[hh:mm:ss.xx]`. Enhanced LRC
word times such as `<mm:ss.xx>` are removed from the text, and lines that
share a time keep their order. The `ti`, `ar`, `al`, `au`, `by`, and `offset`
tags are read in any letter case.

Both functions may return values directly or through an async `Promise`.
A function that returns nothing reports no candidates or no lyrics, as does
`getSourceInfo` for no source information.
Calls for one source are serialized, receive an `AbortSignal`, and
have a 120-second timeout. Script execution for a call, including synchronous
loops, stops when the call is canceled or times out. On installed heads, pass the
signal to `fetch` so canceled lookups also stop their network requests. The web
client stops such a call by terminating the source's worker, which also ends its
requests, and starts the script again with fresh state for the next call.

## Runtime APIs

Use standard JavaScript and web APIs. Jint enables its web APIs and `fetch`
support with a 120-second HTTP timeout. The web client uses the native APIs of a
dedicated worker, including `fetch`, `AbortController`, and promises; the DOM and
the origin's storage are not available there.

For example:

```js
async function lookupLrcAsync(title, artist, signal) {
    const query = `track_name=${encodeURIComponent(title)}&artist_name=${encodeURIComponent(artist)}`;
    const response = await fetch(`https://lrclib.net/api/search?${query}`, { signal });
    if (!response.ok) {
        throw new Error(`LRCLIB request failed with status ${response.status}`);
    }

    return (await response.json()).map(item => ({
        opaque: {
            plainLyrics: item.plainLyrics,
            syncedLyrics: item.syncedLyrics
        },
        title: item.trackName || item.name,
        artist: item.artistName,
        album: item.albumName,
        duration: item.duration,
        instrumental: item.instrumental
    }));
}

async function downloadLrcAsync(lrcInfo, signal) {
    if (lrcInfo.opaque.syncedLyrics) {
        return { content: lrcInfo.opaque.syncedLyrics, type: "synced" };
    }

    return { content: lrcInfo.opaque.plainLyrics || "", type: "plain" };
}
```

### NativeAOT and Browser Hosting

The runtime interface is `IJsDownloadSource`. The installed heads inject the
`JsDownloadSource` implementation from `LightStudio.Lyrics.Jint`, while the web
head injects `BrowserJsDownloadSource`. Candidate and download conversion use
the same source-generated JSON serializers, including under NativeAOT and
WebAssembly trimming. The browser dependency graph contains no Jint packages.

`JsonLyricSourceService` creates one source per script on first use after a script
is added or removed. Lookups and downloads already running keep the sources they
started with, and replaced sources are disposed when the last of them finishes.

The browser host adds a hidden `sandbox="allow-scripts"` frame to the page.
The frame starts one worker per source from a `data:` URL, so the worker has an
opaque origin in every browser, and the script is evaluated there with
`Function`. The page and each worker exchange structured messages over a
private `MessageChannel`. The page cannot wait for a worker synchronously, so
the web head reads the `getSourceInfo` results of its bundled scripts at
startup. A custom Content Security Policy must allow the frame's inline script,
`data:` workers (`worker-src data:`), and `'unsafe-eval'`. The current hosting
configuration does not set a Content Security Policy.

### HTTP Behavior Per Head

The network implementation and platform policy differ by head. Installed heads
and `lrctest` use Jint `fetch` backed by .NET `HttpClient`; HTTPS certificate
validation uses the platform trust facilities.

| Head | Handler | What differs |
| --- | --- | --- |
| Desktop/Mobile, server, `lrctest` | `SocketsHttpHandler` | HTTP and HTTPS requests follow the host's network policy. |
| Browser (WebAssembly) | Native browser `fetch` in an opaque-origin worker | Requests carry `Origin: null` and no cookies, so providers must allow cross-origin requests from any origin (`Access-Control-Allow-Origin: *` or `null`) and any non-safelisted request headers. The browser controls forbidden headers and applies mixed-content, cookie, and credential policies. The browser head provisions `lrclib.js` alone. |

The macOS and iOS HTTP paths use managed sockets rather than `NSURLSession`.
Apple's [App Transport Security (ATS)](https://developer.apple.com/documentation/security/preventing-insecure-network-connections)
applies to the URL Loading System, not lower-level socket connections, so its
HTTPS requirements do not govern these paths. Local-network privacy permissions
are separate from ATS.

Practical consequences for a script:

- Prefer `https://` for providers shared across heads. Browser mixed-content
  rules can block `http://` endpoints even when installed heads allow them.
- Treat transport headers (`Accept-Encoding`, `Connection`, `Host`,
  `Content-Length`) as owned by the network stack. For browser-compatible
  scripts, use only headers permitted by the browser and provider's CORS policy.
- Do not depend on a specific TLS version, cipher, or on a proxy being
  honored; those depend on the runtime, OS, and host configuration.
- Pass the supplied abort signal to each request.

## Testing a script

`tools/lrctest` is a console harness that runs a script through the same
Jint-based `JsDownloadSource` engine the installed apps use, without installing it or starting Light
Player. The script file name (without extension) becomes the source name.

```
dotnet run --project tools/lrctest -- <script.js> <title> [artist] [options]
```

| Option | Meaning |
| --- | --- |
| `-d`, `--download <index>` | Download the candidate at the given zero-based index. |
| `-i`, `--info` | Display the items returned by `getSourceInfo` without performing a lookup. |
| `-o`, `--out <file>` | Write the downloaded lyrics to a file instead of stdout. |
| `-h`, `--help` | Show usage. |

`--info` prints source information without performing a lookup. In normal lookup
mode, omitting `--download` only calls `lookupLrcAsync` and lists the candidates
it returned, so lookup and download can be checked separately:

```console
$ dotnet run --project tools/lrctest -- src/LightStudio.LightPlayer/Resource/lrclib.js --info
Source information from 'lrclib':
    Terms of Use -> https://lrclib.net/docs

$ dotnet run --project tools/lrctest -- src/LightStudio.LightPlayer/Resource/lrclib.js "Bohemian Rhapsody" Queen
20 candidate(s) from 'lrclib':
  [0] Bohemian rhapsody - Queen | album: The greatest hits | 351s
  ...

$ dotnet run --project tools/lrctest -- src/LightStudio.LightPlayer/Resource/lrclib.js "Bohemian Rhapsody" Queen -d 0

type: Synced
[00:00.00]Is this the real life
...
```

Script exceptions and rejected promises are reported with their full .NET stack
trace.

### Testing under NativeAOT

`dotnet run` uses the JIT runtime. The tool is configured for NativeAOT,
so publishing it checks the script and Jint web APIs under trimming:

```
dotnet publish tools/lrctest -c Release -r linux-x64 -p:Platform=x64
./artifacts/publish/lrctest/release_linux-x64/lrctest <script.js> <title> [artist] [options]
```

Use the runtime identifier and matching MSBuild platform for the machine you are
on (`linux-x64`/`x64`, `win-x64`/`x64`, `osx-arm64`/`ARM64`, ...).

Browser validation requires running the script in the web client because
`lrctest` does not exercise browser CORS, CSP, or page-thread behavior.