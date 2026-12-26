using System.Runtime.InteropServices;
using ModelExplorer.Geometry.Compare;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi.Common;

namespace ModelExplorer.App.Render;

/// <summary>
/// Two versions of a model prepared for differences.hlsl: each one's surface as a tree to
/// search, the parts of each that may differ, and what is already known of those.
/// </summary>
internal sealed unsafe class GpuDifferences : IDisposable
{
    private readonly ID3D11Buffer*[] _buffers = new ID3D11Buffer*[8];
    private readonly ID3D11ShaderResourceView*[] _views = new ID3D11ShaderResourceView*[8];

    public required ComparedSurface Before { get; init; }

    public required ComparedSurface After { get; init; }

    /// <summary>What to draw of the version before; null if nothing.</summary>
    public GpuMesh? BeforePatches { get; private set; }

    /// <summary>What to draw of the version after; null if nothing.</summary>
    public GpuMesh? AfterPatches { get; private set; }

    public bool IsDisposed { get; private set; }

    /// <summary>
    /// What drawing one version needs, for the shader's registers from t2: the other's nodes
    /// and corners, its own patches, and the runs of triangles nearby.
    /// </summary>
    public void ViewsFor(bool after, ID3D11ShaderResourceView** views)
    {
        var (own, other) = after ? (4, 0) : (0, 4);
        views[0] = _views[other];
        views[1] = _views[other + 1];
        views[2] = _views[own + 2];
        views[3] = _views[own + 3];
    }

    public static GpuDifferences Create(ID3D11Device* device, ComparedSurface before, ComparedSurface after, ModelDifferences differences)
    {
        var result = new GpuDifferences { Before = before, After = after };
        try
        {
            result.BeforePatches = result.Add(device, 0, before, differences.Before);
            result.AfterPatches = result.Add(device, 4, after, differences.After);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        IsDisposed = true;
        BeforePatches?.Dispose();
        AfterPatches?.Dispose();
        for (var i = 0; i < _views.Length; i++)
        {
            if (_views[i] != null)
            {
                _views[i]->Release();
                _views[i] = null;
            }

            if (_buffers[i] != null)
            {
                _buffers[i]->Release();
                _buffers[i] = null;
            }
        }
    }

    private GpuMesh? Add(ID3D11Device* device, int at, ComparedSurface surface, DifferencePatches patches)
    {
        Add(device, at, MemoryMarshal.AsBytes(surface.Index.Nodes.AsSpan()), sizeof(SurfaceIndex.Node), surface.Index.Nodes.Length);
        Add(device, at + 1, MemoryMarshal.AsBytes(surface.Index.Corners.AsSpan()), 12, surface.Index.Corners.Length);
        if (patches.Patches.Length == 0)
        {
            return null;
        }

        Add(device, at + 2, MemoryMarshal.AsBytes(patches.Patches.AsSpan()), sizeof(Patch), patches.Patches.Length);
        if (patches.Nearby.Length > 0)
        {
            Add(device, at + 3, MemoryMarshal.AsBytes(patches.Nearby.AsSpan()), sizeof(int), patches.Nearby.Length);
        }

        return GpuMesh.Create(device, patches.Mesh);
    }

    /// <param name="stride">Bytes per element of the shader's StructuredBuffer.</param>
    private void Add(ID3D11Device* device, int at, ReadOnlySpan<byte> data, int stride, int count)
    {
        _buffers[at] = GpuMesh.CreateBuffer(device, data, D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE, stride);
        D3D11_SHADER_RESOURCE_VIEW_DESC desc = default;
        desc.Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN;
        desc.ViewDimension = D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_BUFFER;
        desc.Anonymous.Buffer.Anonymous2.NumElements = (uint)count;
        ID3D11ShaderResourceView* view;
        Hr.Check(device->CreateShaderResourceView((ID3D11Resource*)_buffers[at], &desc, &view), "CreateShaderResourceView");
        _views[at] = view;
    }
}
