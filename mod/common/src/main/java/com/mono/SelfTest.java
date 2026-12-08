package com.mono;

import net.minecraft.client.Minecraft;
import net.minecraft.client.Screenshot;
import net.minecraft.client.gui.screens.TitleScreen;
import net.minecraft.core.registries.Registries;
import net.minecraft.world.Difficulty;
import net.minecraft.world.level.GameRules;
import net.minecraft.world.level.GameType;
import net.minecraft.world.level.Level;
import net.minecraft.world.level.LevelSettings;
import net.minecraft.world.level.WorldDataConfiguration;
import net.minecraft.world.level.levelgen.WorldOptions;
import net.minecraft.world.level.levelgen.presets.WorldPresets;

/**
 * Dev-only checks, off unless the game is started with -Dmono.selftest=friends|lobby.
 *   friends: opens the Friends screen, screenshots it, quits.
 *   lobby:   makes a new world, screenshots the start room, walks into the portal,
 *            screenshots where it lands, quits.
 */
final class SelfTest {
    private static final String MODE = System.getProperty("mono.selftest");
    private static int ticks, phaseTicks;
    private static String phase = "wait";

    private SelfTest() {}

    static void tick(Minecraft mc) {
        if (MODE == null) return;
        if (phase.equals("wait")) {
            if (mc.screen instanceof TitleScreen) { phase = MODE; mc.options.pauseOnLostFocus = false; }
            return;
        }
        ticks++; phaseTicks++;
        if (ticks > 20 * 120) { Mono.LOG.error("Self test: timed out in phase {}", phase); mc.stop(); return; }
        switch (phase) {
            case "friends" -> {
                if (ticks == 40) mc.setScreen(new FriendsScreen(mc.screen));
                if (ticks == 140) shot(mc, "mono-friends.png");
                if (ticks == 160) mc.stop();
            }
            case "lobby" -> {
                if (ticks == 40) {
                    String name = "monotest-" + System.currentTimeMillis();
                    LevelSettings settings = new LevelSettings(name, GameType.SURVIVAL, false, Difficulty.PEACEFUL, false,
                            new GameRules(), WorldDataConfiguration.DEFAULT);
                    mc.createWorldOpenFlows().createFreshLevel(name, settings, new WorldOptions(1234L, false, false),
                            lookup -> lookup.lookupOrThrow(Registries.WORLD_PRESET).getOrThrow(WorldPresets.NORMAL).value().createWorldDimensions(),
                            new TitleScreen());
                    next("joining");
                }
            }
            case "joining" -> {
                if (mc.player != null && mc.level != null && mc.level.dimension().equals(Mono.LOBBY)) {
                    Mono.LOG.info("Self test: arrived in the start room at {}", mc.player.blockPosition());
                    next("inLobby");
                }
            }
            case "inLobby" -> {
                if (phaseTicks == 40) mc.setScreen(null);
                if (phaseTicks == 60) shot(mc, "mono-lobby.png");
                if (phaseTicks == 80) {
                    // Walk forward into the portal on the north wall.
                    mc.player.setPos(0.5, Lobby.FLOOR + 1, -Lobby.R - 0.5);
                    next("toWorld");
                }
            }
            case "toWorld" -> {
                if (mc.level != null && mc.level.dimension().equals(Level.OVERWORLD)) {
                    Mono.LOG.info("Self test: portal took us to the world at {}", mc.player.blockPosition());
                    next("inWorld");
                }
            }
            case "inWorld" -> {
                if (phaseTicks == 40) mc.setScreen(null);
                if (phaseTicks == 60) shot(mc, "mono-world.png");
                if (phaseTicks == 80) { Mono.LOG.info("Self test: passed"); mc.stop(); }
            }
            default -> {}
        }
    }

    private static void next(String p) { phase = p; phaseTicks = 0; }

    private static void shot(Minecraft mc, String file) {
        if (mc.level != null) { mc.setScreen(null); mc.options.hideGui = true; }
        Screenshot.grab(mc.gameDirectory, file, mc.getMainRenderTarget(), m -> Mono.LOG.info("Self test: {}", m.getString()));
    }
}
