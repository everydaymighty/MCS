package com.mono;

import com.google.gson.JsonElement;
import com.google.gson.JsonObject;
import com.google.gson.JsonParser;
import com.mojang.blaze3d.platform.NativeImage;
import net.minecraft.client.Minecraft;
import net.minecraft.client.renderer.texture.DynamicTexture;
import net.minecraft.client.resources.PlayerSkin;
import net.minecraft.resources.ResourceLocation;

import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.security.MessageDigest;
import java.util.HashMap;
import java.util.HashSet;
import java.util.HexFormat;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.ConcurrentHashMap;

/**
 * The skins made in MCserver, mine and my friends', by Minecraft name. MCserver already swaps
 * them between friends; this reads them from it (GET /v2/skins and /v2/skins/&lt;name&gt;).
 * {@link #sync()} runs on the link's poll thread, textures are made on the render thread, and
 * {@link #apply} (called every frame, per player) only looks in a map.
 */
public final class SkinCache {
    static final int MAX_PNG = 64 * 1024;   // same limit as MCserver's
    private static final long RETRY_MS = 60_000;

    private record Wanted(String hash, boolean slim) {}
    private record Skin(ResourceLocation texture, PlayerSkin.Model model) {}

    private static volatile Map<String, Skin> byName = Map.of();                     // lower-case name → skin
    private static final Map<String, ResourceLocation> loaded = new ConcurrentHashMap<>();   // hash → texture
    private static final Map<String, Long> failed = new HashMap<>();                 // poll thread only
    private static Map<String, Wanted> last = Map.of();                              // poll thread only

    private SkinCache() {}

    /** This player's MCserver skin over the one they'd have otherwise (cape and elytra stay), or null when they have none. */
    public static PlayerSkin apply(String name, PlayerSkin normal) {
        Map<String, Skin> skins = byName;
        if (skins.isEmpty() || name == null || normal == null) return null;
        Skin s = skins.get(key(name));
        return s == null ? null : new PlayerSkin(s.texture, null, normal.capeTexture(), normal.elytraTexture(), s.model, normal.secure());
    }

    private static String key(String name) { return name.toLowerCase(Locale.ROOT); }

    /** Ask MCserver who has a custom skin and fetch the new ones. An older MCserver (no /v2/skins) changes nothing. */
    static void sync() {
        Map<String, Wanted> want;
        try {
            byte[] body = LinkClient.get().getBytes("/v2/skins");
            if (body == null) return;
            want = parse(new String(body, java.nio.charset.StandardCharsets.UTF_8));
        } catch (Exception e) {
            return;
        }

        Map<String, NativeImage> fresh = new HashMap<>();
        long now = System.currentTimeMillis();
        for (Map.Entry<String, Wanted> e : want.entrySet()) {
            String hash = e.getValue().hash;
            if (loaded.containsKey(hash) || fresh.containsKey(hash)) continue;
            Long at = failed.get(hash);
            if (at != null && now - at < RETRY_MS) continue;
            try {
                byte[] png = LinkClient.get().getBytes("/v2/skins/" + e.getKey());
                if (png == null || png.length > MAX_PNG || !sha1(png).equals(hash)) throw new IOException("not the skin MCserver announced");
                fresh.put(hash, decode(png));
                failed.remove(hash);
            } catch (Exception ex) {
                failed.put(hash, now);
                Mono.LOG.warn("Couldn't load {}'s skin: {}", e.getKey(), ex.toString());
            }
        }
        if (fresh.isEmpty() && want.equals(last)) return;
        last = want;
        Minecraft.getInstance().execute(() -> show(want, fresh));
    }

    /** Render thread: make the new textures, switch to the new list, drop the textures nobody wears any more. */
    private static void show(Map<String, Wanted> want, Map<String, NativeImage> fresh) {
        var textures = Minecraft.getInstance().getTextureManager();
        fresh.forEach((hash, image) -> {
            if (loaded.containsKey(hash)) { image.close(); return; }
            ResourceLocation id = Mono.id("skins/" + hash);
            textures.register(id, new DynamicTexture(image));
            loaded.put(hash, id);
        });

        Map<String, Skin> next = new HashMap<>();
        Set<String> worn = new HashSet<>();
        want.forEach((name, w) -> {
            worn.add(w.hash);
            ResourceLocation id = loaded.get(w.hash);
            if (id != null) next.put(name, new Skin(id, w.slim ? PlayerSkin.Model.SLIM : PlayerSkin.Model.WIDE));
        });
        byName = Map.copyOf(next);

        for (String hash : Set.copyOf(loaded.keySet())) {
            if (!worn.contains(hash)) textures.release(loaded.remove(hash));
        }
    }

    private static Map<String, Wanted> parse(String json) {
        Map<String, Wanted> out = new HashMap<>();
        JsonObject skins = JsonParser.parseString(json).getAsJsonObject().getAsJsonObject("skins");
        if (skins == null) return out;
        for (Map.Entry<String, JsonElement> e : skins.entrySet()) {
            JsonObject o = e.getValue().getAsJsonObject();
            String hash = o.get("hash").getAsString();
            if (!e.getKey().matches("[A-Za-z0-9_]{1,16}") || !hash.matches("[a-f0-9]{40}")) continue;
            out.put(key(e.getKey()), new Wanted(hash, o.has("slim") && o.get("slim").getAsBoolean()));
        }
        return out;
    }

    private static String sha1(byte[] data) throws Exception {
        return HexFormat.of().formatHex(MessageDigest.getInstance("SHA-1").digest(data));
    }

    /** A 64x64 skin image, treated the way the game treats downloaded skins (old 64x32 ones are converted). */
    private static NativeImage decode(byte[] png) throws IOException {
        NativeImage in = NativeImage.read(new ByteArrayInputStream(png));
        int h = in.getHeight();
        if (in.getWidth() != 64 || (h != 64 && h != 32)) { in.close(); throw new IOException("not a 64x64 skin"); }
        if (h == 64) { opaqueBase(in); return in; }

        NativeImage img = new NativeImage(64, 64, true);
        img.copyFrom(in);
        in.close();
        img.fillRect(0, 32, 64, 32, 0);
        // The left leg and arm are mirror copies of the right ones.
        img.copyRect(4, 16, 16, 32, 4, 4, true, false);
        img.copyRect(8, 16, 16, 32, 4, 4, true, false);
        img.copyRect(0, 20, 24, 32, 4, 12, true, false);
        img.copyRect(4, 20, 16, 32, 4, 12, true, false);
        img.copyRect(8, 20, 8, 32, 4, 12, true, false);
        img.copyRect(12, 20, 16, 32, 4, 12, true, false);
        img.copyRect(44, 16, -8, 32, 4, 4, true, false);
        img.copyRect(48, 16, -8, 32, 4, 4, true, false);
        img.copyRect(40, 20, 0, 32, 4, 12, true, false);
        img.copyRect(44, 20, -8, 32, 4, 12, true, false);
        img.copyRect(48, 20, -16, 32, 4, 12, true, false);
        img.copyRect(52, 20, -8, 32, 4, 12, true, false);
        opaqueBase(img);
        clearSolidHat(img);
        return img;
    }

    /** The base layer has no see-through pixels, so nobody can be invisible. */
    private static void opaqueBase(NativeImage img) {
        opaque(img, 0, 0, 32, 16);
        opaque(img, 0, 16, 64, 32);
        opaque(img, 16, 48, 48, 64);
    }

    private static void opaque(NativeImage img, int x0, int y0, int x1, int y1) {
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++) img.setPixelRGBA(x, y, img.getPixelRGBA(x, y) | 0xFF000000);
    }

    /** An old skin whose hat has no clear pixel at all was never meant to show it. */
    private static void clearSolidHat(NativeImage img) {
        for (int y = 0; y < 32; y++)
            for (int x = 32; x < 64; x++) if ((img.getPixelRGBA(x, y) >>> 24) < 128) return;
        for (int y = 0; y < 32; y++)
            for (int x = 32; x < 64; x++) img.setPixelRGBA(x, y, img.getPixelRGBA(x, y) & 0x00FFFFFF);
    }
}
