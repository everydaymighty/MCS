package com.mono.neoforge;

import com.mono.HostHud;
import com.mono.MonoClient;
import net.neoforged.neoforge.client.event.RenderGuiEvent;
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
@Mod(value = MonoClient.MOD_ID, dist = Dist.CLIENT)
public final class MonoNeoForgeClient {
    public MonoNeoForgeClient(IEventBus modBus) {
        modBus.addListener((RegisterKeyMappingsEvent e) -> { e.register(MonoClient.FRIENDS_KEY); e.register(HostHud.TOGGLE_KEY); });
        modBus.addListener((FMLClientSetupEvent e) -> MonoClient.init());
        NeoForge.EVENT_BUS.addListener((ClientTickEvent.Post e) -> MonoClient.onClientTick(Minecraft.getInstance()));
        NeoForge.EVENT_BUS.addListener((ScreenEvent.Init.Post e) -> MonoClient.onScreenInit(e.getScreen(), e::addListener));
        NeoForge.EVENT_BUS.addListener((RenderGuiEvent.Post e) -> HostHud.render(e.getGuiGraphics()));
    }
}
