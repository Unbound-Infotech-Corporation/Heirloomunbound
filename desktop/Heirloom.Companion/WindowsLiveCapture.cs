using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Heirloom.Companion;

/// <summary>
/// One in-memory frame from Windows Graphics Capture, DXGI duplication, or GDI.
/// Nothing here is written to disk. A null grab means the screen has not changed.
/// </summary>
internal sealed class WindowsLiveCapture : IDisposable
{
    private WgcLoop? _wgc;
    private DxgiLoop? _dxgi;

    public string Backend { get; private set; } = "none";

    public void Start(TimeSpan minInterval)
    {
        Stop();
        try
        {
            _wgc = WgcLoop.TryStart(minInterval);
        }
        catch
        {
            _wgc = null;
        }

        if (_wgc is null)
        {
            try
            {
                _dxgi = DxgiLoop.TryStart();
            }
            catch
            {
                _dxgi = null;
            }
        }

        Backend = _wgc is not null ? "windows-graphics-capture" : _dxgi is not null ? "dxgi" : "gdi";
    }

    public byte[]? Grab()
    {
        if (_wgc is not null)
        {
            try
            {
                var frame = _wgc.TryCopy();
                if (frame is { Length: > 0 })
                {
                    return frame;
                }
            }
            catch
            {
                _wgc.Dispose();
                _wgc = null;
                Backend = "gdi";
            }
        }

        if (_dxgi is not null)
        {
            try
            {
                var frame = _dxgi.TryCopy();
                if (frame is { Length: > 0 })
                {
                    return frame;
                }
            }
            catch
            {
                _dxgi.Dispose();
                _dxgi = null;
                Backend = "gdi";
            }
        }

        return _wgc is null && _dxgi is null ? Gdi() : null;
    }

    public void Stop()
    {
        _wgc?.Dispose();
        _dxgi?.Dispose();
        _wgc = null;
        _dxgi = null;
        Backend = "none";
    }

    public void Dispose() => Stop();

    private static byte[]? Gdi()
    {
        try
        {
            var width = Math.Max(1, GetSystemMetrics(0));
            var height = Math.Max(1, GetSystemMetrics(1));
            using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(0, 0, 0, 0, bitmap.Size, CopyPixelOperation.SourceCopy);
            }

            var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var bytes = new byte[width * height * 4];
                for (var y = 0; y < height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), bytes, y * width * 4, width * 4);
                }

                return bytes;
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }
        catch
        {
            return null;
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private static byte[]? ReadTexture(ID3D11Device device, ID3D11DeviceContext context, ID3D11Texture2D source)
    {
        var desc = source.Description;
        desc.Usage = ResourceUsage.Staging;
        desc.BindFlags = BindFlags.None;
        desc.CPUAccessFlags = CpuAccessFlags.Read;
        desc.MiscFlags = ResourceOptionFlags.None;
        using var staging = device.CreateTexture2D(desc, Array.Empty<SubresourceData>());
        context.CopyResource(staging, source);
        context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out MappedSubresource mapped);
        try
        {
            var width = (int)desc.Width;
            var height = (int)desc.Height;
            var row = width * 4;
            var bytes = new byte[row * height];
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(IntPtr.Add(mapped.DataPointer, y * (int)mapped.RowPitch), bytes, y * row, row);
            }

            return bytes;
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }

    private sealed class DxgiLoop : IDisposable
    {
        private readonly ID3D11Device _device;
        private readonly ID3D11DeviceContext _context;
        private readonly IDXGIOutputDuplication _duplication;

        private DxgiLoop(ID3D11Device device, ID3D11DeviceContext context, IDXGIOutputDuplication duplication)
        {
            _device = device;
            _context = context;
            _duplication = duplication;
        }

        public static DxgiLoop? TryStart()
        {
            var result = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                Array.Empty<FeatureLevel>(),
                out ID3D11Device device,
                out ID3D11DeviceContext context);
            if (result.Failure)
            {
                return null;
            }

            using var dxgi = device.QueryInterface<IDXGIDevice>();
            dxgi.GetAdapter(out var adapter);
            using (adapter)
            {
                adapter.EnumOutputs(0, out var output);
                using (output)
                using (var output1 = output.QueryInterface<IDXGIOutput1>())
                {
                    var duplication = output1.DuplicateOutput(device);
                    return new DxgiLoop(device, context, duplication);
                }
            }
        }

        public byte[]? TryCopy()
        {
            var acquired = _duplication.AcquireNextFrame(0, out _, out var resource);
            if (acquired.Failure || resource is null)
            {
                return null;
            }

            try
            {
                using var texture = resource.QueryInterface<ID3D11Texture2D>();
                return ReadTexture(_device, _context, texture);
            }
            finally
            {
                _duplication.ReleaseFrame();
                resource.Dispose();
            }
        }

        public void Dispose()
        {
            _duplication.Dispose();
            _context.Dispose();
            _device.Dispose();
        }
    }

    private sealed class WgcLoop : IDisposable
    {
        private readonly ID3D11Device _device;
        private readonly ID3D11DeviceContext _context;
        private readonly Direct3D11CaptureFramePool _pool;
        private readonly GraphicsCaptureSession _session;

        private WgcLoop(ID3D11Device device, ID3D11DeviceContext context, Direct3D11CaptureFramePool pool, GraphicsCaptureSession session)
        {
            _device = device;
            _context = context;
            _pool = pool;
            _session = session;
        }

        public static WgcLoop? TryStart(TimeSpan minInterval)
        {
            if (!GraphicsCaptureSession.IsSupported())
            {
                return null;
            }

            var result = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                Array.Empty<FeatureLevel>(),
                out ID3D11Device device,
                out ID3D11DeviceContext context);
            if (result.Failure)
            {
                return null;
            }

            using var dxgi = device.QueryInterface<IDXGIDevice>();
            var hr = CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var graphics);
            if (hr < 0)
            {
                context.Dispose();
                device.Dispose();
                return null;
            }

            var winrtDevice = MarshalInspectable<IDirect3DDevice>.FromAbi(graphics);
            var item = ItemForPrimaryMonitor();
            if (item is null)
            {
                context.Dispose();
                device.Dispose();
                return null;
            }

            _ = minInterval;
            var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                item.Size);
            var session = pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = false;
            session.StartCapture();
            return new WgcLoop(device, context, pool, session);
        }

        public byte[]? TryCopy()
        {
            using var frame = _pool.TryGetNextFrame();
            if (frame is null)
            {
                return null;
            }

            using var texture = TextureOf(frame.Surface);
            return texture is null ? null : ReadTexture(_device, _context, texture);
        }

        public void Dispose()
        {
            _session.Dispose();
            _pool.Dispose();
            _context.Dispose();
            _device.Dispose();
        }

        private static ID3D11Texture2D? TextureOf(IDirect3DSurface surface)
        {
            var inspectable = MarshalInspectable<IDirect3DSurface>.FromManaged(surface, true);
            var accessId = new Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
            var hr = Marshal.QueryInterface(inspectable, ref accessId, out var access);
            Marshal.Release(inspectable);
            if (hr < 0 || access == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var textureId = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
                var vtable = Marshal.ReadIntPtr(access);
                var method = Marshal.GetDelegateForFunctionPointer<GetInterface>(Marshal.ReadIntPtr(vtable, IntPtr.Size * 3));
                method(access, ref textureId, out var texture);
                return texture == IntPtr.Zero ? null : new ID3D11Texture2D(texture);
            }
            finally
            {
                Marshal.Release(access);
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetInterface(IntPtr self, ref Guid iid, out IntPtr resource);

        [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", PreserveSig = true)]
        private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

        private static GraphicsCaptureItem? ItemForPrimaryMonitor()
        {
            var monitor = MonitorFromPoint(new POINT(), 1);
            if (monitor == IntPtr.Zero)
            {
                return null;
            }

            const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
            if (WindowsCreateString(className, className.Length, out var name) < 0)
            {
                return null;
            }

            try
            {
                var factoryId = new Guid("00000035-0000-0000-C000-000000000046");
                if (RoGetActivationFactory(name, ref factoryId, out var factory) < 0 || factory == IntPtr.Zero)
                {
                    return null;
                }

                var interopId = new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
                var queried = Marshal.QueryInterface(factory, ref interopId, out var interop);
                Marshal.Release(factory);
                if (queried < 0 || interop == IntPtr.Zero)
                {
                    return null;
                }

                try
                {
                    var itemId = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
                    var table = Marshal.ReadIntPtr(interop);
                    var create = Marshal.GetDelegateForFunctionPointer<CreateForMonitor>(Marshal.ReadIntPtr(table, IntPtr.Size * 4));
                    if (create(interop, monitor, ref itemId, out var item) < 0 || item == IntPtr.Zero)
                    {
                        return null;
                    }

                    return MarshalInspectable<GraphicsCaptureItem>.FromAbi(item);
                }
                finally
                {
                    Marshal.Release(interop);
                }
            }
            finally
            {
                WindowsDeleteString(name);
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateForMonitor(IntPtr self, IntPtr monitor, ref Guid iid, out IntPtr result);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT point, uint flags);

        [DllImport("combase.dll", PreserveSig = true)]
        private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string source, int length, out IntPtr hstring);

        [DllImport("combase.dll")]
        private static extern int WindowsDeleteString(IntPtr hstring);

        [DllImport("combase.dll", PreserveSig = true)]
        private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);
    }
}
