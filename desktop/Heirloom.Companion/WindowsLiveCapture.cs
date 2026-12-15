using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Display;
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
            var displays = DisplayServices.FindAll();
            if (displays is null || displays.Length == 0)
            {
                context.Dispose();
                device.Dispose();
                return null;
            }

            var item = GraphicsCaptureItem.TryCreateFromDisplayId(displays[0]);
            if (item is null)
            {
                context.Dispose();
                device.Dispose();
                return null;
            }

            var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                winrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                item.Size);
            var session = pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = false;
            try
            {
                session.IsBorderRequired = false;
                session.MinUpdateInterval = minInterval;
            }
            catch
            {
                // Older builds omit the border and interval knobs. Capture still starts.
            }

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
    }
}
