// Preload script — runs in the renderer but has access to Node's `require`.
// We expose a safe, minimal API surface to the UI via `window.api`.
// The UI never touches Node directly; everything goes through here.

const { contextBridge, ipcRenderer } = require('electron');

contextBridge.exposeInMainWorld('api', {
  network: {
    status: ()       => ipcRenderer.invoke('network:status'),
    peers:  ()       => ipcRenderer.invoke('network:peers'),
    installTailscale: () => ipcRenderer.invoke('network:installTailscale'),
  },
  modrinth: {
    search:     (q)   => ipcRenderer.invoke('modrinth:search', q),
    install:    (id)  => ipcRenderer.invoke('modrinth:install', id),
    installFile:()    => ipcRenderer.invoke('modrinth:installFile'),
    importServerPack: () => ipcRenderer.invoke('modrinth:importServerPack'),
    installed:  ()    => ipcRenderer.invoke('modrinth:installed'),
    onProgress: (cb)  => ipcRenderer.on('modrinth:progress', (_e, p) => cb(p)),
  },
  server: {
    start:   (slug)  => ipcRenderer.invoke('server:start', slug),
    stop:    ()      => ipcRenderer.invoke('server:stop'),
    status:  ()      => ipcRenderer.invoke('server:status'),
    command: (line)  => ipcRenderer.invoke('server:command', line),
    onLog:   (cb)    => ipcRenderer.on('server:log', (_e, line) => cb(line)),
  },
  host: {
    claim:        (slug)      => ipcRenderer.invoke('host:claim', slug),
    release:      (ip, name)  => ipcRenderer.invoke('host:release', ip, name),
    abdicate:     ()          => ipcRenderer.invoke('host:abdicate'),
    current:      ()          => ipcRenderer.invoke('host:current'),
    me:           ()          => ipcRenderer.invoke('host:me'),
    onChange:     (cb)        => ipcRenderer.on('host:change',           (_e, h) => cb(h)),
    onPhase:      (cb)        => ipcRenderer.on('host:phase',            (_e, p) => cb(p)),
    onIncoming:   (cb)        => ipcRenderer.on('host:incoming-request', (_e, r) => cb(r)),
    onBecame:     (cb)        => ipcRenderer.on('host:became-host',      (_e, x) => cb(x)),
    onError:      (cb)        => ipcRenderer.on('host:error',            (_e, e) => cb(e)),
  },
  world: {
    onProgress: (cb) => ipcRenderer.on('world:progress', (_e, p) => cb(p)),
  },
  app: {
    update:      ()   => ipcRenderer.invoke('app:update'),
    restart:     ()   => ipcRenderer.invoke('app:restart'),
    version:     ()   => ipcRenderer.invoke('app:version'),
    onUpdateProgress: (cb) => ipcRenderer.on('app:update-progress', (_e, p) => cb(p)),
  },
});
