using System.Runtime.InteropServices;
using DeskLink.Api;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRT;

namespace DeskLink;

internal static class Capture
{
    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICaptureItemFactory
    {
        nint CreateForWindow(nint window, in Guid iid);
        nint CreateForMonitor(nint monitor, in Guid iid);
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(nint name, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out ICaptureItemFactory factory);
    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, int driver, nint software, uint flags,
        nint levels, uint levelCount, uint sdk, out nint device, nint selectedLevel, nint context);
    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, out nint device);

    private static IDirect3DDevice Device()
    {
        const int hardware = 1, warp = 5;
        const uint bgra = 0x20;
        if (D3D11CreateDevice(0, hardware, 0, bgra, 0, 0, 7, out var d3d, 0, 0) < 0)
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, warp, 0, bgra, 0, 0, 7, out d3d, 0, 0));
        nint dxgi = 0, device = 0;
        try
        {
            var iid = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d3d, in iid, out dxgi));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out device));
            return MarshalInterface<IDirect3DDevice>.FromAbi(device);
        }
        finally
        {
            if (device != 0) Marshal.Release(device);
            if (dxgi != 0) Marshal.Release(dxgi);
            Marshal.Release(d3d);
        }
    }

    private static GraphicsCaptureItem Target(Screenshot request)
    {
        var className = MarshalString.FromManaged("Windows.Graphics.Capture.GraphicsCaptureItem");
        nint ptr = 0;
        try
        {
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(className, typeof(ICaptureItemFactory).GUID,
                out var factory));
            var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
            if (request.Window != null || request.Foreground)
                ptr = factory.CreateForWindow(WindowManager.Require(request.Window), iid);
            else
            {
                var screen = request.Display is int i ? Screen.AllScreens.ElementAtOrDefault(i) : Screen.PrimaryScreen;
                if (screen == null) throw ApiError.Missing("Display unavailable.");
                var monitor = WindowManager.MonitorFromPoint(screen.Bounds.Location, 0);
                if (monitor == 0) throw ApiError.Missing("Display disconnected.");
                ptr = factory.CreateForMonitor(monitor, iid);
            }
            if (ptr == 0) throw ApiError.Conflict("Capture target unavailable.");
            return GraphicsCaptureItem.FromAbi(ptr);
        }
        finally
        {
            MarshalString.DisposeAbi(className);
            if (ptr != 0) Marshal.Release(ptr);
        }
    }

    private static async Task<SoftwareBitmap> FirstFrameAsync(Screenshot request, CancellationToken cancel)
    {
        if (!GraphicsCaptureSession.IsSupported()) throw ApiError.Conflict("Screen capture unavailable.");
        var item = Target(request);
        // Either callback may arrive during setup or teardown. Only the first
        // signal wins, and neither callback touches disposable capture resources.
        var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnClosed(GraphicsCaptureItem sender, object args) => arrived.TrySetResult(false);
        void OnFrame(Direct3D11CaptureFramePool sender, object args) => arrived.TrySetResult(true);

        item.Closed += OnClosed;
        try
        {
            var size = item.Size;
            if (size.Width <= 0 || size.Height <= 0 || (long)size.Width * size.Height > 50_000_000)
                throw ApiError.Conflict("Invalid or oversized capture target.");
            using var device = Device();
            using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, size);
            using var session = pool.CreateCaptureSession(item);
            session.IsCursorCaptureEnabled = request.Cursor;
            pool.FrameArrived += OnFrame;
            try
            {
                cancel.ThrowIfCancellationRequested();
                if (!arrived.Task.IsCompleted) session.StartCapture();
                if (!await arrived.Task.WaitAsync(cancel))
                    throw ApiError.Conflict("Capture target closed before the first frame.");
            }
            finally { pool.FrameArrived -= OnFrame; }

            cancel.ThrowIfCancellationRequested();
            using var frame = pool.TryGetNextFrame() ?? throw ApiError.Conflict("No frame available.");
            if (frame.ContentSize.Width != size.Width || frame.ContentSize.Height != size.Height)
                throw ApiError.Conflict("Target resized during capture. Try again.");
            return await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).AsTask(cancel);
        }
        finally { item.Closed -= OnClosed; }
    }

    internal static async Task<byte[]> TakeAsync(Screenshot request, CancellationToken cancel)
    {
        using var bitmap = await FirstFrameAsync(request, cancel);
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask(cancel);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync().AsTask(cancel);
        stream.Seek(0);
        using var reader = new DataReader(stream);
        var bytes = new byte[checked((int)stream.Size)];
        if (await reader.LoadAsync((uint)bytes.Length).AsTask(cancel) != bytes.Length)
            throw ApiError.Conflict("Incomplete screenshot.");
        reader.ReadBytes(bytes);
        return bytes;
    }
}
