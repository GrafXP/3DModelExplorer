using System.Globalization;
using System.Text;

namespace ModelExplorer.Tests;

/// <summary>STEP files written by hand, so that none has to be borrowed from anyone's CAD system.</summary>
internal static class StepFixtures
{
    /// <summary>
    /// A solid cylinder standing on the origin, or several beside each other, each a
    /// body of its own. The smallest thing with a curved surface, a seam and flat ends.
    /// </summary>
    public static string Cylinders(double radius, double height, int count = 1, double spacing = 50, string unit = "SI_UNIT(.MILLI.,.METRE.)")
    {
        var data = new StringBuilder();
        var next = 0;
        int Add(string entity)
        {
            data.Append(CultureInfo.InvariantCulture, $"#{++next}={entity};\n");
            return next;
        }

        string N(double value) => value.ToString("0.0###", CultureInfo.InvariantCulture);
        int Point(double x, double y, double z) => Add($"CARTESIAN_POINT('',({N(x)},{N(y)},{N(z)}))");
        int Direction(double x, double y, double z) => Add($"DIRECTION('',({N(x)},{N(y)},{N(z)}))");
        int Frame(double x, double z) => Add($"AXIS2_PLACEMENT_3D('',#{Point(x, 0, z)},#{Direction(0, 0, 1)},#{Direction(1, 0, 0)})");

        var solids = new List<int>();
        for (var i = 0; i < count; i++)
        {
            var x = i * spacing;
            var low = Add($"VERTEX_POINT('',#{Point(x + radius, 0, 0)})");
            var high = Add($"VERTEX_POINT('',#{Point(x + radius, 0, height)})");
            var lowCircle = Add($"EDGE_CURVE('',#{low},#{low},#{Add($"CIRCLE('',#{Frame(x, 0)},{N(radius)})")},.T.)");
            var highCircle = Add($"EDGE_CURVE('',#{high},#{high},#{Add($"CIRCLE('',#{Frame(x, height)},{N(radius)})")},.T.)");
            var line = Add($"LINE('',#{Point(x + radius, 0, 0)},#{Add($"VECTOR('',#{Direction(0, 0, 1)},1.0)")})");
            var seam = Add($"EDGE_CURVE('',#{low},#{high},#{line},.T.)");

            int Face(string surface, bool sameSense, params (int Edge, bool Forward)[] edges)
            {
                var oriented = edges.Select(edge => $"#{Add($"ORIENTED_EDGE('',*,*,#{edge.Edge},{(edge.Forward ? ".T." : ".F.")})")}").ToList();
                var bound = Add($"FACE_OUTER_BOUND('',#{Add($"EDGE_LOOP('',({string.Join(',', oriented)}))")},.T.)");
                return Add($"ADVANCED_FACE('',(#{bound}),#{Add(surface)},{(sameSense ? ".T." : ".F.")})");
            }

            var side = Face($"CYLINDRICAL_SURFACE('',#{Frame(x, 0)},{N(radius)})", true, (lowCircle, true), (seam, true), (highCircle, false), (seam, false));
            var bottom = Face($"PLANE('',#{Frame(x, 0)})", false, (lowCircle, false));
            var top = Face($"PLANE('',#{Frame(x, height)})", true, (highCircle, true));
            solids.Add(Add($"MANIFOLD_SOLID_BREP('',#{Add($"CLOSED_SHELL('',(#{side},#{bottom},#{top}))")})"));
        }

        var length = Add($"(LENGTH_UNIT()NAMED_UNIT(*){unit})");
        var angle = Add("(NAMED_UNIT(*)PLANE_ANGLE_UNIT()SI_UNIT($,.RADIAN.))");
        var solidAngle = Add("(NAMED_UNIT(*)SI_UNIT($,.STERADIAN.)SOLID_ANGLE_UNIT())");
        var uncertainty = Add($"UNCERTAINTY_MEASURE_WITH_UNIT(LENGTH_MEASURE(1.0E-5),#{length},'distance_accuracy_value','')");
        var context = Add($"(GEOMETRIC_REPRESENTATION_CONTEXT(3)GLOBAL_UNCERTAINTY_ASSIGNED_CONTEXT((#{uncertainty}))" +
            $"GLOBAL_UNIT_ASSIGNED_CONTEXT((#{length},#{angle},#{solidAngle}))REPRESENTATION_CONTEXT('',''))");
        var shape = Add($"ADVANCED_BREP_SHAPE_REPRESENTATION('',({string.Join(',', solids.Select(solid => $"#{solid}"))},#{Frame(0, 0)}),#{context})");
        var application = Add("APPLICATION_CONTEXT('automotive design')");
        var product = Add($"PRODUCT('cylinder','cylinder','',(#{Add($"PRODUCT_CONTEXT('',#{application},'mechanical')")}))");
        var definition = Add($"PRODUCT_DEFINITION('','',#{Add($"PRODUCT_DEFINITION_FORMATION('','',#{product})")},#{Add($"PRODUCT_DEFINITION_CONTEXT('part definition',#{application},'design')")})");
        Add($"SHAPE_DEFINITION_REPRESENTATION(#{Add($"PRODUCT_DEFINITION_SHAPE('','',#{definition})")},#{shape})");

        return "ISO-10303-21;\nHEADER;\nFILE_DESCRIPTION((''),'2;1');\nFILE_NAME('','',(''),(''),'','','');\n" +
            $"FILE_SCHEMA(('AUTOMOTIVE_DESIGN {{ 1 0 10303 214 1 1 1 1 }}'));\nENDSEC;\nDATA;\n{data}ENDSEC;\nEND-ISO-10303-21;\n";
    }

    /// <summary>A mesh file as the converter writes them: one triangle in the XY plane.</summary>
    public static byte[] MeshFile(float size = 10)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("STEPMSH1"u8);
        writer.Write(3);
        writer.Write(3);
        foreach (var value in (float[])[0, 0, 0, size, size, 0])
        {
            writer.Write(value);
        }

        foreach (var value in (float[])[0, 0, 0, size, 0, 0, 0, size, 0])
        {
            writer.Write(value);
        }

        // Straight up, along X, and down: the last lies on the folded half of the octahedron.
        foreach (var value in (short[])[0, 0, 32767, 0, 32767, 32767])
        {
            writer.Write(value);
        }

        foreach (var index in (int[])[0, 1, 2])
        {
            writer.Write(index);
        }

        return stream.ToArray();
    }
}
