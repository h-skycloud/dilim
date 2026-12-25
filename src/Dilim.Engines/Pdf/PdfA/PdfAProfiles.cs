// The parts of a PDF/A file that say what it is and what its colours mean: the XMP packet, and ICC profiles.

using System.Buffers.Binary;
using System.Globalization;
using System.Security;
using System.Text;
using ImageMagick;

namespace Dilim.Engines.Pdf.PdfA;

/// <summary>What the new file says about itself.</summary>
/// <param name="Creator">The program the drawing comes from, as the source names it.</param>
internal sealed record PdfAInfo(string Title, string? Creator, DateTimeOffset Created);

internal static class PdfAProfiles
{
    /// <summary>sRGB, the colours of screens: what the colours without a profile of their own mean in the new file.</summary>
    public static byte[] Srgb { get; } = ColorProfiles.SRGB.ToByteArray();

    /// <summary>
    /// U.S. Web Coated (SWOP) v2: what viewers take print colours (CMYK) for when a PDF doesn't say, so a sheet keeps
    /// the look it has.
    /// </summary>
    private static readonly Lazy<byte[]> CmykProfile = new(ColorProfiles.USWebCoatedSWOP.ToByteArray);

    public static byte[] Cmyk => CmykProfile.Value;

    /// <summary>True for ICC profiles PDF/A-2 allows, for pictures and drawings with this many colour components.</summary>
    public static bool IsAllowed(byte[] icc, int components)
    {
        if (icc.Length < 132 || !icc.AsSpan(36, 4).SequenceEqual("acsp"u8) || icc[8] >= 5
            || BinaryPrimitives.ReadUInt32BigEndian(icc) > icc.Length)
            return false;
        var kind = Encoding.ASCII.GetString(icc, 12, 4);
        var space = Encoding.ASCII.GetString(icc, 16, 4);
        return kind is "prtr" or "mntr" or "scnr" or "spac" && components == space switch
        {
            "GRAY" => 1,
            "RGB " or "Lab " => 3,
            "CMYK" => 4,
            _ => 0,
        };
    }

    private static string Producer { get; } =
        "Dilim " + (typeof(PdfAProfiles).Assembly.GetName().Version?.ToString(3) ?? "1");

    /// <summary>The XMP packet that makes the file a PDF/A-2b one.</summary>
    public static byte[] Xmp(PdfAInfo info)
    {
        var date = info.Created.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
        var creator = info.Creator is { Length: > 0 } name ? $"\n   <xmp:CreatorTool>{Escaped(name)}</xmp:CreatorTool>" : "";
        return Encoding.UTF8.GetBytes($"""
            <?xpacket begin="{'\uFEFF'}" id="W5M0MpCehiHzreSzNTczkc9d"?>
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
             <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <rdf:Description rdf:about="" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:xmp="http://ns.adobe.com/xap/1.0/" xmlns:pdf="http://ns.adobe.com/pdf/1.3/" xmlns:pdfaid="http://www.aiim.org/pdfa/ns/id/">
               <pdfaid:part>2</pdfaid:part>
               <pdfaid:conformance>B</pdfaid:conformance>
               <dc:format>application/pdf</dc:format>
               <dc:title><rdf:Alt><rdf:li xml:lang="x-default">{Escaped(info.Title)}</rdf:li></rdf:Alt></dc:title>{creator}
               <xmp:CreateDate>{date}</xmp:CreateDate>
               <xmp:ModifyDate>{date}</xmp:ModifyDate>
               <xmp:MetadataDate>{date}</xmp:MetadataDate>
               <pdf:Producer>{Escaped(Producer)}</pdf:Producer>
              </rdf:Description>
             </rdf:RDF>
            </x:xmpmeta>
            <?xpacket end="w"?>
            """.ReplaceLineEndings("\n"));
    }

    /// <summary>The older document information, with the same values as the XMP packet.</summary>
    public static PdfNode Information(PdfAInfo info)
    {
        var offset = info.Created.Offset;
        var date = info.Created.ToString("'D:'yyyyMMddHHmmss", CultureInfo.InvariantCulture)
            + (offset < TimeSpan.Zero ? "-" : "+") + offset.ToString("hh\\'mm\\'", CultureInfo.InvariantCulture);
        var node = new PdfNode { Indirect = true };
        node["/Title"] = Clean(info.Title);
        if (info.Creator is { Length: > 0 } creator)
            node["/Creator"] = Clean(creator);
        node["/Producer"] = Producer;
        node["/CreationDate"] = date;
        node["/ModDate"] = date;
        return node;
    }

    /// <summary>Text without characters XML can't hold.</summary>
    private static string Clean(string text) => new([.. text.Where(c => c >= ' ' && !char.IsSurrogate(c) && c is not ('\uFFFE' or '\uFFFF'))]);

    private static string Escaped(string text) => SecurityElement.Escape(Clean(text));
}
