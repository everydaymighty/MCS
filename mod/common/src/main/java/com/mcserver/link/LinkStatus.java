package com.mcserver.link;

import java.util.ArrayList;
import java.util.List;

/** MCserver's answer to GET /v1/status. Field names match the JSON. */
public final class LinkStatus {
    public String app;
    public String version;
    public Me me;
    public Host host;              // null when nobody is hosting
    public List<Friend> friends;
    public List<Invite> invites;
    public List<Pack> packs;

    public static final class Me {
        public String mcName;
        public String ip;          // Tailscale address, null when Tailscale is off
        public boolean tailscale;
    }

    public static final class Host {
        public boolean you;        // this PC is the host
        public String name;        // who is hosting
        public String ip;
        public String address;     // what to connect to, e.g. 100.x.y.z:25565 or 127.0.0.1:25565
        public String packSlug;
        public String packTitle;
        public boolean ready;      // server finished starting
        public List<String> players;
    }

    public static final class Friend {
        public String name;        // Tailscale device name
        public String mcName;      // Minecraft name, when their MCserver is open
        public String ip;
        public boolean online;
        public boolean hasApp;
        public String activity;    // "Hosting ATM10 · 2 playing", "Online", ...
        public String kind;        // Offline, NoApp, Online, InGame, Playing, Hosting
        public boolean isHost;

        public String label() { return mcName != null && !mcName.isEmpty() ? mcName : name; }
    }

    public static final class Invite {
        public String id;
        public String from;
        public String packTitle;
        public String address;
        public long at;
    }

    public static final class Pack {
        public String slug;
        public String title;
    }

    void normalize() {
        if (friends == null) friends = new ArrayList<>();
        if (invites == null) invites = new ArrayList<>();
        if (packs == null) packs = new ArrayList<>();
        if (host != null && host.players == null) host.players = new ArrayList<>();
    }

    public String packTitle(String slug) {
        if (slug == null) return null;
        for (Pack p : packs) if (slug.equals(p.slug)) return p.title;
        return slug;
    }
}
