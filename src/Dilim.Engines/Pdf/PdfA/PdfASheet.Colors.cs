// The colours and pictures of a sheet. PDF/A wants every colour to have one meaning everywhere: RGB and gray get it
// from the sRGB profile of the file, print colours (CMYK) from a profile of their own.

using System.Buffers.Binary;
using ImageMagick;
using PdfSharp.Pdf;

namespace Dilim.Engines.Pdf.PdfA;

internal sealed partial class PdfASheet
{
    private const int MaxInks = 32;

    /// <summary>Colour spaces looked at, with what replaces them (null: they stay).</summary>
    private readonly Dictionary<PdfArray, object?> _spaces = new(ReferenceEqualityComparer.Instance);

    /// <summary>The first definition of each spot colour: PDF/A allows only one by the same name.</summary>
    private readonly Dictionary<string, PdfArray> _inks = new(StringComparer.Ordinal);

    private readonly HashSet<PdfDictionary> _pictures = new(ReferenceEqualityComparer.Instance);

    private PdfNode? _cmykProfile;

    /// <summary>CMYK with a profile, in place of plain CMYK.</summary>
    private object?[] CmykSpace() =>
        [PdfNode.Name("/ICCBased"), _cmykProfile ??= new PdfNode { Data = PdfAProfiles.Cmyk, ["/N"] = 4 }];

    /// <summary>A colour space as PDF/A allows it: <paramref name="item"/> itself when it already is.</summary>
    private object ColorSpace(PdfItem item, int depth = 0)
    {
        switch (PdfCompressor.Resolve(item))
        {
            case PdfName { Value: "/DeviceCMYK" or "/CMYK" }:
                return CmykSpace();
            case PdfArray { Elements.Count: > 0 } array when depth < 8:
                if (!_spaces.TryGetValue(array, out var other))
                    _spaces[array] = other = Replacement(array, depth + 1);
                return other ?? item;
            default:
                return item;
        }
    }

    private object? Replacement(PdfArray array, int depth)
    {
        switch ((array.At(0) as PdfName)?.Value)
        {
            case "/DeviceCMYK":
                return CmykSpace();

            case "/ICCBased":
                if (array.At(1) is not PdfDictionary { Stream: not null } profile)
                    throw new InvalidDataException("A colour profile is missing.");
                var components = (int)(profile.NumberOf("/N") ?? 0);
                if (PdfAProfiles.IsAllowed(PdfStreamData.Plain(profile), components))
                    return null;
                // A damaged profile, or one of a kind viewers can't use either: they take the plain colours then.
                return components switch
                {
                    1 => PdfNode.Name("/DeviceGray"),
                    3 => PdfNode.Name("/DeviceRGB"),
                    4 => CmykSpace(),
                    _ => throw new InvalidDataException("A colour profile is damaged."),
                };

            case "/Indexed" or "/Pattern" when array.Elements.Count > 1:
                var basis = array.Elements[1];
                var allowed = ColorSpace(basis, depth);
                return ReferenceEquals(allowed, basis) ? null : With(array, (1, allowed));

            case "/Separation" when array.Elements.Count >= 4:
                {
                    var name = PdfRawName.Of((array.At(1) as PdfName)?.Value ?? "/None");
                    var ink = Ink(name, array);
                    if (ink is null)
                        return ColorSpace(_inks[name], depth); // "All" inks: the first definition serves
                    var alternate = ColorSpace(array.Elements[2], depth);
                    return ink == name && ReferenceEquals(alternate, array.Elements[2]) ? null
                        : With(array, (1, PdfNode.Name(ink)), (2, alternate));
                }

            case "/DeviceN" when array.Elements.Count >= 4 && array.At(1) is PdfArray inks:
                return SeveralInks(array, inks, depth);

            default:
                return null; // calibrated colours (CalRGB, CalGray, Lab) mean the same everywhere already
        }
    }

    private static object?[] With(PdfArray array, params (int Index, object? Value)[] changes)
    {
        var result = array.Elements.Select(e => (object?)e).ToArray();
        foreach (var (index, value) in changes)
            result[index] = value;
        return result;
    }

    /// <summary>
    /// The name a spot colour gets: its own, or another one when it isn't readable text or already means a different
    /// colour in this sheet. Null for the "All" inks when they have two definitions: their name can't change.
    /// </summary>
    private string? Ink(string name, PdfArray definition)
    {
        var wanted = Readable(name);
        for (var number = 1; ; number++)
        {
            var candidate = number == 1 ? wanted : $"{wanted} {number}";
            if (_inks.TryAdd(candidate, definition))
                return candidate;
            var first = _inks[candidate];
            if (ReferenceEquals(first, definition) || Same(first.At(2), definition.At(2)) && Same(first.At(3), definition.At(3)))
                return candidate;
            if (name is "/All" or "/None")
                return null;
        }
    }

    /// <summary>A name as valid UTF-8 of an allowed length; other bytes become underscores.</summary>
    private static string Readable(string name)
    {
        try
        {
            _ = new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetString(System.Text.Encoding.Latin1.GetBytes(name));
        }
        catch (System.Text.DecoderFallbackException)
        {
            name = new string([.. name.Select(c => c < 128 ? c : '_')]);
        }
        return name.Length <= 120 ? name : string.Concat(name.Where(c => c < 128).Take(120));
    }

    /// <summary>Colours mixed from several inks (DeviceN): every spot colour among them needs its own definition.</summary>
    private object? SeveralInks(PdfArray array, PdfArray inks, int depth)
    {
        if (inks.Elements.Count > MaxInks)
        {
            Problem(PdfAProblemKind.Unsupported, "DeviceN");
            return null;
        }
        var changes = new List<(int, object?)>();
        var alternate = ColorSpace(array.Elements[2], depth);
        if (!ReferenceEquals(alternate, array.Elements[2]))
            changes.Add((2, alternate));

        var attributes = array.At(4) as PdfDictionary;
        var defined = attributes?.Dict("/Colorants");
        var process = attributes?.Dict("/Process");
        var processInks = process?.Array("/Components") is { } components
            ? Enumerable.Range(0, components.Elements.Count).Select(i => (components.At(i) as PdfName)?.Value).ToHashSet() : [];
        var definitions = new PdfNode();
        for (var i = 0; i < inks.Elements.Count; i++)
        {
            var name = (inks.At(i) as PdfName)?.Value ?? "/None";
            if (name is "/Cyan" or "/Magenta" or "/Yellow" or "/Black" or "/None" || processInks.Contains(name))
                continue;
            var raw = PdfRawName.Of(name);
            if (defined?.Elements[name] is { } definition)
                definitions[raw] = ColorSpace(definition, depth);
            else if (_inks.TryGetValue(raw, out var known))
                definitions[raw] = known;
            else
                Problem(PdfAProblemKind.Unsupported, name[1..]);
        }
        var changedAttributes = attributes is null ? new PdfNode() : new PdfNode(attributes);
        var isChanged = false;
        if (definitions.Entries.Count > 0 && (defined is null || definitions.Entries.Any(e => !ReferenceEquals(e.Value, defined.Elements[PdfRawName.Read(e.Key)]))))
        {
            changedAttributes["/Colorants"] = definitions;
            isChanged = true;
        }
        if (process?.Elements["/ColorSpace"] is { } space && ColorSpace(space, depth) is var allowed && !ReferenceEquals(allowed, space))
        {
            changedAttributes["/Process"] = new PdfNode(process) { ["/ColorSpace"] = allowed };
            isChanged = true;
        }
        if (isChanged && attributes is not null)
            changes.Add((4, changedAttributes));
        if (changes.Count == 0 && !isChanged)
            return null;
        var result = With(array, [.. changes]);
        return isChanged && attributes is null ? [.. result.Take(4), changedAttributes] : result;
    }

    /// <summary>True when two values are written the same.</summary>
    private static bool Same(PdfItem? a, PdfItem? b, int depth = 0)
    {
        (a, b) = (PdfCompressor.Resolve(a), PdfCompressor.Resolve(b));
        if (ReferenceEquals(a, b))
            return true;
        if (depth > 12 || a is null || b is null)
            return false;
        if (PdfItems.Number(a) is { } x && PdfItems.Number(b) is { } y)
            return x.Equals(y);
        return (a, b) switch
        {
            (PdfName m, PdfName n) => m.Value == n.Value,
            (PdfString m, PdfString n) => m.Value == n.Value,
            (PdfArray m, PdfArray n) => m.Elements.Count == n.Elements.Count
                && Enumerable.Range(0, m.Elements.Count).All(i => Same(m.At(i), n.At(i), depth + 1)),
            (PdfDictionary m, PdfDictionary n) => m.Elements.Count == n.Elements.Count
                && m.Elements.Keys.All(k => Same(m.Elements[k], n.Elements[k], depth + 1))
                && (m.Stream?.Value ?? []).AsSpan().SequenceEqual(n.Stream?.Value ?? []),
            _ => a.ToString() == b.ToString(),
        };
    }

    // ───────── Pictures ─────────

    private void Picture(PdfDictionary picture)
    {
        if (!_pictures.Add(picture))
            return;
        var node = new PdfNode(picture);
        var isChanged = false;
        Layer(picture.Get("/OC"));
        if (picture.Flag("/Interpolate"))
            Set("/Interpolate", null);
        if (picture.Get("/Intent") is { } intent && !IsIntent((intent as PdfName)?.Value))
            Set("/Intent", null);
        if (picture.Elements["/ColorSpace"] is { } space && ColorSpace(space) is var allowed && !ReferenceEquals(allowed, space))
            Set("/ColorSpace", allowed);
        foreach (var key in new[] { "/SMask", "/Mask" })
            if (picture.Dict(key) is { Stream: not null } mask)
                Picture(mask);
        var bits = picture.NumberOf("/BitsPerComponent");
        if (picture.Flag("/ImageMask") && bits is not (null or 1))
            Set("/BitsPerComponent", 1);
        else if (bits is not (null or 1 or 2 or 4 or 8 or 16))
            Problem(PdfAProblemKind.Unsupported, "BitsPerComponent");
        if (PdfStreamData.Names(picture).Contains("/JPXDecode"))
            isChanged |= Jpeg2000(picture, node);
        if (isChanged)
            _changed[picture] = node;

        void Set(string key, object? value)
        {
            node[key] = value;
            isChanged = true;
        }
    }

    /// <summary>
    /// JPEG 2000 pictures are allowed with 1, 3 or 4 channels of the same depth and one description of their colours.
    /// Others are unpacked and stored without loss. True when that was needed.
    /// </summary>
    private bool Jpeg2000(PdfDictionary picture, PdfNode node)
    {
        var data = PdfStreamData.PictureData(picture, out _);
        var hasSpace = picture.Elements["/ColorSpace"] is not null;
        if (IsJpeg2000Allowed(data, hasSpace))
            return false;
        if (picture.NumberOf("/SMaskInData") is > 0 || hasSpace && picture.Get("/ColorSpace") is PdfArray array && (array.At(0) as PdfName)?.Value is not "/ICCBased")
        {
            Problem(PdfAProblemKind.Unsupported, "JPEG 2000");
            return false;
        }
        try
        {
            using var image = new MagickImage(data);
            var isGray = image.ColorType is ColorType.Grayscale or ColorType.GrayscaleAlpha or ColorType.Bilevel;
            image.Alpha(AlphaOption.Off);
            image.Depth = 8;
            image.ColorSpace = isGray ? ImageMagick.ColorSpace.Gray : ImageMagick.ColorSpace.sRGB;
            node.Data = PdfStreamData.Deflate(image.ToByteArray(isGray ? MagickFormat.Gray : MagickFormat.Rgb));
            node["/Filter"] = PdfNode.Name("/FlateDecode");
            node["/DecodeParms"] = null;
            node["/ColorSpace"] = PdfNode.Name(isGray ? "/DeviceGray" : "/DeviceRGB");
            node["/BitsPerComponent"] = 8;
            node["/Width"] = (int)image.Width;
            node["/Height"] = (int)image.Height;
            node["/Decode"] = null;
            return true;
        }
        catch (MagickException)
        {
            Problem(PdfAProblemKind.Unsupported, "JPEG 2000");
            return false;
        }
    }

    internal static bool IsJpeg2000Allowed(byte[] data, bool hasColorSpace)
    {
        // The picture itself (codestream) states its channels in the SIZ segment right at its start.
        var codestream = 0;
        int spaces = 0, approximate = 0;
        var isMethodAllowed = false;
        if (data.Length > 12 && BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4)) == 0x6A502020) // 'jP  '
        {
            codestream = -1;
            Boxes(0, data.Length);
        }
        if (codestream < 0 || codestream + 42 > data.Length || BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(codestream)) != 0xFF4FFF51)
            return false;
        var channels = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(codestream + 40));
        if (channels is not (1 or 3 or 4) || codestream + 42 + channels * 3 > data.Length)
            return false;
        for (var i = 0; i < channels; i++)
        {
            var depth = (data[codestream + 42 + i * 3] & 0x7F) + 1;
            if (depth > 38 || data[codestream + 42 + i * 3] != data[codestream + 42])
                return false;
        }
        return hasColorSpace || (spaces == 1 || approximate == 1) && isMethodAllowed;

        void Boxes(int at, int end)
        {
            while (at + 8 <= end)
            {
                long length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
                var kind = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at + 4));
                var header = 8;
                if (length == 1 && at + 16 <= end)
                    (length, header) = ((long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(at + 8)), 16);
                if (length == 0)
                    length = end - at;
                if (length < header || at + length > end)
                    length = end - at;
                switch (kind)
                {
                    case 0x6A703263: // 'jp2c'
                        if (codestream < 0)
                            codestream = at + header;
                        break;
                    case 0x6A703268: // 'jp2h'
                        Boxes(at + header, (int)(at + length));
                        break;
                    case 0x636F6C72 when at + header + 3 <= end: // 'colr': method, precedence, approximation
                        spaces++;
                        if (data[at + header + 2] == 1)
                            approximate++;
                        if (spaces == 1)
                            isMethodAllowed = data[at + header] is 1 or 2 or 3
                                && !(data[at + header] == 1 && at + header + 7 <= end && BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at + header + 3)) == 19);
                        break;
                }
                at += (int)length;
            }
        }
    }
}
