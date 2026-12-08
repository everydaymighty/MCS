package com.mono;

import com.mojang.brigadier.CommandDispatcher;
import net.minecraft.commands.CommandSourceStack;
import net.minecraft.commands.Commands;
import net.minecraft.core.BlockPos;
import net.minecraft.core.HolderLookup;
import net.minecraft.nbt.CompoundTag;
import net.minecraft.nbt.ListTag;
import net.minecraft.nbt.StringTag;
import net.minecraft.nbt.Tag;
import net.minecraft.network.chat.Component;
import net.minecraft.server.MinecraftServer;
import net.minecraft.server.TickTask;
import net.minecraft.server.level.ServerLevel;
import net.minecraft.server.level.ServerPlayer;
import net.minecraft.world.entity.player.Player;
import net.minecraft.world.level.Level;
import net.minecraft.world.level.block.Blocks;
import net.minecraft.world.level.block.state.BlockState;
import net.minecraft.world.level.levelgen.Heightmap;
import net.minecraft.world.level.saveddata.SavedData;

import java.util.HashSet;
import java.util.Set;
import java.util.UUID;

/**
 * The white start room. First-time players arrive here; the portal on the north
 * wall takes them to the normal world spawn. "/mono lobby" comes back.
 *
 * The room is built in the mono:lobby dimension (an empty void) the first time
 * anyone is sent there: a 17x8x17 white box, fully lit, with a 3x4 portal.
 */
public final class Lobby {
    private Lobby() {}

    // Room interior: x and z from -R to R, floor at FLOOR (walk on FLOOR+1), HEIGHT blocks tall.
    static final int R = 8, FLOOR = 63, HEIGHT = 8;
    static final BlockPos PORTAL_CENTER = new BlockPos(0, FLOOR + 1, -R - 1);
    private static final Set<UUID> pending = new HashSet<>();

    // ------------------------------------------------------------------ events (called by each loader)

    /** On login: first time on this server → into the start room. */
    public static void onPlayerJoin(ServerPlayer player) {
        Seen seen = Seen.get(player.server);
        if (seen.players.add(player.getUUID().toString())) {
            seen.setDirty();
            later(player.server, () -> sendToLobby(player));
        }
    }

    /** Only creative players may change the start room. */
    public static boolean mayEdit(Player player, Level level) {
        return !level.dimension().equals(Mono.LOBBY) || player.isCreative();
    }

    public static void registerCommands(CommandDispatcher<CommandSourceStack> d) {
        d.register(Commands.literal("mono")
                .then(Commands.literal("lobby").executes(c -> {
                    sendToLobby(c.getSource().getPlayerOrException());
                    return 1;
                }))
                .then(Commands.literal("spawn").executes(c -> {
                    ServerPlayer p = c.getSource().getPlayerOrException();
                    if (!p.level().dimension().equals(Mono.LOBBY)) {
                        c.getSource().sendFailure(Component.literal("Use this from the start room."));
                        return 0;
                    }
                    sendToWorld(p);
                    return 1;
                })));
    }

    // ------------------------------------------------------------------ teleports

    public static void sendToLobby(ServerPlayer player) {
        ServerLevel lobby = player.server.getLevel(Mono.LOBBY);
        if (lobby == null) { Mono.LOG.error("The mono:lobby dimension is missing; is the Mono datapack disabled?"); return; }
        ensureBuilt(lobby);
        player.teleportTo(lobby, 0.5, FLOOR + 1, R - 3.5, 180.0F, 0.0F);
    }

    /** To the overworld's spawn, on top of the ground. Deferred: this runs from inside block collision. */
    public static void sendToWorld(ServerPlayer player) {
        if (!pending.add(player.getUUID())) return;
        later(player.server, () -> {
            pending.remove(player.getUUID());
            if (player.isRemoved() || !player.level().dimension().equals(Mono.LOBBY)) return;
            ServerLevel world = player.server.overworld();
            BlockPos spawn = world.getSharedSpawnPos();
            world.getChunk(spawn.getX() >> 4, spawn.getZ() >> 4);   // load it so the height is real
            int y = world.getHeight(Heightmap.Types.MOTION_BLOCKING_NO_LEAVES, spawn.getX(), spawn.getZ());
            player.teleportTo(world, spawn.getX() + 0.5, y, spawn.getZ() + 0.5, world.getSharedSpawnAngle(), 0.0F);
        });
    }

    private static void later(MinecraftServer server, Runnable r) {
        server.tell(new TickTask(server.getTickCount() + 1, r));
    }

    // ------------------------------------------------------------------ the room

    static void ensureBuilt(ServerLevel lobby) {
        if (lobby.getBlockState(PORTAL_CENTER).is(Mono.portal.get())) return;
        BlockState wall = Blocks.WHITE_CONCRETE.defaultBlockState();
        BlockState air = Blocks.AIR.defaultBlockState();
        int top = FLOOR + HEIGHT + 1;
        for (int x = -R - 2; x <= R + 2; x++)
            for (int z = -R - 2; z <= R + 2; z++)
                for (int y = FLOOR; y <= top; y++) {
                    boolean inside = Math.abs(x) <= R && Math.abs(z) <= R && y > FLOOR && y < top;
                    boolean shell = Math.abs(x) <= R + 1 && Math.abs(z) <= R + 2;
                    lobby.setBlock(new BlockPos(x, y, z), inside ? air : shell ? wall : air, 2);
                }
        // Portal: 3 wide, 4 tall, set into the north wall.
        for (int x = -1; x <= 1; x++)
            for (int y = 0; y < 4; y++)
                lobby.setBlock(PORTAL_CENTER.offset(x, y, 0), Mono.portal.get().defaultBlockState(), 2);
        lobby.setDefaultSpawnPos(new BlockPos(0, FLOOR + 1, R - 4), 180.0F);
        Mono.LOG.info("Built the Mono start room");
    }

    // ------------------------------------------------------------------ who has been here

    /** Players who have joined this world before, saved with the world. */
    static final class Seen extends SavedData {
        final Set<String> players = new HashSet<>();

        static Seen get(MinecraftServer server) {
            return server.overworld().getDataStorage().computeIfAbsent(
                    new SavedData.Factory<>(Seen::new, Seen::load, null), "mono_seen");
        }

        static Seen load(CompoundTag tag, HolderLookup.Provider lookup) {
            Seen s = new Seen();
            for (Tag t : tag.getList("players", Tag.TAG_STRING)) s.players.add(t.getAsString());
            return s;
        }

        @Override
        public CompoundTag save(CompoundTag tag, HolderLookup.Provider lookup) {
            ListTag list = new ListTag();
            for (String p : players) list.add(StringTag.valueOf(p));
            tag.put("players", list);
            return tag;
        }
    }
}
