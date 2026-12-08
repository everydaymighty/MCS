package com.mono.neoforge;

import com.mono.Lobby;
import com.mono.Mono;
import com.mono.MonoPortalBlock;
import net.minecraft.server.level.ServerPlayer;
import net.minecraft.world.entity.player.Player;
import net.minecraft.world.level.Level;
import net.neoforged.bus.api.IEventBus;
import net.neoforged.fml.common.Mod;
import net.neoforged.neoforge.common.NeoForge;
import net.neoforged.neoforge.event.RegisterCommandsEvent;
import net.neoforged.neoforge.event.entity.player.PlayerEvent;
import net.neoforged.neoforge.event.entity.player.PlayerInteractEvent;
import net.neoforged.neoforge.event.level.BlockEvent;
import net.neoforged.neoforge.registries.DeferredBlock;
import net.neoforged.neoforge.registries.DeferredRegister;

/** NeoForge entry point, both sides: the portal block, the start room and its command. */
@Mod(Mono.MOD_ID)
public final class MonoNeoForge {
    static final DeferredRegister.Blocks BLOCKS = DeferredRegister.createBlocks(Mono.MOD_ID);
    static final DeferredBlock<MonoPortalBlock> PORTAL = BLOCKS.register("portal", MonoPortalBlock::new);

    public MonoNeoForge(IEventBus modBus) {
        BLOCKS.register(modBus);
        Mono.portal = PORTAL::get;

        NeoForge.EVENT_BUS.addListener((PlayerEvent.PlayerLoggedInEvent e) -> {
            if (e.getEntity() instanceof ServerPlayer p) Lobby.onPlayerJoin(p);
        });
        NeoForge.EVENT_BUS.addListener((RegisterCommandsEvent e) -> Lobby.registerCommands(e.getDispatcher()));
        NeoForge.EVENT_BUS.addListener((BlockEvent.BreakEvent e) -> {
            if (e.getLevel() instanceof Level l && !Lobby.mayEdit(e.getPlayer(), l)) e.setCanceled(true);
        });
        NeoForge.EVENT_BUS.addListener((PlayerInteractEvent.RightClickBlock e) -> {
            Player p = e.getEntity();
            if (!Lobby.mayEdit(p, e.getLevel())) e.setCanceled(true);
        });
    }
}
