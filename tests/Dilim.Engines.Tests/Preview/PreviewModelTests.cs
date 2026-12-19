// The 3D readers of the preview, on solids whose volume is known.

using System.Numerics;
using System.Text;
using Dilim.Engines.Models3D;
using Dilim.Engines.Preview;

namespace Dilim.Engines.Tests.Preview;

public class PreviewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static double Volume(Model3D model)
    {
        double volume = 0;
        foreach (var part in model.Parts)
            for (var i = 0; i + 2 < part.Indices.Count; i += 3)
            {
                Vector3 a = part.Position(part.Indices[i]), b = part.Position(part.Indices[i + 1]), c = part.Position(part.Indices[i + 2]);
                volume += (double)a.X * ((double)b.Y * c.Z - (double)b.Z * c.Y) + (double)a.Y * ((double)b.Z * c.X - (double)b.X * c.Z) + (double)a.Z * ((double)b.X * c.Y - (double)b.Y * c.X);
            }
        return Math.Abs(volume / 6);
    }

    /// <summary>How much of its bounding box a model fills: the same in every unit.</summary>
    private static double Fill(Model3D model)
    {
        var (min, max) = model.Bounds();
        var size = max - min;
        return Volume(model) / ((double)size.X * size.Y * size.Z);
    }

    private static float[] Sides(Model3D model)
    {
        var (min, max) = model.Bounds();
        var size = max - min;
        float[] sides = [size.X, size.Y, size.Z];
        Array.Sort(sides);
        return sides;
    }

    // ───────── IFC ─────────

    /// <summary>A file in metres with one wall whose shape is #100.</summary>
    private static PreviewModel Ifc(string lines, string type = "SweptSolid") => IfcReader.Read(Encoding.ASCII.GetBytes($"""
        ISO-10303-21;
        HEADER;
        FILE_SCHEMA(('IFC4'));
        ENDSEC;
        DATA;
        #1=IFCCARTESIANPOINT((0.,0.,0.));
        #2=IFCDIRECTION((0.,0.,1.));
        #3=IFCDIRECTION((1.,0.,0.));
        #4=IFCAXIS2PLACEMENT3D(#1,#2,#3);
        #5=IFCLOCALPLACEMENT($,#4);
        #6=IFCSIUNIT(*,.LENGTHUNIT.,$,.METRE.);
        #7=IFCUNITASSIGNMENT((#6));
        #8=IFCGEOMETRICREPRESENTATIONCONTEXT($,'Model',3,1.E-5,#4,$);
        #9=IFCPROJECT('0',$,'P',$,$,$,$,(#8),#7);
        #10=IFCSHAPEREPRESENTATION(#8,'Body','{type}',(#100));
        #11=IFCPRODUCTDEFINITIONSHAPE($,$,(#10));
        #12=IFCWALL('1',$,'Wall',$,$,#5,#11,$,$);
        #13=IFCCARTESIANPOINT((0.,0.));
        #14=IFCAXIS2PLACEMENT2D(#13,$);
        {lines}
        ENDSEC;
        END-ISO-10303-21;
        """), Ct);

    private const string Wall = "#20=IFCRECTANGLEPROFILEDEF(.AREA.,$,#14,4.,0.2);\n#21=IFCEXTRUDEDAREASOLID(#20,#4,#2,3.);\n";

    [Fact]
    public void An_extruded_wall_has_its_size()
    {
        var model = Ifc(Wall.Replace("#21", "#100")).Model;
        Assert.Equal(1, Fill(model), 3);
        var sides = Sides(model);
        Assert.Equal(20, sides[2] / sides[0], 2);
        Assert.Equal(15, sides[1] / sides[0], 2);
    }

    [Fact]
    public void An_opening_is_cut_out_of_the_wall()
    {
        var model = Ifc(Wall.Replace("#21", "#100") + """
            #30=IFCRECTANGLEPROFILEDEF(.AREA.,$,#14,1.,1.);
            #31=IFCEXTRUDEDAREASOLID(#30,#4,#2,2.);
            #32=IFCSHAPEREPRESENTATION(#8,'Body','SweptSolid',(#31));
            #33=IFCPRODUCTDEFINITIONSHAPE($,$,(#32));
            #34=IFCOPENINGELEMENT('2',$,$,$,$,#5,#33,$,$);
            #35=IFCRELVOIDSELEMENT('3',$,$,$,#12,#34);
            """).Model;
        Assert.Equal((4 * 3 - 1 * 2) / 12.0, Fill(model), 3);
    }

    [Fact]
    public void Both_sides_of_a_clipping_plane_make_the_whole_wall()
    {
        double Height(string agreement) => Sides(Ifc(Wall + $"""
            #40=IFCCARTESIANPOINT((0.,0.,2.));
            #41=IFCAXIS2PLACEMENT3D(#40,#2,#3);
            #42=IFCPLANE(#41);
            #43=IFCHALFSPACESOLID(#42,{agreement});
            #100=IFCBOOLEANCLIPPINGRESULT(.DIFFERENCE.,#21,#43);
            """, "Clipping").Model) is var s ? s[1] / s[0] * 0.2 : 0;
        // agreement .F.: the half space is on the normal's side, so the part above 2 m goes.
        Assert.Equal(2, Height(".F."), 2);
        Assert.Equal(1, Height(".T."), 2);
    }

    [Fact]
    public void A_revolved_square_is_a_ring()
    {
        var model = Ifc("""
            #50=IFCCARTESIANPOINT((2.,0.));
            #51=IFCAXIS2PLACEMENT2D(#50,$);
            #52=IFCRECTANGLEPROFILEDEF(.AREA.,$,#51,1.,1.);
            #53=IFCDIRECTION((0.,1.,0.));
            #54=IFCAXIS1PLACEMENT(#1,#53);
            #100=IFCREVOLVEDAREASOLID(#52,#4,#54,360.);
            """).Model;
        // Guldin: the area times the way of its middle, in a box of 5 × 5 × 1 (a little less for the flat pieces).
        Assert.InRange(Fill(model), 0.97 * 2 * Math.PI * 2 / 25, 1.001 * 2 * Math.PI * 2 / 25);
    }

    [Fact]
    public void A_pipe_follows_its_line()
    {
        var model = Ifc("""
            #60=IFCCARTESIANPOINT((0.,0.,2.));
            #61=IFCPOLYLINE((#1,#60));
            #100=IFCSWEPTDISKSOLID(#61,0.1,$,$,$);
            """, "AdvancedSweptSolid").Model;
        Assert.InRange(Fill(model), 0.93 * Math.PI / 4, 1.001 * Math.PI / 4);
        Assert.InRange(Sides(model)[2] / Sides(model)[0], 9.9, 10.3);
    }

    [Fact]
    public void A_damaged_IFC_file_says_so_and_never_hangs()
    {
        Assert.ThrowsAny<InvalidDataException>(() => IfcReader.Read("not a STEP file"u8.ToArray(), Ct));
        // Points that are missing or point at themselves.
        var model = Ifc("#20=IFCRECTANGLEPROFILEDEF(.AREA.,$,#99,4.,0.2);\n#100=IFCEXTRUDEDAREASOLID(#100,#4,#2,3.);\n#99=IFCAXIS2PLACEMENT2D(#99,$);");
        Assert.True(model.Skipped > 0 || model.Model.TriangleCount == 0);
    }

    // ───────── Solids and polygons ─────────

    private static Shape Box(double x, double y, double z, double w, double d, double h)
    {
        P3[] p = [.. from k in new[] { 0, 1 } from c in new[] { (0, 0), (1, 0), (1, 1), (0, 1) } select new P3(x + c.Item1 * w, y + c.Item2 * d, z + k * h)];
        var shape = new Shape();
        shape.Points.AddRange(p);
        foreach (var face in new int[][] { [3, 2, 1, 0], [4, 5, 6, 7], [0, 1, 5, 4], [1, 2, 6, 5], [2, 3, 7, 6], [3, 0, 4, 7] })
            shape.Add(face);
        return shape;
    }

    [Fact]
    public void Solids_are_subtracted_and_intersected()
    {
        var box = Box(0, 0, 0, 4, 4, 4);
        Assert.Equal(64, box.Volume(), 6);
        Assert.Equal(64 - 8, SolidMath.Subtract(box, [Box(2, 2, 2, 5, 5, 5)]).Volume(), 6);
        Assert.Equal(64 - 4, SolidMath.Subtract(box, [Box(1, 1, -1, 1, 1, 6)]).Volume(), 6); // right through
        Assert.Equal(64 - 2, SolidMath.Subtract(box, [Box(0, 0, 0, 1, 1, 1), Box(3, 3, 3, 1, 1, 1)]).Volume(), 6); // flush with the faces
        Assert.Equal(8, SolidMath.Intersect(box, Box(2, 2, 2, 5, 5, 5)).Volume(), 6);
        Assert.Equal(64, SolidMath.Subtract(box, [Box(10, 10, 10, 1, 1, 1)]).Volume(), 6);
    }

    [Fact]
    public void A_polygon_with_a_hole_keeps_its_area()
    {
        P2[] outer = [new(0, 0), new(10, 0), new(10, 10), new(5, 4), new(0, 10)], hole = [new(1, 1), new(1, 2), new(2, 2), new(2, 1)];
        P2[] all = [.. outer, .. hole];
        var triangles = PolygonMesher.Triangulate([outer, hole]);
        double area = 0;
        for (var i = 0; i < triangles.Count; i += 3)
            area += Math.Abs(P2.Cross(all[triangles[i]], all[triangles[i + 1]], all[triangles[i + 2]])) / 2;
        Assert.Equal(100 - 30 - 1, area, 9);
    }

    // ───────── Collada ─────────

    [Fact]
    public void A_Collada_file_keeps_its_unit_colour_and_placement()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dilim-{Guid.NewGuid():N}.dae");
        File.WriteAllText(path, """
            <?xml version="1.0"?>
            <COLLADA xmlns="http://www.collada.org/2005/11/COLLADASchema" version="1.4.1">
              <asset><unit meter="0.0254" name="inch"/><up_axis>Z_UP</up_axis></asset>
              <library_effects><effect id="e"><profile_COMMON><technique sid="t"><lambert><diffuse><color>1 0 0 1</color></diffuse></lambert></technique></profile_COMMON></effect></library_effects>
              <library_materials><material id="m"><instance_effect url="#e"/></material></library_materials>
              <library_geometries><geometry id="g"><mesh>
                <source id="p"><float_array id="pa" count="12">0 0 0 1 0 0 1 1 0 0 1 0</float_array><technique_common><accessor source="#pa" count="4" stride="3"><param name="X" type="float"/><param name="Y" type="float"/><param name="Z" type="float"/></accessor></technique_common></source>
                <vertices id="v"><input semantic="POSITION" source="#p"/></vertices>
                <polylist material="s" count="1"><input semantic="VERTEX" source="#v" offset="0"/><vcount>4</vcount><p>0 1 2 3</p></polylist>
              </mesh></geometry></library_geometries>
              <library_visual_scenes><visual_scene id="s1"><node><scale>2 2 2</scale><instance_geometry url="#g"><bind_material><technique_common><instance_material symbol="s" target="#m"/></technique_common></bind_material></instance_geometry></node></visual_scene></library_visual_scenes>
              <scene><instance_visual_scene url="#s1"/></scene>
            </COLLADA>
            """);
        try
        {
            var model = PreviewModels.Read(path, Ct).Model;
            Assert.Equal(2, model.TriangleCount);
            Assert.Equal(1, Sides(model)[2] / Sides(model)[1], 3);
            var color = model.MaterialOf(model.Parts[0])!.BaseColor;
            Assert.True(color.X > 0.9 && color.Y < 0.1 && color.Z < 0.1, color.ToString());
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ───────── For the graphics card ─────────

    [Fact]
    public void The_edges_of_a_box_are_found_and_its_flat_sides_have_none()
    {
        var box = Box(0, 0, 0, 1, 2, 3);
        var part = new MeshPart();
        foreach (var p in box.Points)
            part.AddVertex(new Vector3((float)p.X, (float)p.Y, (float)p.Z));
        for (var f = 0; f < 6; f++)
        {
            var c = box.Corners.GetRange(f * 4, 4);
            part.AddTriangle(c[0], c[1], c[2]);
            part.AddTriangle(c[0], c[2], c[3]);
        }
        var model = new Model3D();
        model.Parts.Add(part);
        var gpu = GpuModel.Build(new PreviewModel { Model = model }, Ct);
        Assert.Equal(12, gpu.TriangleCount);
        Assert.Equal(12 * 6, gpu.Edges.Length); // not the six diagonals
        Assert.Equal(new Vector3(0.5f, 1, 1.5f), gpu.Center);
        Assert.All(gpu.Indices, i => Assert.InRange(i, 0u, (uint)gpu.Vertices.Length - 1));
    }
}
