// Host handoff protocol over the tailnet.
//
// Each running app instance listens on COORD_PORT for short JSON-over-TCP
// messages. Connections are one-shot: one request line, one response line,
// then close. Keeps the wire protocol dead simple.
//
// Message types:
//   { type: 'WHO_IS_HOST' }
//     -> { type: 'WHO_IS_HOST_RESP', isHost: bool, packSlug?: string,
//          mcPort?: number, since?: number }
//
//   { type: 'REQUEST_HANDOFF', fromName: string, fromIp: string,
//     packSlug: string }
//     -> { type: 'HANDOFF_ACK', accepted: bool, reason?: string,
//          worldSyncPort?: number }
//
//   { type: 'HANDOFF_DONE', newHostIp: string, packSlug: string }
//     -> { type: 'OK' }
//
// This module only handles protocol + state. It emits events for the upper
// layer (main.js) to actually start/stop the MC server and run world sync.

const net = require('net');
const { EventEmitter } = require('events');
const { isTrustedPeer } = require('./worldsync');

const COORD_PORT      = 25580;
const POLL_INTERVAL   = 5000;   // how often to ask peers WHO_IS_HOST
const PEER_TIMEOUT_MS = 2000;

class Handoff extends EventEmitter {
  constructor() {
    super();

    /** @type {null | { packSlug: string, since: number, mcPort: number }} */
    this.localHost = null;
    /** @type {null | { ip: string, name: string, packSlug: string, since: number, seenAt: number }} */
    this.remoteHost = null;

    /** Peer-list provider. Replaced via setPeerProvider() to avoid hard dep on network.js. */
    this._peerProvider = async () => [];

    /** Our own tailnet IP — used as the deterministic tiebreak in claim races. */
    this.selfIp = null;

    this._server = null;
    this._pollTimer = null;
  }

  /** Inject a function returning array of { ip, name, online }. */
  setPeerProvider(fn) {
    this._peerProvider = fn;
  }

  /** Tell the coordinator our own tailnet IP (for claim tiebreaks + self-checks). */
  setSelfIp(ip) {
    this.selfIp = ip;
  }

  /** Start TCP listener + polling loop. */
  async start() {
    if (this._server) return;
    this._server = net.createServer((sock) => this._handleConn(sock));
    await new Promise((resolve, reject) => {
      this._server.once('error', reject);
      this._server.listen(COORD_PORT, () => resolve());
    });
    this._poll();
    this._pollTimer = setInterval(() => this._poll(), POLL_INTERVAL);
  }

  async stop() {
    if (this._pollTimer) clearInterval(this._pollTimer);
    this._pollTimer = null;
    if (this._server) await new Promise(r => this._server.close(r));
    this._server = null;
  }

  /**
   * Attempt to become host for the given pack. Polls peers first; if anyone
   * claims to be host, refuses. Otherwise marks self as host.
   */
  async claimHost(packSlug, mcPort = 25565) {
    if (this.localHost) return { ok: false, reason: 'You are already hosting' };

    // Phase 1 — pre-check: if anyone already reports isHost, refuse outright.
    const pre = await this._findHostingPeer();
    if (pre) {
      return { ok: false, reason: `${pre.name} is already hosting ${pre.packSlug}` };
    }

    // Optimistically claim, recording when so a simultaneous claimant can be
    // arbitrated deterministically.
    const since = Date.now();
    this.localHost = { packSlug, mcPort, since };

    // Phase 2 — confirm: re-poll. If someone else also claimed in the window
    // between our two polls, the loser (later timestamp; IP as tiebreak) yields.
    const conflict = await this._findHostingPeer();
    if (conflict && this._peerClaimWins(conflict, since)) {
      this.localHost = null;
      return {
        ok: false,
        reason: `${conflict.name} claimed host at the same moment — they won the tiebreak`,
      };
    }

    this.remoteHost = null;
    this.emit('host-change', this.currentHost());
    return { ok: true };
  }

  /** Poll peers and return the first that reports isHost (with its ip/name), else null. */
  async _findHostingPeer() {
    const peers = await this._peerProvider();
    for (const p of peers) {
      if (!p.online || !p.ip) continue;
      const resp = await this._send(p.ip, { type: 'WHO_IS_HOST' });
      if (resp?.isHost) {
        return { ip: p.ip, name: p.name, packSlug: resp.packSlug, since: resp.since };
      }
    }
    return null;
  }

  /**
   * Decide whether a peer's claim beats ours. Earlier `since` wins; on a tie
   * (or missing timestamp) the lower IP string wins. Deterministic on both
   * sides so exactly one of two racing claimants yields.
   */
  _peerClaimWins(peer, ourSince) {
    const theirSince = typeof peer.since === 'number' ? peer.since : Infinity;
    if (theirSince < ourSince) return true;
    if (theirSince > ourSince) return false;
    return String(peer.ip) < String(this.selfIp || '');
  }

  /** Mark self as not-host. Used after a successful release. */
  releaseLocal() {
    this.localHost = null;
    this.emit('host-change', this.currentHost());
  }

  /** After a handoff completes, learn that a peer is now host. */
  markRemoteHost(peerIp, peerName, packSlug) {
    this.remoteHost = { ip: peerIp, name: peerName, packSlug, since: Date.now(), seenAt: Date.now() };
    this.localHost = null;
    this.emit('host-change', this.currentHost());
  }

  /** Send REQUEST_HANDOFF to a peer. Returns the peer's ACK message. */
  async requestHandoff(peerIp, peerName, packSlug, fromName, fromIp) {
    const ack = await this._send(peerIp, {
      type: 'REQUEST_HANDOFF', fromName, fromIp, packSlug,
    });
    return ack;
  }

  /** After we (the old host) finish transferring, tell the new host. */
  async sendHandoffDone(peerIp, newHostIp, packSlug) {
    return this._send(peerIp, { type: 'HANDOFF_DONE', newHostIp, packSlug });
  }

  /**
   * Snapshot of who is hosting right now from our perspective.
   * Returns null if nobody.
   */
  currentHost() {
    if (this.localHost) {
      return { isLocal: true, packSlug: this.localHost.packSlug, since: this.localHost.since };
    }
    if (this.remoteHost) {
      return {
        isLocal: false,
        ip: this.remoteHost.ip,
        name: this.remoteHost.name,
        packSlug: this.remoteHost.packSlug,
        since: this.remoteHost.since,
      };
    }
    return null;
  }

  // -------------------------------------------------------------------------
  // Internals
  // -------------------------------------------------------------------------

  _handleConn(sock) {
    // Tailscale/loopback only; see worldsync.isTrustedPeer.
    if (!isTrustedPeer(sock.remoteAddress)) { sock.destroy(); return; }
    let buf = '';
    sock.setEncoding('utf8');
    sock.on('data', (chunk) => {
      buf += chunk;
      const i = buf.indexOf('\n');
      if (i === -1) return;
      const line = buf.slice(0, i);
      let msg;
      try { msg = JSON.parse(line); } catch { sock.destroy(); return; }
      if (!msg || typeof msg !== 'object') { sock.destroy(); return; }
      // The address the request really came from (not the self-reported fromIp).
      msg.remoteIp = String(sock.remoteAddress || '').replace(/^::ffff:/i, '');
      this._dispatch(msg, sock);
    });
    sock.on('error', () => {});
  }

  _dispatch(msg, sock) {
    const reply = (obj) => {
      try { sock.write(JSON.stringify(obj) + '\n'); } catch {}
      try { sock.end(); } catch {}
    };

    if (msg.type === 'WHO_IS_HOST') {
      return reply({
        type: 'WHO_IS_HOST_RESP',
        isHost: !!this.localHost,
        packSlug: this.localHost?.packSlug,
        mcPort:   this.localHost?.mcPort,
        since:    this.localHost?.since,
      });
    }

    if (msg.type === 'REQUEST_HANDOFF') {
      // Emit an event so the orchestrator (main.js) can decide whether/how to accept.
      // For v0.3 we auto-accept if we have the pack installed and aren't already hosting.
      // The orchestrator listens for 'incoming-handoff' and resolves with an ack.
      let acked = false;
      this.emit('incoming-handoff', msg, (accepted, extra = {}) => {
        if (acked) return; acked = true;
        reply({ type: 'HANDOFF_ACK', accepted, ...extra });
      });
      // Safety: if no listener decides within 5s, reject.
      setTimeout(() => {
        if (!acked) { acked = true; reply({ type: 'HANDOFF_ACK', accepted: false, reason: 'timeout' }); }
      }, 5000);
      return;
    }

    if (msg.type === 'HANDOFF_DONE') {
      // Some peer is telling us they're now host. Ignore if the announced host
      // is us (can happen mid-receive, before localHost is set — see main.js),
      // and trust it only if we're not already host.
      const isSelf = this.selfIp && msg.newHostIp === this.selfIp;
      if (!this.localHost && !isSelf) {
        // We don't know the peer's name here from the protocol alone — best effort.
        this.markRemoteHost(msg.newHostIp, msg.newHostIp, msg.packSlug);
      }
      return reply({ type: 'OK' });
    }

    return reply({ type: 'ERROR', reason: 'unknown message type' });
  }

  /** Poll every peer; pick the first one who reports isHost. */
  async _poll() {
    if (this.localHost) return; // we're the host, no need to poll
    const peers = await this._peerProvider();
    let found = null;
    for (const p of peers) {
      if (!p.online || !p.ip) continue;
      const resp = await this._send(p.ip, { type: 'WHO_IS_HOST' });
      if (resp?.isHost) { found = { ...resp, peer: p }; break; }
    }
    const wasHost = this.remoteHost?.ip;
    if (found) {
      this.remoteHost = {
        ip: found.peer.ip,
        name: found.peer.name,
        packSlug: found.packSlug,
        since: found.since,
        seenAt: Date.now(),
      };
    } else if (this.remoteHost) {
      this.remoteHost = null;
    }
    const nowHost = this.remoteHost?.ip || null;
    if (wasHost !== nowHost) this.emit('host-change', this.currentHost());
  }

  /** Send one JSON message to peer:COORD_PORT, read one JSON reply, close. */
  _send(peerIp, msg) {
    return new Promise((resolve) => {
      const sock = net.connect(COORD_PORT, peerIp);
      let buf = '';
      let settled = false;
      const finish = (v) => { if (settled) return; settled = true; try { sock.destroy(); } catch {}; resolve(v); };

      sock.setEncoding('utf8');
      sock.setTimeout(PEER_TIMEOUT_MS);
      sock.on('connect', () => sock.write(JSON.stringify(msg) + '\n'));
      sock.on('data', (chunk) => {
        buf += chunk;
        const i = buf.indexOf('\n');
        if (i !== -1) {
          try { finish(JSON.parse(buf.slice(0, i))); } catch { finish(null); }
        }
      });
      sock.on('timeout', () => finish(null));
      sock.on('error',   () => finish(null));
      sock.on('end',     () => finish(null));
    });
  }
}

// Singleton — only one Handoff instance per app.
const handoff = new Handoff();

// Export the singleton instance directly. Callers use its real methods
// (handoff.claimHost(slug, port), handoff.currentHost(), …) — do NOT re-wrap
// them here: an earlier override dropped claimHost's mcPort argument.
module.exports = handoff;
module.exports.COORD_PORT = COORD_PORT;
