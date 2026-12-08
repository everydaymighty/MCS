package com.mcserver.link.neoforge;

import com.mcserver.link.LinkMod;
import net.minecraft.client.Minecraft;
import net.neoforged.api.distmarker.Dist;
import net.neoforged.bus.api.IEventBus;
import net.neoforged.fml.common.Mod;
import net.neoforged.fml.event.lifecycle.FMLClientSetupEvent;
import net.neoforged.neoforge.client.event.ClientTickEvent;
import net.neoforged.neoforge.client.event.RegisterKeyMappingsEvent;
import net.neoforged.neoforge.client.event.ScreenEvent;
import net.neoforged.neoforge.common.NeoForge;

/** NeoForge entry point: wires loader events to the shared code. Client only. */
@Mod(value = LinkMod.MOD_ID, dist = Dist.CLIENT)
public final class McserverLinkNeoForge {
    public McserverLinkNeoForge(IEventBus modBus) {
        modBus.addListener((RegisterKeyMappingsEvent e) -> e.register(LinkMod.FRIENDS_KEY));
        modBus.addListener((FMLClientSetupEvent e) -> LinkMod.init());
        NeoForge.EVENT_BUS.addListener((ClientTickEvent.Post e) -> LinkMod.onClientTick(Minecraft.getInstance()));
        NeoForge.EVENT_BUS.addListener((ScreenEvent.Init.Post e) -> LinkMod.onScreenInit(e.getScreen(), e::addListener));
    }
}
