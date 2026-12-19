// A 3D model as the graphics card wants it: one array of vertices, one of indices, a few batches with the same texture,
// and the lines where two faces meet at an angle, which make a building or a machine part readable.

using System.Numerics;
using System.Runtime.InteropServices;
using Dilim.Engines.Models3D;

namespace Dilim.Engines.Preview;

/// <summary>A model and the lines that belong to it (loose edges of SketchUp, wires of a drawing).</summary>
internal sealed class PreviewModel
{
    public required Model3D Model { get; init; }

    /// <summary>Pairs of points: x, y, z, x, y, z per line.</summary>
    public List<float> Lines { get; } = [];

    /// <summary>What was left out, for the header ("3 parts of an unknown kind").</summary>
    public int Skipped { get; set; }

    /// <summary>The file doesn't say what its numbers mean (STL, OBJ, many drawings).</summary>
    public bool Unitless { get; init; }

    /// <summary>One line per extra fact ("IFC4").</summary>
    public string Kind { get; init; } = "";
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct GpuVertex
{
    public Vector3 Position;
    public uint Normal; // four signed bytes; zero means "flat": the shader takes the face's own direction
    public uint Color;  // sRGB, R in the lowest byte
    public Vector2 Uv;

    public const int Size = 28;
}

/// <param name="First">Position of the first index.</param>
/// <param name="Count">Number of indices.</param>
/// <param name="Texture">The picture on its faces, or null.</param>
/// <param name="Transparent">Drawn after everything else, blended.</param>
internal readonly record struct GpuBatch(int First, int Count, Texture3D? Texture, bool Transparent);

internal sealed class GpuModel
{
    /// <summary>Above this, looking for the edges takes longer than anybody waits, and they would fill the picture anyway.</summary>
    private const int MostTrianglesWithEdges = 2_500_000;
    private const float CreaseCosine = 0.906f; // 25°

    private static readonly Vector4 DefaultColor = new(0.80f, 0.81f, 0.83f, 1);

    public GpuVertex[] Vertices { get; private init; } = [];
    public uint[] Indices { get; private init; } = [];
    public IReadOnlyList<GpuBatch> Batches { get; private init; } = [];

    /// <summary>x, y, z per line end, around <see cref="Center"/> like the vertices.</summary>
    public float[] Edges { get; private init; } = [];

    /// <summary>The middle of the model; the vertices are stored around it.</summary>
    public Vector3 Center { get; private init; }

    public Vector3 Size { get; private init; }
    public float Radius { get; private init; }
    public int TriangleCount => Indices.Length / 3;

    /// <summary>False for scans and other rough surfaces, where nearly every edge is a crease.</summary>
    public bool EdgesHelp { get; private init; }

    public static GpuModel Build(PreviewModel source, CancellationToken ct)
    {
        var model = source.Model;
        var (min, max) = Bounds(model, source.Lines);
        var center = (min + max) / 2;

        // Parts with the same texture and transparency become one batch.
        var groups = model.Parts
            .Where(p => p.TriangleCount > 0)
            .GroupBy(p =>
            {
                var material = model.MaterialOf(p);
                return (Texture: p.TexCoords is null ? null : material?.BaseColorTexture, Transparent: material is { BaseColor.W: < 0.98f } || IsTransparent(p));
            })
            .OrderBy(g => g.Key.Transparent)
            .ToList();
        var vertices = new GpuVertex[model.VertexCount];
        var indices = new uint[model.TriangleCount * 3];
        var batches = new List<GpuBatch>();
        var copies = new List<(MeshPart Part, int FirstVertex, int FirstIndex, uint Color)>();
        int vertex = 0, index = 0;
        foreach (var group in groups)
        {
            var first = index;
            foreach (var part in group)
            {
                var color = Pack(MeshMath.LinearToSrgb(model.MaterialOf(part)?.BaseColor ?? MeshMath.SrgbToLinear(DefaultColor)));
                copies.Add((part, vertex, index, color));
                vertex += part.VertexCount;
                index += part.TriangleCount * 3;
            }
            batches.Add(new GpuBatch(first, index - first, group.Key.Texture, group.Key.Transparent));
        }
        Parallel.ForEach(copies, new ParallelOptions { CancellationToken = ct }, copy =>
        {
            var (part, firstVertex, firstIndex, color) = copy;
            for (var i = 0; i < part.VertexCount; i++)
            {
                vertices[firstVertex + i] = new GpuVertex
                {
                    Position = part.Position(i) - center,
                    Normal = part.Normals is null ? 0 : PackNormal(part.Normal(i)),
                    Color = part.Colors is null ? color : Pack(part.Color(i)),
                    Uv = part.TexCoord(i),
                };
            }
            var from = part.IndexSpan;
            for (var i = 0; i < from.Length; i++)
                indices[firstIndex + i] = (uint)(firstVertex + from[i]);
        });

        var triangles = indices.Length / 3;
        var edges = triangles is > 0 and <= MostTrianglesWithEdges ? Creases(vertices, indices, Math.Max((max - min).Length(), 1e-9f), ct) : [];
        var helps = edges.Count / 6 < Math.Max(400, triangles * 1.2);
        for (var i = 0; i + 5 < source.Lines.Count; i += 6)
        {
            for (var end = 0; end < 2; end++)
            {
                edges.Add(source.Lines[i + end * 3] - center.X);
                edges.Add(source.Lines[i + end * 3 + 1] - center.Y);
                edges.Add(source.Lines[i + end * 3 + 2] - center.Z);
            }
        }
        return new GpuModel
        {
            Vertices = vertices, Indices = indices, Batches = batches, Edges = [.. edges], Center = center, Size = max - min,
            Radius = Math.Max((max - min).Length() / 2, 1e-6f), EdgesHelp = helps || triangles == 0,
        };
    }

    private static bool IsTransparent(MeshPart part)
    {
        if (part.Colors is null)
            return false;
        for (var i = 3; i < part.Colors.Count; i += 4)
            if (part.Colors[i] < 0.98f)
                return true;
        return false;
    }

    private static (Vector3 Min, Vector3 Max) Bounds(Model3D model, List<float> lines)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        void Add(ReadOnlySpan<float> p)
        {
            for (var i = 0; i + 2 < p.Length; i += 3)
            {
                var v = new Vector3(p[i], p[i + 1], p[i + 2]);
                if (!float.IsFinite(v.X + v.Y + v.Z))
                    continue;
                min = Vector3.Min(min, v);
                max = Vector3.Max(max, v);
            }
        }
        foreach (var part in model.Parts)
            Add(part.PositionSpan);
        Add(CollectionsMarshal.AsSpan(lines));
        return min.X > max.X ? (Vector3.Zero, Vector3.One) : (min, max);
    }

    internal static uint Pack(Vector4 srgb) =>
        (uint)(MeshMath.ToByte(srgb.X) | MeshMath.ToByte(srgb.Y) << 8 | MeshMath.ToByte(srgb.Z) << 16 | MeshMath.ToByte(srgb.W) << 24);

    private static uint PackNormal(Vector3 n)
    {
        var length = n.Length();
        if (!(length > 1e-12f))
            return 0;
        n *= 127 / length;
        return (uint)((byte)(sbyte)MathF.Round(n.X) | (byte)(sbyte)MathF.Round(n.Y) << 8 | (byte)(sbyte)MathF.Round(n.Z) << 16);
    }

    // ───────── Edges ─────────

    /// <summary>
    /// The lines where two faces meet at more than 25°, or where a surface ends. Faces that share only a part of an edge
    /// (a wall cut for a window) are compared along the line they have in common.
    /// </summary>
    private static List<float> Creases(GpuVertex[] vertices, uint[] indices, float diagonal, CancellationToken ct)
    {
        // The same corner is stored once per face: give equal positions one number.
        var step = diagonal * 2e-6f;
        var numbers = new int[vertices.Length];
        var places = new Dictionary<(int, int, int), int>(vertices.Length / 2);
        var points = new List<Vector3>();
        for (var i = 0; i < vertices.Length; i++)
        {
            if ((i & 0xFFFF) == 0)
                ct.ThrowIfCancellationRequested();
            var p = vertices[i].Position;
            var key = ((int)MathF.Round(p.X / step), (int)MathF.Round(p.Y / step), (int)MathF.Round(p.Z / step));
            if (!places.TryGetValue(key, out var number))
            {
                number = points.Count;
                places[key] = number;
                points.Add(p);
            }
            numbers[i] = number;
        }

        // Per edge the first face's direction, and whether a crease or only faces in line with it were found.
        var edges = new Dictionary<(int, int), (Vector3 Normal, byte Faces, bool Crease)>(indices.Length / 2);
        for (var i = 0; i + 2 < indices.Length; i += 3)
        {
            if ((i & 0xFFFF) == 0)
                ct.ThrowIfCancellationRequested();
            int a = numbers[indices[i]], b = numbers[indices[i + 1]], c = numbers[indices[i + 2]];
            if (a == b || b == c || a == c)
                continue;
            var normal = Vector3.Cross(points[b] - points[a], points[c] - points[a]);
            var length = normal.Length();
            if (!(length > 0))
                continue;
            normal /= length;
            Edge(a, b);
            Edge(b, c);
            Edge(c, a);

            void Edge(int from, int to)
            {
                var key = from < to ? (from, to) : (to, from);
                ref var edge = ref CollectionsMarshal.GetValueRefOrAddDefault(edges, key, out var known);
                if (!known)
                    edge.Normal = normal;
                else if (MathF.Abs(Vector3.Dot(edge.Normal, normal)) < CreaseCosine)
                    edge.Crease = true;
                if (edge.Faces < 255)
                    edge.Faces++;
            }
        }
        var result = new List<float>();
        var open = new List<(Vector3 A, Vector3 B, Vector3 Normal)>();
        foreach (var ((from, to), edge) in edges)
        {
            if (edge.Crease)
                Add(result, points[from], points[to]);
            else if (edge.Faces == 1)
                open.Add((points[from], points[to], edge.Normal));
        }
        AddOpen(result, open, step * 40, ct);
        return result;
    }

    private static void Add(List<float> list, Vector3 a, Vector3 b)
    {
        list.Add(a.X);
        list.Add(a.Y);
        list.Add(a.Z);
        list.Add(b.X);
        list.Add(b.Y);
        list.Add(b.Z);
    }

    /// <summary>
    /// Edges with a single face: the rim of a surface, or a long edge beside several short ones. Those on one line are
    /// laid over each other; where exactly two faces in the same plane meet there is nothing to draw.
    /// </summary>
    private static void AddOpen(List<float> result, List<(Vector3 A, Vector3 B, Vector3 Normal)> open, float tolerance, CancellationToken ct)
    {
        if (open.Count > 400_000)
        {
            foreach (var (a, b, _) in open)
                Add(result, a, b);
            return;
        }
        var lines = new Dictionary<(int, int, int, int, int, int), List<(float From, float To, Vector3 Normal)>>();
        var frames = new Dictionary<(int, int, int, int, int, int), (Vector3 Foot, Vector3 Direction)>();
        foreach (var (a, b, normal) in open)
        {
            var direction = Vector3.Normalize(b - a);
            if (direction.X < -1e-4f || MathF.Abs(direction.X) <= 1e-4f && (direction.Y < -1e-4f || MathF.Abs(direction.Y) <= 1e-4f && direction.Z < 0))
                direction = -direction;
            var foot = a - direction * Vector3.Dot(a, direction);
            var key = ((int)MathF.Round(direction.X * 2000), (int)MathF.Round(direction.Y * 2000), (int)MathF.Round(direction.Z * 2000),
                (int)MathF.Round(foot.X / tolerance), (int)MathF.Round(foot.Y / tolerance), (int)MathF.Round(foot.Z / tolerance));
            float from = Vector3.Dot(a, direction), to = Vector3.Dot(b, direction);
            if (!lines.TryGetValue(key, out var pieces))
            {
                lines[key] = pieces = [];
                frames[key] = (foot, direction);
            }
            pieces.Add((MathF.Min(from, to), MathF.Max(from, to), normal));
        }
        var cuts = new List<float>();
        foreach (var (key, pieces) in lines)
        {
            ct.ThrowIfCancellationRequested();
            var (foot, direction) = frames[key];
            if (pieces.Count == 1)
            {
                Add(result, foot + direction * pieces[0].From, foot + direction * pieces[0].To);
                continue;
            }
            cuts.Clear();
            foreach (var piece in pieces)
            {
                cuts.Add(piece.From);
                cuts.Add(piece.To);
            }
            cuts.Sort();
            float? started = null;
            for (var i = 0; i + 1 <= cuts.Count; i++)
            {
                var drawn = false;
                if (i + 1 < cuts.Count)
                {
                    if (cuts[i + 1] - cuts[i] < tolerance * 0.5f)
                        continue;
                    var middle = (cuts[i] + cuts[i + 1]) / 2;
                    var faces = 0;
                    var first = Vector3.Zero;
                    var crease = false;
                    foreach (var piece in pieces)
                    {
                        if (piece.From > middle || piece.To < middle)
                            continue;
                        if (faces++ == 0)
                            first = piece.Normal;
                        else if (MathF.Abs(Vector3.Dot(first, piece.Normal)) < CreaseCosine)
                            crease = true;
                    }
                    drawn = faces == 1 || crease;
                }
                if (drawn)
                    started ??= cuts[i];
                else if (started is { } start)
                {
                    Add(result, foot + direction * start, foot + direction * cuts[i]);
                    started = null;
                }
            }
        }
    }
}
