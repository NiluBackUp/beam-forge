using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

var root = Path.GetFullPath(args.Length > 0 ? args[0] : Directory.GetCurrentDirectory());

var assetsIcons = Path.Combine(root, "assets", "icons");
var wwwroot = Path.Combine(root, "src", "Beamforge.Backend", "wwwroot");
var extPanel = Path.Combine(root, "revit", "Beamforge.extension", "Beamforge.tab", "Beamforge.panel");
var fixturesDir = Path.Combine(root, "tests", "fixtures");

Directory.CreateDirectory(assetsIcons);
Directory.CreateDirectory(wwwroot);
Directory.CreateDirectory(fixturesDir);

// 1. SVG Favicon
var svg = """
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64">
  <rect width="64" height="64" rx="14" fill="#0f172a"/>
  <path d="M12 16h40v8H36v16h16v8H12v-8h16V24H12z" fill="#f59e0b"/>
  <path d="M18 12h28v4H18z" fill="#38bdf8"/>
</svg>
""";
File.WriteAllText(Path.Combine(wwwroot, "favicon.svg"), svg);

// 2. App, Installer, and Favicon .ico files
using (var iconBmp256 = RenderLogoBitmap(256, darkBg: true, badge: null))
using (var iconBmp64 = RenderLogoBitmap(64, darkBg: true, badge: null))
using (var iconBmp32 = RenderLogoBitmap(32, darkBg: true, badge: null))
using (var iconBmp16 = RenderLogoBitmap(16, darkBg: true, badge: null))
{
    WriteMultiResIco(Path.Combine(assetsIcons, "beamforge.ico"), [iconBmp16, iconBmp32, iconBmp64, iconBmp256]);
    WriteMultiResIco(Path.Combine(wwwroot, "favicon.ico"), [iconBmp16, iconBmp32]);
    iconBmp256.Save(Path.Combine(wwwroot, "icon-192.png"), ImageFormat.Png);
}

using (var inst256 = RenderLogoBitmap(256, darkBg: true, badge: "SETUP"))
using (var inst48 = RenderLogoBitmap(48, darkBg: true, badge: null))
using (var inst32 = RenderLogoBitmap(32, darkBg: true, badge: null))
{
    WriteMultiResIco(Path.Combine(assetsIcons, "beamforge-installer.ico"), [inst32, inst48, inst256]);
}

// 3. pyRevit Ribbon Icons (light + dark variants, 96x96)
var buttons = new (string Folder, string Glyph)[]
{
    ("Open Beamforge.pushbutton", "OPEN"),
    ("Build Approved Floor.pushbutton", "BUILD"),
    ("Sync Elements.pushbutton", "SYNC"),
    ("Health Check.pushbutton", "CHK"),
    ("Repair pyRevit.pushbutton", "FIX")
};

foreach (var (folder, glyph) in buttons)
{
    var dir = Path.Combine(extPanel, folder);
    Directory.CreateDirectory(dir);
    using var lightBmp = RenderRibbonIcon(96, darkTheme: false, glyph);
    using var darkBmp = RenderRibbonIcon(96, darkTheme: true, glyph);
    lightBmp.Save(Path.Combine(dir, "icon.png"), ImageFormat.Png);
    darkBmp.Save(Path.Combine(dir, "icon.dark.png"), ImageFormat.Png);
}

// 4. Sample First Floor Plan Fixture (WebP)
using (var planBmp = RenderSampleFloorPlan(1440, 1040))
{
    var webpBytes = EncodeLosslessWebP(planBmp);
    File.WriteAllBytes(Path.Combine(fixturesDir, "sample-first-floor-plan.webp"), webpBytes);
}

Console.WriteLine("Generated Beamforge icons, favicon, ribbon icons, and sample-first-floor-plan.webp.");

static Bitmap RenderLogoBitmap(int size, bool darkBg, string? badge)
{
    var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
    using var g = Graphics.FromImage(bmp);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    g.Clear(Color.Transparent);

    var pad = Math.Max(1, size / 16);
    var rect = new RectangleF(pad, pad, size - 2 * pad, size - 2 * pad);
    using var bgBrush = new SolidBrush(darkBg ? Color.FromArgb(15, 23, 42) : Color.FromArgb(241, 245, 249));
    using var path = RoundedRect(rect, size / 5f);
    g.FillPath(bgBrush, path);

    using var borderPen = new Pen(Color.FromArgb(56, 189, 248), Math.Max(1f, size / 32f));
    g.DrawPath(borderPen, path);

    // I-Beam geometry
    var s = size / 64f;
    using var beamBrush = new SolidBrush(Color.FromArgb(245, 158, 11));
    g.FillRectangle(beamBrush, 12 * s, 16 * s, 40 * s, 8 * s);
    g.FillRectangle(beamBrush, 28 * s, 24 * s, 8 * s, 18 * s);
    g.FillRectangle(beamBrush, 12 * s, 42 * s, 40 * s, 8 * s);

    if (!string.IsNullOrEmpty(badge) && size >= 64)
    {
        using var font = new Font("Segoe UI", size / 8f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var bBrush = new SolidBrush(Color.FromArgb(56, 189, 248));
        g.DrawString(badge, font, bBrush, 14 * s, 50 * s);
    }

    return bmp;
}

static Bitmap RenderRibbonIcon(int size, bool darkTheme, string glyph)
{
    var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
    using var g = Graphics.FromImage(bmp);
    g.SmoothingMode = SmoothingMode.AntiAlias;
    g.Clear(Color.Transparent);

    var bg = darkTheme ? Color.FromArgb(30, 41, 59) : Color.FromArgb(248, 250, 252);
    var fg = darkTheme ? Color.FromArgb(248, 250, 252) : Color.FromArgb(15, 23, 42);
    var accent = Color.FromArgb(245, 158, 11);

    using var bgBrush = new SolidBrush(bg);
    using var borderPen = new Pen(Color.FromArgb(56, 189, 248), 3f);
    using var rectPath = RoundedRect(new RectangleF(4, 4, size - 8, size - 8), 16f);
    g.FillPath(bgBrush, rectPath);
    g.DrawPath(borderPen, rectPath);

    using var accentBrush = new SolidBrush(accent);
    g.FillRectangle(accentBrush, 20, 18, 56, 10);
    g.FillRectangle(accentBrush, 42, 28, 12, 20);
    g.FillRectangle(accentBrush, 20, 48, 56, 10);

    using var font = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
    using var textBrush = new SolidBrush(fg);
    var sz = g.MeasureString(glyph, font);
    g.DrawString(glyph, font, textBrush, (size - sz.Width) / 2f, 64);

    return bmp;
}

static GraphicsPath RoundedRect(RectangleF bounds, float radius)
{
    var path = new GraphicsPath();
    var d = radius * 2;
    path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
    path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
    path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
    path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
    path.CloseFigure();
    return path;
}

static void WriteMultiResIco(string path, Bitmap[] images)
{
    using var fs = File.Create(path);
    using var bw = new BinaryWriter(fs);

    bw.Write((short)0);
    bw.Write((short)1);
    bw.Write((short)images.Length);

    var payloads = new List<byte[]>();
    foreach (var img in images)
    {
        using var ms = new MemoryStream();
        img.Save(ms, ImageFormat.Png);
        payloads.Add(ms.ToArray());
    }

    int offset = 6 + images.Length * 16;
    for (int i = 0; i < images.Length; i++)
    {
        var w = images[i].Width >= 256 ? (byte)0 : (byte)images[i].Width;
        var h = images[i].Height >= 256 ? (byte)0 : (byte)images[i].Height;
        bw.Write(w);
        bw.Write(h);
        bw.Write((byte)0);
        bw.Write((byte)0);
        bw.Write((short)1);
        bw.Write((short)32);
        bw.Write(payloads[i].Length);
        bw.Write(offset);
        offset += payloads[i].Length;
    }

    foreach (var p in payloads)
        bw.Write(p);
}

static Bitmap RenderSampleFloorPlan(int width, int height)
{
    var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
    using var g = Graphics.FromImage(bmp);
    g.Clear(Color.White);
    g.SmoothingMode = SmoothingMode.AntiAlias;

    float pxPerFt = 24f;
    float ox = 160f, oy = 160f;
    float PtX(float ft) => ox + ft * pxPerFt;
    float PtY(float ft) => oy + ft * pxPerFt;

    using var extPen = new Pen(Color.Black, 6f);
    using var intPen = new Pen(Color.FromArgb(40, 40, 40), 3.5f);
    using var dimPen = new Pen(Color.FromArgb(100, 100, 100), 1.5f);
    using var labelFont = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
    using var noteFont = new Font("Consolas", 13, FontStyle.Regular, GraphicsUnit.Pixel);
    using var tagFont = new Font("Segoe UI", 12, FontStyle.Bold, GraphicsUnit.Pixel);

    // Overall building envelope 36'-0" x 28'-0" (main) + 12'x10' Deck & 10'x6' Porch
    g.DrawRectangle(extPen, PtX(0), PtY(0), 36 * pxPerFt, 28 * pxPerFt);
    g.DrawRectangle(intPen, PtX(0), PtY(-8), 16 * pxPerFt, 8 * pxPerFt); // Deck
    g.DrawRectangle(intPen, PtX(12), PtY(28), 12 * pxPerFt, 5 * pxPerFt); // Porch

    // Interior partitions
    g.DrawLine(intPen, PtX(14), PtY(0), PtX(14), PtY(16));
    g.DrawLine(intPen, PtX(24), PtY(0), PtX(24), PtY(28));
    g.DrawLine(intPen, PtX(0), PtY(16), PtX(24), PtY(16));
    g.DrawLine(intPen, PtX(10), PtY(16), PtX(10), PtY(28));
    g.DrawLine(intPen, PtX(18), PtY(16), PtX(18), PtY(28));

    // Room labels
    void Room(string name, float x, float y) =>
        g.DrawString(name, labelFont, Brushes.DarkBlue, PtX(x), PtY(y));

    Room("FAMILY ROOM", 3, 7);
    Room("DINING ROOM", 16, 4);
    Room("KITCHEN", 16, 11);
    Room("DECK", 5, -5);
    Room("BEDROOM", 2, 21);
    Room("BATH", 11.5f, 21);
    Room("ENTRY", 19, 22);
    Room("PORCH", 15, 29.5f);
    Room("1-CAR GARAGE", 26.5f, 14);

    // Stairs (UP 17 RISERS, DN 15 RISERS TO BASEMENT)
    for (int i = 0; i < 8; i++)
        g.DrawLine(dimPen, PtX(14.5f + i * 0.9f), PtY(16.5f), PtX(14.5f + i * 0.9f), PtY(19.5f));
    g.DrawString("UP 17 RISERS / DN 15 RISERS TO BASEMENT", noteFont, Brushes.DarkRed, PtX(14.2f), PtY(15.0f));

    // Door tags 01-08, 19
    var tags = new (string Tag, float X, float Y)[]
    {
        ("01", 20.5f, 27.6f), ("02", 14.2f, 22.0f), ("03", 10.2f, 20.0f),
        ("04", 18.2f, 19.5f), ("05", 13.8f, 11.0f), ("06", 24.0f, 18.0f),
        ("07", 8.0f, 0.2f), ("08", 29.0f, 27.6f), ("19", 24.0f, 8.0f)
    };
    foreach (var (t, tx, ty) in tags)
    {
        g.DrawEllipse(Pens.DarkGreen, PtX(tx) - 12, PtY(ty) - 10, 24, 20);
        g.DrawString(t, tagFont, Brushes.DarkGreen, PtX(tx) - 9, PtY(ty) - 7);
    }

    // Dimensions & notes
    g.DrawLine(dimPen, PtX(0), PtY(-10), PtX(36), PtY(-10));
    g.DrawString("OVERALL WIDTH: 36'-0\"", labelFont, Brushes.Black, PtX(13), PtY(-11.8f));
    g.DrawString("FIRST FLOOR PLAN   SCALE: 1/4\" = 1'-0\"", labelFont, Brushes.Black, 40, 28);
    g.DrawString("WALL NOTES: EXTERIOR 2x6 @ 16\" OC WITH VINYL SIDING; INTERIOR 2x4 @ 16\" OC", noteFont, Brushes.Black, 40, 56);

    return bmp;
}

/// <summary>
/// Pure-C# lossless WebP (RIFF WEBP VP8L) encoder using uncompressed deflate-style literal coding
/// via fixed 256-entry symbol table? Wait: VP8L supports a trivial 1-symbol or stored bit stream,
/// or here we write a valid VP8L lossless bitstream with simple 8-bit fixed Huffman codes (8 bits/symbol)!
/// </summary>
static byte[] EncodeLosslessWebP(Bitmap bmp)
{
    int w = bmp.Width;
    int h = bmp.Height;

    // Build VP8L bitstream (LSB-first bit writer)
    var bw = new BitWriterLsb();
    bw.WriteBits(0x2f, 8); // VP8L signature byte
    bw.WriteBits(w - 1, 14);
    bw.WriteBits(h - 1, 14);
    bw.WriteBits(1, 1); // has_alpha
    bw.WriteBits(0, 3); // version_number = 0

    bw.WriteBits(0, 1); // no transforms
    bw.WriteBits(0, 1); // no color cache
    bw.WriteBits(0, 1); // single meta-prefix code group

    // Prefix code group: 5 Huffman trees (Green+Len, Red, Blue, Alpha, Dist)
    // Use normal code-length trees where all 256 byte values (or 280 for green) are coded with fixed 8/9 bit codes,
    // OR simple 2-color? No, full color needs normal 256-symbol uniform 8-bit codes!
    // Wait: for Green (alphabet 256+24 = 280, or only 0..255 used), setting code_length=8 for 0..255:
    WriteUniform8BitCode(bw, 256, 280); // Green (codes 0..255 length 8, 256..279 length 0)
    WriteUniform8BitCode(bw, 256, 256); // Red
    WriteUniform8BitCode(bw, 256, 256); // Blue
    WriteUniform8BitCode(bw, 256, 256); // Alpha
    WriteSingleSymbolCode(bw, 0);       // Distance tree (unused, 1 symbol)

    var rect = new Rectangle(0, 0, w, h);
    var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
    try
    {
        var rowBuf = new byte[Math.Abs(data.Stride)];
        for (int y = 0; y < h; y++)
        {
            Marshal.Copy(data.Scan0 + y * data.Stride, rowBuf, 0, rowBuf.Length);
            for (int x = 0; x < w; x++)
            {
                byte b = rowBuf[x * 4 + 0];
                byte g = rowBuf[x * 4 + 1];
                byte r = rowBuf[x * 4 + 2];
                byte a = rowBuf[x * 4 + 3];
                bw.WriteBitsReversed(g, 8);
                bw.WriteBitsReversed(r, 8);
                bw.WriteBitsReversed(b, 8);
                bw.WriteBitsReversed(a, 8);
            }
        }
    }
    finally
    {
        bmp.UnlockBits(data);
    }

    var vp8l = bw.ToArray();
    using var outMs = new MemoryStream();
    using var wtr = new BinaryWriter(outMs);
    int chunkPad = vp8l.Length % 2;
    int riffSize = 4 + 8 + vp8l.Length + chunkPad;
    wtr.Write(Encoding.ASCII.GetBytes("RIFF"));
    wtr.Write(riffSize);
    wtr.Write(Encoding.ASCII.GetBytes("WEBPVP8L"));
    wtr.Write(vp8l.Length);
    wtr.Write(vp8l);
    if (chunkPad == 1) wtr.Write((byte)0);
    return outMs.ToArray();
}

static void WriteSingleSymbolCode(BitWriterLsb bw, int symbol)
{
    bw.WriteBits(1, 1); // simple code
    bw.WriteBits(0, 1); // 1 symbol
    bw.WriteBits(symbol > 1 ? 1 : 0, 1);
    bw.WriteBits(symbol, symbol > 1 ? 8 : 1);
}

static void WriteUniform8BitCode(BitWriterLsb bw, int activeCount, int alphabetSize)
{
    // Normal prefix code:
    // Code-length alphabet order: 17, 18, 0, 1, 2, 3, 4, 5, 6, 7, 8, ...
    bw.WriteBits(0, 1); // normal code (not simple)
    bw.WriteBits(11 - 4, 4); // num_code_lengths = 11 (covers up to index 10 -> symbol '8')
    for (int i = 0; i < 11; i++)
    {
        bw.WriteBits((i == 2 || i == 10) ? 1 : 0, 3);
    }
    bw.WriteBits(0, 1); // use_max_symbol = 0
    for (int i = 0; i < alphabetSize; i++)
    {
        bw.WriteBits(i < activeCount ? 1 : 0, 1);
    }
}

sealed class BitWriterLsb
{
    private readonly List<byte> _bytes = [];
    private ulong _buf;
    private int _bits;

    public void WriteBits(int value, int count)
    {
        _buf |= ((ulong)(uint)value & ((1UL << count) - 1UL)) << _bits;
        _bits += count;
        while (_bits >= 8)
        {
            _bytes.Add((byte)(_buf & 0xFF));
            _buf >>= 8;
            _bits -= 8;
        }
    }

    public void WriteBitsReversed(int value, int count)
    {
        int rev = 0;
        for (int i = 0; i < count; i++)
            rev = (rev << 1) | ((value >> i) & 1);
        WriteBits(rev, count);
    }

    public byte[] ToArray()
    {
        if (_bits > 0)
            _bytes.Add((byte)(_buf & 0xFF));
        return [.. _bytes];
    }
}
