package com.mono;

import com.google.gson.Gson;
import com.google.gson.JsonObject;
import com.google.gson.JsonParser;

import java.net.URI;
import java.net.http.HttpClient;
import java.net.http.HttpRequest;
import java.net.http.HttpResponse;
import java.nio.file.Files;
import java.nio.file.Path;
import java.time.Duration;
import java.util.concurrent.CompletableFuture;
import java.util.function.Consumer;

/**
 * Talks to MCserver's local link (http://127.0.0.1:25583) from a background thread.
 * Polls the status every few seconds; the UI reads {@link #status()} and never blocks.
 */
public final class LinkClient {
    public static final int PORT = 25583;
    static final String BASE = "http://127.0.0.1:" + PORT;
    static final Gson GSON = new Gson();

    private static final LinkClient INSTANCE = new LinkClient();
    public static LinkClient get() { return INSTANCE; }

    private final HttpClient http = HttpClient.newBuilder()
            .connectTimeout(Duration.ofSeconds(2))
            .version(HttpClient.Version.HTTP_1_1)
            .build();

    private volatile LinkStatus status;          // null until the first answer
    private volatile boolean reachable;
    private volatile long lastChange;
    private volatile Consumer<LinkStatus> onUpdate = s -> {};
    private Thread poller;

    private LinkClient() {}

    public LinkStatus status() { return status; }
    /** True when MCserver answered the last poll. */
    public boolean reachable() { return reachable; }
    public long lastChange() { return lastChange; }
    public void onUpdate(Consumer<LinkStatus> c) { onUpdate = c; }

    public synchronized void start() {
        if (poller != null) return;
        poller = new Thread(this::pollLoop, "Mono poller");
        poller.setDaemon(true);
        poller.start();
    }

    /** Ask for a fresh status right away (e.g. when the Friends screen opens). */
    public void refreshSoon() {
        synchronized (wake) { wake.notifyAll(); }
    }

    private final Object wake = new Object();

    private void pollLoop() {
        while (true) {
            poll();
            if (reachable) SkinCache.sync();
            synchronized (wake) {
                try { wake.wait(reachable ? 3000 : 6000); } catch (InterruptedException e) { return; }
            }
        }
    }

    private void poll() {
        try {
            HttpResponse<String> r = http.send(base("/v1/status").GET().build(), HttpResponse.BodyHandlers.ofString());
            if (r.statusCode() != 200) throw new IllegalStateException("HTTP " + r.statusCode());
            LinkStatus s = GSON.fromJson(r.body(), LinkStatus.class);
            s.normalize();
            status = s;
            reachable = true;
        } catch (Exception e) {
            reachable = false;
        }
        lastChange = System.currentTimeMillis();
        try { onUpdate.accept(reachable ? status : null); } catch (Exception e) { MonoClient.LOG.warn("Link update failed", e); }
    }

    private static HttpRequest.Builder base(String path) {
        return HttpRequest.newBuilder(URI.create(BASE + path))
                .timeout(Duration.ofSeconds(10))
                .header("X-MCserver-Link", "1");
    }

    /** GET something from MCserver; null when it doesn't have it. Blocks, so only for background threads. */
    byte[] getBytes(String path) throws Exception {
        HttpResponse<byte[]> r = http.send(base(path).GET().build(), HttpResponse.BodyHandlers.ofByteArray());
        return r.statusCode() == 200 ? r.body() : null;
    }

    /** Result of an action: ok, or a reason to show the player. */
    public record Result(boolean ok, String message) {}

    /** POST a small JSON body; completes on a background thread with MCserver's answer. */
    public CompletableFuture<Result> post(String path, JsonObject body) {
        HttpRequest req = base(path)
                .timeout(Duration.ofSeconds(30))
                .header("Content-Type", "application/json")
                .POST(HttpRequest.BodyPublishers.ofString(body.toString()))
                .build();
        return http.sendAsync(req, HttpResponse.BodyHandlers.ofString())
                .thenApply(r -> {
                    String msg = null;
                    boolean ok = r.statusCode() == 200;
                    try {
                        JsonObject o = JsonParser.parseString(r.body()).getAsJsonObject();
                        if (o.has("ok")) ok = o.get("ok").getAsBoolean();
                        if (o.has("message") && !o.get("message").isJsonNull()) msg = o.get("message").getAsString();
                    } catch (Exception ignored) {}
                    refreshSoon();
                    return new Result(ok, msg);
                })
                .exceptionally(e -> new Result(false, "MCserver isn't open on this PC."));
    }

    public CompletableFuture<Result> host(String slug) {
        JsonObject o = new JsonObject();
        o.addProperty("slug", slug);
        return post("/v1/host", o);
    }

    public CompletableFuture<Result> invite(String friendIp) {
        JsonObject o = new JsonObject();
        o.addProperty("ip", friendIp);
        return post("/v1/invite", o);
    }

    public CompletableFuture<Result> dismissInvite(String id) {
        JsonObject o = new JsonObject();
        o.addProperty("id", id);
        return post("/v1/invite/dismiss", o);
    }

    public CompletableFuture<Result> handOff(String friendIp) {
        JsonObject o = new JsonObject();
        o.addProperty("ip", friendIp);
        return post("/v1/handoff", o);
    }

    /**
     * The MCserver pack this game folder was set up with (MCserver writes
     * mcserver-pack.json when it puts a pack's mods into a launcher instance).
     */
    public static String packSlugOf(Path gameDir) {
        try {
            Path marker = gameDir.resolve("mcserver-pack.json");
            if (!Files.isRegularFile(marker)) return null;
            JsonObject o = JsonParser.parseString(Files.readString(marker)).getAsJsonObject();
            return o.has("slug") ? o.get("slug").getAsString() : null;
        } catch (Exception e) {
            return null;
        }
    }
}
