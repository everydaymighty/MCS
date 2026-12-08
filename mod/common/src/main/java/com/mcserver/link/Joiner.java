package com.mcserver.link;

import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.screens.ConnectScreen;
import net.minecraft.client.gui.screens.GenericMessageScreen;
import net.minecraft.client.gui.screens.TitleScreen;
import net.minecraft.client.multiplayer.ServerData;
import net.minecraft.client.multiplayer.resolver.ServerAddress;
import net.minecraft.network.chat.Component;

/** Connects the game to a server address, leaving the current world first if needed. */
public final class Joiner {
    private Joiner() {}

    /** Most recent server we joined (or saw the player on), to follow the host when it moves. */
    static volatile String lastAddress;
    static volatile long lastSeenOn;

    public static boolean isOn(String address) {
        Minecraft mc = Minecraft.getInstance();
        ServerData cur = mc.getCurrentServer();
        return cur != null && mc.level != null && sameServer(cur.ip, address);
    }

    public static boolean sameServer(String a, String b) {
        if (a == null || b == null) return false;
        return hostOf(a).equalsIgnoreCase(hostOf(b)) && portOf(a) == portOf(b);
    }

    static String hostOf(String addr) {
        ServerAddress s = ServerAddress.parseString(addr);
        String h = s.getHost();
        return "localhost".equalsIgnoreCase(h) ? "127.0.0.1" : h;
    }

    static int portOf(String addr) { return ServerAddress.parseString(addr).getPort(); }

    /** Must be called on the render thread. */
    public static void join(String address, String label) {
        Minecraft mc = Minecraft.getInstance();
        if (address == null || !ServerAddress.isValidAddress(address)) return;
        if (isOn(address)) { mc.setScreen(null); return; }
        if (mc.level != null) {
            boolean local = mc.isLocalServer();
            mc.level.disconnect();
            if (local) mc.disconnect(new GenericMessageScreen(Component.translatable("menu.savingLevel")));
            else mc.disconnect();
        }
        lastAddress = address;
        lastSeenOn = System.currentTimeMillis();
        ServerData data = new ServerData(label == null ? address : label, address, ServerData.Type.OTHER);
        ConnectScreen.startConnecting(new TitleScreen(), mc, ServerAddress.parseString(address), data, false, null);
    }
}
