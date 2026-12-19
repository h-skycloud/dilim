// Splits a flat polygon with holes into triangles: each hole is joined to the outline with a bridge, then ears are cut
// off one after another. Used for IFC, Collada and the 3D faces of drawings.

namespace Dilim.Engines.Preview;

/// <summary>A point in the plane of a polygon.</summary>
internal readonly record struct P2(double X, double Y)
{
    public static P2 operator -(P2 a, P2 b) => new(a.X - b.X, a.Y - b.Y);
    public static double Cross(P2 a, P2 b, P2 c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
}

/// <summary>A point or direction in space, in double precision.</summary>
internal readonly record struct P3(double X, double Y, double Z)
{
    public static P3 operator +(P3 a, P3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static P3 operator -(P3 a, P3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static P3 operator -(P3 a) => new(-a.X, -a.Y, -a.Z);
    public static P3 operator *(P3 a, double k) => new(a.X * k, a.Y * k, a.Z * k);
    public static double Dot(P3 a, P3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public static P3 Cross(P3 a, P3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    public double Length => Math.Sqrt(Dot(this, this));
    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);
    public override string ToString() => FormattableString.Invariant($"({X}, {Y}, {Z})");

    public P3 Unit(P3 otherwise)
    {
        var length = Length;
        return length > 1e-300 && double.IsFinite(length) ? this * (1 / length) : otherwise;
    }

    /// <summary>Newell's normal of a loop: right for concave and slightly bent polygons too. Its length is twice the area.</summary>
    public static P3 Newell(IReadOnlyList<P3> loop)
    {
        double x = 0, y = 0, z = 0;
        // Around the first corner: far from zero the products would lose their digits.
        var zero = loop.Count > 0 ? loop[0] : default;
        for (var i = 0; i < loop.Count; i++)
        {
            var a = loop[i] - zero;
            var b = loop[(i + 1) % loop.Count] - zero;
            x += (a.Y - b.Y) * (a.Z + b.Z);
            y += (a.Z - b.Z) * (a.X + b.X);
            z += (a.X - b.X) * (a.Y + b.Y);
        }
        return new P3(x, y, z);
    }
}

internal static class PolygonMesher
{
    /// <summary>
    /// Triangles of the first loop minus the others, as indices into all loops joined end to end. They turn the way the
    /// first loop does.
    /// </summary>
    public static List<int> Triangulate(IReadOnlyList<IReadOnlyList<P2>> loops)
    {
        var result = new List<int>();
        if (loops.Count == 0 || loops[0].Count < 3)
            return result;
        var points = new List<P2>();
        var ring = new List<int>();
        var turned = Area(loops[0]) < 0;
        Append(loops[0], turned, ring);
        var holes = new List<List<int>>();
        for (var i = 1; i < loops.Count; i++)
        {
            var hole = new List<int>();
            if (loops[i].Count >= 3)
                Append(loops[i], Area(loops[i]) > 0, hole); // the other way round than the outline
            else
                points.AddRange(loops[i]);
            if (hole.Count > 0)
                holes.Add(hole);
        }
        // From the right: a hole further left may need a bridge over one that is joined already.
        foreach (var hole in holes.OrderByDescending(h => h.Max(i => points[i].X)))
            Join(points, ring, hole);
        Cut(points, ring, result);
        if (turned)
            for (var i = 0; i + 2 < result.Count; i += 3)
                (result[i + 1], result[i + 2]) = (result[i + 2], result[i + 1]);
        return result;

        void Append(IReadOnlyList<P2> loop, bool backwards, List<int> indices)
        {
            var first = points.Count;
            points.AddRange(loop);
            for (var i = 0; i < loop.Count; i++)
            {
                var index = first + (backwards ? loop.Count - 1 - i : i);
                // Without repeated corners: a closed loop often ends with its first point.
                if (indices.Count == 0 || !Same(points[indices[^1]], points[index]))
                    indices.Add(index);
            }
            while (indices.Count > 1 && Same(points[indices[0]], points[indices[^1]]))
                indices.RemoveAt(indices.Count - 1);
        }
    }

    private static bool Same(P2 a, P2 b) => a.X == b.X && a.Y == b.Y;

    internal static double Area(IReadOnlyList<P2> loop)
    {
        double area = 0;
        var zero = loop[0];
        for (var i = 1; i + 1 < loop.Count; i++)
            area += P2.Cross(zero, loop[i], loop[i + 1]);
        return area / 2;
    }

    /// <summary>Joins a hole to the ring at a corner of the ring that its rightmost point sees.</summary>
    private static void Join(List<P2> points, List<int> ring, List<int> hole)
    {
        var start = 0;
        for (var i = 1; i < hole.Count; i++)
            if (points[hole[i]].X > points[hole[start]].X)
                start = i;
        var m = points[hole[start]];

        // The edge hit first by a ray to the right.
        var bestX = double.PositiveInfinity;
        var candidate = -1;
        for (var i = 0; i < ring.Count; i++)
        {
            var a = points[ring[i]];
            var b = points[ring[(i + 1) % ring.Count]];
            if (a.Y > m.Y == b.Y > m.Y && a.Y != m.Y && b.Y != m.Y || a.Y == b.Y)
                continue;
            if (m.Y < Math.Min(a.Y, b.Y) || m.Y > Math.Max(a.Y, b.Y))
                continue;
            var x = a.X + (m.Y - a.Y) / (b.Y - a.Y) * (b.X - a.X);
            if (x < m.X - 1e-12 * Math.Abs(m.X) || x >= bestX)
                continue;
            bestX = x;
            candidate = a.X > b.X ? i : (i + 1) % ring.Count;
        }
        if (candidate < 0)
        {
            // Outside the outline (damaged data): the nearest corner will do.
            var nearest = double.PositiveInfinity;
            for (var i = 0; i < ring.Count; i++)
            {
                var d = points[ring[i]] - m;
                var distance = d.X * d.X + d.Y * d.Y;
                if (distance < nearest)
                    (nearest, candidate) = (distance, i);
            }
        }
        else
        {
            // A corner inside the triangle between the two would be crossed: take the one closest to the ray.
            var hit = new P2(bestX, m.Y);
            var p = points[ring[candidate]];
            if (!Same(p, hit))
            {
                var best = double.PositiveInfinity;
                var chosen = candidate;
                for (var i = 0; i < ring.Count; i++)
                {
                    var r = points[ring[i]];
                    if (Same(r, p) || r.X < m.X)
                        continue;
                    if (!(p.Y < m.Y ? Inside(r, m, p, hit) : Inside(r, m, hit, p)))
                        continue;
                    var slope = Math.Abs(r.Y - m.Y) / Math.Max(1e-300, r.X - m.X);
                    var previous = points[ring[(i + ring.Count - 1) % ring.Count]];
                    var next = points[ring[(i + 1) % ring.Count]];
                    // Only a corner pointing inwards can hide the other one.
                    if (slope < best && P2.Cross(previous, r, next) <= 0)
                        (best, chosen) = (slope, i);
                }
                candidate = chosen;
            }
        }

        var bridge = new List<int>(hole.Count + 2);
        for (var i = 0; i <= hole.Count; i++)
            bridge.Add(hole[(start + i) % hole.Count]);
        bridge.Add(ring[candidate]);
        ring.InsertRange(candidate + 1, bridge);
    }

    private static bool Inside(P2 p, P2 a, P2 b, P2 c) => P2.Cross(a, b, p) >= 0 && P2.Cross(b, c, p) >= 0 && P2.Cross(c, a, p) >= 0;

    private static void Cut(List<P2> points, List<int> ring, List<int> result)
    {
        var n = ring.Count;
        if (n < 3)
            return;
        var next = new int[n];
        var previous = new int[n];
        for (var i = 0; i < n; i++)
        {
            next[i] = (i + 1) % n;
            previous[i] = (i + n - 1) % n;
        }
        var left = n;
        var at = 0;
        var failures = 0;
        while (left > 3)
        {
            int a = previous[at], c = next[at];
            P2 pa = points[ring[a]], pb = points[ring[at]], pc = points[ring[c]];
            var cross = P2.Cross(pa, pb, pc);
            // After a full round without an ear the polygon crosses itself: cut whatever comes, so that it ends.
            var forced = failures > left;
            var ear = cross > 0 || forced;
            if (cross == 0 && !forced)
            {
                // A corner on a straight line carries no area.
                Remove(at);
                at = c;
                failures = 0;
                continue;
            }
            if (ear && !forced)
            {
                double minX = Math.Min(pa.X, Math.Min(pb.X, pc.X)), maxX = Math.Max(pa.X, Math.Max(pb.X, pc.X));
                double minY = Math.Min(pa.Y, Math.Min(pb.Y, pc.Y)), maxY = Math.Max(pa.Y, Math.Max(pb.Y, pc.Y));
                for (var i = next[c]; i != a; i = next[i])
                {
                    var p = points[ring[i]];
                    if (p.X < minX || p.X > maxX || p.Y < minY || p.Y > maxY || Same(p, pa) || Same(p, pb) || Same(p, pc))
                        continue;
                    if (Inside(p, pa, pb, pc))
                    {
                        ear = false;
                        break;
                    }
                }
            }
            if (ear)
            {
                if (cross > 0)
                    result.AddRange([ring[a], ring[at], ring[c]]);
                Remove(at);
                at = next[c]; // not the neighbour: thin fans look poor and are slow
                failures = 0;
            }
            else
            {
                at = c;
                failures++;
            }
        }
        if (P2.Cross(points[ring[previous[at]]], points[ring[at]], points[ring[next[at]]]) != 0)
            result.AddRange([ring[previous[at]], ring[at], ring[next[at]]]);

        void Remove(int i)
        {
            next[previous[i]] = next[i];
            previous[next[i]] = previous[i];
            left--;
        }
    }

    /// <summary>The same for loops in space: they are laid into their plane first.</summary>
    public static List<int> Triangulate(IReadOnlyList<IReadOnlyList<P3>> loops)
    {
        var normal = P3.Newell(loops[0]);
        double x = Math.Abs(normal.X), y = Math.Abs(normal.Y), z = Math.Abs(normal.Z);
        // Leaving out the axis the face looks along keeps every other digit.
        P2 Flat(P3 p) => x >= y && x >= z ? (normal.X >= 0 ? new(p.Y, p.Z) : new(p.Z, p.Y))
            : y >= z ? (normal.Y >= 0 ? new(p.Z, p.X) : new(p.X, p.Z))
            : normal.Z >= 0 ? new(p.X, p.Y) : new(p.Y, p.X);
        var zero = loops[0][0];
        return Triangulate([.. loops.Select(l => (IReadOnlyList<P2>)l.Select(p => Flat(p - zero)).ToArray())]);
    }
}
