package com.mono.mixin;

import com.mojang.authlib.GameProfile;
import com.mono.SkinCache;
import net.minecraft.client.multiplayer.PlayerInfo;
import net.minecraft.client.resources.PlayerSkin;
import org.spongepowered.asm.mixin.Mixin;
import org.spongepowered.asm.mixin.Shadow;
import org.spongepowered.asm.mixin.injection.At;
import org.spongepowered.asm.mixin.injection.Inject;
import org.spongepowered.asm.mixin.injection.callback.CallbackInfoReturnable;

/** Players who made a skin in MCserver wear it: on their body, their hand and in the player list. */
@Mixin(PlayerInfo.class)
public abstract class PlayerInfoMixin {
    @Shadow public abstract GameProfile getProfile();

    @Inject(method = "getSkin", at = @At("RETURN"), cancellable = true)
    private void mono$customSkin(CallbackInfoReturnable<PlayerSkin> cir) {
        PlayerSkin custom = SkinCache.apply(getProfile().getName(), cir.getReturnValue());
        if (custom != null) cir.setReturnValue(custom);
    }
}
