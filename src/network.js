// Networking helper — wraps the Tailscale CLI.
// Tailscale gives every member of a "tailnet" a permanent 100.x.x.x IP that
// doesn't change. This is what lets us swap hosts without friends having to
// re-add the server in Minecraft each time (or at most, copy one new IP).

const { execFile } = require('child_process');
const util = require('util');
const execFileP = util.promisify(execFile);

// Tailscale CLI path varies by OS. These are sensible defaults; if Tailscale
// is on PATH (Mac/Linux), just 'tailscale' works.
const TS_CMD = process.platform === 'win32'
  ? 'C:\\Program Files\\Tailscale\\tailscale.exe'
  : 'tailscale';

/**
 * Returns { installed, loggedIn, ip, hostname } for the local machine.
 */
async function getStatus() {
  try {
    const { stdout } = await execFileP(TS_CMD, ['status', '--json']);
    const data = JSON.parse(stdout);
    const self = data.Self || {};
    return {
      installed: true,
      loggedIn:  data.BackendState === 'Running',
      ip:        (self.TailscaleIPs && self.TailscaleIPs[0]) || null,
      hostname:  self.HostName || null,
    };
  } catch (err) {
    return { installed: false, loggedIn: false, ip: null, hostname: null, error: err.message };
  }
}

/**
 * Returns an array of { name, ip, online } for other devices in the tailnet.
 */
async function listPeers() {
  try {
    const { stdout } = await execFileP(TS_CMD, ['status', '--json']);
    const data = JSON.parse(stdout);
    return Object.values(data.Peer || {}).map(p => ({
      name:   p.HostName,
      ip:     (p.TailscaleIPs && p.TailscaleIPs[0]) || null,
      online: p.Online,
    }));
  } catch (err) {
    return [];
  }
}

module.exports = { getStatus, listPeers };
