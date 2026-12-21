// Page-world takeover shim, last part of the takeover bundle. It runs in one of two modes:
//
// - takeover, in an armed frame: every MediaSource is a remote one; an element given its object URL
//   is taken over: HTMLMediaElement accessors serve the remote element state for that element only,
//   and its events come from that state. The native element loads an empty native MediaSource
//   meanwhile, so it neither plays nor reports errors.
// - ready, in a frame of a site kept ready: the page's MediaSource objects stay native, and a mirror
//   of each buffer is kept. When the user sends a video to the application, its element, source and
//   buffers are diverted to the remote classes in place, and the application is given the mirrored
//   media; returning gives the native buffers the media the page appended meanwhile and ends the
//   diversion. The page does not reload either way.
//
// Messages to and from the application pass through the content script over a MessagePort.
'use strict';
(function () {
  const R = globalThis.LightPlayerRemote;
  const armed = globalThis.LightPlayerTakeover;
  if (!R || !armed) return;
  const { internal } = R;
  const ready = armed.mode === 'ready';

  // ---- natives, captured before page scripts run ----

  const W = window;
  const getOwn = Object.getOwnPropertyDescriptor;
  const define = Object.defineProperty;
  const apply = Reflect.apply;
  const NativeMediaSource = W.MediaSource;
  const NativeEvent = W.Event;
  const NativeMessageChannel = W.MessageChannel;
  const windowPost = W.postMessage;
  const portPost = W.MessagePort.prototype.postMessage;
  const nativeDispatch = W.EventTarget.prototype.dispatchEvent;
  const nativeAdd = W.EventTarget.prototype.addEventListener;
  const nativeRemove = W.EventTarget.prototype.removeEventListener;
  const MediaProto = W.HTMLMediaElement.prototype;
  const VideoProto = W.HTMLVideoElement.prototype;
  const SourceProto = W.HTMLSourceElement.prototype;
  const ElementProto = W.Element.prototype;
  const nativeHasAttribute = ElementProto.hasAttribute;
  const nativeGetAttribute = ElementProto.getAttribute;
  const getter = (proto, name) => (getOwn(proto, name) || {}).get;
  const localNameOf = getter(ElementProto, 'localName');
  const firstChildOf = getter(ElementProto, 'firstElementChild');
  const nextSiblingOf = getter(ElementProto, 'nextElementSibling');
  const parentOf = getter(W.Node.prototype, 'parentElement');
  const nativeSrcGet = getter(MediaProto, 'src');
  const nativeSrcObjectGet = getter(MediaProto, 'srcObject');
  const nativeCurrentSrc = getter(MediaProto, 'currentSrc');
  const nativeNetworkState = getter(MediaProto, 'networkState');
  const nativeMediaKeys = getter(MediaProto, 'mediaKeys');
  const nativeLevels = ['volume', 'muted', 'defaultPlaybackRate', 'playbackRate'].map((name) => [name, getter(MediaProto, name)]);
  const nativeSourceSrc = getter(SourceProto, 'src');
  const nativeHidden = getter(W.Document.prototype, 'hidden');
  const nativeGetElements = W.Document.prototype.getElementsByTagName;
  const MEDIA_EVENTS = R.ELEMENT_EVENTS;
  const nativeTime = getOwn(MediaProto, 'currentTime');
  const nativePaused = getter(MediaProto, 'paused');
  const nativeEnded = getter(MediaProto, 'ended');
  const nativeSeeking = getter(MediaProto, 'seeking');
  const nativeReadyState = getter(MediaProto, 'readyState');
  const nativePlay = MediaProto.play;
  const nativePause = MediaProto.pause;
  const nativeVideoWidth = getter(VideoProto, 'videoWidth');
  const nativeVideoHeight = getter(VideoProto, 'videoHeight');
  const nativeTimeRanges = { length: getter(W.TimeRanges.prototype, 'length'), start: W.TimeRanges.prototype.start, end: W.TimeRanges.prototype.end };

  // Descriptors replaced here, restored when the frame stands down.
  const replaced = [];
  let inert = false;

  // Wrappers are proxies of the native function they replace, so name, length, descriptor and the
  // native-code source text stay those of the native member.
  function proxyOf(native, impl) {
    return new Proxy(native, {
      apply(target, self, args) {
        return impl(self, args);
      },
    });
  }

  function redefine(target, key, descriptor) {
    replaced.push([target, key, getOwn(target, key)]);
    define(target, key, descriptor);
  }

  function wrapMethod(proto, name, impl) {
    const d = getOwn(proto, name);
    if (!d || typeof d.value !== 'function') return null;
    const native = d.value;
    redefine(proto, name, {
      value: proxyOf(native, (self, args) => (inert ? apply(native, self, args) : impl(self, args, native))),
      writable: d.writable,
      enumerable: d.enumerable,
      configurable: d.configurable,
    });
    return native;
  }

  function wrapAccessor(proto, name, getImpl, setImpl) {
    const d = getOwn(proto, name);
    if (!d || !d.get) return null;
    const get = d.get;
    const set = d.set;
    redefine(proto, name, {
      get: getImpl ? proxyOf(get, (self, args) => (inert ? apply(get, self, args) : getImpl(self, get))) : get,
      set: set && setImpl ? proxyOf(set, (self, args) => (inert ? apply(set, self, args) : setImpl(self, args, set))) : set,
      enumerable: d.enumerable,
      configurable: d.configurable,
    });
    return d;
  }

  // ---- channel to the content script ----

  const channel = new NativeMessageChannel();
  const port = channel.port1;

  function post(message, transfer) {
    apply(portPost, port, [message, transfer || []]);
  }

  let capabilities = armed.flag.capabilities && typeof armed.flag.capabilities === 'object' ? armed.flag.capabilities : null;
  R.setCapabilities(capabilities);

  // ---- remote sources and their native stand-ins (takeover) ----

  // Native object URL of a remote MediaSource -> { ms, url, fake, dummy, elements, sources }. `fake`
  // is the remote module's URL for the same source; `dummy` is the empty native MediaSource the
  // native element loads instead.
  const remoteByUrl = new Map();
  const remoteByDummy = new WeakMap();

  function isRemoteSource(value) {
    return value !== null && typeof value === 'object' && !!internal.mediaSourceCore(value);
  }

  function standIn(ms, createUrl) {
    const dummy = new NativeMediaSource();
    const record = { ms, url: null, fake: internal.createObjectUrl(ms), dummy, elements: new Set(), sources: new Set() };
    if (createUrl) {
      record.url = apply(createUrl, W.URL, [dummy]);
      remoteByUrl.set(record.url, record);
    }
    remoteByDummy.set(dummy, record);
    apply(nativeAdd, dummy, ['sourceopen', () => onDummyOpen(record)]);
    return record;
  }

  // The candidate the native resource selection takes: srcObject, the src attribute, or the first
  // <source> child with a src attribute.
  function selectedRecord(element) {
    const object = apply(nativeSrcObjectGet, element, []);
    if (object) return remoteByDummy.get(object) || null;
    if (apply(nativeHasAttribute, element, ['src'])) return remoteByUrl.get(apply(nativeSrcGet, element, [])) || null;
    for (let child = apply(firstChildOf, element, []); child; child = apply(nextSiblingOf, child, [])) {
      if (apply(localNameOf, child, []) === 'source' && apply(nativeHasAttribute, child, ['src'])) {
        return remoteByUrl.get(apply(nativeSourceSrc, child, [])) || null;
      }
    }
    return null;
  }

  function isMediaElement(value) {
    if (value === null || typeof value !== 'object') return false;
    try {
      apply(nativeNetworkState, value, []);
      return true;
    } catch (e) {
      if (e instanceof TypeError) return false;
      throw e;
    }
  }

  // The native element attached a stand-in: the page attached the source in a way no wrapper saw,
  // such as a <source> child. The native element already fired loadstart.
  function onDummyOpen(record) {
    if (inert) return;
    let element = null;
    const matches = (e) => isMediaElement(e) && apply(nativeCurrentSrc, e, []) === record.url;
    for (const e of record.elements) if (matches(e)) element = e;
    for (const s of record.sources) {
      const parent = apply(parentOf, s, []);
      if (!element && matches(parent)) element = parent;
    }
    if (!element) {
      for (const tag of ['video', 'audio']) {
        for (const e of apply(nativeGetElements, document, [tag])) if (!element && matches(e)) element = e;
      }
    }
    if (!element) {
      console.warn('Light Media Center: a taken-over source was attached to an element that cannot be found');
      return;
    }
    record.elements.add(element);
    const entry = entryOf(element);
    if (entry.active) {
      // The native element's events are stopped, so the remote state reloads with its own events.
      if (entry.candidate === record) return;
      entry.candidate = record;
      entry.state.load();
    } else {
      entry.candidate = record;
      activate(entry, null);
      entry.state.networkState = 2;
      if (!entry.state.tryAttach(record.fake)) entry.state.sourceFailure();
    }
    refreshSoon(entry);
  }

  // ---- taken-over elements ----

  const entries = new WeakMap();
  const sessions = new Map();
  const keyed = new WeakSet();
  let nextSid = 0;

  function entryOf(element) {
    let entry = entries.get(element);
    if (!entry) {
      entry = { element, sid: 0, session: null, state: null, active: false, candidate: null, attached: false, stopping: false, protected: false };
      entries.set(element, entry);
    }
    return entry;
  }

  function activeEntry(element) {
    if (element === null || typeof element !== 'object') return null;
    const entry = entries.get(element);
    return entry && entry.active ? entry : null;
  }

  function makeLink(sid) {
    return {
      capabilities,
      onmessage: null,
      onclose: null,
      send(message) {
        post({ k: 'send', sid, message });
      },
      append(buffer, sequence, bytes) {
        post({ k: 'append', sid, buffer, sequence, data: bytes }, [bytes]);
      },
    };
  }

  // `owner` is the session the host serves; events of an earlier session do not reach the element.
  function makeHost(entry) {
    return {
      owner: null,
      fire(type) {
        if (entry.active && entry.session === this.owner) apply(nativeDispatch, entry.element, [new NativeEvent(type)]);
      },
      resourceCandidates() {
        return entry.candidate ? { mode: 'attribute', url: entry.candidate.fake } : null;
      },
      get autoplay() {
        return apply(nativeHasAttribute, entry.element, ['autoplay']);
      },
      get loop() {
        return apply(nativeHasAttribute, entry.element, ['loop']);
      },
    };
  }

  // A new session per activation after the previous one ended; volume and rate carry over, since
  // the native element keeps them in step.
  function startSession(entry) {
    const sid = ++nextSid;
    const link = makeLink(sid);
    const host = makeHost(entry);
    const session = R.createSession(link, { host, title: '', pageUrl: '' });
    host.owner = session;
    const state = session.state;
    for (const [name, get] of nativeLevels) state[name] = apply(get, entry.element, []);
    session.onclose = () => {
      sessions.delete(sid);
      refreshSoon(entry);
    };
    entry.sid = sid;
    entry.session = session;
    entry.state = state;
    entry.protected = false;
    sessions.set(sid, { entry, link, session });
    post({ k: 'session', sid });
  }

  function installStopper(element) {
    if (entries.get(element).stopper) return;
    entries.get(element).stopper = true;
    for (const type of MEDIA_EVENTS) apply(nativeAdd, element, [type, stopNative, true]);
  }

  // Events of the native element do not reach the page while the element is taken over.
  function stopNative(event) {
    if (event.isTrusted && (activeEntry(event.target) || swallowed(event))) event.stopImmediatePropagation();
  }

  // Events that the shim's own calls cause on an element that is native again, which the page
  // already heard from the remote state.
  const SWALLOW_MS = 1000;

  function swallow(entry, types) {
    entry.swallow = new Map(types.map((type) => [type, 1]));
    entry.swallowUntil = performance.now() + SWALLOW_MS;
  }

  function swallowed(event) {
    const entry = entries.get(event.target);
    const count = entry && entry.swallow ? entry.swallow.get(event.type) : 0;
    if (!count || performance.now() > entry.swallowUntil) return false;
    entry.swallow.set(event.type, count - 1);
    return true;
  }

  // `networkStateBefore` is the native element's state before the load that took it over, so the
  // remote state fires abort and emptied as the native element would have.
  function activate(entry, networkStateBefore) {
    if (!entry.session || entry.session.closed) startSession(entry);
    const fresh = !entry.active;
    entry.active = true;
    installStopper(entry.element);
    if (fresh && networkStateBefore !== null && entry.state.networkState === 0) entry.state.networkState = networkStateBefore;
    if (keyed.has(entry.element) || apply(nativeMediaKeys, entry.element, [])) protect(entry);
    if (entry.candidate && entry.candidate.url) post({ k: 'element', sid: entry.sid, url: entry.candidate.url });
  }

  // The element loads a source that is not remote: the remote state detaches without events and
  // the native element is in charge again. The session stays, so a later remote source continues it.
  function deactivate(entry) {
    entry.candidate = null;
    entry.active = false;
    if (entry.state) entry.state.load();
    refreshSoon(entry);
  }

  // Runs after the native element started a load: src, srcObject, the src attribute or load().
  function sourceAssigned(element, networkStateBefore) {
    const record = selectedRecord(element);
    const entry = entries.get(element);
    if (record) {
      const e = entry || entryOf(element);
      record.elements.add(element);
      e.candidate = record;
      activate(e, networkStateBefore);
      e.state.load();
      refreshSoon(e);
    } else if (entry && entry.active) {
      deactivate(entry);
    }
  }

  function refreshSoon(entry) {
    queueMicrotask(() => queueMicrotask(() => refresh(entry)));
  }

  function refresh(entry) {
    const attached = !!(entry.active && entry.state && entry.state.mediaSource && entry.session && !entry.session.closed);
    if (attached !== entry.attached) {
      entry.attached = attached;
      if (entry.sid) post({ k: 'attached', sid: entry.sid, value: attached });
    }
    updateMask();
  }

  // Media keys on a taken-over element end its session with `encrypted` before anything else goes
  // out; the content script then returns the page to the browser's own playback.
  function protect(entry) {
    if (entry.protected || !entry.session) return;
    entry.protected = true;
    post({ k: 'protected', sid: entry.sid });
    entry.session.close('encrypted');
  }

  // ---- visibility: a page with an active session sees itself as visible ----

  let masked = false;

  function computeMask() {
    for (const { entry, session } of sessions.values()) {
      if (entry.active && entry.session === session && !session.closed && entry.state.mediaSource) return true;
    }
    return false;
  }

  function pageHidden() {
    return masked ? false : apply(nativeHidden, document, []);
  }

  function updateMask() {
    const next = computeMask();
    if (next === masked) return;
    const before = pageHidden();
    masked = next;
    if (pageHidden() !== before) apply(nativeDispatch, document, [new NativeEvent('visibilitychange', { bubbles: true })]);
  }

  // ---- installation ----

  function installGlobals() {
    const globals = [['MediaSource', R.MediaSource], ['SourceBuffer', R.SourceBuffer], ['SourceBufferList', R.SourceBufferList]];
    for (const [name, remote] of globals) {
      const d = getOwn(W, name);
      if (!d || typeof d.value !== 'function') continue;
      redefine(W, name, { value: dress(remote, d.value), writable: d.writable, enumerable: d.enumerable, configurable: d.configurable });
    }
    for (const name of ['ManagedMediaSource', 'ManagedSourceBuffer']) {
      if (getOwn(W, name)) {
        replaced.push([W, name, getOwn(W, name)]);
        delete W[name];
      }
    }
  }

  // Gives a remote class the shape of the native interface: its members become proxies of the
  // native members, with the native descriptors, and the global is a proxy of the class.
  function dress(remote, native) {
    const rp = remote.prototype;
    const np = native.prototype;
    for (const key of Reflect.ownKeys(rp)) {
      if (key === 'constructor' || key === Symbol.toStringTag) continue;
      const rd = getOwn(rp, key);
      const nd = getOwn(np, key);
      define(rp, key, nd ? shaped(rd, nd) : Object.assign(rd, { enumerable: true }));
    }
    for (const key of Reflect.ownKeys(remote)) {
      if (key === 'prototype' || key === 'name' || key === 'length') continue;
      const nd = getOwn(native, key);
      if (nd) define(remote, key, shaped(getOwn(remote, key), nd));
      else delete remote[key];
    }
    define(remote, 'length', getOwn(native, 'length'));
    const global = new Proxy(remote, {});
    define(rp, 'constructor', { value: global, writable: true, enumerable: false, configurable: true });
    return global;
  }

  function shaped(rd, nd) {
    const common = { enumerable: nd.enumerable, configurable: nd.configurable };
    if ('value' in nd) {
      const value = typeof nd.value === 'function' && typeof rd.value === 'function'
        ? proxyOf(nd.value, (self, args) => apply(rd.value, self, args))
        : rd.value;
      return Object.assign(common, { value, writable: nd.writable });
    }
    return Object.assign(common, {
      get: nd.get && rd.get ? proxyOf(nd.get, (self) => apply(rd.get, self, [])) : rd.get,
      set: nd.set && rd.set ? proxyOf(nd.set, (self, args) => apply(rd.set, self, args)) : rd.set,
    });
  }

  function installObjectUrls() {
    const URLClass = W.URL;
    const create = wrapMethod(URLClass, 'createObjectURL', (self, args, native) => {
      if (args.length && isRemoteSource(args[0])) return standIn(args[0], native).url;
      return apply(native, self, args);
    });
    wrapMethod(URLClass, 'revokeObjectURL', (self, args, native) => {
      const result = apply(native, self, args);
      const record = remoteByUrl.get(String(args[0]));
      if (record) {
        remoteByUrl.delete(record.url);
        // A source assigned just before stays resolvable for the load the assignment started.
        setTimeout(() => internal.revokeObjectUrl(record.fake), 0);
      }
      return result;
    });
    return create;
  }

  // Load triggers: the native operation runs first and starts the native load; the remote state
  // follows the source the native element selects.
  function installSourceWrappers() {
    wrapAccessor(MediaProto, 'src', null, (self, args, set) => {
      const before = isMediaElement(self) ? apply(nativeNetworkState, self, []) : 0;
      apply(set, self, args);
      sourceAssigned(self, before);
    });
    wrapAccessor(MediaProto, 'srcObject', (self, get) => {
      const value = apply(get, self, []);
      const record = value ? remoteByDummy.get(value) : null;
      return record ? record.ms : value;
    }, (self, args, set) => {
      const before = isMediaElement(self) ? apply(nativeNetworkState, self, []) : 0;
      if (isRemoteSource(args[0])) {
        const record = standIn(args[0], null);
        record.elements.add(self);
        apply(set, self, [record.dummy]);
      } else {
        apply(set, self, args);
      }
      sourceAssigned(self, before);
    });
    wrapMethod(MediaProto, 'load', (self, args, native) => {
      const before = isMediaElement(self) ? apply(nativeNetworkState, self, []) : 0;
      const result = apply(native, self, args);
      sourceAssigned(self, before);
      return result;
    });
    wrapMethod(ElementProto, 'setAttribute', (self, args, native) => {
      const name = args[0];
      if (typeof name !== 'string' || name.length !== 3 || name.toLowerCase() !== 'src') return apply(native, self, args);
      const tag = apply(localNameOf, self, []);
      if (tag === 'source') {
        const result = apply(native, self, args);
        const record = remoteByUrl.get(apply(nativeSourceSrc, self, []));
        if (record) record.sources.add(self);
        return result;
      }
      if (!isMediaElement(self)) return apply(native, self, args);
      const before = apply(nativeNetworkState, self, []);
      const result = apply(native, self, args);
      sourceAssigned(self, before);
      return result;
    });
    wrapAccessor(SourceProto, 'src', null, (self, args, set) => {
      apply(set, self, args);
      const record = remoteByUrl.get(apply(nativeSourceSrc, self, []));
      if (record) record.sources.add(self);
    });
  }

  // Element members answer from the remote state for a taken-over element and natively otherwise.
  function installElementWrappers() {
    const state = (self) => {
      const entry = activeEntry(self);
      return entry ? entry.state : null;
    };
    const read = (proto, name, value) => wrapAccessor(proto, name, (self, get) => {
      const s = state(self);
      return s ? value(s) : apply(get, self, []);
    }, null);
    read(MediaProto, 'duration', (s) => s.duration);
    read(MediaProto, 'paused', (s) => s.paused);
    read(MediaProto, 'ended', (s) => s.endedPlayback);
    read(MediaProto, 'seeking', (s) => s.seekingAny);
    read(MediaProto, 'readyState', (s) => s.readyState);
    read(MediaProto, 'networkState', (s) => s.networkState);
    read(MediaProto, 'buffered', (s) => s.buffered);
    read(MediaProto, 'seekable', (s) => s.seekable);
    read(MediaProto, 'played', (s) => s.played);
    read(MediaProto, 'error', (s) => s.error);
    read(VideoProto, 'videoWidth', (s) => s.videoWidth);
    read(VideoProto, 'videoHeight', (s) => s.videoHeight);
    read(VideoProto, 'webkitDecodedFrameCount', (s) => Math.max(0, (s.st.totalFrames | 0) - (s.st.droppedFrames | 0)));
    read(VideoProto, 'webkitDroppedFrameCount', (s) => s.st.droppedFrames | 0);

    wrapAccessor(MediaProto, 'currentTime', (self, get) => {
      const s = state(self);
      return s ? s.currentTime : apply(get, self, []);
    }, (self, args, set) => {
      const s = state(self);
      if (s) s.currentTime = args[0];
      else apply(set, self, args);
    });
    // The native element follows these values silently (its events are stopped), so they hold
    // when the element is native again.
    const both = (name, setRemote) => wrapAccessor(MediaProto, name, (self, get) => {
      const s = state(self);
      return s ? s[name] : apply(get, self, []);
    }, (self, args, set) => {
      const s = state(self);
      if (s) setRemote(s, args[0]);
      apply(set, self, args);
    });
    both('playbackRate', (s, v) => s.setPlaybackRate(v));
    both('defaultPlaybackRate', (s, v) => s.setDefaultPlaybackRate(v));
    both('volume', (s, v) => s.setVolume(v));
    both('muted', (s, v) => s.setMuted(v));

    const method = (proto, name, call) => wrapMethod(proto, name, (self, args, native) => {
      const s = state(self);
      return s ? call(s, args) : apply(native, self, args);
    });
    method(MediaProto, 'play', (s) => s.play());
    method(MediaProto, 'pause', (s) => s.pause());
    method(MediaProto, 'fastSeek', (s, args) => {
      s.currentTime = args[0];
    });
    method(VideoProto, 'getVideoPlaybackQuality', (s) => s.getVideoPlaybackQuality());
    method(VideoProto, 'requestVideoFrameCallback', (s, args) => s.requestVideoFrameCallback(args[0]));
    method(VideoProto, 'cancelVideoFrameCallback', (s, args) => s.cancelVideoFrameCallback(args[0]));

    // Key systems stay native: the call goes to the browser as made, and keys on a taken-over
    // element end its session.
    wrapMethod(MediaProto, 'setMediaKeys', (self, args, native) => {
      const result = apply(native, self, args);
      if (args[0] !== null && args[0] !== undefined && isMediaElement(self)) {
        keyed.add(self);
        const entry = activeEntry(self);
        if (entry) protect(entry);
      }
      return result;
    });
  }

  // ---- type support from the capability list ----

  const MSE_TYPES = new Set(['video/mp4', 'audio/mp4', 'video/webm', 'audio/webm']);
  const MANIFEST_TYPES = new Set(['application/vnd.apple.mpegurl', 'application/x-mpegurl', 'audio/mpegurl',
    'audio/x-mpegurl', 'application/dash+xml']);

  function essenceOf(type) {
    const parsed = R.typeSupport.parseMimeType(String(type));
    return parsed ? parsed.essence : '';
  }

  function installTypeSupport() {
    // Types the application could take through Media Source, and manifests, answer from the list;
    // other progressive types stay native.
    wrapMethod(MediaProto, 'canPlayType', (self, args, native) => {
      if (args.length < 1) return apply(native, self, args);
      const essence = essenceOf(args[0]);
      if (!MSE_TYPES.has(essence) && !MANIFEST_TYPES.has(essence)) return apply(native, self, args);
      apply(native, self, args);
      return internal.canPlayType(String(args[0]));
    });
    const Capabilities = W.MediaCapabilities;
    if (Capabilities) {
      wrapMethod(Capabilities.prototype, 'decodingInfo', (self, args, native) => {
        const config = args[0];
        if (!config || typeof config !== 'object' || config.keySystemConfiguration || config.type === 'webrtc') return apply(native, self, args);
        if (config.type === 'file') {
          const types = [config.video, config.audio].filter(Boolean).map((c) => essenceOf(c && c.contentType));
          if (types.some((t) => !MSE_TYPES.has(t))) return apply(native, self, args);
        }
        return R.typeSupport.decodingInfo(config);
      });
    }
    // Dynamic-range and gamut queries answer from the list: the MediaQueryList is the native one
    // for the query as given, and `matches` comes from the query with those features resolved.
    const resolved = new WeakMap();
    const matchMediaNative = wrapMethod(W, 'matchMedia', (self, args, native) => {
      const list = apply(native, self, args);
      const query = args.length ? R.typeSupport.resolveMediaQuery(String(args[0])) : null;
      if (query !== null) resolved.set(list, apply(native, self, [query]));
      return list;
    });
    if (matchMediaNative && W.MediaQueryList) {
      wrapAccessor(W.MediaQueryList.prototype, 'matches', (self, get) => {
        const other = self !== null && typeof self === 'object' ? resolved.get(self) : undefined;
        return apply(get, other || self, []);
      }, null);
    }
  }

  function installVisibility() {
    const DocProto = W.Document.prototype;
    for (const name of ['hidden', 'webkitHidden']) {
      wrapAccessor(DocProto, name, (self, get) => (masked && self === document ? false : apply(get, self, [])), null);
    }
    for (const name of ['visibilityState', 'webkitVisibilityState']) {
      wrapAccessor(DocProto, name, (self, get) => (masked && self === document ? 'visible' : apply(get, self, [])), null);
    }
  }

  // Native media events of taken-over elements, and visibility changes while masked, stop at the
  // window before page listeners see them; elements outside the document stop them themselves.
  function onWindowEvent(event) {
    if (inert || !event.isTrusted) return;
    if (event.type === 'visibilitychange' ? masked : activeEntry(event.target) || swallowed(event)) event.stopImmediatePropagation();
  }

  function installListeners() {
    for (const type of MEDIA_EVENTS.concat(['visibilitychange'])) apply(nativeAdd, W, [type, onWindowEvent, true]);
  }

  // ---- ready mode: the page's own sources, mirrored, diverted on request ----

  const MirrorKit = globalThis.LightPlayerMirror;
  const SBProto = W.SourceBuffer.prototype;
  const MSProto = NativeMediaSource.prototype;
  const msAddSourceBuffer = MSProto.addSourceBuffer;
  const msRemoveSourceBuffer = MSProto.removeSourceBuffer;
  const msEndOfStream = MSProto.endOfStream;
  const msSetLive = MSProto.setLiveSeekableRange;
  const msClearLive = MSProto.clearLiveSeekableRange;
  const msReadyState = getter(MSProto, 'readyState');
  const msDuration = getOwn(MSProto, 'duration');
  const sbAppend = SBProto.appendBuffer;
  const sbRemove = SBProto.remove;
  const sbAbort = SBProto.abort;
  const sbChangeType = SBProto.changeType;
  const sbUpdating = getter(SBProto, 'updating');
  const sbBuffered = getter(SBProto, 'buffered');
  const sbOffset = getOwn(SBProto, 'timestampOffset');
  const sbWindowStart = getOwn(SBProto, 'appendWindowStart');
  const sbWindowEnd = getOwn(SBProto, 'appendWindowEnd');
  const isNativeTypeSupported = NativeMediaSource.isTypeSupported;
  const remoteSource = (name) => getOwn(R.MediaSource.prototype, name);
  const remoteBuffer = (name) => getOwn(R.SourceBuffer.prototype, name);

  // How long an activation waits for the page's own buffer operations to finish.
  const ACTIVATE_WAIT_MS = 3000;
  // How long a return waits for the native element to show the position.
  const RETURN_SEEK_MS = 3000;
  const RETURN_POLL_MS = 30;
  // A native element this far from the remote position seeks there when it is native again.
  const RETURN_SEEK_SECONDS = 0.25;
  const DEFAULT_CONFIG = Object.freeze({ offset: 0, windowStart: 0, windowEnd: Infinity });

  // Native MediaSource -> { ms, buffers, urls, live, core, element, swallow }. `core` is set while
  // the source is diverted to the remote classes; `swallow` counts native events the shim causes.
  const sourceRecords = new WeakMap();
  // Native SourceBuffer -> { sb, source, mirror, core, config, nativeType, waiters, failed, journal }.
  // `journal` lists what the page does to the remote buffer while a return replays to the native one.
  const bufferRecords = new WeakMap();
  // Object URL of a recorded source -> WeakRef of its record; the element last given the URL.
  const urlSources = new Map();
  const urlElements = new Map();
  // Session id -> entry of a diverted element, until it returns.
  const sidEntries = new Map();
  const returning = new Map();
  let activation = null;

  function rangesOf(list) {
    const out = [];
    const length = apply(nativeTimeRanges.length, list, []);
    for (let i = 0; i < length; i++) out.push([apply(nativeTimeRanges.start, list, [i]), apply(nativeTimeRanges.end, list, [i])]);
    return out;
  }

  function copyOf(data) {
    if (ArrayBuffer.isView(data)) return new Uint8Array(data.buffer, data.byteOffset, data.byteLength).slice();
    return new Uint8Array(data).slice();
  }

  function recordSource(ms) {
    const record = { ms, buffers: [], urls: new Set(), live: null, core: null, element: null, swallow: new Map() };
    sourceRecords.set(ms, record);
    for (const type of ['sourceopen', 'sourceended', 'sourceclose']) apply(nativeAdd, ms, [type, onSourceEvent, true]);
  }

  function recordBuffer(record, sb, type) {
    const b = { sb, source: record, mirror: new MirrorKit.Mirror(type), core: null, config: DEFAULT_CONFIG, nativeType: type,
      waiters: [], failed: false, journal: null };
    bufferRecords.set(sb, b);
    record.buffers.push(b);
    for (const event of ['updatestart', 'update', 'updateend', 'error', 'abort']) apply(nativeAdd, sb, [event, onBufferEvent, true]);
    return b;
  }

  function sourceOf(value) {
    return value !== null && typeof value === 'object' ? sourceRecords.get(value) : undefined;
  }

  function bufferOf(value) {
    return value !== null && typeof value === 'object' ? bufferRecords.get(value) : undefined;
  }

  // Playback position of the source's element: the remote one while the source is diverted.
  function positionOf(record) {
    if (record.core && record.core.element) return record.core.element.currentTime;
    return record.element ? apply(nativeTime.get, record.element, []) : 0;
  }

  // Native events of a diverted source, and those the shim's own calls cause, do not reach the page.
  function onSourceEvent(event) {
    if (inert || !event.isTrusted) return;
    const record = sourceRecords.get(event.target);
    if (!record) return;
    if (event.type === 'sourceopen') sourceOpened(record);
    const swallowed = record.swallow.get(event.type) || 0;
    if (swallowed) record.swallow.set(event.type, swallowed - 1);
    if (swallowed || record.core) event.stopImmediatePropagation();
  }

  function onBufferEvent(event) {
    const b = inert ? undefined : bufferRecords.get(event.target);
    if (!b) return;
    if (!event.isTrusted) {
      // The remote buffer finished an operation: the application's ranges are the buffer's now.
      if (event.type === 'updateend' && b.core) b.mirror.settle(b.core.ranges, positionOf(b.source));
      return;
    }
    const stop = !!b.core;
    if (event.type === 'error') {
      if (stop) b.failed = true;
      else b.mirror.fail('error');
    }
    if (event.type === 'updateend') {
      if (b.waiters.length) for (const resolve of b.waiters.splice(0)) resolve();
      if (!stop) {
        b.mirror.settle(rangesOf(apply(sbBuffered, b.sb, [])), positionOf(b.source));
        if (activation && activation.record === b.source) tryActivation();
      }
    }
    if (stop) event.stopImmediatePropagation();
  }

  // The source opened in an element: that element shows it. A diverted element that was given it
  // loads it into its remote state now that the native source can take buffers.
  function sourceOpened(record) {
    const matches = (e) => !!e && isMediaElement(e) && record.urls.has(apply(nativeCurrentSrc, e, []));
    let element = null;
    for (const url of record.urls) {
      const ref = urlElements.get(url);
      const e = ref && ref.deref();
      if (matches(e)) element = e;
    }
    for (const tag of ['video', 'audio']) {
      for (const e of apply(nativeGetElements, document, [tag])) if (!element && matches(e)) element = e;
    }
    record.element = element;
    const entry = element ? activeEntry(element) : null;
    if (!entry || !entry.session || entry.session.closed) return;
    divertSource(record);
    entry.sources.add(record);
    const url = apply(nativeCurrentSrc, element, []);
    entry.candidate = { url, fake: internal.createObjectUrl(record.ms) };
    entry.state.load();
    post({ k: 'element', sid: entry.sid, url });
    refreshSoon(entry);
  }

  function factoryFor(record) {
    return {
      add(type) {
        const sb = apply(msAddSourceBuffer, record.ms, [type]);
        recordBuffer(record, sb, type);
        return sb;
      },
      remove(sb) {
        apply(msRemoveSourceBuffer, record.ms, [sb]);
        record.buffers = record.buffers.filter((b) => b.sb !== sb);
      },
    };
  }

  function divertSource(record) {
    if (!record.core) record.core = internal.wrapMediaSource(record.ms, factoryFor(record));
    return record.core;
  }

  // ---- recording ----

  function recordAppend(b, data) {
    if (b.mirror.broken && !b.journal) return;
    const bytes = copyOf(data);
    b.mirror.push(bytes, b.config);
    if (b.journal) b.journal.push({ bytes });
  }

  function setConfig(b, field, value) {
    if (b.config[field] === value) return;
    b.config = Object.freeze(Object.assign({}, b.config, { [field]: value }));
    if (b.journal) b.journal.push({ config: b.config });
  }

  function installRecorder() {
    const d = getOwn(W, 'MediaSource');
    if (!d || typeof d.value !== 'function') return;
    // Every source gets its listeners before page code can add any.
    const ctor = new Proxy(NativeMediaSource, {
      construct(target, args, newTarget) {
        const ms = Reflect.construct(target, args, newTarget);
        if (!inert) recordSource(ms);
        return ms;
      },
    });
    redefine(W, 'MediaSource', { value: ctor, writable: d.writable, enumerable: d.enumerable, configurable: d.configurable });
    const c = getOwn(MSProto, 'constructor');
    if (c) redefine(MSProto, 'constructor', { value: ctor, writable: c.writable, enumerable: c.enumerable, configurable: c.configurable });
    // A worker's MediaSource is out of reach, so players build theirs in the page.
    if (getOwn(NativeMediaSource, 'canConstructInDedicatedWorker')) wrapAccessor(NativeMediaSource, 'canConstructInDedicatedWorker', () => false, null);

    wrapMethod(W.URL, 'createObjectURL', (self, args, native) => {
      const url = apply(native, self, args);
      const record = args.length ? sourceOf(args[0]) : undefined;
      if (record) {
        record.urls.add(url);
        urlSources.set(url, new WeakRef(record));
        if (urlSources.size > 256) for (const [key, ref] of urlSources) if (!ref.deref()) urlSources.delete(key);
      }
      return url;
    });

    // Members of a diverted source and its buffers run on the remote classes, which take the native
    // objects as their own; otherwise they run natively and the mirror records what they did.
    wrapMethod(MSProto, 'addSourceBuffer', (self, args, native) => {
      const record = sourceOf(self);
      if (record && record.core) {
        const sb = apply(remoteSource('addSourceBuffer').value, self, args);
        const b = bufferOf(sb);
        if (b) b.core = internal.sourceBufferCore(sb);
        return sb;
      }
      const sb = apply(native, self, args);
      if (record) recordBuffer(record, sb, String(args[0]));
      return sb;
    });
    wrapMethod(MSProto, 'removeSourceBuffer', (self, args, native) => {
      const record = sourceOf(self);
      if (record && record.core) return apply(remoteSource('removeSourceBuffer').value, self, args);
      const result = apply(native, self, args);
      if (record) record.buffers = record.buffers.filter((b) => b.sb !== args[0]);
      return result;
    });
    wrapMethod(MSProto, 'endOfStream', (self, args, native) => {
      const record = sourceOf(self);
      return apply(record && record.core ? remoteSource('endOfStream').value : native, self, args);
    });
    wrapMethod(MSProto, 'setLiveSeekableRange', (self, args, native) => {
      const record = sourceOf(self);
      if (record && record.core) return apply(remoteSource('setLiveSeekableRange').value, self, args);
      const result = apply(native, self, args);
      if (record) record.live = [Number(args[0]), Number(args[1])];
      return result;
    });
    wrapMethod(MSProto, 'clearLiveSeekableRange', (self, args, native) => {
      const record = sourceOf(self);
      if (record && record.core) return apply(remoteSource('clearLiveSeekableRange').value, self, args);
      const result = apply(native, self, args);
      if (record) record.live = null;
      return result;
    });
    for (const name of ['readyState', 'duration']) {
      const remote = remoteSource(name);
      wrapAccessor(MSProto, name, (self, get) => {
        const record = sourceOf(self);
        return apply(record && record.core ? remote.get : get, self, []);
      }, remote.set ? (self, args, set) => {
        const record = sourceOf(self);
        apply(record && record.core ? remote.set : set, self, args);
      } : null);
    }

    wrapMethod(SBProto, 'appendBuffer', (self, args, native) => {
      const b = bufferOf(self);
      if (!b) return apply(native, self, args);
      apply(b.core ? remoteBuffer('appendBuffer').value : native, self, args);
      recordAppend(b, args[0]);
    });
    wrapMethod(SBProto, 'remove', (self, args, native) => {
      const b = bufferOf(self);
      if (!b || !b.core) return apply(native, self, args);
      apply(remoteBuffer('remove').value, self, args);
      if (b.journal) b.journal.push({ remove: [Number(args[0]), Number(args[1])] });
    });
    wrapMethod(SBProto, 'abort', (self, args, native) => {
      const b = bufferOf(self);
      if (!b) return apply(native, self, args);
      apply(b.core ? remoteBuffer('abort').value : native, self, args);
      b.mirror.reset();
      setConfig(b, 'windowStart', 0);
      setConfig(b, 'windowEnd', Infinity);
      if (b.journal) b.journal.push({ abort: true });
    });
    wrapMethod(SBProto, 'changeType', (self, args, native) => {
      const b = bufferOf(self);
      if (!b) return apply(native, self, args);
      apply(b.core ? remoteBuffer('changeType').value : native, self, args);
      const type = String(args[0]);
      b.mirror.setType(type);
      if (!b.core) b.nativeType = type;
      if (b.journal) b.journal.push({ type });
    });
    for (const name of ['updating', 'buffered']) {
      const remote = remoteBuffer(name);
      wrapAccessor(SBProto, name, (self, get) => {
        const b = bufferOf(self);
        return apply(b && b.core ? remote.get : get, self, []);
      }, null);
    }
    for (const [name, field, native] of [['timestampOffset', 'offset', sbOffset], ['appendWindowStart', 'windowStart', sbWindowStart],
      ['appendWindowEnd', 'windowEnd', sbWindowEnd]]) {
      const remote = remoteBuffer(name);
      wrapAccessor(SBProto, name, (self, get) => {
        const b = bufferOf(self);
        return apply(b && b.core ? remote.get : get, self, []);
      }, (self, args, set) => {
        const b = bufferOf(self);
        apply(b && b.core ? remote.set : set, self, args);
        if (b) setConfig(b, field, apply(b.core ? remote.get : native.get, self, []));
      });
    }
    const remoteMode = remoteBuffer('mode');
    wrapAccessor(SBProto, 'mode', (self, get) => {
      const b = bufferOf(self);
      return apply(b && b.core ? remoteMode.get : get, self, []);
    }, (self, args, set) => {
      const b = bufferOf(self);
      apply(b && b.core ? remoteMode.set : set, self, args);
      // The application has no sequence mode.
      if (b && !b.core && String(args[0]) === 'sequence') b.mirror.fail('sequence');
    });
  }

  // ---- elements of a ready frame ----

  // The source the element's resource selection takes: its src attribute, or the first <source>
  // child with a src attribute.
  function selectedSource(element) {
    let url = null;
    if (apply(nativeHasAttribute, element, ['src'])) {
      url = apply(nativeSrcGet, element, []);
    } else {
      for (let child = apply(firstChildOf, element, []); child && url === null; child = apply(nextSiblingOf, child, [])) {
        if (apply(localNameOf, child, []) === 'source' && apply(nativeHasAttribute, child, ['src'])) url = apply(nativeSourceSrc, child, []);
      }
    }
    const ref = url !== null ? urlSources.get(url) : undefined;
    const record = ref ? ref.deref() : null;
    if (record) {
      urlElements.set(url, new WeakRef(element));
      if (urlElements.size > 256) for (const key of urlElements.keys()) if (!urlSources.has(key)) urlElements.delete(key);
    }
    return record || null;
  }

  // Runs after the native element started a load. While the application plays the element, it
  // follows a source of the page once that opens (see sourceOpened), and any other source leaves the
  // element to the browser. After the application stopped, a new load ends the diversion.
  function readyAssigned(element) {
    if (!isMediaElement(element)) return;
    const record = selectedSource(element);
    const entry = entries.get(element);
    if (!entry || !sidEntries.has(entry.sid) || returning.has(entry)) return;
    if (!entry.session || entry.session.closed) {
      if (entry.active) {
        release(entry);
        endReturned(entry);
      }
    } else if (record) {
      if (!entry.active) {
        entry.active = true;
        installStopper(element);
      }
    } else if (entry.active) {
      deactivate(entry);
    }
  }

  function installReadySourceWrappers() {
    for (const name of ['src', 'srcObject']) {
      wrapAccessor(MediaProto, name, null, (self, args, set) => {
        apply(set, self, args);
        readyAssigned(self);
      });
    }
    wrapMethod(MediaProto, 'load', (self, args, native) => {
      const result = apply(native, self, args);
      readyAssigned(self);
      return result;
    });
    wrapMethod(ElementProto, 'setAttribute', (self, args, native) => {
      const name = args[0];
      const result = apply(native, self, args);
      if (typeof name === 'string' && name.length === 3 && name.toLowerCase() === 'src') readyAssigned(self);
      return result;
    });
  }

  // ---- switching to the application ----

  function sourceForUrl(url) {
    const ref = urlSources.get(url);
    const record = ref ? ref.deref() : null;
    const element = record ? record.element : null;
    if (!element || apply(nativeCurrentSrc, element, []) !== url) return null;
    return { record, element };
  }

  // Why the element's source cannot switch now, or null. `types` also asks the application's
  // capability list about every type the buffers held.
  function switchProblem(record, element, types) {
    const entry = entries.get(element);
    if (entry && (entry.active || returning.has(entry))) return 'active';
    if (keyed.has(element) || apply(nativeMediaKeys, element, [])) return 'protected';
    if (apply(msReadyState, record.ms, []) === 'closed' || !record.buffers.length) return 'unavailable';
    for (const b of record.buffers) {
      if (b.mirror.broken) return b.mirror.broken;
      if (!b.mirror.init) return 'unavailable';
      if (types) {
        for (const type of new Set([b.mirror.type].concat(b.mirror.units.map((u) => u.type)))) {
          if (!internal.isTypeSupported(type)) return 'unsupported';
        }
      }
    }
    return null;
  }

  function onQuery(m) {
    const found = typeof m.url === 'string' ? sourceForUrl(m.url) : null;
    post({ k: 'answer', id: m.id, reason: found ? switchProblem(found.record, found.element, false) : 'unavailable' });
  }

  function onActivate(m) {
    const refuse = (reason) => post({ k: 'refused', id: m.id, reason });
    if (m.capabilities && typeof m.capabilities === 'object') setCapabilities(m.capabilities);
    if (activation) {
      refuse('busy');
      return;
    }
    const found = typeof m.url === 'string' ? sourceForUrl(m.url) : null;
    const reason = found ? switchProblem(found.record, found.element, true) : 'unavailable';
    if (reason) {
      refuse(reason);
      return;
    }
    const id = m.id;
    activation = { id, element: found.element, record: found.record, timer: 0 };
    activation.timer = setTimeout(() => {
      if (activation && activation.id === id) {
        activation = null;
        refuse('busy');
      }
    }, ACTIVATE_WAIT_MS);
    tryActivation();
  }

  // The diversion happens at a moment no native buffer operation runs: now, or in the shim's
  // listener of the `updateend` that ends the last one, before the page's listeners run.
  function tryActivation() {
    const a = activation;
    if (!a || a.record.buffers.some((b) => apply(sbUpdating, b.sb, []))) return;
    activation = null;
    clearTimeout(a.timer);
    const reason = switchProblem(a.record, a.element, true);
    if (reason) post({ k: 'refused', id: a.id, reason });
    else divert(a);
  }

  function sameConfig(a, b) {
    return a.offset === b.offset && a.windowStart === b.windowStart && a.windowEnd === b.windowEnd;
  }

  // Steps that give a sink whose type is `type` the media of a mirror's replay: a changeType, an
  // initialization segment or the timestamp offset and append window where they change, then each
  // unit's bytes.
  function replaySteps(replay, type) {
    const steps = [];
    let first = null;
    let init = null;
    let config = DEFAULT_CONFIG;
    const add = (item, views) => {
      if (first === null) first = item.type;
      if (item.type !== type) {
        if (type !== null) steps.push({ type: item.type });
        type = item.type;
        init = null;
      }
      if (item.init !== init) {
        steps.push({ bytes: item.init.bytes });
        init = item.init;
      }
      if (!views.length) return;
      if (!sameConfig(item.config, config)) {
        steps.push({ config: item.config });
        config = item.config;
      }
      steps.push({ views });
    };
    for (const unit of replay.units) add(unit, unit.bytes);
    // The current initialization segment goes out even when no media follows it yet.
    const tail = replay.tail;
    if (tail.init && (tail.bytes.length || tail.init.type === tail.type)) add(tail, tail.bytes);
    return { steps, first, type, config };
  }

  function configureMessage(config) {
    return { type: 'configure', timestampOffset: config.offset, appendWindowStart: config.windowStart,
      appendWindowEnd: config.windowEnd === Infinity ? null : config.windowEnd };
  }

  // Replay operations for a remote buffer, ending with the buffer's type and settings as the page
  // left them.
  function remoteReplay(b, time) {
    const plan = replaySteps(b.mirror.replayFrom(time), null);
    const ops = plan.steps.map((step) => {
      if (step.type) return { message: { type: 'changeType', mimeType: step.type } };
      if (step.config) return { message: configureMessage(step.config) };
      if (step.bytes) return { bytes: () => step.bytes.slice().buffer };
      return { bytes: () => MirrorKit.join(step.views).buffer };
    });
    if (plan.type !== null && plan.type !== b.mirror.type) ops.push({ message: { type: 'changeType', mimeType: b.mirror.type } });
    if (!sameConfig(plan.config, b.config)) ops.push({ message: configureMessage(b.config) });
    return { declared: plan.first || b.mirror.type, ops };
  }

  function divert(a) {
    const { element, record } = a;
    const entry = entryOf(element);
    const url = apply(nativeCurrentSrc, element, []);
    const video = apply(localNameOf, element, []) === 'video';
    const levels = Object.fromEntries(nativeLevels.map(([name, get]) => [name, apply(get, element, [])]));
    const fields = {
      time: apply(nativeTime.get, element, []),
      paused: apply(nativePaused, element, []),
      ended: apply(nativeEnded, element, []),
      seeking: apply(nativeSeeking, element, []),
      readyState: apply(nativeReadyState, element, []),
      playbackRate: levels.playbackRate,
      defaultPlaybackRate: levels.defaultPlaybackRate,
      volume: levels.volume,
      muted: levels.muted,
      videoWidth: video ? apply(nativeVideoWidth, element, []) : 0,
      videoHeight: video ? apply(nativeVideoHeight, element, []) : 0,
    };
    // A session left open by an element that moved to another source ends; this is a new one.
    if (entry.session && !entry.session.closed) {
      sidEntries.delete(entry.sid);
      entry.session.close('stopped');
    }
    startSession(entry);
    sidEntries.set(entry.sid, entry);
    entry.sources = new Set([record]);
    entry.candidate = null;
    const core = divertSource(record);
    entry.active = true;
    installStopper(element);
    core.adopt(entry.state, { readyState: apply(msReadyState, record.ms, []), duration: apply(msDuration.get, record.ms, []), liveSeekable: record.live });
    entry.state.adopt(core, url, fields);
    for (const b of record.buffers) {
      const replay = remoteReplay(b, fields.time);
      b.core = core.adoptBuffer(b.sb, {
        declaredType: replay.declared,
        mimeType: b.mirror.type,
        timestampOffset: b.config.offset,
        appendWindowStart: b.config.windowStart,
        appendWindowEnd: b.config.windowEnd,
        held: rangesOf(apply(sbBuffered, b.sb, [])),
        ops: replay.ops,
      });
    }
    core.adopted();
    if (!fields.paused) apply(nativePause, element, []);
    post({ k: 'element', sid: entry.sid, url });
    post({ k: 'activated', id: a.id, sid: entry.sid });
    refreshSoon(entry);
  }

  // ---- returning to the browser ----

  function nativeDone(b) {
    return new Promise((resolve, reject) => {
      b.waiters.push(() => {
        if (b.failed) {
          b.failed = false;
          reject(new Error('The native buffer did not take the media.'));
        } else {
          resolve();
        }
      });
    });
  }

  function delay(ms) {
    return new Promise((resolve) => setTimeout(resolve, ms));
  }

  function setNativeConfig(b, config) {
    const sb = b.sb;
    if (apply(sbOffset.get, sb, []) !== config.offset) {
      // An ended source opens again.
      const record = b.source;
      if (apply(msReadyState, record.ms, []) === 'ended') record.swallow.set('sourceopen', (record.swallow.get('sourceopen') || 0) + 1);
      apply(sbOffset.set, sb, [config.offset]);
    }
    const start = apply(sbWindowStart.get, sb, []);
    const end = apply(sbWindowEnd.get, sb, []);
    if (start === config.windowStart && end === config.windowEnd) return;
    if (config.windowStart >= end) {
      apply(sbWindowEnd.set, sb, [config.windowEnd]);
      apply(sbWindowStart.set, sb, [config.windowStart]);
    } else {
      apply(sbWindowStart.set, sb, [config.windowStart]);
      apply(sbWindowEnd.set, sb, [config.windowEnd]);
    }
  }

  async function nativeAppend(b, bytes) {
    apply(sbAppend, b.sb, [bytes]);
    await nativeDone(b);
  }

  // One step of a replay or of the journal on the native buffer.
  async function applyNative(b, step) {
    if (step.type) {
      apply(sbChangeType, b.sb, [step.type]);
      b.nativeType = step.type;
    } else if (step.config) {
      setNativeConfig(b, step.config);
    } else if (step.remove) {
      apply(sbRemove, b.sb, step.remove);
      await nativeDone(b);
    } else if (step.abort) {
      if (apply(msReadyState, b.source.ms, []) === 'open') apply(sbAbort, b.sb, []);
    } else {
      await nativeAppend(b, step.bytes || MirrorKit.join(step.views));
    }
  }

  async function emptyNative(b) {
    const record = b.source;
    if (apply(msReadyState, record.ms, []) === 'open') apply(sbAbort, b.sb, []);
    if (apply(nativeTimeRanges.length, apply(sbBuffered, b.sb, []), []) > 0) {
      if (apply(msReadyState, record.ms, []) === 'ended') record.swallow.set('sourceopen', (record.swallow.get('sourceopen') || 0) + 1);
      apply(sbRemove, b.sb, [0, Infinity]);
      await nativeDone(b);
    }
  }

  // Steps that give the emptied native buffer the mirrored media from the sync point before `time`
  // and leave it with the page's current type.
  function nativePlan(b, time) {
    const plan = replaySteps(b.mirror.replayFrom(time), b.nativeType);
    if (plan.type !== b.mirror.type) plan.steps.push({ type: b.mirror.type });
    return plan.steps;
  }

  async function fillNative(b, steps) {
    // The replay's settings start from the defaults; abort reset only the append window.
    setNativeConfig(b, DEFAULT_CONFIG);
    for (const step of steps) await applyNative(b, step);
  }

  // What the page did to the remote buffers since the replay began, until nothing is left to do.
  async function catchUp(record) {
    for (;;) {
      const b = record.buffers.find((x) => x.journal && x.journal.length);
      if (!b) return;
      await applyNative(b, b.journal.shift());
    }
  }

  async function settleNativeElement(element, time) {
    if (Math.abs(apply(nativeTime.get, element, []) - time) > 0.01) apply(nativeTime.set, element, [time]);
    const until = performance.now() + RETURN_SEEK_MS;
    while (performance.now() < until && (apply(nativeSeeking, element, []) || apply(nativeReadyState, element, []) < 2)) {
      await delay(RETURN_POLL_MS);
    }
  }

  // Gives the native buffers what the page appended while the application played it, then ends
  // the diversion with the native element where the remote one was. Rejects without changing what
  // the page sees when the native buffers do not take the media; the page then reloads.
  async function returnToNative(entry) {
    const state = entry.state;
    const core = entry.active && state ? state.mediaSource : null;
    const record = core ? sourceRecords.get(core.surface) : undefined;
    if (!record) {
      release(entry);
      endReturned(entry);
      return;
    }
    for (const b of record.buffers) {
      if (b.mirror.broken) throw new Error('The page video cannot continue in the browser: ' + b.mirror.broken);
      for (const type of new Set([b.mirror.type].concat(b.mirror.units.map((u) => u.type)))) {
        if (!apply(isNativeTypeSupported, NativeMediaSource, [type])) throw new Error('The browser does not play ' + type);
      }
    }
    returning.set(entry, record);
    // What the page does from here on is in the journals, and the replays end where they begin.
    const time = state.currentTime;
    const plans = new Map();
    for (const b of record.buffers) {
      b.journal = [];
      plans.set(b, nativePlan(b, time));
    }
    try {
      await Promise.all(record.buffers.map(emptyNative));
      if (!Number.isNaN(core.duration) && apply(msReadyState, record.ms, []) === 'open' && apply(msDuration.get, record.ms, []) !== core.duration) {
        apply(msDuration.set, record.ms, [core.duration]);
      }
      await Promise.all(record.buffers.map((b) => fillNative(b, plans.get(b))));
      await settleNativeElement(entry.element, state.currentTime);
      await catchUp(record);
      if (state.mediaSource !== core) throw new Error('The page changed the video while it returned to the browser.');
      flipToNative(entry, record);
    } finally {
      returning.delete(entry);
      for (const b of record.buffers) b.journal = null;
    }
  }

  function flipToNative(entry, record) {
    const state = entry.state;
    const core = record.core;
    const element = entry.element;
    for (const b of record.buffers) {
      setNativeConfig(b, b.config);
      // An operation the page started on the remote buffer is done natively already.
      const c = b.core;
      if (c && c.updating) {
        c.pending = null;
        c.updating = false;
        internal.queueFire(c.surface, 'update');
        internal.queueFire(c.surface, 'updateend');
      }
    }
    if (core.readyState === 'ended' && apply(msReadyState, record.ms, []) === 'open') {
      record.swallow.set('sourceended', (record.swallow.get('sourceended') || 0) + 1);
      apply(msEndOfStream, record.ms, []);
    }
    if (core.liveSeekable && msSetLive) apply(msSetLive, record.ms, core.liveSeekable);
    else if (record.live && msClearLive) apply(msClearLive, record.ms, []);
    record.live = core.liveSeekable;
    release(entry);
    const time = state.currentTime;
    const playing = !state.paused;
    const seek = Math.abs(apply(nativeTime.get, element, []) - time) > RETURN_SEEK_SECONDS;
    const play = playing && apply(nativePaused, element, []);
    swallow(entry, (seek ? ['seeking', 'seeked'] : []).concat(play ? ['play'] : []));
    if (seek) apply(nativeTime.set, element, [time]);
    if (play) {
      apply(nativePlay, element, []).catch((error) => console.warn('Light Media Center: the page video did not resume', error));
    }
    if (playing) state.resolvePlayPromises();
    endReturned(entry);
  }

  // The element and its sources are native again.
  function release(entry) {
    for (const r of entry.sources) {
      r.core = null;
      for (const b of r.buffers) b.core = null;
    }
    entry.sources.clear();
    entry.active = false;
  }

  function endReturned(entry) {
    entry.active = false;
    sidEntries.delete(entry.sid);
    post({ k: 'returned', sid: entry.sid });
    if (entry.session && !entry.session.closed) entry.session.close('stopped');
    refreshSoon(entry);
  }

  function onReturn(m) {
    const entry = typeof m.sid === 'number' ? sidEntries.get(m.sid) : undefined;
    if (!entry || returning.has(entry)) return;
    returnToNative(entry).catch((error) => {
      console.error('Light Media Center: the video could not return to the browser without a reload', error);
      post({ k: 'returnFailed', sid: m.sid });
    });
  }

  // ---- messages from the content script ----

  function setCapabilities(value) {
    capabilities = value;
    R.setCapabilities(capabilities);
    for (const { link } of sessions.values()) link.capabilities = capabilities;
  }

  function onPortMessage(event) {
    const m = event.data;
    if (!m || typeof m !== 'object') return;
    const s = typeof m.sid === 'number' ? sessions.get(m.sid) : null;
    switch (m.k) {
      case 'config':
        if (m.capabilities && typeof m.capabilities === 'object') setCapabilities(m.capabilities);
        break;
      case 'activate':
        if (ready) onActivate(m);
        break;
      case 'query':
        if (ready) onQuery(m);
        break;
      case 'return':
        if (ready) onReturn(m);
        break;
      case 'msg':
        if (s && typeof s.link.onmessage === 'function') s.link.onmessage(m.message);
        break;
      case 'closed': {
        // Another session took the link, or the application stopped: the element pauses. Any
        // other end is a failure of the link.
        const reason = String(m.reason || 'disconnected');
        if (!s) break;
        if (reason === 'stopped' || reason === 'replaced' || reason === 'sourceChanged') {
          if (typeof s.link.onmessage === 'function') s.link.onmessage({ type: 'close', reason: reason === 'stopped' ? 'stopped' : 'replaced' });
        } else if (typeof s.link.onclose === 'function') {
          s.link.onclose(reason);
        }
        break;
      }
      case 'standDown':
        standDown();
        break;
    }
  }

  // The tab turned out not to be armed and nothing was taken over: the native members return.
  function standDown() {
    if (inert) return;
    for (const { entry } of sessions.values()) if (entry.active) return;
    inert = true;
    for (const [target, key, d] of replaced.reverse()) {
      if (d) define(target, key, d);
      else delete target[key];
    }
    for (const type of MEDIA_EVENTS.concat(['visibilitychange'])) apply(nativeRemove, W, [type, onWindowEvent, true]);
    masked = false;
  }

  if (ready) {
    installRecorder();
    installReadySourceWrappers();
  } else {
    installGlobals();
    installObjectUrls();
    installSourceWrappers();
  }
  installElementWrappers();
  if (!ready) installTypeSupport();
  installVisibility();
  installListeners();
  port.onmessage = onPortMessage;
  apply(windowPost, W, [{ lightplayerTakeover: 'hello', v: 1, mode: armed.mode }, '/', [channel.port2]]);
})();
