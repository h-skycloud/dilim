// Collada (.dae) for the preview: the meshes as the scene places them, with colours and textures. Animations, bones,
// lights and cameras are left out; a skinned mesh stands in its resting pose.

using System.Globalization;
using System.Numerics;
using System.Xml;
using System.Xml.Linq;
using Dilim.Engines.Models3D;

namespace Dilim.Engines.Preview;

internal static class ColladaReader
{
    private const int MaxDepth = 64;

    public static PreviewModel Read(string path, CancellationToken ct)
    {
        XDocument document;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
            document = XDocument.Load(reader);
        var root = document.Root is { Name.LocalName: "COLLADA" } collada ? collada : throw new InvalidDataException("This is not a Collada file.");
        return new Reader(root, path, ct).Read();
    }

    private sealed class Reader
    {
        private readonly XElement _root;
        private readonly string _folder;
        private readonly CancellationToken _ct;
        private readonly Dictionary<string, XElement> _byId = [];
        private readonly Model3D _model = new();
        private readonly List<float> _lines = [];
        private readonly Dictionary<string, int> _materials = [];
        private readonly Dictionary<string, Texture3D?> _pictures = [];

        public Reader(XElement root, string path, CancellationToken ct)
        {
            _root = root;
            _folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
            _ct = ct;
            foreach (var element in root.Descendants())
                if (element.Attribute("id")?.Value is { Length: > 0 } id)
                    _byId.TryAdd(id, element);
        }

        public PreviewModel Read()
        {
            var asset = Child(_root, "asset");
            var meter = 1.0;
            if (Child(asset, "unit")?.Attribute("meter")?.Value is { } text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0)
                meter = value;
            var up = Child(asset, "up_axis")?.Value.Trim() ?? "Y_UP";
            var place = up switch
            {
                "Z_UP" => MeshMath.ZUpToYUp,
                "X_UP" => new Matrix4x4(0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1),
                _ => Matrix4x4.Identity,
            } * Matrix4x4.CreateScale((float)(meter * 1000));

            var scene = Url(Child(Child(_root, "scene"), "instance_visual_scene")) ?? _root.Descendants().FirstOrDefault(e => e.Name.LocalName == "visual_scene");
            if (scene is not null)
                foreach (var node in Children(scene, "node"))
                    Walk(node, place, 0);
            else
                foreach (var geometry in _root.Descendants().Where(e => e.Name.LocalName == "geometry"))
                    AddGeometry(geometry, null, place);
            _model.Parts.RemoveAll(p => p.TriangleCount == 0);
            foreach (var part in _model.Parts)
                part.Validate();
            var result = new PreviewModel { Model = _model, Kind = "Collada" };
            result.Lines.AddRange(_lines);
            return result;
        }

        private static XElement? Child(XElement? parent, string name) => parent?.Elements().FirstOrDefault(e => e.Name.LocalName == name);
        private static IEnumerable<XElement> Children(XElement parent, string name) => parent.Elements().Where(e => e.Name.LocalName == name);

        private XElement? Find(string? reference) => reference is not null && _byId.TryGetValue(reference.TrimStart('#'), out var found) ? found : null;
        private XElement? Url(XElement? instance) => Find(instance?.Attribute("url")?.Value);

        private void Walk(XElement node, Matrix4x4 parent, int depth)
        {
            _ct.ThrowIfCancellationRequested();
            if (depth > MaxDepth)
                return;
            // Each step applies to what comes after it: the last one first, as these matrices multiply from the left.
            var local = Matrix4x4.Identity;
            foreach (var step in node.Elements())
            {
                var v = step.Name.LocalName is "matrix" or "translate" or "rotate" or "scale" ? Floats(step.Value) : [];
                var matrix = step.Name.LocalName switch
                {
                    // Written in rows for column vectors: turned over for row vectors.
                    "matrix" when v.Length >= 16 => new Matrix4x4(v[0], v[4], v[8], v[12], v[1], v[5], v[9], v[13], v[2], v[6], v[10], v[14], v[3], v[7], v[11], v[15]),
                    "translate" when v.Length >= 3 => Matrix4x4.CreateTranslation(v[0], v[1], v[2]),
                    "scale" when v.Length >= 3 => Matrix4x4.CreateScale(v[0], v[1], v[2]),
                    "rotate" when v.Length >= 4 && new Vector3(v[0], v[1], v[2]).LengthSquared() > 0 =>
                        Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(new Vector3(v[0], v[1], v[2])), v[3] * MathF.PI / 180),
                    _ => Matrix4x4.Identity,
                };
                local = matrix * local;
            }
            var world = local * parent;
            foreach (var child in node.Elements())
            {
                switch (child.Name.LocalName)
                {
                    case "node":
                        Walk(child, world, depth + 1);
                        break;
                    case "instance_node" when Url(child) is { } shared:
                        Walk(shared, world, depth + 1);
                        break;
                    case "instance_geometry" when Url(child) is { } geometry:
                        AddGeometry(geometry, child, world);
                        break;
                    case "instance_controller" when Url(child) is { } controller && Child(controller, "skin") is { } skin && Find(skin.Attribute("source")?.Value) is { } body:
                        var shape = Floats(Child(skin, "bind_shape_matrix")?.Value ?? "");
                        var bind = shape.Length >= 16
                            ? new Matrix4x4(shape[0], shape[4], shape[8], shape[12], shape[1], shape[5], shape[9], shape[13], shape[2], shape[6], shape[10], shape[14], shape[3], shape[7], shape[11], shape[15])
                            : Matrix4x4.Identity;
                        AddGeometry(body, child, bind * world);
                        break;
                }
            }
        }

        // ───────── Meshes ─────────

        private sealed record Input(string Semantic, int Offset, float[] Values, int Stride);

        private void AddGeometry(XElement geometry, XElement? instance, Matrix4x4 world)
        {
            if (Child(geometry, "mesh") is not { } mesh)
                return;
            var bound = new Dictionary<string, string>();
            foreach (var material in instance?.Descendants().Where(e => e.Name.LocalName == "instance_material") ?? [])
                if (material.Attribute("symbol")?.Value is { } symbol && material.Attribute("target")?.Value is { } target)
                    bound[symbol] = target;
            foreach (var group in mesh.Elements())
            {
                var kind = group.Name.LocalName;
                if (kind is not ("triangles" or "polylist" or "polygons" or "trifans" or "tristrips" or "lines" or "linestrips"))
                    continue;
                _ct.ThrowIfCancellationRequested();
                var inputs = Inputs(mesh, group);
                var position = inputs.FirstOrDefault(i => i.Semantic == "POSITION");
                if (position is null)
                    continue;
                var stride = inputs.Max(i => i.Offset) + 1;
                if (kind is "lines" or "linestrips")
                {
                    AddLines(group, kind, position, stride, world);
                    continue;
                }
                var normal = inputs.FirstOrDefault(i => i.Semantic == "NORMAL");
                var uv = inputs.FirstOrDefault(i => i.Semantic == "TEXCOORD");
                var color = inputs.FirstOrDefault(i => i.Semantic == "COLOR");
                var symbol = group.Attribute("material")?.Value;
                var part = new MeshPart
                {
                    Name = geometry.Attribute("name")?.Value ?? "",
                    Material = symbol is null ? -1 : MaterialOf(bound.GetValueOrDefault(symbol) ?? symbol),
                    Normals = normal is null ? null : [],
                    TexCoords = uv is null ? null : [],
                    Colors = color is null ? null : [],
                };
                var corners = new List<int>();
                var known = new Dictionary<(int, int, int, int), int>();
                int Corner(int[] p, int at)
                {
                    int Index(Input? input) => input is null ? -1 : p[at + input.Offset];
                    var key = (Index(position), Index(normal), Index(uv), Index(color));
                    if (known.TryGetValue(key, out var index))
                        return index;
                    Vector3? n = normal is null ? null : Three(normal, key.Item2);
                    Vector2? t = uv is null ? null : new Vector2(At(uv, key.Item3, 0), At(uv, key.Item3, 1));
                    Vector4? c = color is null ? null : new Vector4(At(color, key.Item4, 0), At(color, key.Item4, 1), At(color, key.Item4, 2), color.Stride > 3 ? At(color, key.Item4, 3) : 1);
                    return known[key] = part.AddVertex(Three(position, key.Item1), n, t, c);
                }
                void Face(int[] p, int from, int count)
                {
                    corners.Clear();
                    for (var i = 0; i < count && from + (i + 1) * stride <= p.Length; i++)
                        corners.Add(Corner(p, from + i * stride));
                    Triangulator.AddPolygon(part, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(corners));
                }
                switch (kind)
                {
                    case "triangles":
                        foreach (var p in Children(group, "p").Select(e => Ints(e.Value)))
                            for (var i = 0; i + 3 * stride <= p.Length; i += 3 * stride)
                                Face(p, i, 3);
                        break;
                    case "polylist":
                        var counts = Ints(Child(group, "vcount")?.Value ?? "");
                        var all = Ints(Child(group, "p")?.Value ?? "");
                        var at = 0;
                        foreach (var count in counts)
                        {
                            if (count < 0 || at + (long)count * stride > all.Length)
                                break;
                            Face(all, at, count);
                            at += count * stride;
                        }
                        break;
                    case "polygons":
                        foreach (var p in Children(group, "p").Select(e => Ints(e.Value)))
                            Face(p, 0, p.Length / stride);
                        foreach (var ph in Children(group, "ph"))
                            FaceWithHoles(ph);
                        break;
                    default: // strips and fans
                        foreach (var p in Children(group, "p").Select(e => Ints(e.Value)))
                        {
                            for (var i = 2; i < p.Length / stride; i++)
                            {
                                var (a, b) = kind == "trifans" ? (0, i - 1) : (i & 1) == 0 ? (i - 2, i - 1) : (i - 1, i - 2);
                                part.AddTriangle(Corner(p, a * stride), Corner(p, b * stride), Corner(p, i * stride));
                            }
                        }
                        break;
                }
                void FaceWithHoles(XElement ph)
                {
                    var loops = ph.Elements().Where(e => e.Name.LocalName is "p" or "h").Select(e => Ints(e.Value)).ToList();
                    var indices = loops.Select(l => Enumerable.Range(0, l.Length / stride).Select(i => Corner(l, i * stride)).ToArray()).ToList();
                    if (indices.Count == 0 || indices[0].Length < 3)
                        return;
                    var flat = indices.SelectMany(i => i).ToArray();
                    var places = indices.Select(l => (IReadOnlyList<P3>)l.Select(i => part.Position(i)).Select(v => new P3(v.X, v.Y, v.Z)).ToArray()).ToList();
                    var triangles = PolygonMesher.Triangulate(places);
                    for (var i = 0; i + 2 < triangles.Count; i += 3)
                        part.AddTriangle(flat[triangles[i]], flat[triangles[i + 1]], flat[triangles[i + 2]]);
                }
                if (part.TriangleCount == 0)
                    continue;
                part.Transform(world);
                _model.Parts.Add(part);
            }
        }

        private void AddLines(XElement group, string kind, Input position, int stride, Matrix4x4 world)
        {
            foreach (var p in Children(group, "p").Select(e => Ints(e.Value)))
            {
                var count = p.Length / stride;
                for (var i = 1; i < count; i += kind == "lines" ? 2 : 1)
                {
                    foreach (var end in new[] { i - 1, i })
                    {
                        var v = Vector3.Transform(Three(position, p[end * stride + position.Offset]), world);
                        _lines.AddRange([v.X, v.Y, v.Z]);
                    }
                }
            }
        }

        private List<Input> Inputs(XElement mesh, XElement group)
        {
            var inputs = new List<Input>();
            foreach (var input in Children(group, "input"))
            {
                var semantic = input.Attribute("semantic")?.Value ?? "";
                _ = int.TryParse(input.Attribute("offset")?.Value, out var offset);
                var source = Find(input.Attribute("source")?.Value);
                if (offset < 0 || source is null)
                    continue;
                if (semantic == "VERTEX")
                {
                    foreach (var inner in Children(source, "input"))
                        if (Source(Find(inner.Attribute("source")?.Value)) is { } values)
                            inputs.Add(new Input(inner.Attribute("semantic")?.Value ?? "", offset, values.Values, values.Stride));
                }
                else if (Source(source) is { } values)
                    inputs.Add(new Input(semantic, offset, values.Values, values.Stride));
            }
            return inputs;
        }

        private readonly Dictionary<XElement, (float[] Values, int Stride)?> _sources = [];

        private (float[] Values, int Stride)? Source(XElement? source)
        {
            if (source is null)
                return null;
            if (_sources.TryGetValue(source, out var known))
                return known;
            (float[], int)? result = null;
            var accessor = Child(Child(source, "technique_common"), "accessor");
            if ((Find(accessor?.Attribute("source")?.Value) ?? Child(source, "float_array")) is { } array)
                result = (Floats(array.Value), int.TryParse(accessor?.Attribute("stride")?.Value, out var stride) && stride > 0 ? stride : 3);
            return _sources[source] = result;
        }

        private static float At(Input input, int index, int part)
        {
            var at = (long)index * input.Stride + part;
            return index >= 0 && part < input.Stride && at < input.Values.Length ? input.Values[at] : 0;
        }

        private static Vector3 Three(Input input, int index) => new(At(input, index, 0), At(input, index, 1), At(input, index, 2));

        // ───────── Materials ─────────

        private int MaterialOf(string reference)
        {
            if (_materials.TryGetValue(reference, out var index))
                return index;
            if (Find(reference) is not { Name.LocalName: "material" } element)
                return _materials[reference] = -1;
            var material = new Material3D { Name = element.Attribute("name")?.Value ?? "", DoubleSided = true };
            var effect = Url(Child(element, "instance_effect"));
            var profile = Child(effect, "profile_COMMON");
            var look = Child(profile, "technique")?.Elements().FirstOrDefault(e => e.Name.LocalName is "phong" or "lambert" or "blinn" or "constant");
            var diffuse = Child(look, "diffuse") ?? Child(look, "emission");
            if (diffuse is not null && Child(diffuse, "color") is { } color && Floats(color.Value) is { Length: >= 3 } c)
                material.BaseColor = MeshMath.SrgbToLinear(new Vector4(c[0], c[1], c[2], 1));
            if (diffuse is not null && Child(diffuse, "texture")?.Attribute("texture")?.Value is { } sampler)
                material.BaseColorTexture = PictureOf(profile!, sampler);
            if (Child(look, "transparency") is { } transparency && Floats(Child(transparency, "float")?.Value ?? "") is { Length: > 0 } t)
            {
                // Writers disagree about the meaning; "0" for a material that is plainly there means opaque.
                var opaque = Child(look, "transparent")?.Attribute("opaque")?.Value ?? "A_ONE";
                var shown = opaque == "RGB_ZERO" ? 1 - t[0] : t[0];
                if (shown is > 0.02f and < 1)
                    material.BaseColor = material.BaseColor with { W = shown };
            }
            _model.Materials.Add(material);
            return _materials[reference] = _model.Materials.Count - 1;
        }

        /// <summary>texture → sampler2D → surface → image, or the image itself.</summary>
        private Texture3D? PictureOf(XElement profile, string sampler)
        {
            XElement? Parameter(string sid) => Children(profile, "newparam").FirstOrDefault(p => p.Attribute("sid")?.Value == sid);
            var image = Find(sampler) is { Name.LocalName: "image" } direct ? direct : null;
            if (image is null && Child(Parameter(sampler), "sampler2D") is { } sampler2D)
            {
                image = Url(Child(sampler2D, "instance_image"));
                if (image is null && Child(sampler2D, "source")?.Value.Trim() is { } surface)
                    image = Find(Child(Child(Parameter(surface), "surface"), "init_from")?.Value.Trim());
            }
            var from = Child(image, "init_from");
            var reference = (Child(from, "ref")?.Value ?? from?.Value)?.Trim();
            if (string.IsNullOrEmpty(reference))
                return null;
            if (_pictures.TryGetValue(reference, out var known))
                return known;
            return _pictures[reference] = Load(reference);
        }

        /// <summary>A picture next to the model. Never from elsewhere on the disk or the network: a model file shouldn't reach out.</summary>
        private Texture3D? Load(string reference)
        {
            try
            {
                var name = Uri.UnescapeDataString(reference.Replace("file:///", "", StringComparison.OrdinalIgnoreCase)).Replace('/', Path.DirectorySeparatorChar);
                foreach (var candidate in new[] { Path.Combine(_folder, name), Path.Combine(_folder, Path.GetFileName(name)) })
                {
                    var full = Path.GetFullPath(candidate);
                    if (!full.StartsWith(_folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                        continue;
                    var data = File.ReadAllBytes(full);
                    return new Texture3D(data, Texture3D.Sniff(data, Path.GetExtension(full)), Path.GetFileNameWithoutExtension(full));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
            return null;
        }

        // ───────── Numbers ─────────

        private static float[] Floats(string text)
        {
            var values = new List<float>();
            foreach (var range in text.AsSpan().SplitAny(" \t\r\n"))
            {
                var word = text.AsSpan()[range];
                if (word.Length > 0)
                    values.Add(float.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0);
            }
            return [.. values];
        }

        private static int[] Ints(string text)
        {
            var values = new List<int>();
            foreach (var range in text.AsSpan().SplitAny(" \t\r\n"))
            {
                var word = text.AsSpan()[range];
                if (word.Length > 0)
                    values.Add(int.TryParse(word, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0);
            }
            return [.. values];
        }
    }
}
