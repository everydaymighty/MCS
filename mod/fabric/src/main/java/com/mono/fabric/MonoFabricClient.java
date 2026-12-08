package com.mono.fabric;

import com.mono.HostHud;
import com.mono.MonoClient;
import net.fabricmc.fabric.api.client.rendering.v1.HudRenderCallback;
import net.fabricmc.api.ClientModInitializer;
import net.fabricmc.fabric.api.client.event.lifecycle.v1.ClientTickEvents;
import net.fabricmc.fabric.api.client.keybinding.v1.KeyBindingHelper;
import net.fabricmc.fabric.api.client.screen.v1.ScreenEvents;
import net.fabricmc.fabric.api.client.screen.v1.Screens;

/** Fabric (and Quilt) entry point: wires Fabric API events to the shared code. Client only. */
public final class MonoFabricClient implements ClientModInitializer {
    @Override
    public void onInitializeClient() {
        KeyBindingHelper.registerKeyBinding(MonoClient.FRIENDS_KEY);
        KeyBindingHelper.registerKeyBinding(HostHud.TOGGLE_KEY);
        HudRenderCallback.EVENT.register((g, delta) -> HostHud.render(g));
        ClientTickEvents.END_CLIENT_TICK.register(MonoClient::onClientTick);
        ScreenEvents.AFTER_INIT.register((client, screen, w, h) ->
                MonoClient.onScreenInit(screen, widget -> Screens.getButtons(screen).add(widget)));
        MonoClient.init();
    }
}
