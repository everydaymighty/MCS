package com.mcserver.link.fabric;

import com.mcserver.link.LinkMod;
import net.fabricmc.api.ClientModInitializer;
import net.fabricmc.fabric.api.client.event.lifecycle.v1.ClientTickEvents;
import net.fabricmc.fabric.api.client.keybinding.v1.KeyBindingHelper;
import net.fabricmc.fabric.api.client.screen.v1.ScreenEvents;
import net.fabricmc.fabric.api.client.screen.v1.Screens;

/** Fabric (and Quilt) entry point: wires Fabric API events to the shared code. Client only. */
public final class McserverLinkFabric implements ClientModInitializer {
    @Override
    public void onInitializeClient() {
        KeyBindingHelper.registerKeyBinding(LinkMod.FRIENDS_KEY);
        ClientTickEvents.END_CLIENT_TICK.register(LinkMod::onClientTick);
        ScreenEvents.AFTER_INIT.register((client, screen, w, h) ->
                LinkMod.onScreenInit(screen, widget -> Screens.getButtons(screen).add(widget)));
        LinkMod.init();
    }
}
