// Reads every 3D format of the preview into one model: the ones the converter knows, and SketchUp, Collada and IFC,
// which are only looked at.

using System.Numerics;
using Dilim.Engines.Models3D;
using OpenSkp;

namespace Dilim.Engines.Preview;

internal static class PreviewModels
{
    public static PreviewModel Read(string path, CancellationToken ct)
    {
        var format = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        var model = format switch
        {
            "skp" => ReadSketchUp(path, ct),
            "dae" => ColladaReader.Read(path, ct),
            "ifc" => IfcReader.Read(path, ct),
            _ => new PreviewModel { Model = ModelConverter.Read(path, format, null, ct), Unitless = format is "stl" or "obj" or "ply" },
        };
        if (model.Model.TriangleCount == 0 && model.Lines.Count == 0)
            throw new InvalidDataException("The file contains nothing that can be shown in 3D.");
        return model;
    }

    /// <summary>SketchUp through OpenSKP: every placed component as triangles, loose edges as lines.</summary>
    private static PreviewModel ReadSketchUp(string path, CancellationToken ct)
    {
        var scene = SkpFile.BuildScene(path);
        ct.ThrowIfCancellationRequested();
        var model = new Model3D();
        var textures = scene.Textures.Select(t => new Texture3D(t.Data, Texture3D.Sniff(t.Data, Path.GetExtension(t.Filename)), Path.GetFileNameWithoutExtension(t.Filename))).ToList();
        foreach (var entry in scene.GltfMaterials)
            model.Materials.Add(SketchUpMaterial(entry, textures));

        // A model placed by its map coordinates is millions of millimetres away from zero: everything moves by the
        // place of its first vertex, while the numbers still have all their digits.
        (double X, double Y, double Z)? zero = null;
        var lines = new List<float>();
        Vector3 Place(double x, double y, double z)
        {
            zero ??= (x, y, z);
            return new Vector3((float)((x - zero.Value.X) * 1000), (float)((y - zero.Value.Y) * 1000), (float)((z - zero.Value.Z) * 1000));
        }
        foreach (var primitive in scene.SurfacePrimitives)
        {
            ct.ThrowIfCancellationRequested();
            var part = new MeshPart { Name = primitive.GeomName, Material = primitive.MaterialIndex, Normals = [], TexCoords = [] };
            var (ox, oy, oz) = primitive.Origin;
            var count = primitive.Positions.Length / 3;
            for (var i = 0; i < count; i++)
            {
                var normal = primitive.Normals.Length >= (i + 1) * 3 ? new Vector3(primitive.Normals[i * 3], primitive.Normals[i * 3 + 1], primitive.Normals[i * 3 + 2]) : Vector3.Zero;
                // glTF's v runs down, the model's up.
                var uv = primitive.Uvs.Length >= (i + 1) * 2 ? new Vector2(primitive.Uvs[i * 2], 1 - primitive.Uvs[i * 2 + 1]) : Vector2.Zero;
                part.AddVertex(Place(primitive.Positions[i * 3] + ox, primitive.Positions[i * 3 + 1] + oy, primitive.Positions[i * 3 + 2] + oz), normal, uv);
            }
            for (var i = 0; i + 2 < primitive.Indices.Length; i += 3)
                if (primitive.Indices[i] < count && primitive.Indices[i + 1] < count && primitive.Indices[i + 2] < count)
                    part.AddTriangle((int)primitive.Indices[i], (int)primitive.Indices[i + 1], (int)primitive.Indices[i + 2]);
            if (part.TriangleCount > 0)
                model.Parts.Add(part);
        }
        foreach (var curve in scene.CurveSets)
        {
            for (var i = 0; i + 1 < curve.PointsM.Count + (curve.Closed ? 1 : 0); i++)
            {
                var a = curve.PointsM[i];
                var b = curve.PointsM[(i + 1) % curve.PointsM.Count];
                foreach (var p in new[] { Place(a.X, a.Y, a.Z), Place(b.X, b.Y, b.Z) })
                    lines.AddRange([p.X, p.Y, p.Z]);
            }
        }
        var result = new PreviewModel { Model = model, Kind = "SketchUp", Skipped = scene.UnreadRootEntities };
        result.Lines.AddRange(lines);
        return result;
    }

    /// <summary>The glTF material as OpenSKP builds it: nested dictionaries, the colour in sRGB.</summary>
    private static Material3D SketchUpMaterial(object entry, List<Texture3D> textures)
    {
        var material = new Material3D { DoubleSided = true };
        if (entry is not IDictionary<string, object> values || !values.TryGetValue("pbrMetallicRoughness", out var pbr) || pbr is not IDictionary<string, object> look)
            return material;
        if (look.TryGetValue("baseColorFactor", out var factor) && factor is System.Collections.IEnumerable numbers)
        {
            var color = numbers.Cast<object>().Select(Convert.ToSingle).ToArray();
            if (color.Length >= 3)
                material.BaseColor = MeshMath.SrgbToLinear(new Vector4(color[0], color[1], color[2], color.Length > 3 ? color[3] : 1));
        }
        if (look.TryGetValue("baseColorTexture", out var texture) && texture is IDictionary<string, object> reference
            && reference.TryGetValue("index", out var index) && Convert.ToInt32(index) is var i && i >= 0 && i < textures.Count)
            material.BaseColorTexture = textures[i];
        return material;
    }
}
