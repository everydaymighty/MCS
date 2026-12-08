package com.mono.fabric;

import com.mono.Lobby;
import com.mono.Mono;
import com.mono.MonoPortalBlock;
import net.fabricmc.api.ModInitializer;
import net.fabricmc.fabric.api.command.v2.CommandRegistrationCallback;
import net.fabricmc.fabric.api.event.player.PlayerBlockBreakEvents;
import net.fabricmc.fabric.api.event.player.UseBlockCallback;
import net.fabricmc.fabric.api.networking.v1.ServerPlayConnectionEvents;
import net.minecraft.core.Registry;
import net.minecraft.core.registries.BuiltInRegistries;
import net.minecraft.world.InteractionResult;
import net.minecraft.world.level.block.Block;

/** Fabric (and Quilt) entry point, both sides: the portal block, the start room and its command. */
public final class MonoFabric implements ModInitializer {
    @Override
    public void onInitialize() {
        Block portal = Registry.register(BuiltInRegistries.BLOCK, Mono.id("portal"), new MonoPortalBlock());
        Mono.portal = () -> portal;

        ServerPlayConnectionEvents.JOIN.register((handler, sender, server) -> Lobby.onPlayerJoin(handler.getPlayer()));
        CommandRegistrationCallback.EVENT.register((dispatcher, registry, env) -> Lobby.registerCommands(dispatcher));
        PlayerBlockBreakEvents.BEFORE.register((level, player, pos, state, be) -> Lobby.mayEdit(player, level));
        UseBlockCallback.EVENT.register((player, level, hand, hit) ->
                Lobby.mayEdit(player, level) ? InteractionResult.PASS : InteractionResult.FAIL);
    }
}
