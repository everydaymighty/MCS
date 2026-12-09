using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MCserver.Core;

namespace MCserver.UI;

/// <summary>
/// --snapshot x --skin-demo &lt;dir&gt;: opens the skin editor, gives Steve a red hoodie with a white logo
/// using the editor's own tools (fill, pencil, mirror, eyedropper, shading, a stroke on the 3D model),
/// saves and wears it, and writes screenshots to &lt;dir&gt;. Run it with MCSERVER_DATA_DIR set to a scratch
/// folder so nothing touches the real MCserver's data.
/// </summary>
public static class SkinDemo
{
    static readonly Color Red = Color.FromRgb(0xC6, 0x28, 0x28);
    static readonly Color White = Color.FromRgb(0xF4, 0xF4, 0xF4);

    public static async Task RunAsync(Window main, MainViewModel vm, string dir)
    {
        Directory.CreateDirectory(dir);
        try { await RunInnerAsync(main, vm, dir); }
        catch (Exception e) { File.WriteAllText(Path.Combine(dir, "demo-error.txt"), e.ToString()); }
        Application.Current.Shutdown();
    }

    static async Task RunInnerAsync(Window main, MainViewModel vm, string dir)
    {
        await Task.Delay(2500);
        var ed = SkinEditor.Open(vm, main);
        ed.Width = 1280; ed.Height = 760;
        await Settle(ed, 800);

        // Start from Steve (Mojang's, or our plain starter when offline).
        byte[]? steve = null;
        try { if (await MinecraftClient.FetchSkinAsync("MHF_Steve") is { } sk) steve = SkinImage.Decode(sk.Png); } catch { }
        ed.LoadSkin(steve ?? SkinEditor.Template(false), false, "Red hoodie", null, undoable: false);
        ed.Doc.Dirty = true;

        static IEnumerable<(int, int)> Rect(int x, int y, int w, int h)
        {
            for (int j = y; j < y + h; j++)
                for (int i = (j - y) % 2 == 0 ? x : x + w - 1; (j - y) % 2 == 0 ? i < x + w : i >= x; i += (j - y) % 2 == 0 ? 1 : -1)
                    yield return (i, j);
        }

        // Body: a fill on the front, then the pencil over every face of the body.
        ed.SetColor(Red);
        ed.SetTool(SkinTool.Fill);
        ed.Click(22, 26);
        ed.SetTool(SkinTool.Pencil);
        foreach (var (_, fx, fy, fw, fh) in SkinLayout.Parts(false).First(p => p.Name == "Body").Faces()) ed.Drag(Rect(fx, fy, fw, fh));

        // Sleeves with mirror on: painting the right arm paints the left one too (the hands stay bare).
        ed.SetMirror(true);
        var arm = SkinLayout.Parts(false).First(p => p.Name == "Right arm");
        foreach (var (face, fx, fy, fw, fh) in arm.Faces())
            if (face != "bottom") ed.Drag(Rect(fx, fy, fw, face == "top" ? fh : Math.Min(fh, 9)));

        // Hood on the outer layer: back, sides and top of the hat, and a frame around the face.
        ed.SetPaintLayer(true);
        var hat = SkinLayout.Parts(false).First(p => p.Name == "Hat");
        foreach (var (face, fx, fy, fw, fh) in hat.Faces())
        {
            if (face is "top" or "back") ed.Drag(Rect(fx, fy, fw, fh));
            else if (face.EndsWith("side")) ed.Drag(Rect(fx, fy, fw, fh));
            else if (face == "front") ed.Drag(Rect(fx, fy, fw, 1).Concat(Rect(fx, fy + 1, 1, fh - 1)));
        }
        // Steve's sleeves have a teal cuff on the outer layer: the eraser clears it (mirror on, both arms).
        ed.SetTool(SkinTool.Eraser);
        foreach (var (face, fx, fy, fw, fh) in SkinLayout.Parts(false).First(p => p.Name == "Right sleeve").Faces()) ed.Drag(Rect(fx, fy, fw, fh));
        ed.SetTool(SkinTool.Pencil);
        ed.SetMirror(false);
        await Settle(ed, 600);
        await Shot(PreviewCard(ed), Path.Combine(dir, "2-preview-mid-paint.png"));

        // A stroke on the 3D model itself: a few hits down the middle of the character, on the base layer.
        ed.SetPaintLayer(false);
        var pv = ed.Preview;
        var pts = Enumerable.Range(0, 7).Select(i => new Point(pv.ActualWidth / 2, pv.ActualHeight * (0.38 + i * 0.02)))
            .Select(p => pv.HitPixel(p, false)).Where(h => h is not null).Select(h => (h!.Value.x, h.Value.y)).ToList();
        ed.SetColor(Color.FromRgb(0x8E, 0x1B, 0x1B));
        ed.Drag(pts);

        // Eyedropper back to the hoodie red, then the white logo and hood strings with the pencil.
        ed.SetTool(SkinTool.Picker);
        ed.Click(17, 21);
        ed.SetTool(SkinTool.Pencil);
        ed.SetColor(White);
        int[,] logo = { { 1, 0, 0, 0, 1 }, { 1, 1, 0, 1, 1 }, { 1, 0, 1, 0, 1 }, { 1, 0, 0, 0, 1 } };   // an "M"
        var logoPx = new List<(int, int)>();
        for (int j = 0; j < 4; j++) for (int i = 0; i < 5; i++) if (logo[j, i] == 1) logoPx.Add((21 + i, 23 + j));
        ed.Drag(logoPx);
        ed.Drag(new[] { (22, 20), (22, 21), (25, 20), (25, 21) });

        // Shading (Shift+click): darker cuffs and hem.
        ed.ShadeClick(Rect(20, 31, 8, 1).Concat(Rect(44, 28, 4, 1)).Concat(Rect(16, 31, 4, 1)).Concat(Rect(28, 31, 4, 1)), -0.25);
        ed.SetMirror(true);
        await Settle(ed, 600);
        await Shot((FrameworkElement)ed.Content, Path.Combine(dir, "1-editor.png"));

        // Save, make a blue copy, and wear the red one.
        ed.Save();
        ed.LoadSkin(ed.Doc.Px, false, "Blue hoodie", null);
        ed.SetColor(Color.FromRgb(0x1E, 0x60, 0xC8));
        ed.SetTool(SkinTool.Fill);
        foreach (var (x, y) in new[] { (17, 21), (21, 21), (44, 21), (36, 53), (34, 9), (40, 9), (57, 9) }) ed.Click(x, y);
        ed.Save();
        var red = Skins.List().First(s => s.Name == "Red hoodie");
        ed.LoadSkin(SkinImage.Decode(Skins.ReadPng(red.Id))!, red.Slim, red.Name, red.Id);
        ed.Use();
        await Settle(ed, 600);
        await Shot(StripCard(ed), Path.Combine(dir, "3-saved-skins.png"));
        await Shot((FrameworkElement)ed.Content, Path.Combine(dir, "1b-editor-saved.png"));

        ed.Doc.Dirty = false;
        ed.Close();
        await Settle(main, 2500);
        if (main is MainWindow mw) { mw.MeSkin.FaceFront(); await Task.Delay(120); await Shot(mw.MePanel, Path.Combine(dir, "4-me-panel.png")); }
        await Shot((FrameworkElement)main.Content, Path.Combine(dir, "5-main-window.png"));

        // The JSON the game mod and FM read, for the report.
        File.WriteAllText(Path.Combine(dir, "skins-status.json"), Skins.StatusJson(vm.Core.Settings.MinecraftName ?? "Player").ToJsonString());
        var reply = Skins.HandlePeerMessage(new System.Text.Json.Nodes.JsonObject { ["type"] = "SKIN", ["name"] = vm.Core.Settings.MinecraftName, ["remoteIp"] = "100.64.0.9" }, vm.Core.Settings.MinecraftName)!;
        if ((string?)reply["png"] is { } b64) reply["png"] = b64[..Math.Min(32, b64.Length)] + "…(" + b64.Length + " chars)";
        File.WriteAllText(Path.Combine(dir, "skin-message.json"), reply.ToJsonString());
    }

    static FrameworkElement PreviewCard(SkinEditor ed) => (FrameworkElement)((FrameworkElement)ed.Preview.Parent).Parent;
    static FrameworkElement StripCard(SkinEditor ed)
    {
        FrameworkElement e = ed.SavedList;
        while (e.Parent is FrameworkElement p && e is not System.Windows.Controls.Border) e = p;
        return e;
    }

    static async Task Settle(Window w, int ms)
    {
        await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await Task.Delay(ms);
        await w.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    }

    /// <summary>Render an element at 2x to a PNG, on the window's background colour.</summary>
    static async Task Shot(FrameworkElement el, string path)
    {
        await el.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
        int w = (int)Math.Ceiling(el.ActualWidth), h = (int)Math.Ceiling(el.ActualHeight);
        if (w <= 0 || h <= 0) return;
        var rtb = new RenderTargetBitmap(w * 2, h * 2, 192, 192, PixelFormats.Pbgra32);
        var bg = new DrawingVisual();
        using (var dc = bg.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x10, 0x11, 0x14)), null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(el) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, w, h));
        }
        rtb.Render(bg);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var f = File.Create(path);
        enc.Save(f);
    }
}
