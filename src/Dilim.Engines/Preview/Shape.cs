// Solids made of flat convex faces, and taking one away from another: that is how a wall gets its windows and the
// slanted edge under a roof.

namespace Dilim.Engines.Preview;

/// <summary>Faces over shared points. Every face is convex; their corners run anticlockwise seen from outside.</summary>
internal sealed class Shape
{
    public List<P3> Points { get; init; } = [];
    public List<int> Corners { get; init; } = [];

    /// <summary>Where each face ends in <see cref="Corners"/>.</summary>
    public List<int> Ends { get; init; } = [];

    public int FaceCount => Ends.Count;

    public void Add(ReadOnlySpan<int> face)
    {
        Corners.AddRange(face);
        Ends.Add(Corners.Count);
    }

    /// <summary>Any flat polygon, with holes or not. Convex ones stay whole.</summary>
    public void AddPolygon(IReadOnlyList<IReadOnlyList<P3>> loops)
    {
        if (loops.Count == 0 || loops[0].Count < 3)
            return;
        var first = Points.Count;
        foreach (var loop in loops)
            Points.AddRange(loop);
        if (loops.Count == 1 && (loops[0].Count == 3 || IsConvex(loops[0])))
        {
            for (var i = 0; i < loops[0].Count; i++)
                Corners.Add(first + i);
            Ends.Add(Corners.Count);
            return;
        }
        var triangles = PolygonMesher.Triangulate(loops);
        for (var i = 0; i + 2 < triangles.Count; i += 3)
            Add([first + triangles[i], first + triangles[i + 1], first + triangles[i + 2]]);
    }

    private static bool IsConvex(IReadOnlyList<P3> loop)
    {
        if (loop.Count > 64)
            return false;
        var normal = P3.Newell(loop);
        var size = normal.Length;
        var turned = 0.0;
        for (var i = 0; i < loop.Count; i++)
        {
            var a = loop[(i + 1) % loop.Count] - loop[i];
            var b = loop[(i + 2) % loop.Count] - loop[(i + 1) % loop.Count];
            var turn = P3.Dot(P3.Cross(a, b), normal);
            if (turn < -1e-9 * size * size)
                return false;
            if (a.Length is > 0 and var la && b.Length is > 0 and var lb)
                turned += Math.Acos(Math.Clamp(P3.Dot(a, b) / (la * lb), -1, 1));
        }
        return turned < 2 * Math.PI + 0.1; // a star turns further
    }

    public void Append(Shape other)
    {
        int points = Points.Count, corners = Corners.Count;
        Points.AddRange(other.Points);
        foreach (var corner in other.Corners)
            Corners.Add(corner + points);
        foreach (var end in other.Ends)
            Ends.Add(end + corners);
    }

    /// <summary>Turns every face over.</summary>
    public void Flip()
    {
        var from = 0;
        foreach (var end in Ends)
        {
            Corners.Reverse(from, end - from);
            from = end;
        }
    }

    public double Volume()
    {
        if (Points.Count == 0)
            return 0;
        double volume = 0;
        var zero = Points[0];
        var from = 0;
        foreach (var end in Ends)
        {
            for (var i = from + 1; i + 1 < end; i++)
                volume += P3.Dot(Points[Corners[from]] - zero, P3.Cross(Points[Corners[i]] - zero, Points[Corners[i + 1]] - zero));
            from = end;
        }
        return volume / 6;
    }

    public (P3 Min, P3 Max) Bounds()
    {
        double ax = double.MaxValue, ay = double.MaxValue, az = double.MaxValue, bx = double.MinValue, by = double.MinValue, bz = double.MinValue;
        foreach (var p in Points)
        {
            (ax, ay, az) = (Math.Min(ax, p.X), Math.Min(ay, p.Y), Math.Min(az, p.Z));
            (bx, by, bz) = (Math.Max(bx, p.X), Math.Max(by, p.Y), Math.Max(bz, p.Z));
        }
        return (new P3(ax, ay, az), new P3(bx, by, bz));
    }
}

/// <summary>One face on its way through a <see cref="SolidTree"/>.</summary>
internal sealed class Facet
{
    public readonly P3[] Corners;
    public readonly P3 Normal;
    public readonly double Distance;

    public Facet(P3[] corners, P3 normal, double distance) => (Corners, Normal, Distance) = (corners, normal, distance);

    public static Facet? Of(P3[] corners)
    {
        var normal = P3.Newell(corners);
        if (!(normal.Length > 0) || !normal.IsFinite)
            return null;
        normal = normal.Unit(default);
        double distance = 0;
        foreach (var corner in corners)
            distance += P3.Dot(normal, corner);
        return new Facet(corners, normal, distance / corners.Length);
    }
}

/// <summary>The space divided by the faces of a solid: tells which part of a face lies inside.</summary>
internal sealed class SolidTree
{
    /// <summary>More faces than this would take longer than the preview may.</summary>
    public const int MostFaces = 3000;

    private readonly Facet _plane;
    private readonly SolidTree? _front, _back;
    private readonly double _tolerance;

    private SolidTree(List<Facet> facets, double tolerance, int depth)
    {
        _tolerance = tolerance;
        _plane = facets[facets.Count / 2];
        var front = new List<Facet>();
        var back = new List<Facet>();
        foreach (var facet in facets)
            Split(facet, front, back, null);
        if (front.Count > 0 && depth < MostFaces)
            _front = new SolidTree(front, tolerance, depth + 1);
        if (back.Count > 0 && depth < MostFaces)
            _back = new SolidTree(back, tolerance, depth + 1);
    }

    public static SolidTree? Of(List<Facet> facets, double tolerance) => facets.Count is 0 or > MostFaces ? null : new SolidTree(facets, tolerance, 0);

    /// <summary>Divides a face at this plane; one lying in it goes to <paramref name="flat"/> (or nowhere).</summary>
    private void Split(Facet facet, List<Facet> front, List<Facet> back, List<Facet>? flat)
    {
        Span<double> sides = facet.Corners.Length <= 64 ? stackalloc double[facet.Corners.Length] : new double[facet.Corners.Length];
        bool before = false, behind = false;
        for (var i = 0; i < sides.Length; i++)
        {
            sides[i] = P3.Dot(_plane.Normal, facet.Corners[i]) - _plane.Distance;
            before |= sides[i] > _tolerance;
            behind |= sides[i] < -_tolerance;
        }
        if (!before && !behind)
        {
            flat?.Add(facet);
            return;
        }
        if (!behind)
        {
            front.Add(facet);
            return;
        }
        if (!before)
        {
            back.Add(facet);
            return;
        }
        var f = new List<P3>(sides.Length + 1);
        var b = new List<P3>(sides.Length + 1);
        for (var i = 0; i < sides.Length; i++)
        {
            var j = (i + 1) % sides.Length;
            var corner = facet.Corners[i];
            if (sides[i] >= -_tolerance)
                f.Add(corner);
            if (sides[i] <= _tolerance)
                b.Add(corner);
            if (sides[i] > _tolerance && sides[j] < -_tolerance || sides[i] < -_tolerance && sides[j] > _tolerance)
            {
                var cut = corner + (facet.Corners[j] - corner) * (sides[i] / (sides[i] - sides[j]));
                f.Add(cut);
                b.Add(cut);
            }
        }
        if (f.Count >= 3)
            front.Add(new Facet([.. f], facet.Normal, facet.Distance));
        if (b.Count >= 3)
            back.Add(new Facet([.. b], facet.Normal, facet.Distance));
    }

    /// <summary>What to do with a face that lies in a face of the solid: 1 looks in front of it, -1 behind it.</summary>
    public delegate int InPlane(bool sameDirection);

    /// <summary>The pieces of a face inside or outside of the solid.</summary>
    public void Clip(Facet facet, bool inside, InPlane rule, List<Facet> kept)
    {
        List<Facet> front = [], back = [], flat = [];
        Split(facet, front, back, flat);
        foreach (var piece in flat)
            (rule(P3.Dot(piece.Normal, _plane.Normal) > 0) > 0 ? front : back).Add(piece);
        foreach (var piece in front)
        {
            if (_front is not null)
                _front.Clip(piece, inside, rule, kept);
            else if (!inside)
                kept.Add(piece);
        }
        foreach (var piece in back)
        {
            if (_back is not null)
                _back.Clip(piece, inside, rule, kept);
            else if (inside)
                kept.Add(piece);
        }
    }
}

internal static class SolidMath
{
    private sealed record Tool(List<Facet> Facets, SolidTree Tree, P3 Min, P3 Max);

    /// <summary>A solid without the others. What is too large or not a solid is returned as it is.</summary>
    public static Shape Subtract(Shape solid, IReadOnlyList<Shape> tools)
    {
        if (solid.FaceCount == 0 || tools.Count == 0)
            return solid;
        var (min, max) = solid.Bounds();
        var tolerance = Tolerance(min, max);
        var cutters = new List<Tool>();
        foreach (var tool in tools)
        {
            var (a, b) = tool.Bounds();
            if (tool.FaceCount is 0 or > SolidTree.MostFaces || !Touches(min, max, a, b, tolerance))
                continue;
            var facets = Facets(tool);
            if (SolidTree.Of(facets, tolerance) is { } tree)
                cutters.Add(new Tool(facets, tree, a, b));
        }
        if (cutters.Count == 0)
            return solid;
        var body = Facets(solid);

        // The faces of the solid, without what lies in one of the others. A face that loses nothing stays whole.
        var result = new List<Facet>();
        foreach (var face in body)
        {
            var pieces = new List<Facet> { face };
            foreach (var cutter in cutters)
            {
                var next = new List<Facet>();
                foreach (var piece in pieces)
                {
                    if (!Touches(piece, cutter.Min, cutter.Max, tolerance))
                    {
                        next.Add(piece);
                        continue;
                    }
                    var kept = new List<Facet>();
                    cutter.Tree.Clip(piece, inside: false, same => same ? -1 : 1, kept);
                    next.AddRange(Whole(piece, kept) ? [piece] : kept);
                }
                pieces = next;
            }
            result.AddRange(pieces);
        }

        // The walls of each hole: the others' faces inside the solid, turned over.
        if (SolidTree.Of(body, tolerance) is { } tree2)
        {
            for (var i = 0; i < cutters.Count; i++)
            {
                foreach (var face in cutters[i].Facets)
                {
                    if (!Touches(face, min, max, tolerance))
                        continue;
                    var pieces = new List<Facet>();
                    tree2.Clip(face, inside: true, _ => 1, pieces);
                    if (Whole(face, pieces))
                        pieces = [face];
                    for (var j = 0; j < cutters.Count && pieces.Count > 0; j++)
                    {
                        if (j == i || !Touches(cutters[i].Min, cutters[i].Max, cutters[j].Min, cutters[j].Max, tolerance))
                            continue;
                        var next = new List<Facet>();
                        var first = i < j;
                        foreach (var piece in pieces)
                            cutters[j].Tree.Clip(piece, inside: false, same => same && first ? 1 : -1, next);
                        pieces = next;
                    }
                    foreach (var piece in pieces)
                    {
                        var corners = piece.Corners.Reverse().ToArray();
                        result.Add(new Facet(corners, -piece.Normal, -piece.Distance));
                    }
                }
            }
        }
        return ToShape(result);
    }

    /// <summary>What two solids have in common.</summary>
    public static Shape Intersect(Shape a, Shape b)
    {
        var (min, max) = a.Bounds();
        var tolerance = Tolerance(min, max);
        List<Facet> facetsA = Facets(a), facetsB = Facets(b);
        if (SolidTree.Of(facetsA, tolerance) is not { } treeA || SolidTree.Of(facetsB, tolerance) is not { } treeB)
            return a;
        var result = new List<Facet>();
        foreach (var face in facetsA)
            treeB.Clip(face, inside: true, same => same ? -1 : 1, result);
        foreach (var face in facetsB)
            treeA.Clip(face, inside: true, _ => 1, result);
        return ToShape(result);
    }

    private static double Tolerance(P3 min, P3 max) => Math.Max((max - min).Length * 1e-6, 1e-12);

    private static bool Touches(P3 aMin, P3 aMax, P3 bMin, P3 bMax, double t) =>
        aMin.X <= bMax.X + t && bMin.X <= aMax.X + t && aMin.Y <= bMax.Y + t && bMin.Y <= aMax.Y + t && aMin.Z <= bMax.Z + t && bMin.Z <= aMax.Z + t;

    private static bool Touches(Facet facet, P3 min, P3 max, double t)
    {
        var first = facet.Corners[0];
        P3 a = first, b = first;
        foreach (var p in facet.Corners)
        {
            a = new P3(Math.Min(a.X, p.X), Math.Min(a.Y, p.Y), Math.Min(a.Z, p.Z));
            b = new P3(Math.Max(b.X, p.X), Math.Max(b.Y, p.Y), Math.Max(b.Z, p.Z));
        }
        return Touches(a, b, min, max, t);
    }

    /// <summary>The pieces make up the whole face again.</summary>
    private static bool Whole(Facet face, List<Facet> pieces)
    {
        if (pieces.Count == 0)
            return false;
        if (pieces.Count == 1 && ReferenceEquals(pieces[0], face))
            return true;
        var area = P3.Newell(face.Corners).Length;
        return Math.Abs(area - pieces.Sum(p => P3.Newell(p.Corners).Length)) < area * 1e-6;
    }

    private static List<Facet> Facets(Shape shape)
    {
        // Seen from the wrong side everything would be outside.
        var turned = shape.Volume() < 0;
        var facets = new List<Facet>(shape.FaceCount);
        var from = 0;
        foreach (var end in shape.Ends)
        {
            var corners = new P3[end - from];
            for (var i = 0; i < corners.Length; i++)
                corners[i] = shape.Points[shape.Corners[turned ? end - 1 - i : from + i]];
            if (Facet.Of(corners) is { } facet)
                facets.Add(facet);
            from = end;
        }
        return facets;
    }

    private static Shape ToShape(List<Facet> facets)
    {
        var shape = new Shape();
        foreach (var facet in facets)
        {
            var first = shape.Points.Count;
            shape.Points.AddRange(facet.Corners);
            for (var i = 0; i < facet.Corners.Length; i++)
                shape.Corners.Add(first + i);
            shape.Ends.Add(shape.Corners.Count);
        }
        return shape;
    }
}
