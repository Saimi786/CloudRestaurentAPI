using System.Text;

namespace CloudRestaurent.PrintAgent;

/// <summary>One printed line. <c>Size</c>: 0 normal, 1 double height, 2 double width and height.</summary>
public sealed record PrintLine(string? Text, bool Bold = false, int Size = 0, string Align = "left", bool Rule = false);

/// <param name="Printer">
/// A Windows printer name exactly as Windows shows it, or <c>tcp://host:port</c> for a
/// network printer that isn't installed on this PC (port defaults to 9100).
/// </param>
public sealed record PrintJob(string Printer, IReadOnlyList<PrintLine> Lines, int Copies = 1, bool Cut = true, int Columns = 42);

/// <summary>
/// Turns lines into ESC/POS, the command set nearly every thermal receipt printer speaks.
/// Text goes out as plain single-byte characters: these printers have no Unicode, so
/// anything outside Latin-1 is replaced rather than printed as garbage.
/// </summary>
public static class EscPos
{
    private static readonly byte[] Init = [0x1B, 0x40];
    private static readonly byte[] FeedAndCut = [0x1B, 0x64, 0x04, 0x1D, 0x56, 0x42, 0x00];
    private static readonly byte[] Feed = [0x1B, 0x64, 0x04];

    public static byte[] Build(PrintJob job)
    {
        using var ms = new MemoryStream();
        for (var copy = 0; copy < Math.Clamp(job.Copies, 1, 5); copy++)
        {
            ms.Write(Init);
            foreach (var line in job.Lines)
            {
                if (line.Rule)
                {
                    Style(ms, bold: false, size: 0, align: "left");
                    Text(ms, new string('-', Math.Clamp(job.Columns, 16, 64)));
                    continue;
                }
                Style(ms, line.Bold, line.Size, line.Align);
                Text(ms, line.Text ?? string.Empty);
            }
            Style(ms, bold: false, size: 0, align: "left");
            ms.Write(job.Cut ? FeedAndCut : Feed);
        }
        return ms.ToArray();
    }

    private static void Style(Stream s, bool bold, int size, string? align)
    {
        s.Write([0x1B, 0x61, (byte)(align switch { "center" => 1, "right" => 2, _ => 0 })]);
        s.Write([0x1B, 0x45, (byte)(bold ? 1 : 0)]);
        s.Write([0x1D, 0x21, (byte)(size switch { 1 => 0x01, 2 => 0x11, _ => 0x00 })]);
    }

    private static void Text(Stream s, string text)
    {
        var bytes = Encoding.Latin1.GetBytes(Clean(text));
        s.Write(bytes);
        s.WriteByte(0x0A);
    }

    private static string Clean(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\r' or '\n') sb.Append(' ');
            else if (c == '×') sb.Append('x');
            else if (c is '–' or '—') sb.Append('-');
            else if (c < 0x20 || c > 0xFF || (c >= 0x7F && c < 0xA0)) sb.Append('?');
            else sb.Append(c);
        }
        return sb.ToString();
    }
}
