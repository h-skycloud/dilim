// The curved faces of IFC. The border of a face is laid into the flat (u, v) plane of its surface, divided into
// triangles there, and each triangle is halved until it follows the curve.

using static Dilim.Engines.Preview.IfcCurves;

namespace Dilim.Engines.Preview;

internal abstract class IfcSurface
{
    private const int MostTriangles = 40_000;

    /// <summary>The point of the surface at (u, v).</summary>
    protected abstract P3 At(double u, double v);

    /// <summary>Where a point of the surface lies. <paramref name="near"/> is its neighbour's place.</summary>
    protected abstract P2 Find(P3 point, P2? near);

    /// <summary>After how much u the surface meets itself again; 0: never.</summary>
    protected virtual double PeriodU => 0;
    protected virtual double PeriodV => 0;

    /// <summary>How long a step of 1 in u and v is, so that the triangles get a good shape.</summary>
    protected virtual P2 Stretch => new(1, 1);

    public static IfcSurface? Of(StepFile file, IfcCurves curves, int id)
    {
        var v = file.Values(id);
        switch (file.TypeOf(id))
        {
            case "IFCCYLINDRICALSURFACE":
                return new Turned(curves.Placement(Id(v, 0)), Number(v, 1), 0);
            case "IFCSPHERICALSURFACE":
                return new Ring(curves.Placement(Id(v, 0)), 0, Number(v, 1));
            case "IFCTOROIDALSURFACE":
                return new Ring(curves.Placement(Id(v, 0)), Number(v, 1), Number(v, 2));
            case "IFCBSPLINESURFACE" or "IFCBSPLINESURFACEWITHKNOTS" or "IFCRATIONALBSPLINESURFACEWITHKNOTS":
                return Free.Read(file, v);
            case "IFCSURFACEOFLINEAREXTRUSION":
            {
                var line = Profile(file, curves, Id(v, 0));
                return line.Count < 2 ? null : new Pulled(line, file.Point(Id(v, 2)).Unit(new P3(0, 0, 1)), Id(v, 1) is > 0 and var place ? curves.Placement(place) : Frame.Identity);
            }
            case "IFCSURFACEOFREVOLUTION":
            {
                var line = Profile(file, curves, Id(v, 0));
                return line.Count < 2 ? null : new Spun(line, curves.Placement(Id(v, 2)), Id(v, 1) is > 0 and var place ? curves.Placement(place) : Frame.Identity);
            }
            default:
                return null;
        }
    }

    private static List<P3> Profile(StepFile file, IfcCurves curves, int id)
    {
        var v = file.Values(id);
        return curves.Curve(file.TypeOf(id).EndsWith("PROFILEDEF", StringComparison.Ordinal) ? Id(v, 2) : id);
    }

    public Shape? Mesh(List<List<P3>> loops, bool sense)
    {
        var stretch = Stretch;
        var flat = new List<List<P2>>();
        var around = new List<List<P2>>(); // borders that run once round a pipe
        foreach (var loop in loops)
        {
            var places = new List<P2>(loop.Count);
            P2? near = null;
            foreach (var point in loop)
            {
                var place = Find(point, near);
                if (!double.IsFinite(place.X) || !double.IsFinite(place.Y))
                    return null;
                if (near is { } last)
                    place = new P2(Unwind(place.X, last.X, PeriodU), Unwind(place.Y, last.Y, PeriodV));
                near = place;
                places.Add(place);
            }
            var back = Unwind(places[0].X, places[^1].X, PeriodU) - places[0].X;
            if (PeriodU > 0 && Math.Abs(back) > PeriodU / 2)
            {
                places.Add(places[0] with { X = places[0].X + Math.Sign(back) * PeriodU });
                around.Add(places);
            }
            else
                flat.Add(places);
        }
        if (around.Count == 2)
        {
            // The two ends of a pipe: cut it open between them.
            var (a, b) = (around[0], around[1]);
            if (a[^1].X > a[0].X == b[^1].X > b[0].X)
                b.Reverse();
            var shift = Math.Round((a[^1].X - b[0].X) / PeriodU) * PeriodU;
            flat.Insert(0, [.. a, .. b.Select(p => p with { X = p.X + shift })]);
        }
        else if (around.Count > 0)
            return null;
        if (flat.Count == 0)
            return null;

        var points = new List<P2>();
        foreach (var loop in flat)
            points.AddRange(loop);
        var triangles = PolygonMesher.Triangulate([.. flat.Select(l => (IReadOnlyList<P2>)l.Select(p => new P2(p.X * stretch.X, p.Y * stretch.Y)).ToArray())]);
        if (triangles.Count == 0)
            return null;

        // The border keeps the points of the file, so that neighbouring faces meet.
        var shape = new Shape();
        foreach (var point in points)
            shape.Points.Add(At(point.X, point.Y));
        var (min, max) = shape.Bounds();
        var tolerance = Math.Max((max - min).Length * 0.003, 1e-12);
        var halves = new Dictionary<(int, int), int>();
        var work = new Stack<(int A, int B, int C, int Depth)>();
        for (var i = 0; i + 2 < triangles.Count; i += 3)
            work.Push(sense ? (triangles[i], triangles[i + 1], triangles[i + 2], 0) : (triangles[i], triangles[i + 2], triangles[i + 1], 0));
        Span<int> face = stackalloc int[3];
        while (work.TryPop(out var t))
        {
            int ab = Half(t.A, t.B), bc = Half(t.B, t.C), ca = Half(t.C, t.A);
            if (t.Depth > 9 || shape.FaceCount + work.Count > MostTriangles || ab < 0 && bc < 0 && ca < 0)
            {
                (face[0], face[1], face[2]) = (t.A, t.B, t.C);
                shape.Add(face);
                continue;
            }
            var d = t.Depth + 1;
            // Cut one bent side after the other; the pieces come back here.
            if (ab >= 0)
            {
                work.Push((t.A, ab, t.C, d));
                work.Push((ab, t.B, t.C, d));
            }
            else if (bc >= 0)
            {
                work.Push((t.B, bc, t.A, d));
                work.Push((bc, t.C, t.A, d));
            }
            else
            {
                work.Push((t.C, ca, t.B, d));
                work.Push((ca, t.A, t.B, d));
            }
        }
        return shape;

        // The middle of a side that is bent too much, or -1. Only the side counts, so both triangles at it agree.
        int Half(int a, int b)
        {
            var key = a < b ? (a, b) : (b, a);
            if (halves.TryGetValue(key, out var known))
                return known;
            var middle = new P2((points[a].X + points[b].X) / 2, (points[a].Y + points[b].Y) / 2);
            var real = At(middle.X, middle.Y);
            var straight = (shape.Points[a] + shape.Points[b]) * 0.5;
            var index = -1;
            if ((real - straight).Length > tolerance && points.Count < MostTriangles)
            {
                index = points.Count;
                points.Add(middle);
                shape.Points.Add(real);
            }
            return halves[key] = index;
        }
    }

    private static double Unwind(double value, double near, double period) => period > 0 ? value + Math.Round((near - value) / period) * period : value;

    /// <summary>A pipe; with a slope, a cone.</summary>
    private sealed class Turned(Frame frame, double radius, double slope) : IfcSurface
    {
        protected override double PeriodU => 2 * Math.PI;
        protected override P2 Stretch => new(Math.Max(radius, 1e-9), 1);
        protected override P3 At(double u, double v) => frame.Place(new P3((radius + slope * v) * Math.Cos(u), (radius + slope * v) * Math.Sin(u), v));

        protected override P2 Find(P3 point, P2? near)
        {
            var d = point - frame.O;
            return new P2(Math.Atan2(P3.Dot(d, frame.Y), P3.Dot(d, frame.X)), P3.Dot(d, frame.Z));
        }
    }

    /// <summary>A ring; with nothing in its middle, a ball.</summary>
    private sealed class Ring(Frame frame, double major, double minor) : IfcSurface
    {
        protected override double PeriodU => 2 * Math.PI;
        protected override double PeriodV => major > 0 ? 2 * Math.PI : 0;
        protected override P2 Stretch => new(Math.Max(major, minor), minor);

        protected override P3 At(double u, double v)
        {
            var r = major + minor * Math.Cos(v);
            return frame.Place(new P3(r * Math.Cos(u), r * Math.Sin(u), minor * Math.Sin(v)));
        }

        protected override P2 Find(P3 point, P2? near)
        {
            var d = point - frame.O;
            double x = P3.Dot(d, frame.X), y = P3.Dot(d, frame.Y), z = P3.Dot(d, frame.Z);
            var out1 = Math.Sqrt(x * x + y * y);
            // At a pole every direction is right: stay with the neighbour's.
            var u = out1 < minor * 1e-6 && near is { } n ? n.X : Math.Atan2(y, x);
            return new P2(u, Math.Atan2(z, out1 - major));
        }
    }

    /// <summary>A line pulled straight.</summary>
    private sealed class Pulled : IfcSurface
    {
        private readonly Path _line;
        private readonly P3 _along;

        public Pulled(List<P3> line, P3 along, Frame frame) => (_line, _along) = (new Path([.. line.Select(frame.Place)]), frame.Turn(along));

        protected override P3 At(double u, double v) => _line.At(u) + _along * v;

        protected override P2 Find(P3 point, P2? near)
        {
            // Along the direction every point of the line is equally good: look from the front.
            var u = _line.Nearest(point, d => d - _along * P3.Dot(d, _along));
            return new P2(u, P3.Dot(point - _line.At(u), _along));
        }
    }

    /// <summary>A line turned about an axis.</summary>
    private sealed class Spun : IfcSurface
    {
        private readonly Path _line; // x: away from the axis, z: along it
        private readonly Frame _axis;
        private readonly double _reach;

        public Spun(List<P3> line, Frame axis, Frame frame)
        {
            _axis = frame * axis;
            _line = new Path([.. line.Select(p => Flat(frame.Place(p)))]);
            _reach = line.Max(p => Flat(frame.Place(p)).X);
        }

        private P3 Flat(P3 p)
        {
            var d = p - _axis.O;
            double x = P3.Dot(d, _axis.X), y = P3.Dot(d, _axis.Y);
            return new P3(Math.Sqrt(x * x + y * y), 0, P3.Dot(d, _axis.Z));
        }

        protected override double PeriodU => 2 * Math.PI;
        protected override P2 Stretch => new(Math.Max(_reach, 1e-9), 1);

        protected override P3 At(double u, double v)
        {
            var p = _line.At(v);
            return _axis.Place(new P3(p.X * Math.Cos(u), p.X * Math.Sin(u), p.Z));
        }

        protected override P2 Find(P3 point, P2? near)
        {
            var d = point - _axis.O;
            var flat = Flat(point);
            var u = flat.X < _reach * 1e-6 && near is { } n ? n.X : Math.Atan2(P3.Dot(d, _axis.Y), P3.Dot(d, _axis.X));
            return new P2(u, _line.Nearest(flat, x => x));
        }
    }

    /// <summary>A line of points, measured by its length.</summary>
    private sealed class Path
    {
        private readonly List<P3> _points;
        private readonly double[] _lengths;

        public Path(List<P3> points)
        {
            _points = points;
            _lengths = new double[points.Count];
            for (var i = 1; i < points.Count; i++)
                _lengths[i] = _lengths[i - 1] + (points[i] - points[i - 1]).Length;
        }

        public P3 At(double length)
        {
            var i = Array.BinarySearch(_lengths, length);
            i = Math.Clamp(i >= 0 ? i : ~i, 1, _points.Count - 1);
            var part = _lengths[i] - _lengths[i - 1];
            return _points[i - 1] + (_points[i] - _points[i - 1]) * (part > 0 ? (length - _lengths[i - 1]) / part : 0);
        }

        public double Nearest(P3 point, Func<P3, P3> seen)
        {
            double best = double.PositiveInfinity, at = 0;
            for (var i = 1; i < _points.Count; i++)
            {
                var a = seen(point - _points[i - 1]);
                var b = seen(_points[i] - _points[i - 1]);
                var size = P3.Dot(b, b);
                var t = size > 0 ? Math.Clamp(P3.Dot(a, b) / size, 0, 1) : 0;
                var distance = (a - b * t).Length;
                if (distance < best)
                    (best, at) = (distance, _lengths[i - 1] + (_lengths[i] - _lengths[i - 1]) * t);
            }
            return at;
        }
    }

    /// <summary>A free surface (B-spline, with weights or without).</summary>
    private sealed class Free : IfcSurface
    {
        private const int Grid = 24;

        private readonly int _p, _q;
        private readonly P3[][] _points;
        private readonly double[][]? _weights;
        private readonly double[] _u, _v;
        private readonly P2 _stretch;
        private readonly P3[] _grid = new P3[(Grid + 1) * (Grid + 1)];

        private Free(int p, int q, P3[][] points, double[][]? weights, double[] u, double[] v)
        {
            (_p, _q, _points, _weights, _u, _v) = (p, q, points, weights, u, v);
            double U0 = u[p], U1 = u[points.Length], V0 = v[q], V1 = v[points[0].Length];
            for (var i = 0; i <= Grid; i++)
                for (var j = 0; j <= Grid; j++)
                    _grid[i * (Grid + 1) + j] = At(U0 + (U1 - U0) * i / Grid, V0 + (V1 - V0) * j / Grid);
            double lu = 0, lv = 0;
            for (var i = 0; i < Grid; i++)
            {
                lu += (_grid[(i + 1) * (Grid + 1) + Grid / 2] - _grid[i * (Grid + 1) + Grid / 2]).Length;
                lv += (_grid[Grid / 2 * (Grid + 1) + i + 1] - _grid[Grid / 2 * (Grid + 1) + i]).Length;
            }
            _stretch = new P2(Math.Max(lu, 1e-9) / Math.Max(U1 - U0, 1e-12), Math.Max(lv, 1e-9) / Math.Max(V1 - V0, 1e-12));
        }

        protected override P2 Stretch => _stretch;

        public static Free? Read(StepFile file, object?[] v)
        {
            if (v.Length < 11 || v[2] is not object?[] rows)
                return null;
            var points = rows.OfType<object?[]>().Select(r => r.OfType<StepRef>().Select(p => file.Point(p.Id)).ToArray()).ToArray();
            int p = (int)Number(v, 0), q = (int)Number(v, 1);
            if (points.Length <= p || p < 1 || q < 1 || points.Any(r => r.Length != points[0].Length) || points[0].Length <= q)
                return null;
            double[] Knots(int times, int values) => v[times] is object?[] t && v[values] is object?[] k
                ? [.. k.Zip(t).SelectMany(x => Enumerable.Repeat(Number(x.First, 0), Math.Clamp((int)Number(x.Second, 0), 0, 64)))] : [];
            double[] ku = Knots(7, 9), kv = Knots(8, 10);
            if (ku.Length != points.Length + p + 1 || kv.Length != points[0].Length + q + 1)
                return null;
            var weights = v.Length > 12 && v[12] is object?[] w ? w.OfType<object?[]>().Select(r => r.Select(x => Number(x, 1)).ToArray()).ToArray() : null;
            if (weights is not null && (weights.Length != points.Length || weights.Any(r => r.Length != points[0].Length)))
                weights = null;
            return new Free(p, q, points, weights, ku, kv);
        }

        private static int Span(double[] knots, int degree, int count, double at)
        {
            int low = degree, high = count;
            if (at >= knots[count])
                return count - 1;
            while (high - low > 1)
            {
                var middle = (low + high) / 2;
                if (at < knots[middle])
                    high = middle;
                else
                    low = middle;
            }
            return low;
        }

        private static void Basis(double[] knots, int degree, int span, double at, Span<double> basis)
        {
            Span<double> left = stackalloc double[degree + 1], right = stackalloc double[degree + 1];
            basis[0] = 1;
            for (var j = 1; j <= degree; j++)
            {
                left[j] = at - knots[span + 1 - j];
                right[j] = knots[span + j] - at;
                double saved = 0;
                for (var r = 0; r < j; r++)
                {
                    var sum = right[r + 1] + left[j - r];
                    var part = sum != 0 ? basis[r] / sum : 0;
                    basis[r] = saved + right[r + 1] * part;
                    saved = left[j - r] * part;
                }
                basis[j] = saved;
            }
        }

        protected override P3 At(double u, double v)
        {
            u = Math.Clamp(u, _u[_p], _u[_points.Length]);
            v = Math.Clamp(v, _v[_q], _v[_points[0].Length]);
            int su = Span(_u, _p, _points.Length, u), sv = Span(_v, _q, _points[0].Length, v);
            Span<double> bu = stackalloc double[_p + 1], bv = stackalloc double[_q + 1];
            Basis(_u, _p, su, u, bu);
            Basis(_v, _q, sv, v, bv);
            P3 sum = default;
            double weight = 0;
            for (var i = 0; i <= _p; i++)
            {
                for (var j = 0; j <= _q; j++)
                {
                    int a = su - _p + i, b = sv - _q + j;
                    var w = bu[i] * bv[j] * (_weights?[a][b] ?? 1);
                    sum += _points[a][b] * w;
                    weight += w;
                }
            }
            return weight != 0 ? sum * (1 / weight) : sum;
        }

        protected override P2 Find(P3 point, P2? near)
        {
            double u0 = _u[_p], u1 = _u[_points.Length], v0 = _v[_q], v1 = _v[_points[0].Length];
            var place = near ?? default;
            var best = near is null ? double.PositiveInfinity : (At(place.X, place.Y) - point).Length;
            for (var i = 0; i < _grid.Length; i++)
            {
                var distance = (_grid[i] - point).Length;
                // Closed surfaces have two places for a point of the seam: the neighbour's wins.
                if (distance < best * (near is null ? 1 : 0.7))
                    (best, place) = (distance, new P2(u0 + (u1 - u0) * (i / (Grid + 1)) / Grid, v0 + (v1 - v0) * (i % (Grid + 1)) / Grid));
            }
            double hu = (u1 - u0) * 1e-5, hv = (v1 - v0) * 1e-5;
            for (var step = 0; step < 12; step++)
            {
                var here = At(place.X, place.Y);
                var off = point - here;
                double su = place.X + hu > u1 ? -hu : hu, sv = place.Y + hv > v1 ? -hv : hv;
                var du = (At(place.X + su, place.Y) - here) * (1 / su);
                var dv = (At(place.X, place.Y + sv) - here) * (1 / sv);
                double a = P3.Dot(du, du), b = P3.Dot(du, dv), c = P3.Dot(dv, dv), e = P3.Dot(du, off), f = P3.Dot(dv, off);
                var determinant = a * c - b * b;
                if (!(Math.Abs(determinant) > 1e-14 * a * c))
                    break;
                var next = new P2(Math.Clamp(place.X + (e * c - b * f) / determinant, u0, u1), Math.Clamp(place.Y + (a * f - b * e) / determinant, v0, v1));
                var moved = Math.Abs(next.X - place.X) / (u1 - u0) + Math.Abs(next.Y - place.Y) / (v1 - v0);
                place = next;
                if (moved < 1e-9)
                    break;
            }
            return place;
        }
    }
}
