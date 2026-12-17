using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;

namespace Glider.Windows;

[SupportedOSPlatform("windows10.0.19041.0")]
public static class WgcProbe
{
    public static bool IsCaptureSupported()
    {
        try
        {
            return GraphicsCaptureSession.IsSupported();
        }
        catch
        {
            return false;
        }
    }
}
