package com.mono;

import com.mojang.blaze3d.platform.InputConstants;
import net.minecraft.client.KeyMapping;
import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.components.AbstractWidget;
import net.minecraft.client.gui.components.Button;
import net.minecraft.client.gui.components.toasts.SystemToast;
import net.minecraft.client.gui.screens.PauseScreen;
import net.minecraft.client.gui.screens.Screen;
import net.minecraft.client.gui.screens.TitleScreen;
import net.minecraft.network.chat.Component;
import org.lwjgl.glfw.GLFW;
import org.slf4j.Logger;

import java.util.HashMap;
import java.util.HashSet;
import java.util.Map;
import java.util.Set;
import java.util.function.Consumer;

/**
 * Everything the mod does, independent of the mod loader. Each loader's entry
 * point registers {@link #FRIENDS_KEY} and forwards client ticks and screen inits here.
 */
public final class MonoClient {
    public static final String MOD_ID = Mono.MOD_ID;
    public static final Logger LOG = Mono.LOG;

    public static final KeyMapping FRIENDS_KEY = new KeyMapping(
            "key.mono.friends", InputConstants.Type.KEYSYM, GLFW.GLFW_KEY_G, "key.categories.mono");

    // Separate toast slots so an invite doesn't replace a "came online" pop-up.
    static final SystemToast.SystemToastId TOAST_FRIEND = new SystemToast.SystemToastId(5000L);
    static final SystemToast.SystemToastId TOAST_INVITE = new SystemToast.SystemToastId(10000L);
    static final SystemToast.SystemToastId TOAST_HOST = new SystemToast.SystemToastId(6000L);

    /** Set when the player pressed Host here: join our own server as soon as it is ready. */
    static volatile boolean joinOwnServerWhenReady;
    /** Set when the host moved away from a server the player was on: follow it to the new host. */
    static volatile String followHostIp;
    static volatile long followUntil;

    private static boolean started;
    private static LinkStatus previous;

    private MonoClient() {}

    /** Call once from the loader's client setup. */
    public static void init() {
        if (started) return;
        started = true;
        LinkClient.get().onUpdate(s -> Minecraft.getInstance().execute(() -> onStatus(s)));
        LinkClient.get().start();
    }

    public static void onClientTick(Minecraft mc) {
        SelfTest.tick(mc);
        HostHud.tick(mc);
        while (FRIENDS_KEY.consumeClick()) {
            if (mc.screen == null) mc.setScreen(new FriendsScreen(null));
        }
        // Remember which server the player is on, so we can follow the host if it moves.
        if (mc.level != null && mc.getCurrentServer() != null) {
            Joiner.lastAddress = mc.getCurrentServer().ip;
            Joiner.lastSeenOn = System.currentTimeMillis();
        }
    }

    /** Adds a Friends button to the title and pause menus. */
    public static void onScreenInit(Screen screen, Consumer<AbstractWidget> add) {
        if (!(screen instanceof TitleScreen) && !(screen instanceof PauseScreen)) return;
        if (screen instanceof PauseScreen p && !p.showsPauseMenu()) return;
        add.accept(Button.builder(Component.translatable("mono.button.friends"),
                        b -> Minecraft.getInstance().setScreen(new FriendsScreen(screen)))
                .bounds(6, 6, 70, 20)
                .build());
    }

    // ------------------------------------------------------------------ status changes

    private static void onStatus(LinkStatus s) {
        Minecraft mc = Minecraft.getInstance();
        if (s == null) { return; }
        LinkStatus old = previous;
        previous = s;
        if (mc.screen instanceof FriendsScreen fs) fs.statusChanged();

        if (old != null) toastChanges(mc, old, s);
        autoJoin(mc, old, s);
    }

    private static void toastChanges(Minecraft mc, LinkStatus old, LinkStatus s) {
        Map<String, LinkStatus.Friend> before = new HashMap<>();
        for (LinkStatus.Friend f : old.friends) if (f.ip != null) before.put(f.ip, f);
        for (LinkStatus.Friend f : s.friends) {
            LinkStatus.Friend b = before.get(f.ip);
            if (b == null) continue;
            if (!b.hasApp && f.hasApp) {
                toast(mc, TOAST_FRIEND, Component.translatable("mono.toast.online", f.label()), Component.literal(f.activity == null ? "" : f.activity));
            }
            if (!"Hosting".equals(b.kind) && "Hosting".equals(f.kind)) {
                toast(mc, TOAST_HOST, Component.translatable("mono.toast.hosting", f.label()),
                        Component.translatable("mono.toast.press_key", FRIENDS_KEY.getTranslatedKeyMessage()));
            }
        }
        Set<String> seen = new HashSet<>();
        for (LinkStatus.Invite i : old.invites) seen.add(i.id);
        for (LinkStatus.Invite i : s.invites) {
            if (seen.contains(i.id)) continue;
            toast(mc, TOAST_INVITE, Component.translatable("mono.toast.invite", i.from, i.packTitle == null ? "" : i.packTitle),
                    Component.translatable("mono.toast.press_key", FRIENDS_KEY.getTranslatedKeyMessage()));
        }
    }

    private static void autoJoin(Minecraft mc, LinkStatus old, LinkStatus s) {
        LinkStatus.Host h = s.host;
        // 1. We pressed Host: join our own server once it's up.
        if (joinOwnServerWhenReady && h != null && h.you && h.ready) {
            joinOwnServerWhenReady = false;
            if (mc.level == null || !Joiner.isOn(h.address)) {
                toast(mc, TOAST_HOST, Component.translatable("mono.toast.ready"), Component.literal(h.packTitle == null ? "" : h.packTitle));
                Joiner.join(h.address, h.packTitle);
            }
            return;
        }
        // 2. The host moved (handoff) away from the server we were playing on: follow it.
        LinkStatus.Host oh = old == null ? null : old.host;
        boolean wasOnOld = oh != null && Joiner.sameServer(Joiner.lastAddress, oh.address)
                && System.currentTimeMillis() - Joiner.lastSeenOn < 10 * 60_000L;
        if (wasOnOld && (h == null || !sameHost(oh, h))) {
            followHostIp = oh.ip != null ? oh.ip : "?";   // remember where we came from
            followUntil = System.currentTimeMillis() + 15 * 60_000L;
            toast(mc, TOAST_HOST, Component.translatable("mono.toast.host_moving"), Component.translatable("mono.toast.host_moving_body"));
        }
        if (followHostIp != null && System.currentTimeMillis() > followUntil) followHostIp = null;
        if (followHostIp != null && h != null && h.ready && !followHostIp.equals(h.ip) && mc.level == null) {
            followHostIp = null;
            toast(mc, TOAST_HOST, Component.translatable("mono.toast.rejoining", h.you ? Component.translatable("mono.you") : Component.literal(h.name)),
                    Component.literal(h.packTitle == null ? "" : h.packTitle));
            Joiner.join(h.address, h.packTitle);
        }
    }

    private static boolean sameHost(LinkStatus.Host a, LinkStatus.Host b) {
        return a.ip != null ? a.ip.equals(b.ip) : a.you == b.you;
    }

    static void toast(Minecraft mc, SystemToast.SystemToastId id, Component title, Component body) {
        mc.getToasts().addToast(SystemToast.multiline(mc, id, title, body));
    }
}
