using System.Runtime.InteropServices;
using ModelExplorer.Geometry.Gcode;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi.Common;

namespace ModelExplorer.App.Render;

/// <summary>
/// A toolpath's points on the GPU, from which the vertex shader builds the beads.
/// Created on a loading thread, drawn on the UI thread, like <see cref="GpuMesh"/>.
/// </summary>
internal sealed unsafe class GpuToolpath : IDisposable
{
    private ID3D11Buffer* _buffer;
    private ID3D11ShaderResourceView* _view;

    private GpuToolpath(ToolpathData source, ID3D11Buffer* buffer, ID3D11ShaderResourceView* view, TimeSpan uploadTime)
    {
        Source = source;
        _buffer = buffer;
        _view = view;
        UploadTime = uploadTime;
    }

    /// <summary>
    /// A bead's triangles over its eight corners: 0 to 3 are right, top, left and
    /// bottom of its start, 4 to 7 the same of its end. Seen from outside they run
    /// counter-clockwise, as in every mesh: four sides, then the two end caps.
    /// </summary>
    public static ReadOnlySpan<ushort> BeadIndices =>
    [
        0, 4, 5, 0, 5, 1,
        1, 5, 6, 1, 6, 2,
        2, 6, 7, 2, 7, 3,
        3, 7, 4, 3, 4, 0,
        0, 1, 2, 0, 2, 3,
        4, 6, 5, 4, 7, 6,
    ];

    public ToolpathData Source { get; }

    public ID3D11ShaderResourceView* View => _view;

    public TimeSpan UploadTime { get; }

    public bool IsDisposed => _view == null;

    public static GpuToolpath Create(ID3D11Device* device, ToolpathData toolpath)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var buffer = GpuMesh.CreateBuffer(device, MemoryMarshal.AsBytes(toolpath.Points.AsSpan()), D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE);
        D3D11_SHADER_RESOURCE_VIEW_DESC desc = default;

        // Unsigned, though most of it is floats: read as floats, the packed bead
        // sizes could be denormals, and those the GPU may flush to zero.
        desc.Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_UINT;
        desc.ViewDimension = D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_BUFFER;
        desc.Anonymous.Buffer.Anonymous2.NumElements = (uint)toolpath.Points.Length;
        ID3D11ShaderResourceView* view;
        var hr = device->CreateShaderResourceView((ID3D11Resource*)buffer, &desc, &view);
        if (hr.Failed)
        {
            buffer->Release();
            Hr.Check(hr, "CreateShaderResourceView");
        }

        return new GpuToolpath(toolpath, buffer, view, stopwatch.Elapsed);
    }

    public void Dispose()
    {
        if (_view != null)
        {
            _view->Release();
            _view = null;
        }

        if (_buffer != null)
        {
            _buffer->Release();
            _buffer = null;
        }
    }
}
