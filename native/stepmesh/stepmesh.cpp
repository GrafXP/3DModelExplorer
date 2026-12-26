// stepmesh <input.step> <output.mesh> [--progress] [--careful] [--timings]
//
// Reads a STEP file with OpenCASCADE, tessellates it and writes the triangles for the
// viewer (ModelExplorer.Geometry, StepMeshFile.cs reads them). A program of its own and
// not a DLL, for three reasons: a file OpenCASCADE crashes on takes down this process and
// not the viewer; giving up on a slow file is ending the process, at any moment and without
// OpenCASCADE's cooperation; and all the memory a large assembly took is given back.
//
// --careful leaves the repairs to OpenCASCADE, which makes them one after the other: slower,
// for the files that fail otherwise. --progress prints a line "progress 421" now and then:
// so many thousandths are done. --timings prints where the time went.
//
// Exit code 0: the output is complete. 1: failed, with the reason on standard error (UTF-8).
// If standard input is a pipe, the process ends when its other end closes, so that
// no conversion outlives the viewer.

#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <map>
#include <string>
#include <thread>
#include <unordered_map>
#include <utility>
#include <vector>

#include <BRepBndLib.hxx>
#include <BRepLib_ToolTriangulatedShape.hxx>
#include <BRepMesh_IncrementalMesh.hxx>
#include <BRep_Builder.hxx>
#include <BRep_Tool.hxx>
#include <Bnd_Box.hxx>
#include <DESTEP_Parameters.hxx>
#include <IFSelect_ReturnStatus.hxx>
#include <IMeshTools_Parameters.hxx>
#include <Message.hxx>
#include <Message_Messenger.hxx>
#include <Message_ProgressIndicator.hxx>
#include <Message_ProgressRange.hxx>
#include <Message_ProgressScope.hxx>
#include <Poly_Triangulation.hxx>
#include <STEPConstruct_UnitContext.hxx>
#include <STEPControl_Reader.hxx>
#include <ShapeProcess.hxx>
#include <Standard_Failure.hxx>
#include <StepData_Factors.hxx>
#include <StepData_StepModel.hxx>
#include <StepGeom_GeomRepContextAndGlobUnitAssCtxAndGlobUncertaintyAssCtx.hxx>
#include <StepRepr_GlobalUncertaintyAssignedContext.hxx>
#include <StepRepr_GlobalUnitAssignedContext.hxx>
#include <TopAbs.hxx>
#include <TopExp_Explorer.hxx>
#include <TopLoc_Location.hxx>
#include <TopoDS.hxx>
#include <TopoDS_Compound.hxx>
#include <TopoDS_Face.hxx>
#include <TopoDS_Iterator.hxx>
#include <TopoDS_Shape.hxx>
#include <TopoDS_TShape.hxx>
#include <XSAlgo_ShapeProcessor.hxx>

namespace
{

// How far the triangles may stray from the surface, as a share of the model's diagonal,
// and by how much neighbouring ones may turn. The normals are exact whatever the
// triangles are, so shading stays smooth; these decide how round an outline looks.
constexpr double DEFLECTION_SHARE = 0.0002;
constexpr double DEFLECTION_MINIMUM = 0.001;  // mm
constexpr double ANGLE = 0.35;                // radians, 20 degrees

// What each step takes of the whole, in percent, as it is on average: a file with one
// intricate body spends more on healing and meshing, one with many simple ones more on reading.
// Writing the result is the 2 percent left over.
constexpr double SHARE_PARSE = 25, SHARE_BUILD = 10, SHARE_HEAL = 35, SHARE_MESH = 28;

struct Float3
{
    float x, y, z;
};

#pragma pack(push, 4)
// The start of a mesh file; positions, normals and indices follow without gaps.
struct Header
{
    char magic[8];  // "STEPMSH1": change it with the layout or the tessellation settings
    uint32_t vertexCount;
    uint32_t indexCount;
    Float3 minimum;
    Float3 maximum;
};
#pragma pack(pop)

struct Mesh
{
    std::vector<Float3> positions;
    std::vector<int16_t> normals;  // two per vertex, octahedral
    std::vector<uint32_t> indices;
};

// A unit vector as a point on an octahedron unfolded into a square: 4 bytes, good to 0.01 degrees.
void PackNormal(const gp_Dir& n, std::vector<int16_t>& out)
{
    const double sum = std::abs(n.X()) + std::abs(n.Y()) + std::abs(n.Z());
    double u = n.X() / sum;
    double v = n.Y() / sum;
    if (n.Z() < 0)
    {
        const double folded = (1 - std::abs(v)) * (u >= 0 ? 1 : -1);
        v = (1 - std::abs(u)) * (v >= 0 ? 1 : -1);
        u = folded;
    }
    out.push_back(static_cast<int16_t>(std::lround(std::clamp(u, -1.0, 1.0) * 32767)));
    out.push_back(static_cast<int16_t>(std::lround(std::clamp(v, -1.0, 1.0) * 32767)));
}

void AddFace(const TopoDS_Face& face, Mesh& mesh)
{
    TopLoc_Location location;
    const occ::handle<Poly_Triangulation> triangles = BRep_Tool::Triangulation(face, location);
    if (triangles.IsNull() || triangles->NbTriangles() == 0)
        return;

    if (!triangles->HasNormals())
        BRepLib_ToolTriangulatedShape::ComputeNormals(face, triangles);

    // A face can be used from its back, and a part can be placed mirrored.
    const gp_Trsf& transform = location.Transformation();
    const bool mirrored = transform.IsNegative();
    const bool reversed = face.Orientation() == TopAbs_REVERSED;
    const uint32_t first = static_cast<uint32_t>(mesh.positions.size());
    for (int i = 1; i <= triangles->NbNodes(); i++)
    {
        const gp_Pnt p = triangles->Node(i).Transformed(transform);
        mesh.positions.push_back({static_cast<float>(p.X()), static_cast<float>(p.Y()), static_cast<float>(p.Z())});

        // Transforming a direction by a mirror gives the mirrored direction: still outwards.
        gp_Dir n = triangles->HasNormals() ? triangles->Normal(i) : gp_Dir(0, 0, 1);
        n.Transform(transform);
        if (reversed)
            n.Reverse();
        PackNormal(n, mesh.normals);
    }

    for (int i = 1; i <= triangles->NbTriangles(); i++)
    {
        int a, b, c;
        triangles->Triangle(i).Get(a, b, c);
        if (reversed != mirrored)
            std::swap(b, c);
        mesh.indices.push_back(first + a - 1);
        mesh.indices.push_back(first + b - 1);
        mesh.indices.push_back(first + c - 1);
    }
}

bool Write(const wchar_t* path, const Mesh& mesh)
{
    Header header{};
    memcpy(header.magic, "STEPMSH1", 8);
    header.vertexCount = static_cast<uint32_t>(mesh.positions.size());
    header.indexCount = static_cast<uint32_t>(mesh.indices.size());
    header.minimum = header.maximum = mesh.positions[0];
    for (const Float3& p : mesh.positions)
    {
        header.minimum = {std::min(header.minimum.x, p.x), std::min(header.minimum.y, p.y), std::min(header.minimum.z, p.z)};
        header.maximum = {std::max(header.maximum.x, p.x), std::max(header.maximum.y, p.y), std::max(header.maximum.z, p.z)};
    }

    FILE* file = nullptr;
    if (_wfopen_s(&file, path, L"wb") != 0)
        return false;
    bool ok = fwrite(&header, sizeof header, 1, file) == 1;
    ok = ok && fwrite(mesh.positions.data(), sizeof(Float3), mesh.positions.size(), file) == mesh.positions.size();
    ok = ok && fwrite(mesh.normals.data(), sizeof(int16_t), mesh.normals.size(), file) == mesh.normals.size();
    ok = ok && fwrite(mesh.indices.data(), sizeof(uint32_t), mesh.indices.size(), file) == mesh.indices.size();
    return fclose(file) == 0 && ok;
}

double Seconds()
{
    LARGE_INTEGER now, frequency;
    QueryPerformanceCounter(&now);
    QueryPerformanceFrequency(&frequency);
    return static_cast<double>(now.QuadPart) / static_cast<double>(frequency.QuadPart);
}

// Prints how far the conversion is, 25 times a second at most. OpenCASCADE's algorithms move
// it on from whatever thread they run on, one at a time. About reading the file it says nothing;
// there it is the bytes read so far, and then an estimate for making sense of them.
class Progress : public Message_ProgressIndicator
{
public:
    explicit Progress(bool enabled) : myEnabled(enabled) {}

    void Print(double share)
    {
        const int thousandths = static_cast<int>(share * 1000);
        const double now = Seconds();
        if (!myEnabled || thousandths <= myLast || now - myTime < 0.04)
            return;
        myLast = thousandths;
        myTime = now;
        printf("progress %d\n", thousandths);
        fflush(stdout);
    }

    // Runs the reading while watching it.
    template <typename Read>
    auto Watch(const wchar_t* path, Read read)
    {
        WIN32_FILE_ATTRIBUTE_DATA file{};
        if (!myEnabled || !GetFileAttributesExW(path, GetFileExInfoStandard, &file))
            return read();
        const double size = static_cast<double>((static_cast<uint64_t>(file.nFileSizeHigh) << 32) | file.nFileSizeLow);
        const double before = BytesRead();
        const HANDLE done = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        std::thread watcher([&] {
            // The rest takes some 40 ms per megabyte. The curve nears the end of the step
            // without reaching it, so an estimate that is too short does not show.
            double allRead = 0;
            while (WaitForSingleObject(done, 40) == WAIT_TIMEOUT)
            {
                const double read = std::min((BytesRead() - before) / std::max(size, 1.0), 1.0);
                if (read >= 1 && allRead == 0)
                    allRead = Seconds();
                const double understood = allRead == 0 ? 0 : 1 - std::exp(-2 * (Seconds() - allRead) / (0.05 + size * 40e-9));
                Print((read * 0.3 + understood * 0.7) * SHARE_PARSE / 100);
            }
        });
        const auto finish = [&] {
            SetEvent(done);
            watcher.join();
            CloseHandle(done);
        };
        try
        {
            const auto result = read();
            finish();
            return result;
        }
        catch (...)
        {
            finish();
            throw;
        }
    }

protected:
    void Show(const Message_ProgressScope&, const bool) override { Print(GetPosition()); }

private:
    static double BytesRead()
    {
        IO_COUNTERS counters{};
        GetProcessIoCounters(GetCurrentProcess(), &counters);
        return static_cast<double>(counters.ReadTransferCount);
    }

    bool myEnabled;
    int myLast = 0;
    double myTime = 0;
};

// A body of the model, once, however often it is placed.
struct Body
{
    TopoDS_Shape shape;
    size_t group;  // the first body it is connected to, by index
};

// A place a body is put at.
struct Placement
{
    size_t body;
    TopLoc_Location location;
    TopAbs_Orientation orientation;
};

struct Model
{
    std::vector<Body> bodies;
    std::vector<Placement> placements;
    std::unordered_map<const TopoDS_TShape*, size_t> known;

    size_t GroupOf(size_t body)
    {
        while (bodies[body].group != body)
            body = bodies[body].group = bodies[bodies[body].group].group;
        return body;
    }
};

void Collect(const TopoDS_Shape& shape, Model& model)
{
    if (shape.ShapeType() == TopAbs_COMPOUND)
    {
        for (TopoDS_Iterator child(shape); child.More(); child.Next())
            Collect(child.Value(), model);
        return;
    }

    const auto [entry, isNew] = model.known.emplace(shape.TShape().get(), model.bodies.size());
    if (isNew)
        model.bodies.push_back({shape.Located(TopLoc_Location()).Oriented(TopAbs_FORWARD), model.bodies.size()});
    model.placements.push_back({entry->second, shape.Location(), shape.Orientation()});
}

// How exact the file says it is, in millimetres: what the repairs may treat as touching.
// Every part can state its own; the value most of them state goes for all.
double Tolerance(const occ::handle<StepData_StepModel>& model)
{
    std::map<double, int> stated;
    for (int i = 1; i <= model->NbEntities(); i++)
    {
        const auto context = occ::down_cast<StepGeom_GeomRepContextAndGlobUnitAssCtxAndGlobUncertaintyAssCtx>(model->Value(i));
        if (context.IsNull())
            continue;
        STEPConstruct_UnitContext units;
        units.ComputeFactors(context->GlobalUnitAssignedContext(), StepData_Factors());
        units.ComputeTolerance(context->GlobalUncertaintyAssignedContext());
        if (units.HasUncertainty())
            stated[units.Uncertainty() * units.LengthFactor()]++;
    }
    double tolerance = model->InternalParameters.ReadPrecisionVal;
    int most = 0;
    for (const auto& [value, count] : stated)
    {
        if (count >= most)
        {
            tolerance = value;
            most = count;
        }
    }
    return tolerance;
}

// Repairs what STEP files leave out or get slightly wrong, above all the curves that bound
// a face on its surface, without which the face cannot be tessellated. OpenCASCADE does the
// same while it reads, but one body after the other, and it is most of the time a file takes.
// Bodies that share an edge or a corner stay on one thread, one after the other.
TopoDS_Shape Heal(const TopoDS_Shape& shape, const XSAlgo_ShapeProcessor::ParameterMap& parameters, const Message_ProgressRange& range)
{
    Model model;
    Collect(shape, model);
    std::unordered_map<const TopoDS_TShape*, size_t> owners;
    for (size_t i = 0; i < model.bodies.size(); i++)
    {
        for (const TopAbs_ShapeEnum type : {TopAbs_EDGE, TopAbs_VERTEX})
        {
            for (TopExp_Explorer part(model.bodies[i].shape, type); part.More(); part.Next())
            {
                const size_t owner = owners.emplace(part.Current().TShape().get(), i).first->second;
                if (owner != i)
                    model.bodies[model.GroupOf(i)].group = model.GroupOf(owner);
            }
        }
    }

    std::unordered_map<size_t, std::vector<size_t>> groups;
    for (size_t i = 0; i < model.bodies.size(); i++)
        groups[model.GroupOf(i)].push_back(i);
    std::vector<std::pair<size_t, const std::vector<size_t>*>> work;  // faces, bodies
    std::vector<size_t> sizes(model.bodies.size(), 1);
    for (const auto& [first, bodies] : groups)
    {
        size_t faces = 0;
        for (const size_t body : bodies)
        {
            for (TopExp_Explorer face(model.bodies[body].shape, TopAbs_FACE); face.More(); face.Next())
                sizes[body]++;
            faces += sizes[body];
        }
        work.push_back({faces, &bodies});
    }

    // Each body's part of the progress, handed out before the threads start: a scope can
    // only be divided by one thread, but its parts can be used up by many.
    double total = 0;
    for (const size_t size : sizes)
        total += static_cast<double>(size);
    Message_ProgressScope scope(range, nullptr, total);
    std::vector<Message_ProgressRange> ranges;
    ranges.reserve(sizes.size());
    for (const size_t size : sizes)
        ranges.push_back(scope.Next(static_cast<double>(size)));

    // The largest first, so that none is left running alone at the end.
    std::sort(work.begin(), work.end(), [](const auto& a, const auto& b) { return a.first > b.first; });
    ShapeProcess::OperationsFlags operations;
    operations.set(ShapeProcess::Operation::FixShape);
    std::atomic<size_t> next{0};
    const auto run = [&] {
        for (size_t i; (i = next++) < work.size();)
        {
            for (const size_t body : *work[i].second)
            {
                try
                {
                    XSAlgo_ShapeProcessor processor(parameters);
                    const TopoDS_Shape healed = processor.ProcessShape(model.bodies[body].shape, operations, ranges[body]);
                    if (!healed.IsNull())
                        model.bodies[body].shape = healed;
                }
                catch (const Standard_Failure&)
                {
                    // It stays as it was read; most of its faces may still be good.
                }
                ranges[body].Close();
            }
        }
    };
    std::vector<std::thread> threads(std::min<size_t>(std::max(1u, std::thread::hardware_concurrency()), work.size()));
    for (std::thread& thread : threads)
        thread = std::thread(run);
    for (std::thread& thread : threads)
        thread.join();

    BRep_Builder builder;
    TopoDS_Compound result;
    builder.MakeCompound(result);
    for (const Placement& placement : model.placements)
    {
        const TopoDS_Shape& body = model.bodies[placement.body].shape;
        builder.Add(result, body.Moved(placement.location).Oriented(TopAbs::Compose(placement.orientation, body.Orientation())));
    }
    return result;
}

int Fail(const char* reason)
{
    fputs(reason, stderr);
    fflush(stderr);
    return 1;
}

int Convert(const wchar_t* input, const wchar_t* output, bool careful, bool timings, bool progress)
{
    char utf8[32768];
    if (!WideCharToMultiByte(CP_UTF8, 0, input, -1, utf8, sizeof utf8, nullptr, nullptr))
        return Fail("The path cannot be read.");

    const double start = Seconds();
    Message::DefaultMessenger()->ChangePrinters().Clear();
    const occ::handle<Progress> indicator = new Progress(progress);
    Message_ProgressScope scope(indicator->Start(), nullptr, 100);
    STEPControl_Reader reader;
    const IFSelect_ReturnStatus status = indicator->Watch(input, [&] { return reader.ReadFile(utf8); });
    scope.Next(SHARE_PARSE).Close();
    switch (status)
    {
    case IFSelect_RetDone:
        break;
    case IFSelect_RetError:
        return Fail("This is not a readable STEP file.");
    default:
        return Fail("The STEP file is empty or damaged.");
    }

    const double parsed = Seconds();
    if (!careful)
        reader.SetShapeProcessFlags(ShapeProcess::OperationsFlags());
    reader.TransferRoots(scope.Next(careful ? SHARE_BUILD + SHARE_HEAL : SHARE_BUILD));
    TopoDS_Shape shape = reader.OneShape();
    if (shape.IsNull() || !TopExp_Explorer(shape, TopAbs_FACE).More())
        return Fail("The STEP file contains no surfaces.");
    if (!careful)
    {
        XSAlgo_ShapeProcessor::ParameterMap parameters;
        XSAlgo_ShapeProcessor::SetShapeFixParameters(DESTEP_Parameters::GetDefaultShapeFixParameters(), {}, parameters);
        const double tolerance = Tolerance(reader.StepModel());
        XSAlgo_ShapeProcessor::SetParameter("FixShape.Tolerance3d", tolerance, true, parameters);
        XSAlgo_ShapeProcessor::SetParameter("FixShape.MaxTolerance3d", std::max(tolerance, 1.0), true, parameters);
        shape = Heal(shape, parameters, scope.Next(SHARE_HEAL));
    }

    const double transferred = Seconds();
    Bnd_Box box;
    BRepBndLib::Add(shape, box, false);
    IMeshTools_Parameters parameters;
    parameters.Deflection = std::max(box.IsVoid() ? 0 : std::sqrt(box.SquareExtent()) * DEFLECTION_SHARE, DEFLECTION_MINIMUM);
    parameters.Angle = ANGLE;
    parameters.InParallel = true;
    parameters.AllowQualityDecrease = true;
    BRepMesh_IncrementalMesh mesher(shape, parameters, scope.Next(SHARE_MESH));

    const double meshed = Seconds();
    Mesh mesh;
    for (TopExp_Explorer face(shape, TopAbs_FACE); face.More(); face.Next())
        AddFace(TopoDS::Face(face.Current()), mesh);
    if (mesh.indices.empty())
        return Fail("The surfaces in the STEP file could not be turned into triangles.");
    if (mesh.indices.size() > INT32_MAX || mesh.positions.size() > INT32_MAX)
        return Fail("The model is too large.");
    if (!Write(output, mesh))
        return Fail("The converted model could not be written. Is the disk full?");

    if (timings)
    {
        int faces = 0, bare = 0;
        for (TopExp_Explorer face(shape, TopAbs_FACE); face.More(); face.Next())
        {
            TopLoc_Location location;
            const auto triangles = BRep_Tool::Triangulation(TopoDS::Face(face.Current()), location);
            faces++;
            bare += triangles.IsNull() || triangles->NbTriangles() == 0;
        }
        printf("%d faces, %d of them without triangles; parse %.2f s, build %.2f s, mesh %.2f s, write %.2f s; %zu triangles, %zu vertices, deflection %.4f mm\n",
            faces, bare, parsed - start, transferred - parsed, meshed - transferred, Seconds() - meshed,
            mesh.indices.size() / 3, mesh.positions.size(), parameters.Deflection);
    }
    return 0;
}

}  // namespace

int wmain(int argc, wchar_t** argv)
{
    // A crash ends the process at once, without a dialog: the viewer reports it.
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
    _set_abort_behavior(0, _WRITE_ABORT_MSG | _CALL_REPORTFAULT);
    if (argc < 3)
        return Fail("usage: stepmesh <input.step> <output.mesh> [--progress] [--careful] [--timings]");

    const HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    if (GetFileType(input) == FILE_TYPE_PIPE)
    {
        std::thread([input] {
            char byte;
            DWORD read;
            while (ReadFile(input, &byte, 1, &read, nullptr) && read > 0) {}
            TerminateProcess(GetCurrentProcess(), 2);
        }).detach();
    }

    int result;
    try
    {
        bool careful = false, timings = false, progress = false;
        for (int i = 3; i < argc; i++)
        {
            careful |= wcscmp(argv[i], L"--careful") == 0;
            timings |= wcscmp(argv[i], L"--timings") == 0;
            progress |= wcscmp(argv[i], L"--progress") == 0;
        }
        result = Convert(argv[1], argv[2], careful, timings, progress);
    }
    catch (const Standard_Failure& failure)
    {
        const std::string reason = std::string("OpenCASCADE could not read this file: ") + failure.what();
        result = Fail(reason.c_str());
    }
    catch (const std::bad_alloc&)
    {
        result = Fail("Not enough memory to convert this model.");
    }
    catch (const std::exception& failure)
    {
        result = Fail(failure.what());
    }

    // Straight out: taking a large model apart again, object by object, can take seconds.
    fflush(stdout);
    TerminateProcess(GetCurrentProcess(), static_cast<UINT>(result));
    return result;
}
