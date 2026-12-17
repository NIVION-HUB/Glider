using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Glider.Windows;

[SupportedOSPlatform("windows10.0.19041.0")]
internal static unsafe class D3D11WgcInterop
{
    public static readonly Guid IID_ID3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
    public static readonly Guid IID_ID3D11Multithread = new("9B7E4E00-342C-4106-A19F-4F2704F689F0");
    public static readonly Guid IID_IDXGIDevice = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    public static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    public static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    public static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    private const uint D3D_DRIVER_TYPE_HARDWARE = 1;
    private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
    private const uint D3D11_SDK_VERSION = 7;
    private const uint D3D11_USAGE_STAGING = 3;
    private const uint D3D11_CPU_ACCESS_READ = 0x20000;
    private const uint D3D11_MAP_READ = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_TEXTURE2D_DESC
    {
        public uint Width;
        public uint Height;
        public uint MipLevels;
        public uint ArraySize;
        public uint Format;
        public uint SampleCount;
        public uint SampleQuality;
        public uint Usage;
        public uint BindFlags;
        public uint CPUAccessFlags;
        public uint MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11_MAPPED_SUBRESOURCE
    {
        public nint PData;
        public uint RowPitch;
        public uint DepthPitch;
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(nint window, ref Guid riid, out nint result);

        [PreserveSig]
        int CreateForMonitor(nint monitor, ref Guid riid, out nint result);
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig]
        int GetInterface(in Guid iid, out nint result);
    }

    [DllImport("d3d11.dll", PreserveSig = true)]
    private static extern int D3D11CreateDevice(
        nint pAdapter,
        uint driverType,
        nint software,
        uint flags,
        nint pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out nint ppDevice,
        out uint pFeatureLevel,
        out nint ppImmediateContext);

    [DllImport("d3d11.dll", PreserveSig = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    public static (nint Device, nint Context, IDirect3DDevice WinRtDevice) CreateDevice()
    {
        var hr = D3D11CreateDevice(
            0, D3D_DRIVER_TYPE_HARDWARE, 0, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            0, 0, D3D11_SDK_VERSION,
            out var d3dDevice, out _, out var context);
        Marshal.ThrowExceptionForHR(hr);

        try
        {
            if (QueryInterface(context, IID_ID3D11Multithread, out var multithread) == 0 && multithread != 0)
            {
                try
                {
                    // ID3D11Multithread::SetMultithreadProtected at vtable slot 5 (IUnknown=0..2, Enter=3, Leave=4, SetMultithreadProtected=5).
                    var setProtected = (delegate* unmanaged[Stdcall]<nint, int, int>)(*(nint**)(*(nint*)multithread + 5 * nint.Size));
                    _ = setProtected(multithread, 1);
                }
                finally
                {
                    Marshal.Release(multithread);
                }
            }

            Marshal.ThrowExceptionForHR(QueryInterface(d3dDevice, IID_IDXGIDevice, out var dxgiDevice));
            try
            {
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out var inspectable));
                try
                {
                    var winrtDevice = MarshalInspectable<IDirect3DDevice>.FromAbi(inspectable);
                    return (d3dDevice, context, winrtDevice);
                }
                finally
                {
                    Marshal.Release(inspectable);
                }
            }
            finally
            {
                Marshal.Release(dxgiDevice);
            }
        }
        catch
        {
            if (context != 0) Marshal.Release(context);
            if (d3dDevice != 0) Marshal.Release(d3dDevice);
            throw;
        }
    }

    public static GraphicsCaptureItem CreateForMonitor(nint hMonitor)
    {
        using var interop = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem", IID_IGraphicsCaptureItemInterop);
        var iid = IID_IGraphicsCaptureItem;
        nint itemPtr = 0;
        // IGraphicsCaptureItemInterop: IUnknown (0..2), CreateForWindow (3), CreateForMonitor (4).
        var createForMonitor = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)(*(nint*)interop.ThisPtr + 4 * nint.Size));
        Marshal.ThrowExceptionForHR(createForMonitor(interop.ThisPtr, hMonitor, &iid, &itemPtr));
        try
        {
            return MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPtr);
        }
        finally
        {
            if (itemPtr != 0) Marshal.Release(itemPtr);
        }
    }

    public static GraphicsCaptureItem CreateForWindow(nint hwnd)
    {
        using var interop = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem", IID_IGraphicsCaptureItemInterop);
        var iid = IID_IGraphicsCaptureItem;
        nint itemPtr = 0;
        var createForWindow = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)(*(nint*)interop.ThisPtr + 3 * nint.Size));
        Marshal.ThrowExceptionForHR(createForWindow(interop.ThisPtr, hwnd, &iid, &itemPtr));
        try
        {
            return MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPtr);
        }
        finally
        {
            if (itemPtr != 0) Marshal.Release(itemPtr);
        }
    }

    public static BgraFrame ReadSurface(nint d3dDevice, nint d3dContext, IDirect3DSurface surface, int contentW, int contentH)
    {
        var surfacePtr = ((IWinRTObject)surface).NativeObject.ThisPtr;
        Marshal.ThrowExceptionForHR(QueryInterface(surfacePtr, IID_IDirect3DDxgiInterfaceAccess, out var accessPtr));
        nint srcTex = 0;
        try
        {
            var texGuid = IID_ID3D11Texture2D;
            // IDirect3DDxgiInterfaceAccess::GetInterface is slot 3.
            var getInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)(*(nint*)accessPtr + 3 * nint.Size));
            Marshal.ThrowExceptionForHR(getInterface(accessPtr, &texGuid, &srcTex));
        }
        finally
        {
            if (accessPtr != 0) Marshal.Release(accessPtr);
        }
        try
        {
            D3D11_TEXTURE2D_DESC desc;
            // ID3D11Texture2D::GetDesc is slot 10 (IUnknown 0..2, ID3D11DeviceChild 3..6, ID3D11Resource 7..9, GetDesc=10).
            var getDesc = (delegate* unmanaged[Stdcall]<nint, D3D11_TEXTURE2D_DESC*, void>)(*(nint**)(*(nint*)srcTex + 10 * nint.Size));
            getDesc(srcTex, &desc);

            desc.Usage = D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            desc.MiscFlags = 0;

            nint staging = 0;
            // ID3D11Device::CreateTexture2D is slot 5.
            var createTex = (delegate* unmanaged[Stdcall]<nint, D3D11_TEXTURE2D_DESC*, nint, nint*, int>)(*(nint**)(*(nint*)d3dDevice + 5 * nint.Size));
            Marshal.ThrowExceptionForHR(createTex(d3dDevice, &desc, 0, &staging));
            try
            {
                // ID3D11DeviceContext::CopyResource is slot 47.
                var copyRes = (delegate* unmanaged[Stdcall]<nint, nint, nint, void>)(*(nint**)(*(nint*)d3dContext + 47 * nint.Size));
                copyRes(d3dContext, staging, srcTex);

                D3D11_MAPPED_SUBRESOURCE mapped;
                // ID3D11DeviceContext::Map is slot 14; Unmap is slot 15.
                var map = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)(*(nint**)(*(nint*)d3dContext + 14 * nint.Size));
                var unmap = (delegate* unmanaged[Stdcall]<nint, nint, uint, void>)(*(nint**)(*(nint*)d3dContext + 15 * nint.Size));
                Marshal.ThrowExceptionForHR(map(d3dContext, staging, 0, D3D11_MAP_READ, 0, &mapped));
                try
                {
                    var w = Math.Min((int)desc.Width, Math.Max(1, contentW));
                    var h = Math.Min((int)desc.Height, Math.Max(1, contentH));
                    var pitch = (int)mapped.RowPitch;
                    var rowBytes = w * 4;
                    if (mapped.PData == 0 || pitch < rowBytes)
                    {
                        throw new InvalidOperationException("capture: short D3D11 texture readback");
                    }

                    var outBuf = new byte[rowBytes * h];
                    for (var y = 0; y < h; y++)
                    {
                        Marshal.Copy(mapped.PData + y * pitch, outBuf, y * rowBytes, rowBytes);
                    }
                    return new BgraFrame(w, h, outBuf);
                }
                finally
                {
                    unmap(d3dContext, staging, 0);
                }
            }
            finally
            {
                if (staging != 0) Marshal.Release(staging);
            }
        }
        finally
        {
            if (srcTex != 0) Marshal.Release(srcTex);
        }
    }

    private static int QueryInterface(nint unk, Guid iid, out nint result) =>
        Marshal.QueryInterface(unk, in iid, out result);
}
