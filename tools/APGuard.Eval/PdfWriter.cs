using System.Globalization;
using System.Text;

namespace APGuard.Eval;

/// <summary>
/// Minimal one-page PDF writer (Helvetica, WinAnsi text, lines). Enough for synthetic invoices
/// with no third-party PDF library or license.
/// </summary>
public class PdfPage
{
    private readonly StringBuilder _content = new();
    public const float Width = 595, Height = 842;   // A4 in points

    /// <summary>Text with its baseline at (x, y) measured from the top-left corner.</summary>
    public PdfPage Text(float x, float y, string text, float size = 10, bool bold = false, bool right = false)
    {
        if (right) x -= ApproxWidth(text, size, bold);
        _content.Append(CultureInfo.InvariantCulture,
            $"BT /{(bold ? "F2" : "F1")} {size:0.##} Tf {x:0.##} {Height - y:0.##} Td ({Escape(text)}) Tj ET\n");
        return this;
    }

    public PdfPage Line(float x1, float y1, float x2, float y2, float width = 0.5f)
    {
        _content.Append(CultureInfo.InvariantCulture,
            $"{width:0.##} w {x1:0.##} {Height - y1:0.##} m {x2:0.##} {Height - y2:0.##} l S\n");
        return this;
    }

    public PdfPage Box(float x, float y, float w, float h, float gray = 0.93f)
    {
        _content.Append(CultureInfo.InvariantCulture,
            $"{gray:0.##} g {x:0.##} {Height - y - h:0.##} {w:0.##} {h:0.##} re f 0 g\n");
        return this;
    }

    /// <summary>Helvetica average glyph width is about half the font size; good enough for right-aligning numbers.</summary>
    private static float ApproxWidth(string s, float size, bool bold) => s.Length * size * (bold ? 0.56f : 0.52f);

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");

    public byte[] ToPdf()
    {
        var latin1 = Encoding.Latin1;
        var stream = latin1.GetBytes(_content.ToString());
        var objects = new List<byte[]>
        {
            latin1.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            latin1.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            latin1.GetBytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {Width} {Height}] " +
                            "/Resources << /Font << /F1 4 0 R /F2 5 0 R >> >> /Contents 6 0 R >>"),
            latin1.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"),
            latin1.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>"),
            latin1.GetBytes($"<< /Length {stream.Length} >>\nstream\n").Concat(stream).Concat(latin1.GetBytes("\nendstream")).ToArray(),
        };

        using var ms = new MemoryStream();
        void W(string s) => ms.Write(latin1.GetBytes(s));
        W("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");
        var offsets = new List<long>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(ms.Position);
            W($"{i + 1} 0 obj\n");
            ms.Write(objects[i]);
            W("\nendobj\n");
        }
        var xref = ms.Position;
        W($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) W($"{o:D10} 00000 n \n");
        W($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return ms.ToArray();
    }
}
