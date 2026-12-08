package com.mono;

import com.mojang.blaze3d.platform.InputConstants;
import net.minecraft.client.KeyMapping;
import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.Font;
import net.minecraft.client.gui.GuiGraphics;
import net.minecraft.client.gui.screens.ChatScreen;
import net.minecraft.network.chat.Component;
import org.lwjgl.glfw.GLFW;

import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.List;

/**
 * Small top-left overlay while playing: who is hosting (green dot and name) and which
 * friends are online. H shows or hides it; the choice is remembered in config/mono-client.txt.
 */
public final class HostHud {
    public static final KeyMapping TOGGLE_KEY = new KeyMapping(
            "key.mono.hud", InputConstants.Type.KEYSYM, GLFW.GLFW_KEY_H, "key.categories.mono");

    private static final int MAX_FRIENDS = 6;
    private static Boolean shown;

    private HostHud() {}

    static void tick(Minecraft mc) {
        while (TOGGLE_KEY.consumeClick()) {
            shown = !isShown(mc);
            save(mc);
            if (mc.player != null)
                mc.player.displayClientMessage(Component.translatable(shown ? "mono.hud.on" : "mono.hud.off", TOGGLE_KEY.getTranslatedKeyMessage()), true);
        }
    }

    /** Called by each loader after the vanilla HUD is drawn. */
    public static void render(GuiGraphics g) {
        Minecraft mc = Minecraft.getInstance();
        if (mc.player == null || mc.options.hideGui || !isShown(mc)) return;
        if (mc.getDebugOverlay().showDebugScreen()) return;
        if (mc.screen != null && !(mc.screen instanceof ChatScreen)) return;
        LinkClient link = LinkClient.get();
        LinkStatus s = link.status();
        if (!link.reachable() || s == null) return;

        List<Line> lines = new ArrayList<>();
        LinkStatus.Host h = s.host;
        if (h != null) {
            String who = h.you ? Component.translatable("mono.hud.host_you").getString() : nz(h.name);
            String extra = !h.ready ? Component.translatable("mono.hud.starting").getString()
                    : h.players.isEmpty() ? "" : " · " + Component.translatable("mono.host.players", h.players.size()).getString();
            lines.add(new Line(h.ready ? 0xFF55FF55 : 0xFFFFAA00, Component.translatable("mono.hud.host", who).getString() + extra, 0xFFFFFFFF));
        } else {
            lines.add(new Line(0xFF888888, Component.translatable("mono.host.nobody").getString(), 0xFFAAAAAA));
        }
        int shownFriends = 0, online = 0;
        for (LinkStatus.Friend f : s.friends) {
            if (!f.online || !f.hasApp || f.isHost) continue;
            online++;
            if (shownFriends >= MAX_FRIENDS) continue;
            shownFriends++;
            int dot = "Playing".equals(f.kind) || "InGame".equals(f.kind) ? 0xFF55AAFF : 0xFF55FF55;
            lines.add(new Line(dot, f.label(), 0xFFDDDDDD));
        }
        if (online > shownFriends)
            lines.add(new Line(0, Component.translatable("mono.hud.more", online - shownFriends).getString(), 0xFFAAAAAA));

        Font font = mc.font;
        int w = 0;
        for (Line l : lines) w = Math.max(w, font.width(l.text));
        int x = 4, y = 4, lh = 11;
        g.fill(x - 2, y - 2, x + 12 + w + 3, y + lines.size() * lh, 0x60000000);
        for (Line l : lines) {
            if (l.dot != 0) g.fill(x + 1, y + 2, x + 6, y + 7, l.dot);
            g.drawString(font, l.text, x + 10, y, l.color, true);
            y += lh;
        }
    }

    private record Line(int dot, String text, int color) {}

    private static String nz(String s) { return s == null ? "" : s; }

    private static Path file(Minecraft mc) { return mc.gameDirectory.toPath().resolve("config").resolve("mono-client.txt"); }

    private static boolean isShown(Minecraft mc) {
        if (shown == null) {
            try { shown = !Files.readString(file(mc)).contains("hud=off"); }
            catch (Exception e) { shown = true; }
        }
        return shown;
    }

    private static void save(Minecraft mc) {
        try {
            Files.createDirectories(file(mc).getParent());
            Files.writeString(file(mc), "hud=" + (shown ? "on" : "off") + "\n");
        } catch (Exception e) { Mono.LOG.warn("Couldn't save the overlay setting", e); }
    }
}
