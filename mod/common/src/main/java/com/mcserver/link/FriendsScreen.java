package com.mcserver.link;

import net.minecraft.ChatFormatting;
import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.GuiGraphics;
import net.minecraft.client.gui.components.Button;
import net.minecraft.client.gui.screens.ConfirmScreen;
import net.minecraft.client.gui.screens.Screen;
import net.minecraft.network.chat.CommonComponents;
import net.minecraft.network.chat.Component;

import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.CompletableFuture;

/** The Friends screen: who's online, who's hosting, invites, and the buttons to act on them. */
public class FriendsScreen extends Screen {
    private static final int ROW_H = 24;

    private final Screen parent;
    private boolean dirty;
    private int scroll;
    private int maxScroll;
    private Component message;
    private int messageColor = 0xFFFFFF;

    private record Row(int y, int dot, Component title, Component sub) {}
    private final List<Row> rows = new ArrayList<>();
    private int listTop, listBottom, left, right;

    public FriendsScreen(Screen parent) {
        super(Component.translatable("mcserverlink.title"));
        this.parent = parent;
        LinkClient.get().refreshSoon();
    }

    /** Called on the render thread when a new status arrives. */
    void statusChanged() { dirty = true; }

    @Override
    public void tick() {
        if (dirty) { dirty = false; rebuildWidgets(); }
    }

    @Override
    protected void init() {
        rows.clear();
        int pw = Math.min(380, width - 20);
        left = (width - pw) / 2;
        right = left + pw;
        listTop = 40;
        listBottom = height - 46;

        addRenderableWidget(Button.builder(CommonComponents.GUI_DONE, b -> onClose())
                .bounds(width / 2 - 100, height - 26, 200, 20).build());

        LinkClient link = LinkClient.get();
        LinkStatus s = link.status();
        if (!link.reachable() || s == null) return;

        // Build the rows top to bottom, then place them shifted by the scroll offset.
        List<Runnable> placers = new ArrayList<>();
        int[] y = {0};

        // --- host bar
        LinkStatus.Host h = s.host;
        if (h != null) {
            Component who = h.you ? Component.translatable("mcserverlink.host.you", nz(h.packTitle))
                    : Component.translatable("mcserverlink.host.friend", h.name, nz(h.packTitle));
            Component sub = !h.ready ? Component.translatable("mcserverlink.host.starting")
                    : Component.translatable("mcserverlink.host.players", h.players.size());
            addRow(y, 0xFF55FF55, who, sub, placers, ry -> {
                boolean on = Joiner.isOn(h.address);
                Button b = Button.builder(Component.translatable(on ? "mcserverlink.button.playing" : "mcserverlink.button.join"),
                        x -> Joiner.join(h.address, h.packTitle)).bounds(right - 62, ry + 2, 60, 20).build();
                b.active = h.ready && !on && h.address != null;
                addRenderableWidget(b);
            });
        } else {
            String slug = LinkClient.packSlugOf(Minecraft.getInstance().gameDirectory.toPath());
            boolean known = slug != null && s.packs.stream().anyMatch(p -> slug.equals(p.slug));
            Component sub = known ? Component.translatable("mcserverlink.host.can_host", nz(s.packTitle(slug)))
                    : Component.translatable("mcserverlink.host.unknown_pack");
            addRow(y, 0xFF888888, Component.translatable("mcserverlink.host.nobody"), sub, placers, ry -> {
                if (!known) return;
                Button b = Button.builder(Component.translatable(LinkMod.joinOwnServerWhenReady ? "mcserverlink.button.starting" : "mcserverlink.button.host"),
                        x -> act(link.host(slug), ok -> {
                            LinkMod.joinOwnServerWhenReady = true;
                            say(Component.translatable("mcserverlink.msg.hosting"), 0xFF55FF55);
                        })).bounds(right - 62, ry + 2, 60, 20).build();
                b.active = !LinkMod.joinOwnServerWhenReady;
                addRenderableWidget(b);
            });
        }

        // --- invites
        for (LinkStatus.Invite inv : s.invites) {
            addRow(y, 0xFFFFAA00, Component.translatable("mcserverlink.invite.title", inv.from),
                    Component.literal(nz(inv.packTitle)), placers, ry -> {
                        addRenderableWidget(Button.builder(Component.translatable("mcserverlink.button.join"), x -> {
                            link.dismissInvite(inv.id);
                            Joiner.join(inv.address, inv.packTitle);
                        }).bounds(right - 86, ry + 2, 60, 20).build());
                        addRenderableWidget(Button.builder(Component.literal("✕"), x -> act(link.dismissInvite(inv.id), ok -> {}))
                                .bounds(right - 22, ry + 2, 20, 20).build());
                    });
        }

        // --- friends
        if (s.friends.isEmpty()) {
            addRow(y, 0xFF888888, Component.translatable("mcserverlink.friends.none"),
                    Component.translatable("mcserverlink.friends.none_sub"), placers, ry -> {});
        }
        for (LinkStatus.Friend f : s.friends) {
            Component sub = Component.literal(nz(f.activity));
            addRow(y, dotFor(f), Component.literal(f.label()), sub, placers, ry -> {
                int bx = right - 62;
                boolean canInvite = h != null && f.hasApp && f.ip != null && !f.isHost
                        && (f.mcName == null || h.players.stream().noneMatch(p -> p.equalsIgnoreCase(f.mcName)));
                if (canInvite) {
                    addRenderableWidget(Button.builder(Component.translatable("mcserverlink.button.invite"),
                            x -> act(link.invite(f.ip), ok -> say(Component.translatable("mcserverlink.msg.invited", f.label()), 0xFF55FF55)))
                            .bounds(bx, ry + 2, 60, 20).build());
                    bx -= 64;
                }
                if (h != null && h.you && f.hasApp && f.ip != null) {
                    addRenderableWidget(Button.builder(Component.translatable("mcserverlink.button.pass_host"), x -> confirmHandOff(f))
                            .bounds(bx, ry + 2, 60, 20).build());
                }
            });
        }

        int total = y[0];
        maxScroll = Math.max(0, total - (listBottom - listTop));
        scroll = Math.min(scroll, maxScroll);
        for (Runnable r : placers) r.run();
    }

    private interface RowButtons { void place(int rowY); }

    private void addRow(int[] y, int dot, Component title, Component sub, List<Runnable> placers, RowButtons buttons) {
        int rel = y[0];
        y[0] += ROW_H;
        placers.add(() -> {
            int ry = listTop + rel - scroll;
            if (ry < listTop || ry + ROW_H > listBottom) return;   // off screen: no row, no buttons
            rows.add(new Row(ry, dot, title, sub));
            buttons.place(ry);
        });
    }

    private void confirmHandOff(LinkStatus.Friend f) {
        Minecraft mc = Minecraft.getInstance();
        mc.setScreen(new ConfirmScreen(yes -> {
            mc.setScreen(this);
            if (yes) act(LinkClient.get().handOff(f.ip), ok -> say(Component.translatable("mcserverlink.msg.passed", f.label()), 0xFF55FF55));
        }, Component.translatable("mcserverlink.confirm.pass_title", f.label()),
                Component.translatable("mcserverlink.confirm.pass_body", f.label())));
    }

    private void act(CompletableFuture<LinkClient.Result> f, java.util.function.Consumer<LinkClient.Result> onOk) {
        say(Component.translatable("mcserverlink.msg.working"), 0xFFAAAAAA);
        f.thenAccept(r -> Minecraft.getInstance().execute(() -> {
            if (r.ok()) {
                message = null;
                onOk.accept(r);
            } else {
                say(Component.literal(r.message() == null ? "MCserver said no." : r.message()), 0xFFFF5555);
            }
            dirty = true;
        }));
    }

    private void say(Component c, int color) { message = c; messageColor = color; }

    private static int dotFor(LinkStatus.Friend f) {
        if (f.kind == null) return 0xFF888888;
        return switch (f.kind) {
            case "Hosting" -> 0xFF55FF55;
            case "Playing", "InGame" -> 0xFF55AAFF;
            case "Online" -> 0xFF55FF55;
            case "NoApp" -> 0xFFFFAA00;
            default -> 0xFF555555;
        };
    }

    private static String nz(String s) { return s == null ? "" : s; }

    @Override
    public boolean mouseScrolled(double mx, double my, double sx, double sy) {
        if (maxScroll > 0) {
            int next = Math.max(0, Math.min(maxScroll, scroll - (int) (sy * ROW_H)));
            if (next != scroll) { scroll = next; rebuildWidgets(); }
            return true;
        }
        return super.mouseScrolled(mx, my, sx, sy);
    }

    @Override
    public void render(GuiGraphics g, int mouseX, int mouseY, float partialTick) {
        super.render(g, mouseX, mouseY, partialTick);
        g.drawCenteredString(font, title, width / 2, 10, 0xFFFFFF);

        LinkClient link = LinkClient.get();
        LinkStatus s = link.status();
        if (!link.reachable() || s == null) {
            g.drawCenteredString(font, Component.translatable("mcserverlink.offline.title"), width / 2, height / 2 - 16, 0xFFFF5555);
            g.drawCenteredString(font, Component.translatable("mcserverlink.offline.body"), width / 2, height / 2, 0xFFAAAAAA);
            return;
        }
        Component me = s.me != null && s.me.mcName != null
                ? Component.translatable(s.me.tailscale ? "mcserverlink.me" : "mcserverlink.me_no_tailscale", s.me.mcName)
                : Component.translatable("mcserverlink.me_unknown");
        g.drawCenteredString(font, me, width / 2, 24, s.me != null && s.me.tailscale ? 0xFFAAAAAA : 0xFFFFAA00);

        for (Row r : rows) {
            g.fill(left, r.y + 1, right, r.y + ROW_H - 1, 0x40000000);
            g.fill(left + 6, r.y + 9, left + 12, r.y + 15, r.dot);
            int textRight = right - 130;
            g.drawString(font, font.plainSubstrByWidth(r.title.getString(), textRight - left - 18), left + 18, r.y + 3, 0xFFFFFF);
            g.drawString(font, font.plainSubstrByWidth(r.sub.getString(), textRight - left - 18), left + 18, r.y + 13, 0xFFAAAAAA);
        }
        if (maxScroll > 0) {
            int track = listBottom - listTop;
            int bar = Math.max(12, track * track / (track + maxScroll));
            int by = listTop + (track - bar) * scroll / maxScroll;
            g.fill(right + 2, by, right + 4, by + bar, 0x80FFFFFF);
        }
        if (message != null) g.drawCenteredString(font, message, width / 2, height - 40, messageColor);
    }

    @Override
    public void onClose() { minecraft.setScreen(parent); }

    @Override
    public boolean isPauseScreen() { return false; }
}
