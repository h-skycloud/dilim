// Which viewer shows a file: by its extension, and by its first bytes where the extension is shared (.ts is a video or
// TypeScript) or unknown (a text file without one).

using Dilim.Core.Formats;

namespace Dilim.Engines.Preview;

public enum PreviewKind
{
    /// <summary>Nothing better is known: name, size and dates.</summary>
    Info,
    Folder,
    Picture,
    Svg,
    Pdf,
    Drawing,
    Model,
    Video,
    Audio,
    Font,
    Archive,
    Sheet,
    Document,
    Markdown,
    Text,

    /// <summary>Shown through a conversion to PDF (or a picture) when one of the installed engines has a way there.</summary>
    Converted,
}

public static class PreviewKinds
{
    /// <summary>3D formats, each with its own reader.</summary>
    public static readonly IReadOnlySet<string> Models = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "stl", "obj", "ply", "3mf", "glb", "gltf", "fbx", "dae", "ifc", "skp",
    };

    private static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase)
    {
        "doc", "rtf", "docx", "docm", "dotx", "dotm", "pptx", "pptm", "potx", "potm", "ppsx", "ofd", "hwpx", "epub", "kepub", "mobi", "azw3", "azw",
        "prc", "fb2", "htmlz", "txtz", "mhtml",
    };

    private static readonly HashSet<string> Sheets = new(StringComparer.OrdinalIgnoreCase)
    {
        "xlsx", "xlsm", "xltx", "xls", "xlt", "ods", "csv", "tsv",
    };

    /// <summary>Text files that FormatRegistry doesn't know, as programs and settings write them.</summary>
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "cs", "csx", "vb", "fs", "c", "h", "cpp", "cc", "cxx", "hpp", "hxx", "m", "mm", "java", "kt", "kts", "scala", "groovy", "gradle",
        "js", "mjs", "cjs", "jsx", "tsx", "mts", "cts", "vue", "svelte", "astro", "css", "scss", "sass", "less", "py", "pyw", "pyi", "rb", "php",
        "go", "rs", "swift", "dart", "lua", "pl", "pm", "r", "jl", "ex", "exs", "erl", "hs", "ml", "clj", "lisp", "lsp", "scm", "el", "zig", "nim", "v",
        "sql", "sh", "bash", "zsh", "fish", "ps1", "psm1", "psd1", "bat", "cmd", "reg", "ini", "cfg", "conf", "config", "env", "properties",
        "editorconfig", "gitignore", "gitattributes", "dockerfile", "makefile", "mk", "cmake", "csproj", "vbproj", "fsproj", "sln", "slnx", "props", "targets",
        "xaml", "axaml", "resx", "xsd", "xsl", "xslt", "wsdl", "plist", "json5", "jsonc", "lock", "log", "diff", "patch", "tf", "hcl", "proto", "graphql", "gql",
        "glsl", "vert", "frag", "hlsl", "wgsl", "cl", "asm", "s", "nsi", "iss", "inf", "url", "desktop", "mtl", "gcode", "nc", "mcr", "ms", "rhk", "ghx",
        "cfm", "aspx", "jsp", "ejs", "hbs", "liquid", "twig", "pug", "bib", "cls", "sty", "srt", "vtt", "ass", "ssa", "lrc", "step", "stp", "iges", "igs", "arch",
    };

    /// <summary>The viewer for <paramref name="path"/>. Reads a few kilobytes at most.</summary>
    public static PreviewKind Of(string path)
    {
        if (Directory.Exists(path))
            return PreviewKind.Folder;
        var extension = Path.GetExtension(path).TrimStart('.');
        if (extension.Length == 0)
            extension = Path.GetFileName(path).TrimStart('.');
        if (extension.Equals("ts", StringComparison.OrdinalIgnoreCase))
            return IsTransportStream(path) ? PreviewKind.Video : PreviewKind.Text;
        if (Models.Contains(extension))
            return PreviewKind.Model;
        var format = FormatRegistry.Detect(path);
        if (format is null)
            return TextExtensions.Contains(extension) || LooksLikeText(path) ? PreviewKind.Text : PreviewKind.Info;
        if (format.Id is "svg" or "svgz")
            return PreviewKind.Svg;
        if (format.Id == "md")
            return PreviewKind.Markdown;
        if (Sheets.Contains(format.Id))
            return PreviewKind.Sheet;
        if (Documents.Contains(format.Id))
            return PreviewKind.Document;
        // Illustrator saves a PDF inside its file unless told not to.
        if (format.Id == "ai")
            return StartsWith(path, "%PDF"u8) ? PreviewKind.Pdf : PreviewKind.Converted;
        return format.Category switch
        {
            FormatCategory.Image => PreviewKind.Picture,
            FormatCategory.Pdf => PreviewKind.Pdf,
            FormatCategory.Cad => PreviewKind.Drawing,
            FormatCategory.Model3D => PreviewKind.Model,
            FormatCategory.Video => PreviewKind.Video,
            FormatCategory.Audio => PreviewKind.Audio,
            FormatCategory.Font => PreviewKind.Font,
            FormatCategory.Archive => PreviewKind.Archive,
            FormatCategory.Text or FormatCategory.Data or FormatCategory.Subtitle => PreviewKind.Text,
            FormatCategory.Geo => format.Id is "geojson" or "kml" or "gpx" ? PreviewKind.Text : PreviewKind.Info,
            _ when format.Id is "cbz" or "cbr" or "cb7" or "cbt" => PreviewKind.Archive,
            _ => PreviewKind.Converted,
        };
    }

    /// <summary>MPEG transport streams have a sync byte (0x47) every 188 bytes.</summary>
    private static bool IsTransportStream(string path)
    {
        var head = Head(path, 400);
        return head.Length > 376 && head[0] == 0x47 && head[188] == 0x47 && head[376] == 0x47;
    }

    private static bool StartsWith(string path, ReadOnlySpan<byte> signature) => Head(path, signature.Length).AsSpan().StartsWith(signature);

    /// <summary>No zero bytes and almost no control characters in the first kilobytes, or a UTF-16 byte order mark.</summary>
    internal static bool LooksLikeText(string path)
    {
        var head = Head(path, 4096);
        if (head.Length == 0)
            return false;
        if (head is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..])
            return true;
        var control = 0;
        foreach (var b in head)
        {
            if (b == 0)
                return false;
            if (b < 32 && b is not ((byte)'\t' or (byte)'\n' or (byte)'\r' or 12 or 27))
                control++;
        }
        return control * 100 <= head.Length;
    }

    private static byte[] Head(string path, int count)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, count);
            var buffer = new byte[count];
            var read = stream.ReadAtLeast(buffer, count, throwOnEndOfStream: false);
            return read == count ? buffer : buffer[..read];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
