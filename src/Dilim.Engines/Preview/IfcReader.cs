// IFC, the exchange format of building models, for the preview: every element with its shape, place and colour, doors
// and windows cut out of the walls. Rooms and the openings themselves are not shown.

using System.Collections.Concurrent;
using System.Numerics;
using Dilim.Engines.Models3D;
using static Dilim.Engines.Preview.IfcCurves;

namespace Dilim.Engines.Preview;

internal static class IfcReader
{
    private static readonly HashSet<string> Hidden = new(StringComparer.Ordinal)
    {
        "IFCOPENINGELEMENT", "IFCOPENINGSTANDARDCASE", "IFCSPACE", "IFCVIRTUALELEMENT", "IFCGRID", "IFCPORT", "IFCDISTRIBUTIONPORT", "IFCSPATIALZONE", "IFCVOIDINGFEATURE",
        "IFCSTRUCTURALCURVEMEMBER", "IFCSTRUCTURALSURFACEMEMBER", "IFCSTRUCTURALPOINTCONNECTION", "IFCSTRUCTURALCURVECONNECTION",
    };

    private static readonly uint Glass = GpuModel.Pack(new Vector4(0.62f, 0.78f, 0.86f, 0.35f));

    /// <summary>Colours for what has none in the file.</summary>
    private static readonly Dictionary<string, uint> Usual = new(StringComparer.Ordinal)
    {
        ["IFCWINDOW"] = Glass, ["IFCCURTAINWALL"] = Glass, ["IFCPLATE"] = Glass,
        ["IFCDOOR"] = Rgb(0xA8, 0x7B, 0x52), ["IFCROOF"] = Rgb(0xB5, 0x6A, 0x52), ["IFCSLAB"] = Rgb(0xC4, 0xC3, 0xBE), ["IFCSITE"] = Rgb(0xA9, 0xB9, 0x8C),
        ["IFCCOLUMN"] = Rgb(0xB9, 0xBD, 0xC2), ["IFCBEAM"] = Rgb(0xB9, 0xBD, 0xC2), ["IFCMEMBER"] = Rgb(0x9A, 0xA2, 0xAA), ["IFCRAILING"] = Rgb(0x7C, 0x86, 0x90),
        ["IFCSTAIR"] = Rgb(0xC0, 0xB9, 0xAD), ["IFCSTAIRFLIGHT"] = Rgb(0xC0, 0xB9, 0xAD), ["IFCFURNISHINGELEMENT"] = Rgb(0xC7, 0xA9, 0x80), ["IFCFURNITURE"] = Rgb(0xC7, 0xA9, 0x80),
        ["IFCGEOGRAPHICELEMENT"] = Rgb(0xA9, 0xB9, 0x8C),
    };

    private static uint Rgb(int r, int g, int b) => (uint)(r | g << 8 | b << 16 | 0xFF << 24);

    public static PreviewModel Read(string path, CancellationToken ct)
    {
        byte[] data;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (stream.Length > Array.MaxLength)
                throw new InvalidDataException("The file is too large.");
            data = new byte[stream.Length];
            stream.ReadExactly(data);
        }
        return Read(data, ct);
    }

    public static PreviewModel Read(byte[] data, CancellationToken ct) => new Reader(new StepFile(data, ct), ct).Read();

    /// <summary>A shape in one colour; null where the file says nothing.</summary>
    private sealed record Piece(Shape Shape, uint? Color);

    private sealed class Reader
    {
        private const int MaxDepth = 24;

        private readonly StepFile _file;
        private readonly CancellationToken _ct;
        private readonly double _unit;    // millimetres per unit of the file
        private readonly IfcCurves _curves;
        private readonly Dictionary<int, uint> _styles = [];          // item → colour
        private readonly Dictionary<int, uint> _materials = [];       // material → colour
        private readonly Dictionary<int, int> _materialOf = [];       // element or type → material
        private readonly Dictionary<int, int> _typeOf = [];           // element → type
        private readonly Dictionary<int, List<int>> _openings = [];   // element → openings
        private readonly ConcurrentDictionary<int, Frame> _places = [];
        private readonly ConcurrentDictionary<int, Lazy<List<Piece>>> _maps = [];
        private int _skipped;

        public Reader(StepFile file, CancellationToken ct)
        {
            (_file, _ct) = (file, ct);
            var (length, angle) = Units();
            _unit = length * 1000;
            _curves = new IfcCurves(file, _unit, angle);
        }

        // ───────── The building ─────────

        private sealed record Element(int Id, string Type, List<Piece> Pieces, List<List<P3>> Lines, Frame Place);

        public PreviewModel Read()
        {
            ReadStyles();
            foreach (var id in _file.Of("IFCRELVOIDSELEMENT"))
            {
                var v = _file.Values(id);
                if (!_openings.TryGetValue(Id(v, 4), out var list))
                    _openings[Id(v, 4)] = list = [];
                list.Add(Id(v, 5));
            }
            foreach (var id in _file.Of("IFCRELDEFINESBYTYPE"))
            {
                var v = _file.Values(id);
                foreach (var element in Ids(v, 4))
                    _typeOf[element] = Id(v, 5);
            }

            var elements = _file.Types.Where(IsElement).SelectMany(t => _file.Of(t).Select(id => (Id: id, Type: t))).ToList();
            var done = new Element?[elements.Count];
            Parallel.For(0, elements.Count, new ParallelOptions { CancellationToken = _ct }, i => done[i] = ReadElement(elements[i].Id, elements[i].Type));
            return Collect([.. done.OfType<Element>()]);
        }

        /// <summary>Everything that isn't known to be something else; what turns out to have no shape is dropped later.</summary>
        private static bool IsElement(string type) =>
            type.StartsWith("IFC", StringComparison.Ordinal) && !Hidden.Contains(type)
            && !type.StartsWith("IFCREL", StringComparison.Ordinal) && !type.StartsWith("IFCPROPERTY", StringComparison.Ordinal) && !type.StartsWith("IFCQUANTITY", StringComparison.Ordinal)
            && !type.StartsWith("IFCMATERIAL", StringComparison.Ordinal) && !type.StartsWith("IFCCARTESIAN", StringComparison.Ordinal) && !type.StartsWith("IFCSURFACE", StringComparison.Ordinal)
            && !type.EndsWith("TYPE", StringComparison.Ordinal) && !type.EndsWith("STYLE", StringComparison.Ordinal) && !type.EndsWith("PROFILEDEF", StringComparison.Ordinal)
            && type is not ("IFCPOLYLOOP" or "IFCFACE" or "IFCFACEOUTERBOUND" or "IFCFACEBOUND" or "IFCDIRECTION" or "IFCLOCALPLACEMENT" or "IFCAXIS2PLACEMENT3D" or "IFCAXIS2PLACEMENT2D"
                or "IFCSHAPEREPRESENTATION" or "IFCPRODUCTDEFINITIONSHAPE" or "IFCSTYLEDITEM" or "IFCCLOSEDSHELL" or "IFCFACETEDBREP" or "IFCPOLYLINE" or "IFCCOLOURRGB" or "IFCMAPPEDITEM"
                or "IFCEXTRUDEDAREASOLID" or "IFCINDEXEDPOLYGONALFACE" or "IFCTRIANGULATEDFACESET" or "IFCPOLYGONALFACESET" or "IFCELEMENTQUANTITY" or "IFCEDGECURVE" or "IFCORIENTEDEDGE" or "IFCVERTEXPOINT"
                or "IFCPRESENTATIONLAYERASSIGNMENT" or "IFCCLASSIFICATIONREFERENCE" or "IFCPERSON" or "IFCORGANIZATION" or "IFCOWNERHISTORY" or "IFCPROJECT");

        private Element? ReadElement(int id, string type)
        {
            var v = _file.Values(id);
            if (v.Length < 7 || Id(v, 6) is not (> 0 and var shape) || _file.TypeOf(shape) is not ("IFCPRODUCTDEFINITIONSHAPE" or "IFCPRODUCTREPRESENTATION"))
                return null;
            try
            {
                var place = Place(Id(v, 5), 0);
                var usual = ColorOf(id, type);
                var pieces = new List<Piece>();
                var lines = new List<List<P3>>();
                Shapes(shape, pieces, lines);
                if (_openings.TryGetValue(id, out var openings) && pieces.Count > 0)
                    pieces = Cut(pieces, openings, place);
                return new Element(id, type, [.. pieces.Select(p => p with { Color = p.Color ?? usual })], lines, place);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ArithmeticException or IndexOutOfRangeException)
            {
                Interlocked.Increment(ref _skipped); // one broken element doesn't take the others with it
                return null;
            }
        }

        private void Shapes(int definition, List<Piece> pieces, List<List<P3>> lines)
        {
            var bodies = new List<int>();
            var rest = new List<int>();
            foreach (var representation in Ids(_file.Values(definition), 2))
            {
                var name = (_file.Values(representation) is [_, string text, ..] ? text : "").ToUpperInvariant();
                if (name is "BODY" or "FACETATION" or "TESSELLATION" or "BODY-FALLBACK" or "SURFACE" or "")
                    bodies.Add(representation);
                else if (name is not ("BOX" or "FOOTPRINT" or "AXIS" or "PLAN" or "PROFILE" or "CLEARANCE" or "REFERENCE" or "LIGHTING" or "COG"))
                    rest.Add(representation);
            }
            foreach (var representation in bodies.Count > 0 ? bodies : rest)
                foreach (var item in Ids(_file.Values(representation), 3))
                    Item(item, null, pieces, lines, 0);
        }

        private List<Piece> Cut(List<Piece> pieces, List<int> openings, Frame place)
        {
            var holes = new List<Shape>();
            foreach (var opening in openings)
            {
                var v = _file.Values(opening);
                var found = new List<Piece>();
                if (Id(v, 6) is > 0 and var shape)
                    Shapes(shape, found, []);
                var own = Place(Id(v, 5), 0);
                foreach (var piece in found)
                    holes.Add(Moved(piece.Shape, Inverse(place) * own));
            }
            return [.. pieces.Select(p => p with { Shape = SolidMath.Subtract(p.Shape, holes) })];
        }

        private static Frame Inverse(Frame f)
        {
            // Placements only turn and move: the other way round is the mirrored table.
            var x = new P3(f.X.X, f.Y.X, f.Z.X);
            var y = new P3(f.X.Y, f.Y.Y, f.Z.Y);
            var z = new P3(f.X.Z, f.Y.Z, f.Z.Z);
            return new Frame(x, y, z, new P3(-P3.Dot(f.X, f.O), -P3.Dot(f.Y, f.O), -P3.Dot(f.Z, f.O)));
        }

        private Frame Place(int id, int depth)
        {
            if (id == 0 || depth > 200)
                return Frame.Identity;
            if (_places.TryGetValue(id, out var known))
                return known;
            var v = _file.Values(id);
            var parent = Place(Id(v, 0), depth + 1);
            var own = _file.TypeOf(id) switch
            {
                "IFCLOCALPLACEMENT" => _curves.Placement(Id(v, 1)),
                "IFCLINEARPLACEMENT" => _curves.Placement(Id(v, 2)),
                _ => Frame.Identity,
            };
            return _places[id] = parent * own;
        }

        // ───────── Items ─────────

        private static Shape Moved(Shape shape, Frame frame)
        {
            var moved = new Shape { Points = new(shape.Points.Count), Corners = [.. shape.Corners], Ends = [.. shape.Ends] };
            foreach (var point in shape.Points)
                moved.Points.Add(frame.Place(point));
            if (frame.Mirrors)
                moved.Flip();
            return moved;
        }

        private void Item(int id, uint? inherited, List<Piece> pieces, List<List<P3>> lines, int depth)
        {
            _ct.ThrowIfCancellationRequested();
            if (depth > MaxDepth)
                return;
            var color = _styles.TryGetValue(id, out var own) ? own : inherited;
            var type = _file.TypeOf(id);
            switch (type)
            {
                case "IFCMAPPEDITEM":
                {
                    var v = _file.Values(id);
                    var map = _file.Values(Id(v, 0));
                    var representation = Id(map, 1);
                    // A window that occurs a thousand times is taken apart once.
                    var content = _maps.GetOrAdd(representation, r => new Lazy<List<Piece>>(() =>
                    {
                        var inner = new List<Piece>();
                        foreach (var item in Ids(_file.Values(r), 3))
                            Item(item, null, inner, [], depth + 1);
                        return inner;
                    })).Value;
                    var frame = _curves.Placement(Id(v, 1)) * _curves.Placement(Id(map, 0));
                    foreach (var piece in content)
                        pieces.Add(new Piece(Moved(piece.Shape, frame), piece.Color ?? color));
                    break;
                }
                case "IFCGEOMETRICSET" or "IFCGEOMETRICCURVESET":
                    foreach (var element in Ids(_file.Values(id), 0))
                        Item(element, color, pieces, lines, depth + 1);
                    break;
                case "IFCPOLYLINE" or "IFCINDEXEDPOLYCURVE" or "IFCCOMPOSITECURVE" or "IFCTRIMMEDCURVE" or "IFCCIRCLE" or "IFCELLIPSE" or "IFCBSPLINECURVEWITHKNOTS" or "IFCRATIONALBSPLINECURVEWITHKNOTS":
                    if (_curves.Curve(id) is { Count: > 1 } curve)
                        lines.Add(curve);
                    break;
                case "IFCSHELLBASEDSURFACEMODEL" or "IFCFACEBASEDSURFACEMODEL":
                    foreach (var shell in Ids(_file.Values(id), 0))
                        Item(shell, color, pieces, lines, depth + 1);
                    break;
                case "IFCCARTESIANPOINT" or "IFCTEXTLITERAL" or "IFCTEXTLITERALWITHEXTENT" or "IFCBOUNDINGBOX" or "IFCANNOTATIONFILLAREA":
                    break;
                default:
                    if (Solid(id, type, depth, pieces, color) is { FaceCount: > 0 } shape)
                        pieces.Add(new Piece(shape, color));
                    break;
            }
        }

        /// <summary>A single body. Faces that have a colour of their own go straight to <paramref name="pieces"/>.</summary>
        private Shape? Solid(int id, string type, int depth, List<Piece>? pieces = null, uint? color = null)
        {
            if (depth > MaxDepth * 4)
                return null;
            var v = type is "IFCTRIANGULATEDFACESET" or "IFCCLOSEDSHELL" or "IFCOPENSHELL" or "IFCCONNECTEDFACESET" ? [] : _file.Values(id);
            switch (type)
            {
                case "IFCFACETEDBREP" or "IFCFACETEDBREPWITHVOIDS" or "IFCADVANCEDBREP" or "IFCADVANCEDBREPWITHVOIDS" or "IFCMANIFOLDSOLIDBREP":
                {
                    var outer = Id(v, 0);
                    return Faces(outer, pieces, _styles.TryGetValue(outer, out var own) ? own : color);
                }
                case "IFCCLOSEDSHELL" or "IFCOPENSHELL" or "IFCCONNECTEDFACESET":
                    return Faces(id, pieces, color);
                case "IFCTRIANGULATEDFACESET" or "IFCTRIANGULATEDIRREGULARNETWORK":
                    return Triangles(id);
                case "IFCPOLYGONALFACESET":
                    return Polygons(v);
                case "IFCEXTRUDEDAREASOLID":
                    return Extrude(v, null);
                case "IFCEXTRUDEDAREASOLIDTAPERED":
                    return Extrude(v, _curves.Profile(Id(v, 4)));
                case "IFCREVOLVEDAREASOLID" or "IFCREVOLVEDAREASOLIDTAPERED":
                    return Revolve(v);
                case "IFCSWEPTDISKSOLID" or "IFCSWEPTDISKSOLIDPOLYGONAL":
                    return Pipe(v);
                case "IFCFIXEDREFERENCESWEPTAREASOLID":
                    return Sweep(v, _file.Point(Id(v, 5)));
                case "IFCSURFACECURVESWEPTAREASOLID":
                    return Sweep(v, new P3(0, 0, 1));
                case "IFCBOOLEANRESULT" or "IFCBOOLEANCLIPPINGRESULT":
                    return Combine(v, depth);
                case "IFCCSGSOLID":
                    return Solid(Id(v, 0), _file.TypeOf(Id(v, 0)), depth + 1);
                case "IFCBLOCK":
                {
                    double x = Number(v, 1), y = Number(v, 2);
                    return Moved(Prism([[new(0, 0, 0), new(x, 0, 0), new(x, y, 0), new(0, y, 0)]], new P3(0, 0, Number(v, 3))), _curves.Placement(Id(v, 0)));
                }
                case "IFCRIGHTCIRCULARCYLINDER":
                    return Moved(Prism([Round(Number(v, 2))], new P3(0, 0, Number(v, 1))), _curves.Placement(Id(v, 0)));
                case "IFCRIGHTCIRCULARCONE":
                    return Moved(Pointed(Round(Number(v, 2)), new P3(0, 0, Number(v, 1))), _curves.Placement(Id(v, 0)));
                case "IFCRECTANGULARPYRAMID":
                {
                    double x = Number(v, 1), y = Number(v, 2);
                    return Moved(Pointed([new(0, 0, 0), new(x, 0, 0), new(x, y, 0), new(0, y, 0)], new P3(x / 2, y / 2, Number(v, 3))), _curves.Placement(Id(v, 0)));
                }
                case "IFCSPHERE":
                    return Moved(Ball(Number(v, 1)), _curves.Placement(Id(v, 0)));
                case "IFCCURVEBOUNDEDPLANE":
                {
                    var frame = _curves.Placement(Id(_file.Values(Id(v, 0)), 0));
                    var shape = new Shape();
                    shape.AddPolygon([.. new[] { Id(v, 1) }.Concat(Ids(v, 2)).Select(c => (IReadOnlyList<P3>)_curves.Curve(c).Select(frame.Place).ToList())]);
                    return shape;
                }
                default:
                    Interlocked.Increment(ref _skipped);
                    return null;
            }
        }

        private List<P3> Round(double radius)
        {
            var n = Math.Max(8, _curves.Segments(radius));
            return [.. Enumerable.Range(0, n).Select(i => new P3(radius * Math.Cos(2 * Math.PI * i / n), radius * Math.Sin(2 * Math.PI * i / n), 0))];
        }

        // ───────── Faces given one by one ─────────

        private Shape Faces(int shell, List<Piece>? pieces, uint? color)
        {
            var shape = new Shape();
            List<int> faces = [], bounds = [], corner = [];
            var points = new Dictionary<int, int>();
            _file.References(shell, faces);
            foreach (var face in faces)
            {
                _ct.ThrowIfCancellationRequested();
                var target = shape;
                // Single faces in another colour: rare, but that is how some programs paint.
                if (pieces is not null && _styles.Count > 0 && _styles.TryGetValue(face, out var own) && own != color)
                    pieces.Add(new Piece(target = new Shape(), own));
                bounds.Clear();
                if (_file.TypeOf(face) == "IFCFACE")
                    _file.References(face, bounds);
                else
                {
                    var v = _file.Values(face);
                    bounds.AddRange(Ids(v, 0));
                    // Curved faces: only what their border spans. Flat and gently curved ones come out right.
                    if (_file.TypeOf(face) is "IFCADVANCEDFACE" && _file.TypeOf(Id(v, 1)) != "IFCPLANE")
                    {
                        if (CurvedFace(v, bounds) is { } curved)
                        {
                            target.Append(curved);
                            continue;
                        }
                        Interlocked.Increment(ref _skipped);
                    }
                }
                if (bounds.Count == 1 && ReferenceEquals(target, shape) && LoopOf(bounds[0], corner))
                {
                    // The usual case without any detour: corners that are shared stay shared.
                    if (_file.EndsWithFalse(bounds[0]))
                        corner.Reverse();
                    if (corner.Count is 3)
                    {
                        Span<int> three = [Shared(corner[0]), Shared(corner[1]), Shared(corner[2])];
                        shape.Add(three);
                        continue;
                    }
                }
                var loops = new List<IReadOnlyList<P3>>();
                foreach (var bound in bounds)
                {
                    var loop = Border(bound);
                    if (loop.Count < 3)
                        continue;
                    if (_file.TypeOf(bound) == "IFCFACEOUTERBOUND")
                        loops.Insert(0, loop);
                    else
                        loops.Add(loop);
                }
                if (loops.Count > 1 && _file.TypeOf(bounds[0]) != "IFCFACEOUTERBOUND" && !bounds.Any(b => _file.TypeOf(b) == "IFCFACEOUTERBOUND"))
                    loops = [.. loops.OrderByDescending(l => P3.Newell(l).Length)];
                target.AddPolygon(loops);
            }
            return shape;

            int Shared(int point)
            {
                if (!points.TryGetValue(point, out var index))
                {
                    points[point] = index = shape.Points.Count;
                    shape.Points.Add(_file.Point(point));
                }
                return index;
            }
        }

        private readonly ThreadLocal<List<int>> _ids = new(() => []);

        /// <summary>The corner points of a face border that is a plain polygon.</summary>
        private bool LoopOf(int bound, List<int> corners)
        {
            corners.Clear();
            var ids = _ids.Value!;
            ids.Clear();
            _file.References(bound, ids);
            if (ids.Count == 0 || _file.TypeOf(ids[0]) != "IFCPOLYLOOP")
                return false;
            _file.References(ids[0], corners);
            return true;
        }

        private List<P3> Border(int bound)
        {
            var corners = new List<int>();
            var points = new List<P3>();
            if (LoopOf(bound, corners))
            {
                foreach (var corner in corners)
                    points.Add(_file.Point(corner));
            }
            else
            {
                var loop = Id(_file.Values(bound), 0);
                if (_file.TypeOf(loop) == "IFCEDGELOOP")
                    foreach (var oriented in Ids(_file.Values(loop), 0))
                        Join(points, Edge(oriented));
                while (points.Count > 1 && (points[0] - points[^1]).Length < 1e-9)
                    points.RemoveAt(points.Count - 1);
            }
            if (_file.EndsWithFalse(bound))
                points.Reverse();
            return points;
        }

        private List<P3> Edge(int oriented)
        {
            var o = _file.Values(oriented);
            var e = _file.Values(Id(o, 2));
            P3 Vertex(int index) => _file.Point(Id(_file.Values(Id(e, index)), 0));
            P3 from = Vertex(0), to = Vertex(1);
            var points = new List<P3>();
            if (_file.TypeOf(Id(o, 2)) == "IFCEDGECURVE" && Id(e, 2) is > 0 and var curve)
                points = Between(curve, from, to, IsTrue(e, 3, true));
            if (points.Count < 2)
                points = [from, to];
            if (!IsTrue(o, 3, true))
                points.Reverse();
            return points;
        }

        private List<P3> Between(int curve, P3 from, P3 to, bool forward)
        {
            while (_file.TypeOf(curve) is "IFCSURFACECURVE" or "IFCSEAMCURVE" or "IFCINTERSECTIONCURVE" or "IFCTRIMMEDCURVE")
                curve = Id(_file.Values(curve), 0);
            if (_file.TypeOf(curve) is "IFCCIRCLE" or "IFCELLIPSE")
            {
                var v = _file.Values(curve);
                var frame = _curves.Placement(Id(v, 0));
                double a = Number(v, 1), b = _file.TypeOf(curve) == "IFCELLIPSE" ? Number(v, 2) : a;
                double Angle(P3 p) => Math.Atan2(P3.Dot(p - frame.O, frame.Y) / b, P3.Dot(p - frame.O, frame.X) / a);
                double start = Angle(from), end = Angle(to);
                if ((from - to).Length < 1e-9 * Math.Max(1, a))
                    end = start + (forward ? 2 : -2) * Math.PI;
                else if (forward && end <= start)
                    end += 2 * Math.PI;
                else if (!forward && end >= start)
                    end -= 2 * Math.PI;
                var n = Math.Max(1, _curves.Segments(Math.Max(a, b), end - start));
                return [.. Enumerable.Range(0, n + 1).Select(i => i == 0 ? from : i == n ? to
                    : frame.Place(new P3(a * Math.Cos(start + (end - start) * i / n), b * Math.Sin(start + (end - start) * i / n), 0)))];
            }
            if (_file.TypeOf(curve) == "IFCLINE")
                return [from, to];
            var points = _curves.Curve(curve);
            if (points.Count < 2)
                return [from, to];
            // Between the two corners only, in the right direction.
            int Nearest(P3 p) => Enumerable.Range(0, points.Count).MinBy(i => (points[i] - p).Length);
            int first = Nearest(from), last = Nearest(to);
            List<P3> part = first == last ? (forward ? points : [.. Enumerable.Reverse(points)])
                : first < last ? points.GetRange(first, last - first + 1) : [.. Enumerable.Reverse(points.GetRange(last, first - last + 1))];
            part[0] = from;
            part[^1] = to;
            return part;
        }

        /// <summary>A face on a cylinder, a cone, a ball, a ring or a free surface: its border is laid flat, divided there and bent back.</summary>
        private Shape? CurvedFace(object?[] v, List<int> bounds)
        {
            if (IfcSurface.Of(_file, _curves, Id(v, 1)) is not { } surface)
                return null;
            var loops = bounds.Select(b => (Loop: Border(b), Outer: _file.TypeOf(b) == "IFCFACEOUTERBOUND")).Where(l => l.Loop.Count >= 3).OrderByDescending(l => l.Outer).Select(l => l.Loop).ToList();
            return loops.Count == 0 ? null : surface.Mesh(loops, IsTrue(v, 2, true));
        }

        private Shape Triangles(int id)
        {
            var shape = new Shape();
            var numbers = new List<double>();
            List<int> references = [], corners = [], ends = [];
            _file.References(id, references);
            if (references.Count == 0)
                return shape;
            _file.Numbers(references[0], numbers);
            shape.Points.Capacity = numbers.Count / 3;
            for (var i = 0; i + 2 < numbers.Count; i += 3)
                shape.Points.Add(new P3(numbers[i], numbers[i + 1], numbers[i + 2]));
            _file.Lists(id, 3, corners, ends);
            var other = Indirect(id, 4);
            for (var i = 0; i + 2 < corners.Count; i += 3)
                AddCorners(shape, [corners[i], corners[i + 1], corners[i + 2]], other);
            return shape;
        }

        private List<int> Indirect(int id, int argument)
        {
            var list = new List<int>();
            _file.Lists(id, argument, list, []);
            return list;
        }

        private static void AddCorners(Shape shape, ReadOnlySpan<int> corners, List<int> other)
        {
            Span<int> face = stackalloc int[corners.Length];
            for (var i = 0; i < corners.Length; i++)
            {
                var index = corners[i];
                if (other.Count > 0)
                    index = index >= 1 && index <= other.Count ? other[index - 1] : 0;
                if (index < 1 || index > shape.Points.Count)
                    return;
                face[i] = index - 1;
            }
            shape.Add(face);
        }

        private Shape Polygons(object?[] v)
        {
            var shape = new Shape();
            var numbers = new List<double>();
            _file.Numbers(Id(v, 0), numbers);
            for (var i = 0; i + 2 < numbers.Count; i += 3)
                shape.Points.Add(new P3(numbers[i], numbers[i + 1], numbers[i + 2]));
            var count = shape.Points.Count;
            var other = v.Length > 3 && v[3] is object?[] list ? list.Select(x => (int)Number(x, 0)).ToList() : [];
            foreach (var face in Ids(v, 2))
            {
                List<int> corners = [], ends = [];
                _file.Lists(face, 0, corners, ends);
                if (corners.Count <= 3 && _file.TypeOf(face) == "IFCINDEXEDPOLYGONALFACE")
                {
                    if (corners.Count == 3)
                        AddCorners(shape, [.. corners], other);
                    continue;
                }
                if (_file.TypeOf(face) == "IFCINDEXEDPOLYGONALFACEWITHVOIDS")
                    _file.Lists(face, 1, corners, ends);
                var loops = new List<IReadOnlyList<P3>>();
                var from = 0;
                foreach (var end in ends)
                {
                    loops.Add([.. corners.GetRange(from, end - from).Select(c => other.Count > 0 ? (c >= 1 && c <= other.Count ? other[c - 1] : 0) : c)
                        .Where(c => c >= 1 && c <= count).Select(c => shape.Points[c - 1])]);
                    from = end;
                }
                shape.AddPolygon(loops);
            }
            return shape;
        }

        // ───────── Bodies made from a cross-section ─────────

        /// <summary>An outline (with holes) pulled along a straight line.</summary>
        private static Shape Prism(IReadOnlyList<IReadOnlyList<P3>> loops, P3 along, IReadOnlyList<IReadOnlyList<P3>>? end = null)
        {
            var shape = new Shape();
            if (loops.Count == 0 || loops[0].Count < 3)
                return shape;
            var outward = P3.Newell(loops[0]);
            if (P3.Dot(outward, along) < 0)
                loops = [.. loops.Select(l => (IReadOnlyList<P3>)[.. l.Reverse()])];
            else if (end is null)
                loops = [.. loops];
            if (end is not null && P3.Dot(outward, along) < 0)
                end = [.. end.Select(l => (IReadOnlyList<P3>)[.. l.Reverse()])];
            var top = end ?? [.. loops.Select(l => (IReadOnlyList<P3>)[.. l.Select(p => p + along)])];
            shape.AddPolygon([.. loops.Select(l => (IReadOnlyList<P3>)[.. l.Reverse()])]);
            shape.AddPolygon(top);
            var main = P3.Newell(loops[0]);
            for (var i = 0; i < loops.Count; i++)
            {
                // A hole runs the other way round, whatever the file says.
                var turned = i > 0 && P3.Dot(P3.Newell(loops[i]), main) > 0;
                Wall(shape, turned ? [.. loops[i].Reverse()] : loops[i], turned ? [.. top[i].Reverse()] : top[i], closed: true);
            }
            return shape;
        }

        private static void Wall(Shape shape, IReadOnlyList<P3> from, IReadOnlyList<P3> to, bool closed)
        {
            var n = Math.Min(from.Count, to.Count);
            var first = shape.Points.Count;
            for (var i = 0; i < n; i++)
            {
                shape.Points.Add(from[i]);
                shape.Points.Add(to[i]);
            }
            for (var i = 0; i < (closed ? n : n - 1); i++)
            {
                int a = first + i * 2, b = first + (i + 1) % n * 2;
                // Two triangles where the four corners aren't in one plane.
                P3 pa = shape.Points[a], pb = shape.Points[b], pc = shape.Points[b + 1], pd = shape.Points[a + 1];
                var normal = P3.Newell([pa, pb, pc, pd]);
                if (Math.Abs(P3.Dot(normal, (pa + pc) - (pb + pd))) <= 1e-7 * normal.Length * ((pc - pa).Length + (pd - pb).Length))
                    shape.Add([a, b, b + 1, a + 1]);
                else
                {
                    shape.Add([a, b, b + 1]);
                    shape.Add([a, b + 1, a + 1]);
                }
            }
        }

        private static Shape Pointed(List<P3> loop, P3 tip)
        {
            var shape = new Shape();
            shape.AddPolygon([[.. Enumerable.Reverse(loop)]]);
            for (var i = 0; i < loop.Count; i++)
                shape.AddPolygon([[loop[i], loop[(i + 1) % loop.Count], tip]]);
            return shape;
        }

        private Shape Ball(double radius)
        {
            var shape = new Shape();
            var n = Math.Max(12, _curves.Segments(radius));
            var rows = Math.Max(6, n / 2);
            P3 At(int row, int step)
            {
                double up = Math.PI * row / rows - Math.PI / 2, around = 2 * Math.PI * step / n;
                return new P3(Math.Cos(up) * Math.Cos(around), Math.Cos(up) * Math.Sin(around), Math.Sin(up)) * radius;
            }
            for (var row = 0; row < rows; row++)
                for (var step = 0; step < n; step++)
                {
                    if (row > 0)
                        shape.AddPolygon([[At(row, step), At(row, step + 1), At(row + 1, step)]]);
                    if (row < rows - 1)
                        shape.AddPolygon([[At(row, step + 1), At(row + 1, step + 1), At(row + 1, step)]]);
                }
            return shape;
        }

        private Shape Extrude(object?[] v, List<List<List<P3>>>? ends)
        {
            var shape = new Shape();
            var profiles = _curves.Profile(Id(v, 0));
            if (profiles.Count == 0)
                Interlocked.Increment(ref _skipped);
            var along = _file.Point(Id(v, 2)).Unit(new P3(0, 0, 1)) * Number(v, 3);
            for (var i = 0; i < profiles.Count; i++)
            {
                IReadOnlyList<IReadOnlyList<P3>>? end = null;
                if (ends is not null && i < ends.Count && ends[i].Count == profiles[i].Count && ends[i].Zip(profiles[i]).All(p => p.First.Count == p.Second.Count))
                    end = [.. ends[i].Select(l => (IReadOnlyList<P3>)[.. l.Select(p => p + along)])];
                shape.Append(Prism(profiles[i], along, end));
            }
            return Id(v, 1) is > 0 and var place ? Moved(shape, _curves.Placement(place)) : shape;
        }

        private Shape Revolve(object?[] v)
        {
            var shape = new Shape();
            var axis = _curves.Placement(Id(v, 2));
            var angle = Math.Clamp(Number(v, 3) * Angle, -2 * Math.PI, 2 * Math.PI);
            var full = Math.Abs(angle) > 2 * Math.PI - 1e-6;
            foreach (var loops in _curves.Profile(Id(v, 0)))
            {
                var reach = loops[0].Max(p => Away(p));
                var n = Math.Max(full ? 8 : 1, _curves.Segments(reach, angle));
                P3 Turned(P3 p, int step)
                {
                    var a = angle * step / n;
                    var d = p - axis.O;
                    var height = axis.Z * P3.Dot(d, axis.Z);
                    var out1 = d - height;
                    return axis.O + height + out1 * Math.Cos(a) + P3.Cross(axis.Z, out1) * Math.Sin(a);
                }
                double Away(P3 p)
                {
                    var d = p - axis.O;
                    return (d - axis.Z * P3.Dot(d, axis.Z)).Length;
                }
                // The first step shows whether the outline runs with the movement or against it.
                var middle = loops[0].MaxBy(Away);
                var against = P3.Dot(P3.Newell(loops[0]), Turned(middle, 1) - middle) < 0;
                var main = P3.Newell(loops[0]);
                for (var i = 0; i < loops.Count; i++)
                {
                    IReadOnlyList<P3> loop = loops[i];
                    if (against != (i > 0 && P3.Dot(P3.Newell(loop), main) > 0))
                        loop = [.. loop.Reverse()];
                    for (var step = 0; step < n; step++)
                        Wall(shape, [.. loop.Select(p => Turned(p, step))], [.. loop.Select(p => Turned(p, step + 1))], closed: true);
                }
                if (!full)
                {
                    var start = loops.Select(l => (IReadOnlyList<P3>)(against ? l : [.. Enumerable.Reverse(l)])).ToList();
                    shape.AddPolygon(start);
                    shape.AddPolygon([.. start.Select(l => (IReadOnlyList<P3>)[.. l.Reverse().Select(p => Turned(p, n))])]);
                }
            }
            return Id(v, 1) is > 0 and var place ? Moved(shape, _curves.Placement(place)) : shape;
        }

        private double Angle { get; set; } = 1;

        private Shape Pipe(object?[] v)
        {
            var path = Clean(_curves.Curve(Id(v, 0)));
            double radius = Number(v, 1), inner = Number(v, 2);
            var n = Math.Clamp(_curves.Segments(radius), 8, 24);
            List<P3> Ring(double r) => [.. Enumerable.Range(0, n).Select(i => new P3(r * Math.Cos(2 * Math.PI * i / n), r * Math.Sin(2 * Math.PI * i / n), 0))];
            return Along(inner > 0 && inner < radius ? [Ring(radius), Ring(inner)] : [Ring(radius)], path, null);
        }

        private Shape Sweep(object?[] v, P3 up)
        {
            var shape = new Shape();
            var path = Clean(_curves.Curve(Id(v, 2)));
            foreach (var loops in _curves.Profile(Id(v, 0)))
                shape.Append(Along(loops, path, up));
            return Id(v, 1) is > 0 and var place ? Moved(shape, _curves.Placement(place)) : shape;
        }

        private static List<P3> Clean(List<P3> path)
        {
            var points = new List<P3>();
            Join(points, path);
            return points;
        }

        /// <summary>An outline led along a path; at each bend it is cut in the middle of the angle.</summary>
        private static Shape Along(List<List<P3>> loops, List<P3> path, P3? up)
        {
            var shape = new Shape();
            if (path.Count < 2 || loops.Count == 0 || loops[0].Count < 3)
                return shape;
            var closed = path.Count > 3 && (path[0] - path[^1]).Length < 1e-9 * Math.Max(1, (path[1] - path[0]).Length);
            if (closed)
                path = path.GetRange(0, path.Count - 1);
            var count = path.Count;
            var rows = new List<List<P3>[]>();
            var first = (path[1] - path[0]).Unit(new P3(0, 0, 1));
            var side = Frame.Of(default, first, up is { } u ? P3.Cross(u, first) : null).X;
            for (var i = 0; i < count; i++)
            {
                var before = i > 0 || closed ? (path[i] - path[(i + count - 1) % count]).Unit(first) : first;
                var after = i + 1 < count || closed ? (path[(i + 1) % count] - path[i]).Unit(before) : before;
                var tangent = (before + after).Unit(after);
                var x = up is { } fixedUp && P3.Cross(fixedUp, before) is { Length: > 1e-6 } across ? across : side;
                var frame = Frame.Of(path[i], before, x);
                side = frame.X;
                var cosine = Math.Max(0.2, P3.Dot(before, tangent));
                rows.Add([.. loops.Select(l => l.Select(p =>
                {
                    // Slide along the piece before the bend until the cutting plane is met.
                    var q = frame.Turn(p with { Z = 0 });
                    return path[i] + q - before * (P3.Dot(q, tangent) / cosine);
                }).ToList())]);
            }
            var against = P3.Newell(loops[0]).Z < 0;
            for (var i = 0; i < loops.Count; i++)
            {
                var turn = against != (i > 0 && P3.Newell(loops[i]).Z * P3.Newell(loops[0]).Z > 0);
                for (var step = 0; step < (closed ? count : count - 1); step++)
                {
                    IReadOnlyList<P3> a = rows[step][i], b = rows[(step + 1) % count][i];
                    Wall(shape, turn ? [.. a.Reverse()] : a, turn ? [.. b.Reverse()] : b, closed: true);
                }
            }
            if (!closed)
            {
                IReadOnlyList<P3> Turned(List<P3> l, bool turn) => turn ? [.. Enumerable.Reverse(l)] : l;
                shape.AddPolygon([.. rows[0].Select(l => Turned(l, !against))]);
                shape.AddPolygon([.. rows[^1].Select(l => Turned(l, against))]);
            }
            return shape;
        }

        // ───────── One body without another ─────────

        private Shape? Combine(object?[] v, int depth)
        {
            // Roof shapes are cut a dozen times in a row: gather the cutters first, then cut once.
            var tools = new List<int>();
            var first = Id(v, 1);
            var operation = v.Length > 0 && v[0] is StepEnum { Name: var name } ? name : "";
            if (operation == "DIFFERENCE")
            {
                tools.Add(Id(v, 2));
                while (_file.TypeOf(first) is "IFCBOOLEANRESULT" or "IFCBOOLEANCLIPPINGRESULT" && tools.Count < 500)
                {
                    var inner = _file.Values(first);
                    if (inner is not [StepEnum { Name: "DIFFERENCE" }, ..])
                        break;
                    tools.Add(Id(inner, 2));
                    first = Id(inner, 1);
                }
            }
            if (Solid(first, _file.TypeOf(first), depth + 1) is not { FaceCount: > 0 } body)
                return null;
            if (tools.Count > 0)
                return SolidMath.Subtract(body, [.. tools.Select(t => Cutter(t, body, depth)).OfType<Shape>()]);
            if (Cutter(Id(v, 2), body, depth) is not { } other)
                return body;
            if (operation == "INTERSECTION")
                return SolidMath.Intersect(body, other);
            body.Append(other);
            return body;
        }

        private Shape? Cutter(int id, Shape body, int depth)
        {
            var type = _file.TypeOf(id);
            if (type is not ("IFCHALFSPACESOLID" or "IFCPOLYGONALBOUNDEDHALFSPACE" or "IFCBOXEDHALFSPACE"))
                return Solid(id, type, depth + 1);
            var v = _file.Values(id);
            var surface = _file.Values(Id(v, 0));
            if (_file.TypeOf(Id(v, 0)) != "IFCPLANE")
                return null;
            var plane = _curves.Placement(Id(surface, 0));
            // "Agrees": the material lies on the side the plane doesn't point to.
            var into = IsTrue(v, 1, true) ? -plane.Z : plane.Z;
            var (min, max) = body.Bounds();
            var middle = (min + max) * 0.5;
            var reach = (max - min).Length * 2 + (plane.O - middle).Length * 0.001 + 1e-9;
            if (type != "IFCPOLYGONALBOUNDEDHALFSPACE")
            {
                // Half of the space as a box that is larger than the body.
                var center = middle - plane.Z * P3.Dot(middle - plane.O, plane.Z);
                P3 x = plane.X * reach, y = plane.Y * reach;
                return Prism([[center - x - y, center + x - y, center + x + y, center - x + y]], into * (reach * 2));
            }
            // The same, but only under a given outline: a column whose one end is cut by the plane.
            var frame = _curves.Placement(Id(v, 2));
            var outline = Clean(_curves.Curve(Id(v, 3))).Select(p => frame.Place(p with { Z = 0 })).ToList();
            while (outline.Count > 1 && (outline[0] - outline[^1]).Length < 1e-9)
                outline.RemoveAt(outline.Count - 1);
            if (outline.Count < 3)
                return null;
            var slope = P3.Dot(frame.Z, plane.Z);
            var height = P3.Dot(middle - frame.O, frame.Z);
            if (Math.Abs(slope) < 1e-6)
            {
                var column = Prism([[.. outline.Select(p => p + frame.Z * (height - reach))]], frame.Z * (2 * reach));
                var side = middle - plane.Z * P3.Dot(middle - plane.O, plane.Z);
                P3 px = plane.X * reach, py = plane.Y * reach;
                return SolidMath.Intersect(column, Prism([[side - px - py, side + px - py, side + px + py, side - px + py]], into * (reach * 2)));
            }
            var cut = outline.Select(p => p + frame.Z * (P3.Dot(plane.O - p, plane.Z) / slope)).ToList();
            var toward = P3.Dot(frame.Z, into) > 0 ? 1 : -1;
            var far = height + toward * reach;
            // Beyond the body on the far side, also where the plane runs steeply.
            var away = outline.Select((p, i) => p + frame.Z * (toward > 0 ? Math.Max(far, P3.Dot(cut[i] - p, frame.Z) + reach * 0.01) : Math.Min(far, P3.Dot(cut[i] - p, frame.Z) - reach * 0.01))).ToList();
            return Prism([cut], frame.Z * (toward * reach), [away]);
        }

        // ───────── Colours ─────────

        private void ReadStyles()
        {
            foreach (var id in _file.Of("IFCSTYLEDITEM"))
            {
                var v = _file.Values(id);
                if (Id(v, 0) is > 0 and var item && Style(Ids(v, 1), 0) is { } color)
                    _styles[item] = color;
            }
            foreach (var id in _file.Of("IFCMATERIALDEFINITIONREPRESENTATION"))
            {
                var v = _file.Values(id);
                foreach (var representation in Ids(v, 2))
                    foreach (var item in Ids(_file.Values(representation), 3))
                        if (Style(Ids(_file.Values(item), 1), 0) is { } color)
                            _materials[Id(v, 3)] = color;
            }
            foreach (var id in _materials.Count > 0 ? _file.Of("IFCRELASSOCIATESMATERIAL") : [])
            {
                var v = _file.Values(id);
                foreach (var element in Ids(v, 4))
                    _materialOf[element] = Id(v, 5);
            }
        }

        private uint? Style(IEnumerable<int> styles, int depth)
        {
            foreach (var id in styles)
            {
                var v = _file.Values(id);
                switch (_file.TypeOf(id))
                {
                    case "IFCPRESENTATIONSTYLEASSIGNMENT" when depth < 4:
                        if (Style(Ids(v, 0), depth + 1) is { } inner)
                            return inner;
                        break;
                    case "IFCSURFACESTYLE" when depth < 4:
                        if (Style(Ids(v, 2), depth + 1) is { } surface)
                            return surface;
                        break;
                    case "IFCSURFACESTYLERENDERING" or "IFCSURFACESTYLESHADING":
                        var rgb = _file.Values(Id(v, 0));
                        var opaque = 1 - Math.Clamp(Number(v, 1), 0, 0.9);
                        return GpuModel.Pack(new Vector4((float)Number(rgb, 1), (float)Number(rgb, 2), (float)Number(rgb, 3), (float)opaque));
                }
            }
            return null;
        }

        private uint ColorOf(int element, string type)
        {
            if (_materials.Count > 0)
            {
                if (_materialOf.TryGetValue(element, out var material) && Material(material, 0) is { } own)
                    return own;
                if (_typeOf.TryGetValue(element, out var kind) && _materialOf.TryGetValue(kind, out material) && Material(material, 0) is { } shared)
                    return shared;
            }
            return Usual.TryGetValue(type.Replace("STANDARDCASE", ""), out var color) ? color : Rgb(0xD9, 0xD7, 0xD1);
        }

        /// <summary>The first coloured layer of a wall counts for the whole wall.</summary>
        private uint? Material(int id, int depth)
        {
            if (_materials.TryGetValue(id, out var color))
                return color;
            if (id == 0 || depth > 4 || _file.TypeOf(id) == "IFCMATERIAL")
                return null;
            var inner = new List<int>();
            _file.References(id, inner);
            foreach (var part in inner)
                if (_file.TypeOf(part).StartsWith("IFCMATERIAL", StringComparison.Ordinal) && Material(part, depth + 1) is { } found)
                    return found;
            return null;
        }

        // ───────── Units ─────────

        private (double Metres, double Radians) Units()
        {
            double metres = 1, radians = 1;
            foreach (var unit in _file.Of("IFCUNITASSIGNMENT").Take(1).SelectMany(id => Ids(_file.Values(id), 0)))
            {
                var v = _file.Values(unit);
                if (v.Length < 3 || v[1] is not StepEnum { Name: var kind } || kind is not ("LENGTHUNIT" or "PLANEANGLEUNIT"))
                    continue;
                var size = UnitSize(unit, 0);
                if (kind == "LENGTHUNIT")
                    metres = size;
                else
                    radians = size;
            }
            Angle = radians;
            return (metres, radians);
        }

        private double UnitSize(int unit, int depth)
        {
            var v = _file.Values(unit);
            if (_file.TypeOf(unit) == "IFCSIUNIT")
                return v.Length > 2 && v[2] is StepEnum { Name: var prefix }
                    ? prefix switch { "MILLI" => 1e-3, "CENTI" => 1e-2, "DECI" => 1e-1, "KILO" => 1e3, "MICRO" => 1e-6, "HECTO" => 100, "DECA" => 10, _ => 1 } : 1;
            if (_file.TypeOf(unit) is "IFCCONVERSIONBASEDUNIT" or "IFCCONVERSIONBASEDUNITWITHOFFSET" && depth < 4)
            {
                var measure = _file.Values(Id(v, 3));
                var size = Number(measure, 0, 1) * UnitSize(Id(measure, 1), depth + 1);
                return size > 0 ? size : 1;
            }
            return 1;
        }

        // ───────── Into one model ─────────

        private PreviewModel Collect(List<Element> elements)
        {
            var model = new Model3D();
            var parts = new Dictionary<uint, MeshPart>();
            // Building sites lie far from zero; with their full digits everything moves to the first point.
            P3? zero = null;
            Vector3 At(P3 p)
            {
                zero ??= p;
                var d = (p - zero.Value) * _unit;
                return new Vector3((float)d.X, (float)d.Z, (float)-d.Y); // Z up → Y up
            }
            var drawn = 0;
            foreach (var element in elements)
            {
                foreach (var piece in element.Pieces)
                {
                    _ct.ThrowIfCancellationRequested();
                    var color = piece.Color ?? 0xFFFFFFFF;
                    if (!parts.TryGetValue(color, out var part))
                    {
                        parts[color] = part = new MeshPart { Material = model.Materials.Count };
                        var srgb = new Vector4((color & 0xFF) / 255f, (color >> 8 & 0xFF) / 255f, (color >> 16 & 0xFF) / 255f, (color >> 24) / 255f);
                        model.Materials.Add(new Material3D { BaseColor = MeshMath.SrgbToLinear(srgb), DoubleSided = true });
                        model.Parts.Add(part);
                    }
                    var first = part.VertexCount;
                    foreach (var point in piece.Shape.Points)
                        part.AddVertex(At(element.Place.Place(point)));
                    var from = 0;
                    foreach (var end in piece.Shape.Ends)
                    {
                        for (var i = from + 1; i + 1 < end; i++)
                            part.AddTriangle(first + piece.Shape.Corners[from], first + piece.Shape.Corners[i], first + piece.Shape.Corners[i + 1]);
                        from = end;
                    }
                    drawn++;
                }
            }
            model.Parts.RemoveAll(p => p.TriangleCount == 0);
            var result = new PreviewModel { Model = model, Kind = _file.Schema, Skipped = _skipped };
            foreach (var element in elements.Where(e => drawn == 0 || e.Pieces.Count == 0))
            {
                foreach (var line in element.Lines)
                {
                    for (var i = 1; i < line.Count; i++)
                    {
                        Vector3 a = At(element.Place.Place(line[i - 1])), b = At(element.Place.Place(line[i]));
                        result.Lines.AddRange([a.X, a.Y, a.Z, b.X, b.Y, b.Z]);
                    }
                }
            }
            return result;
        }
    }
}
