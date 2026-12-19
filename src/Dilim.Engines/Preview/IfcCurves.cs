// The curves, placements and cross-sections of IFC as lists of points.

using Dilim.Engines.Cad;

namespace Dilim.Engines.Preview;

/// <summary>Where a local coordinate system lies in its parent.</summary>
internal readonly record struct Frame(P3 X, P3 Y, P3 Z, P3 O)
{
    public static readonly Frame Identity = new(new P3(1, 0, 0), new P3(0, 1, 0), new P3(0, 0, 1), default);

    public P3 Turn(P3 v) => X * v.X + Y * v.Y + Z * v.Z;
    public P3 Place(P3 p) => O + Turn(p);

    /// <summary>First <paramref name="inner"/>, then <paramref name="outer"/>.</summary>
    public static Frame operator *(Frame outer, Frame inner) => new(outer.Turn(inner.X), outer.Turn(inner.Y), outer.Turn(inner.Z), outer.Place(inner.O));

    public bool Mirrors => P3.Dot(P3.Cross(X, Y), Z) < 0;

    /// <summary>From a main direction and a hint for the other one.</summary>
    public static Frame Of(P3 origin, P3? axis, P3? reference)
    {
        var z = (axis ?? new P3(0, 0, 1)).Unit(new P3(0, 0, 1));
        var hint = reference ?? (Math.Abs(z.X) > 0.999 ? new P3(0, 1, 0) : new P3(1, 0, 0));
        var x = hint - z * P3.Dot(hint, z);
        if (x.Length < 1e-9)
        {
            hint = Math.Abs(z.X) < 0.9 ? new P3(1, 0, 0) : new P3(0, 1, 0);
            x = hint - z * P3.Dot(hint, z);
        }
        x = x.Unit(new P3(1, 0, 0));
        return new Frame(x, P3.Cross(z, x), z, origin);
    }
}

internal sealed class IfcCurves(StepFile file, double millimetres, double radians)
{
    private const int MaxDepth = 24;

    internal static int Id(object?[] values, int index) => index < values.Length && values[index] is StepRef reference ? reference.Id : 0;

    internal static double Number(object?[] values, int index, double otherwise = 0) => index < values.Length ? Number(values[index], otherwise) : otherwise;

    internal static double Number(object? value, double otherwise) => value switch
    {
        double number => number,
        StepTyped { Values.Length: > 0 } typed => Number(typed.Values[0], otherwise),
        _ => otherwise,
    };

    internal static bool IsTrue(object?[] values, int index, bool otherwise) => index < values.Length && values[index] is StepEnum { Name: var name } ? name == "T" : otherwise;

    internal static IEnumerable<int> Ids(object?[] values, int index) =>
        index < values.Length ? values[index] switch { object?[] list => list.OfType<StepRef>().Select(r => r.Id), StepRef one => [one.Id], _ => [] } : [];

    // ───────── Placements ─────────

    private P3? Direction(int id) => id == 0 ? null : file.Point(id);

    public Frame Placement(int id)
    {
        var v = file.Values(id);
        switch (file.TypeOf(id))
        {
            case "IFCAXIS2PLACEMENT3D":
                return Frame.Of(file.Point(Id(v, 0)), Direction(Id(v, 1)), Direction(Id(v, 2)));
            case "IFCAXIS2PLACEMENT2D":
                return Frame.Of(file.Point(Id(v, 0)), null, Direction(Id(v, 1)));
            case "IFCAXIS1PLACEMENT":
                return Frame.Of(file.Point(Id(v, 0)), Direction(Id(v, 1)), null);
            case "IFCCARTESIANTRANSFORMATIONOPERATOR3D" or "IFCCARTESIANTRANSFORMATIONOPERATOR3DNONUNIFORM":
            {
                var scale = Number(v, 3, 1);
                var z = (Direction(Id(v, 4)) ?? new P3(0, 0, 1)).Unit(new P3(0, 0, 1));
                var frame = Frame.Of(file.Point(Id(v, 2)), z, Direction(Id(v, 0)));
                // The second axis only says on which side it lies: it may mirror.
                var y = Direction(Id(v, 1)) is { } wanted && P3.Dot(wanted, frame.Y) < 0 ? -frame.Y : frame.Y;
                return new Frame(frame.X * scale, y * Number(v, 5, scale), frame.Z * Number(v, 6, scale), frame.O);
            }
            case "IFCCARTESIANTRANSFORMATIONOPERATOR2D" or "IFCCARTESIANTRANSFORMATIONOPERATOR2DNONUNIFORM":
            {
                var scale = Number(v, 3, 1);
                var frame = Frame.Of(file.Point(Id(v, 2)), null, Direction(Id(v, 0)));
                var y = Direction(Id(v, 1)) is { } wanted && P3.Dot(wanted, frame.Y) < 0 ? -frame.Y : frame.Y;
                return new Frame(frame.X * scale, y * Number(v, 4, scale), frame.Z, frame.O);
            }
            default:
                return Frame.Identity;
        }
    }

    // ───────── Curves ─────────

    /// <summary>Enough corners that a circle looks round, and no more.</summary>
    public int Segments(double radius, double angle = 2 * Math.PI)
    {
        var r = Math.Abs(radius) * millimetres;
        if (!(r > 0) || !double.IsFinite(r))
            return 1;
        var step = 2 * Math.Acos(1 - Math.Clamp(Math.Max(0.15, r * 0.0035) / r, 1e-6, 0.3));
        return Math.Clamp((int)Math.Ceiling(Math.Abs(angle) / step), 1, 720);
    }

    public List<P3> Curve(int id, int depth = 0)
    {
        if (depth > MaxDepth)
            return [];
        var v = file.Values(id);
        switch (file.TypeOf(id))
        {
            case "IFCPOLYLINE":
                return [.. Ids(v, 0).Select(file.Point)];
            case "IFCINDEXEDPOLYCURVE":
                return Indexed(v);
            case "IFCCOMPOSITECURVE" or "IFCCOMPOSITECURVEONSURFACE" or "IFCBOUNDARYCURVE" or "IFCOUTERBOUNDARYCURVE":
            {
                var points = new List<P3>();
                foreach (var segment in Ids(v, 0))
                {
                    var s = file.Values(segment);
                    var piece = file.TypeOf(segment) == "IFCCURVESEGMENT" ? [] : Curve(Id(s, 2), depth + 1);
                    if (!IsTrue(s, 1, true))
                        piece.Reverse();
                    Join(points, piece);
                }
                return points;
            }
            case "IFCCIRCLE" or "IFCELLIPSE":
                return Arc(id, v, 0, 2 * Math.PI);
            case "IFCTRIMMEDCURVE":
                return Trimmed(v, depth);
            case "IFCBSPLINECURVE" or "IFCBSPLINECURVEWITHKNOTS" or "IFCRATIONALBSPLINECURVEWITHKNOTS":
            {
                var points = Ids(v, 1).Select(file.Point).Select(p => new Vec3(p.X, p.Y, p.Z)).ToList();
                var knots = new List<double>();
                if (v.Length > 6 && v[5] is object?[] times && v[6] is object?[] values)
                    for (var i = 0; i < times.Length && i < values.Length; i++)
                        for (var n = 0; n < Number(times[i], 0); n++)
                            knots.Add(Number(values[i], 0));
                var weights = v.Length > 8 && v[8] is object?[] w ? w.Select(x => Number(x, 1)).ToList() : null;
                return [.. CadCurves.SampleNurbs((int)Number(v, 0, 3), points, knots, weights).Select(p => new P3(p.X, p.Y, p.Z))];
            }
            case "IFCSURFACECURVE" or "IFCSEAMCURVE" or "IFCINTERSECTIONCURVE":
                return Curve(Id(v, 0), depth + 1);
            case "IFCLINE":
            {
                var from = file.Point(Id(v, 0));
                return [from, from + Vector(Id(v, 1))];
            }
            default:
                return [];
        }
    }

    private P3 Vector(int id)
    {
        var v = file.Values(id);
        return file.Point(Id(v, 0)).Unit(new P3(1, 0, 0)) * Number(v, 1, 1);
    }

    internal static void Join(List<P3> points, List<P3> next)
    {
        foreach (var point in next)
            if (points.Count == 0 || (points[^1] - point).Length > 1e-9)
                points.Add(point);
    }

    private List<P3> Indexed(object?[] v)
    {
        var numbers = new List<double>();
        var list = Id(v, 0);
        file.Numbers(list, numbers);
        var size = file.TypeOf(list) == "IFCCARTESIANPOINTLIST2D" ? 2 : 3;
        var all = new List<P3>(numbers.Count / size);
        for (var i = 0; i + size <= numbers.Count; i += size)
            all.Add(new P3(numbers[i], numbers[i + 1], size == 3 ? numbers[i + 2] : 0));
        if (v.Length < 2 || v[1] is not object?[] { Length: > 0 } segments)
            return all;
        var points = new List<P3>();
        foreach (var segment in segments.OfType<StepTyped>())
        {
            if (segment.Values is not [object?[] indices, ..])
                continue;
            var corners = indices.Select(i => (int)Number(i, 0) - 1).Where(i => i >= 0 && i < all.Count).Select(i => all[i]).ToList();
            Join(points, segment.Type == "IFCARCINDEX" && corners.Count == 3 ? ThroughThree(corners[0], corners[1], corners[2]) : corners);
        }
        return points;
    }

    private List<P3> ThroughThree(P3 a, P3 b, P3 c)
    {
        var u = b - a;
        var w = c - a;
        var normal = P3.Cross(u, w);
        var size = P3.Dot(normal, normal);
        if (!(size > 1e-12 * P3.Dot(u, u) * P3.Dot(w, w)))
            return [a, b, c];
        var center = a + (P3.Cross(normal, u) * P3.Dot(w, w) + P3.Cross(w, normal) * P3.Dot(u, u)) * (1 / (2 * size));
        var radius = (a - center).Length;
        var x = (a - center).Unit(new P3(1, 0, 0));
        var y = P3.Cross(normal.Unit(new P3(0, 0, 1)), x);
        var angle = Math.Atan2(P3.Dot(c - center, y), P3.Dot(c - center, x));
        if (angle <= 0)
            angle += 2 * Math.PI;
        var n = Math.Max(2, Segments(radius, angle));
        var points = new List<P3>(n + 1);
        for (var i = 0; i <= n; i++)
            points.Add(i == 0 ? a : i == n ? c : center + (x * Math.Cos(angle * i / n) + y * Math.Sin(angle * i / n)) * radius);
        return points;
    }

    private List<P3> Arc(int id, object?[] v, double from, double to)
    {
        var frame = Placement(Id(v, 0));
        double a = Number(v, 1), b = file.TypeOf(id) == "IFCELLIPSE" ? Number(v, 2) : a;
        var n = Math.Max(Math.Abs(to - from) > 6 ? 8 : 1, Segments(Math.Max(a, b), to - from));
        var points = new List<P3>(n + 1);
        for (var i = 0; i <= n; i++)
        {
            var angle = from + (to - from) * i / n;
            points.Add(frame.Place(new P3(a * Math.Cos(angle), b * Math.Sin(angle), 0)));
        }
        return points;
    }

    private List<P3> Trimmed(object?[] v, int depth)
    {
        var basis = Id(v, 0);
        var b = file.Values(basis);
        var forward = IsTrue(v, 3, true);
        var byPoints = v.Length > 4 && v[4] is StepEnum { Name: "CARTESIAN" };
        (double? Parameter, P3? Point) End(int index)
        {
            double? parameter = null;
            P3? point = null;
            foreach (var value in index < v.Length && v[index] is object?[] list ? list : [])
            {
                if (value is StepRef reference)
                    point = file.Point(reference.Id);
                else if (value is double or StepTyped)
                    parameter = Number(value, 0);
            }
            return byPoints && point is not null ? (null, point) : parameter is not null ? (parameter, null) : (null, point);
        }
        var (p1, at1) = End(1);
        var (p2, at2) = End(2);
        switch (file.TypeOf(basis))
        {
            case "IFCCIRCLE" or "IFCELLIPSE":
            {
                var frame = Placement(Id(b, 0));
                double rx = Number(b, 1), ry = file.TypeOf(basis) == "IFCELLIPSE" ? Number(b, 2) : rx;
                double Angle(double? parameter, P3? point)
                {
                    if (parameter is { } p)
                        return p * radians;
                    var d = (point ?? default) - frame.O;
                    return Math.Atan2(P3.Dot(d, frame.Y) / Math.Max(ry, 1e-300), P3.Dot(d, frame.X) / Math.Max(rx, 1e-300));
                }
                double from = Angle(p1, at1), to = Angle(p2, at2);
                if (forward)
                {
                    while (to <= from + 1e-9)
                        to += 2 * Math.PI;
                    while (to > from + 2 * Math.PI + 1e-9)
                        to -= 2 * Math.PI;
                }
                else
                {
                    while (to >= from - 1e-9)
                        to -= 2 * Math.PI;
                    while (to < from - 2 * Math.PI - 1e-9)
                        to += 2 * Math.PI;
                }
                return Arc(basis, b, from, to);
            }
            case "IFCLINE":
            {
                var origin = file.Point(Id(b, 0));
                var direction = Vector(Id(b, 1));
                return [at1 ?? origin + direction * (p1 ?? 0), at2 ?? origin + direction * (p2 ?? 1)];
            }
            default:
            {
                var points = Curve(basis, depth + 1);
                if (!forward)
                    points.Reverse();
                return points;
            }
        }
    }

    // ───────── Cross-sections ─────────

    /// <summary>Outlines with their holes; most cross-sections are a single one.</summary>
    public List<List<List<P3>>> Profile(int id, int depth = 0)
    {
        if (depth > MaxDepth)
            return [];
        var v = file.Values(id);
        var type = file.TypeOf(id);
        List<List<List<P3>>> One(params List<P3>[] loops) => [[.. loops.Select(Open)]];
        switch (type)
        {
            case "IFCARBITRARYCLOSEDPROFILEDEF":
                return One(Curve(Id(v, 2)));
            case "IFCARBITRARYPROFILEDEFWITHVOIDS":
                return One([Curve(Id(v, 2)), .. Ids(v, 3).Select(c => Curve(c))]);
            case "IFCCENTERLINEPROFILEDEF":
                return One(Thicken(Curve(Id(v, 2)), Number(v, 3) / 2));
            case "IFCCOMPOSITEPROFILEDEF":
                return [.. Ids(v, 2).SelectMany(p => Profile(p, depth + 1))];
            case "IFCDERIVEDPROFILEDEF":
                return Moved(Profile(Id(v, 2), depth + 1), Placement(Id(v, 3)));
            case "IFCMIRROREDPROFILEDEF":
                return Moved(Profile(Id(v, 2), depth + 1), new Frame(new P3(-1, 0, 0), new P3(0, 1, 0), new P3(0, 0, 1), default));
        }
        double N(int index, double otherwise = 0) => Number(v, index, otherwise);
        List<List<P3>>? loops = type switch
        {
            "IFCRECTANGLEPROFILEDEF" => [Rectangle(N(3), N(4), 0)],
            "IFCROUNDEDRECTANGLEPROFILEDEF" => [Rectangle(N(3), N(4), N(5))],
            "IFCRECTANGLEHOLLOWPROFILEDEF" => [Rectangle(N(3), N(4), N(7)), Rectangle(N(3) - 2 * N(5), N(4) - 2 * N(5), N(6))],
            "IFCCIRCLEPROFILEDEF" => [Circle(N(3), N(3))],
            "IFCCIRCLEHOLLOWPROFILEDEF" => [Circle(N(3), N(3)), Circle(N(3) - N(4), N(3) - N(4))],
            "IFCELLIPSEPROFILEDEF" => [Circle(N(3), N(4))],
            "IFCISHAPEPROFILEDEF" => [IShape(N(3), N(4), N(5), N(6), N(3), N(6))],
            "IFCASYMMETRICISHAPEPROFILEDEF" => [IShape(N(3), N(4), N(5), N(6), N(8, N(3)), N(9, N(6)))],
            "IFCLSHAPEPROFILEDEF" => [LShape(N(3), N(4, N(3)), N(5))],
            "IFCUSHAPEPROFILEDEF" => [UShape(N(3), N(4), N(5), N(6))],
            "IFCTSHAPEPROFILEDEF" => [TShape(N(3), N(4), N(5), N(6))],
            "IFCCSHAPEPROFILEDEF" => [CShape(N(3), N(4), N(5), N(6))],
            "IFCZSHAPEPROFILEDEF" => [ZShape(N(3), N(4), N(5), N(6))],
            "IFCTRAPEZIUMPROFILEDEF" => [Flat(-N(3) / 2, -N(5) / 2, N(3) / 2, -N(5) / 2, -N(3) / 2 + N(6) + N(4), N(5) / 2, -N(3) / 2 + N(6), N(5) / 2)],
            _ => null,
        };
        if (loops is null)
            return [];
        var place = Id(v, 2) is > 0 and var p2 ? Placement(p2) : Frame.Identity;
        return Moved([loops], place);
    }

    private static List<P3> Open(List<P3> loop)
    {
        while (loop.Count > 1 && (loop[0] - loop[^1]).Length < 1e-9)
            loop.RemoveAt(loop.Count - 1);
        return loop;
    }

    private static List<List<List<P3>>> Moved(List<List<List<P3>>> profiles, Frame frame) =>
        [.. profiles.Select(p => p.Select(l => l.Select(frame.Place).ToList()).ToList())];

    private static List<P3> Flat(params double[] xy)
    {
        var points = new List<P3>();
        for (var i = 0; i + 1 < xy.Length; i += 2)
            points.Add(new P3(xy[i], xy[i + 1], 0));
        return points;
    }

    private List<P3> Circle(double a, double b)
    {
        var n = Math.Max(8, Segments(Math.Max(a, b)));
        return [.. Enumerable.Range(0, n).Select(i => new P3(a * Math.Cos(2 * Math.PI * i / n), b * Math.Sin(2 * Math.PI * i / n), 0))];
    }

    private List<P3> Rectangle(double width, double height, double radius)
    {
        double x = width / 2, y = height / 2;
        radius = Math.Min(radius, Math.Min(x, y));
        if (radius <= 0)
            return Flat(-x, -y, x, -y, x, y, -x, y);
        var points = new List<P3>();
        var n = Math.Max(2, Segments(radius, Math.PI / 2));
        for (var corner = 0; corner < 4; corner++)
        {
            var cx = corner is 0 or 3 ? x - radius : radius - x;
            var cy = corner is 0 or 1 ? y - radius : radius - y;
            for (var i = 0; i <= n; i++)
            {
                var angle = Math.PI / 2 * (corner + (double)i / n);
                points.Add(new P3(cx + radius * Math.Cos(angle), cy + radius * Math.Sin(angle), 0));
            }
        }
        return points;
    }

    private static List<P3> IShape(double bottom, double depth, double web, double bottomFlange, double top, double topFlange)
    {
        double y = depth / 2, w = web / 2, b = bottom / 2, t = top / 2;
        return Flat(-b, -y, b, -y, b, -y + bottomFlange, w, -y + bottomFlange, w, y - topFlange, t, y - topFlange, t, y, -t, y, -t, y - topFlange, -w, y - topFlange, -w, -y + bottomFlange, -b, -y + bottomFlange);
    }

    private static List<P3> LShape(double depth, double width, double thickness)
    {
        double x = width / 2, y = depth / 2;
        return Flat(-x, -y, x, -y, x, -y + thickness, -x + thickness, -y + thickness, -x + thickness, y, -x, y);
    }

    private static List<P3> UShape(double depth, double flange, double web, double flangeThickness)
    {
        double x = flange / 2, y = depth / 2;
        return Flat(-x, -y, x, -y, x, -y + flangeThickness, -x + web, -y + flangeThickness, -x + web, y - flangeThickness, x, y - flangeThickness, x, y, -x, y);
    }

    private static List<P3> TShape(double depth, double flange, double web, double flangeThickness)
    {
        double x = flange / 2, y = depth / 2, w = web / 2;
        return Flat(-w, -y, w, -y, w, y - flangeThickness, x, y - flangeThickness, x, y, -x, y, -x, y - flangeThickness, -w, y - flangeThickness);
    }

    private static List<P3> CShape(double depth, double width, double wall, double girth)
    {
        double x = width / 2, y = depth / 2;
        return Flat(-x, -y, x, -y, x, -y + girth, x - wall, -y + girth, x - wall, -y + wall, -x + wall, -y + wall, -x + wall, y - wall, x - wall, y - wall, x - wall, y - girth, x, y - girth, x, y, -x, y);
    }

    private static List<P3> ZShape(double depth, double flange, double web, double flangeThickness)
    {
        double y = depth / 2, w = web / 2;
        return Flat(-w, -y, flange - w, -y, flange - w, -y + flangeThickness, w, -y + flangeThickness, w, y, -flange + w, y, -flange + w, y - flangeThickness, -w, y - flangeThickness);
    }

    /// <summary>A line with a width.</summary>
    private static List<P3> Thicken(List<P3> line, double half)
    {
        if (line.Count < 2)
            return [];
        List<P3> left = [], right = [];
        for (var i = 0; i < line.Count; i++)
        {
            var before = i > 0 ? (line[i] - line[i - 1]).Unit(default) : (line[i + 1] - line[i]).Unit(default);
            var after = i + 1 < line.Count ? (line[i + 1] - line[i]).Unit(default) : before;
            var normal = new P3(-before.Y - after.Y, before.X + after.X, 0).Unit(new P3(-before.Y, before.X, 0));
            var stretch = 1 / Math.Max(0.3, P3.Dot(normal, new P3(-before.Y, before.X, 0)));
            left.Add(line[i] + normal * (half * stretch));
            right.Add(line[i] - normal * (half * stretch));
        }
        left.Reverse();
        return [.. right, .. left];
    }
}
