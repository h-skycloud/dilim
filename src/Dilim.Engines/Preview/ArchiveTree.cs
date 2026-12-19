// What is inside an archive, as folders and files. Only the listing is read; nothing is unpacked.

using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Dilim.Engines.Archives;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.Xz;

namespace Dilim.Engines.Preview;

internal sealed class ArchiveNode(string name, bool isFolder)
{
    public string Name { get; } = name;
    public bool IsFolder { get; } = isFolder;
    public long Size { get; internal set; }
    public DateTime? Modified { get; internal set; }
    public bool Encrypted { get; internal set; }
    public List<ArchiveNode> Children { get; } = [];
    internal Dictionary<string, ArchiveNode>? Index;
}

internal sealed class ArchiveTree
{
    /// <summary>With more than this, the names alone would fill the memory.</summary>
    private const int MostEntries = 400_000;

    public ArchiveNode Root { get; } = new("", isFolder: true);
    public int Files { get; private set; }
    public int Folders { get; private set; }
    public long Size => Root.Size;
    public bool Encrypted { get; private set; }

    /// <summary>The listing stopped early (a compressed tar has to be unpacked to be listed).</summary>
    public bool Cut { get; private set; }

    public static async Task<ArchiveTree> ReadAsync(string path, string format, CancellationToken ct)
    {
        var tree = new ArchiveTree();
        var read = format switch
        {
            "zip" or "cbz" => await Task.Run(() => tree.TryZip(path, ct), ct).ConfigureAwait(false),
            "tar" or "cbt" or "tgz" or "tbz2" or "txz" => await Task.Run(() => tree.TryTar(path, ct), ct).ConfigureAwait(false),
            _ => false,
        };
        if (!read)
        {
            var tool = SevenZip.Locate() ?? throw new InvalidOperationException("7-Zip was not found (engines/7zip).");
            IReadOnlyList<SevenZipEntry> entries;
            try
            {
                entries = await tool.TryListAsync(path, ct).ConfigureAwait(false);
            }
            catch (InvalidDataException ex) when (ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("preview.protected", ex); // even the names are encrypted
            }
            foreach (var entry in entries)
                tree.Add(entry.Path, entry.IsFolder, entry.Size, entry.Modified, entry.IsEncrypted);
        }
        tree.Finish(tree.Root);
        return tree;
    }

    private bool TryZip(string path, CancellationToken ct)
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            // Names without the UTF-8 mark were written in the DOS code page of the system (857 for Turkish).
            var page = CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false, Encoding.GetEncoding(page > 1 ? page : 437));
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                Add(entry.FullName, entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'), entry.Length,
                    entry.LastWriteTime.Year > 1980 ? entry.LastWriteTime.DateTime : null, entry.IsEncrypted);
            }
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or NotSupportedException or EndOfStreamException)
        {
            Forget(); // damaged or unusual: 7-Zip knows more kinds
            return false;
        }
    }

    private bool TryTar(string path, CancellationToken ct)
    {
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 18, FileOptions.SequentialScan);
            Span<byte> head = stackalloc byte[6];
            stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            stream.Position = 0;
            // By its first bytes: a .tgz may be anything.
            using Stream open = head switch
            {
                [0x1F, 0x8B, ..] => new GZipStream(stream, CompressionMode.Decompress),
                [(byte)'B', (byte)'Z', (byte)'h', ..] => new BZip2Stream(stream, SharpCompress.Compressors.CompressionMode.Decompress, true),
                [0xFD, (byte)'7', (byte)'z', (byte)'X', (byte)'Z', ..] => new XZStream(stream),
                _ => new BufferedStream(stream),
            };
            using var reader = new TarReader(open);
            while (reader.GetNextEntry() is { } entry)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.EntryType is not (TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes))
                    Add(entry.Name, entry.EntryType == TarEntryType.Directory, Math.Max(0, entry.Length), entry.ModificationTime.LocalDateTime, encrypted: false);
                if (watch.Elapsed.TotalSeconds > 4)
                {
                    Cut = true;
                    break;
                }
            }
            return Root.Children.Count > 0;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or UnauthorizedAccessException or OutOfMemoryException))
        {
            if (Root.Children.Count > 0)
            {
                Cut = true;
                return true;
            }
            Forget();
            return false;
        }
    }

    private void Forget()
    {
        Root.Children.Clear();
        Root.Index = null;
        (Files, Folders, Encrypted) = (0, 0, false);
    }

    internal void Add(string path, bool isFolder, long size, DateTime? modified, bool encrypted)
    {
        if (Files + Folders >= MostEntries)
        {
            Cut = true;
            return;
        }
        var parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var node = Root;
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i] == ".")
                continue;
            var last = i == parts.Length - 1;
            node.Index ??= new Dictionary<string, ArchiveNode>(StringComparer.Ordinal);
            if (!node.Index.TryGetValue(parts[i], out var child))
            {
                node.Index[parts[i]] = child = new ArchiveNode(parts[i], !last || isFolder);
                node.Children.Add(child);
                if (child.IsFolder)
                    Folders++;
                else
                    Files++;
            }
            if (last)
                (child.Size, child.Modified, child.Encrypted) = (child.IsFolder ? 0 : size, modified, encrypted);
            node = child;
        }
        Encrypted |= encrypted;
    }

    /// <summary>Sizes of the folders; folders first, names as the file manager sorts them.</summary>
    private void Finish(ArchiveNode node)
    {
        node.Index = null;
        foreach (var child in node.Children)
        {
            if (child.IsFolder)
                Finish(child);
            node.Size += child.Size;
        }
        node.Children.Sort((a, b) => a.IsFolder != b.IsFolder ? (a.IsFolder ? -1 : 1) : Names.Compare(a.Name, b.Name));
    }

    private static readonly StringComparer Names = StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
}
