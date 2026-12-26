using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ModelExplorer.Geometry.Step;

/// <summary>
/// Reads the mesh files the STEP converter writes (native\stepmesh\stepmesh.cpp).
/// </summary>
/// <remarks>
/// A header, then positions, normals and indices as plain arrays: reading one is
/// little more than copying it into memory, which is the point of keeping them.
/// </remarks>
public static class StepMeshFile
{
    private const int HeaderBytes = 40;

    /// <summary>Changes with the layout and with the converter's tessellation settings.</summary>
    public static ReadOnlySpan<byte> Magic => "STEPMSH1"u8;

    /// <exception cref="InvalidDataException">The file is not complete, or not one of these.</exception>
    public static MeshData Read(string path, CancellationToken cancellationToken = default)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileOptions.SequentialScan);
        Span<byte> header = stackalloc byte[HeaderBytes];
        long offset = 0;
        ReadExactly(handle, header, ref offset);
        var vertexCount = MemoryMarshal.Read<uint>(header[8..]);
        var indexCount = MemoryMarshal.Read<uint>(header[12..]);
        if (!header.StartsWith(Magic) || vertexCount > int.MaxValue / 2 || indexCount > int.MaxValue || indexCount % 3 != 0 ||
            RandomAccess.GetLength(handle) != HeaderBytes + (vertexCount * 16L) + (indexCount * 4L))
        {
            throw new InvalidDataException("The converted model is damaged.");
        }

        var positions = GC.AllocateUninitializedArray<Vector3>((int)vertexCount);
        var normals = GC.AllocateUninitializedArray<Vector3>((int)vertexCount);
        var indices = GC.AllocateUninitializedArray<int>((int)indexCount);
        ReadExactly(handle, MemoryMarshal.AsBytes(positions.AsSpan()), ref offset);
        cancellationToken.ThrowIfCancellationRequested();

        var packed = ArrayPool<short>.Shared.Rent((int)vertexCount * 2);
        try
        {
            ReadExactly(handle, MemoryMarshal.AsBytes(packed.AsSpan(0, (int)vertexCount * 2)), ref offset);
            for (var i = 0; i < normals.Length; i++)
            {
                normals[i] = UnpackNormal(packed[i * 2], packed[(i * 2) + 1]);
            }
        }
        finally
        {
            ArrayPool<short>.Shared.Return(packed);
        }

        cancellationToken.ThrowIfCancellationRequested();
        ReadExactly(handle, MemoryMarshal.AsBytes(indices.AsSpan()), ref offset);
        foreach (var index in indices)
        {
            if ((uint)index >= vertexCount)
            {
                throw new InvalidDataException("The converted model is damaged.");
            }
        }

        return new MeshData
        {
            Positions = positions,
            Normals = normals,
            Indices = indices,
            Bounds = new BoundingBox(MemoryMarshal.Read<Vector3>(header[16..]), MemoryMarshal.Read<Vector3>(header[28..])),
        };
    }

    /// <summary>Folds a point of the square back onto the octahedron, and that out to the sphere.</summary>
    private static Vector3 UnpackNormal(short u, short v)
    {
        var n = new Vector3(u / 32767f, v / 32767f, 0);
        n.Z = 1 - MathF.Abs(n.X) - MathF.Abs(n.Y);
        if (n.Z < 0)
        {
            (n.X, n.Y) = ((1 - MathF.Abs(n.Y)) * (n.X >= 0 ? 1 : -1), (1 - MathF.Abs(n.X)) * (n.Y >= 0 ? 1 : -1));
        }

        return Vector3.Normalize(n);
    }

    private static void ReadExactly(SafeFileHandle handle, Span<byte> buffer, ref long offset)
    {
        while (!buffer.IsEmpty)
        {
            var read = RandomAccess.Read(handle, buffer, offset);
            if (read == 0)
            {
                throw new InvalidDataException("The converted model is incomplete.");
            }

            offset += read;
            buffer = buffer[read..];
        }
    }
}
