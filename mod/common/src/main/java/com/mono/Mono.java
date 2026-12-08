package com.mono;

import net.minecraft.core.registries.Registries;
import net.minecraft.resources.ResourceKey;
import net.minecraft.resources.ResourceLocation;
import net.minecraft.world.level.Level;
import net.minecraft.world.level.block.Block;
import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

import java.util.function.Supplier;

/** Shared constants and the things each loader registers for the server side. */
public final class Mono {
    public static final String MOD_ID = "mono";
    public static final Logger LOG = LoggerFactory.getLogger("Mono");

    /** The white start room. Defined by data/mono/dimension/lobby.json. */
    public static final ResourceKey<Level> LOBBY = ResourceKey.create(Registries.DIMENSION, id("lobby"));

    /** The portal block, set by the loader once it is registered. */
    public static Supplier<Block> portal = () -> { throw new IllegalStateException("Mono portal not registered yet"); };

    private Mono() {}

    public static ResourceLocation id(String path) { return ResourceLocation.fromNamespaceAndPath(MOD_ID, path); }
}
