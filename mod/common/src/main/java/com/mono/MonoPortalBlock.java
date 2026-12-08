package com.mono;

import net.minecraft.core.BlockPos;
import net.minecraft.server.level.ServerPlayer;
import net.minecraft.world.entity.Entity;
import net.minecraft.world.level.Level;
import net.minecraft.world.level.block.Block;
import net.minecraft.world.level.block.SoundType;
import net.minecraft.world.level.block.state.BlockState;
import net.minecraft.world.level.material.MapColor;
import net.minecraft.world.level.material.PushReaction;

/** The start room's portal: walk into it and you go to the world spawn. Can't be broken or moved. */
public class MonoPortalBlock extends Block {
    public MonoPortalBlock() {
        super(Properties.of()
                .mapColor(MapColor.COLOR_PURPLE)
                .noCollission()
                .strength(-1.0F, 3_600_000.0F)
                .lightLevel(s -> 15)
                .sound(SoundType.GLASS)
                .noLootTable()
                .pushReaction(PushReaction.BLOCK));
    }

    @Override
    protected void entityInside(BlockState state, Level level, BlockPos pos, Entity entity) {
        if (!level.isClientSide && entity instanceof ServerPlayer player) Lobby.sendToWorld(player);
    }
}
