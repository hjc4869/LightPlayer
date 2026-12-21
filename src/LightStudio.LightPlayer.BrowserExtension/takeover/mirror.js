// Mirror of one SourceBuffer for the takeover shim: the bytes the page appended that the buffer
// still holds, split at the box or element boundaries of the byte stream, whatever the sizes of the
// appends, into initialization segments and media units (an MP4 `moof` with the `mdat` boxes of its
// samples, a WebM `Cluster`). Each unit has its time range and whether it starts with a sync sample,
// so another sink can be given the same media from the sync point before a position.
'use strict';
(function () {
  if (globalThis.LightPlayerMirror) return;

  // A unit stays while a buffered range reaches within this many seconds of it.
  const RANGE_SLACK = 0.25;
  // Bytes one buffer keeps at most; past it, units behind the position go first.
  const MAX_BYTES = 256 * 1024 * 1024;
  const BEHIND_SECONDS = 5;
  const SYNC_SLACK = 0.01;

  const EBML = 0x1a45dfa3;
  const SEGMENT = 0x18538067;
  const CLUSTER = 0x1f43b675;
  const INFO = 0x1549a966;
  const TIMECODE_SCALE = 0x2ad7b1;
  const TRACKS = 0x1654ae6b;
  const TRACK_ENTRY = 0xae;
  const TRACK_NUMBER = 0xd7;
  const TRACK_TYPE = 0x83;
  const DEFAULT_DURATION = 0x23e383;
  const TIMECODE = 0xe7;
  const SIMPLE_BLOCK = 0xa3;
  const BLOCK_GROUP = 0xa0;
  const BLOCK = 0xa1;
  const BLOCK_DURATION = 0x9b;
  const REFERENCE_BLOCK = 0xfb;
  // Elements that end a Cluster of unknown size.
  const TOP_LEVEL = new Set([EBML, SEGMENT, CLUSTER, INFO, TRACKS, 0x1c53bb6b, 0x114d9b74, 0x1254c367, 0x1043a770, 0x1941a469]);
  const BAD = { bad: true };

  // ---- bytes ----

  // Chunks of the byte stream not yet parsed, read without joining them.
  class ByteQueue {
    constructor() {
      this.chunks = [];
      this.offset = 0;
      this.length = 0;
    }

    push(bytes) {
      if (!bytes.length) return;
      this.chunks.push(bytes);
      this.length += bytes.length;
    }

    at(i) {
      let o = this.offset + i;
      for (const c of this.chunks) {
        if (o < c.length) return c[o];
        o -= c.length;
      }
      return -1;
    }

    copy(i, n) {
      const out = new Uint8Array(n);
      let o = this.offset + i;
      let written = 0;
      for (const c of this.chunks) {
        if (written >= n) break;
        if (o >= c.length) {
          o -= c.length;
          continue;
        }
        const part = c.subarray(o, Math.min(c.length, o + n - written));
        out.set(part, written);
        written += part.length;
        o = 0;
      }
      return out;
    }

    // Removes `n` bytes from the front and returns them as views of the queued chunks.
    take(n) {
      const out = [];
      this.length -= n;
      while (n > 0) {
        const c = this.chunks[0];
        const available = c.length - this.offset;
        if (available <= n) {
          out.push(this.offset ? c.subarray(this.offset) : c);
          this.chunks.shift();
          this.offset = 0;
          n -= available;
        } else {
          out.push(c.subarray(this.offset, this.offset + n));
          this.offset += n;
          n = 0;
        }
      }
      return out;
    }

    views() {
      return this.chunks.map((c, i) => (i === 0 && this.offset ? c.subarray(this.offset) : c));
    }

    clear() {
      this.chunks = [];
      this.offset = 0;
      this.length = 0;
    }
  }

  function join(views) {
    let size = 0;
    for (const v of views) size += v.length;
    const out = new Uint8Array(size);
    let at = 0;
    for (const v of views) {
      out.set(v, at);
      at += v.length;
    }
    return out;
  }

  function sameBytes(a, b) {
    if (a.length !== b.length) return false;
    for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return false;
    return true;
  }

  const flat = (b) => ({ length: b.length, at: (i) => (i < b.length ? b[i] : -1) });
  const u32 = (b, o) => b[o] * 0x1000000 + ((b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]);
  const u64 = (b, o) => u32(b, o) * 4294967296 + u32(b, o + 4);
  const fourcc = (b, o) => String.fromCharCode(b[o], b[o + 1], b[o + 2], b[o + 3]);

  function uint(b, o, n) {
    let v = 0;
    for (let i = 0; i < n; i++) v = v * 256 + b[o + i];
    return v;
  }

  // ---- MP4 ----

  // Child boxes of b[start, end) as [type, payload start, end].
  function boxes(b, start, end) {
    const out = [];
    let o = start;
    while (o + 8 <= end) {
      let size = u32(b, o);
      let header = 8;
      if (size === 1) {
        if (o + 16 > end) break;
        size = u64(b, o + 8);
        header = 16;
      } else if (size === 0) {
        size = end - o;
      }
      if (size < header || o + size > end) break;
      out.push([fourcc(b, o + 4), o + header, o + size]);
      o += size;
    }
    return out;
  }

  // Track timescales, kinds, edit shifts and fragment defaults of a `moov`.
  function parseMoov(b) {
    const tracks = new Map();
    const track = (id) => {
      if (!tracks.has(id)) tracks.set(id, { timescale: 0, video: false, shift: 0, duration: 0, size: null, flags: 0 });
      return tracks.get(id);
    };
    const [moov] = boxes(b, 0, b.length);
    for (const [type, start, end] of boxes(b, moov[1], moov[2])) {
      if (type === 'trak') {
        let id = 0;
        let timescale = 0;
        let handler = '';
        let shift = 0;
        for (const [t2, s2, e2] of boxes(b, start, end)) {
          if (t2 === 'tkhd') {
            id = b[s2] === 1 ? u32(b, s2 + 20) : u32(b, s2 + 12);
          } else if (t2 === 'mdia') {
            for (const [t3, s3] of boxes(b, s2, e2)) {
              if (t3 === 'mdhd') timescale = b[s3] === 1 ? u32(b, s3 + 20) : u32(b, s3 + 12);
              else if (t3 === 'hdlr') handler = fourcc(b, s3 + 8);
            }
          } else if (t2 === 'edts') {
            // Browsers present a track earlier by the media time of its first edit, unless it is empty.
            for (const [t3, s3, e3] of boxes(b, s2, e2)) {
              const wide = b[s3] === 1;
              if (t3 !== 'elst' || e3 - s3 < (wide ? 28 : 20) || !u32(b, s3 + 4)) continue;
              const at = s3 + (wide ? 16 : 12);
              if (b[at] < 0x80) shift = wide ? u64(b, at) : u32(b, at);
            }
          }
        }
        if (id) Object.assign(track(id), { timescale, video: handler === 'vide', shift });
      } else if (type === 'mvex') {
        for (const [t2, s2] of boxes(b, start, end)) {
          if (t2 !== 'trex') continue;
          Object.assign(track(u32(b, s2 + 4)), { duration: u32(b, s2 + 12), size: u32(b, s2 + 16), flags: u32(b, s2 + 20) });
        }
      }
    }
    return { tracks, video: [...tracks.values()].some((t) => t.video) };
  }

  // Presentation time range in seconds of a `moof`, whether its video starts with a sync sample, and
  // when that sample is presented.
  function parseMoof(b, info) {
    let start = Infinity;
    let end = -Infinity;
    let key = true;
    let sync = null;
    const [moof] = boxes(b, 0, b.length);
    for (const [type, ps, pe] of boxes(b, moof[1], moof[2])) {
      if (type !== 'traf') continue;
      let id = 0;
      let base = null;
      let defaultDuration = null;
      let defaultFlags = null;
      const runs = [];
      for (const [t, s, e] of boxes(b, ps, pe)) {
        if (t === 'tfhd') {
          const flags = u32(b, s) & 0xffffff;
          id = u32(b, s + 4);
          let o = s + 8;
          if (flags & 0x1) o += 8;
          if (flags & 0x2) o += 4;
          if (flags & 0x8) {
            defaultDuration = u32(b, o);
            o += 4;
          }
          if (flags & 0x10) o += 4;
          if (flags & 0x20) defaultFlags = u32(b, o);
        } else if (t === 'tfdt') {
          base = b[s] === 1 ? u64(b, s + 4) : u32(b, s + 4);
        } else if (t === 'trun') {
          runs.push([s, e]);
        }
      }
      const track = info.tracks.get(id);
      if (!track || !track.timescale || base === null) continue;
      const sampleDuration = defaultDuration !== null ? defaultDuration : track.duration;
      const sampleFlags = defaultFlags !== null ? defaultFlags : track.flags;
      // In the track's timescale: the next sample's decode time, and the samples' presentation range.
      let dts = base;
      let earliest = Infinity;
      let latest = -Infinity;
      let firstTime = null;
      let firstFlags = null;
      const present = (time, duration) => {
        if (firstTime === null) firstTime = time;
        earliest = Math.min(earliest, time);
        latest = Math.max(latest, time + duration);
      };
      for (const [s, e] of runs) {
        const signed = b[s] === 1;
        const flags = u32(b, s) & 0xffffff;
        const count = u32(b, s + 4);
        let o = s + 8;
        if (flags & 0x1) o += 4;
        let first = null;
        if (flags & 0x4) {
          first = u32(b, o);
          o += 4;
        }
        const step = (flags & 0x100 ? 4 : 0) + (flags & 0x200 ? 4 : 0) + (flags & 0x400 ? 4 : 0) + (flags & 0x800 ? 4 : 0);
        if (!step) {
          if (count) present(dts - track.shift, count * sampleDuration);
          dts += count * sampleDuration;
          if (firstFlags === null && count) firstFlags = first !== null ? first : sampleFlags;
          continue;
        }
        for (let i = 0; i < count && o + step <= e; i++, o += step) {
          let p = o;
          let duration = sampleDuration;
          if (flags & 0x100) {
            duration = u32(b, p);
            p += 4;
          }
          if (flags & 0x200) p += 4;
          let sample = sampleFlags;
          if (flags & 0x400) {
            sample = u32(b, p);
            p += 4;
          }
          let offset = 0;
          if (flags & 0x800) {
            offset = u32(b, p);
            if (signed && offset >= 0x80000000) offset -= 0x100000000;
          }
          if (i === 0 && first !== null) sample = first;
          if (firstFlags === null) firstFlags = sample;
          present(dts + offset - track.shift, duration);
          dts += duration;
        }
      }
      if (firstTime === null) present(base - track.shift, 0);
      start = Math.min(start, earliest / track.timescale);
      end = Math.max(end, latest / track.timescale);
      if (track.video && sync === null) sync = firstTime / track.timescale;
      // sample_is_non_sync_sample
      if (track.video && firstFlags !== null && (firstFlags & 0x10000)) key = false;
    }
    return start === Infinity ? null : { start, end, key, sync: sync === null ? start : sync };
  }

  // Offset from the start of a `moof` to the end of the last sample its track runs describe, or 0
  // when that cannot be told, in which case the first `mdat` completes the fragment.
  function dataEndOf(b, info) {
    let dataEnd = 0;
    let previousEnd = 0;
    let first = true;
    const [moof] = boxes(b, 0, b.length);
    for (const [type, ps, pe] of boxes(b, moof[1], moof[2])) {
      if (type !== 'traf') continue;
      let base = first ? 0 : previousEnd;
      first = false;
      let defaultSize = null;
      let runEnd = -1;
      for (const [t, s, e] of boxes(b, ps, pe)) {
        if (t === 'tfhd') {
          if (e - s < 8) return 0;
          const flags = u32(b, s) & 0xffffff;
          // An absolute base data offset points into the original file, not into what was appended.
          if (flags & 0x1) return 0;
          if (flags & 0x20000) base = 0;
          const o = s + 8 + (flags & 0x2 ? 4 : 0) + (flags & 0x8 ? 4 : 0);
          const track = info.tracks.get(u32(b, s + 4));
          if (flags & 0x10) {
            if (o + 4 > e) return 0;
            defaultSize = u32(b, o);
          } else {
            defaultSize = track ? track.size : null;
          }
        } else if (t === 'trun') {
          if (e - s < 8) return 0;
          const flags = u32(b, s) & 0xffffff;
          const count = u32(b, s + 4);
          let o = s + 8;
          let start = runEnd >= 0 ? runEnd : base;
          if (flags & 0x1) {
            if (o + 4 > e) return 0;
            start = base + (u32(b, o) | 0);
            o += 4;
          }
          if (flags & 0x4) o += 4;
          const step = (flags & 0x100 ? 4 : 0) + (flags & 0x200 ? 4 : 0) + (flags & 0x400 ? 4 : 0) + (flags & 0x800 ? 4 : 0);
          let total = 0;
          if (flags & 0x200) {
            if (o + count * step > e) return 0;
            const at = flags & 0x100 ? 4 : 0;
            for (let i = 0; i < count; i++, o += step) total += u32(b, o + at);
          } else if (defaultSize !== null) {
            total = count * defaultSize;
          } else {
            return 0;
          }
          runEnd = start + total;
          dataEnd = Math.max(dataEnd, runEnd);
        }
      }
      if (runEnd >= 0) previousEnd = runEnd;
    }
    return dataEnd;
  }

  // ---- WebM ----

  // The EBML element header at `i`: { id, size (null when unknown), length }, null when more bytes
  // are needed, or BAD.
  function ebmlHeader(q, i) {
    const first = q.at(i);
    if (first < 0) return null;
    let idLength = 1;
    while (idLength <= 4 && !(first & (0x80 >> (idLength - 1)))) idLength++;
    if (idLength > 4) return BAD;
    if (q.length < i + idLength + 1) return null;
    let id = first;
    for (let k = 1; k < idLength; k++) id = id * 256 + q.at(i + k);
    const s0 = q.at(i + idLength);
    let sizeLength = 1;
    while (sizeLength <= 8 && !(s0 & (0x80 >> (sizeLength - 1)))) sizeLength++;
    if (sizeLength > 8) return BAD;
    if (q.length < i + idLength + sizeLength) return null;
    const mask = 0xff >> sizeLength;
    let size = s0 & mask;
    let unknown = size === mask;
    for (let k = 1; k < sizeLength; k++) {
      const v = q.at(i + idLength + k);
      size = size * 256 + v;
      if (v !== 0xff) unknown = false;
    }
    return { id, size: unknown ? null : size, length: idLength + sizeLength };
  }

  // Children of a complete master element held in `b` from `start` to `end`.
  function children(b, start, end) {
    const out = [];
    const view = flat(b.subarray(0, end));
    let o = start;
    while (o < end) {
      const h = ebmlHeader(view, o);
      if (!h || h === BAD || h.size === null || o + h.length + h.size > end) break;
      out.push([h.id, o + h.length, o + h.length + h.size]);
      o += h.length + h.size;
    }
    return out;
  }

  // Track number, relative timecode and flags of a Block or SimpleBlock body.
  function blockHeader(b, o, end) {
    const view = flat(b.subarray(0, end));
    const first = view.at(o);
    if (first < 0) return null;
    let length = 1;
    while (length <= 8 && !(first & (0x80 >> (length - 1)))) length++;
    if (length > 8 || o + length + 3 > end) return null;
    let track = first & (0xff >> length);
    for (let k = 1; k < length; k++) track = track * 256 + b[o + k];
    const raw = (b[o + length] << 8) | b[o + length + 1];
    return { track, timecode: raw & 0x8000 ? raw - 0x10000 : raw, flags: b[o + length + 2] };
  }

  // ---- mirror ----

  function containerOf(type) {
    const essence = String(type).split(';')[0].trim().toLowerCase();
    if (essence === 'video/mp4' || essence === 'audio/mp4') return 'mp4';
    if (essence === 'video/webm' || essence === 'audio/webm') return 'webm';
    return null;
  }

  function reaches(ranges, unit) {
    for (const [start, end] of ranges) {
      if (unit.start < end + RANGE_SLACK && unit.end > start - RANGE_SLACK) return true;
    }
    return false;
  }

  class Mirror {
    constructor(type) {
      // Closed units in append order: { bytes, size, init, type, config, start, end, key, sync }, where
      // `sync` is the presentation time of the first sample.
      this.units = [];
      this.size = 0;
      // Bytes not parsed into an element yet, and the elements since the last unit or init.
      this.queue = new ByteQueue();
      this.open = [];
      this.openSize = 0;
      // Current initialization segment: { bytes, type, info }.
      this.init = null;
      // Why the mirror cannot stand in for the buffer, or null.
      this.broken = null;
      this.config = { offset: 0, windowStart: 0, windowEnd: Infinity };
      this.setType(type);
    }

    get bytes() {
      return this.size + this.openSize + this.queue.length;
    }

    fail(reason) {
      if (this.broken) return;
      this.broken = reason;
      this.units = [];
      this.size = 0;
      this.open = [];
      this.openSize = 0;
      this.queue.clear();
    }

    // changeType: the parser starts over in the new container.
    setType(type) {
      this.type = String(type);
      this.container = containerOf(type);
      this.reset();
      if (!this.container) this.fail('type');
    }

    // abort and changeType reset the buffer's parser: what was not a whole element yet is gone.
    reset() {
      this.queue.clear();
      this.open = [];
      this.openSize = 0;
      this.moof = null;
      this.webm = Object.assign({ inInit: false, cluster: null }, this.webm && { scale: this.webm.scale, tracks: this.webm.tracks, video: this.webm.video });
      this.webm.scale ??= 1000000;
      this.webm.tracks ??= new Map();
      this.webm.video ??= false;
    }

    // Bytes the buffer accepted, with the timestamp offset and append window they were appended with.
    push(bytes, config) {
      if (this.broken || !bytes.length) return;
      this.config = config;
      this.queue.push(bytes);
      if (this.container === 'mp4') this.parseMp4();
      else this.parseWebm();
    }

    keep(views, size) {
      for (const v of views) this.open.push(v);
      this.openSize += size;
    }

    setInit(bytes, info) {
      if (this.init && this.init.type === this.type && sameBytes(this.init.bytes, bytes)) return;
      this.init = { bytes, type: this.type, info };
    }

    closeUnit(time) {
      const offset = this.config.offset;
      const unit = { bytes: this.open, size: this.openSize, init: this.init, type: this.type, config: this.config,
        start: time.start + offset, end: time.end + offset, key: time.key, sync: (time.sync ?? time.start) + offset };
      this.units.push(unit);
      this.size += unit.size;
      this.open = [];
      this.openSize = 0;
    }

    parseMp4() {
      const q = this.queue;
      while (!this.broken && q.length >= 8) {
        const head = q.copy(0, Math.min(16, q.length));
        let size = u32(head, 0);
        let header = 8;
        if (size === 1) {
          if (head.length < 16) return;
          size = u64(head, 8);
          header = 16;
        }
        if (size < header) {
          this.fail('format');
          return;
        }
        if (q.length < size) return;
        const type = fourcc(head, 4);
        const views = q.take(size);
        if (type === 'moov') {
          const moov = join(views);
          this.setInit(join(this.open.concat([moov])), parseMoov(moov));
          this.open = [];
          this.openSize = 0;
          this.moof = null;
          continue;
        }
        this.keep(views, size);
        if (type === 'moof') {
          const moof = join(views);
          const time = this.init ? parseMoof(moof, this.init.info) : null;
          this.moof = time && Object.assign(time, { dataEnd: dataEndOf(moof, this.init.info), length: size });
          if (!this.moof) this.fail('time');
        } else if (this.moof) {
          // A fragment's samples may lie in several mdat boxes; it ends with the one holding the last.
          this.moof.length += size;
          if (type === 'mdat' && this.moof.dataEnd <= this.moof.length) {
            this.closeUnit(this.moof);
            this.moof = null;
          }
        }
      }
    }

    parseWebm() {
      const q = this.queue;
      const w = this.webm;
      while (!this.broken) {
        const h = ebmlHeader(q, 0);
        if (h === null) return;
        if (h === BAD) {
          this.fail('format');
          return;
        }
        if (w.cluster) {
          if (!this.clusterChild(h)) return;
          continue;
        }
        if (h.id === SEGMENT) {
          this.keep(q.take(h.length), h.length);
          continue;
        }
        if (h.id === CLUSTER) {
          if (w.inInit) {
            this.setInit(join(this.open), { scale: w.scale, tracks: w.tracks, video: w.video });
            this.open = [];
            this.openSize = 0;
            w.inInit = false;
          }
          if (!this.init) {
            this.fail('format');
            return;
          }
          this.keep(q.take(h.length), h.length);
          w.cluster = { remaining: h.size, time: null, first: null, last: null, key: null };
          if (h.size === 0) this.closeCluster();
          continue;
        }
        if (h.size === null) {
          this.fail('format');
          return;
        }
        const total = h.length + h.size;
        if (q.length < total) return;
        if (h.id === EBML) {
          // Elements after the last cluster belong to it; a new initialization segment starts.
          const last = this.units[this.units.length - 1];
          if (last && this.open.length) {
            last.bytes = last.bytes.concat(this.open);
            last.size += this.openSize;
            this.size += this.openSize;
          }
          this.open = [];
          this.openSize = 0;
          w.inInit = true;
          w.tracks = new Map();
          w.video = false;
          w.scale = 1000000;
        } else if (w.inInit && (h.id === INFO || h.id === TRACKS)) {
          const body = q.copy(0, total);
          if (h.id === INFO) this.parseInfo(body, h.length, total);
          else this.parseTracks(body, h.length, total);
        }
        this.keep(q.take(total), total);
      }
    }

    parseInfo(b, start, end) {
      for (const [id, s, e] of children(b, start, end)) {
        if (id === TIMECODE_SCALE) this.webm.scale = uint(b, s, e - s) || 1000000;
      }
    }

    parseTracks(b, start, end) {
      for (const [id, s, e] of children(b, start, end)) {
        if (id !== TRACK_ENTRY) continue;
        let number = 0;
        let kind = 0;
        let duration = 0;
        for (const [cid, cs, ce] of children(b, s, e)) {
          if (cid === TRACK_NUMBER) number = uint(b, cs, ce - cs);
          else if (cid === TRACK_TYPE) kind = uint(b, cs, ce - cs);
          else if (cid === DEFAULT_DURATION) duration = uint(b, cs, ce - cs);
        }
        if (number) this.webm.tracks.set(number, { video: kind === 1, duration });
        if (kind === 1) this.webm.video = true;
      }
    }

    // One child of the cluster being read; false when more bytes are needed.
    clusterChild(h) {
      const q = this.queue;
      const c = this.webm.cluster;
      if (c.remaining === null && TOP_LEVEL.has(h.id)) {
        this.closeCluster();
        return true;
      }
      const total = h.size === null ? null : h.length + h.size;
      if (total === null || (c.remaining !== null && total > c.remaining)) {
        this.fail('format');
        return false;
      }
      if (q.length < total) return false;
      if (h.id === TIMECODE) {
        c.time = uint(q.copy(h.length, h.size), 0, h.size);
      } else if (h.id === SIMPLE_BLOCK) {
        const body = q.copy(h.length, Math.min(h.size, 12));
        const block = blockHeader(body, 0, body.length);
        if (block) this.noteBlock(block.track, block.timecode, (block.flags & 0x80) !== 0, null);
      } else if (h.id === BLOCK_GROUP) {
        const body = q.copy(0, total);
        let block = null;
        let duration = null;
        let reference = false;
        for (const [id, s, e] of children(body, h.length, total)) {
          if (id === BLOCK) block = blockHeader(body, s, e);
          else if (id === BLOCK_DURATION) duration = uint(body, s, e - s);
          else if (id === REFERENCE_BLOCK) reference = true;
        }
        if (block) this.noteBlock(block.track, block.timecode, !reference, duration);
      }
      this.keep(q.take(total), total);
      if (c.remaining !== null) {
        c.remaining -= total;
        if (c.remaining === 0) this.closeCluster();
      }
      return true;
    }

    // `duration` in timecode units, or null for the track's default.
    noteBlock(number, timecode, key, duration) {
      const c = this.webm.cluster;
      const track = this.webm.tracks.get(number);
      const length = duration !== null ? duration : track ? track.duration / this.webm.scale : 0;
      c.first = c.first === null ? timecode : Math.min(c.first, timecode);
      c.last = c.last === null ? timecode + length : Math.max(c.last, timecode + length);
      if (track && track.video && c.key === null) c.key = key;
    }

    closeCluster() {
      const c = this.webm.cluster;
      this.webm.cluster = null;
      if (c.time === null) {
        this.fail('time');
        return;
      }
      const seconds = this.webm.scale / 1e9;
      const start = (c.time + (c.first || 0)) * seconds;
      const end = (c.time + (c.last !== null ? c.last : c.first || 0)) * seconds;
      this.closeUnit({ start, end: Math.max(start, end), key: this.webm.video ? c.key !== false : true });
    }

    // After the buffer finished an append or a removal: units no buffered range reaches any more
    // were evicted or removed.
    settle(ranges, time) {
      if (this.broken) return;
      const kept = [];
      for (const unit of this.units) {
        if (reaches(ranges, unit)) kept.push(unit);
        else this.size -= unit.size;
      }
      this.units = kept;
      if (this.bytes <= MAX_BYTES) return;
      this.units = this.units.filter((unit) => {
        if (this.bytes <= MAX_BYTES || unit.end >= time - BEHIND_SECONDS) return true;
        this.size -= unit.size;
        return false;
      });
      if (this.bytes > MAX_BYTES) this.fail('size');
    }

    // What another sink needs to hold what the buffer holds from the sync point at or before
    // `time` on, in append order: the units, then the bytes of an element in progress (`tail`), which
    // follow the current initialization segment.
    replayFrom(time) {
      let from = -Infinity;
      for (const unit of this.units) {
        if (unit.key && unit.sync <= time + SYNC_SLACK && unit.sync > from) from = unit.sync;
      }
      return {
        units: this.units.filter((unit) => unit.start >= from || unit.end > from),
        tail: { bytes: this.open.concat(this.queue.views()), init: this.init, type: this.type, config: this.config },
      };
    }
  }

  globalThis.LightPlayerMirror = { Mirror, join };
})();
