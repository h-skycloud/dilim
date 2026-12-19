// The same walk through a drawing, but for the 3D view of the preview: faces, meshes and entities with a thickness as
// triangles, the other lines as they stand in space. Texts, hatches and dimensions stay in the plan.

using System.Numerics;
using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.Tables;
using ACadSharp.Types.Units;
using Dilim.Engines.Models3D;
using Dilim.Engines.Preview;
using SkiaSharp;

namespace Dilim.Engines.Cad;

internal sealed partial class CadSceneBuilder
{
    private const int MaxSpaceTriangles = 6_000_000;
    private const int MaxSpaceLines = 3_000_000;

    /// <summary>Whether a 3D view would show more than the plan: a quick look at what kinds of entities there are.</summary>
    public static bool HasSpace(CadDocument document) =>
        document.BlockRecords.Any(block => block.Entities.Any(e => e is PolyfaceMesh or PolygonMesh or Mesh || e is Face3D face && !IsFlat(face) || ThicknessOf(e) != 0));

    /// <summary>Hardly anything but faces: the file is a model, not a plan.</summary>
    public static bool IsModel(CadDocument document)
    {
        long faces = 0, all = 0;
        foreach (var block in document.BlockRecords)
        {
            foreach (var entity in block.Entities)
            {
                all++;
                if (entity is Face3D or PolyfaceMesh or PolygonMesh or Mesh)
                    faces++;
            }
        }
        return faces > all * 0.6;
    }

    private static bool IsFlat(Face3D face) =>
        face.FirstCorner.Z == 0 && face.SecondCorner.Z == 0 && face.ThirdCorner.Z == 0 && face.FourthCorner.Z == 0;

    private static double ThicknessOf(Entity entity) => entity switch
    {
        Line line => line.Thickness,
        Circle circle => circle.Thickness, // arcs too
        LwPolyline polyline => polyline.Thickness,
        Polyline2D polyline => polyline.Thickness,
        Solid solid => solid.Thickness,
        _ => 0,
    };

    /// <summary>The drawing as a 3D model; null when it is flat after all.</summary>
    public static PreviewModel? BuildSpace(CadDocument document, CancellationToken ct)
    {
        var walk = new SpaceWalk(document, ct);
        walk.Entities(document.ModelSpace.Entities, DrawContext.Root);
        return walk.Finish();
    }

    private sealed class SpaceWalk(CadDocument document, CancellationToken ct)
    {
        private readonly Model3D _model = new();
        private readonly Dictionary<uint, MeshPart> _parts = [];
        private readonly List<float> _lines = [];
        private readonly double _unit = Millimetres(document.Header.InsUnits);
        private Vec3? _zero;
        private int _visited, _triangles, _skipped;

        private static double Millimetres(UnitsType unit) => unit switch
        {
            UnitsType.Inches => 25.4, UnitsType.Feet => 304.8, UnitsType.Millimeters => 1, UnitsType.Centimeters => 10, UnitsType.Decimeters => 100,
            UnitsType.Meters => 1000, UnitsType.Kilometers => 1e6, UnitsType.Yards => 914.4, UnitsType.Miles => 1_609_344, _ => 0,
        };

        public PreviewModel? Finish()
        {
            _model.Parts.RemoveAll(p => p.TriangleCount == 0);
            if (_model.TriangleCount == 0)
                return null;
            var result = new PreviewModel { Model = _model, Skipped = _skipped, Unitless = _unit == 0 };
            result.Lines.AddRange(_lines);
            return result;
        }

        private Vector3 At(Vec3 p)
        {
            _zero ??= p;
            var d = (p - _zero.Value) * (_unit == 0 ? 1 : _unit);
            return new Vector3((float)d.X, (float)d.Z, (float)-d.Y); // Z up → Y up
        }

        public void Entities(IEnumerable<Entity> entities, DrawContext context)
        {
            foreach (var entity in entities)
            {
                if ((++_visited & 1023) == 0)
                    ct.ThrowIfCancellationRequested();
                if (_triangles > MaxSpaceTriangles || entity.IsInvisible)
                    continue;
                var layer = EffectiveLayer(entity, context);
                try
                {
                    if (entity is Insert insert)
                        Insert(insert, layer, context);
                    else if (IsShown(layer))
                        One(entity, layer, context);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _skipped++;
                }
            }
        }

        private void Insert(Insert insert, Layer layer, DrawContext context)
        {
            if (IsFrozen(layer) || insert.Block is not { } block || context.Depth >= MaxDepth)
                return;
            var inner = context with { InsertLayer = layer, BlockColor = ResolveColor(insert, layer, context), Depth = context.Depth + 1 };
            var basePoint = block.BlockEntity?.BasePoint ?? default;
            int columns = Math.Max(1, (int)insert.ColumnCount), rows = Math.Max(1, (int)insert.RowCount);
            if ((long)columns * rows > MaxArrayItems)
                (columns, rows) = (1, 1);
            var placement = context.Transform.Multiply(Affine3.Ocs(insert.Normal)).Multiply(Affine3.Translation(insert.InsertPoint)).Multiply(Affine3.RotationZ(insert.Rotation));
            var scale = Affine3.Scale(insert.XScale, insert.YScale, insert.ZScale).Multiply(Affine3.Translation(new Vec3(-basePoint.X, -basePoint.Y, -basePoint.Z)));
            for (var row = 0; row < rows; row++)
                for (var column = 0; column < columns; column++)
                    Entities(block.Entities, inner with
                    {
                        Transform = placement.Multiply(Affine3.Translation(new Vec3(column * insert.ColumnSpacing, row * insert.RowSpacing, 0))).Multiply(scale),
                    });
        }

        private void One(Entity entity, Layer layer, DrawContext context)
        {
            var m = context.Transform;
            switch (entity)
            {
                case Face3D face:
                    Vec3 a = m.Apply(face.FirstCorner), b = m.Apply(face.SecondCorner), c = m.Apply(face.ThirdCorner), d = m.Apply(face.FourthCorner);
                    Faces(Part(entity, layer, context), [a, b, c, d], (c - d).Length == 0 ? [0, 1, 2] : [0, 1, 2, 3]);
                    break;
                case Solid solid:
                {
                    var plane = m.Multiply(Affine3.Ocs(solid.Normal));
                    // Corners in the order 1-2-4-3.
                    Wall(entity, layer, context, [plane.Apply(solid.FirstCorner), plane.Apply(solid.SecondCorner), plane.Apply(solid.FourthCorner), plane.Apply(solid.ThirdCorner)],
                        plane.ApplyVector(new Vec3(0, 0, solid.Thickness)), closed: true, caps: true);
                    break;
                }
                case PolyfaceMesh mesh:
                {
                    var part = Part(entity, layer, context);
                    var points = mesh.Vertices.Select(v => m.Apply(v.Location)).ToArray();
                    var first = Points(part, points);
                    foreach (var face in mesh.Faces)
                        Corners(part, first, points.Length, [.. new int[] { face.Index1, face.Index2, face.Index3, face.Index4 }.Where(i => i != 0).Select(i => Math.Abs(i) - 1)]);
                    break;
                }
                case PolygonMesh mesh:
                {
                    var points = mesh.Vertices.Select(v => m.Apply(v.Location)).ToArray();
                    int rows = mesh.MVertexCount, columns = mesh.NVertexCount;
                    if (rows < 2 || columns < 2 || (long)rows * columns > points.Length)
                        return;
                    var part = Part(entity, layer, context);
                    var first = Points(part, points);
                    var closedM = mesh.Flags.HasFlag(PolylineFlags.ClosedPolylineOrClosedPolygonMeshInM);
                    var closedN = mesh.Flags.HasFlag(PolylineFlags.ClosedPolygonMeshInN);
                    for (var i = 0; i < (closedM ? rows : rows - 1); i++)
                        for (var j = 0; j < (closedN ? columns : columns - 1); j++)
                        {
                            int i2 = (i + 1) % rows, j2 = (j + 1) % columns;
                            Corners(part, first, points.Length, [i * columns + j, i * columns + j2, i2 * columns + j2, i2 * columns + j]);
                        }
                    break;
                }
                case Mesh mesh:
                {
                    var part = Part(entity, layer, context);
                    var points = mesh.Vertices.Select(v => m.Apply(v)).ToArray();
                    var first = Points(part, points);
                    foreach (var face in mesh.Faces)
                        Corners(part, first, points.Length, face);
                    break;
                }
                case Line line:
                    Wall(entity, layer, context, [m.Apply(line.StartPoint), m.Apply(line.EndPoint)], m.ApplyVector((Vec3)line.Normal * line.Thickness), closed: false, caps: false);
                    break;
                case Arc arc:
                {
                    var end = arc.EndAngle;
                    while (end <= arc.StartAngle)
                        end += 2 * Math.PI;
                    Round(arc, arc.StartAngle, end, closed: false);
                    break;
                }
                case Circle circle:
                    Round(circle, 0, 2 * Math.PI, closed: true);
                    break;
                case LwPolyline polyline:
                {
                    var plane = m.Multiply(Affine3.Ocs(polyline.Normal)).Multiply(Affine3.Translation(new Vec3(0, 0, polyline.Elevation)));
                    Wall(entity, layer, context, Bent(plane, [.. polyline.Vertices.Select(v => (new Vec2(v.Location.X, v.Location.Y), v.Bulge))], polyline.IsClosed),
                        plane.ApplyVector(new Vec3(0, 0, polyline.Thickness)), polyline.IsClosed, caps: false);
                    break;
                }
                case Polyline2D polyline when (polyline.Flags & (PolylineFlags.PolyfaceMesh | PolylineFlags.PolygonMesh)) == 0:
                {
                    var plane = m.Multiply(Affine3.Ocs(polyline.Normal)).Multiply(Affine3.Translation(new Vec3(0, 0, polyline.Elevation)));
                    Wall(entity, layer, context, Bent(plane, [.. polyline.Vertices.Select(v => (new Vec2(v.Location.X, v.Location.Y), v.Bulge))], polyline.IsClosed),
                        plane.ApplyVector(new Vec3(0, 0, polyline.Thickness)), polyline.IsClosed, caps: false);
                    break;
                }
                case Polyline3D polyline:
                    Wall(entity, layer, context, [.. polyline.Vertices.Select(v => m.Apply(v.Location))], default, polyline.IsClosed, caps: false);
                    break;
                case Spline { ControlPoints.Count: >= 2 } spline:
                    Wall(entity, layer, context, [.. CadCurves.SampleNurbs(spline.Degree, [.. spline.ControlPoints.Select(p => (Vec3)p)], spline.Knots,
                        spline.Weights.Count == spline.ControlPoints.Count ? spline.Weights : null).Select(m.Apply)], default, closed: false, caps: false);
                    break;
                case ModelerGeometry:
                    _skipped++; // ACIS bodies are stored in a closed format
                    break;
            }

            void Round(Circle circle, double from, double to, bool closed)
            {
                var plane = m.Multiply(Affine3.Ocs(circle.Normal));
                Vec3 center = circle.Center;
                var n = Math.Max(2, (int)Math.Ceiling((to - from) / (Math.PI / 20)));
                var points = new List<Vec3>();
                for (var i = 0; i <= (closed ? n - 1 : n); i++)
                {
                    var angle = from + (to - from) * i / n;
                    points.Add(plane.Apply(new Vec3(center.X + circle.Radius * Math.Cos(angle), center.Y + circle.Radius * Math.Sin(angle), center.Z)));
                }
                Wall(circle, layer, context, points, plane.ApplyVector(new Vec3(0, 0, circle.Thickness)), closed, caps: closed);
            }
        }

        private static List<Vec3> Bent(Affine3 plane, List<(Vec2 At, double Bulge)> vertices, bool closed)
        {
            var points = new List<Vec3>();
            for (var i = 0; i < vertices.Count; i++)
            {
                var (at, bulge) = vertices[i];
                points.Add(plane.Apply(new Vec3(at.X, at.Y, 0)));
                if (Math.Abs(bulge) < 1e-10 || i + 1 == vertices.Count && !closed)
                    continue;
                var next = vertices[(i + 1) % vertices.Count].At;
                if ((next - at).Length < 1e-12)
                    continue;
                var (center, radius, start, sweep) = CadCurves.BulgeArc(at, next, bulge);
                var n = Math.Max(2, (int)Math.Ceiling(Math.Abs(sweep) / (Math.PI / 20)));
                for (var step = 1; step < n; step++)
                    points.Add(plane.Apply(new Vec3(center.X + radius * Math.Cos(start + sweep * step / n), center.Y + radius * Math.Sin(start + sweep * step / n), 0)));
            }
            return points;
        }

        /// <summary>A line as it is, or pulled up to a wall when it has a thickness.</summary>
        private void Wall(Entity entity, Layer layer, DrawContext context, List<Vec3> points, Vec3 up, bool closed, bool caps)
        {
            if (points.Count < 2)
                return;
            var n = points.Count;
            if (up.Length == 0 && !(caps && entity is Solid))
            {
                if (_lines.Count > MaxSpaceLines * 6)
                    return;
                for (var i = 0; i < (closed ? n : n - 1); i++)
                {
                    Vector3 a = At(points[i]), b = At(points[(i + 1) % n]);
                    _lines.AddRange([a.X, a.Y, a.Z, b.X, b.Y, b.Z]);
                }
                return;
            }
            var part = Part(entity, layer, context);
            var first = Points(part, [.. points, .. points.Select(p => p + up)]);
            if (caps)
            {
                int[] bottom = [.. Enumerable.Range(0, n)];
                Corners(part, first, 2 * n, bottom);
                if (up.Length > 0)
                    Corners(part, first, 2 * n, [.. bottom.Select(i => i + n)]);
            }
            if (up.Length > 0)
                for (var i = 0; i < (closed ? n : n - 1); i++)
                    Corners(part, first, 2 * n, [i, (i + 1) % n, (i + 1) % n + n, i + n]);
        }

        private void Faces(MeshPart part, Vec3[] points, int[] face) => Corners(part, Points(part, points), points.Length, face);

        private int Points(MeshPart part, Vec3[] points)
        {
            var first = part.VertexCount;
            foreach (var point in points)
                part.AddVertex(At(point));
            return first;
        }

        private void Corners(MeshPart part, int first, int count, int[] face)
        {
            if (face.Length < 3 || face.Any(i => i < 0 || i >= count))
                return;
            var before = part.TriangleCount;
            Triangulator.AddPolygon(part, [.. face.Select(i => first + i)]);
            _triangles += part.TriangleCount - before;
        }

        private MeshPart Part(Entity entity, Layer layer, DrawContext context)
        {
            var color = ResolveColor(entity, layer, context);
            // "White" is ink on paper, not the colour of a wall.
            if (Math.Max(color.Red, Math.Max(color.Green, color.Blue)) < 24)
                color = new SKColor(0xD9, 0xD7, 0xD1);
            var key = (uint)color;
            if (_parts.TryGetValue(key, out var part))
                return part;
            _parts[key] = part = new MeshPart { Material = _model.Materials.Count };
            _model.Materials.Add(new Material3D { BaseColor = MeshMath.SrgbToLinear(new Vector4(color.Red / 255f, color.Green / 255f, color.Blue / 255f, 1)), DoubleSided = true });
            _model.Parts.Add(part);
            return part;
        }
    }
}
