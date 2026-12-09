using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MCserver.Core;

namespace MCserver.UI;

public enum SkinTool { Pencil, Eraser, Fill, Picker }

/// <summary>
/// The skin being edited: 64x64 BGRA pixels, the two live bitmaps that show them (64x64 for the
/// flat canvas, 512x512 for the 3D model so the GPU can't blur the pixels), and undo/redo per stroke.
/// Painting only touches the pixel array and a dirty rectangle; the bitmaps are refreshed once per
/// frame, and nothing is allocated while the mouse moves.
/// </summary>
public class SkinDoc
{
    public const int N = 64;
    const int Up = 8;                 // 3D texture scale
    const int MaxUndo = 100;

    public byte[] Px { get; private set; } = new byte[N * N * 4];
    public WriteableBitmap Flat { get; } = new(N, N, 96, 96, PixelFormats.Bgra32, null);
    public WriteableBitmap Big { get; } = new(N * Up, N * Up, 96, 96, PixelFormats.Bgra32, null);
    public ImageBrush BigBrush { get; }
    public bool Slim { get; set; }
    /// <summary>Changed since the last save or load.</summary>
    public bool Dirty { get; set; }

    readonly byte[] _row = new byte[N * Up * 4 * Up];   // one texel row of the big bitmap, reused
    readonly bool[] _touched = new bool[N * N];          // pixels already shaded in this stroke
    readonly List<byte[]> _undo = new(), _redo = new();
    byte[]? _strokeStart;
    int _dx0 = N, _dy0 = N, _dx1 = -1, _dy1 = -1;

    public event Action? Changed;   // pixels changed (after a flush)

    public SkinDoc()
    {
        BigBrush = new ImageBrush(Big) { ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 1, 1), Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(BigBrush, BitmapScalingMode.NearestNeighbor);
        MarkAll();
        Flush();
    }

    // ------------------------------------------------------------------ pixels

    public static uint Argb(Color c) => (uint)(c.A << 24 | c.R << 16 | c.G << 8 | c.B);
    public static Color ColorOf(uint argb) => Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    public uint Get(int x, int y)
    {
        int i = (y * N + x) * 4;
        return (uint)(Px[i + 3] << 24 | Px[i + 2] << 16 | Px[i + 1] << 8 | Px[i]);
    }

    void Put(int x, int y, uint argb)
    {
        int i = (y * N + x) * 4;
        Px[i] = (byte)argb; Px[i + 1] = (byte)(argb >> 8); Px[i + 2] = (byte)(argb >> 16); Px[i + 3] = (byte)(argb >> 24);
        if (x < _dx0) _dx0 = x; if (y < _dy0) _dy0 = y; if (x > _dx1) _dx1 = x; if (y > _dy1) _dy1 = y;
        Dirty = true;
    }

    public bool IsPaintable(int x, int y) => SkinLayout.IsUsed(x, y, Slim);
    public bool IsOuter(int x, int y) => SkinLayout.PartAt(x, y, Slim)?.Outer == true;
    public bool IsOpaque(int x, int y) => x is >= 0 and < N && y is >= 0 and < N && Px[(y * N + x) * 4 + 3] > 16;

    /// <summary>
    /// Paint one pixel (and its mirror when <paramref name="mirror"/> is on). The eraser clears outer-layer
    /// pixels only: the base layer can't have holes. Returns false when nothing was allowed to change.
    /// </summary>
    public bool Paint(int x, int y, uint argb, bool erase, bool mirror)
    {
        var did = PaintOne(x, y, argb, erase);
        if (mirror && SkinLayout.Mirror(x, y, Slim) is { } m) did |= PaintOne(m.x, m.y, argb, erase);
        return did;
    }

    bool PaintOne(int x, int y, uint argb, bool erase)
    {
        if (!IsPaintable(x, y)) return false;
        if (erase) { if (!IsOuter(x, y)) return false; argb = 0; }
        else argb |= 0xFF000000;
        if (Get(x, y) == argb) return true;
        Put(x, y, argb);
        return true;
    }

    /// <summary>Darken (amount &lt; 0) or lighten a pixel a little, once per stroke.</summary>
    public void Shade(int x, int y, double amount, bool mirror)
    {
        ShadeOne(x, y, amount);
        if (mirror && SkinLayout.Mirror(x, y, Slim) is { } m) ShadeOne(m.x, m.y, amount);
    }

    void ShadeOne(int x, int y, double amount)
    {
        if (!IsPaintable(x, y) || !IsOpaque(x, y) || _touched[y * N + x]) return;
        _touched[y * N + x] = true;
        Put(x, y, ShadeColor(Get(x, y), amount));
    }

    public static uint ShadeColor(uint argb, double amount)
    {
        byte F(uint c) => (byte)Math.Clamp(amount < 0 ? c * (1 + amount) : c + (255 - c) * amount, 0, 255);
        return (argb & 0xFF000000) | (uint)F(argb >> 16 & 0xFF) << 16 | (uint)F(argb >> 8 & 0xFF) << 8 | F(argb & 0xFF);
    }

    /// <summary>Flood fill the same-coloured area around a pixel, staying inside its face (and mirror it).</summary>
    public void Fill(int x, int y, uint argb, bool erase, bool mirror)
    {
        FillOne(x, y, argb, erase);
        if (mirror && SkinLayout.Mirror(x, y, Slim) is { } m) FillOne(m.x, m.y, argb, erase);
    }

    readonly Stack<(int, int)> _stack = new();

    void FillOne(int x, int y, uint argb, bool erase)
    {
        if (SkinLayout.FaceAt(x, y, Slim) is not { } f) return;
        var target = Get(x, y);
        var to = erase ? 0u : argb | 0xFF000000;
        if (erase && !f.part.Outer) return;
        if (target == to) return;
        _stack.Clear();
        _stack.Push((x, y));
        while (_stack.Count > 0)
        {
            var (cx, cy) = _stack.Pop();
            if (cx < f.x || cy < f.y || cx >= f.x + f.w || cy >= f.y + f.h || Get(cx, cy) != target) continue;
            Put(cx, cy, to);
            _stack.Push((cx + 1, cy)); _stack.Push((cx - 1, cy)); _stack.Push((cx, cy + 1)); _stack.Push((cx, cy - 1));
        }
    }

    // ------------------------------------------------------------------ strokes and undo

    public void BeginStroke()
    {
        _strokeStart = (byte[])Px.Clone();
        Array.Clear(_touched);
    }

    public void EndStroke()
    {
        if (_strokeStart is null) return;
        if (!_strokeStart.AsSpan().SequenceEqual(Px))
        {
            _undo.Add(_strokeStart);
            if (_undo.Count > MaxUndo) _undo.RemoveAt(0);
            _redo.Clear();
        }
        _strokeStart = null;
    }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public void Undo()
    {
        if (_undo.Count == 0) return;
        _redo.Add(Px);
        Px = _undo[^1]; _undo.RemoveAt(_undo.Count - 1);
        Dirty = true; MarkAll(); Flush();
    }

    public void Redo()
    {
        if (_redo.Count == 0) return;
        _undo.Add(Px);
        Px = _redo[^1]; _redo.RemoveAt(_redo.Count - 1);
        Dirty = true; MarkAll(); Flush();
    }

    /// <summary>Replace the whole skin (start from, import, open a saved one). Undoable.</summary>
    public void Load(byte[] px, bool slim, bool keepUndo = true)
    {
        if (keepUndo) { _undo.Add(Px); _redo.Clear(); }
        else { _undo.Clear(); _redo.Clear(); }
        Px = (byte[])px.Clone();
        Slim = slim;
        MarkAll(); Flush();
    }

    // ------------------------------------------------------------------ bitmaps

    void MarkAll() { _dx0 = 0; _dy0 = 0; _dx1 = N - 1; _dy1 = N - 1; }

    public bool NeedsFlush => _dx1 >= 0;

    /// <summary>Copy the changed rectangle into both bitmaps. Called once per frame (and after big changes).</summary>
    public void Flush()
    {
        if (_dx1 < 0) return;
        int x0 = _dx0, y0 = _dy0, w = _dx1 - _dx0 + 1, h = _dy1 - _dy0 + 1;
        _dx0 = N; _dy0 = N; _dx1 = -1; _dy1 = -1;
        Flat.WritePixels(new Int32Rect(x0, y0, w, h), Px, N * 4, (y0 * N + x0) * 4);
        int bw = w * Up, stride = bw * 4;
        for (int ty = y0; ty < y0 + h; ty++)
        {
            for (int tx = 0; tx < w; tx++)
            {
                int s = (ty * N + x0 + tx) * 4;
                for (int k = 0; k < Up; k++) Buffer.BlockCopy(Px, s, _row, (tx * Up + k) * 4, 4);
            }
            for (int k = 1; k < Up; k++) Buffer.BlockCopy(_row, 0, _row, k * stride, stride);
            Big.WritePixels(new Int32Rect(x0 * Up, ty * Up, bw, Up), _row, stride, 0);
        }
        Changed?.Invoke();
    }

    public byte[] ToPng() => SkinImage.Encode(Px);
}
